using System;
using System.Diagnostics;
using System.Threading;
using MoarConics.Burst;
using Unity.Mathematics;
using Debug = UnityEngine.Debug;

namespace MoarConics
{
    /// <summary>
    /// Installs KSP's native static delegates on <see cref="PatchedConics"/> and <see cref="Orbit"/>
    /// to dispatch orbital math into <see cref="OrbitSolverBurstKernels"/> with persistent zero-init
    /// scratch buffers, O(1) per-frame sibling lookup, and full KSPCommunityFixes BSP compatibility.
    /// </summary>
    internal sealed unsafe class PatchedConicsBridge : IDisposable
    {
        private readonly MoarConicsSettings settings;
        private readonly CelestialBodyOrbitCache bodyCache;

        private PatchedConics.CalculatePatchDelegate originalCalculatePatch;
        private Orbit.FindClosestPointsDelegate originalFindClosestPoints;
        private Orbit.SolveClosestApproachDelegate originalSolveClosestApproach;
        private Orbit.SolveSOI_Delegate originalSolveSOI;
        private Orbit.SolveSOI_BSPDelegate originalSolveSOI_BSP;

        private bool installed;
        private bool hookedCalculatePatch;
        private bool hookedFindClosestPoints;
        private bool hookedSolveClosestApproach;
        private bool hookedSolveSOI;
        private bool hookedSolveSOI_BSP;
        private bool detectedKspcfBsp;
        private bool loggedErrorOnce;

        public bool IsInstalled => installed;
        public bool DetectedKspcfBsp => detectedKspcfBsp;
        public bool EffectiveUseBspSoi => settings.SoiSolverMode == SoiSolverPreference.BSP
            || (settings.SoiSolverMode == SoiSolverPreference.Auto && detectedKspcfBsp);
        public int CachedParentCount => bodyCache.CachedParentCount;
        public int CachedBodyCount => bodyCache.TotalCelestialBodyOrbits;
        internal CelestialBodyOrbitCache BodyCache => bodyCache;

        public PatchedConicsBridge(MoarConicsSettings settings)
        {
            this.settings = settings;
            bodyCache = new CelestialBodyOrbitCache();
        }

        public void Install()
        {
            if (installed)
                return;

            originalCalculatePatch = PatchedConics.CalculatePatch;
            originalFindClosestPoints = Orbit.FindClosestPoints;
            originalSolveClosestApproach = Orbit.SolveClosestApproach;
            originalSolveSOI = Orbit.SolveSOI;
            originalSolveSOI_BSP = Orbit.SolveSOI_BSP;

            detectedKspcfBsp = originalSolveSOI != null &&
                string.Equals(originalSolveSOI.Method.Name, "_SolveSOI_BSP", StringComparison.Ordinal);

            if (IsStockDelegate(originalCalculatePatch, typeof(PatchedConics)))
            {
                PatchedConics.CalculatePatch = BurstCalculatePatch;
                hookedCalculatePatch = true;
            }
            else
            {
                Debug.Log("[MoarConics] Skipping PatchedConics.CalculatePatch hook (already replaced by " +
                          originalCalculatePatch?.Method.DeclaringType?.FullName + ").");
            }

            if (IsStockDelegate(originalFindClosestPoints, typeof(Orbit)))
            {
                Orbit.FindClosestPoints = BurstFindClosestPoints;
                hookedFindClosestPoints = true;
            }

            if (IsStockDelegate(originalSolveClosestApproach, typeof(Orbit)))
            {
                Orbit.SolveClosestApproach = BurstSolveClosestApproach;
                hookedSolveClosestApproach = true;
            }

            if (IsStockDelegate(originalSolveSOI, typeof(Orbit)))
            {
                Orbit.SolveSOI = BurstSolveSOI;
                hookedSolveSOI = true;
            }

            if (IsStockDelegate(originalSolveSOI_BSP, typeof(Orbit)))
            {
                Orbit.SolveSOI_BSP = BurstSolveSOI_BSP;
                hookedSolveSOI_BSP = true;
            }

            installed = true;
        }

