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

        /// <summary>0 = Auto (Smart), 1 = Always On, 2 = Off.</summary>
        public static int GhostMode
        {
            get => MoarConicsAddon.Instance?.Settings != null ? (int)MoarConicsAddon.Instance.Settings.GhostMode : 0;
            set
            {
                if (MoarConicsAddon.Instance?.Settings != null)
                    MoarConicsAddon.Instance.Settings.GhostMode = (FiniteBurnGhostMode)Mathf.Clamp(value, 0, 2);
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

        public static bool ForceShowGhostFromUi
        {
            get => MoarConicsAddon.Instance?.Tools != null && MoarConicsAddon.Instance.Tools.ForceShowGhostFromUi;
            set
            {
                if (MoarConicsAddon.Instance?.Tools != null)
                    MoarConicsAddon.Instance.Tools.ForceShowGhostFromUi = value;
            }
        }

        public static int ActiveGhostNodeIndex
        {
            get => MoarConicsAddon.Instance?.Tools != null ? MoarConicsAddon.Instance.Tools.ActiveGhostNodeIndex : 0;
            set
            {
                if (MoarConicsAddon.Instance?.Tools != null)
                    MoarConicsAddon.Instance.Tools.ActiveGhostNodeIndex = Math.Max(0, value);
            }
        }

        public static bool SyncMechJebIgnitionTiming
        {
            get => MoarConicsAddon.Instance?.Settings != null && MoarConicsAddon.Instance.Settings.SyncMechJebIgnitionTiming;
            set
            {
                if (MoarConicsAddon.Instance?.Settings != null)
                    MoarConicsAddon.Instance.Settings.SyncMechJebIgnitionTiming = value;
            }
        }

        public static bool IsMechJebIgnitionSynced =>
            MoarConicsAddon.Instance?.HarmonyBridge != null &&
            MoarConicsAddon.Instance.HarmonyBridge.MechJebIgnitionPatched &&
            SyncMechJebIgnitionTiming;

        public static bool HasExternalStageProvider => OrbitMarshal.HasExternalStageProvider;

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
        public static bool HasActivePreview => MoarConicsAddon.Instance?.Tools != null && MoarConicsAddon.Instance.Tools.Preview.Valid;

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

        /// <summary>
        /// Registers (or unregisters via <c>null</c>) a zero-GC external propulsion stage provider
        /// (e.g. VectorHUD's multi-backend VesselDeltaVProvider). Units: kg, kg, N, s, m/s.
        /// </summary>
        public static void RegisterExternalStageProvider(
            Func<Vessel, double[], double[], double[], double[], double[], int, int> provider)
        {
            OrbitMarshal.SetExternalStageProvider(provider);
            MoarConicsAddon.Instance?.Tools?.InvalidateCaches();
        }

        public static void InvalidateVesselCaches()
        {
            MoarConicsAddon.Instance?.Tools?.InvalidateCaches();
        }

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
        /// Decoupled, dirty-cached arrival + multi-stage Tsiolkovsky burn timing snapshot (0 B/frame).
        /// Never mutates <c>SelectedNodeIndex</c>.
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
            if (tools == null || !tools.EvaluateArrivalForNode(Math.Max(0, nodeIndex), out ArrivalTelemetry a))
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
        /// Decoupled, dirty-cached multi-stage RK4 finite-burn snapshot (legacy signature, 0 B/frame).
        /// Never mutates <c>SelectedNodeIndex</c>.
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
            if (tools == null || !tools.EvaluateFiniteBurnForNode(Math.Max(0, nodeIndex), updateGhostOverlay: false, out FiniteBurnSnapshot snap))
                return false;

            FiniteBurnResult fb = snap.Result;
            totalBurnSec = fb.TotalBurnTime;
            preBurnSec = fb.PreBurnTime;
            postBurnSec = fb.PostBurnTime;
            gravLossDv = fb.GravityLossDv;
            postPeAlt = fb.PostBurnPeA;
            postApAlt = fb.PostBurnApA;
            burnStartUT = fb.BurnStartUT;
            fuelSufficient = fb.FuelSufficient != 0;
            impactWarning = fb.ImpactWarning != 0;
            rk4Ms = snap.SolveMs;
            return true;
        }

        /// <summary>
        /// Full decoupled RK4 finite-burn snapshot separating requested, remaining, available,
        /// and achieved dV plus impact classification, atmosphere entry, encounter shift, and Smart Ghost status.
        /// </summary>
        public static bool TryGetFiniteBurnDetails(
            int nodeIndex,
            out double reqDv,
            out double remDv,
            out double availDv,
            out double achievedDv,
            out double totalBurnSec,
            out double preBurnSec,
            out double postBurnSec,
            out double gravLossDv,
            out double postPeAlt,
            out double postApAlt,
            out double burnStartUT,
            out bool fuelSufficient,
            out bool impactWarning,
            out byte impactKind,
            out bool entersAtmo,
            out bool encounterChanged,
            out bool shouldAutoShow,
            out double rk4Ms)
        {
            reqDv = remDv = availDv = achievedDv = 0.0;
            totalBurnSec = preBurnSec = postBurnSec = gravLossDv = postPeAlt = postApAlt = burnStartUT = rk4Ms = 0.0;
            fuelSufficient = true;
            impactWarning = entersAtmo = encounterChanged = shouldAutoShow = false;
            impactKind = 0;

            ManeuverNodeTools tools = MoarConicsAddon.Instance?.Tools;
            if (tools == null || !tools.EvaluateFiniteBurnForNode(Math.Max(0, nodeIndex), updateGhostOverlay: false, out FiniteBurnSnapshot snap))
                return false;

            FiniteBurnResult fb = snap.Result;
            reqDv = snap.RequestedDv;
            remDv = snap.RemainingDv;
            availDv = snap.AvailableDv;
            achievedDv = fb.ActualDeltaVApplied;
            totalBurnSec = fb.TotalBurnTime;
            preBurnSec = fb.PreBurnTime;
            postBurnSec = fb.PostBurnTime;
            gravLossDv = fb.GravityLossDv;
            postPeAlt = fb.PostBurnPeA;
            postApAlt = fb.PostBurnApA;
            burnStartUT = fb.BurnStartUT;
            fuelSufficient = fb.FuelSufficient != 0;
            impactWarning = fb.ImpactWarning != 0;
            impactKind = fb.ImpactKind;
            entersAtmo = fb.EntersAtmosphere != 0;
            encounterChanged = snap.EncounterChanged;
            shouldAutoShow = snap.ShouldAutoShow;
            rk4Ms = snap.SolveMs;
            return true;
        }

        public static bool TryGetMapMarkerWorldPositions(
            out bool hasBurnout, out Vector3d burnoutWorldPos,
            out bool hasImpact, out Vector3d impactWorldPos,
            out bool hasPreview, out Vector3d previewTipWorldPos)
        {
            hasBurnout = hasImpact = hasPreview = false;
            burnoutWorldPos = impactWorldPos = previewTipWorldPos = Vector3d.zero;

            ManeuverNodeTools tools = MoarConicsAddon.Instance?.Tools;
            if (tools == null)
                return false;

            return tools.TryGetMapMarkerWorldPositions(
                out hasBurnout, out burnoutWorldPos,
                out hasImpact, out impactWorldPos,
                out hasPreview, out previewTipWorldPos);
        }

        // ==================== NON-DESTRUCTIVE PREVIEW & ROUTE FINDER ====================

        public static bool GetPreviewSummary(
            out int nodeCount,
            out double depDv,
            out double arrDv,
            out double totalDv,
            out double travelSec,
            out double arrPeAlt,
            out double arrIncDeg,
            out double arrSunPhaseDeg,
            out double retPeAlt,
            out double fuelMarginDv,
            out bool fuelSufficient,
            out bool hasEncounter,
            out bool hasReturnEncounter,
            out string targetName,
            out string summary)
        {
            nodeCount = 0;
            depDv = arrDv = totalDv = travelSec = arrPeAlt = arrIncDeg = arrSunPhaseDeg = retPeAlt = fuelMarginDv = 0.0;
            fuelSufficient = true;
            hasEncounter = hasReturnEncounter = false;
            targetName = summary = string.Empty;

            ManeuverPreviewState p = MoarConicsAddon.Instance?.Tools?.Preview;
            if (p == null || !p.Valid)
                return false;

            nodeCount = p.NodeCount;
            depDv = p.DepartureDv;
            arrDv = p.ArrivalDv;
            totalDv = p.TotalDv;
            travelSec = p.TravelTimeSec;
            arrPeAlt = p.ArrivalPeA;
            arrIncDeg = p.ArrivalIncDeg;
            arrSunPhaseDeg = p.ArrivalSunPhaseDeg;
            retPeAlt = p.ReturnPeA;
            fuelMarginDv = p.FuelMarginDv;
            fuelSufficient = p.FuelSufficient;
            hasEncounter = p.HasEncounter;
            hasReturnEncounter = p.HasReturnEncounter;
            targetName = p.TargetName ?? string.Empty;
            summary = p.Summary ?? string.Empty;
            return true;
        }

        public static bool ComputeSmartLambertBounds(
            out double minDepSec,
            out double maxDepSec,
            out double minTofSec,
            out double maxTofSec,
            out bool isInterplanetary,
            out int targetKind)
        {
            minDepSec = 120.0;
            maxDepSec = 14400.0;
            minTofSec = 600.0;
            maxTofSec = 21600.0;
            isInterplanetary = false;
            targetKind = 0;

            ManeuverNodeTools tools = MoarConicsAddon.Instance?.Tools;
            if (tools == null)
                return false;

            return tools.ComputeSmartLambertBounds(
                FlightGlobals.ActiveVessel,
                out minDepSec, out maxDepSec, out minTofSec, out maxTofSec,
                out isInterplanetary, out targetKind);
        }

        public static bool PreviewInteractiveLambert(
            int replaceNodeIndex,
            double depOffsetSec,
            double tofSec,
            int numRevs,
            bool includeArrivalNode,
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

            bool ok = tools.PreviewInteractiveLambert(replaceNodeIndex, depOffsetSec, tofSec, numRevs, includeArrivalNode);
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

        public static bool FindBestLambertWindow(
            int replaceNodeIndex,
            bool fastMode,
            int numRevs,
            bool includeArrivalNode,
            double minDepSec,
            double maxDepSec,
            double minTofSec,
            double maxTofSec,
            out double bestDepSec,
            out double bestTofSec,
            out string statusMsg)
        {
            bestDepSec = minDepSec;
            bestTofSec = minTofSec;
            statusMsg = string.Empty;

            ManeuverNodeTools tools = MoarConicsAddon.Instance?.Tools;
            if (tools == null)
                return false;

            bool ok = tools.FindBestLambertWindow(
                replaceNodeIndex, fastMode, numRevs, includeArrivalNode,
                minDepSec, maxDepSec, minTofSec, maxTofSec,
                out bestDepSec, out bestTofSec);
            statusMsg = tools.StatusMessage ?? string.Empty;
            return ok;
        }

        public static bool FindMissionRoute(
            int objectiveCode,
            bool fastMode,
            double targetPeAltMeters,
            double targetIncDeg,
            bool lockInc,
            double returnPeAltMeters,
            CelestialBody secondaryBody,
            bool previewOnly,
            int replaceNodeIndex,
            out string statusMsg)
        {
            statusMsg = string.Empty;
            ManeuverNodeTools tools = MoarConicsAddon.Instance?.Tools;
            if (tools == null)
                return false;

            bool ok = tools.FindMissionRoute(
                objectiveCode, fastMode, targetPeAltMeters, targetIncDeg, lockInc,
                returnPeAltMeters, secondaryBody, previewOnly, replaceNodeIndex);
            statusMsg = tools.StatusMessage ?? string.Empty;
            return ok;
        }

        public static bool ApplyPreview(out string statusMsg)
        {
            statusMsg = string.Empty;
            ManeuverNodeTools tools = MoarConicsAddon.Instance?.Tools;
            if (tools == null)
                return false;
            bool ok = tools.ApplyPreview();
            statusMsg = tools.StatusMessage ?? string.Empty;
            return ok;
        }

        public static void CancelPreview()
        {
            MoarConicsAddon.Instance?.Tools?.CancelPreview();
        }

        // ==================== PHASE 5: BURN STRATEGY COMPARISON & TRIM ====================

        public static bool EvaluateBurnStrategies(
            int nodeIndex,
            int desiredKicks,
            out double singleBurnSec, out double singleGravLoss, out double singleDv, out bool singleFuelOk, out bool singleImpact,
            out bool compValid, out double compBurnSec, out double compExtraDv, out double compErrDeg,
            out bool kicksValid, out int kickCount, out double kickMaxBurnSec, out double kickExtraTimeSec, out double kickGravLossEst)
        {
            singleBurnSec = singleGravLoss = singleDv = compBurnSec = compExtraDv = compErrDeg = kickMaxBurnSec = kickExtraTimeSec = kickGravLossEst = 0.0;
            singleFuelOk = true;
            singleImpact = compValid = kicksValid = false;
            kickCount = 0;

            ManeuverNodeTools tools = MoarConicsAddon.Instance?.Tools;
            if (tools == null || !tools.EvaluateBurnStrategies(Math.Max(0, nodeIndex), desiredKicks, out BurnStrategyComparison c))
                return false;

            singleBurnSec = c.SingleBurnSec;
            singleGravLoss = c.SingleGravLossDv;
            singleDv = c.SingleDv;
            singleFuelOk = c.SingleFuelOk;
            singleImpact = c.SingleImpactWarn;
            compValid = c.CompValid;
            compBurnSec = c.CompBurnSec;
            compExtraDv = c.CompExtraDv;
            compErrDeg = c.CompErrDeg;
            kicksValid = c.KicksValid;
            kickCount = c.KickCount;
            kickMaxBurnSec = c.KickMaxBurnSec;
            kickExtraTimeSec = c.KickExtraTimeSec;
            kickGravLossEst = c.KickGravLossEst;
            return true;
        }

        public static bool PreviewBurnStrategy(int nodeIndex, int strategyIdx, out string statusMsg)
        {
            statusMsg = string.Empty;
            ManeuverNodeTools tools = MoarConicsAddon.Instance?.Tools;
            if (tools == null)
                return false;
            bool ok = tools.PreviewBurnStrategy(Math.Max(0, nodeIndex), strategyIdx);
            statusMsg = tools.Preview.Valid ? tools.Preview.Summary : (tools.StatusMessage ?? string.Empty);
            return ok;
        }

        public static bool CreatePostBurnTrimNode(
            double delaySec,
            double targetPeAltMeters,
            double targetIncDeg,
            bool lockInc,
            bool previewOnly,
            out string statusMsg)
        {
            statusMsg = string.Empty;
            ManeuverNodeTools tools = MoarConicsAddon.Instance?.Tools;
            if (tools == null)
                return false;
            bool ok = tools.CreatePostBurnTrimNode(delaySec, targetPeAltMeters, targetIncDeg, lockInc, previewOnly);
            statusMsg = tools.StatusMessage ?? string.Empty;
            return ok;
        }

        // ==================== EXISTING OPERATIONS (BACKWARD COMPATIBLE) ====================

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

        // ==================== TOTAL KSP ORBIT LINE OVERHAUL API ====================

        public static bool EnableVectorOrbitLines
        {
            get => MoarConicsAddon.Instance?.Settings != null && MoarConicsAddon.Instance.Settings.EnableVectorOrbitLines;
            set
            {
                MoarConicsSettings s = MoarConicsAddon.Instance?.Settings;
                if (s == null || s.EnableVectorOrbitLines == value) return;
                s.EnableVectorOrbitLines = value;
                s.NotifyVisualChanged();
            }
        }

        public static int OrbitTheme
        {
            get => MoarConicsAddon.Instance?.Settings != null ? (int)MoarConicsAddon.Instance.Settings.OrbitTheme : 0;
            set
            {
                MoarConicsSettings s = MoarConicsAddon.Instance?.Settings;
                if (s == null) return;
                OrbitLineTheme t = (OrbitLineTheme)Mathf.Clamp(value, 0, 2);
                if (s.OrbitTheme == t) return;
                s.OrbitTheme = t;
                s.NotifyVisualChanged();
            }
        }

        public static int ManeuverLineStyle
        {
            get => MoarConicsAddon.Instance?.Settings != null ? (int)MoarConicsAddon.Instance.Settings.ManeuverLineStyle : 0;
            set
            {
                MoarConicsSettings s = MoarConicsAddon.Instance?.Settings;
                if (s == null) return;
                OrbitManeuverStyle m = (OrbitManeuverStyle)Mathf.Clamp(value, 0, 2);
                if (s.ManeuverLineStyle == m) return;
                s.ManeuverLineStyle = m;
                s.NotifyVisualChanged();
            }
        }

        public static int FiniteBurnDisplayMode
        {
            get => MoarConicsAddon.Instance?.Settings != null ? (int)MoarConicsAddon.Instance.Settings.FiniteBurnDisplayMode : 0;
            set
            {
                MoarConicsSettings s = MoarConicsAddon.Instance?.Settings;
                if (s == null) return;
                OrbitFiniteBurnMode f = (OrbitFiniteBurnMode)Mathf.Clamp(value, 0, 2);
                if (s.FiniteBurnDisplayMode == f) return;
                s.FiniteBurnDisplayMode = f;
                s.NotifyVisualChanged();
            }
        }

        public static int OrbitPerfMode
        {
            get => MoarConicsAddon.Instance?.Settings != null ? (int)MoarConicsAddon.Instance.Settings.OrbitPerf : 0;
            set
            {
                MoarConicsSettings s = MoarConicsAddon.Instance?.Settings;
                if (s == null) return;
                MoarConics.OrbitPerfMode p = (MoarConics.OrbitPerfMode)Mathf.Clamp(value, 0, 1);
                if (s.OrbitPerf == p) return;
                s.OrbitPerf = p;
                s.NotifyVisualChanged();
            }
        }

        public static int OrbitDashScale
        {
            get => MoarConicsAddon.Instance?.Settings != null ? (int)MoarConicsAddon.Instance.Settings.DashScale : 1;
            set
            {
                MoarConicsSettings s = MoarConicsAddon.Instance?.Settings;
                if (s == null) return;
                MoarConics.OrbitDashScale d = (MoarConics.OrbitDashScale)Mathf.Clamp(value, 0, 2);
                if (s.DashScale == d) return;
                s.DashScale = d;
                s.NotifyVisualChanged();
            }
        }

        public static float OrbitWidthScale
        {
            get => MoarConicsAddon.Instance?.Settings != null ? MoarConicsAddon.Instance.Settings.OrbitWidthScale : 1.0f;
            set
            {
                MoarConicsSettings s = MoarConicsAddon.Instance?.Settings;
                if (s == null) return;
                float clamped = Mathf.Clamp(value, 0.70f, 1.60f);
                if (Mathf.Abs(s.OrbitWidthScale - clamped) < 0.005f) return;
                s.OrbitWidthScale = clamped;
                s.NotifyVisualChanged();
            }
        }

        public static float BackgroundOrbitDim
        {
            get => MoarConicsAddon.Instance?.Settings != null ? MoarConicsAddon.Instance.Settings.BackgroundOrbitDim : 0.48f;
            set
            {
                MoarConicsSettings s = MoarConicsAddon.Instance?.Settings;
                if (s == null) return;
                float clamped = Mathf.Clamp(value, 0.0f, 0.85f);
                if (Mathf.Abs(s.BackgroundOrbitDim - clamped) < 0.005f) return;
                s.BackgroundOrbitDim = clamped;
                s.NotifyVisualChanged();
            }
        }

        public static bool OrbitDirectionalFade
        {
            get => MoarConicsAddon.Instance?.Settings == null || MoarConicsAddon.Instance.Settings.OrbitDirectionalFade;
            set
            {
                MoarConicsSettings s = MoarConicsAddon.Instance?.Settings;
                if (s == null || s.OrbitDirectionalFade == value) return;
                s.OrbitDirectionalFade = value;
                s.NotifyVisualChanged();
            }
        }

        public static bool OrbitAtmoHandoff
        {
            get => MoarConicsAddon.Instance?.Settings == null || MoarConicsAddon.Instance.Settings.OrbitAtmoHandoff;
            set
            {
                MoarConicsSettings s = MoarConicsAddon.Instance?.Settings;
                if (s == null || s.OrbitAtmoHandoff == value) return;
                s.OrbitAtmoHandoff = value;
                s.NotifyVisualChanged();
            }
        }

        public static bool OrbitBodyFixedDim
        {
            get => MoarConicsAddon.Instance?.Settings == null || MoarConicsAddon.Instance.Settings.OrbitBodyFixedDim;
            set
            {
                MoarConicsSettings s = MoarConicsAddon.Instance?.Settings;
                if (s == null || s.OrbitBodyFixedDim == value) return;
                s.OrbitBodyFixedDim = value;
                s.NotifyVisualChanged();
            }
        }

        public static bool OrbitContractAnimated
        {
            get => MoarConicsAddon.Instance?.Settings == null || MoarConicsAddon.Instance.Settings.OrbitContractAnimated;
            set
            {
                MoarConicsSettings s = MoarConicsAddon.Instance?.Settings;
                if (s == null || s.OrbitContractAnimated == value) return;
                s.OrbitContractAnimated = value;
                s.NotifyVisualChanged();
            }
        }

        public static bool OrbitEdgeOnClickFix
        {
            get => MoarConicsAddon.Instance?.Settings == null || MoarConicsAddon.Instance.Settings.OrbitEdgeOnClickFix;
            set
            {
                MoarConicsSettings s = MoarConicsAddon.Instance?.Settings;
                if (s == null || s.OrbitEdgeOnClickFix == value) return;
                s.OrbitEdgeOnClickFix = value;
            }
        }

        public static bool OrbitSmartSnap
        {
            get => MoarConicsAddon.Instance?.Settings == null || MoarConicsAddon.Instance.Settings.OrbitSmartSnap;
            set
            {
                MoarConicsSettings s = MoarConicsAddon.Instance?.Settings;
                if (s == null || s.OrbitSmartSnap == value) return;
                s.OrbitSmartSnap = value;
            }
        }

        public static bool OrbitCalmGizmo
        {
            get => MoarConicsAddon.Instance?.Settings == null || MoarConicsAddon.Instance.Settings.OrbitCalmGizmo;
            set
            {
                MoarConicsSettings s = MoarConicsAddon.Instance?.Settings;
                if (s == null || s.OrbitCalmGizmo == value) return;
                s.OrbitCalmGizmo = value;
                s.NotifyVisualChanged();
            }
        }

        public static bool TryGetOrbitRenderStats(
            out bool active,
            out int drawCalls,
            out int renderedOrbits,
            out int culledOrbits,
            out int vertexCount,
            out double lastRebuildMs)
        {
            active = MoarConicsStats.OrbitRendererActive;
            drawCalls = MoarConicsStats.OrbitDrawCalls;
            renderedOrbits = MoarConicsStats.OrbitRenderedCount;
            culledOrbits = MoarConicsStats.OrbitCulledCount;
            vertexCount = MoarConicsStats.OrbitVertexCount;
            lastRebuildMs = MoarConicsStats.OrbitLastRebuildMs;
            return active;
        }
    }
}
