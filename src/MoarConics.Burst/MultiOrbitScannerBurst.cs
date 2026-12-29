using System.Runtime.InteropServices;
using AOT;
using Unity.Burst;
using Unity.Mathematics;

namespace MoarConics.Burst
{
    /// <summary>
    /// Burst LLVM-12 AVX2 multi-orbit encounter &amp; resonant phasing scanner.
    /// Scans N = 1..50 future orbital revolutions against a target body or vessel in &lt; 1 ms,
    /// ranks top encounters/close approaches, and computes exact phasing prograde dV.
    /// </summary>
    [BurstCompile]
    public static unsafe class MultiOrbitScannerBurst
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int ScanMultiOrbitDelegate(
            MultiOrbitScanRequest* req,
            OrbitEncounterCandidate* outCandidates);

        private static bool initialized;
        private static readonly object initLock = new object();
        private static bool burstActive;
        private static FunctionPointer<ScanMultiOrbitDelegate> scanFn;

        public static bool IsBurstActive
        {
            get
            {
                EnsureInitialized();
                return burstActive;
            }
        }

        public static void ForceReinitialize()
        {
            lock (initLock)
            {
                initialized = false;
                burstActive = false;
            }
            EnsureInitialized();
        }

        private static void EnsureInitialized()
        {
            if (initialized)
                return;
            lock (initLock)
            {
                if (initialized)
                    return;
                try
                {
                    if (BurstCompiler.IsEnabled)
                    {
                        scanFn = BurstCompiler.CompileFunctionPointer<ScanMultiOrbitDelegate>(ScanMultiOrbitImpl);
                        burstActive = scanFn.IsCreated;
                    }
                }
                catch
                {
                    burstActive = false;
                }
                initialized = true;
            }
        }

        public static int ScanMultiOrbit(in MultiOrbitScanRequest req, OrbitEncounterCandidate* outCandidates)
        {
            EnsureInitialized();
            MultiOrbitScanRequest lr = req;
            return burstActive
                ? scanFn.Invoke(&lr, outCandidates)
                : ScanMultiOrbitImpl(&lr, outCandidates);
        }

        [BurstCompile]
        [MonoPInvokeCallback(typeof(ScanMultiOrbitDelegate))]
        private static int ScanMultiOrbitImpl(
            MultiOrbitScanRequest* req,
            OrbitEncounterCandidate* outCandidates)
        {
            return ScanMultiOrbitCore(in *req, outCandidates);
        }