        public void InvalidateCache()
        {
            bodyCache.Invalidate();
        }

        public void Uninstall()
        {
            if (!installed)
                return;

            if (hookedCalculatePatch && PatchedConics.CalculatePatch == (PatchedConics.CalculatePatchDelegate)BurstCalculatePatch)
                PatchedConics.CalculatePatch = originalCalculatePatch;
            if (hookedFindClosestPoints && Orbit.FindClosestPoints == (Orbit.FindClosestPointsDelegate)BurstFindClosestPoints)
                Orbit.FindClosestPoints = originalFindClosestPoints;
            if (hookedSolveClosestApproach && Orbit.SolveClosestApproach == (Orbit.SolveClosestApproachDelegate)BurstSolveClosestApproach)
                Orbit.SolveClosestApproach = originalSolveClosestApproach;
            if (hookedSolveSOI && Orbit.SolveSOI == (Orbit.SolveSOI_Delegate)BurstSolveSOI)
                Orbit.SolveSOI = originalSolveSOI;
            if (hookedSolveSOI_BSP && Orbit.SolveSOI_BSP == (Orbit.SolveSOI_BSPDelegate)BurstSolveSOI_BSP)
                Orbit.SolveSOI_BSP = originalSolveSOI_BSP;

            installed = false;
        }

        public void Dispose()
        {
            Uninstall();
            bodyCache.Dispose();
        }

        private static bool IsStockDelegate(Delegate del, Type expectedDeclaringType)
        {
            return del != null && del.Method != null && del.Method.DeclaringType == expectedDeclaringType;
        }

