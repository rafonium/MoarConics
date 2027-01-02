using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using MoarConics.Burst;
using Unity.Mathematics;
using UnityEngine;

namespace MoarConics
{
    internal enum OrbitSnapKind
    {
        None = 0,
        Pe = 1,
        Ap = 2,
        An = 3,
        Dn = 4
    }

    /// <summary>
    /// High-performance enhancement over KSP's native <see cref="PatchedConics.ScreenCast"/> delegate:
    /// 1. Pure-C# View-Projection matrix projection (eliminates Camera.WorldToScreenPoint C++ ICalls).
    /// 2. True Edge-On Angle Gate + 2D Bounding-Sphere Reject + direct Eccentric Anomaly stepping
    ///    (0.000 ms overhead when hovering empty space; instant edge-on clicking when viewing orbits sideways).
    /// 3. Smart Snap to Ap / Pe / AN / DN (12 px auto-snap or 24 px magnetic Alt-snap) with exact analytical UT.
    /// 4. Live Hovered-Patch &amp; Snap-Reticle state published cleanly to <see cref="VectorOrbitRenderer"/>.
    /// </summary>
    internal sealed class OrbitClickEnhancer : IDisposable
    {
        private const float AutoSnapRadiusPx = 12f;
        private const float AltSnapRadiusPx = 24f;
        private const float EdgeOnHitMarginPx = 12f;
        private const float EdgeOnCosThreshold = 0.26f; // ~15 deg from orbital plane

        private struct ProjCtx
        {
            public Matrix4x4 Vp;
            public float RectX;
            public float RectY;
            public float HalfW;
            public float HalfH;
            public Vector3 CamPos;
            public Vector3 CamFwd;
            public float PixelScale;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public bool Project(Vector3 p, out Vector3 screen)
            {
                float cw = Vp.m30 * p.x + Vp.m31 * p.y + Vp.m32 * p.z + Vp.m33;
                if (cw <= 0.05f)
                {
                    screen = new Vector3(0f, 0f, cw);
                    return false;
                }
                float invW = 1.0f / cw;
                float nx = (Vp.m00 * p.x + Vp.m01 * p.y + Vp.m02 * p.z + Vp.m03) * invW;
                float ny = (Vp.m10 * p.x + Vp.m11 * p.y + Vp.m12 * p.z + Vp.m13) * invW;
                screen = new Vector3(RectX + (nx + 1.0f) * HalfW, RectY + (ny + 1.0f) * HalfH, cw);
                return true;
            }
        }

        private readonly MoarConicsSettings settings;
        private PatchedConics.ScreenCastDelegate originalScreenCast;
        private bool installed;

        // Live per-frame hover & snap state read by VectorOrbitRenderer (frame-stamped so never stale)
        private int lastFrameStamp = -1;
        private PatchRendering hoveredPatch;
        private OrbitSnapKind snapKind;
        private Vector3 snapScaledPos;
        private double snapUT;

        // Mouse-steady micro-cache -> avoids repeating edge-on / landmark math when pointer & camera are still
        private Vector3 lastMousePos;
        private Vector3 lastCamPos;
        private Vector3 lastCamFwd;
        private bool lastAltHeld;
        private double lastEvalUT;
        private int lastPatchCount;
        private bool lastCachedResult;
        private PatchedConics.PatchCastHit lastCachedHit;
        private OrbitSnapKind lastCachedSnapKind;
        private Vector3 lastCachedSnapPos;

        public OrbitClickEnhancer(MoarConicsSettings settings)
        {
            this.settings = settings;
        }

        public PatchRendering HoveredPatch => Time.frameCount - lastFrameStamp <= 1 ? hoveredPatch : null;
        public OrbitSnapKind ActiveSnapKind => Time.frameCount - lastFrameStamp <= 1 ? snapKind : OrbitSnapKind.None;
        public Vector3 ActiveSnapScaledPos => snapScaledPos;
        public double ActiveSnapUT => snapUT;

        public void Install()
        {
            if (installed)
                return;
            originalScreenCast = PatchedConics.ScreenCast;
            if (originalScreenCast != null)
            {
                PatchedConics.ScreenCast = EnhancedScreenCast;
                installed = true;
            }
        }

