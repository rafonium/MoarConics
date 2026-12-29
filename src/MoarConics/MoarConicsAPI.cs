using System;
using MoarConics.Burst;
using UnityEngine;

namespace MoarConics
{
    /// <summary>
    /// Public zero-dependency static API for sibling mods (e.g. VectorHUD) to bind via
    /// compiled delegates (<see cref="Delegate.CreateDelegate(Type, System.Reflection.MethodInfo)"/>)
    /// with 0 B/frame GC, zero boxing, and zero hard assembly references.
    /// </summary>
    public static class MoarConicsAPI
    {
        public static bool IsLoaded => MoarConicsAddon.Instance != null;
        public static bool IsBurstActive => OrbitSolverBurstKernels.IsBurstActive;

        public static bool AllKernelsBurstActive =>
            OrbitSolverBurstKernels.IsBurstActive &&
            MechJebBurstKernels.IsBurstActive &&
            ManeuverOptimizerBurst.IsBurstActive &&
            MultiOrbitScannerBurst.IsBurstActive &&
            FiniteBurnBurst.IsBurstActive;

        public static bool ExternalUiManaged
        {
            get => MoarConicsAddon.Instance != null && MoarConicsAddon.Instance.ExternalUiManaged;
            set
            {
                if (MoarConicsAddon.Instance != null)
                    MoarConicsAddon.Instance.ExternalUiManaged = value;
            }
        }

        public static bool MasterEnabled
        {
            get => MoarConicsAddon.Instance?.Settings != null && MoarConicsAddon.Instance.Settings.Enabled;
            set
            {
                if (MoarConicsAddon.Instance?.Settings != null)
                    MoarConicsAddon.Instance.Settings.Enabled = value;
            }
        }

        public static int SoiSolverMode
        {
            get => MoarConicsAddon.Instance?.Settings != null ? (int)MoarConicsAddon.Instance.Settings.SoiSolverMode : 0;
            set
            {
                if (MoarConicsAddon.Instance?.Settings != null)
                    MoarConicsAddon.Instance.Settings.SoiSolverMode = (SoiSolverPreference)Mathf.Clamp(value, 0, 2);
            }
        }

        public static bool ShowFiniteBurnGhost
        {
            get => MoarConicsAddon.Instance?.Settings != null && MoarConicsAddon.Instance.Settings.ShowFiniteBurnGhost;
            set
            {
                if (MoarConicsAddon.Instance?.Settings != null)
                    MoarConicsAddon.Instance.Settings.ShowFiniteBurnGhost = value;
            }
        }

        public static int FiniteBurnSteeringMode
        {
            get => MoarConicsAddon.Instance?.Settings != null ? MoarConicsAddon.Instance.Settings.FiniteBurnSteeringMode : 0;
            set
            {
                if (MoarConicsAddon.Instance?.Settings != null)
                    MoarConicsAddon.Instance.Settings.FiniteBurnSteeringMode = Mathf.Clamp(value, 0, 1);
            }
        }

        public static double MaxKickBurnSeconds
        {
            get => MoarConicsAddon.Instance?.Settings != null ? MoarConicsAddon.Instance.Settings.MaxKickBurnSeconds : 240.0;
            set
            {
                if (MoarConicsAddon.Instance?.Settings != null)
                    MoarConicsAddon.Instance.Settings.MaxKickBurnSeconds = Math.Max(30.0, Math.Min(3600.0, value));
            }
        }

        public static bool CanUndo => MoarConicsAddon.Instance?.Tools != null && MoarConicsAddon.Instance.Tools.Undo.CanUndo;
        public static bool CanRedo => MoarConicsAddon.Instance?.Tools != null && MoarConicsAddon.Instance.Tools.Undo.CanRedo;

        public static bool IsFiniteBurnReady => MoarConicsAddon.Instance?.Tools != null && MoarConicsAddon.Instance.Tools.HasFiniteBurnCache;
        public static double FiniteBurnTotalSeconds => MoarConicsAddon.Instance?.Tools != null ? MoarConicsAddon.Instance.Tools.LastFiniteBurn.TotalBurnTime : 0.0;
        public static double FiniteBurnPreBurnSeconds => MoarConicsAddon.Instance?.Tools != null ? MoarConicsAddon.Instance.Tools.LastFiniteBurn.PreBurnTime : 0.0;
        public static double FiniteBurnGravityLossDv => MoarConicsAddon.Instance?.Tools != null ? MoarConicsAddon.Instance.Tools.LastFiniteBurn.GravityLossDv : 0.0;
        public static double FiniteBurnStartUT => MoarConicsAddon.Instance?.Tools != null ? MoarConicsAddon.Instance.Tools.LastFiniteBurn.BurnStartUT : 0.0;

