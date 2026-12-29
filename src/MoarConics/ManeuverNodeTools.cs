using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using MoarConics.Burst;
using Unity.Mathematics;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace MoarConics
{
    public struct ArrivalTelemetry
    {
        public bool Valid;
        public bool HasEncounter;
        public string BodyName;
        public double PeAltitude;
        public double ApAltitude;
        public double InclinationDeg;
        public double VInfinity;
        public double CaptureDvCircular;
        public double CaptureDvElliptical;
        public double ArrivalUT;
        public double SunPhaseDeg; // 0 = noon (lit), 180 = midnight (dark)
        public double BurnDurationSec;
        public double PreBurnLeadSec;
        public bool FuelSufficient;
    }

    /// <summary>
    /// Demand-driven, dirty-cached controller for all MoarConics Maneuver Workbench features:
    /// Dynamic Patch Limit, Precise Editor, Undo/Redo, Arrival Readout, Burst Auto-Tune Optimizer,
    /// Multi-Orbit Encounter Scanner, Real-Time Interactive Lambert, Finite-Burn RK4, and Pe-Kick Splitter.
    /// Does ZERO per-frame work when Workbench is closed and Finite-Burn ghost is hidden.
    /// </summary>
    internal sealed unsafe class ManeuverNodeTools
    {
        private static readonly FieldInfo PatchLimitField = typeof(PatchedConicSolver)
            .GetField("patchLimit", BindingFlags.Instance | BindingFlags.NonPublic);

        private readonly MoarConicsSettings settings;
        private readonly PatchedConicsBridge conicsBridge;
        private readonly ManeuverUndoHistory undoHistory = new ManeuverUndoHistory();

        public int SelectedNodeIndex;
        public string StatusMessage = string.Empty;

        // Cached Arrival Telemetry (dirty-checked)
        public ArrivalTelemetry ArrivalSummary;
        private Guid lastArrVesselId;
        private double lastArrUT = double.NaN;
        private Vector3d lastArrDv;
        private int lastArrPlanCount = -1;

        // Cached Multi-Orbit Scan results
        public readonly OrbitEncounterCandidate[] ScanResults = new OrbitEncounterCandidate[10];
        public int ScanResultCount;
        public string ScanTargetName = string.Empty;

        // Cached Auto-Tune result
        public ManeuverOptimizeResult LastOptimizeResult;
        public bool HasOptimizeResult;

        // Cached Interactive Lambert result
        public LambertNodeResult LastLambertResult;
        public bool HasLambertResult;

        // Cached Finite-Burn RK4 & preallocated Map Ghost buffers (0 B/frame GC!)
        public FiniteBurnResult LastFiniteBurn;
        public bool HasFiniteBurnCache;
        public int FiniteBurnSequence;
        public CelestialBody FiniteBurnBody;
        public readonly double3[] GhostArcPoints = new double3[64];
        public readonly double3[] GhostPostOrbitPoints = new double3[96];

        private Guid lastFbVesselId;
        private double lastFbUT = double.NaN;
        private Vector3d lastFbDv;
        private int lastFbSteering = -1;
        private int lastFbStageCount = -1;
        private double lastFbMassSnapshot;

        public ManeuverUndoHistory Undo => undoHistory;

        public ManeuverNodeTools(MoarConicsSettings settings, PatchedConicsBridge conicsBridge)
        {
            this.settings = settings;
            this.conicsBridge = conicsBridge;
        }

        public static PatchedConicSolver GetActiveSolver(out Vessel vessel)
        {
            vessel = FlightGlobals.ActiveVessel;
            if (vessel == null || vessel.patchedConicSolver == null)
                return null;
            return vessel.patchedConicSolver;
        }

        public ManeuverNode GetSelectedNode(out Vessel vessel, out PatchedConicSolver solver)
        {
            solver = GetActiveSolver(out vessel);
            if (solver == null || solver.maneuverNodes == null || solver.maneuverNodes.Count == 0)
            {
                SelectedNodeIndex = 0;
                return null;
            }
            if (SelectedNodeIndex < 0)
                SelectedNodeIndex = 0;
            if (SelectedNodeIndex >= solver.maneuverNodes.Count)
                SelectedNodeIndex = solver.maneuverNodes.Count - 1;
            return solver.maneuverNodes[SelectedNodeIndex];
        }

        // ==================== DYNAMIC MOAR PATCHES ====================

        public int GetPatchLimit(Vessel vessel)
        {
            if (vessel == null || vessel.patchedConicSolver == null || PatchLimitField == null)
                return GameSettings.CONIC_PATCH_LIMIT;
            try
            {
                return (int)PatchLimitField.GetValue(vessel.patchedConicSolver);
            }
            catch
            {
                return GameSettings.CONIC_PATCH_LIMIT;
            }
        }

        public void SetPatchLimit(Vessel vessel, int newLimit)
        {
            if (vessel == null || vessel.patchedConicSolver == null || PatchLimitField == null)
                return;
            int clamped = Mathf.Clamp(newLimit, 1, Math.Min(20, vessel.patchedConicSolver.maxTotalPatches - 1));
            try
            {
                PatchLimitField.SetValue(vessel.patchedConicSolver, clamped);
                vessel.patchedConicSolver.UpdateFlightPlan();
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[MoarConics] Could not set patchLimit: " + ex.Message);
            }
        }

        public void ApplyDefaultPatchLimitIfConfigured(Vessel vessel)
        {
            if (settings.DefaultPatchLimit > 0 && vessel != null && vessel.patchedConicSolver != null)
                SetPatchLimit(vessel, settings.DefaultPatchLimit);
        }

        public PatchRendering.RelativityMode GetDrawMode(Vessel vessel)
        {
            if (vessel != null && vessel.patchedConicRenderer != null)
                return vessel.patchedConicRenderer.relativityMode;
            return (PatchRendering.RelativityMode)GameSettings.CONIC_PATCH_DRAW_MODE;
        }

        public void SetDrawMode(Vessel vessel, PatchRendering.RelativityMode mode)
        {
            if (vessel == null || vessel.patchedConicRenderer == null)
                return;
            vessel.patchedConicRenderer.relativityMode = mode;
            if (vessel.patchedConicRenderer.patchRenders != null)
            {
                for (int i = 0; i < vessel.patchedConicRenderer.patchRenders.Count; i++)
                    vessel.patchedConicRenderer.patchRenders[i].relativityMode = mode;
            }
            if (vessel.patchedConicRenderer.flightPlanRenders != null)
            {
                for (int i = 0; i < vessel.patchedConicRenderer.flightPlanRenders.Count; i++)
                    vessel.patchedConicRenderer.flightPlanRenders[i].relativityMode = mode;
            }
        }

        // ==================== PRECISE EDITOR & SNAP ====================

        public void CreateNodeAt(double ut, Vector3d dv)
        {
            PatchedConicSolver solver = GetActiveSolver(out Vessel v);
            if (solver == null)
                return;

            undoHistory.RecordBeforeEdit(v, solver, SelectedNodeIndex);
            double clampedUT = Math.Max(Planetarium.GetUniversalTime() + 10.0, ut);
            ManeuverNode node = solver.AddManeuverNode(clampedUT);
            node.OnGizmoUpdated(dv, clampedUT);
            SelectedNodeIndex = Math.Max(0, solver.maneuverNodes.IndexOf(node));
            InvalidateCaches();
        }

        public void DeleteSelectedNode()
        {
            ManeuverNode node = GetSelectedNode(out Vessel v, out PatchedConicSolver solver);
            if (node == null)
                return;

            undoHistory.RecordBeforeEdit(v, solver, SelectedNodeIndex);
            node.RemoveSelf();
            SelectedNodeIndex = Math.Max(0, Math.Min(SelectedNodeIndex, solver.maneuverNodes.Count - 1));
            InvalidateCaches();
        }

        public void NudgeSelectedNode(Vector3d deltaDv, double deltaUt, bool recordUndo = true)
        {
            ManeuverNode node = GetSelectedNode(out Vessel v, out PatchedConicSolver solver);
            if (node == null)
                return;

            if (recordUndo)
                undoHistory.RecordBeforeEdit(v, solver, SelectedNodeIndex);

            double newUT = Math.Max(Planetarium.GetUniversalTime() + 1.0, node.UT + deltaUt);
            Vector3d newDv = node.DeltaV + deltaDv;
            node.OnGizmoUpdated(newDv, newUT);
            InvalidateCaches();
        }

        public void SetSelectedNodeExact(Vector3d dv, double ut)
        {
            ManeuverNode node = GetSelectedNode(out Vessel v, out PatchedConicSolver solver);
            if (node == null)
                return;

            undoHistory.RecordBeforeEdit(v, solver, SelectedNodeIndex);
            double newUT = Math.Max(Planetarium.GetUniversalTime() + 1.0, ut);
            node.OnGizmoUpdated(dv, newUT);
            InvalidateCaches();
        }

        public void SnapSelectedNode(string snapKind)
        {
            ManeuverNode node = GetSelectedNode(out Vessel v, out PatchedConicSolver solver);
            if (node == null || node.patch == null)
                return;

            Orbit o = node.patch;
            double now = Planetarium.GetUniversalTime();
            double refUT = Math.Max(now + 1.0, node.UT);
            double targetUT = node.UT;

            switch (snapKind)
            {
                case "Pe":
                    targetUT = o.GetNextPeriapsisTime(now);
                    break;
                case "Ap":
                    if (o.eccentricity < 1.0)
                        targetUT = o.GetNextApoapsisTime(now);
                    break;
                case "+Orb":
                    if (o.eccentricity < 1.0)
                        targetUT = node.UT + o.period;
                    break;
                case "-Orb":
                    if (o.eccentricity < 1.0 && node.UT - o.period > now + 5.0)
                        targetUT = node.UT - o.period;
                    break;
                case "AN":
                case "DN":
                {
                    Orbit tgtOrbit = GetTargetOrbitInSameSoi(v, o.referenceBody);
                    double ta;
                    if (tgtOrbit != null)
                    {
                        ta = snapKind == "AN"
                            ? Orbit.AscendingNodeTrueAnomaly(o, tgtOrbit)
                            : Orbit.DescendingNodeTrueAnomaly(o, tgtOrbit);
                    }
                    else
                    {
                        // Equatorial AN/DN
                        double argPeRad = o.argumentOfPeriapsis * ConicMath.Deg2Rad;
                        ta = snapKind == "AN" ? -argPeRad : (Math.PI - argPeRad);
                    }
                    targetUT = o.TimeOfTrueAnomaly(ta, now);
                    if (targetUT <= now + 1.0 && o.eccentricity < 1.0)
                        targetUT += o.period;
                    break;
                }
            }

            if (!double.IsNaN(targetUT) && !double.IsInfinity(targetUT) && targetUT > now + 1.0)
            {
                undoHistory.RecordBeforeEdit(v, solver, SelectedNodeIndex);
                node.OnGizmoUpdated(node.DeltaV, targetUT);
                InvalidateCaches();
            }
        }

        public bool PerformUndo()
        {
            PatchedConicSolver solver = GetActiveSolver(out Vessel v);
            if (solver == null)
                return false;
            bool ok = undoHistory.TryUndo(v, solver, ref SelectedNodeIndex);
            if (ok)
                InvalidateCaches();
            return ok;
        }

        public bool PerformRedo()
        {
            PatchedConicSolver solver = GetActiveSolver(out Vessel v);
            if (solver == null)
                return false;
            bool ok = undoHistory.TryRedo(v, solver, ref SelectedNodeIndex);
            if (ok)
                InvalidateCaches();
            return ok;
        }

        public void RecordExternalUndoBeforeEdit(int nodeIndex)
        {
            PatchedConicSolver solver = GetActiveSolver(out Vessel v);
            if (solver == null)
                return;
            SelectedNodeIndex = Math.Max(0, nodeIndex);
            undoHistory.RecordBeforeEdit(v, solver, SelectedNodeIndex);
            InvalidateCaches();
        }

        // ==================== ARRIVAL TELEMETRY (DIRTY-CACHED) ====================

        public void RefreshArrivalTelemetryIfDirty()
        {
            ManeuverNode node = GetSelectedNode(out Vessel v, out PatchedConicSolver solver);
            if (node == null || v == null || node.nextPatch == null)
            {
                ArrivalSummary = default;
                lastArrUT = double.NaN;
                return;
            }

            int planCount = solver.flightPlan != null ? solver.flightPlan.Count : 0;
            if (v.id == lastArrVesselId &&
                node.UT == lastArrUT &&
                node.DeltaV == lastArrDv &&
                planCount == lastArrPlanCount)
            {
                return;
            }

            lastArrVesselId = v.id;
            lastArrUT = node.UT;
            lastArrDv = node.DeltaV;
            lastArrPlanCount = planCount;

            ArrivalTelemetry t = default;
            t.Valid = true;

            // Find the first Encounter patch downstream of node.nextPatch; fallback to node.nextPatch itself
            Orbit inspect = node.nextPatch;
            Orbit cursor = node.nextPatch;
            int guard = 0;
            while (cursor != null && guard++ < 24)
            {
                if (cursor.patchStartTransition == Orbit.PatchTransitionType.ENCOUNTER && cursor.referenceBody != null)
                {
                    inspect = cursor;
                    t.HasEncounter = true;
                    break;
                }
                if (cursor.patchEndTransition == Orbit.PatchTransitionType.FINAL ||
                    cursor.patchEndTransition == Orbit.PatchTransitionType.MANEUVER)
                    break;
                cursor = cursor.nextPatch;
            }

            if (inspect != null && inspect.referenceBody != null)
            {
                CelestialBody body = inspect.referenceBody;
                t.BodyName = body.bodyName;
                t.PeAltitude = inspect.PeA;
                t.ApAltitude = inspect.eccentricity < 1.0 ? inspect.ApA : double.PositiveInfinity;
                t.InclinationDeg = inspect.inclination;

                double peR = Math.Max(body.Radius * 0.1, inspect.PeR);
                double mu = body.gravParameter;
                double vPe = Math.Sqrt(Math.Max(0.0, mu * (2.0 / peR - 1.0 / inspect.semiMajorAxis)));
                double vCirc = Math.Sqrt(mu / peR);

                if (inspect.eccentricity >= 1.0 && inspect.semiMajorAxis < 0.0)
                    t.VInfinity = Math.Sqrt(-mu / inspect.semiMajorAxis);
                else
                    t.VInfinity = 0.0;

                t.CaptureDvCircular = Math.Max(0.0, vPe - vCirc);

                double capApR = double.IsInfinity(body.sphereOfInfluence) ? peR * 20.0 : Math.Max(peR * 1.1, body.sphereOfInfluence * 0.85);
                double capSma = 0.5 * (peR + capApR);
                double vCapEllip = Math.Sqrt(Math.Max(0.0, mu * (2.0 / peR - 1.0 / capSma)));
                t.CaptureDvElliptical = Math.Max(0.0, vPe - vCapEllip);

                double peUT = inspect.StartUT + inspect.timeToPe;
                t.ArrivalUT = peUT;

                // Sun phase angle at arrival periapsis (0 deg = noon/daylight, 180 deg = midnight/shadow)
                CelestialBody sun = Planetarium.fetch != null ? Planetarium.fetch.Sun : null;
                if (sun != null && sun != body)
                {
                    Vector3d peRel = inspect.getRelativePositionAtUT(peUT).xzy;
                    Vector3d toSun = sun.getTruePositionAtUT(peUT) - body.getTruePositionAtUT(peUT);
                    double dot = Vector3d.Dot(peRel.normalized, toSun.normalized);
                    t.SunPhaseDeg = ConicMath.SafeAcos(dot) * ConicMath.Rad2Deg;
                }
            }

            // Fast multi-stage Tsiolkovsky burn time
            BurnStageSpec* stages = stackalloc BurnStageSpec[16];
            int stCount = OrbitMarshal.PackVesselBurnStages(v, stages, 16);
            double dvMag = node.DeltaV.magnitude;
            if (stCount > 0 && dvMag > 1e-4)
            {
                t.BurnDurationSec = FiniteBurnBurst.ComputeDurationForDeltaV(stages, stCount, dvMag, out double achDv, out bool suff);
                t.PreBurnLeadSec = FiniteBurnBurst.ComputeDurationForDeltaV(stages, stCount, achDv * 0.5, out _, out _);
                t.FuelSufficient = suff;
            }
            else
            {
                t.FuelSufficient = dvMag <= 1e-4;
            }

            ArrivalSummary = t;
        }

        // ==================== PHASE 2: BURST AUTO-TUNE OPTIMIZER ====================

        public bool RunAutoTune(
            int goalMode,
            CelestialBody primaryTarget,
            CelestialBody secondaryTarget,
            double targetPeAltMeters,
            double targetIncDeg,
            bool optimizeInc,
            double returnPeAltMeters,
            bool optimizeUT)
        {
            ManeuverNode node = GetSelectedNode(out Vessel v, out PatchedConicSolver solver);
            if (node == null || node.patch == null || node.patch.referenceBody == null || primaryTarget == null)
            {
                StatusMessage = "Select a maneuver node and target body first.";
                return false;
            }

            if (!conicsBridge.BodyCache.TryGetBodyHierarchy(
                    out BodyHierarchyNode* bodies,
                    out int bodyCount,
                    out int* childIndices,
                    out int childCount))
            {
                StatusMessage = "Solar system hierarchy unavailable.";
                return false;
            }

            int startIdx = conicsBridge.BodyCache.GetHierarchyIndex(node.patch.referenceBody);
            int primIdx = conicsBridge.BodyCache.GetHierarchyIndex(primaryTarget);
            int secIdx = secondaryTarget != null ? conicsBridge.BodyCache.GetHierarchyIndex(secondaryTarget) : -1;

            if (startIdx < 0 || primIdx < 0)
            {
                StatusMessage = "Could not resolve body indices.";
                return false;
            }

            if (goalMode == OptimizeGoalCode.FreeReturn && secIdx < 0)
                secIdx = startIdx; // Default return body = current parent (e.g. Earth!)

            double now = Planetarium.GetUniversalTime();
            double prePeriod = node.patch.eccentricity < 1.0 ? node.patch.period : 36000.0;

            ManeuverOptimizeRequest req = new ManeuverOptimizeRequest
            {
                PreBurnOrbit = OrbitMarshal.PackOrbit(node.patch),
                InitialUT = node.UT,
                InitialDeltaV = OrbitMarshal.ToDouble3(node.DeltaV),
                StartBodyIdx = startIdx,
                PrimaryTargetBodyIdx = primIdx,
                SecondaryTargetBodyIdx = secIdx,
                GoalMode = goalMode,
                MaxPatches = goalMode == OptimizeGoalCode.FineTuneEncounter ? 4 : 5,
                MaxIterations = 240,
                TargetPeAltitude = targetPeAltMeters,
                TargetInclinationDeg = targetIncDeg,
                ReturnPeAltitude = returnPeAltMeters,
                MinUT = Math.Max(now + 10.0, node.UT - prePeriod * 0.45),
                MaxUT = node.UT + prePeriod * 0.45,
                DvPenaltyWeight = 0.05,
                OptimizeUT = optimizeUT ? (byte)1 : (byte)0,
                OptimizeInclination = optimizeInc ? (byte)1 : (byte)0,
                UseBspSoi = conicsBridge.EffectiveUseBspSoi ? (byte)1 : (byte)0
            };

            long t0 = Stopwatch.GetTimestamp();
            byte* scratch = conicsBridge.BodyCache.GetTargetingScratchPtr();
            ManeuverOptimizerBurst.OptimizeManeuver(in req, bodies, bodyCount, childIndices, childCount, scratch, out ManeuverOptimizeResult res);
            long elapsed = Stopwatch.GetTimestamp() - t0;

            MoarConicsStats.OptimizerRuns++;
            MoarConicsStats.LastOptimizerTicks = elapsed;
            LastOptimizeResult = res;
            HasOptimizeResult = true;

            double ms = elapsed * 1000.0 / Stopwatch.Frequency;
            if (res.HitPrimaryEncounter != 0)
            {
                undoHistory.RecordBeforeEdit(v, solver, SelectedNodeIndex);
                node.OnGizmoUpdated(OrbitMarshal.ToVector3d(res.BestDeltaV), res.BestUT);
                InvalidateCaches();

                if (goalMode == OptimizeGoalCode.FreeReturn && res.HitSecondaryEncounter != 0)
                {
                    StatusMessage = $"Free-Return locked in {ms:F1} ms ({res.IterationsUsed} evals): " +
                                    $"{primaryTarget.bodyName} Pe={res.AchievedPrimaryPeA * 0.001:F1} km, Return Pe={res.AchievedSecondaryPeA * 0.001:F1} km";
                }
                else if (goalMode == OptimizeGoalCode.GravityAssistChain && res.HitSecondaryEncounter != 0)
                {
                    StatusMessage = $"Chain locked in {ms:F1} ms: {primaryTarget.bodyName} Pe={res.AchievedPrimaryPeA * 0.001:F1} km -> " +
                                    $"{secondaryTarget?.bodyName} Pe={res.AchievedSecondaryPeA * 0.001:F1} km";
                }
                else
                {
                    StatusMessage = $"Auto-Tune locked in {ms:F1} ms ({res.IterationsUsed} evals): " +
                                    $"Pe={res.AchievedPrimaryPeA * 0.001:F1} km, Inc={res.AchievedPrimaryIncDeg:F2} deg";
                }
                return true;
            }

            // Even if SOI wasn't entered yet, apply improvement if miss distance shrank meaningfully
            undoHistory.RecordBeforeEdit(v, solver, SelectedNodeIndex);
            node.OnGizmoUpdated(OrbitMarshal.ToVector3d(res.BestDeltaV), res.BestUT);
            InvalidateCaches();
            StatusMessage = $"Closest approach reduced to {res.AchievedMissDistance * 0.001:F0} km ({ms:F1} ms) — click again or adjust UT closer.";
            return false;
        }

        // ==================== PHASE 3: MULTI-ORBIT ENCOUNTER SCANNER ====================

        public int RunMultiOrbitScan(int maxOrbits)
        {
            PatchedConicSolver solver = GetActiveSolver(out Vessel v);
            if (v == null || v.orbit == null)
            {
                ScanResultCount = 0;
                StatusMessage = "No active vessel orbit.";
                return 0;
            }

            ManeuverNode node = GetSelectedNode(out _, out _);
            Orbit scanOrbit = (node != null && node.nextPatch != null) ? node.nextPatch : v.orbit;
            double startUT = (node != null && node.nextPatch != null) ? node.UT : Planetarium.GetUniversalTime();

            if (scanOrbit.eccentricity >= 1.0)
            {
                ScanResultCount = 0;
                StatusMessage = "Multi-Orbit Scanner requires a closed elliptical orbit (e < 1).";
                return 0;
            }

            Orbit tgtOrbit = GetTargetOrbitInSameSoi(v, scanOrbit.referenceBody, out string tgtName, out double tgtSoi);
            if (tgtOrbit == null)
            {
                ScanResultCount = 0;
                StatusMessage = "Set a target body or vessel orbiting " + (scanOrbit.referenceBody?.bodyName ?? "current body") + ".";
                return 0;
            }

            MultiOrbitScanRequest req = new MultiOrbitScanRequest
            {
                VesselOrbit = OrbitMarshal.PackOrbit(scanOrbit),
                TargetOrbit = OrbitMarshal.PackOrbit(tgtOrbit),
                StartUT = startUT,
                TargetSoi = tgtSoi,
                MaxOrbits = Mathf.Clamp(maxOrbits, 1, 50),
                MaxResults = ScanResults.Length
            };

            long t0 = Stopwatch.GetTimestamp();
            int count;
            fixed (OrbitEncounterCandidate* ptr = ScanResults)
            {
                count = MultiOrbitScannerBurst.ScanMultiOrbit(in req, ptr);
            }
            long elapsed = Stopwatch.GetTimestamp() - t0;

            MoarConicsStats.MultiOrbitScans++;
            MoarConicsStats.LastScanTicks = elapsed;
            ScanResultCount = count;
            ScanTargetName = tgtName;
            StatusMessage = $"Scanned {req.MaxOrbits} orbits vs {tgtName} in {elapsed * 1000.0 / Stopwatch.Frequency:F2} ms.";
            return count;
        }

        public void JumpOrPhaseToCandidate(in OrbitEncounterCandidate cand, bool applyPhasingBurn)
        {
            PatchedConicSolver solver = GetActiveSolver(out Vessel v);
            if (solver == null || v == null || v.orbit == null)
                return;

            ManeuverNode node = GetSelectedNode(out _, out _);
            if (applyPhasingBurn)
            {
                double burnUT = node != null ? node.UT : Planetarium.GetUniversalTime() + 60.0;
                Vector3d dv = new Vector3d(0.0, 0.0, cand.PhasingProgradeDv);
                if (node != null)
                    SetSelectedNodeExact(node.DeltaV + dv, burnUT);
                else
                    CreateNodeAt(burnUT, dv);

                StatusMessage = $"Applied phasing burn ({cand.PhasingProgradeDv:+0.0;-0.0} m/s) targeting Orbit +{cand.OrbitNumber}.";
            }
            else
            {
                Orbit baseOrb = node != null && node.patch != null ? node.patch : v.orbit;
                if (baseOrb.eccentricity >= 1.0)
                    return;
                double newUT = (node != null ? node.UT : Planetarium.GetUniversalTime() + 60.0) + cand.OrbitNumber * baseOrb.period;
                if (node != null)
                    SetSelectedNodeExact(node.DeltaV, newUT);
                else
                    CreateNodeAt(newUT, Vector3d.zero);
                StatusMessage = $"Advanced node by +{cand.OrbitNumber} orbit(s).";
            }
        }

        // ==================== PHASE 3: REAL-TIME 60 FPS LAMBERT PLANNER ====================

        public bool ComputeAndApplyLambert(double departureOffsetSec, double tofSec, int numRevs, bool applyToNode, bool recordUndo)
        {
            PatchedConicSolver solver = GetActiveSolver(out Vessel v);
            if (solver == null || v == null || v.orbit == null || v.orbit.referenceBody == null)
            {
                StatusMessage = "No active orbit.";
                return false;
            }

            ITargetable tgt = FlightGlobals.fetch != null ? FlightGlobals.fetch.VesselTarget : null;
            if (tgt == null || tgt.GetOrbit() == null)
            {
                StatusMessage = "Set a Target body or vessel in Map View first.";
                return false;
            }

            Orbit vesselOrbit = v.orbit;
            Orbit tgtOrbit = tgt.GetOrbit();
            CelestialBody curBody = vesselOrbit.referenceBody;
            double depUT = Planetarium.GetUniversalTime() + Math.Max(30.0, departureOffsetSec);

            LambertNodeRequest req;
            if (ReferenceEquals(tgtOrbit.referenceBody, curBody))
            {
                // Same-SOI rendezvous / intercept
                req = new LambertNodeRequest
                {
                    OriginOrbit = OrbitMarshal.PackOrbit(vesselOrbit),
                    TargetOrbit = OrbitMarshal.PackOrbit(tgtOrbit),
                    TransferMu = curBody.gravParameter,
                    OriginBodyMu = curBody.gravParameter,
                    DepartureUT = depUT,
                    TimeOfFlight = Math.Max(60.0, tofSec),
                    NumRevs = Mathf.Clamp(numRevs, 0, 2),
                    Interplanetary = 0
                };
            }
            else if (curBody.referenceBody != null && curBody.orbit != null &&
                     ReferenceEquals(tgtOrbit.referenceBody, curBody.referenceBody))
            {
                // Interplanetary ejection from parking orbit around curBody
                if (vesselOrbit.eccentricity >= 1.0)
                {
                    StatusMessage = "Interplanetary Lambert requires closed parking orbit (e < 1).";
                    return false;
                }
                req = new LambertNodeRequest
                {
                    OriginOrbit = OrbitMarshal.PackOrbit(vesselOrbit),
                    OriginBodyOrbit = OrbitMarshal.PackOrbit(curBody.orbit),
                    TargetOrbit = OrbitMarshal.PackOrbit(tgtOrbit),
                    TransferMu = curBody.referenceBody.gravParameter,
                    OriginBodyMu = curBody.gravParameter,
                    DepartureUT = depUT,
                    TimeOfFlight = Math.Max(3600.0, tofSec),
                    NumRevs = Mathf.Clamp(numRevs, 0, 2),
                    Interplanetary = 1
                };
            }
            else
            {
                StatusMessage = "Target must orbit current body (Rendezvous) or parent body (Interplanetary).";
                return false;
            }

            MechJebBurstKernels.SolveLambertNode(in req, out LambertNodeResult res);
            LastLambertResult = res;
            HasLambertResult = res.Status == 0;

            if (res.Status != 0)
            {
                StatusMessage = $"No Lambert solution for ToF={tofSec:F0}s, revs={numRevs} (code {res.Status}).";
                return false;
            }

            if (applyToNode)
            {
                ManeuverNode node = GetSelectedNode(out _, out _);
                Vector3d dv = OrbitMarshal.ToVector3d(res.BurnDeltaV);
                if (node == null)
                {
                    CreateNodeAt(res.BurnUT, dv);
                }
                else
                {
                    if (recordUndo)
                        undoHistory.RecordBeforeEdit(v, solver, SelectedNodeIndex);
                    node.OnGizmoUpdated(dv, res.BurnUT);
                    InvalidateCaches();
                }
            }
            return true;
        }

        public void CreateArrivalMatchNode()
        {
            if (!HasLambertResult)
                return;
            ManeuverNode node = GetSelectedNode(out Vessel v, out PatchedConicSolver solver);
            if (node == null || node.nextPatch == null)
                return;

            double arrUT = LastLambertResult.ArrivalUT;
            ConicOrbitData post = OrbitMarshal.PackOrbit(node.nextPatch);
            ConicMath.GetOrbitFramePosVelAtUT(in post, arrUT, out double3 rArr, out double3 vArr);
            double3 nodeDv = ConicMath.OrbitFrameDvToNodeDv(rArr, vArr, LastLambertResult.ArrivalDeltaV);
            CreateNodeAt(arrUT, OrbitMarshal.ToVector3d(nodeDv));
            StatusMessage = $"Created arrival capture/match node ({LastLambertResult.ArrivalDvMag:F1} m/s).";
        }

        // ==================== PHASE 4: FINITE-BURN RK4 & PE-KICK SPLITTER ====================

        public void RefreshFiniteBurnIfDirty(bool force = false)
        {
            ManeuverNode node = GetSelectedNode(out Vessel v, out _);
            if (node == null || v == null || node.patch == null || node.patch.referenceBody == null || node.DeltaV.sqrMagnitude < 1e-4)
            {
                if (HasFiniteBurnCache)
                {
                    HasFiniteBurnCache = false;
                    FiniteBurnBody = null;
                    FiniteBurnSequence++;
                }
                return;
            }

            BurnStageSpec* stages = stackalloc BurnStageSpec[16];
            int stCount = OrbitMarshal.PackVesselBurnStages(v, stages, 16);
            double massNow = stCount > 0 ? Math.Round(stages[0].StartMassKg, 1) : 0.0;

            if (!force &&
                HasFiniteBurnCache &&
                v.id == lastFbVesselId &&
                node.UT == lastFbUT &&
                node.DeltaV == lastFbDv &&
                settings.FiniteBurnSteeringMode == lastFbSteering &&
                stCount == lastFbStageCount &&
                massNow == lastFbMassSnapshot)
            {
                return;
            }

            lastFbVesselId = v.id;
            lastFbUT = node.UT;
            lastFbDv = node.DeltaV;
            lastFbSteering = settings.FiniteBurnSteeringMode;
            lastFbStageCount = stCount;
            lastFbMassSnapshot = massNow;

            if (stCount <= 0)
            {
                HasFiniteBurnCache = false;
                FiniteBurnBody = null;
                FiniteBurnSequence++;
                return;
            }

            CelestialBody body = node.patch.referenceBody;
            FiniteBurnRequest req = new FiniteBurnRequest
            {
                PreBurnOrbit = OrbitMarshal.PackOrbit(node.patch),
                NodeUT = node.UT,
                NodeDeltaV = OrbitMarshal.ToDouble3(node.DeltaV),
                BodyRadius = body.Radius,
                BodyMu = body.gravParameter,
                BodySoi = body.sphereOfInfluence,
                SteeringMode = settings.FiniteBurnSteeringMode,
                Rk4Steps = 112,
                MaxArcPoints = GhostArcPoints.Length,
                MaxPostOrbitPoints = GhostPostOrbitPoints.Length
            };

            long t0 = Stopwatch.GetTimestamp();
            fixed (double3* arcPtr = GhostArcPoints)
            fixed (double3* postPtr = GhostPostOrbitPoints)
            {
                FiniteBurnBurst.SimulateFiniteBurn(in req, stages, stCount, arcPtr, postPtr, out LastFiniteBurn);
            }
            long elapsed = Stopwatch.GetTimestamp() - t0;

            MoarConicsStats.FiniteBurnRuns++;
            MoarConicsStats.LastFiniteBurnTicks = elapsed;
            HasFiniteBurnCache = true;
            FiniteBurnBody = body;
            FiniteBurnSequence++;
        }

        public bool RunFiniteBurnCompensate()
        {
            ManeuverNode node = GetSelectedNode(out Vessel v, out PatchedConicSolver solver);
            if (node == null || v == null || node.patch == null || node.patch.referenceBody == null)
            {
                StatusMessage = "Select a maneuver node first.";
                return false;
            }

            BurnStageSpec* stages = stackalloc BurnStageSpec[16];
            int stCount = OrbitMarshal.PackVesselBurnStages(v, stages, 16);
            if (stCount <= 0)
            {
                StatusMessage = "No active propulsion stages detected (check engine staging).";
                return false;
            }

            CelestialBody body = node.patch.referenceBody;
            FiniteBurnRequest req = new FiniteBurnRequest
            {
                PreBurnOrbit = OrbitMarshal.PackOrbit(node.patch),
                NodeUT = node.UT,
                NodeDeltaV = OrbitMarshal.ToDouble3(node.DeltaV),
                BodyRadius = body.Radius,
                BodyMu = body.gravParameter,
                BodySoi = body.sphereOfInfluence,
                SteeringMode = settings.FiniteBurnSteeringMode,
                Rk4Steps = 96
            };

            long t0 = Stopwatch.GetTimestamp();
            FiniteBurnBurst.CompensateFiniteBurn(in req, stages, stCount, out FiniteBurnCompensateResult comp);
            double ms = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;

            undoHistory.RecordBeforeEdit(v, solver, SelectedNodeIndex);
            node.OnGizmoUpdated(OrbitMarshal.ToVector3d(comp.CompensatedDeltaV), comp.CompensatedUT);
            InvalidateCaches();
            RefreshFiniteBurnIfDirty(force: true);

            StatusMessage = $"Finite-burn compensated in {ms:F1} ms ({comp.IterationsUsed} iters): " +
                            $"gravLoss={comp.GravityLossDv:F1} m/s, err={comp.ResidualAngleDeg:F3} deg";
            return comp.Converged != 0;
        }

        public bool RunSplitPeriapsisKicks(int desiredKickCount)
        {
            ManeuverNode node = GetSelectedNode(out Vessel v, out PatchedConicSolver solver);
            if (node == null || v == null || node.patch == null || node.patch.referenceBody == null)
            {
                StatusMessage = "Select a maneuver node first.";
                return false;
            }

            if (node.patch.eccentricity >= 1.0)
            {
                StatusMessage = "Periapsis-Kick splitter requires a closed initial orbit (e < 1).";
                return false;
            }

            BurnStageSpec* stages = stackalloc BurnStageSpec[16];
            int stCount = OrbitMarshal.PackVesselBurnStages(v, stages, 16);
            if (stCount <= 0)
            {
                StatusMessage = "No active propulsion stages detected.";
                return false;
            }

            PeKickRequest req = new PeKickRequest
            {
                PreBurnOrbit = OrbitMarshal.PackOrbit(node.patch),
                EjectionUT = node.UT,
                EjectionDeltaV = OrbitMarshal.ToDouble3(node.DeltaV),
                NowUT = Planetarium.GetUniversalTime(),
                MaxBurnSecPerKick = settings.MaxKickBurnSeconds,
                DesiredKickCount = desiredKickCount
            };

            PeKickNodeResult* kicks = stackalloc PeKickNodeResult[6];
            int kCount = FiniteBurnBurst.SplitPeriapsisKicks(in req, stages, stCount, kicks, 6);
            if (kCount < 2)
            {
                StatusMessage = "Could not split node (needs prograde burn > 10 m/s in closed orbit).";
                return false;
            }

            undoHistory.RecordBeforeEdit(v, solver, SelectedNodeIndex);

            // Replace selected node with the K sequential periapsis-kick nodes
            node.RemoveSelf();
            for (int i = 0; i < kCount; i++)
            {
                ManeuverNode added = solver.AddManeuverNode(kicks[i].UT);
                added.DeltaV = OrbitMarshal.ToVector3d(kicks[i].DeltaV);
            }
            solver.UpdateFlightPlan();
            SelectedNodeIndex = 0;
            InvalidateCaches();

            StatusMessage = $"Split into {kCount} window-locked periapsis kicks (first kick burn={kicks[0].BurnDurationSec:F0}s, final ejection locked).";
            return true;
        }

        // ==================== HELPERS ====================

        public void InvalidateCaches()
        {
            lastArrUT = double.NaN;
            lastFbUT = double.NaN;
        }

        public static Orbit GetTargetOrbitInSameSoi(Vessel v, CelestialBody refBody)
        {
            return GetTargetOrbitInSameSoi(v, refBody, out _, out _);
        }

        public static Orbit GetTargetOrbitInSameSoi(Vessel v, CelestialBody refBody, out string targetName, out double targetSoi)
        {
            targetName = string.Empty;
            targetSoi = 0.0;
            if (refBody == null || FlightGlobals.fetch == null)
                return null;

            ITargetable tgt = FlightGlobals.fetch.VesselTarget;
            if (tgt == null)
                return null;

            Orbit tgtOrbit = tgt.GetOrbit();
            if (tgtOrbit == null || !ReferenceEquals(tgtOrbit.referenceBody, refBody))
                return null;

            targetName = tgt.GetDisplayName();
            if (tgt is CelestialBody cb)
                targetSoi = cb.sphereOfInfluence;
            return tgtOrbit;
        }

        public static CelestialBody GetTargetBodyOrDefaultChild(Vessel v)
        {
            if (FlightGlobals.fetch != null && FlightGlobals.fetch.VesselTarget is CelestialBody cb)
                return cb;
            if (v != null && v.mainBody != null && v.mainBody.orbitingBodies != null && v.mainBody.orbitingBodies.Count > 0)
                return v.mainBody.orbitingBodies[0];
            return null;
        }
    }
}
