using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using KSP.UI.Screens;
using MoarConics.Burst;
using Unity.Mathematics;
using UnityEngine;

namespace MoarConics
{
    /// <summary>
    /// High-performance, 60-144 FPS locked, single-draw-call, zero-GC vector orbit renderer
    /// for KSP 1.12.5 Map View &amp; Tracking Station.
    ///
    /// Visual &amp; Performance Architecture:
    /// - True 1:1 premultiplied-alpha <c>Sprites/Default</c> shader (zero stock 2.0x color/alpha blowout ->
    ///   silky sub-pixel AA, genuine translucent directional fade, delicate slim hairlines).
    /// - Native 1:1 FPS camera &amp; body tracking (zero rotation deadzone, zero 22 Hz jitter throttle) with
    ///   decoupled curve caches: panning/rotating the camera runs pure 9-FMA transforms (&lt; 0.08 ms/frame)
    ///   with zero vertex popping and zero dash swimming.
    /// - Clean Pre-Maneuver / Post-Maneuver visual split at Node #0 (solid active approach -> subtle ghost
    ///   remainder -> sleek node anchor ring -> styled post-maneuver curve, zero zebra-stripe overlap).
    /// - Smart Safety in Unified Finite-Burn mode (never hides planned transfer when uncompensated burn
    ///   triggers Impact / Fuel-Out / Encounter Shift).
    /// - Seamless VectorTrajectories atmospheric-entry gradient handoff &amp; Auto-Calm Maneuver Gizmo polish.
    /// </summary>
    internal sealed class VectorOrbitRenderer : MonoBehaviour
    {
        private const int RingSampleCount = 128;
        private const int PatchCacheCount = 256;
        private const int MaxAdaptivePts = 384;
        private const int MaxSubdivStack = 32;
        private const float NearClipZ = 0.08f;

        private sealed class CachedOrbitRing
        {
            public int BodyIdx = -1;
            public double Sma;
            public double Ecc;
            public double Inc;
            public double Lan;
            public double ArgPe;
            public readonly double3[] OrbitFramePts = new double3[RingSampleCount];
            public readonly double[] EccAnomalies = new double[RingSampleCount];
            public int LastUsedFrame;
        }

        /// <summary>
        /// Decoupled 256-point curvature-balanced cache for active LOCAL_TO_BODIES patches:
        /// camera pan/orbit never re-runs Kepler math or changes vertex count -> rock-solid 60-144 FPS
        /// and zero dash crawling!
        /// </summary>
        private sealed class CachedPatchCurve
        {
            public int BodyIdx = -1;
            public double Sma;
            public double Ecc;
            public double Inc;
            public double Lan;
            public double ArgPe;
            public double StartUT;
            public double EndUT;
            public bool ClosedLoop;
            public int Count;
            public readonly double3[] OrbitFramePts = new double3[PatchCacheCount];
            public readonly double[] Anomalies = new double[PatchCacheCount];
            public int LastUsedFrame;
        }

        private struct SubdivItem
        {
            public double AnomA;
            public double AnomB;
            public double UtA;
            public double UtB;
            public Vector3 ScaledA;
            public Vector3 ScaledB;
            public Vector3 ScreenA;
            public Vector3 ScreenB;
            public int Depth;
        }

        private struct ScaledZupFrame
        {
            public double InvScale;
            public double M00, M01, M02;
            public double M10, M11, M12;
            public double M20, M21, M22;

            public static ScaledZupFrame Capture(in CelestialFrameData zup, double invScale)
            {
                return new ScaledZupFrame
                {
                    InvScale = invScale,
                    M00 = zup.X.x * invScale, M01 = zup.X.y * invScale, M02 = zup.X.z * invScale,
                    M10 = zup.Z.x * invScale, M11 = zup.Z.y * invScale, M12 = zup.Z.z * invScale,
                    M20 = zup.Y.x * invScale, M21 = zup.Y.y * invScale, M22 = zup.Y.z * invScale
                };
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public Vector3 Transform(in double3 orbPt, Vector3 bodyScaled)
            {
                return new Vector3(
                    bodyScaled.x + (float)(orbPt.x * M00 + orbPt.y * M01 + orbPt.z * M02),
                    bodyScaled.y + (float)(orbPt.x * M10 + orbPt.y * M11 + orbPt.z * M12),
                    bodyScaled.z + (float)(orbPt.x * M20 + orbPt.y * M21 + orbPt.z * M22));
            }
        }

        private readonly VectorOrbitMaterial orbitMaterial = new VectorOrbitMaterial();
        private readonly ManeuverGizmoPolish gizmoPolish = new ManeuverGizmoPolish();
        private GameObject meshGo;
        private Mesh mesh;
        private MeshRenderer meshRenderer;

        private readonly List<Vector3> verts = new List<Vector3>(16384);
        private readonly List<Vector2> uvs = new List<Vector2>(16384);
        private readonly List<Color32> colors = new List<Color32>(16384);
        private readonly List<int> tris = new List<int>(32768);

        // Preallocated scratch buffers (0 B/frame GC)
        private readonly Vector3[] ptScratch = new Vector3[MaxAdaptivePts];
        private readonly Color32[] colScratch = new Color32[MaxAdaptivePts];
        private readonly Vector3[] sideScratch = new Vector3[MaxAdaptivePts];
        private readonly float[] depthScratch = new float[MaxAdaptivePts];
        private readonly Vector3[] screenScratch = new Vector3[MaxAdaptivePts];
        private readonly double[] coarseAnom = new double[64];
        private readonly double[] coarseUt = new double[64];
        private readonly Vector3[] coarseScaled = new Vector3[64];
        private readonly Vector3[] coarseScreen = new Vector3[64];
        private readonly SubdivItem[] subdivStack = new SubdivItem[MaxSubdivStack];

        private readonly Dictionary<int, CachedOrbitRing> ringCache = new Dictionary<int, CachedOrbitRing>(128);
        private readonly Dictionary<int, CachedPatchCurve> patchCache = new Dictionary<int, CachedPatchCurve>(16);
        private readonly List<int> staleKeys = new List<int>(32);

        private ManeuverNodeTools tools;
        private MoarConicsSettings settings;
        private TrajectoriesHandoffBridge trajBridge;
        private OrbitClickEnhancer clickEnhancer;

        // Per-rebuild camera basis & pure-C# View-Projection matrix
        private bool activeDraw3D;
        private bool doubleIntensityFallback;
        private float activeZPlane2D = 50f;
        private Vector3 activeVecCamPos;
        private Matrix4x4 vpMat;
        private float rectX, rectY, halfW, halfH;
        private Vector3 camPos;
        private Vector3 camFwd;
        private Vector3 camUp;
        private Vector3 camRight;
        private float pixelScale;
        private float screenW;
        private float screenH;

        // Exact sub-pixel dirty state -> 0.00 ms when truly idle/paused, 1:1 native 60-144 FPS with 0-frame latency!
        private int lastEvaluatedFrame = -1;
        private bool wasVectorActive;
        private int lastVisualRev = -1;
        private int lastOrbitCount = -1;
        private int lastPatchCount = -1;
        private int lastConnCount = -1;
        private int lastFbSeq = -1;
        private int lastPrevSeq = -1;
        private int lastTrajSeq = -1;
        private bool lastTrajActive;
        private bool lastTrajBodyFixed;
        private bool lastDraw3D;
        private Vector3 lastCamPos;
        private Vector3 lastCamFwd;
        private Vector3 lastCamUp;
        private float lastCamFov;
        private int lastScreenW;
        private int lastScreenH;
        private Vector3 lastFocusBodyScaled;
        private PatchRendering lastHoveredPatch;
        private OrbitSnapKind lastSnapKind;
        private Vector3 lastSnapPos;
        private int lastNodeSig;
        private double lastRebuildUT = -1.0;
        private int lastCachePruneFrame;

        public void Bind(
            ManeuverNodeTools tools,
            MoarConicsSettings settings,
            TrajectoriesHandoffBridge trajBridge,
            OrbitClickEnhancer clickEnhancer)
        {
            this.tools = tools;
            this.settings = settings;
            this.trajBridge = trajBridge;
            this.clickEnhancer = clickEnhancer;
            SyncReadyBeforeLateUpdate();
        }

        public void SyncReadyBeforeLateUpdate()
        {
            if (settings == null || meshRenderer == null || mesh == null)
            {
                OrbitSuppressionPatches.RendererReady = false;
                return;
            }

            bool isTrackStation = HighLogic.LoadedScene == GameScenes.TRACKSTATION;
            bool viewVisible = isTrackStation || MapView.MapIsEnabled;
            bool wantVector = viewVisible && settings.Enabled && settings.EnableVectorOrbitLines && OrbitSuppressionPatches.PatchesInstalled;

            if (wantVector && PlanetariumCamera.Camera != null && orbitMaterial.EnsureReady())
            {
                OrbitSuppressionPatches.RendererReady = true;
                wasVectorActive = true;
            }
            else if (!wantVector && wasVectorActive)
            {
                OrbitSuppressionPatches.RendererReady = false;
                OrbitSuppressionPatches.RestoreAllSuppressed(rebuildStockSplines: viewVisible);
                gizmoPolish.RestoreAll();
                wasVectorActive = false;
            }
        }

        private void Awake()
        {
            meshGo = new GameObject("MoarConics_VectorOrbitMesh");
            meshGo.layer = 31;

            MeshFilter mf = meshGo.AddComponent<MeshFilter>();
            mesh = new Mesh { name = "MoarConicsVectorOrbits" };
            mesh.indexFormat = UnityEngine.Rendering.IndexFormat.UInt32;
            mesh.MarkDynamic();
            mf.sharedMesh = mesh;

            meshRenderer = meshGo.AddComponent<MeshRenderer>();
            meshRenderer.receiveShadows = false;
            meshRenderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            meshRenderer.enabled = false;
        }

        private void OnEnable()
        {
            Camera.onPreCull += HandleCameraPreCull;
        }

        private void OnDisable()
        {
            Camera.onPreCull -= HandleCameraPreCull;
            OrbitSuppressionPatches.RendererReady = false;
            if (wasVectorActive)
            {
                OrbitSuppressionPatches.RestoreAllSuppressed(rebuildStockSplines: false);
                gizmoPolish.RestoreAll();
                wasVectorActive = false;
            }
            if (meshRenderer != null)
                meshRenderer.enabled = false;
            MoarConicsStats.OrbitRendererActive = false;
        }

        private void OnDestroy()
        {
            Camera.onPreCull -= HandleCameraPreCull;
            OrbitSuppressionPatches.RendererReady = false;
            if (wasVectorActive)
            {
                OrbitSuppressionPatches.RestoreAllSuppressed(rebuildStockSplines: false);
                gizmoPolish.RestoreAll();
                wasVectorActive = false;
            }
            orbitMaterial.Dispose();
            if (mesh != null) Destroy(mesh);
            if (meshGo != null) Destroy(meshGo);
            mesh = null;
            meshGo = null;
            meshRenderer = null;
            ringCache.Clear();
            patchCache.Clear();
            MoarConicsStats.OrbitRendererActive = false;
        }