        public static bool HasArrivalEncounter => MoarConicsAddon.Instance?.Tools != null && MoarConicsAddon.Instance.Tools.ArrivalSummary.HasEncounter;
        public static string ArrivalBodyName => MoarConicsAddon.Instance?.Tools != null ? MoarConicsAddon.Instance.Tools.ArrivalSummary.BodyName : string.Empty;
        public static double ArrivalPeAltitude => MoarConicsAddon.Instance?.Tools != null ? MoarConicsAddon.Instance.Tools.ArrivalSummary.PeAltitude : 0.0;
        public static double ArrivalInclinationDeg => MoarConicsAddon.Instance?.Tools != null ? MoarConicsAddon.Instance.Tools.ArrivalSummary.InclinationDeg : 0.0;
        public static double ArrivalCaptureDv => MoarConicsAddon.Instance?.Tools != null ? MoarConicsAddon.Instance.Tools.ArrivalSummary.CaptureDvCircular : 0.0;

        public static int GetPatchLimit(Vessel vessel)
        {
            return MoarConicsAddon.Instance?.Tools != null
                ? MoarConicsAddon.Instance.Tools.GetPatchLimit(vessel)
                : GameSettings.CONIC_PATCH_LIMIT;
        }

        public static void SetPatchLimit(Vessel vessel, int newLimit)
        {
            MoarConicsAddon.Instance?.Tools?.SetPatchLimit(vessel, newLimit);
        }

        public static void RecordUndoBeforeEdit(int nodeIndex)
        {
            MoarConicsAddon.Instance?.Tools?.RecordExternalUndoBeforeEdit(nodeIndex);
        }

        public static bool PerformUndo()
        {
            return MoarConicsAddon.Instance?.Tools != null && MoarConicsAddon.Instance.Tools.PerformUndo();
        }

        public static bool PerformRedo()
        {
            return MoarConicsAddon.Instance?.Tools != null && MoarConicsAddon.Instance.Tools.PerformRedo();
        }

        public static void SetCollectDetailedTimings(bool collect)
        {
            MoarConicsStats.CollectDetailedTimings = collect;
        }

        public static void ResetStats()
        {
            MoarConicsStats.Reset();
        }

        public static void SaveSettings()
        {
            MoarConicsAddon.Instance?.Settings?.Save();
        }

        /// <summary>
        /// Dirty-cached arrival + multi-stage Tsiolkovsky burn timing snapshot (0 B/frame steady-state).
        /// </summary>
        public static bool TryGetArrivalTelemetry(
            int nodeIndex,
            out bool hasEncounter,
            out string bodyName,
            out double peAlt,
            out double apAlt,
            out double incDeg,
            out double vInf,
            out double capCircDv,
            out double capEllipDv,
            out double arrivalUT,
            out double sunPhaseDeg,
            out double burnDurSec,
            out double preBurnLeadSec,
            out bool fuelSufficient)
        {
            hasEncounter = false;
            bodyName = string.Empty;
            peAlt = apAlt = incDeg = vInf = capCircDv = capEllipDv = arrivalUT = sunPhaseDeg = burnDurSec = preBurnLeadSec = 0.0;
            fuelSufficient = true;

            ManeuverNodeTools tools = MoarConicsAddon.Instance?.Tools;
            if (tools == null)
                return false;

            tools.SelectedNodeIndex = Math.Max(0, nodeIndex);
            tools.RefreshArrivalTelemetryIfDirty();

            ArrivalTelemetry a = tools.ArrivalSummary;
            if (!a.Valid)
                return false;

            hasEncounter = a.HasEncounter;
            bodyName = a.BodyName ?? string.Empty;
            peAlt = a.PeAltitude;
            apAlt = a.ApAltitude;
            incDeg = a.InclinationDeg;
            vInf = a.VInfinity;
            capCircDv = a.CaptureDvCircular;
            capEllipDv = a.CaptureDvElliptical;
            arrivalUT = a.ArrivalUT;
            sunPhaseDeg = a.SunPhaseDeg;
            burnDurSec = a.BurnDurationSec;
            preBurnLeadSec = a.PreBurnLeadSec;
            fuelSufficient = a.FuelSufficient;
            return true;
        }

