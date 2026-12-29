using System.Collections.Generic;
using MoarConics.Burst;
using Unity.Mathematics;
using UnityEngine;

namespace MoarConics
{
    /// <summary>
    /// Zero-GC Map View finite-burn ghost ribbon renderer attached to <see cref="PlanetariumCamera.Camera"/>.
    /// Reuses a single dynamic <see cref="Mesh"/> and preallocated lists with KSP's native
    /// <c>MapView.fetch.orbitLinesMaterial</c> (layer 24/31, Deferred &amp; Scatterer safe).
    /// Pays 0.00 ms/frame and 0 B/frame GC when hidden or when camera &amp; burn state are steady.
    /// </summary>
    internal sealed class FiniteBurnMapOverlay : MonoBehaviour
    {
        private const float BurnArcWidthPx = 3.6f;
        private const float PostOrbitWidthPx = 2.2f;

        private static readonly Color32 BurnArcStartColor = new Color32(255, 168, 40, 235);
        private static readonly Color32 BurnArcEndColor = new Color32(255, 92, 24, 245);
        private static readonly Color32 PostOrbitColor = new Color32(64, 224, 255, 165);
        private static readonly Color32 PostOrbitImpactColor = new Color32(255, 68, 68, 210);

        private GameObject meshGo;
        private Mesh mesh;
        private MeshRenderer meshRenderer;
        private Material material;

        private readonly List<Vector3> verts = new List<Vector3>(1024);
        private readonly List<Vector2> uvs = new List<Vector2>(1024);
        private readonly List<Color32> colors = new List<Color32>(1024);
        private readonly List<int> tris = new List<int>(3072);

        private ManeuverNodeTools tools;
        private MoarConicsSettings settings;

        // Dirty-check state -> 0 rebuilds when camera & finite-burn data haven't moved
        private int lastSeq = -1;
        private bool lastDraw3D;
        private Vector3 lastCamPos;
        private Vector3 lastCamFwd;
        private float lastCamFov;
        private int lastScreenH;
        private Vector3d lastBodyPos;

        public void Bind(ManeuverNodeTools tools, MoarConicsSettings settings)
        {
            this.tools = tools;
            this.settings = settings;
        }

        private void Awake()
        {
            material = MapView.fetch != null ? MapView.fetch.orbitLinesMaterial : null;
            meshGo = new GameObject("MoarConics_FiniteBurnGhostMesh");
            meshGo.layer = MapView.Draw3DLines ? 24 : 31;

            MeshFilter mf = meshGo.AddComponent<MeshFilter>();
            mesh = new Mesh { name = "MoarConicsFiniteBurnRibbon" };
            mesh.MarkDynamic();
            mf.sharedMesh = mesh;

            meshRenderer = meshGo.AddComponent<MeshRenderer>();
            meshRenderer.receiveShadows = false;
            meshRenderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            meshRenderer.sharedMaterial = material;
            meshRenderer.enabled = false;
        }

        private void OnDestroy()
        {
            if (mesh != null) Destroy(mesh);
            if (meshGo != null) Destroy(meshGo);
            mesh = null;
            meshGo = null;
            meshRenderer = null;
        }

        private void OnPreRender()
        {
            if (meshRenderer == null || mesh == null)
                return;

            bool show = MapView.MapIsEnabled &&
                        settings != null && settings.ShowFiniteBurnGhost &&
                        tools != null && tools.HasFiniteBurnCache && tools.FiniteBurnBody != null &&
                        tools.LastFiniteBurn.ArcPointCount >= 2;

            if (!show)
            {
                if (meshRenderer.enabled)
                    meshRenderer.enabled = false;
                lastSeq = -1;
                return;
            }

            Camera cam = PlanetariumCamera.Camera;
            if (cam == null)
            {
                meshRenderer.enabled = false;
                return;
            }

            if (material == null && MapView.fetch != null)
            {
                material = MapView.fetch.orbitLinesMaterial;
                meshRenderer.sharedMaterial = material;
            }

            bool draw3D = MapView.Draw3DLines;
            int desiredLayer = draw3D ? 24 : 31;
            if (meshGo.layer != desiredLayer)
                meshGo.layer = desiredLayer;

            Transform ct = cam.transform;
            Vector3 camPos = ct.position;
            Vector3 camFwd = ct.forward;
            float camFov = cam.fieldOfView;
            int screenH = Screen.height;
            Vector3d bodyPos = tools.FiniteBurnBody.position;
            int seq = tools.FiniteBurnSequence;

            bool dirty = seq != lastSeq ||
                         draw3D != lastDraw3D ||
                         screenH != lastScreenH ||
                         Mathf.Abs(camFov - lastCamFov) > 0.01f ||
                         (camPos - lastCamPos).sqrMagnitude > 1e-4f ||
                         Vector3.Dot(camFwd, lastCamFwd) < 0.99995f ||
                         (bodyPos - lastBodyPos).sqrMagnitude > 100.0;

            if (!dirty)
            {
                if (!meshRenderer.enabled)
                    meshRenderer.enabled = true;
                return;
            }

            lastSeq = seq;
            lastDraw3D = draw3D;
            lastCamPos = camPos;
            lastCamFwd = camFwd;
            lastCamFov = camFov;
            lastScreenH = screenH;
            lastBodyPos = bodyPos;

            RebuildMesh(cam, bodyPos, camPos, camFwd, ct.up, screenH);
            meshRenderer.enabled = verts.Count >= 4;
        }

