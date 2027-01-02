using System;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using MoarConics.Burst;
using Unity.Mathematics;
using Debug = UnityEngine.Debug;

namespace MoarConics
{
    /// <summary>
    /// Optional Harmony patches for <c>Orbit.NextCloseApproachTime</c> and soft-detected
    /// <c>MechJeb2</c> (<c>MuMech.TransferCalculator.StartThreads</c> Porkchop batch acceleration).
    /// Zero hard compile-time reference to <c>MechJeb2.dll</c> or <c>MechJebLib.dll</c>.
    /// </summary>
    internal sealed class HarmonyOptionalBridge : IDisposable
    {
        private const string HarmonyId = "rafonium.MoarConics";
        private static MoarConicsSettings activeSettings;

        // Cached reflection members for MuMech.TransferCalculator (resolved only when MechJeb2 is loaded).
        private static FieldInfo fPendingJobs;
        private static FieldInfo fOrigin;
        private static FieldInfo fDestination;
        private static FieldInfo fNextDateIndex;
        private static FieldInfo fDateSamples;
        private static FieldInfo fMinDepartureTime;
        private static FieldInfo fMaxDepartureTime;
        private static FieldInfo fMinTransferTime;
        private static FieldInfo fMaxTransferTime;
        private static FieldInfo fMaxDurationSamples;
        private static FieldInfo fComputed;
        private static FieldInfo fIncludeCaptureBurn;
        private static FieldInfo fBestDate;
        private static FieldInfo fBestDuration;
        private static FieldInfo fArrivalDate;
        private static FieldInfo fStop;

        // Cached reflection members for MuMech.MechJebModuleNodeExecutor (ignition UT sync)
        private static FieldInfo fNeIsPrincipia;
        private static PropertyInfo pNeVessel;

        private Harmony harmony;
        public bool NextCloseApproachPatched { get; private set; }
        public bool MechJebPorkchopPatched { get; private set; }
        public bool MechJebIgnitionPatched { get; private set; }
        public bool OrbitSuppressionPatched => OrbitSuppressionPatches.PatchesInstalled;

        public void Install(MoarConicsSettings settings)
        {
            activeSettings = settings;
            try
            {
                harmony = new Harmony(HarmonyId);
                PatchNextCloseApproachTime();
                PatchMechJebTransferCalculator();
                PatchMechJebNodeExecutor();
                OrbitSuppressionPatches.Install(harmony, settings);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[MoarConics] Optional Harmony bridge skipped: " + ex.Message);
            }
        }

        private void PatchNextCloseApproachTime()
        {
            try
            {
                MethodInfo target = typeof(Orbit).GetMethod(
                    "NextCloseApproachTime",
                    BindingFlags.Public | BindingFlags.Static,
                    null,
                    new[] { typeof(Orbit), typeof(Orbit), typeof(double) },
                    null);

                if (target == null)
                    return;

                MethodInfo prefix = typeof(HarmonyOptionalBridge).GetMethod(
                    nameof(NextCloseApproachTime_Prefix),
                    BindingFlags.NonPublic | BindingFlags.Static);

                harmony.Patch(target, prefix: new HarmonyMethod(prefix));
                NextCloseApproachPatched = true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[MoarConics] Could not patch Orbit.NextCloseApproachTime: " + ex.Message);
            }
        }