        public void Dispose()
        {
            if (!installed)
                return;
            if (PatchedConics.ScreenCast == (PatchedConics.ScreenCastDelegate)EnhancedScreenCast)
                PatchedConics.ScreenCast = originalScreenCast;
            installed = false;
            hoveredPatch = null;
            snapKind = OrbitSnapKind.None;
        }

        private bool EnhancedScreenCast(
            Vector3 screenPos,
            List<PatchRendering> patchRenders,
            out PatchedConics.PatchCastHit hitInfo,
            float orbitPixelWidth,
            double maxUT,
            bool clampToPatches)
        {
            lastFrameStamp = Time.frameCount;
            hoveredPatch = null;
            snapKind = OrbitSnapKind.None;

            if (originalScreenCast == null)
            {
                hitInfo = default;
                return false;
            }

            if (settings == null || !settings.Enabled || !settings.EnableVectorOrbitLines || patchRenders == null || patchRenders.Count == 0)
                return originalScreenCast(screenPos, patchRenders, out hitInfo, orbitPixelWidth, maxUT, clampToPatches);

            Camera cam = PlanetariumCamera.Camera;
            if (cam == null)
                return originalScreenCast(screenPos, patchRenders, out hitInfo, orbitPixelWidth, maxUT, clampToPatches);

            Transform ct = cam.transform;
            Vector3 cPos = ct.position;
            Vector3 cFwd = ct.forward;
            bool altHeld = Input.GetKey(KeyCode.LeftAlt) || Input.GetKey(KeyCode.RightAlt);
            double nowUT = Planetarium.GetUniversalTime();

            // Fast steady-pointer memoization when mouse, camera, Alt key, and patch count haven't changed (< 0.12s UT drift)
            bool steady = (screenPos - lastMousePos).sqrMagnitude < 0.25f &&
                          (cPos - lastCamPos).sqrMagnitude < 1e-6f &&
                          Vector3.Dot(cFwd, lastCamFwd) > 0.99999f &&
                          altHeld == lastAltHeld &&
                          patchRenders.Count == lastPatchCount &&
                          Math.Abs(nowUT - lastEvalUT) < 0.12 &&
                          (!lastCachedResult || (lastCachedHit.pr != null && lastCachedHit.pr.enabled && lastCachedHit.pr.visible && lastCachedHit.pr.patch != null && lastCachedHit.pr.patch.activePatch));

            if (steady)
            {
                hitInfo = lastCachedHit;
                if (lastCachedResult)
                {
                    hoveredPatch = lastCachedHit.pr;
                    snapKind = lastCachedSnapKind;
                    snapScaledPos = lastCachedSnapPos;
                    snapUT = lastCachedHit.UTatTA;
                }
                return lastCachedResult;
            }

            bool hit = originalScreenCast(screenPos, patchRenders, out hitInfo, orbitPixelWidth, maxUT, clampToPatches);

            Rect prRect = cam.pixelRect;
            ProjCtx proj = new ProjCtx
            {
                Vp = cam.projectionMatrix * cam.worldToCameraMatrix,
                RectX = prRect.x,
                RectY = prRect.y,
                HalfW = prRect.width * 0.5f,
                HalfH = prRect.height * 0.5f,
                CamPos = cPos,
                CamFwd = cFwd,
                PixelScale = 2.0f * Mathf.Tan(cam.fieldOfView * 0.5f * Mathf.Deg2Rad) / Mathf.Max(1f, prRect.height)
            };

            // 1. Edge-On Click Fix: ONLY scans patches that pass true edge-on angle gate + 2D bounding disk check!
            if (!hit && settings.OrbitEdgeOnClickFix)
            {
                float hitRad = Mathf.Max(orbitPixelWidth, EdgeOnHitMarginPx);
                hit = TryEdgeOnScreenCast(cam, in proj, screenPos, patchRenders, nowUT, hitRad, maxUT, clampToPatches, out hitInfo);
            }

            // 2. Smart Snap to Ap / Pe / AN / DN (auto within 12 px or 24 px while holding Alt)
            if (settings.OrbitSmartSnap || altHeld)
            {
                float snapRad = altHeld ? AltSnapRadiusPx : AutoSnapRadiusPx;
                if (TrySnapToLandmark(in proj, screenPos, patchRenders, hit ? hitInfo.pr : null, nowUT, snapRad, maxUT, out PatchedConics.PatchCastHit snapHit, out OrbitSnapKind kind, out Vector3 scaledPt))
                {
                    hitInfo = snapHit;
                    hit = true;
                    snapKind = kind;
                    snapScaledPos = scaledPt;
                    snapUT = snapHit.UTatTA;
                }
            }

            if (hit && hitInfo.pr != null)
                hoveredPatch = hitInfo.pr;

            lastMousePos = screenPos;
            lastCamPos = cPos;
            lastCamFwd = cFwd;
            lastAltHeld = altHeld;
            lastEvalUT = nowUT;
            lastPatchCount = patchRenders.Count;
            lastCachedResult = hit;
            lastCachedHit = hitInfo;
            lastCachedSnapKind = snapKind;
            lastCachedSnapPos = snapScaledPos;

            return hit;
        }

