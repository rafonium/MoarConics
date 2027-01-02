using System;
using System.Collections.Generic;

namespace MoarConics
{
    /// <summary>
    /// Lightweight 20-step Undo/Redo snapshot history for the active vessel's maneuver nodes.
    /// Captures full multi-node lists so Auto-Tune, Lambert, Finite-Burn Compensate, and
    /// Auto Periapsis-Kick Splitter can all be undone/redone cleanly in 1 click.
    /// </summary>
    internal sealed class ManeuverUndoHistory
    {
        private const int MaxDepth = 20;

        public struct NodeRecord
        {
            public double UT;
            public Vector3d DeltaV;
        }

        private sealed class Snapshot
        {
            public NodeRecord[] Nodes;
            public int SelectedIndex;
        }

        private readonly List<Snapshot> undoStack = new List<Snapshot>(MaxDepth);
        private readonly List<Snapshot> redoStack = new List<Snapshot>(MaxDepth);
        private Guid trackedVesselId;

        public bool CanUndo => undoStack.Count > 0;
        public bool CanRedo => redoStack.Count > 0;
        public int UndoCount => undoStack.Count;
        public int RedoCount => redoStack.Count;

        public void EnsureVessel(Vessel v)
        {
            Guid id = v != null ? v.id : Guid.Empty;
            if (id != trackedVesselId)
            {
                trackedVesselId = id;
                undoStack.Clear();
                redoStack.Clear();
            }
        }

        public void RecordBeforeEdit(Vessel v, PatchedConicSolver solver, int selectedIndex)
        {
            EnsureVessel(v);
            if (solver == null)
                return;

            Snapshot snap = Capture(solver, selectedIndex);
            PushUndo(snap);
        }

        public void RecordExplicitSnapshot(Vessel v, NodeRecord[] records, int count, int selectedIndex)
        {
            EnsureVessel(v);
            if (records == null || count < 0)
                return;

            NodeRecord[] copy = new NodeRecord[count];
            for (int i = 0; i < count; i++)
                copy[i] = records[i];

            PushUndo(new Snapshot { Nodes = copy, SelectedIndex = selectedIndex });
        }

        private void PushUndo(Snapshot snap)
        {
            if (undoStack.Count >= MaxDepth)
                undoStack.RemoveAt(0);
            undoStack.Add(snap);
            redoStack.Clear();
        }

        public bool TryUndo(Vessel v, PatchedConicSolver solver, ref int selectedIndex)
        {
            EnsureVessel(v);
            if (solver == null || undoStack.Count == 0)
                return false;

            Snapshot cur = Capture(solver, selectedIndex);
            if (redoStack.Count >= MaxDepth)
                redoStack.RemoveAt(0);
            redoStack.Add(cur);

            Snapshot prev = undoStack[undoStack.Count - 1];
            undoStack.RemoveAt(undoStack.Count - 1);
            ApplySnapshot(solver, prev, ref selectedIndex);
            return true;
        }

        public bool TryRedo(Vessel v, PatchedConicSolver solver, ref int selectedIndex)
        {
            EnsureVessel(v);
            if (solver == null || redoStack.Count == 0)
                return false;

            Snapshot cur = Capture(solver, selectedIndex);
            if (undoStack.Count >= MaxDepth)
                undoStack.RemoveAt(0);
            undoStack.Add(cur);

            Snapshot next = redoStack[redoStack.Count - 1];
            redoStack.RemoveAt(redoStack.Count - 1);
            ApplySnapshot(solver, next, ref selectedIndex);
            return true;
        }

        public void Clear()
        {
            undoStack.Clear();
            redoStack.Clear();
        }

        private static Snapshot Capture(PatchedConicSolver solver, int selectedIndex)
        {
            int n = solver.maneuverNodes != null ? solver.maneuverNodes.Count : 0;
            NodeRecord[] recs = new NodeRecord[n];
            for (int i = 0; i < n; i++)
            {
                ManeuverNode node = solver.maneuverNodes[i];
                recs[i] = new NodeRecord { UT = node.UT, DeltaV = node.DeltaV };
            }
            return new Snapshot { Nodes = recs, SelectedIndex = selectedIndex };
        }

        private static void ApplySnapshot(PatchedConicSolver solver, Snapshot snap, ref int selectedIndex)
        {
            if (solver.maneuverNodes == null)
                return;

            // Remove existing nodes cleanly
            while (solver.maneuverNodes.Count > 0)
                solver.maneuverNodes[solver.maneuverNodes.Count - 1].RemoveSelf();

            for (int i = 0; i < snap.Nodes.Length; i++)
            {
                ManeuverNode added = solver.AddManeuverNode(snap.Nodes[i].UT);
                added.DeltaV = snap.Nodes[i].DeltaV;
            }

            solver.UpdateFlightPlan();
            selectedIndex = snap.Nodes.Length > 0
                ? Math.Max(0, Math.Min(snap.SelectedIndex, snap.Nodes.Length - 1))
                : 0;
        }
    }
}
