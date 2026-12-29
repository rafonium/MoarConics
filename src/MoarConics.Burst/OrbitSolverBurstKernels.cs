using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using AOT;
using Unity.Burst;
using Unity.Mathematics;

namespace MoarConics.Burst
{
    /// <summary>
    /// Burst LLVM-12 AVX2 kernels for KSP's <c>Orbit</c> and <c>PatchedConics</c> hot paths,
    /// with reusable zero-init scratch slab support and transparent managed C# fallback.
    /// </summary>
    [BurstCompile]
    public static unsafe class OrbitSolverBurstKernels
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void FindClosestPointsDelegate(
            ConicOrbitData* p,
            ConicOrbitData* s,
            ClosestPointsResult* res,
            byte* scratch64KB);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate double SolveClosestApproachDelegate(
            ConicOrbitData* p,
            ConicOrbitData* s,
            int numClosePoints,
            double fevp,
            double sevp,
            double* ut,
            double dT,
            double minUT,
            double maxUT,
            double epsilon,
            int maxIterations,
            int* iterationCount);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate byte SolveSoiBspDelegate(
            ConicOrbitData* p,
            ConicOrbitData* s,
            CelestialFrameData* zup,
            double3* refBodyPosDelta,
            byte sameRefBody,
            double* ut,
            double dT,
            double rSoi,
            double minUT,
            double maxUT,
            double epsilon,
            int maxIterations,
            int* iterationCount);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate byte SolveSoiConicDelegate(
            ConicOrbitData* p,
            ConicOrbitData* s,
            double* ut,
            double dT,
            double rSoi,
            double minUT,
            double maxUT,
            double epsilon,
            int maxIterations,
            int* iterationCount);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate double NextCloseApproachTimeDelegate(
            ConicOrbitData* p,
            ConicOrbitData* s,
            CelestialFrameData* zup,
            double3* refBodyPosDelta,
            byte sameRefBody,
            double ut);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void CalculatePatchDelegate(
            CalculatePatchInput* input,
            SiblingBodyData* siblings,
            int siblingCount,
            CalculatePatchOutput* output,
            byte* scratch64KB);

        private static bool initialized;
        private static readonly object initLock = new object();
        private static bool burstActive;

        private static FunctionPointer<FindClosestPointsDelegate> findClosestPointsFn;
        private static FunctionPointer<SolveClosestApproachDelegate> solveClosestApproachFn;
        private static FunctionPointer<SolveSoiBspDelegate> solveSoiBspFn;
        private static FunctionPointer<SolveSoiConicDelegate> solveSoiConicFn;
        private static FunctionPointer<NextCloseApproachTimeDelegate> nextCloseApproachTimeFn;
        private static FunctionPointer<CalculatePatchDelegate> calculatePatchFn;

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
                        findClosestPointsFn = BurstCompiler.CompileFunctionPointer<FindClosestPointsDelegate>(FindClosestPointsImpl);
                        solveClosestApproachFn = BurstCompiler.CompileFunctionPointer<SolveClosestApproachDelegate>(SolveClosestApproachImpl);
                        solveSoiBspFn = BurstCompiler.CompileFunctionPointer<SolveSoiBspDelegate>(SolveSoiBspImpl);
                        solveSoiConicFn = BurstCompiler.CompileFunctionPointer<SolveSoiConicDelegate>(SolveSoiConicImpl);
                        nextCloseApproachTimeFn = BurstCompiler.CompileFunctionPointer<NextCloseApproachTimeDelegate>(NextCloseApproachTimeImpl);
                        calculatePatchFn = BurstCompiler.CompileFunctionPointer<CalculatePatchDelegate>(CalculatePatchImpl);