        private static bool TryEdgeOnScreenCast(
            Camera cam,
            in ProjCtx proj,
            Vector3 screenPos,
            List<PatchRendering> patchRenders,
            double nowUT,
            float hitWidthPx,
            double maxUT,
            bool clampToPatches,
            out PatchedConics.PatchCastHit bestHit)
        {
            bestHit = default;
            float bestDistSq = hitWidthPx * hitWidthPx;
            bool found = false;

            Vector2 mouse2D = new Vector2(screenPos.x, screenPos.y);
            Vector3 rayDir = cam.ScreenPointToRay(screenPos).direction;
            CelestialFrameData zup = OrbitMarshal.PackZup();
            double invScale = ScaledSpace.InverseScaleFactor;

            int count = patchRenders.Count;
            for (int i = 0; i < count; i++)
            {
                PatchRendering pr = patchRenders[i];
                if (pr == null || !pr.enabled || !pr.visible || pr.patch == null || !pr.patch.activePatch || pr.patch.referenceBody == null)
                    continue;

                Orbit o = pr.patch;
                bool isLocal = pr.relativityMode == PatchRendering.RelativityMode.LOCAL_TO_BODIES;

                // True Edge-On Gate: stock analytical plane raycast is already exact on face-on elliptical LOCAL_TO_BODIES orbits!
                if (isLocal && o.eccentricity < 1.0)
                {
                    Vector3 orbNorm = ((Vector3)o.GetOrbitNormal().xzy).normalized;
                    if (Mathf.Abs(Vector3.Dot(rayDir, orbNorm)) >= EdgeOnCosThreshold)
                        continue;

                    // 2D bounding disk early reject -> 0 samples when cursor is far away from this body's orbit!
                    if (!IsMouseInsideOrbitBoundingDisk(in proj, pr.cb, (float)(o.ApR * invScale), mouse2D, hitWidthPx + 24f))
                        continue;
                }

                double tStart = Math.Max(nowUT, o.StartUT);
                double tEnd = ResolvePatchEndUT(o, tStart);
                if (maxUT > 0.0 && tEnd > maxUT)
                    tEnd = maxUT;
                if (tEnd <= tStart + 1e-3 || double.IsNaN(tEnd) || double.IsInfinity(tEnd))
                    continue;

                // Fast direct-anomaly coarse scan (zero iterative Kepler solves for ellipses!)
                ConicOrbitData conic = OrbitMarshal.PackOrbit(o);
                double e = conic.Eccentricity;
                bool useDirectEll = isLocal && e < 1.0;

                const int coarseSamples = 40;
                double invN = 1.0 / (coarseSamples - 1);
                double localBestParam = 0.0;
                float localBestSq = float.MaxValue;
                int bestIdx = -1;

                if (useDirectEll)
                {
                    double obt0 = ConicMath.GetObTAtUT(in conic, tStart);
                    double E0 = ConicMath.SolveEccentricAnomaly(obt0 * conic.MeanMotion, e);
                    double E1;
                    bool fullOrb = (tEnd - tStart) >= o.period * 0.998;
                    if (fullOrb)
                    {
                        E1 = E0 + ConicMath.TwoPI;
                    }
                    else
                    {
                        double obt1 = ConicMath.GetObTAtUT(in conic, tEnd);
                        double E1Raw = ConicMath.SolveEccentricAnomaly(obt1 * conic.MeanMotion, e);
                        double dE = (E1Raw - E0) % ConicMath.TwoPI;
                        if (dE <= 1e-7) dE += ConicMath.TwoPI;
                        E1 = E0 + dE;
                    }

                    Vector3 bodyScaled = pr.cb;
                    for (int s = 0; s < coarseSamples; s++)
                    {
                        double E = E0 + (E1 - E0) * (s * invN);
                        double3 orbPt = ConicMath.GetOrbitFramePositionFromAnomaly(in conic, E);
                        double3 loc = ConicMath.SwizzleXzy(zup.WorldToLocal(orbPt));
                        Vector3 sp3 = new Vector3(
                            bodyScaled.x + (float)(loc.x * invScale),
                            bodyScaled.y + (float)(loc.y * invScale),
                            bodyScaled.z + (float)(loc.z * invScale));

                        if (!proj.Project(sp3, out Vector3 sc))
                            continue;

                        float dx = sc.x - mouse2D.x;
                        float dy = sc.y - mouse2D.y;
                        float dSq = dx * dx + dy * dy;
                        if (dSq < localBestSq)
                        {
                            localBestSq = dSq;
                            localBestParam = E;
                            bestIdx = s;
                        }
                    }

                    float coarseLimit = Mathf.Max(hitWidthPx * 6f, 72f);
                    if (bestIdx < 0 || localBestSq > coarseLimit * coarseLimit)
                        continue;

                    // 9-step golden-section refinement directly in Eccentric Anomaly E (zero Kepler solves!)
                    double stepE = (E1 - E0) * invN;
                    double lo = Math.Max(E0, localBestParam - stepE);
                    double hi = Math.Min(E1, localBestParam + stepE);
                    const double invPhi = 0.6180339887498949;
                    double c1 = hi - (hi - lo) * invPhi;
                    double c2 = lo + (hi - lo) * invPhi;
                    float f1 = EvalDirectEllDistSq(in proj, in conic, in zup, bodyScaled, invScale, c1, mouse2D, out _, out _);
                    float f2 = EvalDirectEllDistSq(in proj, in conic, in zup, bodyScaled, invScale, c2, mouse2D, out _, out _);

                    for (int it = 0; it < 9; it++)
                    {
                        if (f1 < f2)
                        {
                            hi = c2; c2 = c1; f2 = f1;
                            c1 = hi - (hi - lo) * invPhi;
                            f1 = EvalDirectEllDistSq(in proj, in conic, in zup, bodyScaled, invScale, c1, mouse2D, out _, out _);
                        }
                        else
                        {
                            lo = c1; c1 = c2; f1 = f2;
                            c2 = lo + (hi - lo) * invPhi;
                            f2 = EvalDirectEllDistSq(in proj, in conic, in zup, bodyScaled, invScale, c2, mouse2D, out _, out _);
                        }
                    }

                    double finalE = 0.5 * (lo + hi);
                    float finalSq = EvalDirectEllDistSq(in proj, in conic, in zup, bodyScaled, invScale, finalE, mouse2D, out Vector3 finalScaled, out Vector3 finalScreen);
                    if (finalSq < bestDistSq)
                    {
                        double finalTA = ConicMath.GetTrueAnomaly(e, finalE);
                        if (finalTA < 0.0) finalTA += ConicMath.TwoPI;
                        double finalUT = tStart + ComputeEllDeltaT(in conic, finalE, tStart);
                        if (clampToPatches && (finalUT < o.StartUT - 1.0 || (o.patchEndTransition != Orbit.PatchTransitionType.FINAL && finalUT > o.EndUT + 1.0)))
                            continue;

                        bestDistSq = finalSq;
                        bestHit = BuildPatchHit(pr, o, finalTA, finalUT, finalScaled, finalScreen);
                        found = true;
                    }
                }
                else
                {
                    // Hyperbolic or non-local RelativityMode fallback using pure-C# projection
                    double span = tEnd - tStart;
                    for (int s = 0; s < coarseSamples; s++)
                    {
                        double ut = tStart + span * (s * invN);
                        double ta = o.TrueAnomalyAtUT(ut);
                        if (double.IsNaN(ta) || double.IsInfinity(ta))
                            continue;

                        Vector3 sp3 = pr.GetScaledSpacePointFromTA(ta, ut);
                        if (!proj.Project(sp3, out Vector3 sc))
                            continue;

                        float dx = sc.x - mouse2D.x;
                        float dy = sc.y - mouse2D.y;
                        float dSq = dx * dx + dy * dy;
                        if (dSq < localBestSq)
                        {
                            localBestSq = dSq;
                            localBestParam = ut;
                            bestIdx = s;
                        }
                    }

                    float coarseLimit = Mathf.Max(hitWidthPx * 6f, 72f);
                    if (bestIdx < 0 || localBestSq > coarseLimit * coarseLimit)
                        continue;

                    double dtStep = span * invN;
                    double lo = Math.Max(tStart, localBestParam - dtStep);
                    double hi = Math.Min(tEnd, localBestParam + dtStep);
                    const double invPhi = 0.6180339887498949;
                    double c1 = hi - (hi - lo) * invPhi;
                    double c2 = lo + (hi - lo) * invPhi;
                    float f1 = EvalGeneralDistSq(in proj, pr, o, c1, mouse2D, out _, out _, out _);
                    float f2 = EvalGeneralDistSq(in proj, pr, o, c2, mouse2D, out _, out _, out _);

                    for (int it = 0; it < 9; it++)
                    {
                        if (f1 < f2)
                        {
                            hi = c2; c2 = c1; f2 = f1;
                            c1 = hi - (hi - lo) * invPhi;
                            f1 = EvalGeneralDistSq(in proj, pr, o, c1, mouse2D, out _, out _, out _);
                        }
                        else
                        {
                            lo = c1; c1 = c2; f1 = f2;
                            c2 = lo + (hi - lo) * invPhi;
                            f2 = EvalGeneralDistSq(in proj, pr, o, c2, mouse2D, out _, out _, out _);
                        }
                    }

                    double finalUT = 0.5 * (lo + hi);
                    float finalSq = EvalGeneralDistSq(in proj, pr, o, finalUT, mouse2D, out double finalTA, out Vector3 finalScaled, out Vector3 finalScreen);
                    if (finalSq < bestDistSq)
                    {
                        if (clampToPatches && (finalUT < o.StartUT - 1.0 || (o.patchEndTransition != Orbit.PatchTransitionType.FINAL && finalUT > o.EndUT + 1.0)))
                            continue;

                        bestDistSq = finalSq;
                        bestHit = BuildPatchHit(pr, o, finalTA, finalUT, finalScaled, finalScreen);
                        found = true;
                    }
                }
            }

            return found;
        }