        /// <summary>
        /// Dirty-cached multi-stage RK4 finite-burn snapshot (0 B/frame steady-state).
        /// </summary>
        public static bool TryGetFiniteBurnTelemetry(
            int nodeIndex,
            out double totalBurnSec,
            out double preBurnSec,
            out double postBurnSec,
            out double gravLossDv,
            out double postPeAlt,
            out double postApAlt,
            out double burnStartUT,
            out bool fuelSufficient,
            out bool impactWarning,
            out double rk4Ms)
        {
            totalBurnSec = preBurnSec = postBurnSec = gravLossDv = postPeAlt = postApAlt = burnStartUT = rk4Ms = 0.0;
            fuelSufficient = true;
            impactWarning = false;

            ManeuverNodeTools tools = MoarConicsAddon.Instance?.Tools;
            if (tools == null)
                return false;

            tools.SelectedNodeIndex = Math.Max(0, nodeIndex);
            tools.RefreshFiniteBurnIfDirty();

            if (!tools.HasFiniteBurnCache)
                return false;

            FiniteBurnResult fb = tools.LastFiniteBurn;
            totalBurnSec = fb.TotalBurnTime;
            preBurnSec = fb.PreBurnTime;
            postBurnSec = fb.PostBurnTime;
            gravLossDv = fb.GravityLossDv;
            postPeAlt = fb.PostBurnPeA;
            postApAlt = fb.PostBurnApA;
            burnStartUT = fb.BurnStartUT;
            fuelSufficient = fb.FuelSufficient != 0;
            impactWarning = fb.ImpactWarning != 0;
            rk4Ms = MoarConicsStats.LastFiniteBurnMs;
            return true;
        }

        public static bool RunAutoTune(
            int nodeIndex,
            int goalMode,
            CelestialBody primaryTarget,
            CelestialBody secondaryTarget,
            double targetPeAltMeters,
            double targetIncDeg,
            bool optimizeInc,
            double returnPeAltMeters,
            bool optimizeUT,
            out bool hitPrimary,
            out bool hitSecondary,
            out double achievedPeAlt,
            out double achievedIncDeg,
            out double achievedRetPeAlt,
            out double achievedMissDist,
            out int evals,
            out double elapsedMs,
            out string statusMsg)
        {
            hitPrimary = hitSecondary = false;
            achievedPeAlt = achievedIncDeg = achievedRetPeAlt = achievedMissDist = elapsedMs = 0.0;
            evals = 0;
            statusMsg = string.Empty;

            ManeuverNodeTools tools = MoarConicsAddon.Instance?.Tools;
            if (tools == null)
                return false;

            tools.SelectedNodeIndex = Math.Max(0, nodeIndex);
            bool ok = tools.RunAutoTune(
                goalMode, primaryTarget, secondaryTarget,
                targetPeAltMeters, targetIncDeg, optimizeInc, returnPeAltMeters, optimizeUT);

            ManeuverOptimizeResult r = tools.LastOptimizeResult;
            hitPrimary = r.HitPrimaryEncounter != 0;
            hitSecondary = r.HitSecondaryEncounter != 0;
            achievedPeAlt = r.AchievedPrimaryPeA;
            achievedIncDeg = r.AchievedPrimaryIncDeg;
            achievedRetPeAlt = r.AchievedSecondaryPeA;
            achievedMissDist = r.AchievedMissDistance;
            evals = r.IterationsUsed;
            elapsedMs = MoarConicsStats.LastOptimizerMs;
            statusMsg = tools.StatusMessage ?? string.Empty;
            return ok;
        }

        public static int RunMultiOrbitScan(
            int nodeIndex,
            int maxOrbits,
            out string targetName,
            out double elapsedMs,
            out string statusMsg)
        {
            targetName = string.Empty;
            elapsedMs = 0.0;
            statusMsg = string.Empty;

            ManeuverNodeTools tools = MoarConicsAddon.Instance?.Tools;
            if (tools == null)
                return 0;

            tools.SelectedNodeIndex = Math.Max(0, nodeIndex);
            int count = tools.RunMultiOrbitScan(maxOrbits);
            targetName = tools.ScanTargetName ?? string.Empty;
            elapsedMs = MoarConicsStats.LastScanMs;
            statusMsg = tools.StatusMessage ?? string.Empty;
            return count;
        }