        private bool BurstCalculatePatch(
            Orbit p,
            Orbit nextPatch,
            double startEpoch,
            PatchedConics.SolverParameters pars,
            CelestialBody targetBody)
        {
            long ts = MoarConicsStats.CollectDetailedTimings ? Stopwatch.GetTimestamp() : 0;

            if (!settings.Enabled || !settings.EnablePatchedConics ||
                p == null || nextPatch == null || pars == null ||
                p.referenceBody == null || GameSettings.LEGACY_ORBIT_TARGETING)
            {
                bool fallback = originalCalculatePatch(p, nextPatch, startEpoch, pars, targetBody);
                MoarConicsStats.RecordStock(ref MoarConicsStats.CalculatePatch, ts);
                return fallback;
            }

            try
            {
                if (!bodyCache.TryGetSiblings(
                        p.referenceBody,
                        p,
                        targetBody,
                        out SiblingBodyData* siblingsPtr,
                        out int siblingCount,
                        out CelestialBodyOrbitCache.ParentGroup group,
                        out bool hasAnyOtherBody))
                {
                    bool fallback = originalCalculatePatch(p, nextPatch, startEpoch, pars, targetBody);
                    MoarConicsStats.RecordStock(ref MoarConicsStats.CalculatePatch, ts);
                    return fallback;
                }

                bool isBg = Thread.CurrentThread.IsBackground;
                byte* scratch = isBg ? null : bodyCache.GetTargetingScratchPtr();

                CalculatePatchInput input = new CalculatePatchInput
                {
                    Primary = OrbitMarshal.PackOrbit(p),
                    Zup = OrbitMarshal.PackZup(),
                    ReferenceBodyPos = OrbitMarshal.ToDouble3(p.referenceBody.position),
                    StartEpoch = startEpoch,
                    StartUT = p.StartUT,
                    EndUT = p.EndUT,
                    OuterReaches = pars.outerReaches,
                    Epsilon = pars.epsilon,
                    InitialFEVp = p.FEVp,
                    InitialFEVs = p.FEVs,
                    InitialSEVp = p.SEVp,
                    InitialSEVs = p.SEVs,
                    InitialClEctr1 = p.ClEctr1,
                    InitialClEctr2 = p.ClEctr2,
                    InitialUTappr = p.UTappr,
                    InitialUTsoi = p.UTsoi,
                    InitialClAppr = p.ClAppr,
                    InitialTimeToTransition1 = p.timeToTransition1,
                    InitialTimeToTransition2 = p.timeToTransition2,
                    InitialNearestTT = p.nearestTT,
                    InitialNextTT = p.nextTT,
                    InitialClosestTgtApprUT = p.closestTgtApprUT,
                    MaxGeoIterations = pars.maxGeometrySolverIterations,
                    MaxTimeIterations = pars.maxTimeSolverIterations,
                    TargetSiblingIndex = -1,
                    UseBspSoi = EffectiveUseBspSoi ? (byte)1 : (byte)0,
                    AlwaysShowTargetMarkers = GameSettings.ALWAYS_SHOW_TARGET_APPROACH_MARKERS ? (byte)1 : (byte)0,
                    DisableEscapeCheck = pars.debug_disableEscapeCheck ? (byte)1 : (byte)0,
                    IsBackground = isBg ? (byte)1 : (byte)0,
                    HasTargetBody = targetBody != null ? (byte)1 : (byte)0,
                    HasParentBody = p.referenceBody.referenceBody != null ? (byte)1 : (byte)0,
                    HasAnyOtherCelestialBody = hasAnyOtherBody ? (byte)1 : (byte)0
                };

                OrbitSolverBurstKernels.CalculatePatch(in input, siblingsPtr, siblingCount, out CalculatePatchOutput o, scratch);

                p.activePatch = true;
                p.nextPatch = nextPatch;
                p.patchEndTransition = (Orbit.PatchTransitionType)o.PatchEndTransition;
                p.closestEncounterLevel = (Orbit.EncounterSolutionLevel)o.ClosestEncounterLevel;
                if (o.ClosestEncounterSiblingIndex >= 0 && group != null && o.ClosestEncounterSiblingIndex < group.Count)
                    p.closestEncounterBody = group.Bodies[o.ClosestEncounterSiblingIndex];

                p.numClosePoints = o.NumClosePoints;
                p.FEVp = o.FEVp;
                p.FEVs = o.FEVs;
                p.SEVp = o.SEVp;
                p.SEVs = o.SEVs;
                p.ClEctr1 = o.ClEctr1;
                p.ClEctr2 = o.ClEctr2;
                p.UTappr = o.UTappr;
                p.UTsoi = o.UTsoi;
                p.ClAppr = o.ClAppr;
                p.timeToTransition1 = o.TimeToTransition1;
                p.timeToTransition2 = o.TimeToTransition2;
                p.nearestTT = o.NearestTT;
                p.nextTT = o.NextTT;
                p.closestTgtApprUT = o.ClosestTgtApprUT;
                p.StartUT = o.StartUT;
                p.EndUT = o.EndUT;

                if (o.SecondaryPosValid != 0)
                {
                    p.secondaryPosAtTransition1 = OrbitMarshal.ToVector3d(o.SecondaryPosAtTransition1);
                    p.secondaryPosAtTransition2 = OrbitMarshal.ToVector3d(o.SecondaryPosAtTransition2);
                }

                pars.GeoSolverIterations = o.GeoIterations;
                pars.TimeSolverIterations1 = o.TimeIterations1;

                if (o.PatchEndTransition == PatchTransitionCode.Encounter &&
                    o.EncounterSiblingIndex >= 0 && group != null && o.EncounterSiblingIndex < group.Count)
                {
                    nextPatch.UpdateFromOrbitAtUT(p, o.EndUT, group.Bodies[o.EncounterSiblingIndex]);
                }
                else if (o.PatchEndTransition == PatchTransitionCode.Escape && p.referenceBody.referenceBody != null)
                {
                    nextPatch.UpdateFromOrbitAtUT(p, o.UTsoi, p.referenceBody.referenceBody);
                }

                nextPatch.StartUT = p.EndUT;
                nextPatch.EndUT = nextPatch.eccentricity < 1.0 ? nextPatch.StartUT + nextPatch.period : nextPatch.period;
                nextPatch.patchStartTransition = p.patchEndTransition;
                nextPatch.previousPatch = p;

                MoarConicsStats.RecordBurst(ref MoarConicsStats.CalculatePatch, ts);
                return p.patchEndTransition != Orbit.PatchTransitionType.FINAL;
            }
            catch (Exception ex)
            {
                if (!loggedErrorOnce)
                {
                    loggedErrorOnce = true;
                    Debug.LogError("[MoarConics] CalculatePatch exception (falling back to stock): " + ex);
                }
                return originalCalculatePatch(p, nextPatch, startEpoch, pars, targetBody);
            }
        }