        private static bool IsMouseInsideOrbitBoundingDisk(in ProjCtx proj, Vector3 centerScaled, float radiusScaled, Vector2 mouse2D, float padPx)
        {
            Vector3 toCenter = centerScaled - proj.CamPos;
            if (toCenter.sqrMagnitude <= radiusScaled * radiusScaled * 1.44f)
                return true;

            float depth = Vector3.Dot(toCenter, proj.CamFwd);
            if (depth + radiusScaled <= 0.05f)
                return false;

            if (!proj.Project(centerScaled, out Vector3 sc))
                return true;

            float radPx = radiusScaled / Mathf.Max(1e-7f, Mathf.Max(0.05f, depth) * proj.PixelScale) + padPx;
            float dx = sc.x - mouse2D.x;
            float dy = sc.y - mouse2D.y;
            return (dx * dx + dy * dy) <= radPx * radPx;
        }

        private static float EvalDirectEllDistSq(
            in ProjCtx proj,
            in ConicOrbitData conic,
            in CelestialFrameData zup,
            Vector3 bodyScaled,
            double invScale,
            double E,
            Vector2 mouse2D,
            out Vector3 scaledPos,
            out Vector3 screenPos)
        {
            double3 orbPt = ConicMath.GetOrbitFramePositionFromAnomaly(in conic, E);
            double3 loc = ConicMath.SwizzleXzy(zup.WorldToLocal(orbPt));
            scaledPos = new Vector3(
                bodyScaled.x + (float)(loc.x * invScale),
                bodyScaled.y + (float)(loc.y * invScale),
                bodyScaled.z + (float)(loc.z * invScale));
            if (!proj.Project(scaledPos, out screenPos))
                return float.MaxValue;
            float dx = screenPos.x - mouse2D.x;
            float dy = screenPos.y - mouse2D.y;
            return dx * dx + dy * dy;
        }