        private void PatchMechJebTransferCalculator()
        {
            try
            {
                Type tcType = null;
                foreach (AssemblyLoader.LoadedAssembly loaded in AssemblyLoader.loadedAssemblies)
                {
                    if (loaded?.assembly == null)
                        continue;
                    if (string.Equals(loaded.assembly.GetName().Name, "MechJeb2", StringComparison.OrdinalIgnoreCase))
                    {
                        tcType = loaded.assembly.GetType("MuMech.TransferCalculator", throwOnError: false);
                        break;
                    }
                }

                if (tcType == null)
                    return;

                const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                fPendingJobs = tcType.GetField("_pendingJobs", flags);
                fOrigin = tcType.GetField("_origin", flags);
                fDestination = tcType.GetField("_destination", flags);
                fNextDateIndex = tcType.GetField("NextDateIndex", flags);
                fDateSamples = tcType.GetField("DateSamples", flags);
                fMinDepartureTime = tcType.GetField("MinDepartureTime", flags);
                fMaxDepartureTime = tcType.GetField("MaxDepartureTime", flags);
                fMinTransferTime = tcType.GetField("MinTransferTime", flags);
                fMaxTransferTime = tcType.GetField("MaxTransferTime", flags);
                fMaxDurationSamples = tcType.GetField("MaxDurationSamples", flags);
                fComputed = tcType.GetField("Computed", flags);
                fIncludeCaptureBurn = tcType.GetField("_includeCaptureBurn", flags);
                fBestDate = tcType.GetField("BestDate", flags);
                fBestDuration = tcType.GetField("BestDuration", flags);
                fArrivalDate = tcType.GetField("ArrivalDate", flags);
                fStop = tcType.GetField("Stop", flags);

                if (fPendingJobs == null || fOrigin == null || fDestination == null || fNextDateIndex == null ||
                    fDateSamples == null || fMinDepartureTime == null || fMaxDepartureTime == null ||
                    fMinTransferTime == null || fMaxTransferTime == null || fMaxDurationSamples == null ||
                    fComputed == null || fIncludeCaptureBurn == null || fBestDate == null ||
                    fBestDuration == null || fArrivalDate == null || fStop == null)
                {
                    Debug.LogWarning("[MoarConics] MechJeb2 detected, but TransferCalculator layout changed; skipping Porkchop Burst hook.");
                    return;
                }

                MethodInfo startThreads = tcType.GetMethod("StartThreads", flags);
                if (startThreads == null)
                    return;

                MethodInfo prefix = typeof(HarmonyOptionalBridge).GetMethod(
                    nameof(TransferCalculator_StartThreads_Prefix),
                    BindingFlags.NonPublic | BindingFlags.Static);

                harmony.Patch(startThreads, prefix: new HarmonyMethod(prefix));
                MechJebPorkchopPatched = true;
                Debug.Log("[MoarConics] Soft-hooked MechJeb2 TransferCalculator (Burst AVX2 Gooding + SingleImpulse Porkchop).");
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[MoarConics] Could not soft-hook MechJeb2 TransferCalculator: " + ex.Message);
            }
        }

