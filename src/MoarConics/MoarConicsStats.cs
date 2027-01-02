using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;

namespace MoarConics
{
    public struct TimingMetric
    {
        public long BurstCalls;
        public long BurstTimedCalls;
        public long BurstTicks;
        public long StockCalls;
        public long StockTimedCalls;
        public long StockTicks;

        public readonly double BurstAvgUs => BurstTimedCalls > 0 ? (BurstTicks * 1_000_000.0 / Stopwatch.Frequency) / BurstTimedCalls : 0.0;
        public readonly double StockAvgUs => StockTimedCalls > 0 ? (StockTicks * 1_000_000.0 / Stopwatch.Frequency) / StockTimedCalls : 0.0;
    }

    public static class MoarConicsStats
    {
        /// <summary>
        /// Only sample high-resolution <see cref="Stopwatch"/> timestamps when telemetry window is visible
        /// so normal gameplay pays ZERO clock syscall overhead per CalculatePatch call.
        /// </summary>
        public static bool CollectDetailedTimings;

        public static TimingMetric CalculatePatch;
        public static TimingMetric FindClosestPoints;
        public static TimingMetric SolveClosestApproach;
        public static TimingMetric SolveSOI;
        public static TimingMetric NextCloseApproach;

        public static long PorkchopGrids;
        public static long PorkchopRows;
        public static long PorkchopCells;
        public static long LastPorkchopTicks;

        public static long OptimizerRuns;
        public static long LastOptimizerTicks;
        public static long MultiOrbitScans;
        public static long LastScanTicks;
        public static long FiniteBurnRuns;
        public static long LastFiniteBurnTicks;

        // Live Vector Orbit Renderer telemetry (0 overhead when steady; updated only on actual mesh rebuild)
        public static bool OrbitRendererActive;
        public static int OrbitDrawCalls;
        public static int OrbitRenderedCount;
        public static int OrbitCulledCount;
        public static int OrbitVertexCount;
        public static long OrbitLastRebuildTicks;
        public static long OrbitTotalRebuilds;

        public static double LastPorkchopMs => LastPorkchopTicks * 1_000.0 / Stopwatch.Frequency;
        public static double LastOptimizerMs => LastOptimizerTicks * 1_000.0 / Stopwatch.Frequency;
        public static double LastScanMs => LastScanTicks * 1_000.0 / Stopwatch.Frequency;
        public static double LastFiniteBurnMs => LastFiniteBurnTicks * 1_000.0 / Stopwatch.Frequency;
        public static double OrbitLastRebuildMs => OrbitLastRebuildTicks * 1_000.0 / Stopwatch.Frequency;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void RecordBurst(ref TimingMetric metric, long startTimestamp)
        {
            metric.BurstCalls++;
            if (startTimestamp != 0)
            {
                metric.BurstTimedCalls++;
                metric.BurstTicks += Stopwatch.GetTimestamp() - startTimestamp;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void RecordStock(ref TimingMetric metric, long startTimestamp)
        {
            metric.StockCalls++;
            if (startTimestamp != 0)
            {
                metric.StockTimedCalls++;
                metric.StockTicks += Stopwatch.GetTimestamp() - startTimestamp;
            }
        }

        public static void Reset()
        {
            CalculatePatch = default;
            FindClosestPoints = default;
            SolveClosestApproach = default;
            SolveSOI = default;
            NextCloseApproach = default;
            Interlocked.Exchange(ref PorkchopGrids, 0);
            Interlocked.Exchange(ref PorkchopRows, 0);
            Interlocked.Exchange(ref PorkchopCells, 0);
            Interlocked.Exchange(ref LastPorkchopTicks, 0);
            OptimizerRuns = 0;
            LastOptimizerTicks = 0;
            MultiOrbitScans = 0;
            LastScanTicks = 0;
            FiniteBurnRuns = 0;
            LastFiniteBurnTicks = 0;
            OrbitTotalRebuilds = 0;
            OrbitLastRebuildTicks = 0;
        }
    }
}