        private int BurstFindClosestPoints(
            Orbit p,
            Orbit s,
            ref double CD,
            ref double CCD,
            ref double FFp,
            ref double FFs,
            ref double SFp,
            ref double SFs,
            double epsilon,
            int maxIterations,
            ref int iterationCount)
        {
            long ts = MoarConicsStats.CollectDetailedTimings ? Stopwatch.GetTimestamp() : 0;

            if (!settings.Enabled || !settings.EnableOrbitSolvers ||
                p == null || s == null || p.referenceBody == null || s.referenceBody == null ||
                GameSettings.LEGACY_ORBIT_TARGETING)
            {
                int r = originalFindClosestPoints(p, s, ref CD, ref CCD, ref FFp, ref FFs, ref SFp, ref SFs, epsilon, maxIterations, ref iterationCount);
                MoarConicsStats.RecordStock(ref MoarConicsStats.FindClosestPoints, ts);
                return r;
            }

            ConicOrbitData dp = OrbitMarshal.PackOrbit(p);
            ConicOrbitData ds = OrbitMarshal.PackOrbit(s);
            ClosestPointsResult res = new ClosestPointsResult
            {
                CD = CD,
                CCD = CCD,
                FFp = FFp,
                FFs = FFs,
                SFp = SFp,
                SFs = SFs,
                Iterations = iterationCount
            };

            byte* scratch = Thread.CurrentThread.IsBackground ? null : bodyCache.GetTargetingScratchPtr();
            OrbitSolverBurstKernels.FindClosestPoints(in dp, in ds, ref res, scratch);

            CD = res.CD;
            CCD = res.CCD;
            FFp = res.FFp;
            FFs = res.FFs;
            SFp = res.SFp;
            SFs = res.SFs;
            iterationCount = res.Iterations;

            MoarConicsStats.RecordBurst(ref MoarConicsStats.FindClosestPoints, ts);
            return res.NumClosePoints;
        }

        private double BurstSolveClosestApproach(
            Orbit p,
            Orbit s,
            ref double UT,
            double dT,
            double threshold,
            double MinUT,
            double MaxUT,
            double epsilon,
            int maxIterations,
            ref int iterationCount)
        {
            long ts = MoarConicsStats.CollectDetailedTimings ? Stopwatch.GetTimestamp() : 0;

            if (!settings.Enabled || !settings.EnableOrbitSolvers ||
                p == null || s == null || p.referenceBody == null || s.referenceBody == null)
            {
                double r = originalSolveClosestApproach(p, s, ref UT, dT, threshold, MinUT, MaxUT, epsilon, maxIterations, ref iterationCount);
                MoarConicsStats.RecordStock(ref MoarConicsStats.SolveClosestApproach, ts);
                return r;
            }

            ConicOrbitData dp = OrbitMarshal.PackOrbit(p);
            ConicOrbitData ds = OrbitMarshal.PackOrbit(s);
            double dist = OrbitSolverBurstKernels.SolveClosestApproach(
                in dp, in ds, p.numClosePoints, p.FEVp, p.SEVp,
                ref UT, dT, MinUT, MaxUT, epsilon, maxIterations, ref iterationCount);

            MoarConicsStats.RecordBurst(ref MoarConicsStats.SolveClosestApproach, ts);
            return dist;
        }