        public static bool GetScanResult(
            int resultIndex,
            out int orbitNumber,
            out double closestUT,
            out double missDistance,
            out bool insideSoi,
            out double phasingDv)
        {
            orbitNumber = 0;
            closestUT = missDistance = phasingDv = 0.0;
            insideSoi = false;

            ManeuverNodeTools tools = MoarConicsAddon.Instance?.Tools;
            if (tools == null || resultIndex < 0 || resultIndex >= tools.ScanResultCount)
                return false;

            OrbitEncounterCandidate c = tools.ScanResults[resultIndex];
            orbitNumber = c.OrbitNumber;
            closestUT = c.ClosestUT;
            missDistance = c.MissDistance;
            insideSoi = c.InsideSoi != 0;
            phasingDv = c.PhasingProgradeDv;
            return true;
        }

        public static void ApplyScanCandidate(int nodeIndex, int resultIndex, bool applyPhasingBurn, out string statusMsg)
        {
            statusMsg = string.Empty;
            ManeuverNodeTools tools = MoarConicsAddon.Instance?.Tools;
            if (tools == null || resultIndex < 0 || resultIndex >= tools.ScanResultCount)
                return;

            tools.SelectedNodeIndex = Math.Max(0, nodeIndex);
            OrbitEncounterCandidate c = tools.ScanResults[resultIndex];
            tools.JumpOrPhaseToCandidate(in c, applyPhasingBurn);
            statusMsg = tools.StatusMessage ?? string.Empty;
        }

        public static bool SolveInteractiveLambert(
            int nodeIndex,
            double depOffsetSec,
            double tofSec,
            int numRevs,
            bool applyToNode,
            bool recordUndo,
            out double depDv,
            out double arrDv,
            out double burnUT,
            out double arrUT,
            out string statusMsg)
        {
            depDv = arrDv = burnUT = arrUT = 0.0;
            statusMsg = string.Empty;

            ManeuverNodeTools tools = MoarConicsAddon.Instance?.Tools;
            if (tools == null)
                return false;

            tools.SelectedNodeIndex = Math.Max(0, nodeIndex);
            bool ok = tools.ComputeAndApplyLambert(depOffsetSec, tofSec, numRevs, applyToNode, recordUndo);
            if (tools.HasLambertResult)
            {
                depDv = tools.LastLambertResult.DepartureDvMag;
                arrDv = tools.LastLambertResult.ArrivalDvMag;
                burnUT = tools.LastLambertResult.BurnUT;
                arrUT = tools.LastLambertResult.ArrivalUT;
            }
            statusMsg = tools.StatusMessage ?? string.Empty;
            return ok;
        }

        public static bool CreateLambertArrivalNode(int nodeIndex, out string statusMsg)
        {
            statusMsg = string.Empty;
            ManeuverNodeTools tools = MoarConicsAddon.Instance?.Tools;
            if (tools == null || !tools.HasLambertResult)
                return false;

            tools.SelectedNodeIndex = Math.Max(0, nodeIndex);
            tools.CreateArrivalMatchNode();
            statusMsg = tools.StatusMessage ?? string.Empty;
            return true;
        }

        public static bool RunFiniteBurnCompensate(int nodeIndex, out string statusMsg)
        {
            statusMsg = string.Empty;
            ManeuverNodeTools tools = MoarConicsAddon.Instance?.Tools;
            if (tools == null)
                return false;

            tools.SelectedNodeIndex = Math.Max(0, nodeIndex);
            bool ok = tools.RunFiniteBurnCompensate();
            statusMsg = tools.StatusMessage ?? string.Empty;
            return ok;
        }

        public static bool RunSplitPeriapsisKicks(int nodeIndex, int desiredKicks, out string statusMsg)
        {
            statusMsg = string.Empty;
            ManeuverNodeTools tools = MoarConicsAddon.Instance?.Tools;
            if (tools == null)
                return false;

            tools.SelectedNodeIndex = Math.Max(0, nodeIndex);
            bool ok = tools.RunSplitPeriapsisKicks(desiredKicks);
            statusMsg = tools.StatusMessage ?? string.Empty;
            return ok;
        }