        private void PatchMechJebNodeExecutor()
        {
            try
            {
                Type neType = null;
                foreach (AssemblyLoader.LoadedAssembly loaded in AssemblyLoader.loadedAssemblies)
                {
                    if (loaded?.assembly == null)
                        continue;
                    if (string.Equals(loaded.assembly.GetName().Name, "MechJeb2", StringComparison.OrdinalIgnoreCase))
                    {
                        neType = loaded.assembly.GetType("MuMech.MechJebModuleNodeExecutor", throwOnError: false);
                        break;
                    }
                }

                if (neType == null)
                    return;

                const BindingFlags flags = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                MethodInfo calcIgn = neType.GetMethod("CalculateIgnitionUT", flags, null, Type.EmptyTypes, null);
                if (calcIgn == null)
                    return;

                fNeIsPrincipia = neType.GetField("_isLoadedPrincipia", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                pNeVessel = neType.GetProperty("Vessel", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

                MethodInfo postfix = typeof(HarmonyOptionalBridge).GetMethod(
                    nameof(NodeExecutor_CalculateIgnitionUT_Postfix),
                    BindingFlags.NonPublic | BindingFlags.Static);

                harmony.Patch(calcIgn, postfix: new HarmonyMethod(postfix));
                MechJebIgnitionPatched = true;
                Debug.Log("[MoarConics] Soft-hooked MechJeb2 NodeExecutor (RK4 mass-weighted ignition UT sync).");
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[MoarConics] Could not soft-hook MechJeb2 NodeExecutor: " + ex.Message);
            }
        }

        private static void NodeExecutor_CalculateIgnitionUT_Postfix(object __instance, ref double __result)
        {
            MoarConicsSettings cfg = activeSettings;
            if (cfg == null || !cfg.Enabled || !cfg.SyncMechJebIgnitionTiming || __instance == null)
                return;

            try
            {
                if (fNeIsPrincipia != null && (bool)fNeIsPrincipia.GetValue(null))
                    return;

                Vessel v = pNeVessel != null ? pNeVessel.GetValue(__instance, null) as Vessel : FlightGlobals.ActiveVessel;
                if (v == null || v != FlightGlobals.ActiveVessel || v.patchedConicSolver == null || v.patchedConicSolver.maneuverNodes.Count == 0)
                    return;

                ManeuverNodeTools tools = MoarConicsAddon.Instance?.Tools;
                if (tools == null)
                    return;

                if (!tools.EvaluateFiniteBurnForNode(0, updateGhostOverlay: false, out FiniteBurnSnapshot snap))
                    return;

                double preLead = snap.Result.PreBurnTime;
                if (double.IsNaN(preLead) || double.IsInfinity(preLead) || preLead <= 0.05)
                    return;

                ManeuverNode node0 = v.patchedConicSolver.maneuverNodes[0];
                if (node0 == null)
                    return;

                double moarIgnUt = node0.UT - preLead;
                if (double.IsNaN(moarIgnUt) || double.IsInfinity(moarIgnUt))
                    return;

                // Preserve engine spool-up / throttle-limit lead if MechJeb already computed an earlier ignition within 10s,
                // otherwise align cleanly to MoarConics exact Tsiolkovsky mass-weighted BurnStartUT.
                if (double.IsNaN(__result) || double.IsInfinity(__result) || __result <= 0.0)
                {
                    __result = moarIgnUt;
                }
                else if (__result < moarIgnUt && (moarIgnUt - __result) <= 10.0)
                {
                    return;
                }
                else
                {
                    double diff = Math.Abs(moarIgnUt - __result);
                    // Only override when physically plausible (e.g. MJ2 had 0-burn or mass-averaging drift)
                    if (diff > 0.15 && diff < Math.Max(600.0, snap.Result.TotalBurnTime * 2.0))
                        __result = moarIgnUt;
                }
            }
            catch
            {
                // Never disrupt MechJeb node execution
            }
        }

        private static bool NextCloseApproachTime_Prefix(Orbit p, Orbit s, double UT, ref double __result)
        {
            MoarConicsSettings cfg = activeSettings;
            if (cfg == null || !cfg.Enabled || !cfg.EnableNextCloseApproach ||
                p == null || s == null || p.referenceBody == null || s.referenceBody == null)
            {
                return true;
            }

            long ts = MoarConicsStats.CollectDetailedTimings ? Stopwatch.GetTimestamp() : 0;
            ConicOrbitData dp = OrbitMarshal.PackOrbit(p);
            ConicOrbitData ds = OrbitMarshal.PackOrbit(s);
            bool sameBody = ReferenceEquals(p.referenceBody, s.referenceBody);
            CelestialFrameData zup = sameBody ? default : OrbitMarshal.PackZup();
            double3 delta = sameBody ? double3.zero : OrbitMarshal.ToDouble3(p.referenceBody.position - s.referenceBody.position);

            __result = OrbitSolverBurstKernels.NextCloseApproachTime(in dp, in ds, in zup, delta, sameBody, UT);
            MoarConicsStats.RecordBurst(ref MoarConicsStats.NextCloseApproach, ts);
            return false;
        }

        private sealed class PorkchopBurstRun
        {
            public object Instance;
            public PorkchopGridParams Grid;
            public double[,] Computed;
            public bool IsAllGraph;
            public int PendingWorkers;
            public int NextDateIndex;
            public long StartTimestamp;
            public long RowsComputed;
            public long CellsComputed;

            public int DurationSamplesForDate(int dateIndex)
            {
                if (IsAllGraph)
                    return Grid.MaxDurationSamples;
                double t0 = Grid.MinDepartureTime + (double)dateIndex * (Grid.MaxDepartureTime - Grid.MinDepartureTime) / (double)Grid.DateSamples;
                int n = (int)((double)Grid.MaxDurationSamples * (Grid.MaxDepartureTime - t0) / Grid.MaxTransferTime);
                if (n < 0)
                    return 0;
                if (n > Grid.MaxDurationSamples)
                    return Grid.MaxDurationSamples;
                return n;
            }

            public unsafe void WorkerLoop(object _)
            {
                int maxDur = Grid.MaxDurationSamples;
                bool useStack = maxDur > 0 && maxDur <= 1024;
                double[] managedBuf = useStack ? null : new double[maxDur > 0 ? maxDur : 1];
                double* stackBuf = stackalloc double[useStack ? maxDur : 1];

                try
                {
                    while (true)
                    {
                        if ((bool)fStop.GetValue(Instance))
                            break;

                        int dateIdx = Interlocked.Decrement(ref NextDateIndex);
                        if (dateIdx < 0)
                            break;

                        // Keep MechJeb's Progress bar moving smoothly.
                        fNextDateIndex.SetValue(Instance, dateIdx);

                        int durCount = DurationSamplesForDate(dateIdx);
                        if (durCount <= 0)
                            continue;

                        if (managedBuf != null)
                        {
                            fixed (double* rowPtr = managedBuf)
                            {
                                MechJebBurstKernels.ComputePorkchopRow(in Grid, dateIdx, durCount, rowPtr);
                                CopyRowToComputed(dateIdx, durCount, rowPtr);
                            }
                        }
                        else
                        {
                            MechJebBurstKernels.ComputePorkchopRow(in Grid, dateIdx, durCount, stackBuf);
                            CopyRowToComputed(dateIdx, durCount, stackBuf);
                        }

                        Interlocked.Increment(ref RowsComputed);
                        Interlocked.Add(ref CellsComputed, durCount);
                    }
                }
                catch (Exception ex)
                {
                    Debug.LogError("[MoarConics] Burst Porkchop worker error: " + ex);
                }
                finally
                {
                    if (Interlocked.Decrement(ref PendingWorkers) == 0)
                        FinalizeGrid();
                }
            }

            private unsafe void CopyRowToComputed(int dateIdx, int durCount, double* srcRow)
            {
                fixed (double* dstRow = &Computed[dateIdx, 0])
                {
                    long bytes = (long)durCount * sizeof(double);
                    Buffer.MemoryCopy(srcRow, dstRow, bytes, bytes);
                }
            }

            private void FinalizeGrid()
            {
                int bestDate = 0;
                int bestDur = 0;
                double bestVal = double.PositiveInfinity;

                for (int i = 0; i < Grid.DateSamples; i++)
                {
                    int n = DurationSamplesForDate(i);
                    for (int j = 0; j < n; j++)
                    {
                        double val = Computed[i, j];
                        if (i == 0 && j == 0)
                        {
                            bestDate = 0;
                            bestDur = 0;
                            bestVal = val;
                        }
                        else if (bestVal > val)
                        {
                            bestDate = i;
                            bestDur = j;
                            bestVal = val;
                        }
                    }
                }

                double bestDep = Grid.MinDepartureTime + (double)bestDate * (Grid.MaxDepartureTime - Grid.MinDepartureTime) / (double)Grid.DateSamples;
                double bestTof = Grid.MinTransferTime + (double)bestDur * (Grid.MaxTransferTime - Grid.MinTransferTime) / (double)Grid.MaxDurationSamples;

                fBestDate.SetValue(Instance, bestDate);
                fBestDuration.SetValue(Instance, bestDur);
                fArrivalDate.SetValue(Instance, bestDep + bestTof);
                fNextDateIndex.SetValue(Instance, 0);
                fPendingJobs.SetValue(Instance, -1);

                long elapsed = Stopwatch.GetTimestamp() - StartTimestamp;
                Interlocked.Increment(ref MoarConicsStats.PorkchopGrids);
                Interlocked.Add(ref MoarConicsStats.PorkchopRows, RowsComputed);
                Interlocked.Add(ref MoarConicsStats.PorkchopCells, CellsComputed);
                Interlocked.Exchange(ref MoarConicsStats.LastPorkchopTicks, elapsed);
            }
        }

        private static bool TransferCalculator_StartThreads_Prefix(object __instance)
        {
            MoarConicsSettings cfg = activeSettings;
            if (cfg == null || !cfg.Enabled || !cfg.EnableMechJebBurst || __instance == null)
                return true;

            try
            {
                int pending = (int)fPendingJobs.GetValue(__instance);
                if (pending != 0)
                    return true;

                Orbit origin = fOrigin.GetValue(__instance) as Orbit;
                Orbit dest = fDestination.GetValue(__instance) as Orbit;
                double[,] computed = fComputed.GetValue(__instance) as double[,];

                if (origin == null || dest == null || computed == null ||
                    origin.referenceBody == null || origin.referenceBody.orbit == null ||
                    origin.referenceBody.referenceBody == null ||
                    origin.eccentricity >= 1.0)
                {
                    return true;
                }

                int dateSamples = (int)fDateSamples.GetValue(__instance);
                int maxDurSamples = (int)fMaxDurationSamples.GetValue(__instance);
                if (dateSamples <= 0 || maxDurSamples <= 0)
                    return true;

                // Ensure Burst function pointers are compiled on main thread before spawning worker threads.
                _ = MechJebBurstKernels.IsBurstActive;

                PorkchopGridParams grid = new PorkchopGridParams
                {
                    OriginParkingOrbit = OrbitMarshal.PackOrbit(origin),
                    OriginBodyOrbit = OrbitMarshal.PackOrbit(origin.referenceBody.orbit),
                    DestinationOrbit = OrbitMarshal.PackOrbit(dest),
                    Zup = OrbitMarshal.PackZup(),
                    ParentGravParameter = origin.referenceBody.referenceBody.gravParameter,
                    OriginBodyGravParameter = origin.referenceBody.gravParameter,
                    MinDepartureTime = (double)fMinDepartureTime.GetValue(__instance),
                    MaxDepartureTime = (double)fMaxDepartureTime.GetValue(__instance),
                    MinTransferTime = (double)fMinTransferTime.GetValue(__instance),
                    MaxTransferTime = (double)fMaxTransferTime.GetValue(__instance),
                    DateSamples = dateSamples,
                    MaxDurationSamples = maxDurSamples,
                    IncludeCaptureBurn = (bool)fIncludeCaptureBurn.GetValue(__instance) ? (byte)1 : (byte)0
                };

                int workers = Math.Max(1, Environment.ProcessorCount - 1);
                fPendingJobs.SetValue(__instance, workers);

                PorkchopBurstRun run = new PorkchopBurstRun
                {
                    Instance = __instance,
                    Grid = grid,
                    Computed = computed,
                    IsAllGraph = string.Equals(__instance.GetType().Name, "AllGraphTransferCalculator", StringComparison.Ordinal),
                    PendingWorkers = workers,
                    NextDateIndex = dateSamples,
                    StartTimestamp = Stopwatch.GetTimestamp()
                };

                for (int i = 0; i < workers; i++)
                    ThreadPool.QueueUserWorkItem(run.WorkerLoop);

                return false;
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[MoarConics] TransferCalculator Burst fallback: " + ex.Message);
                return true;
            }
        }

        public void Dispose()
        {
            OrbitSuppressionPatches.RestoreAllSuppressed();
            if (harmony != null)
            {
                harmony.UnpatchAll(HarmonyId);
                harmony = null;
            }
        }
    }
}