        private static double ComputeEllDeltaT(in ConicOrbitData conic, double E, double tStart)
        {
            double obtTgt = ConicMath.GetMeanAnomaly(in conic, E) / conic.MeanMotion;
            double obtStart = ConicMath.GetObTAtUT(in conic, tStart);
            double dt = obtTgt - obtStart;
            if (dt < 0.0) dt += conic.Period;
            return dt;
        }

        private static bool TrySnapToLandmark(
            in ProjCtx proj,
            Vector3 screenPos,
            List<PatchRendering> patchRenders,
            PatchRendering preferredPatch,
            double nowUT,
            float snapRadiusPx,
            double maxUT,
            out PatchedConics.PatchCastHit bestHit,
            out OrbitSnapKind bestKind,
            out Vector3 bestScaled)
        {
            bestHit = default;
            bestKind = OrbitSnapKind.None;
            bestScaled = Vector3.zero;

            float bestDistSq = snapRadiusPx * snapRadiusPx;
            Vector2 mouse2D = new Vector2(screenPos.x, screenPos.y);

            ITargetable target = FlightGlobals.fetch != null ? FlightGlobals.fetch.VesselTarget : null;
            Orbit targetOrbit = target != null ? target.GetOrbit() : null;

            int count = patchRenders.Count;
            for (int i = 0; i < count; i++)
            {
                PatchRendering pr = patchRenders[i];
                if (pr == null || !pr.enabled || !pr.visible || pr.patch == null || !pr.patch.activePatch || pr.patch.referenceBody == null)
                    continue;
                if (preferredPatch != null && !ReferenceEquals(pr, preferredPatch))
                    continue;

                Orbit o = pr.patch;
                double tStart = Math.Max(nowUT, o.StartUT);
                double tEnd = ResolvePatchEndUT(o, tStart);
                if (maxUT > 0.0 && tEnd > maxUT)
                    tEnd = maxUT;
                if (tEnd <= tStart + 1.0 || double.IsNaN(tEnd) || double.IsInfinity(tEnd))
                    continue;

                ConicOrbitData conic = OrbitMarshal.PackOrbit(o);

                // 1. Periapsis (TA = 0)
                if (o.PeR > o.referenceBody.Radius * 0.95)
                {
                    if (TryResolveLandmarkUT(in conic, o, 0.0, tStart, tEnd, out double peUT))
                        CheckCandidate(in proj, pr, o, 0.0, peUT, OrbitSnapKind.Pe, mouse2D, ref bestDistSq, ref bestHit, ref bestKind, ref bestScaled);
                }

                // 2. Apoapsis (TA = PI, elliptical only)
                if (o.eccentricity < 1.0 && o.eccentricity > 1e-4)
                {
                    if (TryResolveLandmarkUT(in conic, o, Math.PI, tStart, tEnd, out double apUT))
                        CheckCandidate(in proj, pr, o, Math.PI, apUT, OrbitSnapKind.Ap, mouse2D, ref bestDistSq, ref bestHit, ref bestKind, ref bestScaled);
                }

                // 3. Ascending / Descending Nodes (relative to target orbit if same body, else equatorial plane)
                Vector3d refNormal = (targetOrbit != null && targetOrbit.referenceBody == o.referenceBody)
                    ? targetOrbit.OrbitFrame.Z
                    : Planetarium.Zup.Z;

                Vector3d anDir = Vector3d.Cross(refNormal, o.OrbitFrame.Z);
                if (anDir.sqrMagnitude > 1e-8)
                {
                    double taAn = Math.Atan2(Vector3d.Dot(anDir, o.OrbitFrame.Y), Vector3d.Dot(anDir, o.OrbitFrame.X));
                    double taDn = taAn + Math.PI;
                    if (taAn < 0.0) taAn += ConicMath.TwoPI;
                    taDn %= ConicMath.TwoPI;
                    if (taDn < 0.0) taDn += ConicMath.TwoPI;

                    if (TryResolveLandmarkUT(in conic, o, taAn, tStart, tEnd, out double anUT))
                        CheckCandidate(in proj, pr, o, taAn, anUT, OrbitSnapKind.An, mouse2D, ref bestDistSq, ref bestHit, ref bestKind, ref bestScaled);

                    if (TryResolveLandmarkUT(in conic, o, taDn, tStart, tEnd, out double dnUT))
                        CheckCandidate(in proj, pr, o, taDn, dnUT, OrbitSnapKind.Dn, mouse2D, ref bestDistSq, ref bestHit, ref bestKind, ref bestScaled);
                }
            }

            return bestKind != OrbitSnapKind.None;
        }