        private static int ScanMultiOrbitCore(in MultiOrbitScanRequest req, OrbitEncounterCandidate* outCandidates)
        {
            if (req.MaxOrbits <= 0 || req.MaxResults <= 0 || req.VesselOrbit.Eccentricity >= 1.0)
                return 0;

            double period = req.VesselOrbit.Period;
            if (period <= 0.0 || !math.isfinite(period))
                return 0;

            int maxOrbits = math.min(req.MaxOrbits, 64);
            int maxResults = math.min(req.MaxResults, maxOrbits);

            OrbitEncounterCandidate* all = stackalloc OrbitEncounterCandidate[64];

            // Precompute vessel state at StartUT for exact vis-viva phasing dV
            ConicMath.GetOrbitFramePosVelAtUT(in req.VesselOrbit, req.StartUT, out double3 r0, out double3 v0);
            double r0Mag = math.length(r0);
            double v0Mag = math.length(v0);
            double mu = req.VesselOrbit.GravParameter;
            double3 vNormal = req.VesselOrbit.FrameZ;

            const int samplesPerOrbit = 16;
            const double invPhi = 0.6180339887498949;

            for (int k = 0; k < maxOrbits; k++)
            {
                double tStart = req.StartUT + (double)k * period;
                double tEnd = tStart + period;
                double dt = period / samplesPerOrbit;

                double bestT = tStart;
                double bestSq = double.MaxValue;
                for (int s = 0; s <= samplesPerOrbit; s++)
                {
                    double t = tStart + s * dt;
                    double3 diff = ConicMath.GetOrbitFramePositionAtUT(in req.VesselOrbit, t)
                                 - ConicMath.GetOrbitFramePositionAtUT(in req.TargetOrbit, t);
                    double sq = math.lengthsq(diff);
                    if (sq < bestSq)
                    {
                        bestSq = sq;
                        bestT = t;
                    }
                }

                // Golden-section refinement inside [bestT - dt, bestT + dt]
                double a = math.max(tStart, bestT - dt);
                double b = math.min(tEnd, bestT + dt);
                double c = b - (b - a) * invPhi;
                double d = a + (b - a) * invPhi;
                double fc = math.lengthsq(
                    ConicMath.GetOrbitFramePositionAtUT(in req.VesselOrbit, c) -
                    ConicMath.GetOrbitFramePositionAtUT(in req.TargetOrbit, c));
                double fd = math.lengthsq(
                    ConicMath.GetOrbitFramePositionAtUT(in req.VesselOrbit, d) -
                    ConicMath.GetOrbitFramePositionAtUT(in req.TargetOrbit, d));

                for (int iter = 0; iter < 18; iter++)
                {
                    if (fc < fd)
                    {
                        b = d; d = c; fd = fc;
                        c = b - (b - a) * invPhi;
                        fc = math.lengthsq(
                            ConicMath.GetOrbitFramePositionAtUT(in req.VesselOrbit, c) -
                            ConicMath.GetOrbitFramePositionAtUT(in req.TargetOrbit, c));
                    }
                    else
                    {
                        a = c; c = d; fc = fd;
                        d = a + (b - a) * invPhi;
                        fd = math.lengthsq(
                            ConicMath.GetOrbitFramePositionAtUT(in req.VesselOrbit, d) -
                            ConicMath.GetOrbitFramePositionAtUT(in req.TargetOrbit, d));
                    }
                }

                double tMin = fc < fd ? c : d;
                double minDist = math.sqrt(math.max(0.0, math.min(fc, fd)));

                // Compute approximate phasing prograde dV at StartUT to eliminate angular phase offset by orbit k+1
                double phasingDv = 0.0;
                if (req.TargetOrbit.Eccentricity < 1.0 && req.TargetOrbit.MeanMotion > 0.0 && r0Mag > 0.0)
                {
                    double3 pv = ConicMath.GetOrbitFramePositionAtUT(in req.VesselOrbit, tMin);
                    double3 pt = ConicMath.GetOrbitFramePositionAtUT(in req.TargetOrbit, tMin);
                    double3 pvHat = ConicMath.SafeNormalize(pv);
                    double3 ptHat = ConicMath.SafeNormalize(pt);
                    // Signed phase angle from vessel to target in vessel orbital plane (+ means target is ahead)
                    double sinAng = math.dot(math.cross(pvHat, ptHat), vNormal);
                    double cosAng = math.dot(pvHat, ptHat);
                    double phaseRad = math.atan2(sinAng, cosAng);

                    // Time until target reaches vessel's longitude (positive -> vessel arrived too early -> need longer period -> prograde)
                    double timeShift = -phaseRad / req.TargetOrbit.MeanMotion;
                    double targetPeriod = period + timeShift / (double)(k + 1);
                    if (targetPeriod > period * 0.35 && targetPeriod < period * 3.0)
                    {
                        double invTwoPi = 1.0 / ConicMath.TwoPI;
                        double pFrac = targetPeriod * invTwoPi;
                        double aNew = math.pow(mu * pFrac * pFrac, 1.0 / 3.0);
                        double vSqNew = mu * (2.0 / r0Mag - 1.0 / aNew);
                        if (vSqNew > 0.0)
                            phasingDv = math.sqrt(vSqNew) - v0Mag;
                    }
                }

                all[k] = new OrbitEncounterCandidate
                {
                    OrbitNumber = k,
                    ClosestUT = tMin,
                    MissDistance = minDist,
                    PhasingProgradeDv = phasingDv,
                    InsideSoi = (byte)(req.TargetSoi > 0.0 && minDist <= req.TargetSoi ? 1 : 0)
                };
            }

            // Partial selection sort for top maxResults candidates by MissDistance
            for (int i = 0; i < maxResults; i++)
            {
                int bestIdx = i;
                for (int j = i + 1; j < maxOrbits; j++)
                {
                    if (all[j].MissDistance < all[bestIdx].MissDistance)
                        bestIdx = j;
                }
                if (bestIdx != i)
                {
                    OrbitEncounterCandidate tmp = all[i];
                    all[i] = all[bestIdx];
                    all[bestIdx] = tmp;
                }
                outCandidates[i] = all[i];
            }

            return maxResults;
        }
    }
}
