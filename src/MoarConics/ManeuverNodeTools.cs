using System;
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
    /// Demand-driven, dirty-cached controller for all MoarConics maneuver capabilities:
    /// decoupled per-node Arrival &amp; RK4 Finite-Burn telemetry, Smart Auto-Show Ghost,
    /// automatic Stock Gizmo Undo/Redo capture, Non-Destructive Preview/Apply/Cancel,
    /// Goal-Driven Route Finder, Burst Auto-Tune, Multi-Orbit Scanner, 60 FPS Lambert,
    /// Burn Strategy Comparison, and Post-Burn Trim.
    /// Zero allocations per steady-state frame.
    /// </summary>
    internal sealed unsafe class ManeuverNodeTools
    {
        private static readonly FieldInfo PatchLimitField = typeof(PatchedConicSolver)
            .GetField("patchLimit", BindingFlags.Instance | BindingFlags.NonPublic);

        private struct ArrivalCacheSlot
        {
            public bool Valid;
            public Guid VesselId;
            public int NodeIndex;
            public double NodeUT;
            public Vector3d NodeDv;
            public int PlanCount;
            public double AvailDvKey;
            public ArrivalTelemetry Data;
        }

        private struct FiniteBurnCacheSlot
        {
            public bool Valid;
            public bool HasGhostPoints;
            public bool WasAutoShown;
            public Guid VesselId;
            public int NodeIndex;
            public double NodeUT;
            public Vector3d EffDv;
            public int Steering;
            public int StageCount;
            public double MassKey;
            public double ThrustKey;
            public double StageDvKey;
            public double AvailDvKey;
            public double OrbitSmaKey;
            public double OrbitEccKey;
            public int GhostModeKey;
            public bool ForceUiKey;
            public FiniteBurnSnapshot Snapshot;
        }

        private readonly MoarConicsSettings settings;
        private readonly PatchedConicsBridge conicsBridge;
        private readonly ManeuverUndoHistory undoHistory = new ManeuverUndoHistory();

        public int SelectedNodeIndex;
        public int ActiveGhostNodeIndex;
        public bool ForceShowGhostFromUi;
        public string StatusMessage = string.Empty;

        // Decoupled 2-slot zero-GC caches: Slot 0 = Node 0 (HUD/MJ2), Slot 1 = arbitrary inspected/ghost node
        private ArrivalCacheSlot arrSlot0;
        private ArrivalCacheSlot arrSlotOther;
        private FiniteBurnCacheSlot fbSlot0;
        private FiniteBurnCacheSlot fbSlotOther;

        // Public legacy/overlay properties synced from the active node
        public ArrivalTelemetry ArrivalSummary;

        public readonly OrbitEncounterCandidate[] ScanResults = new OrbitEncounterCandidate[10];
        public int ScanResultCount;
        public string ScanTargetName = string.Empty;

        public ManeuverOptimizeResult LastOptimizeResult;
        public bool HasOptimizeResult;

        public LambertNodeResult LastLambertResult;
        public bool HasLambertResult;

        // Cached Finite-Burn RK4 & preallocated Map Ghost buffers (0 B/frame GC)
        public FiniteBurnResult LastFiniteBurn;
        public FiniteBurnSnapshot LastFiniteBurnSnapshot;
        public bool HasFiniteBurnCache;
        public int FiniteBurnSequence;
        public CelestialBody FiniteBurnBody;
        public bool FiniteBurnHasEncounterClip;
        public double FiniteBurnClipEndUT;
        private int ghostOwnerNodeIdx = -1;
        public int GhostOwnerNodeIndex => ghostOwnerNodeIdx;
        private Guid ghostOwnerVesselId;
        public readonly double3[] GhostArcPoints = new double3[64];
        public readonly double3[] GhostPostOrbitPoints = new double3[256];

        // First-class Non-Destructive Preview state (Emerald Map Ribbon + Apply/Cancel)
        public readonly ManeuverPreviewState Preview = new ManeuverPreviewState();

        // Cached Burn Strategy Comparison (Single vs Compensated vs Pe-Kicks)
        public BurnStrategyComparison LastBurnComparison;

        // Zero-GC Stock Map Gizmo Undo Tracker
        private const int MaxTrackedNodes = 16;
        private Guid gizmoVesselId;
        private readonly ManeuverUndoHistory.NodeRecord[] gizmoCommitted = new ManeuverUndoHistory.NodeRecord[MaxTrackedNodes];
        private int gizmoCommittedCount;
        private readonly ManeuverUndoHistory.NodeRecord[] gizmoLatest = new ManeuverUndoHistory.NodeRecord[MaxTrackedNodes];
        private int gizmoLatestCount;
        private bool gizmoDirtyPending;
        private float gizmoLastChangeTime;
        private float gizmoLastPollTime;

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

        private static ManeuverNode GetNodeAt(int nodeIndex, out Vessel vessel, out PatchedConicSolver solver, out int clampedIdx)
        {
            clampedIdx = 0;
            solver = GetActiveSolver(out vessel);
            if (solver == null || solver.maneuverNodes == null || solver.maneuverNodes.Count == 0)
                return null;
            clampedIdx = Mathf.Clamp(nodeIndex, 0, solver.maneuverNodes.Count - 1);
            return solver.maneuverNodes[clampedIdx];
        }

        // ==================== STOCK MAP GIZMO UNDO TRACKER (0 B/frame) ====================

        public void TickStockGizmoUndoTracker(Vessel v)
        {
            if (v == null || v.patchedConicSolver == null || v.patchedConicSolver.maneuverNodes == null)
                return;

            float now = Time.unscaledTime;
            if (now - gizmoLastPollTime < 0.10f)
                return;
            gizmoLastPollTime = now;

            PatchedConicSolver solver = v.patchedConicSolver;
            if (v.id != gizmoVesselId)
            {
                SyncStockGizmoBaseline(v, solver);
                return;
            }

            if (!MatchesRecords(solver, gizmoLatest, gizmoLatestCount))
            {
                CopySolverToRecords(solver, gizmoLatest, out gizmoLatestCount);
                gizmoDirtyPending = true;
                gizmoLastChangeTime = now;
            }
            else if (gizmoDirtyPending && now - gizmoLastChangeTime >= 0.60f)
            {
                FlushPendingGizmoUndo(v, solver);
            }
        }

        private void FlushPendingGizmoUndo(Vessel v, PatchedConicSolver solver)
        {
            if (!gizmoDirtyPending || v == null || solver == null)
                return;

            if (!RecordsEqual(gizmoCommitted, gizmoCommittedCount, gizmoLatest, gizmoLatestCount))
                undoHistory.RecordExplicitSnapshot(v, gizmoCommitted, gizmoCommittedCount, SelectedNodeIndex);

            CopyRecords(gizmoLatest, gizmoLatestCount, gizmoCommitted, out gizmoCommittedCount);
            gizmoDirtyPending = false;
        }

        private void SyncStockGizmoBaseline(Vessel v, PatchedConicSolver solver)
        {
            gizmoVesselId = v != null ? v.id : Guid.Empty;
            gizmoDirtyPending = false;
            if (solver == null || solver.maneuverNodes == null)
            {
                gizmoCommittedCount = 0;
                gizmoLatestCount = 0;
                return;
            }
            CopySolverToRecords(solver, gizmoCommitted, out gizmoCommittedCount);
            CopyRecords(gizmoCommitted, gizmoCommittedCount, gizmoLatest, out gizmoLatestCount);
        }

        private static void CopySolverToRecords(PatchedConicSolver solver, ManeuverUndoHistory.NodeRecord[] dst, out int count)
        {
            int n = solver.maneuverNodes != null ? Math.Min(solver.maneuverNodes.Count, MaxTrackedNodes) : 0;
            count = n;
            for (int i = 0; i < n; i++)
            {
                ManeuverNode m = solver.maneuverNodes[i];
                dst[i] = new ManeuverUndoHistory.NodeRecord { UT = m.UT, DeltaV = m.DeltaV };
            }
        }

        private static void CopyRecords(ManeuverUndoHistory.NodeRecord[] src, int srcCount, ManeuverUndoHistory.NodeRecord[] dst, out int dstCount)
        {
            dstCount = srcCount;
            for (int i = 0; i < srcCount; i++)
                dst[i] = src[i];
        }

        private static bool MatchesRecords(PatchedConicSolver solver, ManeuverUndoHistory.NodeRecord[] recs, int count)
        {
            int n = solver.maneuverNodes != null ? Math.Min(solver.maneuverNodes.Count, MaxTrackedNodes) : 0;
            if (n != count)
                return false;
            for (int i = 0; i < n; i++)
            {
                ManeuverNode m = solver.maneuverNodes[i];
                if (Math.Abs(m.UT - recs[i].UT) > 1e-3)
                    return false;
                if ((m.DeltaV - recs[i].DeltaV).sqrMagnitude > 1e-6)
                    return false;
            }
            return true;
        }

        private static bool RecordsEqual(ManeuverUndoHistory.NodeRecord[] a, int ca, ManeuverUndoHistory.NodeRecord[] b, int cb)
        {
            if (ca != cb)
                return false;
            for (int i = 0; i < ca; i++)
            {
                if (Math.Abs(a[i].UT - b[i].UT) > 1e-3)
                    return false;
                if ((a[i].DeltaV - b[i].DeltaV).sqrMagnitude > 1e-6)
                    return false;
            }
            return true;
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

            FlushPendingGizmoUndo(v, solver);
            undoHistory.RecordBeforeEdit(v, solver, SelectedNodeIndex);
            double clampedUT = Math.Max(Planetarium.GetUniversalTime() + 10.0, ut);
            ManeuverNode node = solver.AddManeuverNode(clampedUT);
            node.OnGizmoUpdated(dv, clampedUT);
            SelectedNodeIndex = Math.Max(0, solver.maneuverNodes.IndexOf(node));
            SyncStockGizmoBaseline(v, solver);
            InvalidateCaches();
        }

        public void DeleteSelectedNode()
        {
            ManeuverNode node = GetSelectedNode(out Vessel v, out PatchedConicSolver solver);
            if (node == null)
                return;

            FlushPendingGizmoUndo(v, solver);
            undoHistory.RecordBeforeEdit(v, solver, SelectedNodeIndex);
            node.RemoveSelf();
            SelectedNodeIndex = Math.Max(0, Math.Min(SelectedNodeIndex, solver.maneuverNodes.Count - 1));
            SyncStockGizmoBaseline(v, solver);
            InvalidateCaches();
        }

        public void NudgeSelectedNode(Vector3d deltaDv, double deltaUt, bool recordUndo = true)
        {
            ManeuverNode node = GetSelectedNode(out Vessel v, out PatchedConicSolver solver);
            if (node == null)
                return;

            if (recordUndo)
            {
                FlushPendingGizmoUndo(v, solver);
                undoHistory.RecordBeforeEdit(v, solver, SelectedNodeIndex);
            }

            double newUT = Math.Max(Planetarium.GetUniversalTime() + 1.0, node.UT + deltaUt);
            Vector3d newDv = node.DeltaV + deltaDv;
            node.OnGizmoUpdated(newDv, newUT);
            SyncStockGizmoBaseline(v, solver);
            InvalidateCaches();
        }

        public void SetSelectedNodeExact(Vector3d dv, double ut)
        {
            ManeuverNode node = GetSelectedNode(out Vessel v, out PatchedConicSolver solver);
            if (node == null)
                return;

            FlushPendingGizmoUndo(v, solver);
            undoHistory.RecordBeforeEdit(v, solver, SelectedNodeIndex);
            double newUT = Math.Max(Planetarium.GetUniversalTime() + 1.0, ut);
            node.OnGizmoUpdated(dv, newUT);
            SyncStockGizmoBaseline(v, solver);
            InvalidateCaches();
        }

        public void SnapSelectedNode(string snapKind)
        {
            ManeuverNode node = GetSelectedNode(out Vessel v, out PatchedConicSolver solver);
            if (node == null || node.patch == null)
                return;

            Orbit o = node.patch;
            double now = Planetarium.GetUniversalTime();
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
                FlushPendingGizmoUndo(v, solver);
                undoHistory.RecordBeforeEdit(v, solver, SelectedNodeIndex);
                node.OnGizmoUpdated(node.DeltaV, targetUT);
                SyncStockGizmoBaseline(v, solver);
                InvalidateCaches();
            }
        }

        public bool PerformUndo()
        {
            PatchedConicSolver solver = GetActiveSolver(out Vessel v);
            if (solver == null)
                return false;
            if (gizmoDirtyPending)
                FlushPendingGizmoUndo(v, solver);
            bool ok = undoHistory.TryUndo(v, solver, ref SelectedNodeIndex);
            if (ok)
            {
                SyncStockGizmoBaseline(v, solver);
                InvalidateCaches();
            }
            return ok;
        }

        public bool PerformRedo()
        {
            PatchedConicSolver solver = GetActiveSolver(out Vessel v);
            if (solver == null)
                return false;
            bool ok = undoHistory.TryRedo(v, solver, ref SelectedNodeIndex);
            if (ok)
            {
                SyncStockGizmoBaseline(v, solver);
                InvalidateCaches();
            }
            return ok;
        }

        public void RecordExternalUndoBeforeEdit(int nodeIndex)
        {
            PatchedConicSolver solver = GetActiveSolver(out Vessel v);
            if (solver == null)
                return;
            FlushPendingGizmoUndo(v, solver);
            int idx = Math.Max(0, nodeIndex);
            undoHistory.RecordBeforeEdit(v, solver, idx);
            SyncStockGizmoBaseline(v, solver);
            InvalidateCaches();
        }

        // ==================== DECOUPLED ARRIVAL TELEMETRY ====================

        public bool EvaluateArrivalForNode(int nodeIndex, out ArrivalTelemetry result)
        {
            result = default;
            ManeuverNode node = GetNodeAt(nodeIndex, out Vessel v, out PatchedConicSolver solver, out int idx);
            if (node == null || v == null || node.nextPatch == null)
                return false;

            int planCount = solver.flightPlan != null ? solver.flightPlan.Count : 0;
            BurnStageSpec* stages = stackalloc BurnStageSpec[16];
            int stCount = OrbitMarshal.PackVesselBurnStagesForNode(v, solver, idx, stages, 16, out double availDv);
            double availKey = Math.Round(availDv, 1);

            ref ArrivalCacheSlot slot = ref (idx == 0 ? ref arrSlot0 : ref arrSlotOther);
            if (slot.Valid &&
                slot.VesselId == v.id &&
                slot.NodeIndex == idx &&
                slot.NodeUT == node.UT &&
                slot.NodeDv == node.DeltaV &&
                slot.PlanCount == planCount &&
                slot.AvailDvKey == availKey)
            {
                result = slot.Data;
                return result.Valid;
            }

            ArrivalTelemetry t = default;
            t.Valid = true;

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

                t.VInfinity = (inspect.eccentricity >= 1.0 && inspect.semiMajorAxis < 0.0)
                    ? Math.Sqrt(-mu / inspect.semiMajorAxis)
                    : 0.0;

                t.CaptureDvCircular = Math.Max(0.0, vPe - vCirc);

                double capApR = double.IsInfinity(body.sphereOfInfluence) ? peR * 20.0 : Math.Max(peR * 1.1, body.sphereOfInfluence * 0.85);
                double capSma = 0.5 * (peR + capApR);
                double vCapEllip = Math.Sqrt(Math.Max(0.0, mu * (2.0 / peR - 1.0 / capSma)));
                t.CaptureDvElliptical = Math.Max(0.0, vPe - vCapEllip);

                double peUT = inspect.StartUT + inspect.timeToPe;
                t.ArrivalUT = peUT;

                CelestialBody sun = Planetarium.fetch != null ? Planetarium.fetch.Sun : null;
                if (sun != null && sun != body)
                {
                    Vector3d peRel = inspect.getRelativePositionAtUT(peUT).xzy;
                    Vector3d toSun = sun.getTruePositionAtUT(peUT) - body.getTruePositionAtUT(peUT);
                    double dot = Vector3d.Dot(peRel.normalized, toSun.normalized);
                    t.SunPhaseDeg = ConicMath.SafeAcos(dot) * ConicMath.Rad2Deg;
                }
            }

            double dvMag = ComputeRemainingNodeDv(v, node).magnitude;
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

            slot.Valid = true;
            slot.VesselId = v.id;
            slot.NodeIndex = idx;
            slot.NodeUT = node.UT;
            slot.NodeDv = node.DeltaV;
            slot.PlanCount = planCount;
            slot.AvailDvKey = availKey;
            slot.Data = t;

            result = t;
            return true;
        }

        public void RefreshArrivalTelemetryIfDirty()
        {
            if (EvaluateArrivalForNode(SelectedNodeIndex, out ArrivalTelemetry res))
                ArrivalSummary = res;
            else
                ArrivalSummary = default;
        }

        // ==================== DECOUPLED FINITE-BURN RK4 & SMART GHOST ====================

        private static Vector3d ComputeRemainingNodeDv(Vessel v, ManeuverNode node)
        {
            if (node == null)
                return Vector3d.zero;

            if (v != null && node.patch != null && ReferenceEquals(node.patch, v.orbit) &&
                node.nextPatch != null && ReferenceEquals(node.nextPatch.referenceBody, node.patch.referenceBody))
            {
                ConicOrbitData preOrbit = OrbitMarshal.PackOrbit(node.patch);
                ConicOrbitData targetOrbit = OrbitMarshal.PackOrbit(node.nextPatch);
                ConicMath.GetOrbitFramePosVelAtUT(in preOrbit, node.UT, out double3 rPre, out double3 vPre);
                ConicMath.GetOrbitFramePosVelAtUT(in targetOrbit, node.UT, out _, out double3 vTgt);
                double3 remDv = ConicMath.OrbitFrameDvToNodeDv(rPre, vPre, vTgt - vPre);
                if (!double.IsNaN(remDv.x) && !double.IsNaN(remDv.y) && !double.IsNaN(remDv.z) &&
                    !double.IsInfinity(remDv.x) && !double.IsInfinity(remDv.y) && !double.IsInfinity(remDv.z))
                {
                    return OrbitMarshal.ToVector3d(remDv);
                }
            }
            return node.DeltaV;
        }

        public bool ShouldRenderFiniteBurnGhost()
        {
            if (settings == null || !HasFiniteBurnCache)
                return false;
            if (settings.GhostMode == FiniteBurnGhostMode.Off)
                return false;
            if (settings.GhostMode == FiniteBurnGhostMode.Always || ForceShowGhostFromUi)
                return true;
            return LastFiniteBurnSnapshot.Valid && LastFiniteBurnSnapshot.ShouldAutoShow;
        }

        public bool EvaluateFiniteBurnForNode(int nodeIndex, bool updateGhostOverlay, out FiniteBurnSnapshot snapshot)
        {
            snapshot = default;
            ManeuverNode node = GetNodeAt(nodeIndex, out Vessel v, out PatchedConicSolver solver, out int idx);
            if (node == null || v == null || node.patch == null || node.patch.referenceBody == null || node.DeltaV.sqrMagnitude < 1e-4)
            {
                if (updateGhostOverlay && HasFiniteBurnCache)
                {
                    HasFiniteBurnCache = false;
                    LastFiniteBurnSnapshot = default;
                    FiniteBurnBody = null;
                    ghostOwnerNodeIdx = -1;
                    FiniteBurnSequence++;
                }
                return false;
            }

            Vector3d remVec = ComputeRemainingNodeDv(v, node);
            double3 effectiveNodeDv = OrbitMarshal.ToDouble3(remVec);
            double remMag = math.length(effectiveNodeDv);
            if (remMag < 0.1)
            {
                if (updateGhostOverlay && HasFiniteBurnCache)
                {
                    HasFiniteBurnCache = false;
                    LastFiniteBurnSnapshot = default;
                    FiniteBurnBody = null;
                    ghostOwnerNodeIdx = -1;
                    FiniteBurnSequence++;
                }
                return false;
            }

            ConicOrbitData preOrbit = OrbitMarshal.PackOrbit(node.patch);
            BurnStageSpec* stages = stackalloc BurnStageSpec[16];
            int stCount = OrbitMarshal.PackVesselBurnStagesForNode(v, solver, idx, stages, 16, out double availableDv);

            double massNow = stCount > 0 ? Math.Round(stages[0].StartMassKg, 1) : 0.0;
            double thrustNow = stCount > 0 ? Math.Round(stages[0].ThrustNewtons, 1) : 0.0;
            double stageDvNow = stCount > 0 ? Math.Round(stages[0].StageDeltaV, 1) : 0.0;
            double availKey = Math.Round(availableDv, 1);
            double smaNow = Math.Round(preOrbit.SemiMajorAxis, 1);
            double eccNow = Math.Round(preOrbit.Eccentricity, 5);
            Vector3d effDvRounded = new Vector3d(Math.Round(remVec.x, 2), Math.Round(remVec.y, 2), Math.Round(remVec.z, 2));
            int ghostModeKey = settings != null ? (int)settings.GhostMode : 0;

            ref FiniteBurnCacheSlot slot = ref (idx == 0 ? ref fbSlot0 : ref fbSlotOther);
            bool cacheHit = slot.Valid &&
                            (!updateGhostOverlay || (HasFiniteBurnCache && slot.HasGhostPoints && ghostOwnerNodeIdx == idx && ghostOwnerVesselId == v.id)) &&
                            slot.VesselId == v.id &&
                            slot.NodeIndex == idx &&
                            slot.NodeUT == node.UT &&
                            slot.EffDv == effDvRounded &&
                            slot.Steering == settings.FiniteBurnSteeringMode &&
                            slot.StageCount == stCount &&
                            slot.MassKey == massNow &&
                            slot.ThrustKey == thrustNow &&
                            slot.StageDvKey == stageDvNow &&
                            slot.AvailDvKey == availKey &&
                            slot.OrbitSmaKey == smaNow &&
                            slot.OrbitEccKey == eccNow &&
                            slot.GhostModeKey == ghostModeKey &&
                            slot.ForceUiKey == ForceShowGhostFromUi;

            if (cacheHit)
            {
                snapshot = slot.Snapshot;
                if (updateGhostOverlay)
                {
                    LastFiniteBurn = snapshot.Result;
                    LastFiniteBurnSnapshot = snapshot;
                    FiniteBurnBody = snapshot.Body;
                    HasFiniteBurnCache = true;
                }
                return snapshot.Valid;
            }

            if (stCount <= 0)
            {
                slot.Valid = false;
                if (updateGhostOverlay && HasFiniteBurnCache)
                {
                    HasFiniteBurnCache = false;
                    LastFiniteBurnSnapshot = default;
                    FiniteBurnBody = null;
                    ghostOwnerNodeIdx = -1;
                    FiniteBurnSequence++;
                }
                return false;
            }

            CelestialBody body = node.patch.referenceBody;
            FiniteBurnRequest req = new FiniteBurnRequest
            {
                PreBurnOrbit = preOrbit,
                NodeUT = node.UT,
                NodeDeltaV = effectiveNodeDv,
                BodyRadius = body.Radius,
                BodyAtmosphereDepth = body.atmosphere ? body.atmosphereDepth : 0.0,
                BodyMu = body.gravParameter,
                BodySoi = body.sphereOfInfluence,
                SteeringMode = settings.FiniteBurnSteeringMode,
                Rk4Steps = updateGhostOverlay ? 112 : 80,
                MaxArcPoints = updateGhostOverlay ? GhostArcPoints.Length : 0,
                MaxPostOrbitPoints = updateGhostOverlay ? GhostPostOrbitPoints.Length : 0
            };

            long t0 = Stopwatch.GetTimestamp();
            FiniteBurnResult fb;
            if (updateGhostOverlay)
            {
                fixed (double3* arcPtr = GhostArcPoints)
                fixed (double3* postPtr = GhostPostOrbitPoints)
                {
                    FiniteBurnBurst.SimulateFiniteBurn(in req, stages, stCount, arcPtr, postPtr, out fb);
                }
            }
            else
            {
                FiniteBurnBurst.SimulateFiniteBurn(in req, stages, stCount, null, null, out fb);
            }
            long elapsed = Stopwatch.GetTimestamp() - t0;
            double solveMs = elapsed * 1000.0 / Stopwatch.Frequency;

            MoarConicsStats.FiniteBurnRuns++;
            MoarConicsStats.LastFiniteBurnTicks = elapsed;

            // Impulsive comparison baseline + encounter loss/change detection
            double impPeA = fb.PostBurnPeA;
            double impApA = fb.PostBurnApA;
            bool impEscapes = fb.PostBurnOrbit.Eccentricity >= 1.0;
            bool impHadEncounter = false;
            int impEncBodyIdx = -1;
            if (node.nextPatch != null)
            {
                impPeA = node.nextPatch.PeA;
                impEscapes = node.nextPatch.eccentricity >= 1.0;
                impApA = impEscapes ? double.PositiveInfinity : node.nextPatch.ApA;
                if (node.nextPatch.patchEndTransition == Orbit.PatchTransitionType.ENCOUNTER &&
                    node.nextPatch.nextPatch != null && node.nextPatch.nextPatch.referenceBody != null)
                {
                    impHadEncounter = true;
                    impEncBodyIdx = conicsBridge.BodyCache.GetHierarchyIndex(node.nextPatch.nextPatch.referenceBody);
                }
            }

            bool encounterChanged = CheckFiniteEncounterChanged(
                body, in fb.PostBurnOrbit, fb.BurnEndUT, impHadEncounter, impEncBodyIdx,
                out bool finHasEnc, out double finEncUT);

            // Clip post-burn ghost cleanly at confirmed child-body SOI entry (matches stock KSP patch clipping)
            bool clippedToEnc = fb.ImpactWarning == 0 && finHasEnc && finEncUT > fb.BurnEndUT + 1.0;
            if (updateGhostOverlay && clippedToEnc)
            {
                fixed (double3* postPtr = GhostPostOrbitPoints)
                {
                    fb.PostOrbitPointCount = ConicMath.SampleOrbitArc(
                        in fb.PostBurnOrbit, fb.BurnEndUT, finEncUT, postPtr, GhostPostOrbitPoints.Length);
                }
            }

            bool finEscapes = fb.PostBurnOrbit.Eccentricity >= 1.0;

            bool shouldAutoShow = SmartConicsHeuristics.EvaluateAutoShowGhost(
                settings.GhostMode,
                ForceShowGhostFromUi,
                slot.WasAutoShown,
                fb.FuelSufficient != 0,
                fb.ImpactWarning,
                encounterChanged,
                fb.TotalBurnTime,
                fb.GravityLossDv,
                body.Radius,
                impPeA,
                impApA,
                impEscapes,
                fb.PostBurnPeA,
                fb.PostBurnApA,
                finEscapes);

            FiniteBurnSnapshot snap = new FiniteBurnSnapshot
            {
                Valid = true,
                NodeIndex = idx,
                Body = body,
                Result = fb,
                RequestedDv = node.DeltaV.magnitude,
                RemainingDv = remMag,
                AvailableDv = availableDv,
                ImpulsivePeA = impPeA,
                ImpulsiveApA = impApA,
                ImpulsiveEscapes = impEscapes,
                ImpulsiveHadEncounter = impHadEncounter,
                EncounterChanged = encounterChanged,
                ShouldAutoShow = shouldAutoShow,
                SolveMs = solveMs
            };

            slot.Valid = true;
            slot.HasGhostPoints = updateGhostOverlay;
            slot.WasAutoShown = shouldAutoShow;
            slot.VesselId = v.id;
            slot.NodeIndex = idx;
            slot.NodeUT = node.UT;
            slot.EffDv = effDvRounded;
            slot.Steering = settings.FiniteBurnSteeringMode;
            slot.StageCount = stCount;
            slot.MassKey = massNow;
            slot.ThrustKey = thrustNow;
            slot.StageDvKey = stageDvNow;
            slot.AvailDvKey = availKey;
            slot.OrbitSmaKey = smaNow;
            slot.OrbitEccKey = eccNow;
            slot.GhostModeKey = ghostModeKey;
            slot.ForceUiKey = ForceShowGhostFromUi;
            slot.Snapshot = snap;

            if (updateGhostOverlay)
            {
                LastFiniteBurn = fb;
                LastFiniteBurnSnapshot = snap;
                FiniteBurnBody = body;
                FiniteBurnHasEncounterClip = clippedToEnc;
                FiniteBurnClipEndUT = clippedToEnc ? finEncUT : 0.0;
                HasFiniteBurnCache = true;
                ghostOwnerNodeIdx = idx;
                ghostOwnerVesselId = v.id;
                FiniteBurnSequence++;
            }

            snapshot = snap;
            return true;
        }

        private bool CheckFiniteEncounterChanged(
            CelestialBody refBody,
            in ConicOrbitData finPostOrbit,
            double startUT,
            bool impHadEncounter,
            int impEncBodyIdx,
            out bool finHasEnc,
            out double finEncUT)
        {
            finHasEnc = false;
            finEncUT = 0.0;
            if (refBody == null || conicsBridge == null)
                return false;
            if (!impHadEncounter && (refBody.orbitingBodies == null || refBody.orbitingBodies.Count == 0))
                return false;

            if (!conicsBridge.BodyCache.TryGetBodyHierarchy(
                    out BodyHierarchyNode* bodies,
                    out int bodyCount,
                    out int* childIndices,
                    out _))
                return false;

            int refIdx = conicsBridge.BodyCache.GetHierarchyIndex(refBody);
            if (refIdx < 0 || refIdx >= bodyCount)
                return false;

            BodyHierarchyNode bNode = bodies[refIdx];
            int childCount = Math.Min(bNode.ChildCount, 32);
            if (childCount <= 0)
                return impHadEncounter;

            SiblingBodyData* sibs = stackalloc SiblingBodyData[32];
            for (int i = 0; i < childCount; i++)
            {
                int cIdx = childIndices[bNode.FirstChildOffset + i];
                BodyHierarchyNode cb = bodies[cIdx];
                sibs[i] = new SiblingBodyData
                {
                    Orbit = cb.Orbit,
                    SphereOfInfluence = cb.SphereOfInfluence,
                    BodyIndex = cIdx,
                    IsTargetBody = cIdx == impEncBodyIdx ? (byte)1 : (byte)0
                };
            }

            double endUT = finPostOrbit.Eccentricity < 1.0 ? startUT + finPostOrbit.Period : double.PositiveInfinity;
            CalculatePatchInput inp = new CalculatePatchInput
            {
                Primary = finPostOrbit,
                StartEpoch = startUT,
                StartUT = startUT,
                EndUT = endUT,
                OuterReaches = 1e20,
                Epsilon = 1e-3,
                MaxGeoIterations = 20,
                MaxTimeIterations = 35,
                UseBspSoi = conicsBridge.EffectiveUseBspSoi ? (byte)1 : (byte)0,
                AlwaysShowTargetMarkers = 0,
                DisableEscapeCheck = 0,
                IsBackground = 1,
                HasTargetBody = impHadEncounter ? (byte)1 : (byte)0,
                HasParentBody = bNode.ParentIndex >= 0 ? (byte)1 : (byte)0,
                HasAnyOtherCelestialBody = 1
            };

            byte* scratch = conicsBridge.BodyCache.GetTargetingScratchPtr();
            OrbitSolverBurstKernels.CalculatePatch(in inp, sibs, childCount, out CalculatePatchOutput po, scratch);

            finHasEnc = po.PatchEndTransition == PatchTransitionCode.Encounter &&
                        po.EncounterSiblingIndex >= 0 && po.EncounterSiblingIndex < childCount;
            if (finHasEnc)
                finEncUT = po.EndUT;
            int finEncIdx = finHasEnc ? sibs[po.EncounterSiblingIndex].BodyIndex : -1;

            if (impHadEncounter != finHasEnc)
                return true;
            if (impHadEncounter && finHasEnc && impEncBodyIdx >= 0 && finEncIdx != impEncBodyIdx)
                return true;
            return false;
        }

        public void RefreshFiniteBurnIfDirty(bool force = false)
        {
            if (force)
            {
                fbSlot0.Valid = false;
                fbSlotOther.Valid = false;
            }

            PatchedConicSolver solver = GetActiveSolver(out _);
            if (solver == null || solver.maneuverNodes == null || solver.maneuverNodes.Count == 0)
            {
                if (HasFiniteBurnCache)
                {
                    HasFiniteBurnCache = false;
                    LastFiniteBurnSnapshot = default;
                    FiniteBurnBody = null;
                    ghostOwnerNodeIdx = -1;
                    FiniteBurnSequence++;
                }
                return;
            }

            int ghostIdx = Mathf.Clamp(ActiveGhostNodeIndex, 0, solver.maneuverNodes.Count - 1);
            EvaluateFiniteBurnForNode(ghostIdx, updateGhostOverlay: true, out _);
        }

        public bool TryGetMapMarkerWorldPositions(
            out bool hasBurnout, out Vector3d burnoutWorldPos,
            out bool hasImpact, out Vector3d impactWorldPos,
            out bool hasPreview, out Vector3d previewTipWorldPos)
        {
            hasBurnout = false;
            hasImpact = false;
            hasPreview = false;
            burnoutWorldPos = Vector3d.zero;
            impactWorldPos = Vector3d.zero;
            previewTipWorldPos = Vector3d.zero;

            if (!MapView.MapIsEnabled)
                return false;

            CelestialFrameData zup = OrbitMarshal.PackZup();

            if (HasFiniteBurnCache && FiniteBurnBody != null && ShouldRenderFiniteBurnGhost())
            {
                FiniteBurnResult fb = LastFiniteBurn;
                Vector3d bodyPos = FiniteBurnBody.position;
                if (fb.FuelSufficient == 0 && fb.ArcPointCount >= 2)
                {
                    double3 pLocal = ConicMath.SwizzleXzy(zup.WorldToLocal(fb.BurnoutPos));
                    burnoutWorldPos = bodyPos + new Vector3d(pLocal.x, pLocal.y, pLocal.z);
                    hasBurnout = true;
                }
                if (fb.ImpactWarning != 0 && fb.HasImpactPoint != 0)
                {
                    double3 pLocal = ConicMath.SwizzleXzy(zup.WorldToLocal(fb.ImpactPos));
                    impactWorldPos = bodyPos + new Vector3d(pLocal.x, pLocal.y, pLocal.z);
                    hasImpact = true;
                }
            }

            if (Preview.Valid && Preview.Body != null && Preview.OrbitPointCount >= 2)
            {
                int tipIdx = Preview.OrbitPointCount / 2;
                double3 pLocal = ConicMath.SwizzleXzy(zup.WorldToLocal(Preview.OrbitPoints[tipIdx]));
                previewTipWorldPos = Preview.Body.position + new Vector3d(pLocal.x, pLocal.y, pLocal.z);
                hasPreview = true;
            }

            return hasBurnout || hasImpact || hasPreview;
        }

        // ==================== SMART LAMBERT BOUNDS & NON-DESTRUCTIVE PREVIEW ====================

        public bool ComputeSmartLambertBounds(
            Vessel v,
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

            if (v == null || v.orbit == null || v.orbit.referenceBody == null)
                return false;

            ITargetable tgt = FlightGlobals.fetch != null ? FlightGlobals.fetch.VesselTarget : null;
            if (tgt == null || tgt.GetOrbit() == null)
                return false;

            Orbit vOrb = v.orbit;
            Orbit tOrb = tgt.GetOrbit();
            CelestialBody curBody = vOrb.referenceBody;

            if (ReferenceEquals(tOrb.referenceBody, curBody))
            {
                double mu = curBody.gravParameter;
                double aH = 0.5 * (Math.Abs(vOrb.semiMajorAxis) + Math.Abs(tOrb.semiMajorAxis));
                double tH = Math.PI * Math.Sqrt(Math.Max(1.0, aH * aH * aH / Math.Max(1.0, mu)));
                double pV = vOrb.eccentricity < 1.0 ? vOrb.period : 3600.0;

                if (tgt is CelestialBody)
                {
                    targetKind = 2; // Moon in same SOI
                    minDepSec = 120.0;
                    maxDepSec = Math.Max(1800.0, Math.Min(pV * 2.5, 86400.0));
                    minTofSec = Math.Max(600.0, tH * 0.35);
                    maxTofSec = Math.Max(minTofSec * 2.5, tH * 1.85);
                }
                else
                {
                    targetKind = 1; // Vessel in same SOI
                    double pT = tOrb.eccentricity < 1.0 ? tOrb.period : pV;
                    double pMax = Math.Max(pV, pT);
                    minDepSec = 60.0;
                    maxDepSec = Math.Max(1800.0, Math.Min(pMax * 2.5, 86400.0));
                    minTofSec = Math.Max(120.0, tH * 0.25);
                    maxTofSec = Math.Max(minTofSec * 3.0, Math.Min(Math.Max(tH * 2.5, pMax * 2.0), 172800.0));
                }
                return true;
            }

            if (curBody.referenceBody != null && curBody.orbit != null &&
                ReferenceEquals(tOrb.referenceBody, curBody.referenceBody))
            {
                targetKind = 3; // Planet in parent SOI
                isInterplanetary = true;
                double parentMu = curBody.referenceBody.gravParameter;
                double pO = curBody.orbit.period;
                double pT = tOrb.period;
                double syn = Math.Abs(pO * pT / Math.Max(1.0, Math.Abs(pT - pO)));
                double aH = 0.5 * (Math.Abs(curBody.orbit.semiMajorAxis) + Math.Abs(tOrb.semiMajorAxis));
                double tH = Math.PI * Math.Sqrt(Math.Max(1.0, aH * aH * aH / Math.Max(1.0, parentMu)));

                minDepSec = 3600.0;
                maxDepSec = Math.Max(86400.0 * 30.0, Math.Min(syn * 1.05, 86400.0 * 900.0));
                minTofSec = Math.Max(86400.0, tH * 0.35);
                maxTofSec = Math.Max(minTofSec * 2.0, Math.Min(tH * 1.75, 86400.0 * 3650.0));
                return true;
            }

            return false;
        }

        private bool BuildLambertRequest(
            Vessel v,
            double depOffsetSec,
            double tofSec,
            int numRevs,
            out LambertNodeRequest req,
            out CelestialBody curBody,
            out ITargetable target,
            out string failReason)
        {
            req = default;
            curBody = null;
            target = null;
            failReason = string.Empty;

            if (v == null || v.orbit == null || v.orbit.referenceBody == null)
            {
                failReason = "No active orbit.";
                return false;
            }

            target = FlightGlobals.fetch != null ? FlightGlobals.fetch.VesselTarget : null;
            if (target == null || target.GetOrbit() == null)
            {
                failReason = "Set a Target in Map View first.";
                return false;
            }

            Orbit vesselOrbit = v.orbit;
            Orbit tgtOrbit = target.GetOrbit();
            curBody = vesselOrbit.referenceBody;
            double depUT = Planetarium.GetUniversalTime() + Math.Max(30.0, depOffsetSec);

            if (ReferenceEquals(tgtOrbit.referenceBody, curBody))
            {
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
                return true;
            }

            if (curBody.referenceBody != null && curBody.orbit != null &&
                ReferenceEquals(tgtOrbit.referenceBody, curBody.referenceBody))
            {
                if (vesselOrbit.eccentricity >= 1.0)
                {
                    failReason = "Interplanetary transfer requires closed parking orbit (e < 1).";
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
                return true;
            }

            failReason = "Target must orbit current body or parent body.";
            return false;
        }

        private void SampleOrbitIntoPreview(CelestialBody body, in ConicOrbitData postOrbit, double startUT, double travelTimeSec)
        {
            Preview.Body = body;
            Preview.BurnArcPointCount = 0;

            int n = Preview.OrbitPoints.Length;
            double span;
            if (postOrbit.Eccentricity < 1.0 && !double.IsInfinity(postOrbit.Period) && postOrbit.Period > 1.0)
            {
                span = travelTimeSec > 10.0 ? Math.Min(travelTimeSec, postOrbit.Period * 0.995) : postOrbit.Period * 0.995;
            }
            else
            {
                double maxR = double.IsInfinity(body.sphereOfInfluence) ? body.Radius * 30.0 : body.sphereOfInfluence * 0.95;
                double taMax = ConicMath.TrueAnomalyAtRadius(in postOrbit, maxR);
                double dtEsc = ConicMath.GetDTforTrueAnomalyAtUT(in postOrbit, taMax, startUT);
                if (double.IsNaN(dtEsc) || double.IsInfinity(dtEsc) || dtEsc <= 10.0)
                    dtEsc = Math.Max(600.0, Math.Min(travelTimeSec, 43200.0));
                span = travelTimeSec > 10.0 ? Math.Min(travelTimeSec, dtEsc) : dtEsc;
            }

            fixed (double3* dst = Preview.OrbitPoints)
            {
                Preview.OrbitPointCount = ConicMath.SampleOrbitArc(in postOrbit, startUT, startUT + span, dst, n);
            }
        }

        private bool EvaluatePreviewChain(
            CelestialBody startBody,
            in ConicOrbitData postOrbit,
            double startUT,
            CelestialBody primaryTarget,
            CelestialBody secondaryTarget,
            bool isFreeReturn,
            out bool hitPrimary,
            out double primPeA,
            out double primIncDeg,
            out double primArrUT,
            out double primCapCircDv,
            out double primSunPhaseDeg,
            out bool hitSecondary,
            out double secPeA)
        {
            hitPrimary = false;
            hitSecondary = false;
            primPeA = primIncDeg = primArrUT = primCapCircDv = primSunPhaseDeg = secPeA = 0.0;

            if (startBody == null || primaryTarget == null || conicsBridge == null)
                return false;

            if (!conicsBridge.BodyCache.TryGetBodyHierarchy(
                    out BodyHierarchyNode* bodies,
                    out int bodyCount,
                    out int* childIndices,
                    out _))
                return false;

            int curIdx = conicsBridge.BodyCache.GetHierarchyIndex(startBody);
            int primIdx = conicsBridge.BodyCache.GetHierarchyIndex(primaryTarget);
            int secIdx = secondaryTarget != null ? conicsBridge.BodyCache.GetHierarchyIndex(secondaryTarget) : (isFreeReturn ? curIdx : -1);
            if (curIdx < 0 || primIdx < 0)
                return false;

            ConicOrbitData curOrbit = postOrbit;
            double curStartUT = startUT;
            double curEndUT = curOrbit.Eccentricity < 1.0 ? curStartUT + curOrbit.Period : double.PositiveInfinity;
            SiblingBodyData* sibs = stackalloc SiblingBodyData[32];
            byte* scratch = conicsBridge.BodyCache.GetTargetingScratchPtr();

            for (int patch = 0; patch < 5; patch++)
            {
                BodyHierarchyNode curBody = bodies[curIdx];
                int childCount = Math.Min(curBody.ChildCount, 32);
                for (int i = 0; i < childCount; i++)
                {
                    int cIdx = childIndices[curBody.FirstChildOffset + i];
                    BodyHierarchyNode cb = bodies[cIdx];
                    sibs[i] = new SiblingBodyData
                    {
                        Orbit = cb.Orbit,
                        SphereOfInfluence = cb.SphereOfInfluence,
                        BodyIndex = cIdx,
                        IsTargetBody = (cIdx == primIdx || cIdx == secIdx) ? (byte)1 : (byte)0
                    };
                }

                CalculatePatchInput inp = new CalculatePatchInput
                {
                    Primary = curOrbit,
                    StartEpoch = curStartUT,
                    StartUT = curStartUT,
                    EndUT = curEndUT,
                    OuterReaches = 1e20,
                    Epsilon = 1e-3,
                    MaxGeoIterations = 25,
                    MaxTimeIterations = 45,
                    UseBspSoi = conicsBridge.EffectiveUseBspSoi ? (byte)1 : (byte)0,
                    AlwaysShowTargetMarkers = 1,
                    DisableEscapeCheck = 0,
                    IsBackground = 1,
                    HasTargetBody = 1,
                    HasParentBody = curBody.ParentIndex >= 0 ? (byte)1 : (byte)0,
                    HasAnyOtherCelestialBody = childCount > 0 ? (byte)1 : (byte)0
                };

                OrbitSolverBurstKernels.CalculatePatch(in inp, sibs, childCount, out CalculatePatchOutput po, scratch);

                if (po.PatchEndTransition == PatchTransitionCode.Encounter &&
                    po.EncounterSiblingIndex >= 0 && po.EncounterSiblingIndex < childCount)
                {
                    int nextIdx = sibs[po.EncounterSiblingIndex].BodyIndex;
                    double tSoi = po.EndUT;
                    ConicMath.GetOrbitFramePosVelAtUT(in curOrbit, tSoi, out double3 pPos, out double3 pVel);
                    ConicMath.GetOrbitFramePosVelAtUT(in bodies[nextIdx].Orbit, tSoi, out double3 cPos, out double3 cVel);

                    curOrbit = ConicMath.BuildOrbitFromFixedState(
                        pPos - cPos, pVel - cVel,
                        bodies[nextIdx].GravParameter, bodies[nextIdx].SphereOfInfluence, tSoi);
                    curIdx = nextIdx;
                    curStartUT = tSoi;
                    curEndUT = curOrbit.Eccentricity < 1.0 ? curStartUT + curOrbit.Period : double.PositiveInfinity;

                    if (nextIdx == primIdx && !hitPrimary)
                    {
                        hitPrimary = true;
                        double rBody = bodies[nextIdx].Radius;
                        double mu = bodies[nextIdx].GravParameter;
                        primPeA = curOrbit.PeR - rBody;
                        primIncDeg = ConicMath.GetInclinationDeg(in curOrbit);
                        primArrUT = tSoi + Math.Max(0.0, curOrbit.TimeToPe);

                        double peR = Math.Max(rBody * 0.1, curOrbit.PeR);
                        double vPe = Math.Sqrt(Math.Max(0.0, mu * (2.0 / peR - 1.0 / curOrbit.SemiMajorAxis)));
                        double vCirc = Math.Sqrt(mu / peR);
                        primCapCircDv = Math.Max(0.0, vPe - vCirc);

                        CelestialBody sun = Planetarium.fetch != null ? Planetarium.fetch.Sun : null;
                        if (sun != null && sun != primaryTarget)
                        {
                            double3 peOrb = ConicMath.GetOrbitFramePositionAtUT(in curOrbit, primArrUT);
                            CelestialFrameData zup = OrbitMarshal.PackZup();
                            double3 peLoc = ConicMath.SwizzleXzy(zup.WorldToLocal(peOrb));
                            Vector3d peRel = new Vector3d(peLoc.x, peLoc.y, peLoc.z);
                            Vector3d toSun = sun.getTruePositionAtUT(primArrUT) - primaryTarget.getTruePositionAtUT(primArrUT);
                            primSunPhaseDeg = ConicMath.SafeAcos(Vector3d.Dot(peRel.normalized, toSun.normalized)) * ConicMath.Rad2Deg;
                        }

                        if (!isFreeReturn && secIdx < 0)
                            break;
                    }
                    else if (nextIdx == secIdx && hitPrimary && !hitSecondary)
                    {
                        hitSecondary = true;
                        secPeA = curOrbit.PeR - bodies[nextIdx].Radius;
                        break;
                    }
                }
                else if (po.PatchEndTransition == PatchTransitionCode.Escape && curBody.ParentIndex >= 0)
                {
                    int parentIdx = curBody.ParentIndex;
                    double tEsc = po.UTsoi;
                    ConicMath.GetOrbitFramePosVelAtUT(in curOrbit, tEsc, out double3 pPos, out double3 pVel);
                    ConicMath.GetOrbitFramePosVelAtUT(in curBody.Orbit, tEsc, out double3 bPos, out double3 bVel);

                    curOrbit = ConicMath.BuildOrbitFromFixedState(
                        pPos + bPos, pVel + bVel,
                        bodies[parentIdx].GravParameter, bodies[parentIdx].SphereOfInfluence, tEsc);
                    curIdx = parentIdx;
                    curStartUT = tEsc;
                    curEndUT = curOrbit.Eccentricity < 1.0 ? curStartUT + curOrbit.Period : double.PositiveInfinity;

                    if (isFreeReturn && hitPrimary && parentIdx == secIdx)
                    {
                        hitSecondary = true;
                        secPeA = curOrbit.PeR - bodies[parentIdx].Radius;
                        break;
                    }
                }
                else
                {
                    break;
                }
            }

            return hitPrimary;
        }

        private void ComputePreviewFuelMargin(Vessel v, PatchedConicSolver solver, int replaceNodeIdx)
        {
            BurnStageSpec* stages = stackalloc BurnStageSpec[16];
            int priorIdx = replaceNodeIdx >= 0 ? replaceNodeIdx : (solver != null && solver.maneuverNodes != null ? solver.maneuverNodes.Count : 0);
            if (replaceNodeIdx == -2)
                priorIdx = 0;
            OrbitMarshal.PackVesselBurnStagesForNode(v, solver, priorIdx, stages, 16, out double availDv);
            Preview.AvailableDv = availDv;
            Preview.FuelMarginDv = availDv - Preview.TotalDv;
            Preview.FuelSufficient = Preview.FuelMarginDv >= -1.0;
        }

        /// <summary>
        /// Strictly non-destructive 60 FPS interactive Lambert solver: updates <see cref="Preview"/>
        /// and renders the emerald preview trajectory in Map View without mutating real maneuver nodes.
        /// </summary>
        public bool PreviewInteractiveLambert(
            int replaceNodeIndex,
            double depOffsetSec,
            double tofSec,
            int numRevs,
            bool includeArrivalNode)
        {
            PatchedConicSolver solver = GetActiveSolver(out Vessel v);
            if (!BuildLambertRequest(v, depOffsetSec, tofSec, numRevs, out LambertNodeRequest req, out CelestialBody curBody, out ITargetable target, out string failReason))
            {
                StatusMessage = failReason;
                return false;
            }

            MechJebBurstKernels.SolveLambertNode(in req, out LambertNodeResult res);
            LastLambertResult = res;
            HasLambertResult = res.Status == 0;

            if (res.Status != 0)
            {
                StatusMessage = $"No Lambert solution for ToF={tofSec:F0}s (code {res.Status}).";
                return false;
            }

            PopulateLambertPreview(v, solver, curBody, target, in req, in res, replaceNodeIndex, includeArrivalNode, isFastProfile: false);
            return true;
        }

        private void PopulateLambertPreview(
            Vessel v,
            PatchedConicSolver solver,
            CelestialBody curBody,
            ITargetable target,
            in LambertNodeRequest req,
            in LambertNodeResult res,
            int replaceNodeIndex,
            bool includeArrivalNode,
            bool isFastProfile)
        {
            ConicMath.ApplyManeuverDeltaV(in req.OriginOrbit, res.BurnUT, res.BurnDeltaV, out ConicOrbitData postOrbit);
            SampleOrbitIntoPreview(curBody, in postOrbit, res.BurnUT, res.ArrivalUT - res.BurnUT);

            Preview.Valid = true;
            Preview.ReplaceNodeIndex = replaceNodeIndex;
            Preview.NodeCount = 1;
            Preview.Nodes[0] = new PreviewNodeSpec
            {
                UT = res.BurnUT,
                DeltaV = OrbitMarshal.ToVector3d(res.BurnDeltaV),
                Label = "DEPART"
            };

            Preview.DepartureDv = res.DepartureDvMag;
            Preview.ArrivalDv = includeArrivalNode ? res.ArrivalDvMag : 0.0;
            Preview.TotalDv = Preview.DepartureDv + Preview.ArrivalDv;
            Preview.TravelTimeSec = Math.Max(0.0, res.ArrivalUT - res.BurnUT);
            Preview.TargetName = target != null ? target.GetDisplayName() : string.Empty;
            Preview.IsFastProfile = isFastProfile;
            Preview.HasEncounter = false;
            Preview.HasReturnEncounter = false;
            Preview.ArrivalPeA = 0.0;
            Preview.ArrivalIncDeg = 0.0;
            Preview.ArrivalSunPhaseDeg = 0.0;
            Preview.ReturnPeA = 0.0;

            if (target is CelestialBody tgtBody)
            {
                if (EvaluatePreviewChain(
                    curBody, in postOrbit, res.BurnUT, tgtBody, null, false,
                    out bool hitP, out double peA, out double incDeg, out double arrUT, out double capDv, out double sunDeg,
                    out _, out _))
                {
                    Preview.HasEncounter = hitP;
                    Preview.ArrivalPeA = peA;
                    Preview.ArrivalIncDeg = incDeg;
                    Preview.ArrivalSunPhaseDeg = sunDeg;
                    if (includeArrivalNode && capDv > 1.0)
                    {
                        Preview.ArrivalDv = capDv;
                        Preview.TotalDv = Preview.DepartureDv + capDv;
                        Preview.NodeCount = 2;
                        Preview.Nodes[1] = new PreviewNodeSpec
                        {
                            UT = arrUT,
                            DeltaV = new Vector3d(0.0, 0.0, -capDv),
                            Label = "CAPTURE"
                        };
                    }
                }
            }
            else if (includeArrivalNode && res.ArrivalDvMag > 0.2)
            {
                ConicMath.GetOrbitFramePosVelAtUT(in postOrbit, res.ArrivalUT, out double3 rArr, out double3 vArr);
                double3 nodeDv = ConicMath.OrbitFrameDvToNodeDv(rArr, vArr, res.ArrivalDeltaV);
                Preview.NodeCount = 2;
                Preview.Nodes[1] = new PreviewNodeSpec
                {
                    UT = res.ArrivalUT,
                    DeltaV = OrbitMarshal.ToVector3d(nodeDv),
                    Label = "MATCH V"
                };
            }

            ComputePreviewFuelMargin(v, solver, replaceNodeIndex);
            Preview.Summary = $"{Preview.TargetName}: Dep {Preview.DepartureDv:F0} m/s" +
                              (Preview.ArrivalDv > 0.5 ? $" + Arr {Preview.ArrivalDv:F0} m/s" : string.Empty);
            Preview.Sequence++;
        }

        /// <summary>
        /// Fast Burst 18x18 coarse + 5x5 local Lambert search (&lt; 5 ms) that populates <see cref="Preview"/>
        /// non-destructively with the optimal departure and transit window.
        /// </summary>
        public bool FindBestLambertWindow(
            int replaceNodeIndex,
            bool fastMode,
            int numRevs,
            bool includeArrivalNode,
            double minDepSec,
            double maxDepSec,
            double minTofSec,
            double maxTofSec,
            out double bestDepSec,
            out double bestTofSec)
        {
            bestDepSec = minDepSec;
            bestTofSec = minTofSec;

            PatchedConicSolver solver = GetActiveSolver(out Vessel v);
            if (!BuildLambertRequest(v, minDepSec, minTofSec, numRevs, out LambertNodeRequest baseReq, out CelestialBody curBody, out ITargetable target, out string failReason))
            {
                StatusMessage = failReason;
                return false;
            }

            double now = Planetarium.GetUniversalTime();
            double dMin = Math.Max(30.0, minDepSec);
            double dMax = Math.Max(dMin + 60.0, maxDepSec);
            double tMin = Math.Max(60.0, minTofSec);
            double tMax = Math.Max(tMin + 60.0, maxTofSec);

            long ts = Stopwatch.GetTimestamp();
            double bestScore = double.PositiveInfinity;
            LambertNodeResult bestRes = default;
            bool found = false;

            const int gridN = 18;
            double dStep = (dMax - dMin) / (gridN - 1);
            double tStep = (tMax - tMin) / (gridN - 1);

            for (int i = 0; i < gridN; i++)
            {
                double depOff = dMin + i * dStep;
                baseReq.DepartureUT = now + depOff;
                for (int j = 0; j < gridN; j++)
                {
                    double tof = tMin + j * tStep;
                    baseReq.TimeOfFlight = tof;
                    MechJebBurstKernels.SolveLambertNode(in baseReq, out LambertNodeResult r);
                    if (r.Status != 0)
                        continue;

                    double dvCost = r.DepartureDvMag + (includeArrivalNode ? r.ArrivalDvMag : 0.25 * r.ArrivalDvMag);
                    if (double.IsNaN(dvCost) || double.IsInfinity(dvCost) || dvCost <= 0.0)
                        continue;

                    double tofNorm = (tof - tMin) / Math.Max(1.0, tMax - tMin);
                    double score = fastMode ? dvCost * (1.0 + 0.65 * tofNorm) : dvCost;
                    if (score < bestScore)
                    {
                        bestScore = score;
                        bestDepSec = depOff;
                        bestTofSec = tof;
                        bestRes = r;
                        found = true;
                    }
                }
            }

            // 5x5 local refinement around coarse winner
            if (found)
            {
                double ldMin = Math.Max(dMin, bestDepSec - dStep);
                double ldMax = Math.Min(dMax, bestDepSec + dStep);
                double ltMin = Math.Max(tMin, bestTofSec - tStep);
                double ltMax = Math.Min(tMax, bestTofSec + tStep);
                for (int i = 0; i < 5; i++)
                {
                    double depOff = ldMin + (ldMax - ldMin) * (i / 4.0);
                    baseReq.DepartureUT = now + depOff;
                    for (int j = 0; j < 5; j++)
                    {
                        double tof = ltMin + (ltMax - ltMin) * (j / 4.0);
                        baseReq.TimeOfFlight = tof;
                        MechJebBurstKernels.SolveLambertNode(in baseReq, out LambertNodeResult r);
                        if (r.Status != 0)
                            continue;
                        double dvCost = r.DepartureDvMag + (includeArrivalNode ? r.ArrivalDvMag : 0.25 * r.ArrivalDvMag);
                        double tofNorm = (tof - tMin) / Math.Max(1.0, tMax - tMin);
                        double score = fastMode ? dvCost * (1.0 + 0.65 * tofNorm) : dvCost;
                        if (score < bestScore)
                        {
                            bestScore = score;
                            bestDepSec = depOff;
                            bestTofSec = tof;
                            bestRes = r;
                        }
                    }
                }
            }

            double ms = (Stopwatch.GetTimestamp() - ts) * 1000.0 / Stopwatch.Frequency;
            if (!found)
            {
                StatusMessage = $"No Lambert route found ({ms:F1} ms).";
                return false;
            }

            LastLambertResult = bestRes;
            HasLambertResult = true;
            PopulateLambertPreview(v, solver, curBody, target, in baseReq, in bestRes, replaceNodeIndex, includeArrivalNode, fastMode);
            StatusMessage = $"Best {(fastMode ? "fast" : "efficient")} window in {ms:F1} ms: Dep {bestRes.DepartureDvMag:F0} m/s, Arr {bestRes.ArrivalDvMag:F0} m/s.";
            return true;
        }

        // ==================== PHASE 4: GOAL-DRIVEN MISSION ROUTE FINDER ====================

        public bool FindMissionRoute(
            int objectiveCode,
            bool fastMode,
            double targetPeAltMeters,
            double targetIncDeg,
            bool lockInc,
            double returnPeAltMeters,
            CelestialBody secondaryBody,
            bool previewOnly,
            int replaceNodeIndex)
        {
            PatchedConicSolver solver = GetActiveSolver(out Vessel v);
            if (solver == null || v == null || v.orbit == null || v.orbit.referenceBody == null)
            {
                StatusMessage = "No active vessel orbit.";
                return false;
            }

            ITargetable tgt = FlightGlobals.fetch != null ? FlightGlobals.fetch.VesselTarget : null;
            if (tgt == null || tgt.GetOrbit() == null)
            {
                StatusMessage = "Select a target body or vessel in Map View first.";
                return false;
            }

            // 1. Vessel Match Velocity at Closest Approach
            if (objectiveCode == MissionObjectiveCode.MatchVelocity)
            {
                if (!ReferenceEquals(tgt.GetOrbit().referenceBody, v.orbit.referenceBody))
                {
                    StatusMessage = "Target must be in the same SOI to Match Velocity.";
                    return false;
                }

                double now = Planetarium.GetUniversalTime();
                double caUT = Orbit.NextCloseApproachTime(v.orbit, tgt.GetOrbit(), now + 15.0);
                if (double.IsNaN(caUT) || double.IsInfinity(caUT) || caUT <= now + 5.0)
                    caUT = now + Math.Min(600.0, v.orbit.period * 0.25);

                ConicOrbitData vo = OrbitMarshal.PackOrbit(v.orbit);
                ConicOrbitData to = OrbitMarshal.PackOrbit(tgt.GetOrbit());
                ConicMath.GetOrbitFramePosVelAtUT(in vo, caUT, out double3 rV, out double3 vV);
                ConicMath.GetOrbitFramePosVelAtUT(in to, caUT, out _, out double3 vT);
                double3 nodeDv = ConicMath.OrbitFrameDvToNodeDv(rV, vV, vT - vV);
                ConicMath.ApplyManeuverDeltaV(in vo, caUT, nodeDv, out ConicOrbitData matchPostOrbit);

                SampleOrbitIntoPreview(v.orbit.referenceBody, in matchPostOrbit, caUT, matchPostOrbit.Period);
                Preview.Valid = true;
                Preview.ReplaceNodeIndex = replaceNodeIndex;
                Preview.NodeCount = 1;
                Preview.Nodes[0] = new PreviewNodeSpec { UT = caUT, DeltaV = OrbitMarshal.ToVector3d(nodeDv), Label = "MATCH V" };
                Preview.DepartureDv = math.length(nodeDv);
                Preview.ArrivalDv = 0.0;
                Preview.TotalDv = Preview.DepartureDv;
                Preview.TravelTimeSec = Math.Max(0.0, caUT - now);
                Preview.TargetName = tgt.GetDisplayName();
                Preview.HasEncounter = true;
                Preview.HasReturnEncounter = false;
                Preview.IsFastProfile = fastMode;
                ComputePreviewFuelMargin(v, solver, replaceNodeIndex);
                Preview.Summary = $"Match velocity with {Preview.TargetName}: {Preview.TotalDv:F1} m/s";
                Preview.Sequence++;
                StatusMessage = Preview.Summary;
                return previewOnly || ApplyPreview();
            }

            // 2. Vessel Intercept / Rendezvous
            if (objectiveCode == MissionObjectiveCode.Intercept || objectiveCode == MissionObjectiveCode.Rendezvous)
            {
                ComputeSmartLambertBounds(v, out double dMin, out double dMax, out double tMin, out double tMax, out _, out _);
                bool ok = FindBestLambertWindow(
                    replaceNodeIndex, fastMode, 0,
                    includeArrivalNode: objectiveCode == MissionObjectiveCode.Rendezvous,
                    dMin, dMax, tMin, tMax, out _, out _);
                if (!ok)
                    return false;
                return previewOnly || ApplyPreview();
            }

            // 3. Celestial Body Objectives: Flyby, Orbit (Capture), FreeReturn, GravityAssist
            CelestialBody primaryBody = tgt as CelestialBody;
            if (primaryBody == null)
            {
                StatusMessage = "Select a celestial body target for this objective.";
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

            CelestialBody curBody = v.orbit.referenceBody;
            ConicOrbitData preOrbit = OrbitMarshal.PackOrbit(v.orbit);
            double seedUT;
            double3 seedDv;
            double seedTof = 0.0;

            // Reuse existing node as seed if replacing a valid non-zero node; otherwise Auto-Seed via Burst Lambert!
            ManeuverNode existing = (replaceNodeIndex >= 0 && solver.maneuverNodes != null && replaceNodeIndex < solver.maneuverNodes.Count)
                ? solver.maneuverNodes[replaceNodeIndex]
                : null;

            if (existing != null && existing.patch != null && existing.DeltaV.sqrMagnitude > 25.0)
            {
                preOrbit = OrbitMarshal.PackOrbit(existing.patch);
                curBody = existing.patch.referenceBody;
                seedUT = existing.UT;
                seedDv = OrbitMarshal.ToDouble3(existing.DeltaV);
            }
            else
            {
                ComputeSmartLambertBounds(v, out double dMin, out double dMax, out double tMin, out double tMax, out _, out _);
                bool seeded = FindBestLambertWindow(
                    replaceNodeIndex, fastMode, 0,
                    includeArrivalNode: objectiveCode == MissionObjectiveCode.Orbit,
                    dMin, dMax, tMin, tMax, out _, out double bestTof);
                if (!seeded || !HasLambertResult)
                    return false;
                seedUT = LastLambertResult.BurnUT;
                seedDv = LastLambertResult.BurnDeltaV;
                seedTof = bestTof;
            }

            int startIdx = conicsBridge.BodyCache.GetHierarchyIndex(curBody);
            int primIdx = conicsBridge.BodyCache.GetHierarchyIndex(primaryBody);
            int goalMode = objectiveCode == MissionObjectiveCode.FreeReturn
                ? OptimizeGoalCode.FreeReturn
                : (objectiveCode == MissionObjectiveCode.GravityAssist ? OptimizeGoalCode.GravityAssistChain : OptimizeGoalCode.FineTuneEncounter);
            int secIdx = secondaryBody != null
                ? conicsBridge.BodyCache.GetHierarchyIndex(secondaryBody)
                : (goalMode == OptimizeGoalCode.FreeReturn ? startIdx : -1);

            if (startIdx < 0 || primIdx < 0)
            {
                StatusMessage = "Could not resolve body indices.";
                return false;
            }

            double nowUT = Planetarium.GetUniversalTime();
            double prePeriod = preOrbit.Eccentricity < 1.0 && !double.IsInfinity(preOrbit.Period) ? preOrbit.Period : 36000.0;

            ManeuverOptimizeRequest optReq = new ManeuverOptimizeRequest
            {
                PreBurnOrbit = preOrbit,
                InitialUT = seedUT,
                InitialDeltaV = seedDv,
                StartBodyIdx = startIdx,
                PrimaryTargetBodyIdx = primIdx,
                SecondaryTargetBodyIdx = secIdx,
                GoalMode = goalMode,
                MaxPatches = goalMode == OptimizeGoalCode.FineTuneEncounter ? 4 : 5,
                MaxIterations = 240,
                TargetPeAltitude = targetPeAltMeters,
                TargetInclinationDeg = targetIncDeg,
                ReturnPeAltitude = returnPeAltMeters,
                MinUT = Math.Max(nowUT + 15.0, seedUT - prePeriod * 0.45),
                MaxUT = seedUT + prePeriod * 0.45,
                DvPenaltyWeight = 0.05,
                OptimizeUT = 1,
                OptimizeInclination = lockInc ? (byte)1 : (byte)0,
                UseBspSoi = conicsBridge.EffectiveUseBspSoi ? (byte)1 : (byte)0
            };

            long t0 = Stopwatch.GetTimestamp();
            byte* scratch = conicsBridge.BodyCache.GetTargetingScratchPtr();
            ManeuverOptimizerBurst.OptimizeManeuver(in optReq, bodies, bodyCount, childIndices, childCount, scratch, out ManeuverOptimizeResult optRes);
            long elapsed = Stopwatch.GetTimestamp() - t0;

            MoarConicsStats.OptimizerRuns++;
            MoarConicsStats.LastOptimizerTicks = elapsed;
            LastOptimizeResult = optRes;
            HasOptimizeResult = true;

            // Evaluate final preview trajectory & optional capture node
            double bestUT = optRes.BestUT;
            double3 bestDv = optRes.BestDeltaV;
            ConicMath.ApplyManeuverDeltaV(in preOrbit, bestUT, bestDv, out ConicOrbitData postOrbit);

            CelestialBody secBodyResolved = goalMode == OptimizeGoalCode.FreeReturn ? curBody : secondaryBody;
            bool hitPrim = EvaluatePreviewChain(
                curBody, in postOrbit, bestUT, primaryBody, secBodyResolved, goalMode == OptimizeGoalCode.FreeReturn,
                out _, out double peA, out double incDeg, out double arrUT, out double capCircDv, out double sunDeg,
                out bool hitSec, out double retPeA);

            double travelSec = hitPrim && arrUT > bestUT ? (arrUT - bestUT) : seedTof;
            SampleOrbitIntoPreview(curBody, in postOrbit, bestUT, travelSec);

            Preview.Valid = true;
            Preview.ReplaceNodeIndex = replaceNodeIndex;
            Preview.NodeCount = 1;
            Preview.Nodes[0] = new PreviewNodeSpec
            {
                UT = bestUT,
                DeltaV = OrbitMarshal.ToVector3d(bestDv),
                Label = "DEPART"
            };

            Preview.DepartureDv = math.length(bestDv);
            Preview.ArrivalDv = 0.0;
            if (objectiveCode == MissionObjectiveCode.Orbit && hitPrim && capCircDv > 1.0)
            {
                Preview.ArrivalDv = capCircDv;
                Preview.NodeCount = 2;
                Preview.Nodes[1] = new PreviewNodeSpec
                {
                    UT = arrUT,
                    DeltaV = new Vector3d(0.0, 0.0, -capCircDv),
                    Label = "CAPTURE"
                };
            }

            Preview.TotalDv = Preview.DepartureDv + Preview.ArrivalDv;
            Preview.TravelTimeSec = Math.Max(0.0, travelSec);
            Preview.HasEncounter = hitPrim;
            Preview.ArrivalPeA = hitPrim ? peA : optRes.AchievedPrimaryPeA;
            Preview.ArrivalIncDeg = hitPrim ? incDeg : optRes.AchievedPrimaryIncDeg;
            Preview.ArrivalSunPhaseDeg = sunDeg;
            Preview.HasReturnEncounter = hitSec;
            Preview.ReturnPeA = hitSec ? retPeA : optRes.AchievedSecondaryPeA;
            Preview.IsFastProfile = fastMode;
            Preview.TargetName = primaryBody.bodyName;
            ComputePreviewFuelMargin(v, solver, replaceNodeIndex);

            double ms = elapsed * 1000.0 / Stopwatch.Frequency;
            if (hitPrim)
            {
                Preview.Summary = $"{primaryBody.bodyName} Pe {Preview.ArrivalPeA * 0.001:F0} km · Total {Preview.TotalDv:F0} m/s ({ms:F1} ms)";
                StatusMessage = Preview.Summary;
            }
            else
            {
                Preview.Summary = $"{primaryBody.bodyName} closest {optRes.AchievedMissDistance * 0.001:F0} km ({ms:F1} ms)";
                StatusMessage = Preview.Summary;
            }
            Preview.Sequence++;

            return previewOnly || ApplyPreview();
        }

        public bool ApplyPreview()
        {
            if (!Preview.Valid || Preview.NodeCount <= 0)
                return false;

            PatchedConicSolver solver = GetActiveSolver(out Vessel v);
            if (solver == null)
                return false;

            FlushPendingGizmoUndo(v, solver);
            undoHistory.RecordBeforeEdit(v, solver, SelectedNodeIndex);

            int rep = Preview.ReplaceNodeIndex;
            if (rep == -2)
            {
                while (solver.maneuverNodes.Count > 0)
                    solver.maneuverNodes[solver.maneuverNodes.Count - 1].RemoveSelf();
            }
            else if (rep >= 0 && rep < solver.maneuverNodes.Count)
            {
                solver.maneuverNodes[rep].RemoveSelf();
            }

            double now = Planetarium.GetUniversalTime();
            ManeuverNode firstAdded = null;
            for (int i = 0; i < Preview.NodeCount; i++)
            {
                PreviewNodeSpec spec = Preview.Nodes[i];
                double ut = Math.Max(now + 5.0, spec.UT);
                ManeuverNode added = solver.AddManeuverNode(ut);
                added.DeltaV = spec.DeltaV;
                if (firstAdded == null)
                    firstAdded = added;
                // Refresh flight plan between chained nodes so every subsequent node attaches to the updated patch
                if (i < Preview.NodeCount - 1)
                    solver.UpdateFlightPlan();
            }
            solver.UpdateFlightPlan();

            SelectedNodeIndex = firstAdded != null ? Math.Max(0, solver.maneuverNodes.IndexOf(firstAdded)) : 0;
            ActiveGhostNodeIndex = SelectedNodeIndex;
            string appliedMsg = string.IsNullOrEmpty(Preview.Summary) ? "Route applied." : ("Applied: " + Preview.Summary);
            Preview.Clear();
            SyncStockGizmoBaseline(v, solver);
            InvalidateCaches();
            StatusMessage = appliedMsg;
            return true;
        }

        public void CancelPreview()
        {
            if (Preview.Valid)
            {
                Preview.Clear();
                StatusMessage = "Preview cancelled.";
            }
        }

        // ==================== LEGACY / DIRECT AUTO-TUNE, SCAN & LAMBERT ====================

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
            if (primaryTarget == null)
            {
                StatusMessage = "Select a target body first.";
                return false;
            }

            // Auto-Seed from 0 nodes!
            if (node == null)
            {
                int obj = goalMode == OptimizeGoalCode.FreeReturn
                    ? MissionObjectiveCode.FreeReturn
                    : (goalMode == OptimizeGoalCode.GravityAssistChain ? MissionObjectiveCode.GravityAssist : MissionObjectiveCode.Flyby);
                return FindMissionRoute(obj, fastMode: false, targetPeAltMeters, targetIncDeg, optimizeInc, returnPeAltMeters, secondaryTarget, previewOnly: false, replaceNodeIndex: -1);
            }

            if (node.patch == null || node.patch.referenceBody == null)
                return false;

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
                secIdx = startIdx;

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
            FlushPendingGizmoUndo(v, solver);
            undoHistory.RecordBeforeEdit(v, solver, SelectedNodeIndex);
            node.OnGizmoUpdated(OrbitMarshal.ToVector3d(res.BestDeltaV), res.BestUT);
            SyncStockGizmoBaseline(v, solver);
            InvalidateCaches();

            if (res.HitPrimaryEncounter != 0)
            {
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

            StatusMessage = $"Closest approach reduced to {res.AchievedMissDistance * 0.001:F0} km ({ms:F1} ms).";
            return false;
        }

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
                StatusMessage = "Set a target orbiting " + (scanOrbit.referenceBody?.bodyName ?? "current body") + ".";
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

        public bool ComputeAndApplyLambert(double departureOffsetSec, double tofSec, int numRevs, bool applyToNode, bool recordUndo)
        {
            PatchedConicSolver solver = GetActiveSolver(out Vessel v);
            if (!BuildLambertRequest(v, departureOffsetSec, tofSec, numRevs, out LambertNodeRequest req, out _, out _, out string failReason))
            {
                StatusMessage = failReason;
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
                    {
                        FlushPendingGizmoUndo(v, solver);
                        undoHistory.RecordBeforeEdit(v, solver, SelectedNodeIndex);
                    }
                    node.OnGizmoUpdated(dv, res.BurnUT);
                    SyncStockGizmoBaseline(v, solver);
                    InvalidateCaches();
                }
            }
            return true;
        }

        public void CreateArrivalMatchNode()
        {
            if (!HasLambertResult)
                return;
            ManeuverNode node = GetSelectedNode(out _, out _);
            if (node == null || node.nextPatch == null)
                return;

            double arrUT = LastLambertResult.ArrivalUT;
            ConicOrbitData post = OrbitMarshal.PackOrbit(node.nextPatch);
            ConicMath.GetOrbitFramePosVelAtUT(in post, arrUT, out double3 rArr, out double3 vArr);
            double3 nodeDv = ConicMath.OrbitFrameDvToNodeDv(rArr, vArr, LastLambertResult.ArrivalDeltaV);
            CreateNodeAt(arrUT, OrbitMarshal.ToVector3d(nodeDv));
            StatusMessage = $"Created arrival capture/match node ({LastLambertResult.ArrivalDvMag:F1} m/s).";
        }

        // ==================== PHASE 5: BURN STRATEGY COMPARISON, COMPENSATE, PE-KICKS & TRIM ====================

        public bool EvaluateBurnStrategies(int nodeIndex, int desiredKickCount, out BurnStrategyComparison comp)
        {
            comp = default;
            ManeuverNode node = GetNodeAt(nodeIndex, out Vessel v, out PatchedConicSolver solver, out int idx);
            if (node == null || v == null || node.patch == null || node.patch.referenceBody == null)
            {
                StatusMessage = "Select a maneuver node first.";
                return false;
            }

            if (!EvaluateFiniteBurnForNode(idx, updateGhostOverlay: false, out FiniteBurnSnapshot fbSnap))
            {
                StatusMessage = "No active propulsion stages detected.";
                return false;
            }

            BurnStageSpec* stages = stackalloc BurnStageSpec[16];
            int stCount = OrbitMarshal.PackVesselBurnStagesForNode(v, solver, idx, stages, 16, out _);
            if (stCount <= 0)
                return false;

            comp.Valid = true;
            comp.NodeIndex = idx;
            comp.SingleBurnSec = fbSnap.Result.TotalBurnTime;
            comp.SingleGravLossDv = fbSnap.Result.GravityLossDv;
            comp.SingleDv = fbSnap.RequestedDv;
            comp.SinglePeAlt = fbSnap.Result.PostBurnPeA;
            comp.SingleApAlt = fbSnap.Result.PostBurnApA;
            comp.SingleFuelOk = fbSnap.Result.FuelSufficient != 0;
            comp.SingleImpactWarn = fbSnap.Result.ImpactWarning != 0;

            CelestialBody body = node.patch.referenceBody;
            ConicOrbitData preOrbit = OrbitMarshal.PackOrbit(node.patch);

            // Strategy 1: Compensated Single Burn
            FiniteBurnRequest fbReq = new FiniteBurnRequest
            {
                PreBurnOrbit = preOrbit,
                NodeUT = node.UT,
                NodeDeltaV = OrbitMarshal.ToDouble3(node.DeltaV),
                BodyRadius = body.Radius,
                BodyAtmosphereDepth = body.atmosphere ? body.atmosphereDepth : 0.0,
                BodyMu = body.gravParameter,
                BodySoi = body.sphereOfInfluence,
                SteeringMode = settings.FiniteBurnSteeringMode,
                Rk4Steps = 96
            };
            FiniteBurnBurst.CompensateFiniteBurn(in fbReq, stages, stCount, out FiniteBurnCompensateResult cRes);
            comp.CompValid = cRes.TotalBurnTime > 0.0 && math.all(math.isfinite(cRes.CompensatedDeltaV));
            comp.CompBurnSec = cRes.TotalBurnTime;
            comp.CompGravLossDv = cRes.GravityLossDv;
            comp.CompTotalDv = math.length(cRes.CompensatedDeltaV);
            comp.CompExtraDv = Math.Max(0.0, comp.CompTotalDv - comp.SingleDv);
            comp.CompErrDeg = cRes.ResidualAngleDeg;
            comp.CompUT = cRes.CompensatedUT;
            comp.CompDeltaV = OrbitMarshal.ToVector3d(cRes.CompensatedDeltaV);

            // Strategy 2: Window-Locked Periapsis Kicks
            if (node.patch.eccentricity < 1.0 && node.DeltaV.z > 15.0)
            {
                PeKickRequest pkReq = new PeKickRequest
                {
                    PreBurnOrbit = preOrbit,
                    EjectionUT = node.UT,
                    EjectionDeltaV = OrbitMarshal.ToDouble3(node.DeltaV),
                    NowUT = Planetarium.GetUniversalTime(),
                    MaxBurnSecPerKick = settings.MaxKickBurnSeconds,
                    DesiredKickCount = desiredKickCount
                };
                PeKickNodeResult* kicks = stackalloc PeKickNodeResult[6];
                int kCount = FiniteBurnBurst.SplitPeriapsisKicks(in pkReq, stages, stCount, kicks, 6);
                if (kCount >= 2)
                {
                    comp.KicksValid = true;
                    comp.KickCount = kCount;
                    double maxB = 0.0;
                    double sumDv = 0.0;
                    for (int i = 0; i < kCount; i++)
                    {
                        comp.SetKick(i, in kicks[i]);
                        if (kicks[i].BurnDurationSec > maxB)
                            maxB = kicks[i].BurnDurationSec;
                        sumDv += math.length(kicks[i].DeltaV);
                    }
                    comp.KickMaxBurnSec = maxB;
                    comp.KickTotalDv = sumDv;
                    comp.KickExtraTimeSec = Math.Max(0.0, kicks[kCount - 1].UT - kicks[0].UT);
                    // Gravity loss scales approximately with (burnDuration)^2 -> splitting by K reduces loss by ~K^2
                    comp.KickGravLossEst = comp.SingleGravLossDv / Math.Max(1.0, (double)(kCount * kCount));
                }
            }

            LastBurnComparison = comp;
            return true;
        }

        public bool PreviewBurnStrategy(int nodeIndex, int strategyIdx)
        {
            if (strategyIdx == 0)
            {
                CancelPreview();
                return true;
            }

            if (!LastBurnComparison.Valid || LastBurnComparison.NodeIndex != nodeIndex)
                EvaluateBurnStrategies(nodeIndex, 0, out _);

            if (!LastBurnComparison.Valid)
                return false;

            ManeuverNode node = GetNodeAt(nodeIndex, out Vessel v, out PatchedConicSolver solver, out int idx);
            if (node == null || v == null || node.patch == null || node.patch.referenceBody == null)
                return false;

            CelestialBody body = node.patch.referenceBody;
            ConicOrbitData preOrbit = OrbitMarshal.PackOrbit(node.patch);

            if (strategyIdx == 1 && LastBurnComparison.CompValid)
            {
                BurnStageSpec* stages = stackalloc BurnStageSpec[16];
                int stCount = OrbitMarshal.PackVesselBurnStagesForNode(v, solver, idx, stages, 16, out _);
                FiniteBurnRequest req = new FiniteBurnRequest
                {
                    PreBurnOrbit = preOrbit,
                    NodeUT = LastBurnComparison.CompUT,
                    NodeDeltaV = OrbitMarshal.ToDouble3(LastBurnComparison.CompDeltaV),
                    BodyRadius = body.Radius,
                    BodyAtmosphereDepth = body.atmosphere ? body.atmosphereDepth : 0.0,
                    BodyMu = body.gravParameter,
                    BodySoi = body.sphereOfInfluence,
                    SteeringMode = settings.FiniteBurnSteeringMode,
                    Rk4Steps = 96,
                    MaxArcPoints = Preview.BurnArcPoints.Length,
                    MaxPostOrbitPoints = Preview.OrbitPoints.Length
                };

                FiniteBurnResult fb;
                fixed (double3* arcPtr = Preview.BurnArcPoints)
                fixed (double3* postPtr = Preview.OrbitPoints)
                {
                    FiniteBurnBurst.SimulateFiniteBurn(in req, stages, stCount, arcPtr, postPtr, out fb);
                }

                Preview.Valid = true;
                Preview.ReplaceNodeIndex = idx;
                Preview.Body = body;
                Preview.BurnArcPointCount = fb.ArcPointCount;
                Preview.OrbitPointCount = fb.PostOrbitPointCount;
                Preview.NodeCount = 1;
                Preview.Nodes[0] = new PreviewNodeSpec
                {
                    UT = LastBurnComparison.CompUT,
                    DeltaV = LastBurnComparison.CompDeltaV,
                    Label = "COMPENSATED"
                };
                Preview.DepartureDv = LastBurnComparison.CompTotalDv;
                Preview.ArrivalDv = 0.0;
                Preview.TotalDv = LastBurnComparison.CompTotalDv;
                Preview.TravelTimeSec = LastBurnComparison.CompBurnSec;
                Preview.TargetName = body.bodyName;
                ComputePreviewFuelMargin(v, solver, idx);
                Preview.Summary = $"Compensated burn (+{LastBurnComparison.CompExtraDv:F1} m/s, err {LastBurnComparison.CompErrDeg:F2}°)";
                Preview.Sequence++;
                return true;
            }

            if (strategyIdx == 2 && LastBurnComparison.KicksValid && LastBurnComparison.KickCount >= 2)
            {
                int kCount = LastBurnComparison.KickCount;
                Preview.Valid = true;
                Preview.ReplaceNodeIndex = idx;
                Preview.NodeCount = kCount;

                ConicOrbitData simOrb = preOrbit;
                for (int i = 0; i < kCount; i++)
                {
                    PeKickNodeResult k = LastBurnComparison.GetKick(i);
                    Preview.Nodes[i] = new PreviewNodeSpec
                    {
                        UT = k.UT,
                        DeltaV = OrbitMarshal.ToVector3d(k.DeltaV),
                        Label = $"KICK {i + 1}/{kCount}"
                    };
                    ConicMath.ApplyManeuverDeltaV(in simOrb, k.UT, k.DeltaV, out simOrb);
                }

                PeKickNodeResult finalK = LastBurnComparison.GetKick(kCount - 1);
                SampleOrbitIntoPreview(body, in simOrb, finalK.UT, 0.0);
                Preview.DepartureDv = LastBurnComparison.KickTotalDv;
                Preview.ArrivalDv = 0.0;
                Preview.TotalDv = LastBurnComparison.KickTotalDv;
                Preview.TravelTimeSec = LastBurnComparison.KickExtraTimeSec;
                Preview.TargetName = body.bodyName;
                ComputePreviewFuelMargin(v, solver, idx);
                Preview.Summary = $"{kCount} Periapsis Kicks (max {LastBurnComparison.KickMaxBurnSec:F0}s/kick, GL ~{LastBurnComparison.KickGravLossEst:F1} m/s)";
                Preview.Sequence++;
                return true;
            }

            return false;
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
            int stCount = OrbitMarshal.PackVesselBurnStagesForNode(v, solver, SelectedNodeIndex, stages, 16, out _);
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
                BodyAtmosphereDepth = body.atmosphere ? body.atmosphereDepth : 0.0,
                BodyMu = body.gravParameter,
                BodySoi = body.sphereOfInfluence,
                SteeringMode = settings.FiniteBurnSteeringMode,
                Rk4Steps = 96
            };

            long t0 = Stopwatch.GetTimestamp();
            FiniteBurnBurst.CompensateFiniteBurn(in req, stages, stCount, out FiniteBurnCompensateResult comp);
            double ms = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;

            FlushPendingGizmoUndo(v, solver);
            undoHistory.RecordBeforeEdit(v, solver, SelectedNodeIndex);
            node.OnGizmoUpdated(OrbitMarshal.ToVector3d(comp.CompensatedDeltaV), comp.CompensatedUT);
            SyncStockGizmoBaseline(v, solver);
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
            int stCount = OrbitMarshal.PackVesselBurnStagesForNode(v, solver, SelectedNodeIndex, stages, 16, out _);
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

            FlushPendingGizmoUndo(v, solver);
            undoHistory.RecordBeforeEdit(v, solver, SelectedNodeIndex);

            node.RemoveSelf();
            for (int i = 0; i < kCount; i++)
            {
                ManeuverNode added = solver.AddManeuverNode(kicks[i].UT);
                added.DeltaV = OrbitMarshal.ToVector3d(kicks[i].DeltaV);
                if (i < kCount - 1)
                    solver.UpdateFlightPlan();
            }
            solver.UpdateFlightPlan();
            SelectedNodeIndex = 0;
            ActiveGhostNodeIndex = 0;
            SyncStockGizmoBaseline(v, solver);
            InvalidateCaches();

            StatusMessage = $"Split into {kCount} window-locked periapsis kicks (first kick burn={kicks[0].BurnDurationSec:F0}s).";
            return true;
        }

        /// <summary>
        /// Creates (or previews) a mid-course post-burn trim node at <c>now + delaySec</c>
        /// optimized toward the current target body (or active encounter body).
        /// </summary>
        public bool CreatePostBurnTrimNode(double delaySec, double targetPeAltMeters, double targetIncDeg, bool lockInc, bool previewOnly)
        {
            PatchedConicSolver solver = GetActiveSolver(out Vessel v);
            if (solver == null || v == null || v.orbit == null || v.orbit.referenceBody == null)
            {
                StatusMessage = "No active orbit for trim.";
                return false;
            }

            CelestialBody targetBody = GetTargetBodyOrDefaultChild(v);
            if (targetBody == null)
            {
                StatusMessage = "Set a target body to compute a trim correction.";
                return false;
            }

            if (!conicsBridge.BodyCache.TryGetBodyHierarchy(
                    out BodyHierarchyNode* bodies,
                    out int bodyCount,
                    out int* childIndices,
                    out int childCount))
                return false;

            int startIdx = conicsBridge.BodyCache.GetHierarchyIndex(v.orbit.referenceBody);
            int primIdx = conicsBridge.BodyCache.GetHierarchyIndex(targetBody);
            if (startIdx < 0 || primIdx < 0)
                return false;

            double trimUT = Planetarium.GetUniversalTime() + Math.Max(60.0, delaySec);
            ConicOrbitData preOrbit = OrbitMarshal.PackOrbit(v.orbit);

            ManeuverOptimizeRequest req = new ManeuverOptimizeRequest
            {
                PreBurnOrbit = preOrbit,
                InitialUT = trimUT,
                InitialDeltaV = new double3(0.0, 0.0, 0.5),
                StartBodyIdx = startIdx,
                PrimaryTargetBodyIdx = primIdx,
                SecondaryTargetBodyIdx = -1,
                GoalMode = OptimizeGoalCode.FineTuneEncounter,
                MaxPatches = 4,
                MaxIterations = 200,
                TargetPeAltitude = targetPeAltMeters,
                TargetInclinationDeg = targetIncDeg,
                MinUT = trimUT - 30.0,
                MaxUT = trimUT + 600.0,
                DvPenaltyWeight = 0.25,
                OptimizeUT = 0,
                OptimizeInclination = lockInc ? (byte)1 : (byte)0,
                UseBspSoi = conicsBridge.EffectiveUseBspSoi ? (byte)1 : (byte)0
            };

            byte* scratch = conicsBridge.BodyCache.GetTargetingScratchPtr();
            ManeuverOptimizerBurst.OptimizeManeuver(in req, bodies, bodyCount, childIndices, childCount, scratch, out ManeuverOptimizeResult res);

            ConicMath.ApplyManeuverDeltaV(in preOrbit, res.BestUT, res.BestDeltaV, out ConicOrbitData postOrbit);
            SampleOrbitIntoPreview(v.orbit.referenceBody, in postOrbit, res.BestUT, 0.0);

            Preview.Valid = true;
            Preview.ReplaceNodeIndex = -1;
            Preview.NodeCount = 1;
            Preview.Nodes[0] = new PreviewNodeSpec
            {
                UT = res.BestUT,
                DeltaV = OrbitMarshal.ToVector3d(res.BestDeltaV),
                Label = "TRIM"
            };
            Preview.DepartureDv = math.length(res.BestDeltaV);
            Preview.ArrivalDv = 0.0;
            Preview.TotalDv = Preview.DepartureDv;
            Preview.HasEncounter = res.HitPrimaryEncounter != 0;
            Preview.ArrivalPeA = res.AchievedPrimaryPeA;
            Preview.ArrivalIncDeg = res.AchievedPrimaryIncDeg;
            Preview.TargetName = targetBody.bodyName;
            ComputePreviewFuelMargin(v, solver, -1);
            Preview.Summary = res.HitPrimaryEncounter != 0
                ? $"Trim {Preview.TotalDv:F1} m/s -> {targetBody.bodyName} Pe {res.AchievedPrimaryPeA * 0.001:F1} km"
                : $"Trim {Preview.TotalDv:F1} m/s (closest {res.AchievedMissDistance * 0.001:F0} km)";
            Preview.Sequence++;
            StatusMessage = Preview.Summary;

            return previewOnly || ApplyPreview();
        }

        // ==================== HELPERS ====================

        public void InvalidateCaches()
        {
            arrSlot0.Valid = false;
            arrSlotOther.Valid = false;
            fbSlot0.Valid = false;
            fbSlotOther.Valid = false;
            ghostOwnerNodeIdx = -1;
            LastBurnComparison.Valid = false;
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