                        burstActive =
                            findClosestPointsFn.IsCreated &&
                            solveClosestApproachFn.IsCreated &&
                            solveSoiBspFn.IsCreated &&
                            solveSoiConicFn.IsCreated &&
                            nextCloseApproachTimeFn.IsCreated &&
                            calculatePatchFn.IsCreated;
                    }
                }
                catch
                {
                    burstActive = false;
                }
                initialized = true;
            }
        }

        public static void FindClosestPoints(in ConicOrbitData p, in ConicOrbitData s, ref ClosestPointsResult res, byte* scratch64KB = null)
        {
            EnsureInitialized();
            ConicOrbitData lp = p;
            ConicOrbitData ls = s;
            ClosestPointsResult lr = res;
            if (burstActive)
                findClosestPointsFn.Invoke(&lp, &ls, &lr, scratch64KB);
            else
                FindClosestPointsImpl(&lp, &ls, &lr, scratch64KB);
            res = lr;
        }

        public static double SolveClosestApproach(
            in ConicOrbitData p,
            in ConicOrbitData s,
            int numClosePoints,
            double fevp,
            double sevp,
            ref double ut,
            double dT,
            double minUT,
            double maxUT,
            double epsilon,
            int maxIterations,
            ref int iterationCount)
        {
            EnsureInitialized();
            ConicOrbitData lp = p;
            ConicOrbitData ls = s;
            double lut = ut;
            int lit = iterationCount;
            double result = burstActive
                ? solveClosestApproachFn.Invoke(&lp, &ls, numClosePoints, fevp, sevp, &lut, dT, minUT, maxUT, epsilon, maxIterations, &lit)
                : SolveClosestApproachImpl(&lp, &ls, numClosePoints, fevp, sevp, &lut, dT, minUT, maxUT, epsilon, maxIterations, &lit);
            ut = lut;
            iterationCount = lit;
            return result;
        }

        public static bool SolveSoiBsp(
            in ConicOrbitData p,
            in ConicOrbitData s,
            in CelestialFrameData zup,
            double3 refBodyPosDelta,
            bool sameRefBody,
            ref double ut,
            double dT,
            double rSoi,
            double minUT,
            double maxUT,
            double epsilon,
            int maxIterations,
            ref int iterationCount)
        {
            EnsureInitialized();
            ConicOrbitData lp = p;
            ConicOrbitData ls = s;
            CelestialFrameData lz = zup;
            double3 ld = refBodyPosDelta;
            double lut = ut;
            int lit = iterationCount;
            byte same = sameRefBody ? (byte)1 : (byte)0;
            byte ok = burstActive
                ? solveSoiBspFn.Invoke(&lp, &ls, &lz, &ld, same, &lut, dT, rSoi, minUT, maxUT, epsilon, maxIterations, &lit)
                : SolveSoiBspImpl(&lp, &ls, &lz, &ld, same, &lut, dT, rSoi, minUT, maxUT, epsilon, maxIterations, &lit);
            ut = lut;
            iterationCount = lit;
            return ok != 0;
        }

        public static bool SolveSoiConic(
            in ConicOrbitData p,
            in ConicOrbitData s,
            ref double ut,
            double dT,
            double rSoi,
            double minUT,
            double maxUT,
            double epsilon,
            int maxIterations,
            ref int iterationCount)
        {
            EnsureInitialized();
            ConicOrbitData lp = p;
            ConicOrbitData ls = s;
            double lut = ut;
            int lit = iterationCount;
            byte ok = burstActive
                ? solveSoiConicFn.Invoke(&lp, &ls, &lut, dT, rSoi, minUT, maxUT, epsilon, maxIterations, &lit)
                : SolveSoiConicImpl(&lp, &ls, &lut, dT, rSoi, minUT, maxUT, epsilon, maxIterations, &lit);
            ut = lut;
            iterationCount = lit;
            return ok != 0;
        }

        public static double NextCloseApproachTime(
            in ConicOrbitData p,
            in ConicOrbitData s,
            in CelestialFrameData zup,
            double3 refBodyPosDelta,
            bool sameRefBody,
            double ut)
        {
            EnsureInitialized();
            ConicOrbitData lp = p;
            ConicOrbitData ls = s;
            CelestialFrameData lz = zup;
            double3 ld = refBodyPosDelta;
            byte same = sameRefBody ? (byte)1 : (byte)0;
            return burstActive
                ? nextCloseApproachTimeFn.Invoke(&lp, &ls, &lz, &ld, same, ut)
                : NextCloseApproachTimeImpl(&lp, &ls, &lz, &ld, same, ut);
        }

        public static void CalculatePatch(
            in CalculatePatchInput input,
            SiblingBodyData* siblings,
            int siblingCount,
            out CalculatePatchOutput output,
            byte* scratch64KB = null)
        {
            EnsureInitialized();
            CalculatePatchInput li = input;
            CalculatePatchOutput lo = default;
            if (burstActive)
                calculatePatchFn.Invoke(&li, siblings, siblingCount, &lo, scratch64KB);
            else
                CalculatePatchImpl(&li, siblings, siblingCount, &lo, scratch64KB);
            output = lo;
        }

        // ==================== BURST ENTRY POINTS ====================

        [BurstCompile]
        [MonoPInvokeCallback(typeof(FindClosestPointsDelegate))]
        private static void FindClosestPointsImpl(
            ConicOrbitData* p,
            ConicOrbitData* s,
            ClosestPointsResult* res,
            byte* scratch64KB)
        {
            TargetingBurst.FindClosestPoints(in *p, in *s, ref *res, scratch64KB);
        }

        [BurstCompile]
        [MonoPInvokeCallback(typeof(SolveClosestApproachDelegate))]
        private static double SolveClosestApproachImpl(
            ConicOrbitData* p,
            ConicOrbitData* s,
            int numClosePoints,
            double fevp,
            double sevp,
            double* ut,
            double dT,
            double minUT,
            double maxUT,
            double epsilon,
            int maxIterations,
            int* iterationCount)
        {
            return SolveClosestApproachCore(
                in *p, in *s, numClosePoints, fevp, sevp,
                ref *ut, dT, minUT, maxUT, epsilon, maxIterations, ref *iterationCount);
        }

        [BurstCompile]
        [MonoPInvokeCallback(typeof(SolveSoiBspDelegate))]
        private static byte SolveSoiBspImpl(
            ConicOrbitData* p,
            ConicOrbitData* s,
            CelestialFrameData* zup,
            double3* refBodyPosDelta,
            byte sameRefBody,
            double* ut,
            double dT,
            double rSoi,
            double minUT,
            double maxUT,
            double epsilon,
            int maxIterations,
            int* iterationCount)
        {
            bool ok = SolveSoiBspCore(
                in *p, in *s, in *zup, *refBodyPosDelta, sameRefBody != 0,
                ref *ut, dT, rSoi, minUT, maxUT, epsilon, maxIterations, ref *iterationCount);
            return ok ? (byte)1 : (byte)0;
        }

        [BurstCompile]
        [MonoPInvokeCallback(typeof(SolveSoiConicDelegate))]
        private static byte SolveSoiConicImpl(
            ConicOrbitData* p,
            ConicOrbitData* s,
            double* ut,
            double dT,
            double rSoi,
            double minUT,
            double maxUT,
            double epsilon,
            int maxIterations,
            int* iterationCount)
        {
            bool ok = SolveSoiConicCore(
                in *p, in *s, ref *ut, dT, rSoi, minUT, maxUT, epsilon, maxIterations, ref *iterationCount);
            return ok ? (byte)1 : (byte)0;
        }

        [BurstCompile]
        [MonoPInvokeCallback(typeof(NextCloseApproachTimeDelegate))]
        private static double NextCloseApproachTimeImpl(
            ConicOrbitData* p,
            ConicOrbitData* s,
            CelestialFrameData* zup,
            double3* refBodyPosDelta,
            byte sameRefBody,
            double ut)
        {
            return NextCloseApproachTimeCore(in *p, in *s, in *zup, *refBodyPosDelta, sameRefBody != 0, ut);
        }

        [BurstCompile]
        [MonoPInvokeCallback(typeof(CalculatePatchDelegate))]
        private static void CalculatePatchImpl(
            CalculatePatchInput* input,
            SiblingBodyData* siblings,
            int siblingCount,
            CalculatePatchOutput* output,
            byte* scratch64KB)
        {
            CalculatePatchCore(in *input, siblings, siblingCount, out *output, scratch64KB);
        }

        // ==================== CORE UNMANAGED SOLVERS (INTERNAL REUSABLE) ====================

        private struct CASolutionState
        {
            public OrbitStateData PState;
            public OrbitStateData SState;
            public OrbitStateData RState;
            public double Rdv;
            public double Drdv;
            public double Ddrdv;
            public double MaxDT;
            public double Maxdt;

            public readonly bool TargetAhead => math.dot(RState.Pos, PState.Vel) < 0.0;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Update(in ConicOrbitData p, in ConicOrbitData s, double t, ref int iter)
            {
                iter++;
                Rdv = ConicMath.RelativeStateAtUT(in p, in s, t, out PState, out SState, out RState);
                Drdv = math.dot(RState.Vel, RState.Vel) + math.dot(RState.Pos, RState.Acc);
                Ddrdv = 3.0 * math.dot(RState.Vel, RState.Acc) + math.dot(RState.Pos, RState.Jrk);
                double velSq = math.lengthsq(RState.Vel);
                Maxdt = velSq > 0.0 ? 2.0 * math.sqrt(math.lengthsq(RState.Pos) / velSq) : MaxDT * 0.5;
                Maxdt = math.min(Maxdt, MaxDT * 0.5);
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public readonly double HalleyDt()
            {
                return -2.0 * Rdv * Drdv / (2.0 * Drdv * Drdv - Rdv * Ddrdv);
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public readonly double ClampDt(double dt)
            {
                return math.min(Maxdt, math.max(-Maxdt, dt));
            }
        }

        internal static double SolveClosestApproachCore(
            in ConicOrbitData p,
            in ConicOrbitData s,
            int numClosePoints,
            double fevp,
            double sevp,
            ref double UT,
            double dT,
            double MinUT,
            double MaxUT,
            double epsilon,
            int maxIterations,
            ref int iterationCount)
        {
            if (UT < MinUT || UT > MaxUT)
                return -1.0;

            CASolutionState ca = default;
            ca.MaxDT = dT;
            iterationCount = 0;

            if (numClosePoints > 1)
            {
                double t1 = UT + ConicMath.GetDTforTrueAnomalyAtUT(in p, fevp, UT);
                double t2 = UT + ConicMath.GetDTforTrueAnomalyAtUT(in p, sevp, UT);
                ca.Update(in p, in s, t1, ref iterationCount);
                double dist1Sq = math.lengthsq(ca.RState.Pos);
                double rdv1 = ca.Rdv;

                ca.Update(in p, in s, t2, ref iterationCount);
                double dist2Sq = math.lengthsq(ca.RState.Pos);
                double rdv2 = ca.Rdv;

                if (rdv1 < 0.0 && rdv2 > 0.0)
                {
                    double frac = -rdv1 / (rdv2 - rdv1);
                    dT = frac * (t2 - UT);
                    UT += dT;
                    if (frac < 0.5)
                    {
                        if (ca.Rdv > rdv2 * 0.5)
                            UT = (t1 + UT) * 0.5;
                    }
                    else if (ca.Rdv < rdv1 * 0.5)
                    {
                        UT = (t2 + UT) * 0.5;
                    }
                }
                else if (dist2Sq < dist1Sq)
                {
                    UT = t2;
                }
            }

            ca.Update(in p, in s, UT, ref iterationCount);
            if (ca.TargetAhead && ca.Rdv > 0.0 && ca.Drdv > 0.0)
            {
                dT = -ca.Rdv / ca.Drdv;
                dT = math.max(dT, -ca.Maxdt);
                UT += dT;
                ca.Update(in p, in s, UT, ref iterationCount);
            }

            while (ca.Drdv <= 0.0 && iterationCount < maxIterations)
            {
                double rdv = ca.Rdv;
                double drdv = ca.Drdv;
                double ddrdv = ca.Ddrdv;
                double disc = drdv * drdv - 2.0 * ddrdv * rdv;
                if (disc >= 0.0)
                {
                    dT = (drdv + math.sqrt(disc)) / ddrdv;
                    dT = ca.ClampDt(dT);
                }
                else
                {
                    dT = ca.Rdv > 0.0 ? -ca.Maxdt : ca.Maxdt;
                }
                UT += dT;
                ca.Update(in p, in s, UT, ref iterationCount);
            }

            if (iterationCount >= maxIterations)
                return math.length(ca.RState.Pos);

            dT = ca.HalleyDt();
            if (UT + dT < MinUT)
            {
                if (MaxUT - MinUT >= ca.MaxDT && (p.Eccentricity < 1.0 || s.Eccentricity < 1.0))
                {
                    dT += ca.MaxDT;
                }
                else
                {
                    UT = MinUT;
                    ca.Update(in p, in s, UT, ref iterationCount);
                    return math.length(ca.RState.Pos);
                }
            }
            else if (UT + dT > MaxUT)
            {
                UT = MaxUT;
                ca.Update(in p, in s, UT, ref iterationCount);
                return math.length(ca.RState.Pos);
            }

            while (iterationCount < maxIterations && math.abs(dT) > epsilon)
            {
                UT += dT;
                UT = math.min(MaxUT, math.max(MinUT, UT));
                ca.Update(in p, in s, UT, ref iterationCount);
                dT = ca.HalleyDt();
            }

            return math.length(ca.RState.Pos);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static double PairSeparationSqr(
            in ConicOrbitData p,
            in ConicOrbitData s,
            in CelestialFrameData zup,
            double3 refBodyPosDelta,
            bool sameRefBody,
            double UT)
        {
            double3 pOf = ConicMath.GetOrbitFramePositionAtUT(in p, UT);
            double3 sOf = ConicMath.GetOrbitFramePositionAtUT(in s, UT);
            if (sameRefBody)
                return math.lengthsq(pOf - sOf);

            double3 pWorld = ConicMath.SwizzleXzy(zup.WorldToLocal(pOf));
            double3 sWorld = ConicMath.SwizzleXzy(zup.WorldToLocal(sOf));
            return math.lengthsq(refBodyPosDelta + pWorld - sWorld);
        }

        internal static bool SolveSoiBspCore(
            in ConicOrbitData p,
            in ConicOrbitData s,
            in CelestialFrameData zup,
            double3 refBodyPosDelta,
            bool sameRefBody,
            ref double UT,
            double dT,
            double Rsoi,
            double MinUT,
            double MaxUT,
            double epsilon,
            int maxIterations,
            ref int iterationCount)
        {
            if (UT < MinUT || UT > MaxUT)
                return false;

            iterationCount = 0;
            bool entered = false;
            double r2 = Rsoi * Rsoi;
            double curErr = math.abs(PairSeparationSqr(in p, in s, in zup, refBodyPosDelta, sameRefBody, UT) - r2);

            while (dT > epsilon && iterationCount < maxIterations)
            {
                double tPlus = UT + dT;
                double tMinus = UT - dT;
                double ePlus = tPlus > MaxUT
                    ? double.MaxValue
                    : PairSeparationSqr(in p, in s, in zup, refBodyPosDelta, sameRefBody, tPlus) - r2;
                double eMinus = tMinus < MinUT
                    ? double.MaxValue
                    : PairSeparationSqr(in p, in s, in zup, refBodyPosDelta, sameRefBody, tMinus) - r2;

                if (curErr < 0.0 || ePlus < 0.0 || eMinus < 0.0)
                    entered = true;

                double aPlus = math.abs(ePlus);
                double aMinus = math.abs(eMinus);
                curErr = math.min(curErr, math.min(aPlus, aMinus));
                if (curErr == aMinus)
                    UT = tMinus;
                else if (curErr == aPlus)
                    UT = tPlus;

                dT *= 0.5;
                iterationCount++;
            }

            return entered;
        }

        internal static bool SolveSoiConicCore(
            in ConicOrbitData p,
            in ConicOrbitData s,
            ref double UT,
            double dT,
            double Rsoi,
            double MinUT,
            double MaxUT,
            double epsilon,
            int maxIterations,
            ref int iterationCount)
        {
            double rdv = ConicMath.RelativeStateAtUT(in p, in s, MaxUT, out _, out _, out OrbitStateData rstate);
            double dist = math.length(rstate.Pos);
            if (dist > Rsoi)
            {
                CelestialFrameData dummy = default;
                return SolveSoiBspCore(in p, in s, in dummy, double3.zero, true, ref UT, dT, Rsoi, MinUT, MaxUT, epsilon, maxIterations, ref iterationCount);
            }

            iterationCount = 1;
            if (dist == Rsoi)
            {
                UT = MaxUT;
                return true;
            }

            ConicMath.SphereIntersection(Rsoi, rstate.Pos, rstate.Vel, out dT, later: false);
            UT = math.max(MinUT, MaxUT + dT);

            while (true)
            {
                rdv = ConicMath.RelativeStateAtUT(in p, in s, UT, out _, out _, out rstate);
                double sq = math.lengthsq(rstate.Pos);
                dT = (math.sqrt(sq) * Rsoi - sq) / rdv;
                UT += dT;
                UT = math.min(MaxUT, math.max(MinUT, UT));
                if (iterationCount++ >= maxIterations)
                    break;
                if (math.abs(dT) <= epsilon)
                    break;
            }

            return iterationCount < maxIterations;
        }

        internal static double NextCloseApproachTimeCore(
            in ConicOrbitData p,
            in ConicOrbitData s,
            in CelestialFrameData zup,
            double3 refBodyPosDelta,
            bool sameRefBody,
            double UT)
        {
            double bestT = UT;
            double bestDistSq = double.MaxValue;
            double minT = UT;
            double span = p.Period;
            if (p.Eccentricity > 1.0)
                span = 100.0 / p.MeanMotion;
            double maxT = UT + span;

            for (int i = 0; i < 8; i++)
            {
                double dt = (maxT - minT) * 0.05;
                for (int j = 0; j < 20; j++)
                {
                    double t = minT + (double)j * dt;
                    double dSq = PairSeparationSqr(in p, in s, in zup, refBodyPosDelta, sameRefBody, t);
                    if (dSq < bestDistSq)
                    {
                        bestDistSq = dSq;
                        bestT = t;
                    }
                }
                minT = math.clamp(bestT - dt, UT, UT + span);
                maxT = math.clamp(bestT + dt, UT, UT + span);
            }

            return bestT;
        }

        internal static double GetClosestApproachPatch(
            in ConicOrbitData p,
            in ConicOrbitData s,
            int numClosePoints,
            double fevp,
            double sevp,
            ref double utAppr,
            double startEpoch,
            double outerReaches,
            double epsilon,
            int maxTimeIterations,
            ref int timeIterations1)
        {
            double synodic = ConicMath.SynodicPeriod(in p, in s);
            if (math.isnan(synodic))
            {
                double tA;
                if (math.isinf(p.ReferenceBodySoi))
                {
                    tA = s.Eccentricity < 1.0
                        ? ConicMath.TrueAnomalyAtRadius(in p, s.SemiMajorAxis * 3.0)
                        : ConicMath.TrueAnomalyAtRadius(in p, outerReaches);
                }
                else
                {
                    tA = ConicMath.TrueAnomalyAtRadius(in p, p.ReferenceBodySoi);
                }
                synodic = 2.0 * ConicMath.GetUTforTrueAnomaly(in p, tA, 0.0);
            }

            double minUT;
            double maxUT;
            if (synodic > 0.0)
            {
                minUT = math.max(utAppr - synodic * 0.5, startEpoch);
                maxUT = minUT + synodic;
            }
            else
            {
                minUT = math.max(utAppr + synodic, startEpoch);
                maxUT = minUT - synodic * 2.0;
            }

            double dT = math.abs(synodic);
            return SolveClosestApproachCore(
                in p, in s, numClosePoints, fevp, sevp,
                ref utAppr, dT, minUT, maxUT, epsilon, maxTimeIterations, ref timeIterations1);
        }

        internal static void CalculatePatchCore(
            in CalculatePatchInput inp,
            SiblingBodyData* siblings,
            int siblingCount,
            out CalculatePatchOutput o,
            byte* scratch64KB)
        {
            o = default;
            o.PatchEndTransition = PatchTransitionCode.Final;
            o.ClosestEncounterLevel = EncounterLevelCode.None;
            o.ClosestEncounterSiblingIndex = -1;
            o.EncounterSiblingIndex = -1;
            o.NumClosePoints = 0;

            o.StartUT = inp.StartUT;
            o.EndUT = inp.EndUT;
            o.FEVp = inp.InitialFEVp;
            o.FEVs = inp.InitialFEVs;
            o.SEVp = inp.InitialSEVp;
            o.SEVs = inp.InitialSEVs;
            o.ClEctr1 = inp.InitialClEctr1;
            o.ClEctr2 = inp.InitialClEctr2;
            o.UTappr = inp.InitialUTappr;
            o.UTsoi = inp.InitialUTsoi;
            o.ClAppr = inp.InitialClAppr;
            o.TimeToTransition1 = inp.InitialTimeToTransition1;
            o.TimeToTransition2 = inp.InitialTimeToTransition2;
            o.NearestTT = inp.InitialNearestTT;
            o.NextTT = inp.InitialNextTT;
            o.ClosestTgtApprUT = inp.InitialClosestTgtApprUT;

            if (inp.HasTargetBody == 0 && inp.HasAnyOtherCelestialBody != 0)
                o.ClosestTgtApprUT = 0.0;

            ConicOrbitData p = inp.Primary;
            bool alwaysShowTarget = inp.AlwaysShowTargetMarkers != 0;
            bool isBackground = inp.IsBackground != 0;
            bool useBsp = inp.UseBspSoi != 0;

            for (int i = 0; i < siblingCount; i++)
            {
                SiblingBodyData sib = siblings[i];
                bool isTarget = sib.IsTargetBody != 0;

                if (inp.HasTargetBody == 0 || isTarget)
                    o.ClosestTgtApprUT = 0.0;

                double soi = sib.SphereOfInfluence;
                if (!(alwaysShowTarget && isTarget) && !ConicMath.PeApIntersects(in p, in sib.Orbit, soi * 1.1))
                    continue;

                if (o.ClosestEncounterLevel < EncounterLevelCode.OrbitIntersect)
                {
                    o.ClosestEncounterLevel = EncounterLevelCode.OrbitIntersect;
                    o.ClosestEncounterSiblingIndex = i;
                }

                ClosestPointsResult cp = default;
                cp.CD = o.ClEctr1;
                cp.CCD = o.ClEctr2;
                cp.FFp = o.FEVp;
                cp.FFs = o.FEVs;
                cp.SFp = o.SEVp;
                cp.SFs = o.SEVs;
                cp.Iterations = o.GeoIterations;

                TargetingBurst.FindClosestPoints(in p, in sib.Orbit, ref cp, scratch64KB);
                o.GeoIterations = cp.Iterations;

                int numPts = cp.NumClosePoints;
                if (numPts < 1)
                    continue;

                double ffP = cp.FFp;
                double ffS = cp.FFs;
                double sfP = cp.SFp;
                double sfS = cp.SFs;
                double cd = cp.CD;
                double ccd = cp.CCD;

                double dt1 = ConicMath.GetDTforTrueAnomaly(in p, ffP, 0.0);
                double dt2 = ConicMath.GetDTforTrueAnomaly(in p, sfP, 0.0);
                double t1 = dt1 + inp.StartEpoch;
                double t2 = dt2 + inp.StartEpoch;

                if (math.isinf(t1) && math.isinf(t2))
                    continue;

                if ((t1 < o.StartUT || t1 > o.EndUT) && (t2 < o.StartUT || t2 > o.EndUT))
                    continue;

                if (t2 < t1 || t1 < o.StartUT || t1 > o.EndUT)
                {
                    double tmp;
                    tmp = ffP; ffP = sfP; sfP = tmp;
                    tmp = ffS; ffS = sfS; sfS = tmp;
                    tmp = cd; cd = ccd; ccd = tmp;
                    tmp = dt1; dt1 = dt2; dt2 = tmp;
                    tmp = t1; t1 = t2; t2 = tmp;
                }

                if (t2 < o.StartUT || t2 > o.EndUT || math.isinf(t2))
                    numPts = 1;

                o.NumClosePoints = numPts;
                o.FEVp = ffP;
                o.FEVs = ffS;
                o.SEVp = sfP;
                o.SEVs = sfS;
                o.ClEctr1 = cd;
                o.ClEctr2 = ccd;
                o.UTappr = t1;

                if (math.min(o.ClEctr1, o.ClEctr2) > soi)
                {
                    if ((alwaysShowTarget || isBackground) && isTarget)
                    {
                        o.ClAppr = GetClosestApproachPatch(
                            in p, in sib.Orbit, o.NumClosePoints, o.FEVp, o.SEVp,
                            ref o.UTappr, inp.StartEpoch, inp.OuterReaches, inp.Epsilon,
                            inp.MaxTimeIterations, ref o.TimeIterations1);
                        o.ClosestTgtApprUT = o.UTappr;
                    }
                    continue;
                }

                if (o.ClosestEncounterLevel < EncounterLevelCode.SoiIntersect1)
                {
                    o.ClosestEncounterLevel = EncounterLevelCode.SoiIntersect1;
                    o.ClosestEncounterSiblingIndex = i;
                }

                o.TimeToTransition1 = dt1;
                o.TimeToTransition2 = dt2;
                o.NearestTT = dt1;
                o.NextTT = dt2;

                double3 sPos1Of = ConicMath.GetOrbitFramePositionAtUT(in sib.Orbit, t1);
                double3 sPos2Of = ConicMath.GetOrbitFramePositionAtUT(in sib.Orbit, t2);
                o.SecondaryPosAtTransition1 = inp.ReferenceBodyPos + ConicMath.SwizzleXzy(inp.Zup.WorldToLocal(sPos1Of));
                o.SecondaryPosAtTransition2 = inp.ReferenceBodyPos + ConicMath.SwizzleXzy(inp.Zup.WorldToLocal(sPos2Of));
                o.SecondaryPosValid = 1;

                o.ClAppr = GetClosestApproachPatch(
                    in p, in sib.Orbit, o.NumClosePoints, o.FEVp, o.SEVp,
                    ref o.UTappr, inp.StartEpoch, inp.OuterReaches, inp.Epsilon,
                    inp.MaxTimeIterations, ref o.TimeIterations1);

                bool encountered = false;
                if (o.ClAppr < soi && o.ClAppr != -1.0)
                {
                    o.UTsoi = o.UTappr;
                    double halfSpan = (o.UTappr - inp.StartEpoch) * 0.5;
                    if (useBsp)
                    {
                        SolveSoiBspCore(
                            in p, in sib.Orbit, in inp.Zup, double3.zero, true,
                            ref o.UTsoi, halfSpan, soi, inp.StartEpoch, o.UTappr,
                            inp.Epsilon, inp.MaxTimeIterations, ref o.TimeIterations1);
                    }
                    else
                    {
                        SolveSoiConicCore(
                            in p, in sib.Orbit,
                            ref o.UTsoi, halfSpan, soi, inp.StartEpoch, o.UTappr,
                            inp.Epsilon, inp.MaxTimeIterations, ref o.TimeIterations1);
                    }

                    ConicMath.GetOrbitFramePosVelAtUT(in p, o.UTsoi, out double3 pPos, out double3 pVel);
                    ConicMath.GetOrbitFramePosVelAtUT(in sib.Orbit, o.UTsoi, out double3 sPos, out double3 sVel);
                    if (math.dot(pPos - sPos, pVel - sVel) < 0.0)
                    {
                        o.StartUT = inp.StartEpoch;
                        o.EndUT = o.UTsoi;
                        o.PatchEndTransition = PatchTransitionCode.Encounter;
                        o.EncounterSiblingIndex = i;
                        encountered = true;
                    }
                }

                if (!encountered && isTarget)
                    o.ClosestTgtApprUT = o.UTappr;
            }

            if (o.PatchEndTransition == PatchTransitionCode.Final && inp.DisableEscapeCheck == 0)
            {
                if (p.ApR > p.ReferenceBodySoi || p.Eccentricity >= 1.0)
                {
                    if (math.isinf(p.ReferenceBodySoi))
                    {
                        o.FEVp = ConicMath.SafeAcos(-1.0 / p.Eccentricity);
                        o.SEVp = -o.FEVp;
                        o.StartUT = inp.StartEpoch;
                        o.EndUT = double.PositiveInfinity;
                        o.UTsoi = double.PositiveInfinity;
                        o.PatchEndTransition = PatchTransitionCode.Final;
                    }
                    else
                    {
                        o.FEVp = ConicMath.TrueAnomalyAtRadius(in p, p.ReferenceBodySoi);
                        o.SEVp = -o.FEVp;
                        o.TimeToTransition1 = ConicMath.GetDTforTrueAnomaly(in p, o.FEVp, 0.0);
                        o.TimeToTransition2 = ConicMath.GetDTforTrueAnomaly(in p, o.SEVp, 0.0);
                        o.UTsoi = inp.StartEpoch + o.TimeToTransition1;
                        o.StartUT = inp.StartEpoch;
                        o.EndUT = o.UTsoi;
                        o.PatchEndTransition = PatchTransitionCode.Escape;
                    }
                }
                else
                {
                    o.UTsoi = -1.0;
                    o.StartUT = inp.StartEpoch;
                    o.EndUT = inp.StartEpoch + p.Period;
                    o.PatchEndTransition = PatchTransitionCode.Final;
                }
            }
        }
    }
}