        public static void GetPerfSnapshot(
            out bool masterEnabled,
            out bool allBurstActive,
            out int cachedBodies,
            out string soiEffectiveDesc,
            out bool mjPorkchopHooked,
            out long cpBurstCalls, out double cpBurstUs, out long cpStockCalls, out double cpStockUs,
            out long fcpBurstCalls, out double fcpBurstUs, out long fcpStockCalls, out double fcpStockUs,
            out long caBurstCalls, out double caBurstUs, out long caStockCalls, out double caStockUs,
            out long soiBurstCalls, out double soiBurstUs, out long soiStockCalls, out double soiStockUs,
            out long ncaBurstCalls, out double ncaBurstUs, out long ncaStockCalls, out double ncaStockUs,
            out long optRuns, out double lastOptMs,
            out long scanRuns, out double lastScanMs,
            out long rk4Runs, out double lastRk4Ms,
            out long porkGrids, out long porkCells, out double lastPorkMs)
        {
            MoarConicsAddon addon = MoarConicsAddon.Instance;
            masterEnabled = addon?.Settings != null && addon.Settings.Enabled;
            allBurstActive = AllKernelsBurstActive;
            cachedBodies = addon?.ConicsBridge != null ? addon.ConicsBridge.CachedBodyCount : 0;
            soiEffectiveDesc = addon?.ConicsBridge != null
                ? (addon.ConicsBridge.EffectiveUseBspSoi
                    ? (addon.ConicsBridge.DetectedKspcfBsp ? "BSP (KSPCF)" : "BSP")
                    : "CONIC")
                : "--";
            mjPorkchopHooked = addon?.HarmonyBridge != null && addon.HarmonyBridge.MechJebPorkchopPatched;

            cpBurstCalls = MoarConicsStats.CalculatePatch.BurstCalls;
            cpBurstUs = MoarConicsStats.CalculatePatch.BurstAvgUs;
            cpStockCalls = MoarConicsStats.CalculatePatch.StockCalls;
            cpStockUs = MoarConicsStats.CalculatePatch.StockAvgUs;

            fcpBurstCalls = MoarConicsStats.FindClosestPoints.BurstCalls;
            fcpBurstUs = MoarConicsStats.FindClosestPoints.BurstAvgUs;
            fcpStockCalls = MoarConicsStats.FindClosestPoints.StockCalls;
            fcpStockUs = MoarConicsStats.FindClosestPoints.StockAvgUs;

            caBurstCalls = MoarConicsStats.SolveClosestApproach.BurstCalls;
            caBurstUs = MoarConicsStats.SolveClosestApproach.BurstAvgUs;
            caStockCalls = MoarConicsStats.SolveClosestApproach.StockCalls;
            caStockUs = MoarConicsStats.SolveClosestApproach.StockAvgUs;

            soiBurstCalls = MoarConicsStats.SolveSOI.BurstCalls;
            soiBurstUs = MoarConicsStats.SolveSOI.BurstAvgUs;
            soiStockCalls = MoarConicsStats.SolveSOI.StockCalls;
            soiStockUs = MoarConicsStats.SolveSOI.StockAvgUs;

            ncaBurstCalls = MoarConicsStats.NextCloseApproach.BurstCalls;
            ncaBurstUs = MoarConicsStats.NextCloseApproach.BurstAvgUs;
            ncaStockCalls = MoarConicsStats.NextCloseApproach.StockCalls;
            ncaStockUs = MoarConicsStats.NextCloseApproach.StockAvgUs;

            optRuns = MoarConicsStats.OptimizerRuns;
            lastOptMs = MoarConicsStats.LastOptimizerMs;
            scanRuns = MoarConicsStats.MultiOrbitScans;
            lastScanMs = MoarConicsStats.LastScanMs;
            rk4Runs = MoarConicsStats.FiniteBurnRuns;
            lastRk4Ms = MoarConicsStats.LastFiniteBurnMs;
            porkGrids = MoarConicsStats.PorkchopGrids;
            porkCells = MoarConicsStats.PorkchopCells;
            lastPorkMs = MoarConicsStats.LastPorkchopMs;
        }
    }
}