        private static void CheckCandidate(
            in ProjCtx proj,
            PatchRendering pr,
            Orbit o,
            double ta,
            double ut,
            OrbitSnapKind kind,
            Vector2 mouse2D,
            ref float bestDistSq,
            ref PatchedConics.PatchCastHit bestHit,
            ref OrbitSnapKind bestKind,
            ref Vector3 bestScaled)
        {
            Vector3 sp3 = pr.GetScaledSpacePointFromTA(ta, ut);
            if (!proj.Project(sp3, out Vector3 sc))
                return;

            float dx = sc.x - mouse2D.x;
            float dy = sc.y - mouse2D.y;
            float dSq = dx * dx + dy * dy;
            if (dSq < bestDistSq)
            {
                bestDistSq = dSq;
                bestKind = kind;
                bestScaled = sp3;
                bestHit = BuildPatchHit(pr, o, ta, ut, sp3, sc);
            }
        }

        private static bool TryResolveLandmarkUT(in ConicOrbitData conic, Orbit o, double ta, double tStart, double tEnd, out double ut)
        {
            ut = 0.0;
            if (o.eccentricity >= 1.0)
            {
                double asym = Math.Acos(-1.0 / o.eccentricity);
                double taSigned = ta > Math.PI ? ta - ConicMath.TwoPI : ta;
                if (Math.Abs(taSigned) >= asym - 1e-4)
                    return false;
                double dt = o.GetDTforTrueAnomaly(taSigned, 0.0);
                double baseUt = o.epoch + (o.ObT - o.ObTAtEpoch);
                ut = baseUt + dt;
                return ut >= tStart && ut <= tEnd;
            }

            double obtTarget = ConicMath.GetObTAtTrueAnomaly(in conic, ta);
            double obtStart = o.getObtAtUT(tStart);
            double dtEll = obtTarget - obtStart;
            if (dtEll < 0.0)
                dtEll += o.period;
            ut = tStart + dtEll;
            return ut >= tStart && ut <= tEnd;
        }