        private void RebuildMesh(Camera cam, Vector3d bodyPos, Vector3 camPos, Vector3 camFwd, Vector3 camUp, int screenH)
        {
            verts.Clear();
            uvs.Clear();
            colors.Clear();
            tris.Clear();

            float pixelScale = 2.0f * Mathf.Tan(cam.fieldOfView * 0.5f * Mathf.Deg2Rad) / Mathf.Max(1, screenH);
            CelestialFrameData zup = OrbitMarshal.PackZup();

            // 1. Draw bright amber->orange Finite-Burn Thrust Arc
            int arcN = tools.LastFiniteBurn.ArcPointCount;
            if (arcN >= 2)
            {
                AppendPolylineRibbon(
                    tools.GhostArcPoints, arcN, in zup, bodyPos,
                    camPos, camFwd, camUp, pixelScale,
                    BurnArcWidthPx, BurnArcStartColor, BurnArcEndColor, dashed: false);
            }

            // 2. Draw cyan (or red if impact warning) Post-Burn Finite Orbit Ghost
            int postN = tools.LastFiniteBurn.PostOrbitPointCount;
            if (postN >= 2)
            {
                Color32 postCol = tools.LastFiniteBurn.ImpactWarning != 0 ? PostOrbitImpactColor : PostOrbitColor;
                AppendPolylineRibbon(
                    tools.GhostPostOrbitPoints, postN, in zup, bodyPos,
                    camPos, camFwd, camUp, pixelScale,
                    PostOrbitWidthPx, postCol, postCol, dashed: true);
            }

            mesh.Clear();
            if (verts.Count >= 4)
            {
                mesh.SetVertices(verts);
                mesh.SetUVs(0, uvs);
                mesh.SetColors(colors);
                mesh.SetTriangles(tris, 0);
                mesh.RecalculateBounds();
            }
        }

        private void AppendPolylineRibbon(
            double3[] orbitFramePts,
            int count,
            in CelestialFrameData zup,
            Vector3d bodyPos,
            Vector3 camPos,
            Vector3 camFwd,
            Vector3 camUp,
            float pixelScale,
            float widthPx,
            Color32 colStart,
            Color32 colEnd,
            bool dashed)
        {
            float halfWFactor = widthPx * 0.5f * pixelScale;
            Vector3 prevScaled = Vector3.zero;
            bool hasPrev = false;

            for (int i = 0; i < count; i++)
            {
                double3 pLocal = ConicMath.SwizzleXzy(zup.WorldToLocal(orbitFramePts[i]));
                Vector3d worldPos = bodyPos + new Vector3d(pLocal.x, pLocal.y, pLocal.z);
                Vector3 scaled = ScaledSpace.LocalToScaledSpace(worldPos);

                if (hasPrev)
                {
                    if (!dashed || (i & 1) == 1)
                    {
                        float t0 = (float)(i - 1) / (float)(count - 1);
                        float t1 = (float)i / (float)(count - 1);
                        Color32 c0 = Color32.Lerp(colStart, colEnd, t0);
                        Color32 c1 = Color32.Lerp(colStart, colEnd, t1);
                        AddSegmentQuad(prevScaled, scaled, camPos, camFwd, camUp, halfWFactor, c0, c1);
                    }
                }

                prevScaled = scaled;
                hasPrev = true;
            }
        }

        private void AddSegmentQuad(
            Vector3 a,
            Vector3 b,
            Vector3 camPos,
            Vector3 camFwd,
            Vector3 camUp,
            float halfWFactor,
            Color32 ca,
            Color32 cb)
        {
            Vector3 seg = b - a;
            if (seg.sqrMagnitude < 1e-12f)
                return;

            Vector3 mid = (a + b) * 0.5f;
            float depth = Vector3.Dot(mid - camPos, camFwd);
            if (depth <= 0.01f)
                return;

            Vector3 side = Vector3.Cross(seg, mid - camPos);
            float sideSq = side.sqrMagnitude;
            if (sideSq < 1e-12f)
                side = camUp;
            else
                side /= Mathf.Sqrt(sideSq);

            float halfW = depth * halfWFactor;
            Vector3 offset = side * halfW;

            int vBase = verts.Count;
            verts.Add(a - offset);
            verts.Add(a + offset);
            verts.Add(b - offset);
            verts.Add(b + offset);

            uvs.Add(new Vector2(0f, 0f));
            uvs.Add(new Vector2(0f, 1f));
            uvs.Add(new Vector2(1f, 0f));
            uvs.Add(new Vector2(1f, 1f));

            colors.Add(ca);
            colors.Add(ca);
            colors.Add(cb);
            colors.Add(cb);

            tris.Add(vBase + 0);
            tris.Add(vBase + 1);
            tris.Add(vBase + 2);
            tris.Add(vBase + 2);
            tris.Add(vBase + 1);
            tris.Add(vBase + 3);
        }
    }
}