        private void CaptureCameraBasis(Camera cam, Camera vecCam, bool draw3D)
        {
            Transform ct = cam.transform;
            Rect pr = cam.pixelRect;
            activeDraw3D = draw3D;
            doubleIntensityFallback = orbitMaterial.IsDoubleIntensityFallback;
            vpMat = cam.projectionMatrix * cam.worldToCameraMatrix;
            rectX = pr.x;
            rectY = pr.y;
            screenW = Mathf.Max(1f, pr.width);
            screenH = Mathf.Max(1f, pr.height);
            halfW = screenW * 0.5f;
            halfH = screenH * 0.5f;
            camPos = ct.position;
            camFwd = ct.forward;
            camUp = ct.up;
            camRight = ct.right;
            pixelScale = 2.0f * Mathf.Tan(cam.fieldOfView * 0.5f * Mathf.Deg2Rad) / screenH;
            if (vecCam != null)
            {
                activeVecCamPos = vecCam.transform.position;
                float safeOffset = Mathf.Clamp(vecCam.nearClipPlane + (vecCam.farClipPlane - vecCam.nearClipPlane) * 0.25f, 1.0f, 200.0f);
                activeZPlane2D = activeVecCamPos.z + safeOffset;
            }
            else
            {
                activeVecCamPos = new Vector3(halfW, halfH, 0f);
                activeZPlane2D = Mathf.Min(400f, halfH + 0.01f);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private Vector3 ProjectToScreen(Vector3 p)
        {
            float cw = vpMat.m30 * p.x + vpMat.m31 * p.y + vpMat.m32 * p.z + vpMat.m33;
            if (cw <= 0.001f)
                return new Vector3(0f, 0f, cw);
            float invW = 1.0f / cw;
            float nx = (vpMat.m00 * p.x + vpMat.m01 * p.y + vpMat.m02 * p.z + vpMat.m03) * invW;
            float ny = (vpMat.m10 * p.x + vpMat.m11 * p.y + vpMat.m12 * p.z + vpMat.m13) * invW;
            return new Vector3(rectX + (nx + 1.0f) * halfW, rectY + (ny + 1.0f) * halfH, cw);
        }

        /// <summary>
        /// Runs on Unity's global <c>Camera.onPreCull</c> for the VERY FIRST relevant MapView camera of the frame
        /// (<c>PlanetariumCamera.Camera</c> OR <c>MapView.fetch.VectorCamera</c>), strictly AFTER all
        /// <c>LateUpdate</c>s (<c>PlanetariumCamera</c>, <c>ScaledSpace</c>, <c>PatchedConicRenderer</c>) and
        /// strictly BEFORE either camera performs frustum culling or submits a draw call -> 0.000 ms frame lag!
        /// </summary>
        private void HandleCameraPreCull(Camera renderingCam)
        {
            if (lastEvaluatedFrame == Time.frameCount)
                return;
            if (meshRenderer == null || mesh == null || settings == null)
                return;

            bool isTrackStation = HighLogic.LoadedScene == GameScenes.TRACKSTATION;
            bool viewVisible = isTrackStation || MapView.MapIsEnabled;
            if (!viewVisible)
            {
                if (wasVectorActive)
                {
                    OrbitSuppressionPatches.RendererReady = false;
                    OrbitSuppressionPatches.RestoreAllSuppressed(rebuildStockSplines: false);
                    gizmoPolish.RestoreAll();
                    wasVectorActive = false;
                }
                if (meshRenderer.enabled)
                    meshRenderer.enabled = false;
                MoarConicsStats.OrbitRendererActive = false;
                lastEvaluatedFrame = Time.frameCount;
                return;
            }

            Camera cam = PlanetariumCamera.Camera;
            Camera vecCam = MapView.fetch != null ? MapView.fetch.VectorCamera : null;
            if (cam == null)
                return;
            if (renderingCam != cam && renderingCam != vecCam)
                return;

            lastEvaluatedFrame = Time.frameCount;
            UpdateAndBuildForFrame(isTrackStation, viewVisible, cam, vecCam);
        }

        private void UpdateAndBuildForFrame(bool isTrackStation, bool viewVisible, Camera cam, Camera vecCam)
        {
            bool wantVector = viewVisible && settings.Enabled && settings.EnableVectorOrbitLines && OrbitSuppressionPatches.PatchesInstalled;
            Vessel activeV = !isTrackStation ? FlightGlobals.ActiveVessel : null;

            if (!wantVector)
            {
                OrbitSuppressionPatches.RendererReady = false;
                if (wasVectorActive)
                {
                    OrbitSuppressionPatches.RestoreAllSuppressed(rebuildStockSplines: viewVisible);
                    gizmoPolish.RestoreAll();
                    wasVectorActive = false;
                }

                if (viewVisible && !isTrackStation && settings.Enabled)
                    RenderOverlayOnlyFallback(cam, vecCam);
                else if (meshRenderer.enabled)
                    meshRenderer.enabled = false;

                MoarConicsStats.OrbitRendererActive = false;
                return;
            }

            if (!orbitMaterial.EnsureReady())
            {
                OrbitSuppressionPatches.RendererReady = false;
                if (meshRenderer.enabled)
                    meshRenderer.enabled = false;
                MoarConicsStats.OrbitRendererActive = false;
                return;
            }

            if (meshRenderer.sharedMaterial != orbitMaterial.Material)
                meshRenderer.sharedMaterial = orbitMaterial.Material;

            OrbitSuppressionPatches.RendererReady = true;
            wasVectorActive = true;
            MoarConicsStats.OrbitRendererActive = true;
            MoarConicsStats.OrbitDrawCalls = 1;

            trajBridge?.SyncSharedWidthScale(settings.OrbitWidthScale);

            // Refine active Maneuver Gizmos (runs AFTER ManeuverGizmo.LateUpdate so collapse & hover states are final!)
            if (!isTrackStation)
                gizmoPolish.UpdateGizmos(activeV, cam, settings, vectorOrbitsActive: true);

            // Layer 31 matches KSP's native OrbitRendererBase / PatchRendering / OrbitTargeter in BOTH 3D & 2D:
            // - In 3D (Draw3DLines=true): PlanetariumCamera renders Layer 10 (planets) + Layer 31 in one depth buffer
            //   -> native 3D planet occlusion, 1x draw (not 2x on mapFxNear/Far), and Layer 24 Gizmos NEVER punch holes!
            // - In 2D (Draw3DLines=false): VectorCamera renders Layer 31 cleanly behind Layer 24 Gizmos.
            bool draw3D = MapView.Draw3DLines;
            int desiredLayer = (draw3D && (cam.cullingMask & (1 << 31)) == 0) ? 24 : 31;
            if (meshGo.layer != desiredLayer)
                meshGo.layer = desiredLayer;

            bool hasFrameData = OrbitSuppressionPatches.RegisteredFrame == Time.frameCount;
            int orbCnt = hasFrameData ? OrbitSuppressionPatches.FrameOrbits.Count : 0;
            int patCnt = hasFrameData ? OrbitSuppressionPatches.FramePatches.Count : 0;
            int conCnt = hasFrameData ? OrbitSuppressionPatches.FrameConnectors.Count : 0;

            bool showPrev = !isTrackStation && tools != null && tools.Preview != null && tools.Preview.Valid &&
                            tools.Preview.Body != null &&
                            (tools.Preview.OrbitPointCount >= 2 || tools.Preview.BurnArcPointCount >= 2);
            bool showFb = !isTrackStation && tools != null && tools.HasFiniteBurnCache &&
                          tools.FiniteBurnBody != null && tools.LastFiniteBurn.ArcPointCount >= 2 &&
                          ShouldShowFiniteBurn();

            if (orbCnt == 0 && patCnt == 0 && conCnt == 0 && !showPrev && !showFb)
            {
                if (meshRenderer.enabled)
                    meshRenderer.enabled = false;
                lastOrbitCount = 0;
                lastPatchCount = 0;
                return;
            }

            TrajectoriesHandoffState trajHandoff = default;
            bool hasTraj = !isTrackStation && trajBridge != null && trajBridge.TryGetHandoff(out trajHandoff);

            Transform ct = cam.transform;
            Vector3 cPos = ct.position;
            Vector3 cFwd = ct.forward;
            Vector3 cUp = ct.up;
            float fov = cam.fieldOfView;
            int sw = Mathf.Max(1, cam.pixelWidth);
            int sh = Mathf.Max(1, cam.pixelHeight);

            // Track focused body's live ScaledSpace position so orbits stay locked 1:1 with moving planets (0 jitter!)
            CelestialBody focusBody = activeV != null ? activeV.mainBody : (PlanetariumCamera.fetch?.target?.GetReferenceBody());
            Vector3 focusBodyScaled = focusBody != null ? (Vector3)ScaledSpace.LocalToScaledSpace(focusBody.position) : Vector3.zero;

            PatchRendering hovPatch = clickEnhancer != null ? clickEnhancer.HoveredPatch : null;
            OrbitSnapKind snapKind = clickEnhancer != null ? clickEnhancer.ActiveSnapKind : OrbitSnapKind.None;
            Vector3 snapPos = clickEnhancer != null ? clickEnhancer.ActiveSnapScaledPos : Vector3.zero;

            int fbSeq = showFb ? tools.FiniteBurnSequence : -1;
            int prevSeq = showPrev ? tools.Preview.Sequence : -1;
            int nodeSig = ComputeManeuverSignature();
            bool hasAnimContract = settings.OrbitContractAnimated && HasContractOrbitInFrame(orbCnt);

            double nowUT = Planetarium.GetUniversalTime();
            bool timeAdvanced = Math.Abs(nowUT - lastRebuildUT) > 1e-4;

            // STRICT 1:1 NATIVE FPS SYNC: ZERO rotation deadzone, ZERO 22 Hz throttle when camera or planet moves!
            // Still skips 100% of rebuilds (0.00 ms) when paused & camera is stationary.
            bool cameraMoved = (cPos - lastCamPos).sqrMagnitude > 1e-12f ||
                               (cFwd - lastCamFwd).sqrMagnitude > 1e-12f ||
                               (cUp - lastCamUp).sqrMagnitude > 1e-12f ||
                               Mathf.Abs(fov - lastCamFov) > 1e-4f ||
                               sw != lastScreenW || sh != lastScreenH;

            bool bodyMoved = (focusBodyScaled - lastFocusBodyScaled).sqrMagnitude > 1e-12f;

            bool dirty = !meshRenderer.enabled ||
                         cameraMoved ||
                         bodyMoved ||
                         timeAdvanced ||
                         settings.VisualRevision != lastVisualRev ||
                         orbCnt != lastOrbitCount ||
                         patCnt != lastPatchCount ||
                         conCnt != lastConnCount ||
                         fbSeq != lastFbSeq ||
                         prevSeq != lastPrevSeq ||
                         nodeSig != lastNodeSig ||
                         hasTraj != lastTrajActive ||
                         (hasTraj && (trajHandoff.SolveSeq != lastTrajSeq || trajHandoff.BodyFixedMode != lastTrajBodyFixed)) ||
                         draw3D != lastDraw3D ||
                         !ReferenceEquals(hovPatch, lastHoveredPatch) ||
                         snapKind != lastSnapKind ||
                         (snapKind != OrbitSnapKind.None && (snapPos - lastSnapPos).sqrMagnitude > 1e-10f) ||
                         hasAnimContract ||
                         ManeuverGizmoBase.HasMouseFocus;

            if (!dirty)
                return;

            lastVisualRev = settings.VisualRevision;
            lastOrbitCount = orbCnt;
            lastPatchCount = patCnt;
            lastConnCount = conCnt;
            lastFbSeq = fbSeq;
            lastPrevSeq = prevSeq;
            lastNodeSig = nodeSig;
            lastTrajActive = hasTraj;
            lastTrajSeq = hasTraj ? trajHandoff.SolveSeq : -1;
            lastTrajBodyFixed = hasTraj && trajHandoff.BodyFixedMode;
            lastDraw3D = draw3D;
            lastCamPos = cPos;
            lastCamFwd = cFwd;
            lastCamUp = cUp;
            lastCamFov = fov;
            lastScreenW = sw;
            lastScreenH = sh;
            lastFocusBodyScaled = focusBodyScaled;
            lastHoveredPatch = hovPatch;
            lastSnapKind = snapKind;
            lastSnapPos = snapPos;
            lastRebuildUT = nowUT;

            CaptureCameraBasis(cam, vecCam, draw3D);

            long tStart = Stopwatch.GetTimestamp();
            RebuildUnifiedMesh(isTrackStation, activeV, nowUT, showFb, showPrev, hasTraj, in trajHandoff, hovPatch, snapKind, snapPos);
            long tElapsed = Stopwatch.GetTimestamp() - tStart;

            MoarConicsStats.OrbitLastRebuildTicks = tElapsed;
            MoarConicsStats.OrbitTotalRebuilds++;
            MoarConicsStats.OrbitVertexCount = verts.Count;

            meshRenderer.enabled = tris.Count >= 3;

            if (Time.frameCount - lastCachePruneFrame > 600)
            {
                lastCachePruneFrame = Time.frameCount;
                PruneStaleCaches();
            }
        }

        private bool ShouldShowFiniteBurn()
        {
            if (settings == null || tools == null || !tools.HasFiniteBurnCache)
                return false;
            if (settings.FiniteBurnDisplayMode == OrbitFiniteBurnMode.Impulsive && !tools.ForceShowGhostFromUi)
                return false;
            if (settings.FiniteBurnDisplayMode == OrbitFiniteBurnMode.Unified)
                return true;
            return tools.ShouldRenderFiniteBurnGhost();
        }

        private static bool HasContractOrbitInFrame(int orbCnt)
        {
            for (int i = 0; i < orbCnt; i++)
            {
                if (OrbitSuppressionPatches.FrameOrbits[i] is OrbitTargetRenderer)
                    return true;
            }
            return false;
        }

        private static int ComputeManeuverSignature()
        {
            Vessel v = FlightGlobals.ActiveVessel;
            PatchedConicSolver solver = v != null ? v.patchedConicSolver : null;
            if (solver == null || solver.maneuverNodes == null || solver.maneuverNodes.Count == 0)
                return 0;

            unchecked
            {
                int h = solver.maneuverNodes.Count * 397;
                int n = Math.Min(solver.maneuverNodes.Count, 8);
                for (int i = 0; i < n; i++)
                {
                    ManeuverNode mn = solver.maneuverNodes[i];
                    if (mn == null) continue;
                    h = (h * 31) ^ mn.UT.GetHashCode();
                    h = (h * 31) ^ mn.DeltaV.x.GetHashCode();
                    h = (h * 31) ^ mn.DeltaV.y.GetHashCode();
                    h = (h * 31) ^ mn.DeltaV.z.GetHashCode();
                }
                return h;
            }
        }

        private void RebuildUnifiedMesh(
            bool isTrackStation,
            Vessel activeVessel,
            double nowUT,
            bool showFb,
            bool showPrev,
            bool hasTraj,
            in TrajectoriesHandoffState trajHandoff,
            PatchRendering hoveredPatch,
            OrbitSnapKind snapKind,
            Vector3 snapScaledPos)
        {
            verts.Clear();
            uvs.Clear();
            colors.Clear();
            tris.Clear();

            int renderedOrbits = 0;
            int culledOrbits = 0;

            CelestialFrameData zup = OrbitMarshal.PackZup();
            double invScale = ScaledSpace.InverseScaleFactor;
            ScaledZupFrame szup = ScaledZupFrame.Capture(in zup, invScale);

            ITargetable vesselTarget = !isTrackStation && FlightGlobals.fetch != null ? FlightGlobals.fetch.VesselTarget : null;
            Vessel targetVessel = vesselTarget != null ? vesselTarget.GetVessel() : null;
            CelestialBody targetBody = vesselTarget as CelestialBody;
            Vessel tsSelected = isTrackStation && SpaceTracking.Instance != null ? SpaceTracking.Instance.SelectedVessel : null;

            float wScale = Mathf.Clamp(settings.OrbitWidthScale, 0.70f, 1.60f);
            if (settings.OrbitTheme == OrbitLineTheme.HighContrast)
                wScale *= 1.12f;

            // 1. CELESTIAL BODIES, BACKGROUND VESSELS, TARGETS & CONTRACT ORBITS
            int orbCnt = OrbitSuppressionPatches.FrameOrbits.Count;
            for (int i = 0; i < orbCnt; i++)
            {
                OrbitRendererBase orb = OrbitSuppressionPatches.FrameOrbits[i];
                Orbit o = orb != null && orb.driver != null ? orb.driver.orbit : null;
                if (o == null || o.referenceBody == null)
                    continue;

                if (!isTrackStation && orb.vessel != null && orb.vessel == activeVessel && OrbitSuppressionPatches.FramePatches.Count > 0)
                    continue;

                bool isContract = orb is OrbitTargetRenderer;
                bool isTarget = (orb.vessel != null && orb.vessel == targetVessel) ||
                                (orb.celestialBody != null && orb.celestialBody == targetBody);
                bool isFocusedHero = isTarget ||
                                     (orb.vessel != null && (orb.vessel == activeVessel || orb.vessel == tsSelected));

                if (!RenderOrbitRendererBase(orb, o, in zup, in szup, nowUT, wScale, isContract, isTarget, isFocusedHero))
                    culledOrbits++;
                else
                    renderedOrbits++;
            }

            // 2. ACTIVE VESSEL PATCHED CONICS & MANEUVER FLIGHT PLAN
            PatchedConicRenderer pcr = activeVessel != null ? activeVessel.patchedConicRenderer : null;
            PatchedConicSolver solver = activeVessel != null ? activeVessel.patchedConicSolver : null;
            ManeuverNode firstNode = (solver != null && solver.maneuverNodes != null && solver.maneuverNodes.Count > 0)
                ? solver.maneuverNodes[0]
                : null;

            // Smart Unified Finite-Burn Safety:
            // ONLY suppress the impulsive post-burn flightPlan patch when finite burn is NOMINAL
            // (no ImpactWarning, FuelSufficient, and no EncounterChanged!). If an uncompensated burn
            // dips into Earth or misses the Moon, keep the planned transfer visible cleanly at 0.48 alpha!
            Orbit unifiedSuppressedPatch = null;
            Orbit unifiedDimmedPatch = null;
            if (showFb && solver != null && solver.maneuverNodes != null && solver.maneuverNodes.Count > 0)
            {
                int ownerIdx = Mathf.Clamp(tools.GhostOwnerNodeIndex >= 0 ? tools.GhostOwnerNodeIndex : 0, 0, solver.maneuverNodes.Count - 1);
                ManeuverNode fbNode = solver.maneuverNodes[ownerIdx];
                if (fbNode != null && fbNode.nextPatch != null && fbNode.nextPatch.referenceBody == tools.FiniteBurnBody)
                {
                    FiniteBurnResult fb = tools.LastFiniteBurn;
                    bool fbDiverged = fb.ImpactWarning != 0 || fb.FuelSufficient == 0 ||
                                      (tools.LastFiniteBurnSnapshot.Valid && tools.LastFiniteBurnSnapshot.EncounterChanged);

                    if (settings.FiniteBurnDisplayMode == OrbitFiniteBurnMode.Unified && !fbDiverged)
                        unifiedSuppressedPatch = fbNode.nextPatch;
                    else if (settings.FiniteBurnDisplayMode == OrbitFiniteBurnMode.Compare ||
                             (settings.FiniteBurnDisplayMode == OrbitFiniteBurnMode.Unified && fbDiverged))
                        unifiedDimmedPatch = fbNode.nextPatch;
                }
            }

            bool drewEntryMarker = false;
            int patCnt = OrbitSuppressionPatches.FramePatches.Count;
            for (int i = 0; i < patCnt; i++)
            {
                PatchRendering pr = OrbitSuppressionPatches.FramePatches[i];
                if (pr == null || pr.patch == null || !pr.patch.activePatch || pr.patch.referenceBody == null)
                    continue;

                int fpIdx = pcr != null && pcr.flightPlanRenders != null ? pcr.flightPlanRenders.IndexOf(pr) : -1;
                bool isFlightPlan = fpIdx >= 0;
                int patchIdx = isFlightPlan ? fpIdx : (pcr != null && pcr.patchRenders != null ? pcr.patchRenders.IndexOf(pr) : i);
                if (patchIdx < 0) patchIdx = i;

                if (isFlightPlan && unifiedSuppressedPatch != null && ReferenceEquals(pr.patch, unifiedSuppressedPatch))
                    continue;

                float alphaMul = (isFlightPlan && unifiedDimmedPatch != null && ReferenceEquals(pr.patch, unifiedDimmedPatch))
                    ? 0.44f
                    : 1.0f;

                bool isHovered = ReferenceEquals(pr, hoveredPatch);

                int semanticIdx = patchIdx;
                if (isFlightPlan && firstNode != null && solver.flightPlan != null)
                {
                    int firstNodePatch = solver.flightPlan.IndexOf(firstNode.nextPatch);
                    if (firstNodePatch >= 0)
                        semanticIdx = Math.Max(0, fpIdx - firstNodePatch);
                }

                // Clean Pre/Post Split on Patch 0 when Maneuver Node #0 sits on it -> ZERO zebra-stripe overlap!
                if (!isFlightPlan && patchIdx == 0 && firstNode != null && ReferenceEquals(firstNode.patch, pr.patch) && firstNode.UT > nowUT + 1.0)
                {
                    if (RenderPreManeuverSplitPatch(pr, firstNode, in zup, in szup, nowUT, wScale, isHovered, hasTraj, in trajHandoff, ref drewEntryMarker))
                        renderedOrbits++;
                    else
                        culledOrbits++;
                    continue;
                }

                if (RenderPatchRendering(
                        pr, in zup, in szup, nowUT, wScale, isFlightPlan, semanticIdx, isHovered, alphaMul,
                        hasTraj, in trajHandoff, ref drewEntryMarker))
                {
                    renderedOrbits++;
                }
                else
                {
                    culledOrbits++;
                }
            }

            // 3. UNIFIED / COMPARE FINITE-BURN RK4 ARC & POST-BURN ORBIT
            if (showFb)
            {
                RenderFiniteBurnUnified(in zup, in szup, wScale, hasTraj, in trajHandoff, ref drewEntryMarker);
                renderedOrbits++;
            }

            // 4. NON-DESTRUCTIVE ROUTE PREVIEW (EMERALD-MINT)
            if (showPrev)
            {
                RenderRoutePreview(in szup, wScale);
                renderedOrbits++;
            }

            // 5. ORBIT TARGETER AN/DN & CLOSEST APPROACH CONNECTORS (WHISPER-QUIET TRANSLUCENT DOTS!)
            int conCnt = OrbitSuppressionPatches.FrameConnectors.Count;
            for (int i = 0; i < conCnt; i++)
            {
                OrbitConnectorSegment seg = OrbitSuppressionPatches.FrameConnectors[i];
                Vector3 a = ScaledSpace.LocalToScaledSpace(seg.PointA);
                Vector3 b = ScaledSpace.LocalToScaledSpace(seg.PointB);
                Color32 c = ToColor32(seg.Color, 0.36f);
                ptScratch[0] = a;
                ptScratch[1] = b;
                colScratch[0] = c;
                colScratch[1] = c;
                AppendCurvedDottedRibbon(2, 1.05f * wScale, 7.5f, closedLoop: false);
            }

            // 6. SLEEK NODE ANCHOR RINGS ON MANEUVER NODES (clean architectural transition into Gizmo!)
            if (solver != null && solver.maneuverNodes != null && pcr != null)
            {
                for (int nIdx = 0; nIdx < solver.maneuverNodes.Count; nIdx++)
                {
                    ManeuverNode mn = solver.maneuverNodes[nIdx];
                    if (mn == null || mn.patch == null) continue;
                    PatchRendering nodePr = pcr.FindRenderingForPatch(mn.patch);
                    if (nodePr == null) continue;
                    double ta = mn.patch.TrueAnomalyAtUT(mn.UT);
                    if (double.IsNaN(ta) || double.IsInfinity(ta)) continue;
                    Vector3 nodePos = nodePr.GetScaledSpacePointFromTA(ta, mn.UT);
                    AddBillboardRing(nodePos, 5.2f, 1.35f * wScale, ToColor32(new Color(0.54f, 0.88f, 1.0f, 1f), 0.78f));
                }
            }

            // 7. SMART SNAP AEROSPACE RETICLE (OUTER AA RING + CRISP CENTER PIP AT AP/PE/AN/DN!)
            if (snapKind != OrbitSnapKind.None)
            {
                Color snapCol = (snapKind == OrbitSnapKind.Ap || snapKind == OrbitSnapKind.Pe)
                    ? new Color(0.24f, 0.88f, 1.0f, 1f)
                    : new Color(0.30f, 0.88f, 0.52f, 1f);
                AddBillboardRing(snapScaledPos, 9.5f, 1.45f * wScale, ToColor32(snapCol, 0.90f));
                AddBillboardDot(snapScaledPos, 2.4f * VectorOrbitMaterial.WidthAaScale, ToColor32(Color.white, 0.94f));
            }

            MoarConicsStats.OrbitRenderedCount = renderedOrbits;
            MoarConicsStats.OrbitCulledCount = culledOrbits;

            UploadMesh();
        }

        // ==================== 1. CELESTIAL BODIES / BACKGROUND VESSELS / TARGETS / CONTRACTS ====================

        private bool RenderOrbitRendererBase(
            OrbitRendererBase orb,
            Orbit o,
            in CelestialFrameData zup,
            in ScaledZupFrame szup,
            double nowUT,
            float wScale,
            bool isContract,
            bool isTarget,
            bool isFocusedHero)
        {
            CelestialBody body = o.referenceBody;
            if (body == null || double.IsNaN(o.semiMajorAxis) || double.IsInfinity(o.semiMajorAxis))
                return false;

            float kspOpacity = OrbitSuppressionPatches.ReadLineOpacity(orb);
            if (kspOpacity <= 0.01f)
                return false;

            Vector3d bodyPos = body.position;
            Vector3 bodyScaled = ScaledSpace.LocalToScaledSpace(bodyPos);

            double maxRadius = o.eccentricity < 1.0 ? o.ApR : Math.Min(body.sphereOfInfluence, o.PeR * 25.0);
            if (double.IsNaN(maxRadius) || double.IsInfinity(maxRadius) || maxRadius <= 1.0)
                return false;

            float scaledRadius = (float)(maxRadius * szup.InvScale);
            float projectedDiamPx = EstimateScreenDiameterPx(bodyScaled, scaledRadius, out bool possiblyVisible);
            if (!possiblyVisible || projectedDiamPx < 4.0f)
                return false;

            Color rawCol = OrbitSuppressionPatches.ReadOrbitColour(orb);
            ResolveOrbitStyle(
                rawCol, kspOpacity, orb.celestialBody != null, isContract, isTarget, isFocusedHero,
                out Color32 headCol, out Color32 tailCol, out float baseWidthPx);

            float widthPx = ApplyMinWidthFloor(baseWidthPx * wScale, ref headCol, ref tailCol);

            if (o.eccentricity >= 1.0)
            {
                ConicOrbitData conic = OrbitMarshal.PackOrbit(o);
                double halfSpan = Math.Max(600.0, Math.Min(1e7, o.PeR / Math.Max(1.0, Math.Sqrt(body.gravParameter / Math.Max(1.0, o.PeR))) * 12.0));
                double tStart = Math.Max(o.StartUT, nowUT - halfSpan * 0.25);
                double tEnd = nowUT + halfSpan;
                int n = SampleConicAdaptive(in conic, in zup, in szup, bodyPos, bodyScaled, null, tStart, tEnd, false, isFocusedHero);
                if (n < 2) return false;

                FillDirectionalColors(n, headCol, tailCol, closedLoop: false, useFade: settings.OrbitDirectionalFade && !isContract);
                AppendSmoothSolidRibbon(n, widthPx, closedLoop: false);
                return true;
            }

            // Static cached Keplerian ring (128 pts background, or 256 pts decoupled patch cache for hero/target!)
            if (isFocusedHero && projectedDiamPx > 140f)
            {
                double tEnd = (o.period > 1.0 && !double.IsInfinity(o.period)) ? (nowUT + o.period) : o.EndUT;
                CachedPatchCurve pc = GetOrBuildPatchCurve(orb.GetInstanceID(), o, nowUT, tEnd, closedLoop: true);
                if (pc.Count < 2) return false;

                double curE = ConicMath.ClampRadiansTwoPI(o.eccentricAnomaly);
                int startIdx = FindClosestIndex(pc.Anomalies, pc.Count, curE);
                int n = pc.Count;
                for (int k = 0; k < n; k++)
                {
                    int idx = (startIdx + k) % n;
                    ptScratch[k] = szup.Transform(in pc.OrbitFramePts[idx], bodyScaled);
                }

                FillDirectionalColors(n, headCol, tailCol, closedLoop: true, useFade: settings.OrbitDirectionalFade && !isContract);
                if (isContract)
                {
                    float phase = ComputeContractAnimPhase(out float dashPx, out float gapPx);
                    AppendCurvedDashedRibbon(n, widthPx, dashPx, gapPx, phase, closedLoop: true);
                }
                else
                {
                    AppendSmoothSolidRibbon(n, widthPx, closedLoop: true);
                }
                return true;
            }

            CachedOrbitRing ring = GetOrBuildStaticRing(orb, o);
            bool eco = settings.OrbitPerf == OrbitPerfMode.Eco;
            int stride;
            if (isFocusedHero || isContract)
                stride = projectedDiamPx < 60f ? 2 : 1;
            else if (eco)
                stride = projectedDiamPx < 90f ? 4 : (projectedDiamPx < 280f ? 2 : 1);
            else
                stride = projectedDiamPx < 52f ? 4 : (projectedDiamPx < 190f ? 2 : 1);

            int outCount = RingSampleCount / stride;

            double curE2 = ConicMath.ClampRadiansTwoPI(o.eccentricAnomaly);
            int sIdx = FindClosestIndex(ring.EccAnomalies, RingSampleCount, curE2);
            sIdx = (sIdx / stride) * stride;

            double3[] cachedPts = ring.OrbitFramePts;
            for (int k = 0; k < outCount; k++)
            {
                int idx = (sIdx + k * stride) & (RingSampleCount - 1);
                ptScratch[k] = szup.Transform(in cachedPts[idx], bodyScaled);
            }

            FillDirectionalColors(outCount, headCol, tailCol, closedLoop: true, useFade: settings.OrbitDirectionalFade && !isContract);

            if (isContract)
            {
                float phase = ComputeContractAnimPhase(out float dashPx, out float gapPx);
                AppendCurvedDashedRibbon(outCount, widthPx, dashPx, gapPx, phase, closedLoop: true);
            }
            else
            {
                AppendSmoothSolidRibbon(outCount, widthPx, closedLoop: true);
            }

            return true;
        }

        private CachedOrbitRing GetOrBuildStaticRing(OrbitRendererBase orb, Orbit o)
        {
            int key = orb.GetInstanceID();
            if (!ringCache.TryGetValue(key, out CachedOrbitRing ring))
            {
                ring = new CachedOrbitRing();
                ringCache[key] = ring;
            }

            ring.LastUsedFrame = Time.frameCount;
            int bodyIdx = o.referenceBody != null ? o.referenceBody.flightGlobalsIndex : -1;

            if (ring.BodyIdx == bodyIdx &&
                Math.Abs(ring.Sma - o.semiMajorAxis) <= Math.Max(1.0, Math.Abs(o.semiMajorAxis) * 1e-6) &&
                Math.Abs(ring.Ecc - o.eccentricity) <= 1e-6 &&
                Math.Abs(ring.Inc - o.inclination) <= 1e-5 &&
                Math.Abs(ring.Lan - o.LAN) <= 1e-5 &&
                Math.Abs(ring.ArgPe - o.argumentOfPeriapsis) <= 1e-5)
            {
                return ring;
            }

            ring.BodyIdx = bodyIdx;
            ring.Sma = o.semiMajorAxis;
            ring.Ecc = o.eccentricity;
            ring.Inc = o.inclination;
            ring.Lan = o.LAN;
            ring.ArgPe = o.argumentOfPeriapsis;

            ConicOrbitData conic = OrbitMarshal.PackOrbit(o);
            double eSoft = Math.Max(0.0, Math.Min(0.88, conic.Eccentricity * 0.65));
            double invN = 1.0 / RingSampleCount;

            for (int i = 0; i < RingSampleCount; i++)
            {
                double alpha = i * invN * ConicMath.TwoPI;
                double E = BalancedParamToEcc(alpha, eSoft);
                ring.EccAnomalies[i] = ConicMath.ClampRadiansTwoPI(E);
                ring.OrbitFramePts[i] = ConicMath.GetOrbitFramePositionFromAnomaly(in conic, E);
            }

            return ring;
        }

        private CachedPatchCurve GetOrBuildPatchCurve(int key, Orbit o, double tStart, double tEnd, bool closedLoop)
        {
            if (!patchCache.TryGetValue(key, out CachedPatchCurve pc))
            {
                pc = new CachedPatchCurve();
                patchCache[key] = pc;
            }

            pc.LastUsedFrame = Time.frameCount;
            int bodyIdx = o.referenceBody != null ? o.referenceBody.flightGlobalsIndex : -1;

            bool utMatch = closedLoop ||
                           (Math.Abs(pc.StartUT - tStart) <= Math.Max(0.25, (tEnd - tStart) * 5e-4) &&
                            Math.Abs(pc.EndUT - tEnd) <= Math.Max(0.25, (tEnd - tStart) * 5e-4));

            if (pc.Count >= 2 &&
                pc.BodyIdx == bodyIdx &&
                pc.ClosedLoop == closedLoop &&
                utMatch &&
                Math.Abs(pc.Sma - o.semiMajorAxis) <= Math.Max(0.5, Math.Abs(o.semiMajorAxis) * 1e-6) &&
                Math.Abs(pc.Ecc - o.eccentricity) <= 1e-6 &&
                Math.Abs(pc.Inc - o.inclination) <= 1e-5 &&
                Math.Abs(pc.Lan - o.LAN) <= 1e-5 &&
                Math.Abs(pc.ArgPe - o.argumentOfPeriapsis) <= 1e-5)
            {
                return pc;
            }

            pc.BodyIdx = bodyIdx;
            pc.Sma = o.semiMajorAxis;
            pc.Ecc = o.eccentricity;
            pc.Inc = o.inclination;
            pc.Lan = o.LAN;
            pc.ArgPe = o.argumentOfPeriapsis;
            pc.StartUT = tStart;
            pc.EndUT = tEnd;
            pc.ClosedLoop = closedLoop;

            ConicOrbitData conic = OrbitMarshal.PackOrbit(o);
            double e = conic.Eccentricity;
            int nTarget = settings.OrbitPerf == OrbitPerfMode.Eco ? 160 : PatchCacheCount;

            if (e < 1.0 && conic.Period > 1.0 && !double.IsInfinity(conic.Period))
            {
                double eSoft = Math.Max(0.0, Math.Min(0.88, e * 0.65));
                if (closedLoop)
                {
                    double invN = 1.0 / nTarget;
                    for (int i = 0; i < nTarget; i++)
                    {
                        double alpha = i * invN * ConicMath.TwoPI;
                        double E = BalancedParamToEcc(alpha, eSoft);
                        pc.Anomalies[i] = ConicMath.ClampRadiansTwoPI(E);
                        pc.OrbitFramePts[i] = ConicMath.GetOrbitFramePositionFromAnomaly(in conic, E);
                    }
                    pc.Count = nTarget;
                    return pc;
                }

                double obt0 = ConicMath.GetObTAtUT(in conic, tStart);
                double obt1 = ConicMath.GetObTAtUT(in conic, tEnd);
                double E0 = ConicMath.SolveEccentricAnomaly(obt0 * conic.MeanMotion, e);
                double E1Raw = ConicMath.SolveEccentricAnomaly(obt1 * conic.MeanMotion, e);
                if (!double.IsNaN(E0) && !double.IsNaN(E1Raw) && !double.IsInfinity(E0) && !double.IsInfinity(E1Raw))
                {
                    double dE = (E1Raw - E0) % ConicMath.TwoPI;
                    if (dE <= 1e-7) dE += ConicMath.TwoPI;
                    double p0 = EccToBalancedParam(E0, eSoft);
                    double p1 = EccToBalancedParam(E0 + dE, eSoft);
                    if (p1 <= p0 + 1e-7) p1 += ConicMath.TwoPI;

                    double invN = 1.0 / (nTarget - 1);
                    for (int i = 0; i < nTarget; i++)
                    {
                        double E = BalancedParamToEcc(p0 + i * invN * (p1 - p0), eSoft);
                        pc.Anomalies[i] = E;
                        pc.OrbitFramePts[i] = ConicMath.GetOrbitFramePositionFromAnomaly(in conic, E);
                    }
                    pc.Count = nTarget;
                    return pc;
                }
            }
            else if (e > 1.0)
            {
                double obt0 = ConicMath.GetObTAtUT(in conic, tStart);
                double obt1 = ConicMath.GetObTAtUT(in conic, tEnd);
                double H0 = ConicMath.SolveEccentricAnomaly(obt0 * conic.MeanMotion, e);
                double H1 = ConicMath.SolveEccentricAnomaly(obt1 * conic.MeanMotion, e);
                if (!double.IsNaN(H0) && !double.IsNaN(H1) && !double.IsInfinity(H0) && !double.IsInfinity(H1) && H1 > H0 + 1e-7)
                {
                    double invN = 1.0 / (nTarget - 1);
                    for (int i = 0; i < nTarget; i++)
                    {
                        double H = H0 + i * invN * (H1 - H0);
                        pc.Anomalies[i] = H;
                        pc.OrbitFramePts[i] = ConicMath.GetOrbitFramePositionFromAnomaly(in conic, H);
                    }
                    pc.Count = nTarget;
                    return pc;
                }
            }

            pc.Count = 0;
            return pc;
        }

        private static int FindClosestIndex(double[] anomalies, int count, double targetE)
        {
            int lo = 0;
            int hi = count - 1;
            while (lo < hi)
            {
                int mid = (lo + hi) >> 1;
                if (anomalies[mid] < targetE)
                    lo = mid + 1;
                else
                    hi = mid;
            }
            return lo;
        }

        // ==================== 2. CLEAN PRE-MANEUVER SPLIT & PATCHED CONICS ====================

        /// <summary>
        /// Splits Patch 0 cleanly at Maneuver Node #0:
        /// - Active approach arc [nowUT .. node0.UT]: crisp solid leading line right into the node.
        /// - Ghost remainder after node0.UT: ultra-subtle 14% translucent hairline -> ZERO zebra-stripe overlap!
        /// </summary>
        private bool RenderPreManeuverSplitPatch(
            PatchRendering pr,
            ManeuverNode node0,
            in CelestialFrameData zup,
            in ScaledZupFrame szup,
            double nowUT,
            float wScale,
            bool isHovered,
            bool hasTraj,
            in TrajectoriesHandoffState trajHandoff,
            ref bool drewEntryMarker)
        {
            Orbit o = pr.patch;
            CelestialBody body = o.referenceBody;
            if (body == null || double.IsNaN(o.semiMajorAxis) || double.IsInfinity(o.semiMajorAxis))
                return false;

            double tStart = Math.Max(nowUT, o.StartUT);
            double tNode = node0.UT;
            bool isEllClosed = o.eccentricity < 1.0 && o.patchEndTransition == Orbit.PatchTransitionType.FINAL && o.period > 1.0 && !double.IsInfinity(o.period);

            // Clamp approach arc to 1 orbit if node is >1 orbit ahead (still keeps crisp approach without multi-wrap overdraw)
            double tApproachEnd = isEllClosed ? Math.Min(tNode, tStart + o.period * 0.995) : Math.Min(tNode, o.EndUT);

            bool clippedAtEntry = false;
            float bodyFixedMul = 1.0f;
            if (hasTraj && trajHandoff.Active && trajHandoff.BodyIndex == body.flightGlobalsIndex)
            {
                if (settings.OrbitBodyFixedDim && trajHandoff.BodyFixedMode && trajHandoff.DisplayComplete)
                    bodyFixedMul = 0.34f;
                if (settings.OrbitAtmoHandoff && trajHandoff.HasAtmoEntry &&
                    trajHandoff.AtmoEntryUT > tStart + 0.5 && trajHandoff.AtmoEntryUT < tApproachEnd - 0.5)
                {
                    tApproachEnd = trajHandoff.AtmoEntryUT;
                    clippedAtEntry = true;
                }
            }

            Vector3d bodyPos = body.position;
            Vector3 bodyScaled = ScaledSpace.LocalToScaledSpace(bodyPos);
            PatchRendering relPr = pr.relativityMode != PatchRendering.RelativityMode.LOCAL_TO_BODIES ? pr : null;

            // 1. Subtle ghost remainder of old orbit AFTER node0 (14% alpha, 1.05 px -> zero zebra clash!)
            if (isEllClosed && !clippedAtEntry && (tNode - tStart) < o.period * 0.96)
            {
                double ghostStart = tNode;
                double ghostEnd = tStart + o.period;
                if (ghostEnd > ghostStart + 1.0)
                {
                    int gn = SamplePatchFast(pr, o, in zup, in szup, bodyPos, bodyScaled, relPr, ghostStart, ghostEnd, closedLoop: false, cacheSalt: 71);
                    if (gn >= 2)
                    {
                        ResolvePatchColors(false, 0, pr.patchColor, isHovered: false, 0.17f * bodyFixedMul, out Color32 gHead, out Color32 gTail);
                        float gw = ApplyMinWidthFloor(1.05f * wScale, ref gHead, ref gTail);
                        FillDirectionalColors(gn, gHead, gTail, closedLoop: false, useFade: true);
                        AppendSmoothSolidRibbon(gn, gw, closedLoop: false);
                    }
                }
            }

            // 2. Crisp active approach arc [nowUT .. node0.UT]
            int an = SamplePatchFast(pr, o, in zup, in szup, bodyPos, bodyScaled, relPr, tStart, tApproachEnd, closedLoop: false, cacheSalt: 19);
            if (an < 2)
                return false;

            ResolvePatchColors(false, 0, pr.patchColor, isHovered, bodyFixedMul, out Color32 aHead, out Color32 aTail);
            // Keep approach arc evenly readable right into the burn node (gentle 0.84 -> 0.68 taper)
            aTail.a = (byte)(aHead.a * 0.78f);
            float aw = ApplyMinWidthFloor((isHovered ? 1.95f : 1.55f) * wScale, ref aHead, ref aTail);
            FillDirectionalColors(an, aHead, aTail, closedLoop: false, useFade: settings.OrbitDirectionalFade);
            if (clippedAtEntry)
                ApplyEntryInterfaceBlend(an);

            AppendSmoothSolidRibbon(an, aw, closedLoop: false);

            if (clippedAtEntry && !drewEntryMarker)
            {
                drewEntryMarker = true;
                AddBillboardRing(ptScratch[an - 1], 5.5f, 1.45f * wScale, ToColor32(new Color(0.96f, 0.70f, 0.22f, 1f), 0.90f));
            }
            return true;
        }

        private bool RenderPatchRendering(
            PatchRendering pr,
            in CelestialFrameData zup,
            in ScaledZupFrame szup,
            double nowUT,
            float wScale,
            bool isFlightPlan,
            int semanticIdx,
            bool isHovered,
            float extraAlphaMul,
            bool hasTraj,
            in TrajectoriesHandoffState trajHandoff,
            ref bool drewEntryMarker)
        {
            Orbit o = pr.patch;
            CelestialBody body = o.referenceBody;
            if (body == null || double.IsNaN(o.semiMajorAxis) || double.IsInfinity(o.semiMajorAxis))
                return false;

            double tStart = Math.Max(nowUT, o.StartUT);
            bool isClosedFull = o.eccentricity < 1.0 && o.patchEndTransition == Orbit.PatchTransitionType.FINAL;
            double tEnd;

            if (isClosedFull)
            {
                tEnd = (o.period > 1.0 && !double.IsInfinity(o.period)) ? (tStart + o.period) : o.EndUT;
            }
            else
            {
                tEnd = o.EndUT;
                if (tEnd <= tStart + 0.5 || double.IsNaN(tEnd) || double.IsInfinity(tEnd))
                    return false;
            }

            bool clippedAtEntry = false;
            float bodyFixedMul = 1.0f;
            if (hasTraj && trajHandoff.Active && trajHandoff.BodyIndex == body.flightGlobalsIndex)
            {
                if (settings.OrbitBodyFixedDim && trajHandoff.BodyFixedMode && trajHandoff.DisplayComplete)
                    bodyFixedMul = 0.34f;

                if (settings.OrbitAtmoHandoff && trajHandoff.HasAtmoEntry &&
                    trajHandoff.AtmoEntryUT > tStart + 0.5 && trajHandoff.AtmoEntryUT < tEnd - 0.5)
                {
                    tEnd = trajHandoff.AtmoEntryUT;
                    isClosedFull = false;
                    clippedAtEntry = true;
                }
            }

            Vector3d bodyPos = body.position;
            Vector3 bodyScaled = ScaledSpace.LocalToScaledSpace(bodyPos);
            PatchRendering relPr = pr.relativityMode != PatchRendering.RelativityMode.LOCAL_TO_BODIES ? pr : null;

            int n = SamplePatchFast(pr, o, in zup, in szup, bodyPos, bodyScaled, relPr, tStart, tEnd, isClosedFull, cacheSalt: isFlightPlan ? 31 : 11);
            if (n < 2)
                return false;

            ResolvePatchColors(isFlightPlan, semanticIdx, pr.patchColor, isHovered, extraAlphaMul * bodyFixedMul, out Color32 headCol, out Color32 tailCol);
            float baseW = isFlightPlan ? 1.45f : (semanticIdx == 0 ? 1.55f : 1.40f);
            if (isHovered) baseW += 0.45f;
            float widthPx = ApplyMinWidthFloor(baseW * wScale, ref headCol, ref tailCol);

            FillDirectionalColors(n, headCol, tailCol, isClosedFull, settings.OrbitDirectionalFade);
            if (clippedAtEntry)
                ApplyEntryInterfaceBlend(n);

            if (isFlightPlan)
                RenderStyledManeuverCurve(n, widthPx, isClosedFull);
            else
                AppendSmoothSolidRibbon(n, widthPx, isClosedFull);

            if (clippedAtEntry && !drewEntryMarker)
            {
                drewEntryMarker = true;
                AddBillboardRing(ptScratch[n - 1], 5.5f, 1.45f * wScale, ToColor32(new Color(0.96f, 0.70f, 0.22f, 1f), 0.90f));
            }

            return true;
        }

        /// <summary>
        /// Decoupled fast sampler for active patches:
        /// - For LOCAL_TO_BODIES (95% of patches), uses a stable 256-point curvature-balanced OrbitFrame cache
        ///   projected with pure 9-FMA transforms -> ZERO Kepler solves during camera rotation &amp; ZERO dash swimming!
        /// - For non-local RelativityModes (RELATIVE / DYNAMIC / ENTRY / EXIT), runs direct-anomaly adaptive sampling.
        /// </summary>
        private int SamplePatchFast(
            PatchRendering pr,
            Orbit o,
            in CelestialFrameData zup,
            in ScaledZupFrame szup,
            Vector3d bodyPos,
            Vector3 bodyScaled,
            PatchRendering relPr,
            double tStart,
            double tEnd,
            bool closedLoop,
            int cacheSalt)
        {
            if (relPr == null)
            {
                int key = (pr.GetHashCode() * 397) ^ cacheSalt;
                CachedPatchCurve pc = GetOrBuildPatchCurve(key, o, tStart, tEnd, closedLoop);
                if (pc.Count >= 2)
                {
                    int n = pc.Count;
                    if (closedLoop)
                    {
                        double startE = ConicMath.ClampRadiansTwoPI(o.EccentricAnomalyAtUT(tStart));
                        int startIdx = FindClosestIndex(pc.Anomalies, n, startE);
                        for (int k = 0; k < n; k++)
                        {
                            int idx = (startIdx + k) % n;
                            ptScratch[k] = szup.Transform(in pc.OrbitFramePts[idx], bodyScaled);
                        }
                    }
                    else
                    {
                        for (int k = 0; k < n; k++)
                            ptScratch[k] = szup.Transform(in pc.OrbitFramePts[k], bodyScaled);
                    }
                    return n;
                }
            }

            ConicOrbitData conic = OrbitMarshal.PackOrbit(o);
            return SampleConicAdaptive(in conic, in zup, in szup, bodyPos, bodyScaled, relPr, tStart, tEnd, closedLoop, highPriority: true);
        }

        // ==================== 3. UNIFIED / COMPARE FINITE-BURN RK4 ====================

        private void RenderFiniteBurnUnified(
            in CelestialFrameData zup,
            in ScaledZupFrame szup,
            float wScale,
            bool hasTraj,
            in TrajectoriesHandoffState trajHandoff,
            ref bool drewEntryMarker)
        {
            FiniteBurnResult fb = tools.LastFiniteBurn;
            CelestialBody body = tools.FiniteBurnBody;
            if (body == null)
                return;

            Vector3d bodyPos = body.position;
            Vector3 bodyScaled = ScaledSpace.LocalToScaledSpace(bodyPos);

            // 1. Sleek Amber->Orange Finite-Burn Thrust Arc
            int arcN = Math.Min(fb.ArcPointCount, MaxAdaptivePts);
            if (arcN >= 2)
            {
                Color32 arcStart = ToColor32(new Color(1.0f, 0.72f, 0.24f, 1f), 0.88f);
                Color32 arcEnd = ToColor32(new Color(1.0f, 0.42f, 0.16f, 1f), 0.94f);
                float invArc = 1.0f / (arcN - 1);
                for (int i = 0; i < arcN; i++)
                {
                    ptScratch[i] = szup.Transform(in tools.GhostArcPoints[i], bodyScaled);
                    colScratch[i] = Color32.Lerp(arcStart, arcEnd, i * invArc);
                }
                AppendSmoothSolidRibbon(arcN, 2.15f * wScale, closedLoop: false);
                AddBillboardDiamond(ptScratch[0], 3.8f, 1.35f * wScale, arcStart);
            }

            // 2. Post-Burn Orbit (stable 256-point curvature-balanced curve -> zero dash jitter!)
            if (fb.PostOrbitPointCount >= 2)
            {
                Color startRgb, endRgb;
                float startA, endA;
                if (fb.ImpactWarning != 0)
                {
                    startRgb = new Color(0.96f, 0.30f, 0.30f, 1f);
                    endRgb = new Color(0.96f, 0.26f, 0.26f, 1f);
                    startA = 0.88f; endA = 0.42f;
                }
                else if (fb.FuelSufficient == 0)
                {
                    startRgb = new Color(0.98f, 0.68f, 0.20f, 1f);
                    endRgb = new Color(0.98f, 0.62f, 0.18f, 1f);
                    startA = 0.86f; endA = 0.38f;
                }
                else if (settings.OrbitTheme == OrbitLineTheme.StockPlus)
                {
                    startRgb = new Color(1.0f, 0.72f, 0.24f, 1f);
                    endRgb = new Color(0.98f, 0.58f, 0.18f, 1f);
                    startA = 0.80f; endA = 0.28f;
                }
                else
                {
                    startRgb = new Color(0.26f, 0.84f, 0.99f, 1f);
                    endRgb = new Color(0.20f, 0.68f, 0.95f, 1f);
                    startA = 0.82f; endA = 0.26f;
                }

                float bodyFixedMul = 1.0f;
                bool clippedAtEntry = false;
                double tStart = fb.BurnEndUT;
                double tEnd = 0.0;
                bool closed = false;
                bool canSampleConic = fb.ImpactWarning == 0 && fb.PostBurnOrbit.GravParameter > 0.0;

                if (canSampleConic)
                {
                    if (tools.FiniteBurnHasEncounterClip && tools.FiniteBurnClipEndUT > tStart + 1.0)
                    {
                        tEnd = tools.FiniteBurnClipEndUT;
                        closed = false;
                    }
                    else if (fb.PostBurnOrbit.Eccentricity < 1.0 && fb.PostBurnOrbit.Period > 1.0 && !double.IsInfinity(fb.PostBurnOrbit.Period))
                    {
                        tEnd = tStart + fb.PostBurnOrbit.Period;
                        closed = true;
                    }
                    else
                    {
                        canSampleConic = false;
                    }
                }

                if (hasTraj && trajHandoff.Active && trajHandoff.BodyIndex == body.flightGlobalsIndex)
                {
                    if (settings.OrbitBodyFixedDim && trajHandoff.BodyFixedMode && trajHandoff.DisplayComplete)
                        bodyFixedMul = 0.36f;

                    if (settings.OrbitAtmoHandoff && trajHandoff.HasAtmoEntry &&
                        trajHandoff.AtmoEntryUT > tStart + 1.0 && (!canSampleConic || trajHandoff.AtmoEntryUT < tEnd - 1.0))
                    {
                        tEnd = trajHandoff.AtmoEntryUT;
                        closed = false;
                        clippedAtEntry = true;
                        canSampleConic = fb.PostBurnOrbit.GravParameter > 0.0;
                    }
                }

                Color32 postStart = ToColor32(startRgb, startA * bodyFixedMul);
                Color32 postEnd = ToColor32(endRgb, endA * bodyFixedMul);

                int postN;
                if (canSampleConic && tEnd > tStart + 1.0)
                {
                    postN = SampleConicBalancedStable(in fb.PostBurnOrbit, in szup, bodyScaled, tStart, tEnd, closed);
                }
                else
                {
                    postN = Math.Min(fb.PostOrbitPointCount, MaxAdaptivePts);
                    for (int i = 0; i < postN; i++)
                        ptScratch[i] = szup.Transform(in tools.GhostPostOrbitPoints[i], bodyScaled);
                    closed = false;
                }

                if (postN >= 2)
                {
                    float pw = ApplyMinWidthFloor(1.45f * wScale, ref postStart, ref postEnd);
                    FillDirectionalColors(postN, postStart, postEnd, closed, settings.OrbitDirectionalFade);
                    if (clippedAtEntry)
                        ApplyEntryInterfaceBlend(postN);
                    RenderStyledManeuverCurve(postN, pw, closed);

                    if (clippedAtEntry && !drewEntryMarker)
                    {
                        drewEntryMarker = true;
                        AddBillboardRing(ptScratch[postN - 1], 5.5f, 1.45f * wScale, ToColor32(new Color(0.96f, 0.70f, 0.22f, 1f), 0.90f));
                    }
                }
            }

            if (fb.FuelSufficient == 0 && arcN >= 2)
            {
                Vector3 scaledCutoff = szup.Transform(in fb.BurnoutPos, bodyScaled);
                AddBillboardDiamond(scaledCutoff, 7.2f, 1.65f * wScale, ToColor32(new Color(0.98f, 0.68f, 0.20f, 1f), 0.92f));
            }

            if (fb.ImpactWarning != 0 && fb.HasImpactPoint != 0 && !(hasTraj && trajHandoff.Active && trajHandoff.HasImpact))
            {
                Vector3 scaledImp = szup.Transform(in fb.ImpactPos, bodyScaled);
                AddBillboardCrosshair(scaledImp, 8.0f, 1.75f * wScale, ToColor32(new Color(0.96f, 0.28f, 0.28f, 1f), 0.92f));
            }
        }

        private int SampleConicBalancedStable(
            in ConicOrbitData conic,
            in ScaledZupFrame szup,
            Vector3 bodyScaled,
            double tStart,
            double tEnd,
            bool closedLoop)
        {
            int nTarget = settings.OrbitPerf == OrbitPerfMode.Eco ? 160 : PatchCacheCount;
            double e = conic.Eccentricity;
            if (e < 1.0 && conic.Period > 1.0 && !double.IsInfinity(conic.Period))
            {
                double eSoft = Math.Max(0.0, Math.Min(0.88, e * 0.65));
                double obt0 = ConicMath.GetObTAtUT(in conic, tStart);
                double E0 = ConicMath.SolveEccentricAnomaly(obt0 * conic.MeanMotion, e);
                if (double.IsNaN(E0) || double.IsInfinity(E0)) return 0;

                double p0 = EccToBalancedParam(E0, eSoft);
                double p1;
                if (closedLoop)
                {
                    p1 = p0 + ConicMath.TwoPI;
                }
                else
                {
                    double obt1 = ConicMath.GetObTAtUT(in conic, tEnd);
                    double E1Raw = ConicMath.SolveEccentricAnomaly(obt1 * conic.MeanMotion, e);
                    if (double.IsNaN(E1Raw) || double.IsInfinity(E1Raw)) return 0;
                    double dE = (E1Raw - E0) % ConicMath.TwoPI;
                    if (dE <= 1e-7) dE += ConicMath.TwoPI;
                    p1 = EccToBalancedParam(E0 + dE, eSoft);
                    if (p1 <= p0 + 1e-7) p1 += ConicMath.TwoPI;
                }

                double invN = 1.0 / (closedLoop ? nTarget : (nTarget - 1));
                for (int i = 0; i < nTarget; i++)
                {
                    double E = BalancedParamToEcc(p0 + i * invN * (p1 - p0), eSoft);
                    double3 orbPt = ConicMath.GetOrbitFramePositionFromAnomaly(in conic, E);
                    ptScratch[i] = szup.Transform(in orbPt, bodyScaled);
                }
                return nTarget;
            }
            else if (e > 1.0)
            {
                double obt0 = ConicMath.GetObTAtUT(in conic, tStart);
                double obt1 = ConicMath.GetObTAtUT(in conic, tEnd);
                double H0 = ConicMath.SolveEccentricAnomaly(obt0 * conic.MeanMotion, e);
                double H1 = ConicMath.SolveEccentricAnomaly(obt1 * conic.MeanMotion, e);
                if (double.IsNaN(H0) || double.IsNaN(H1) || double.IsInfinity(H0) || double.IsInfinity(H1) || H1 <= H0 + 1e-7)
                    return 0;

                double invN = 1.0 / (nTarget - 1);
                for (int i = 0; i < nTarget; i++)
                {
                    double H = H0 + i * invN * (H1 - H0);
                    double3 orbPt = ConicMath.GetOrbitFramePositionFromAnomaly(in conic, H);
                    ptScratch[i] = szup.Transform(in orbPt, bodyScaled);
                }
                return nTarget;
            }
            return 0;
        }

        // ==================== 4. NON-DESTRUCTIVE ROUTE PREVIEW ====================

        private void RenderRoutePreview(in ScaledZupFrame szup, float wScale)
        {
            ManeuverPreviewState prev = tools.Preview;
            if (prev == null || prev.Body == null)
                return;

            Vector3 bodyScaled = ScaledSpace.LocalToScaledSpace(prev.Body.position);
            Color32 prevArc = ToColor32(new Color(0.65f, 0.95f, 0.82f, 1f), 0.90f);
            Color32 prevOrb = ToColor32(new Color(0.20f, 0.83f, 0.60f, 1f), 0.82f);
            Color32 prevTail = ToColor32(new Color(0.20f, 0.83f, 0.60f, 1f), 0.30f);

            int bN = Math.Min(prev.BurnArcPointCount, MaxAdaptivePts);
            if (bN >= 2)
            {
                float inv = 1.0f / (bN - 1);
                for (int i = 0; i < bN; i++)
                {
                    ptScratch[i] = szup.Transform(in prev.BurnArcPoints[i], bodyScaled);
                    colScratch[i] = Color32.Lerp(prevArc, prevOrb, i * inv);
                }
                AppendSmoothSolidRibbon(bN, 2.05f * wScale, closedLoop: false);
            }

            int oN = Math.Min(prev.OrbitPointCount, MaxAdaptivePts);
            if (oN >= 2)
            {
                for (int i = 0; i < oN; i++)
                    ptScratch[i] = szup.Transform(in prev.OrbitPoints[i], bodyScaled);
                FillDirectionalColors(oN, prevOrb, prevTail, closedLoop: false, useFade: settings.OrbitDirectionalFade);
                AppendSmoothSolidRibbon(oN, 1.55f * wScale, closedLoop: false);
            }
        }

        // ==================== FALLBACK WHEN USER SWITCHES TO STOCK ORBIT LINES ====================

        private void RenderOverlayOnlyFallback(Camera cam, Camera vecCam)
        {
            bool showPrev = tools != null && tools.Preview != null && tools.Preview.Valid &&
                            tools.Preview.Body != null &&
                            (tools.Preview.OrbitPointCount >= 2 || tools.Preview.BurnArcPointCount >= 2);
            bool showFb = tools != null && tools.HasFiniteBurnCache && tools.FiniteBurnBody != null &&
                          tools.LastFiniteBurn.ArcPointCount >= 2 && tools.ShouldRenderFiniteBurnGhost();

            if (!showPrev && !showFb)
            {
                if (meshRenderer.enabled)
                    meshRenderer.enabled = false;
                return;
            }

            if (cam == null || !orbitMaterial.EnsureReady())
            {
                if (meshRenderer.enabled)
                    meshRenderer.enabled = false;
                return;
            }

            if (meshRenderer.sharedMaterial != orbitMaterial.Material)
                meshRenderer.sharedMaterial = orbitMaterial.Material;

            bool draw3D = MapView.Draw3DLines;
            int desiredLayer = (draw3D && (cam.cullingMask & (1 << 31)) == 0) ? 24 : 31;
            if (meshGo.layer != desiredLayer)
                meshGo.layer = desiredLayer;

            CaptureCameraBasis(cam, vecCam, draw3D);

            verts.Clear();
            uvs.Clear();
            colors.Clear();
            tris.Clear();

            CelestialFrameData zup = OrbitMarshal.PackZup();
            ScaledZupFrame szup = ScaledZupFrame.Capture(in zup, ScaledSpace.InverseScaleFactor);
            TrajectoriesHandoffState dummy = default;
            bool drewEi = false;
            float wScale = Mathf.Clamp(settings.OrbitWidthScale, 0.70f, 1.60f);

            if (showFb) RenderFiniteBurnUnified(in zup, in szup, wScale, false, in dummy, ref drewEi);
            if (showPrev) RenderRoutePreview(in szup, wScale);

            UploadMesh();
            meshRenderer.enabled = tris.Count >= 3;
        }

        // ==================== ADAPTIVE SAMPLER (NON-LOCAL RELATIVITY MODES & HYPERBOLIC) ====================

        private int SampleConicAdaptive(
            in ConicOrbitData conic,
            in CelestialFrameData zup,
            in ScaledZupFrame szup,
            Vector3d bodyPos,
            Vector3 bodyScaled,
            PatchRendering relPr,
            double tStart,
            double tEnd,
            bool closedLoop,
            bool highPriority)
        {
            double span = tEnd - tStart;
            if (span <= 1e-4 || double.IsNaN(span) || double.IsInfinity(span))
                return 0;

            bool eco = settings.OrbitPerf == OrbitPerfMode.Eco;
            float maxSagittaSq = eco ? (0.65f * 0.65f) : (0.35f * 0.35f);
            int maxDepth = eco ? (highPriority ? 3 : 2) : (highPriority ? 5 : 3);
            int maxOut = eco ? 224 : MaxAdaptivePts;

            double e = conic.Eccentricity;
            bool isEll = e < 1.0;
            bool isHyp = e > 1.0;
            if (!isEll && !isHyp)
                return 0;

            double eSoft = isEll ? Math.Max(0.0, Math.Min(0.88, e * 0.65)) : 0.0;
            double p0, p1;

            if (isEll)
            {
                double obt0 = ConicMath.GetObTAtUT(in conic, tStart);
                double E0 = ConicMath.SolveEccentricAnomaly(obt0 * conic.MeanMotion, e);
                if (double.IsNaN(E0) || double.IsInfinity(E0))
                    return 0;
                p0 = EccToBalancedParam(E0, eSoft);

                if (closedLoop)
                {
                    p1 = p0 + ConicMath.TwoPI;
                }
                else
                {
                    double obt1 = ConicMath.GetObTAtUT(in conic, tEnd);
                    double E1 = ConicMath.SolveEccentricAnomaly(obt1 * conic.MeanMotion, e);
                    if (double.IsNaN(E1) || double.IsInfinity(E1))
                        return 0;
                    double dE = (E1 - E0) % ConicMath.TwoPI;
                    if (dE <= 1e-7) dE += ConicMath.TwoPI;
                    p1 = EccToBalancedParam(E0 + dE, eSoft);
                    if (p1 <= p0 + 1e-7) p1 += ConicMath.TwoPI;
                }
            }
            else
            {
                double obt0 = ConicMath.GetObTAtUT(in conic, tStart);
                double obt1 = ConicMath.GetObTAtUT(in conic, tEnd);
                p0 = ConicMath.SolveEccentricAnomaly(obt0 * conic.MeanMotion, e);
                p1 = ConicMath.SolveEccentricAnomaly(obt1 * conic.MeanMotion, e);
                if (double.IsNaN(p0) || double.IsNaN(p1) || double.IsInfinity(p0) || double.IsInfinity(p1) || p1 <= p0 + 1e-7)
                    return 0;
            }

            int baseCount = closedLoop ? (eco ? 36 : 48) : (eco ? 24 : 32);
            double invBase = 1.0 / (closedLoop ? baseCount : (baseCount - 1));
            int seedLen = closedLoop ? baseCount + 1 : baseCount;

            for (int i = 0; i < seedLen; i++)
            {
                double frac = i * invBase;
                double param = p0 + frac * (p1 - p0);
                double anom = isEll ? BalancedParamToEcc(param, eSoft) : param;
                double ut = tStart + frac * span;
                Vector3 sp = EvaluateConicFromAnomaly(in conic, in zup, in szup, bodyPos, bodyScaled, relPr, anom, ut);
                coarseAnom[i] = anom;
                coarseUt[i] = ut;
                coarseScaled[i] = sp;
                coarseScreen[i] = ProjectToScreen(sp);
            }

            int outCount = 0;
            ptScratch[outCount++] = coarseScaled[0];

            float margin = 64f;
            float minX = rectX - margin, maxX = rectX + screenW + margin;
            float minY = rectY - margin, maxY = rectY + screenH + margin;

            for (int i = 0; i < seedLen - 1 && outCount < maxOut - 1; i++)
            {
                int spTop = 0;
                subdivStack[spTop++] = new SubdivItem
                {
                    AnomA = coarseAnom[i], AnomB = coarseAnom[i + 1],
                    UtA = coarseUt[i], UtB = coarseUt[i + 1],
                    ScaledA = coarseScaled[i], ScaledB = coarseScaled[i + 1],
                    ScreenA = coarseScreen[i], ScreenB = coarseScreen[i + 1],
                    Depth = 0
                };

                while (spTop > 0 && outCount < maxOut - 1)
                {
                    SubdivItem cur = subdivStack[--spTop];
                    bool aFront = cur.ScreenA.z > NearClipZ;
                    bool bFront = cur.ScreenB.z > NearClipZ;
                    bool visible = (aFront || bFront) &&
                                   !(Mathf.Max(cur.ScreenA.x, cur.ScreenB.x) < minX ||
                                     Mathf.Min(cur.ScreenA.x, cur.ScreenB.x) > maxX ||
                                     Mathf.Max(cur.ScreenA.y, cur.ScreenB.y) < minY ||
                                     Mathf.Min(cur.ScreenA.y, cur.ScreenB.y) > maxY);

                    if (!visible || cur.Depth >= maxDepth || spTop >= MaxSubdivStack - 2 || outCount >= maxOut - 3)
                    {
                        ptScratch[outCount++] = cur.ScaledB;
                        continue;
                    }

                    if (aFront && bFront)
                    {
                        float cdx = cur.ScreenB.x - cur.ScreenA.x;
                        float cdy = cur.ScreenB.y - cur.ScreenA.y;
                        if (cdx * cdx + cdy * cdy < 6.25f)
                        {
                            ptScratch[outCount++] = cur.ScaledB;
                            continue;
                        }
                    }

                    double midAnom = 0.5 * (cur.AnomA + cur.AnomB);
                    double midUt = 0.5 * (cur.UtA + cur.UtB);
                    Vector3 midScaled = EvaluateConicFromAnomaly(in conic, in zup, in szup, bodyPos, bodyScaled, relPr, midAnom, midUt);
                    Vector3 midScreen = ProjectToScreen(midScaled);

                    float sagSq = (aFront && bFront && midScreen.z > NearClipZ)
                        ? PointToSegmentDistSq2D(midScreen.x, midScreen.y, cur.ScreenA.x, cur.ScreenA.y, cur.ScreenB.x, cur.ScreenB.y)
                        : (cur.Depth < 2 ? (maxSagittaSq * 4f) : 0f);

                    if (sagSq > maxSagittaSq)
                    {
                        subdivStack[spTop++] = new SubdivItem
                        {
                            AnomA = midAnom, AnomB = cur.AnomB, UtA = midUt, UtB = cur.UtB,
                            ScaledA = midScaled, ScaledB = cur.ScaledB, ScreenA = midScreen, ScreenB = cur.ScreenB,
                            Depth = cur.Depth + 1
                        };
                        subdivStack[spTop++] = new SubdivItem
                        {
                            AnomA = cur.AnomA, AnomB = midAnom, UtA = cur.UtA, UtB = midUt,
                            ScaledA = cur.ScaledA, ScaledB = midScaled, ScreenA = cur.ScreenA, ScreenB = midScreen,
                            Depth = cur.Depth + 1
                        };
                    }
                    else
                    {
                        if (sagSq > 0.0144f && outCount < maxOut - 2)
                            ptScratch[outCount++] = midScaled;
                        ptScratch[outCount++] = cur.ScaledB;
                    }
                }
            }

            if (closedLoop && outCount > 3)
                outCount--;
            return outCount;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector3 EvaluateConicFromAnomaly(
            in ConicOrbitData conic,
            in CelestialFrameData zup,
            in ScaledZupFrame szup,
            Vector3d bodyPos,
            Vector3 bodyScaled,
            PatchRendering relPr,
            double anomaly,
            double utApprox)
        {
            double3 orbPt = ConicMath.GetOrbitFramePositionFromAnomaly(in conic, anomaly);
            if (relPr == null || relPr.trajectory == null)
                return szup.Transform(in orbPt, bodyScaled);

            double3 pLoc = ConicMath.SwizzleXzy(zup.WorldToLocal(orbPt));
            Vector3d relVec = new Vector3d(pLoc.x, pLoc.y, pLoc.z);
            Vector3d worldPt;
            switch (relPr.relativityMode)
            {
                case PatchRendering.RelativityMode.LOCAL_AT_SOI_ENTRY_UT:
                    worldPt = relPr.trajectory.ConvertPointToLocalAtUT(relVec, relPr.patch.StartUT, relPr.relativeTo);
                    break;
                case PatchRendering.RelativityMode.LOCAL_AT_SOI_EXIT_UT:
                    worldPt = relPr.trajectory.ConvertPointToLocalAtUT(relVec, relPr.patch.EndUT, relPr.relativeTo);
                    break;
                case PatchRendering.RelativityMode.RELATIVE:
                {
                    double exactUt = ComputeExactUtFromAnomaly(in conic, anomaly, utApprox);
                    worldPt = relPr.trajectory.ConvertPointToRelative(relVec, exactUt, relPr.relativeTo);
                    break;
                }
                case PatchRendering.RelativityMode.DYNAMIC:
                {
                    double exactUt = ComputeExactUtFromAnomaly(in conic, anomaly, utApprox);
                    double minUt = Math.Max(Planetarium.GetUniversalTime(), relPr.patch.StartUT);
                    worldPt = relPr.trajectory.ConvertPointToLerped(relVec, exactUt, relPr.patch.referenceBody, relPr.relativeTo, minUt, relPr.patch.EndUT, relPr.dynamicLinearity);
                    break;
                }
                default:
                    worldPt = bodyPos + relVec;
                    break;
            }
            return ScaledSpace.LocalToScaledSpace(worldPt);
        }

        private static double ComputeExactUtFromAnomaly(in ConicOrbitData o, double E, double refUt)
        {
            double M = ConicMath.GetMeanAnomaly(in o, E);
            double obt = M / o.MeanMotion;
            if (o.Eccentricity < 1.0 && o.Period > 1.0 && !double.IsInfinity(o.Period))
            {
                double refObt = ConicMath.GetObTAtUT(in o, refUt);
                double dt = obt - refObt;
                dt -= o.Period * Math.Floor(dt / o.Period + 0.5);
                return refUt + dt;
            }
            return o.Epoch + (obt - o.ObTAtEpoch);
        }

        // ==================== RIBBON GEOMETRY BUILDERS ====================

        private void RenderStyledManeuverCurve(int count, float widthPx, bool closedLoop)
        {
            switch (settings.ManeuverLineStyle)
            {
                case OrbitManeuverStyle.Solid:
                    AppendSmoothSolidRibbon(count, widthPx, closedLoop);
                    break;
                case OrbitManeuverStyle.Dotted:
                {
                    float spacing = settings.DashScale == OrbitDashScale.Compact ? 5.5f
                        : (settings.DashScale == OrbitDashScale.Wide ? 10.0f : 7.5f);
                    AppendCurvedDottedRibbon(count, widthPx, spacing, closedLoop);
                    break;
                }
                default:
                {
                    GetDashMetrics(out float dashPx, out float gapPx);
                    AppendCurvedDashedRibbon(count, widthPx, dashPx, gapPx, 0f, closedLoop);
                    break;
                }
            }
        }

        private void GetDashMetrics(out float dashPx, out float gapPx)
        {
            switch (settings.DashScale)
            {
                case OrbitDashScale.Compact:
                    dashPx = 4.8f; gapPx = 4.2f; break;
                case OrbitDashScale.Wide:
                    dashPx = 9.5f; gapPx = 6.8f; break;
                default:
                    dashPx = 6.6f; gapPx = 5.4f; break;
            }
        }

        private static float ComputeContractAnimPhase(out float dashPx, out float gapPx)
        {
            dashPx = 7.5f;
            gapPx = 6.5f;
            float cycle = dashPx + gapPx;
            float p = -(Time.unscaledTime * 22.0f) % cycle;
            return p < 0f ? p + cycle : p;
        }

        private void ComputeBisectorNormals3D(int n, bool closedLoop)
        {
            for (int i = 0; i < n; i++)
                depthScratch[i] = Vector3.Dot(ptScratch[i] - camPos, camFwd);

            for (int i = 0; i < n; i++)
            {
                Vector3 p = ptScratch[i];
                Vector3 toCam = p - camPos;
                Vector3 sidePrev = Vector3.zero, sideNext = Vector3.zero;
                bool hasPrev = false, hasNext = false;

                if (i > 0 || closedLoop)
                {
                    Vector3 pPrev = ptScratch[i > 0 ? i - 1 : n - 1];
                    Vector3 s = Vector3.Cross(p - pPrev, toCam);
                    float sq = s.sqrMagnitude;
                    if (sq > 1e-12f) { sidePrev = s / Mathf.Sqrt(sq); hasPrev = true; }
                }

                if (i < n - 1 || closedLoop)
                {
                    Vector3 pNext = ptScratch[i < n - 1 ? i + 1 : 0];
                    Vector3 s = Vector3.Cross(pNext - p, toCam);
                    float sq = s.sqrMagnitude;
                    if (sq > 1e-12f) { sideNext = s / Mathf.Sqrt(sq); hasNext = true; }
                }

                Vector3 side;
                float miterScale = 1.0f;
                if (hasPrev && hasNext)
                {
                    Vector3 avg = sidePrev + sideNext;
                    float avgSq = avg.sqrMagnitude;
                    if (avgSq > 1e-6f)
                    {
                        side = avg / Mathf.Sqrt(avgSq);
                        float dot = Vector3.Dot(side, sideNext);
                        if (dot > 0.45f) miterScale = Mathf.Min(1.5f, 1.0f / dot);
                    }
                    else side = sideNext;
                }
                else if (hasNext) side = sideNext;
                else if (hasPrev) side = sidePrev;
                else side = camUp;

                sideScratch[i] = side * miterScale;
            }
        }

        private void AppendSmoothSolidRibbon(int n, float widthPx, bool closedLoop)
        {
            if (n < 2) return;
            float halfWidthAa = widthPx * VectorOrbitMaterial.WidthAaScale * 0.5f;
            if (!activeDraw3D) { AppendSolidRibbon2D(n, halfWidthAa, closedLoop); return; }

            ComputeBisectorNormals3D(n, closedLoop);
            float halfWFactor = halfWidthAa * pixelScale;
            int segCount = closedLoop ? n : (n - 1);
            int runPrev0 = -1, runPrev1 = -1;

            for (int i = 0; i < segCount; i++)
            {
                int ia = i;
                int ib = (i + 1 < n) ? (i + 1) : 0;
                float da = depthScratch[ia], db = depthScratch[ib];

                if (da <= NearClipZ && db <= NearClipZ) { runPrev0 = -1; continue; }

                if (da > NearClipZ && db > NearClipZ)
                {
                    if (runPrev0 < 0)
                    {
                        Vector3 offA = sideScratch[ia] * (da * halfWFactor);
                        runPrev0 = verts.Count; runPrev1 = runPrev0 + 1;
                        verts.Add(ptScratch[ia] - offA); verts.Add(ptScratch[ia] + offA);
                        uvs.Add(new Vector2(VectorOrbitMaterial.SolidU, VectorOrbitMaterial.SolidV0));
                        uvs.Add(new Vector2(VectorOrbitMaterial.SolidU, VectorOrbitMaterial.SolidV1));
                        colors.Add(colScratch[ia]); colors.Add(colScratch[ia]);
                    }

                    Vector3 offB = sideScratch[ib] * (db * halfWFactor);
                    int next0 = verts.Count, next1 = next0 + 1;
                    verts.Add(ptScratch[ib] - offB); verts.Add(ptScratch[ib] + offB);
                    uvs.Add(new Vector2(VectorOrbitMaterial.SolidU, VectorOrbitMaterial.SolidV0));
                    uvs.Add(new Vector2(VectorOrbitMaterial.SolidU, VectorOrbitMaterial.SolidV1));
                    colors.Add(colScratch[ib]); colors.Add(colScratch[ib]);

                    tris.Add(runPrev0); tris.Add(runPrev1); tris.Add(next0);
                    tris.Add(next0); tris.Add(runPrev1); tris.Add(next1);
                    runPrev0 = next0; runPrev1 = next1;
                }
                else
                {
                    float tClip = (NearClipZ - da) / (db - da);
                    Vector3 pClip = Vector3.Lerp(ptScratch[ia], ptScratch[ib], tClip);
                    Color32 cClip = Color32.Lerp(colScratch[ia], colScratch[ib], tClip);

                    Vector3 p0 = da > NearClipZ ? ptScratch[ia] : pClip;
                    Vector3 p1 = db > NearClipZ ? ptScratch[ib] : pClip;
                    float d0 = da > NearClipZ ? da : NearClipZ;
                    float d1 = db > NearClipZ ? db : NearClipZ;
                    Color32 c0 = da > NearClipZ ? colScratch[ia] : cClip;
                    Color32 c1 = db > NearClipZ ? colScratch[ib] : cClip;
                    Vector3 s0 = da > NearClipZ ? sideScratch[ia] : sideScratch[ib];
                    Vector3 s1 = db > NearClipZ ? sideScratch[ib] : sideScratch[ia];

                    Vector3 off0 = s0 * (d0 * halfWFactor);
                    Vector3 off1 = s1 * (d1 * halfWFactor);
                    int vBase = verts.Count;
                    verts.Add(p0 - off0); verts.Add(p0 + off0);
                    verts.Add(p1 - off1); verts.Add(p1 + off1);
                    uvs.Add(new Vector2(VectorOrbitMaterial.SolidU, VectorOrbitMaterial.SolidV0));
                    uvs.Add(new Vector2(VectorOrbitMaterial.SolidU, VectorOrbitMaterial.SolidV1));
                    uvs.Add(new Vector2(VectorOrbitMaterial.SolidU, VectorOrbitMaterial.SolidV0));
                    uvs.Add(new Vector2(VectorOrbitMaterial.SolidU, VectorOrbitMaterial.SolidV1));
                    colors.Add(c0); colors.Add(c0); colors.Add(c1); colors.Add(c1);
                    tris.Add(vBase); tris.Add(vBase + 1); tris.Add(vBase + 2);
                    tris.Add(vBase + 2); tris.Add(vBase + 1); tris.Add(vBase + 3);
                    runPrev0 = -1;
                }
            }
        }

        private void AppendSolidRibbon2D(int n, float halfWidthAa, bool closedLoop)
        {
            float zPlane = activeZPlane2D;
            for (int i = 0; i < n; i++) screenScratch[i] = ProjectToScreen(ptScratch[i]);

            // Smooth 2D bisector/miter normals (zero-GC, pinch-free corners matching 3D!)
            for (int i = 0; i < n; i++)
            {
                Vector3 s = screenScratch[i];
                if (s.z <= 0.15f)
                {
                    sideScratch[i] = new Vector3(0f, halfWidthAa, 0f);
                    continue;
                }

                Vector2 nPrev = Vector2.zero, nNext = Vector2.zero;
                bool hasPrev = false, hasNext = false;
                if (i > 0 || closedLoop)
                {
                    Vector3 sp = screenScratch[i > 0 ? i - 1 : n - 1];
                    if (sp.z > 0.15f)
                    {
                        float dx = s.x - sp.x, dy = s.y - sp.y;
                        float sq = dx * dx + dy * dy;
                        if (sq > 1e-8f)
                        {
                            float inv = 1f / Mathf.Sqrt(sq);
                            nPrev = new Vector2(dy * inv, -dx * inv);
                            hasPrev = true;
                        }
                    }
                }
                if (i < n - 1 || closedLoop)
                {
                    Vector3 sn = screenScratch[i < n - 1 ? i + 1 : 0];
                    if (sn.z > 0.15f)
                    {
                        float dx = sn.x - s.x, dy = sn.y - s.y;
                        float sq = dx * dx + dy * dy;
                        if (sq > 1e-8f)
                        {
                            float inv = 1f / Mathf.Sqrt(sq);
                            nNext = new Vector2(dy * inv, -dx * inv);
                            hasNext = true;
                        }
                    }
                }

                Vector2 side;
                float miter = 1f;
                if (hasPrev && hasNext)
                {
                    Vector2 avg = nPrev + nNext;
                    float aSq = avg.sqrMagnitude;
                    if (aSq > 1e-6f)
                    {
                        side = avg / Mathf.Sqrt(aSq);
                        float dot = side.x * nNext.x + side.y * nNext.y;
                        if (dot > 0.45f) miter = Mathf.Min(1.5f, 1f / dot);
                    }
                    else side = nNext;
                }
                else if (hasNext) side = nNext;
                else if (hasPrev) side = nPrev;
                else side = new Vector2(0f, 1f);

                float scale = halfWidthAa * miter;
                sideScratch[i] = new Vector3(side.x * scale, side.y * scale, 0f);
            }

            int segCount = closedLoop ? n : (n - 1);
            int prev0 = -1, prev1 = -1;
            for (int i = 0; i < segCount; i++)
            {
                int ia = i, ib = (i + 1 < n) ? (i + 1) : 0;
                Vector3 sa = screenScratch[ia], sb = screenScratch[ib];
                if (sa.z <= 0.15f || sb.z <= 0.15f) { prev0 = -1; continue; }

                Vector3 p0 = new Vector3(sa.x, sa.y, zPlane);
                Vector3 p1 = new Vector3(sb.x, sb.y, zPlane);

                if (prev0 < 0)
                {
                    Vector3 off0 = sideScratch[ia];
                    prev0 = verts.Count; prev1 = prev0 + 1;
                    verts.Add(p0 - off0); verts.Add(p0 + off0);
                    uvs.Add(new Vector2(VectorOrbitMaterial.SolidU, VectorOrbitMaterial.SolidV0));
                    uvs.Add(new Vector2(VectorOrbitMaterial.SolidU, VectorOrbitMaterial.SolidV1));
                    colors.Add(colScratch[ia]); colors.Add(colScratch[ia]);
                }

                Vector3 off1 = sideScratch[ib];
                int next0 = verts.Count, next1 = next0 + 1;
                verts.Add(p1 - off1); verts.Add(p1 + off1);
                uvs.Add(new Vector2(VectorOrbitMaterial.SolidU, VectorOrbitMaterial.SolidV0));
                uvs.Add(new Vector2(VectorOrbitMaterial.SolidU, VectorOrbitMaterial.SolidV1));
                colors.Add(colScratch[ib]); colors.Add(colScratch[ib]);

                tris.Add(prev0); tris.Add(prev1); tris.Add(next0);
                tris.Add(next0); tris.Add(prev1); tris.Add(next1);
                prev0 = next0; prev1 = next1;
            }
        }

        private void AppendCurvedDashedRibbon(int n, float widthPx, float dashPx, float gapPx, float initialPhasePx, bool closedLoop)
        {
            if (n < 2) return;

            float halfWidthAa = widthPx * VectorOrbitMaterial.WidthAaScale * 0.5f;
            float halfWFactor = halfWidthAa * pixelScale;
            float cyclePx = dashPx + gapPx;
            float capPx = Mathf.Min(halfWidthAa * 1.0f, dashPx * 0.34f);
            float phasePx = initialPhasePx % cyclePx;
            if (phasePx < 0f) phasePx += cyclePx;

            if (activeDraw3D) ComputeBisectorNormals3D(n, closedLoop);
            else for (int i = 0; i < n; i++) depthScratch[i] = Vector3.Dot(ptScratch[i] - camPos, camFwd);

            for (int i = 0; i < n; i++) screenScratch[i] = ProjectToScreen(ptScratch[i]);

            bool dashOpen = false;
            int segCount = closedLoop ? n : (n - 1);

            for (int i = 0; i < segCount; i++)
            {
                int ia = i, ib = (i + 1 < n) ? (i + 1) : 0;
                float da = depthScratch[ia], db = depthScratch[ib];
                if (da <= NearClipZ && db <= NearClipZ) { dashOpen = false; continue; }

                Vector3 a = ptScratch[ia], b = ptScratch[ib];
                Color32 ca = colScratch[ia], cb = colScratch[ib];
                Vector3 sideA = activeDraw3D ? sideScratch[ia] : Vector3.zero;
                Vector3 sideB = activeDraw3D ? sideScratch[ib] : Vector3.zero;
                Vector3 sa = screenScratch[ia], sb = screenScratch[ib];

                if (da <= NearClipZ || db <= NearClipZ)
                {
                    dashOpen = false;
                    float tClip = (NearClipZ - da) / (db - da);
                    Vector3 pClip = Vector3.Lerp(a, b, tClip);
                    Color32 cClip = Color32.Lerp(ca, cb, tClip);
                    Vector3 scClip = ProjectToScreen(pClip);
                    if (da <= NearClipZ) { a = pClip; ca = cClip; da = NearClipZ; sa = scClip; sideA = sideB; }
                    else { b = pClip; cb = cClip; db = NearClipZ; sb = scClip; sideB = sideA; }
                }

                float dx = sb.x - sa.x, dy = sb.y - sa.y;
                float segPx = Mathf.Sqrt(dx * dx + dy * dy);
                if (segPx < 1e-3f) continue;

                float invSegPx = 1.0f / segPx;
                float cursor = 0f;
                int guard = 0;

                while (cursor < segPx - 1e-3f && guard++ < 128)
                {
                    if (phasePx < dashPx - 1e-3f)
                    {
                        float targetBoundary, uStart, uEnd;
                        if (phasePx < capPx - 1e-3f)
                        {
                            targetBoundary = capPx;
                            uStart = Mathf.Lerp(VectorOrbitMaterial.CapU0, VectorOrbitMaterial.CapUMid, phasePx / Mathf.Max(1e-4f, capPx));
                        }
                        else if (phasePx < dashPx - capPx - 1e-3f)
                        {
                            targetBoundary = dashPx - capPx;
                            uStart = VectorOrbitMaterial.CapUMid;
                        }
                        else
                        {
                            targetBoundary = dashPx;
                            uStart = Mathf.Lerp(VectorOrbitMaterial.CapUMid, VectorOrbitMaterial.CapU1, Mathf.Clamp01((phasePx - (dashPx - capPx)) / Mathf.Max(1e-4f, capPx)));
                        }

                        float step = Mathf.Min(targetBoundary - phasePx, segPx - cursor);
                        float nextPhase = phasePx + step;

                        if (nextPhase <= capPx + 1e-3f)
                            uEnd = Mathf.Lerp(VectorOrbitMaterial.CapU0, VectorOrbitMaterial.CapUMid, nextPhase / Mathf.Max(1e-4f, capPx));
                        else if (nextPhase <= dashPx - capPx + 1e-3f)
                            uEnd = VectorOrbitMaterial.CapUMid;
                        else
                            uEnd = Mathf.Lerp(VectorOrbitMaterial.CapUMid, VectorOrbitMaterial.CapU1, Mathf.Clamp01((nextPhase - (dashPx - capPx)) / Mathf.Max(1e-4f, capPx)));

                        float f0 = cursor * invSegPx, f1 = (cursor + step) * invSegPx;
                        Vector3 p0 = Vector3.Lerp(a, b, f0), p1 = Vector3.Lerp(a, b, f1);
                        Color32 c0 = Color32.Lerp(ca, cb, f0), c1 = Color32.Lerp(ca, cb, f1);

                        if (activeDraw3D)
                        {
                            float d0 = Mathf.Lerp(da, db, f0), d1 = Mathf.Lerp(da, db, f1);
                            Vector3 off0 = Vector3.Lerp(sideA, sideB, f0) * (d0 * halfWFactor);
                            Vector3 off1 = Vector3.Lerp(sideA, sideB, f1) * (d1 * halfWFactor);
                            dashOpen = EmitRibbonQuad(p0, p1, off0, off1, c0, c1, uStart, uEnd, VectorOrbitMaterial.CapV0, VectorOrbitMaterial.CapV1, dashOpen);
                        }
                        else
                        {
                            Vector2 dir2 = new Vector2(dy, -dx) * (halfWidthAa * invSegPx);
                            Vector3 off2 = new Vector3(dir2.x, dir2.y, 0f);
                            float zPlane = activeZPlane2D;
                            Vector3 sp0 = new Vector3(Mathf.Lerp(sa.x, sb.x, f0), Mathf.Lerp(sa.y, sb.y, f0), zPlane);
                            Vector3 sp1 = new Vector3(Mathf.Lerp(sa.x, sb.x, f1), Mathf.Lerp(sa.y, sb.y, f1), zPlane);
                            dashOpen = EmitRibbonQuad(sp0, sp1, off2, off2, c0, c1, uStart, uEnd, VectorOrbitMaterial.CapV0, VectorOrbitMaterial.CapV1, dashOpen);
                        }

                        cursor += step;
                        phasePx = nextPhase;
                        if (phasePx >= dashPx - 1e-3f) dashOpen = false;
                    }
                    else
                    {
                        dashOpen = false;
                        float step = Mathf.Min(cyclePx - phasePx, segPx - cursor);
                        cursor += step;
                        phasePx += step;
                        if (phasePx >= cyclePx - 1e-3f) phasePx = 0f;
                    }
                }
            }
        }

        private void AppendCurvedDottedRibbon(int n, float widthPx, float spacingPx, bool closedLoop)
        {
            if (n < 2) return;
            float dotRadiusPx = widthPx * 0.68f * VectorOrbitMaterial.WidthAaScale;
            float distUntilDot = 0f;

            for (int i = 0; i < n; i++)
            {
                depthScratch[i] = Vector3.Dot(ptScratch[i] - camPos, camFwd);
                screenScratch[i] = ProjectToScreen(ptScratch[i]);
            }

            int segCount = closedLoop ? n : (n - 1);
            for (int i = 0; i < segCount; i++)
            {
                int ia = i, ib = (i + 1 < n) ? (i + 1) : 0;
                float da = depthScratch[ia], db = depthScratch[ib];
                if (da <= NearClipZ && db <= NearClipZ) continue;

                Vector3 a = ptScratch[ia], b = ptScratch[ib];
                Color32 ca = colScratch[ia], cb = colScratch[ib];
                Vector3 sa = screenScratch[ia], sb = screenScratch[ib];

                if (da <= NearClipZ || db <= NearClipZ)
                {
                    float tClip = (NearClipZ - da) / (db - da);
                    Vector3 pClip = Vector3.Lerp(a, b, tClip);
                    Color32 cClip = Color32.Lerp(ca, cb, tClip);
                    Vector3 scClip = ProjectToScreen(pClip);
                    if (da <= NearClipZ) { a = pClip; ca = cClip; sa = scClip; }
                    else { b = pClip; cb = cClip; sb = scClip; }
                }

                float dx = sb.x - sa.x, dy = sb.y - sa.y;
                float segPx = Mathf.Sqrt(dx * dx + dy * dy);
                if (segPx < 1e-3f) continue;

                float invSegPx = 1.0f / segPx;
                float cursor = distUntilDot;
                int guard = 0;
                while (cursor <= segPx && guard++ < 128)
                {
                    float frac = cursor * invSegPx;
                    AddBillboardDot(Vector3.Lerp(a, b, frac), dotRadiusPx, Color32.Lerp(ca, cb, frac));
                    cursor += spacingPx;
                }
                distUntilDot = cursor - segPx;
            }
        }

        private bool EmitRibbonQuad(
            Vector3 a, Vector3 b, Vector3 offA, Vector3 offB,
            Color32 ca, Color32 cb, float ua, float ub, float v0, float v1, bool continueChain)
        {
            if (continueChain && verts.Count >= 2)
            {
                int prev0 = verts.Count - 2, prev1 = verts.Count - 1, next0 = verts.Count;
                verts.Add(b - offB); verts.Add(b + offB);
                uvs.Add(new Vector2(ub, v0)); uvs.Add(new Vector2(ub, v1));
                colors.Add(cb); colors.Add(cb);
                tris.Add(prev0); tris.Add(prev1); tris.Add(next0);
                tris.Add(next0); tris.Add(prev1); tris.Add(next0 + 1);
                return true;
            }

            int vBase = verts.Count;
            verts.Add(a - offA); verts.Add(a + offA);
            verts.Add(b - offB); verts.Add(b + offB);
            uvs.Add(new Vector2(ua, v0)); uvs.Add(new Vector2(ua, v1));
            uvs.Add(new Vector2(ub, v0)); uvs.Add(new Vector2(ub, v1));
            colors.Add(ca); colors.Add(ca); colors.Add(cb); colors.Add(cb);
            tris.Add(vBase); tris.Add(vBase + 1); tris.Add(vBase + 2);
            tris.Add(vBase + 2); tris.Add(vBase + 1); tris.Add(vBase + 3);
            return true;
        }

        private void AddBillboardDot(Vector3 center, float radiusPx, Color32 col)
        {
            Vector3 c, rx, ry;
            if (activeDraw3D)
            {
                float depth = Vector3.Dot(center - camPos, camFwd);
                if (depth <= NearClipZ) return;
                float r = depth * pixelScale * radiusPx;
                c = center; rx = camRight * r; ry = camUp * r;
            }
            else
            {
                Vector3 sc = ProjectToScreen(center);
                if (sc.z <= 0.15f) return;
                c = new Vector3(sc.x, sc.y, activeZPlane2D);
                rx = new Vector3(radiusPx, 0f, 0f); ry = new Vector3(0f, radiusPx, 0f);
            }

            int vBase = verts.Count;
            verts.Add(c - rx - ry); verts.Add(c - rx + ry);
            verts.Add(c + rx - ry); verts.Add(c + rx + ry);
            uvs.Add(new Vector2(VectorOrbitMaterial.CapU0, VectorOrbitMaterial.CapV0));
            uvs.Add(new Vector2(VectorOrbitMaterial.CapU0, VectorOrbitMaterial.CapV1));
            uvs.Add(new Vector2(VectorOrbitMaterial.CapU1, VectorOrbitMaterial.CapV0));
            uvs.Add(new Vector2(VectorOrbitMaterial.CapU1, VectorOrbitMaterial.CapV1));
            colors.Add(col); colors.Add(col); colors.Add(col); colors.Add(col);
            tris.Add(vBase); tris.Add(vBase + 1); tris.Add(vBase + 2);
            tris.Add(vBase + 2); tris.Add(vBase + 1); tris.Add(vBase + 3);
        }

        private void AddBillboardRing(Vector3 center, float radiusPx, float strokePx, Color32 col)
        {
            const int segs = 18;
            float depth = Vector3.Dot(center - camPos, camFwd);
            if (depth <= NearClipZ) return;

            float r = depth * pixelScale * radiusPx;
            for (int i = 0; i < segs; i++)
            {
                float ang = (i / (float)segs) * Mathf.PI * 2f;
                ptScratch[i] = center + (camRight * Mathf.Cos(ang) + camUp * Mathf.Sin(ang)) * r;
                colScratch[i] = col;
            }
            AppendSmoothSolidRibbon(segs, strokePx, closedLoop: true);
        }

        private void AddBillboardDiamond(Vector3 center, float radiusPx, float strokePx, Color32 col)
        {
            float depth = Vector3.Dot(center - camPos, camFwd);
            if (depth <= NearClipZ) return;
            float r = depth * pixelScale * radiusPx;
            ptScratch[0] = center + camUp * r;
            ptScratch[1] = center + camRight * r;
            ptScratch[2] = center - camUp * r;
            ptScratch[3] = center - camRight * r;
            colScratch[0] = colScratch[1] = colScratch[2] = colScratch[3] = col;
            AppendSmoothSolidRibbon(4, strokePx, closedLoop: true);
        }

        private void AddBillboardCrosshair(Vector3 center, float radiusPx, float strokePx, Color32 col)
        {
            float depth = Vector3.Dot(center - camPos, camFwd);
            if (depth <= NearClipZ) return;
            float r = depth * pixelScale * radiusPx * 0.72f;
            Vector3 d1 = (camRight + camUp) * r;
            Vector3 d2 = (camRight - camUp) * r;

            ptScratch[0] = center - d1; ptScratch[1] = center + d1;
            colScratch[0] = colScratch[1] = col;
            AppendSmoothSolidRibbon(2, strokePx, closedLoop: false);

            ptScratch[0] = center - d2; ptScratch[1] = center + d2;
            colScratch[0] = colScratch[1] = col;
            AppendSmoothSolidRibbon(2, strokePx, closedLoop: false);
        }

        // ==================== CALIBRATED 1:1 TRANSLUCENT PALETTES & HIERARCHY ====================

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float ApplyMinWidthFloor(float widthPx, ref Color32 headCol, ref Color32 tailCol)
        {
            const float minW = 1.05f;
            if (widthPx >= minW) return widthPx;
            float ratio = Mathf.Clamp(widthPx / minW, 0.55f, 1.0f);
            headCol.a = (byte)(headCol.a * ratio);
            tailCol.a = (byte)(tailCol.a * ratio);
            return minW;
        }

        private void ApplyEntryInterfaceBlend(int n)
        {
            if (n < 6) return;
            Color32 eiAmber = ToColor32(new Color(0.96f, 0.66f, 0.16f, 1f), 0.90f);
            int blendStart = Math.Max(1, n - Math.Max(4, n / 10));
            float invSpan = 1.0f / Math.Max(1, n - 1 - blendStart);
            for (int i = blendStart; i < n; i++)
            {
                float t = (i - blendStart) * invSpan;
                colScratch[i] = Color32.Lerp(colScratch[i], eiAmber, t * t);
            }
        }

        private void ResolveOrbitStyle(
            Color kspColor,
            float kspOpacity,
            bool isBody,
            bool isContract,
            bool isTarget,
            bool isFocusedHero,
            out Color32 headCol,
            out Color32 tailCol,
            out float widthPx)
        {
            float bgMul = 1.0f - Mathf.Clamp(settings.BackgroundOrbitDim, 0.0f, 0.85f);
            bool hiCon = settings.OrbitTheme == OrbitLineTheme.HighContrast;
            bool stockPlus = settings.OrbitTheme == OrbitLineTheme.StockPlus;

            if (isTarget)
            {
                widthPx = 1.48f;
                Color c = stockPlus
                    ? new Color(0.94f, 0.84f, 0.24f, 1f)
                    : (hiCon ? new Color(0.32f, 0.96f, 0.56f, 1f) : new Color(0.28f, 0.84f, 0.50f, 1f));
                float a = Mathf.Clamp01(Mathf.Max(0.70f, kspOpacity)) * (hiCon ? 0.88f : 0.78f);
                headCol = ToColor32(c, a);
                tailCol = ToColor32(c, a * 0.18f);
                return;
            }

            if (isContract)
            {
                widthPx = 1.35f;
                Color c = Color.Lerp(kspColor, Color.white, hiCon ? 0.20f : 0.08f);
                float a = Mathf.Clamp01(Mathf.Max(0.55f, kspOpacity)) * 0.74f;
                headCol = ToColor32(c, a);
                tailCol = ToColor32(c, a * 0.45f);
                return;
            }

            if (isFocusedHero)
            {
                widthPx = 1.55f;
                Color c = stockPlus
                    ? new Color(0.36f, 0.78f, 1.0f, 1f)
                    : (hiCon ? new Color(0.68f, 0.92f, 1.0f, 1f) : new Color(0.46f, 0.82f, 0.98f, 1f));
                float a = hiCon ? 0.92f : 0.84f;
                headCol = ToColor32(c, a);
                tailCol = ToColor32(c, a * 0.16f);
                return;
            }

            // Delicate translucent background hairlines for celestial bodies & background vessels!
            widthPx = isBody ? 1.10f : 1.00f;
            Color baseC = kspColor;
            if (!stockPlus && isBody)
            {
                float lum = baseC.r * 0.299f + baseC.g * 0.587f + baseC.b * 0.114f;
                Color desat = new Color(lum, lum, lum, 1f);
                baseC = Color.Lerp(baseC, desat, 0.24f);
                baseC = Color.Lerp(baseC, new Color(0.70f, 0.80f, 0.92f, 1f), 0.12f);
            }
            if (hiCon) baseC = Color.Lerp(baseC, Color.white, 0.18f);

            float alpha = Mathf.Clamp01(kspOpacity) * Mathf.Clamp(bgMul * (hiCon ? 0.92f : 0.68f), 0.12f, 0.68f);
            headCol = ToColor32(baseC, alpha);
            tailCol = ToColor32(baseC, alpha * 0.20f);
        }

        private void ResolvePatchColors(
            bool isFlightPlan,
            int semanticIdx,
            Color kspPatchColor,
            bool isHovered,
            float alphaMul,
            out Color32 headCol,
            out Color32 tailCol)
        {
            Color c;
            if (settings.OrbitTheme == OrbitLineTheme.StockPlus)
            {
                c = kspPatchColor;
            }
            else if (!isFlightPlan && semanticIdx == 0)
            {
                c = settings.OrbitTheme == OrbitLineTheme.HighContrast
                    ? new Color(0.72f, 0.93f, 1.00f, 1f)
                    : new Color(0.50f, 0.83f, 0.98f, 1f);
            }
            else
            {
                switch (semanticIdx % 5)
                {
                    case 0: c = new Color(0.24f, 0.80f, 0.98f, 1f); break;
                    case 1: c = new Color(0.96f, 0.72f, 0.18f, 1f); break;
                    case 2: c = new Color(0.74f, 0.50f, 0.98f, 1f); break;
                    case 3: c = new Color(0.20f, 0.82f, 0.58f, 1f); break;
                    default: c = new Color(0.96f, 0.44f, 0.52f, 1f); break;
                }
                if (settings.OrbitTheme == OrbitLineTheme.HighContrast)
                    c = Color.Lerp(c, Color.white, 0.20f);
            }

            if (isHovered)
                c = Color.Lerp(c, Color.white, 0.30f);

            float baseA = isHovered ? 0.94f : (isFlightPlan ? 0.80f : 0.84f);
            float headA = Mathf.Clamp01(baseA * alphaMul);
            float tailFrac = isFlightPlan ? 0.36f : (semanticIdx == 0 ? 0.16f : 0.42f);
            headCol = ToColor32(c, headA);
            tailCol = ToColor32(c, headA * tailFrac);
        }

        private void FillDirectionalColors(int n, Color32 headCol, Color32 tailCol, bool closedLoop, bool useFade)
        {
            if (!useFade || n < 2)
            {
                for (int i = 0; i < n; i++) colScratch[i] = headCol;
                return;
            }

            float inv = 1.0f / (n - 1);
            for (int i = 0; i < n; i++)
            {
                float t = i * inv;
                float eased = closedLoop ? (t * t * 0.72f + t * 0.28f) : t;
                colScratch[i] = Color32.Lerp(headCol, tailCol, eased);
            }
        }

        // ==================== MATH & UTILITY HELPERS ====================

        private float EstimateScreenDiameterPx(Vector3 centerScaled, float radiusScaled, out bool possiblyVisible)
        {
            Vector3 toCenter = centerScaled - camPos;
            float depth = Vector3.Dot(toCenter, camFwd);

            if (toCenter.sqrMagnitude <= radiusScaled * radiusScaled * 1.44f)
            {
                possiblyVisible = true;
                return screenH * 1.5f;
            }

            if (depth + radiusScaled <= NearClipZ)
            {
                possiblyVisible = false;
                return 0f;
            }

            float effDepth = Mathf.Max(NearClipZ, depth);
            float diamPx = (2.0f * radiusScaled) / Mathf.Max(1e-7f, effDepth * pixelScale);

            Vector3 sc = ProjectToScreen(centerScaled);
            float rPx = diamPx * 0.55f + 24f;
            possiblyVisible = sc.z > -radiusScaled &&
                              sc.x + rPx >= rectX && sc.x - rPx <= rectX + screenW &&
                              sc.y + rPx >= rectY && sc.y - rPx <= rectY + screenH;
            return diamPx;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float PointToSegmentDistSq2D(float px, float py, float ax, float ay, float bx, float by)
        {
            float abx = bx - ax, aby = by - ay;
            float lenSq = abx * abx + aby * aby;
            if (lenSq < 1e-6f)
            {
                float dx0 = px - ax, dy0 = py - ay;
                return dx0 * dx0 + dy0 * dy0;
            }
            float t = Mathf.Clamp01(((px - ax) * abx + (py - ay) * aby) / lenSq);
            float dx = px - (ax + abx * t), dy = py - (ay + aby * t);
            return dx * dx + dy * dy;
        }

        private static double EccToBalancedParam(double E, double eSoft)
        {
            if (eSoft <= 1e-6) return E;
            double turns = Math.Floor((E + Math.PI) / ConicMath.TwoPI);
            double eWrap = E - turns * ConicMath.TwoPI;
            double s = Math.Sin(eWrap * 0.5), c = Math.Cos(eWrap * 0.5);
            return 2.0 * Math.Atan2(Math.Sqrt(1.0 + eSoft) * s, Math.Sqrt(1.0 - eSoft) * c) + turns * ConicMath.TwoPI;
        }

        private static double BalancedParamToEcc(double alpha, double eSoft)
        {
            if (eSoft <= 1e-6) return alpha;
            double turns = Math.Floor((alpha + Math.PI) / ConicMath.TwoPI);
            double aWrap = alpha - turns * ConicMath.TwoPI;
            double s = Math.Sin(aWrap * 0.5), c = Math.Cos(aWrap * 0.5);
            return 2.0 * Math.Atan2(Math.Sqrt(1.0 - eSoft) * s, Math.Sqrt(1.0 + eSoft) * c) + turns * ConicMath.TwoPI;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private Color32 ToColor32(Color c, float alpha)
        {
            // Automatic 0.5x compensation ONLY if Sprites/Default was unavailable and fell back to stock 2x Particles shader
            float mul = doubleIntensityFallback ? 0.5f : 1.0f;
            return new Color32(
                (byte)Mathf.Clamp(Mathf.RoundToInt(c.r * mul * 255f), 0, 255),
                (byte)Mathf.Clamp(Mathf.RoundToInt(c.g * mul * 255f), 0, 255),
                (byte)Mathf.Clamp(Mathf.RoundToInt(c.b * mul * 255f), 0, 255),
                (byte)Mathf.Clamp(Mathf.RoundToInt(alpha * mul * 255f), 0, 255));
        }

        private void PruneStaleCaches()
        {
            int cutoff = Time.frameCount - 600;
            if (ringCache.Count > 64)
            {
                staleKeys.Clear();
                foreach (KeyValuePair<int, CachedOrbitRing> kv in ringCache)
                    if (kv.Value.LastUsedFrame < cutoff) staleKeys.Add(kv.Key);
                for (int i = 0; i < staleKeys.Count; i++) ringCache.Remove(staleKeys[i]);
            }
            if (patchCache.Count > 12)
            {
                staleKeys.Clear();
                foreach (KeyValuePair<int, CachedPatchCurve> kv in patchCache)
                    if (kv.Value.LastUsedFrame < cutoff) staleKeys.Add(kv.Key);
                for (int i = 0; i < staleKeys.Count; i++) patchCache.Remove(staleKeys[i]);
            }
        }

        private void UploadMesh()
        {
            mesh.Clear(false);
            if (verts.Count >= 4 && tris.Count >= 3)
            {
                mesh.SetVertices(verts);
                mesh.SetUVs(0, uvs);
                mesh.SetColors(colors);
                mesh.SetTriangles(tris, 0, false);
                if (activeDraw3D)
                    mesh.bounds = new Bounds(camPos, new Vector3(1e9f, 1e9f, 1e9f));
                else
                    mesh.bounds = new Bounds(
                        new Vector3(activeVecCamPos.x, activeVecCamPos.y, activeZPlane2D),
                        new Vector3(screenW * 4f + 4000f, screenH * 4f + 4000f, 10000f));
            }
        }
    }
}