        private static double ResolvePatchEndUT(Orbit o, double tStart)
        {
            if (o.patchEndTransition != Orbit.PatchTransitionType.FINAL && o.EndUT > tStart)
                return o.EndUT;
            if (o.eccentricity < 1.0 && o.period > 1.0 && !double.IsInfinity(o.period))
                return tStart + o.period;
            if (o.EndUT > tStart && !double.IsInfinity(o.EndUT))
                return o.EndUT;
            return tStart + 3600.0;
        }

        private static float EvalGeneralDistSq(
            in ProjCtx proj,
            PatchRendering pr,
            Orbit o,
            double ut,
            Vector2 mouse2D,
            out double ta,
            out Vector3 scaledPos,
            out Vector3 screenPos)
        {
            ta = o.TrueAnomalyAtUT(ut);
            if (double.IsNaN(ta) || double.IsInfinity(ta))
            {
                scaledPos = Vector3.zero;
                screenPos = Vector3.zero;
                return float.MaxValue;
            }

            scaledPos = pr.GetScaledSpacePointFromTA(ta, ut);
            if (!proj.Project(scaledPos, out screenPos))
                return float.MaxValue;

            float dx = screenPos.x - mouse2D.x;
            float dy = screenPos.y - mouse2D.y;
            return dx * dx + dy * dy;
        }

        private static PatchedConics.PatchCastHit BuildPatchHit(
            PatchRendering pr,
            Orbit o,
            double ta,
            double ut,
            Vector3 scaledPos,
            Vector3 screenPos)
        {
            Vector3 origin = pr.cb;
            return new PatchedConics.PatchCastHit
            {
                pr = pr,
                mouseTA = ta,
                UTatTA = ut,
                orbitOrigin = origin,
                hitPoint = scaledPos - origin,
                orbitPoint = scaledPos,
                radiusAtTA = o.RadiusAtTrueAnomaly(ta) * ScaledSpace.InverseScaleFactor,
                orbitScreenPoint = new Vector3(screenPos.x, screenPos.y, 0f)
            };
        }
    }
}