        private bool BurstSolveSOI(
            Orbit p,
            Orbit s,
            ref double UT,
            double dT,
            double Rsoi,
            double MinUT,
            double MaxUT,
            double epsilon,
            int maxIterations,
            ref int iterationCount)
        {
            long ts = MoarConicsStats.CollectDetailedTimings ? Stopwatch.GetTimestamp() : 0;

            if (!settings.Enabled || !settings.EnableOrbitSolvers ||
                p == null || s == null || p.referenceBody == null || s.referenceBody == null)
            {
                bool r = originalSolveSOI(p, s, ref UT, dT, Rsoi, MinUT, MaxUT, epsilon, maxIterations, ref iterationCount);
                MoarConicsStats.RecordStock(ref MoarConicsStats.SolveSOI, ts);
                return r;
            }

            ConicOrbitData dp = OrbitMarshal.PackOrbit(p);
            ConicOrbitData ds = OrbitMarshal.PackOrbit(s);
            bool ok;
            if (EffectiveUseBspSoi)
            {
                bool sameBody = ReferenceEquals(p.referenceBody, s.referenceBody);
                CelestialFrameData zup = sameBody ? default : OrbitMarshal.PackZup();
                double3 delta = sameBody ? double3.zero : OrbitMarshal.ToDouble3(p.referenceBody.position - s.referenceBody.position);
                ok = OrbitSolverBurstKernels.SolveSoiBsp(
                    in dp, in ds, in zup, delta, sameBody,
                    ref UT, dT, Rsoi, MinUT, MaxUT, epsilon, maxIterations, ref iterationCount);
            }
            else
            {
                ok = OrbitSolverBurstKernels.SolveSoiConic(
                    in dp, in ds, ref UT, dT, Rsoi, MinUT, MaxUT, epsilon, maxIterations, ref iterationCount);
            }

            MoarConicsStats.RecordBurst(ref MoarConicsStats.SolveSOI, ts);
            return ok;
        }

        private bool BurstSolveSOI_BSP(
            Orbit p,
            Orbit s,
            ref double UT,
            double dT,
            double Rsoi,
            double MinUT,
            double MaxUT,
            double epsilon,
            int maxIterations,
            ref int iterationCount)
        {
            long ts = MoarConicsStats.CollectDetailedTimings ? Stopwatch.GetTimestamp() : 0;

            if (!settings.Enabled || !settings.EnableOrbitSolvers ||
                p == null || s == null || p.referenceBody == null || s.referenceBody == null)
            {
                bool r = originalSolveSOI_BSP(p, s, ref UT, dT, Rsoi, MinUT, MaxUT, epsilon, maxIterations, ref iterationCount);
                MoarConicsStats.RecordStock(ref MoarConicsStats.SolveSOI, ts);
                return r;
            }

            ConicOrbitData dp = OrbitMarshal.PackOrbit(p);
            ConicOrbitData ds = OrbitMarshal.PackOrbit(s);
            bool sameBody = ReferenceEquals(p.referenceBody, s.referenceBody);
            CelestialFrameData zup = sameBody ? default : OrbitMarshal.PackZup();
            double3 delta = sameBody ? double3.zero : OrbitMarshal.ToDouble3(p.referenceBody.position - s.referenceBody.position);
            bool ok = OrbitSolverBurstKernels.SolveSoiBsp(
                in dp, in ds, in zup, delta, sameBody,
                ref UT, dT, Rsoi, MinUT, MaxUT, epsilon, maxIterations, ref iterationCount);

            MoarConicsStats.RecordBurst(ref MoarConicsStats.SolveSOI, ts);
            return ok;
        }
    }
}
