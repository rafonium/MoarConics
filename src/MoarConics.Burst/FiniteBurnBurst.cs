using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using AOT;
using Unity.Burst;
using Unity.Mathematics;

namespace MoarConics.Burst
{
    /// <summary>
    /// Burst LLVM-12 AVX2 multi-stage RK4 finite-burn simulator, iterative finite-burn
    /// node compensator, and window-locked Auto Periapsis-Kick splitter.
    /// Designed for low-TWR RSS stages (Centaur, RL10, NTR, Ion) with zero GC.
    /// </summary>
    [BurstCompile]
    public static unsafe class FiniteBurnBurst
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void SimulateFiniteBurnDelegate(
            FiniteBurnRequest* req,
            BurnStageSpec* stages,
            int stageCount,
            double3* outArcPoints,
            double3* outPostOrbitPoints,
            FiniteBurnResult* result);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void CompensateFiniteBurnDelegate(
            FiniteBurnRequest* req,
            BurnStageSpec* stages,
            int stageCount,
            FiniteBurnCompensateResult* result);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int SplitPeriapsisKicksDelegate(
            PeKickRequest* req,
            BurnStageSpec* stages,
            int stageCount,
            PeKickNodeResult* outNodes,
            int maxNodes);

        private static bool initialized;
        private static readonly object initLock = new object();
        private static bool burstActive;

        private static FunctionPointer<SimulateFiniteBurnDelegate> simulateFn;
        private static FunctionPointer<CompensateFiniteBurnDelegate> compensateFn;
        private static FunctionPointer<SplitPeriapsisKicksDelegate> splitKicksFn;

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
                        simulateFn = BurstCompiler.CompileFunctionPointer<SimulateFiniteBurnDelegate>(SimulateFiniteBurnImpl);
                        compensateFn = BurstCompiler.CompileFunctionPointer<CompensateFiniteBurnDelegate>(CompensateFiniteBurnImpl);
                        splitKicksFn = BurstCompiler.CompileFunctionPointer<SplitPeriapsisKicksDelegate>(SplitPeriapsisKicksImpl);
                        burstActive = simulateFn.IsCreated && compensateFn.IsCreated && splitKicksFn.IsCreated;
                    }
                }
                catch
                {
                    burstActive = false;
                }
                initialized = true;
            }
        }

        public static void SimulateFiniteBurn(
            in FiniteBurnRequest req,
            BurnStageSpec* stages,
            int stageCount,
            double3* outArcPoints,
            double3* outPostOrbitPoints,
            out FiniteBurnResult result)
        {
            EnsureInitialized();
            FiniteBurnRequest lr = req;
            FiniteBurnResult lo = default;
            if (burstActive)
                simulateFn.Invoke(&lr, stages, stageCount, outArcPoints, outPostOrbitPoints, &lo);
            else
                SimulateFiniteBurnImpl(&lr, stages, stageCount, outArcPoints, outPostOrbitPoints, &lo);
            result = lo;
        }

        public static void CompensateFiniteBurn(
            in FiniteBurnRequest req,
            BurnStageSpec* stages,
            int stageCount,
            out FiniteBurnCompensateResult result)
        {
            EnsureInitialized();
            FiniteBurnRequest lr = req;
            FiniteBurnCompensateResult lo = default;
            if (burstActive)
                compensateFn.Invoke(&lr, stages, stageCount, &lo);
            else
                CompensateFiniteBurnImpl(&lr, stages, stageCount, &lo);
            result = lo;
        }

        public static int SplitPeriapsisKicks(
            in PeKickRequest req,
            BurnStageSpec* stages,
            int stageCount,
            PeKickNodeResult* outNodes,
            int maxNodes)
        {
            EnsureInitialized();
            PeKickRequest lr = req;
            return burstActive
                ? splitKicksFn.Invoke(&lr, stages, stageCount, outNodes, maxNodes)
                : SplitPeriapsisKicksImpl(&lr, stages, stageCount, outNodes, maxNodes);
        }

        // ==================== BURST ENTRY POINTS ====================

        [BurstCompile]
        [MonoPInvokeCallback(typeof(SimulateFiniteBurnDelegate))]
        private static void SimulateFiniteBurnImpl(
            FiniteBurnRequest* req,
            BurnStageSpec* stages,
            int stageCount,
            double3* outArcPoints,
            double3* outPostOrbitPoints,
            FiniteBurnResult* result)
        {
            SimulateFiniteBurnCore(in *req, stages, stageCount, outArcPoints, outPostOrbitPoints, out *result);
        }

        [BurstCompile]
        [MonoPInvokeCallback(typeof(CompensateFiniteBurnDelegate))]
        private static void CompensateFiniteBurnImpl(
            FiniteBurnRequest* req,
            BurnStageSpec* stages,
            int stageCount,
            FiniteBurnCompensateResult* result)
        {
            CompensateFiniteBurnCore(in *req, stages, stageCount, out *result);
        }

        [BurstCompile]
        [MonoPInvokeCallback(typeof(SplitPeriapsisKicksDelegate))]
        private static int SplitPeriapsisKicksImpl(
            PeKickRequest* req,
            BurnStageSpec* stages,
            int stageCount,
            PeKickNodeResult* outNodes,
            int maxNodes)
        {
            return SplitPeriapsisKicksCore(in *req, stages, stageCount, outNodes, maxNodes);
        }

        // ==================== BURN TIMING & STAGE PROPULSION ====================

        /// <summary>
        /// Returns physically valid full-thrust burn duration for a stage, strictly capped by
        /// propellant mass / mass-flow so an inflated <see cref="BurnStageSpec.BurnDurationSec"/>
        /// can never produce phantom thrust after propellant depletion.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static double GetEffectiveStageBurnDuration(in BurnStageSpec st)
        {
            if (st.ThrustNewtons <= 0.0 || st.StartMassKg <= 0.0 || (st.BurnDurationSec <= 0.0 && st.StageDeltaV <= 0.0))
                return 0.0;

            double dur = math.max(0.0, st.BurnDurationSec);
            if (st.MassFlowKgPerSec > 0.0)
            {
                double propMass = math.max(0.0, st.StartMassKg - math.max(0.0, st.DryMassKg));
                double physMaxDur = propMass / st.MassFlowKgPerSec;
                if (dur <= 0.0 || dur > physMaxDur)
                    dur = physMaxDur;
            }
            return dur;
        }

        /// <summary>
        /// Computes total physically achievable vacuum delta-v across all remaining stages.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static double ComputeTotalAvailableDeltaV(BurnStageSpec* stages, int stageCount)
        {
            if (stages == null || stageCount <= 0)
                return 0.0;

            double total = 0.0;
            for (int i = 0; i < stageCount; i++)
            {
                BurnStageSpec st = stages[i];
                double effDur = GetEffectiveStageBurnDuration(in st);
                if (effDur <= 0.0)
                    continue;

                double stageDv = st.StageDeltaV;
                if (st.MassFlowKgPerSec > 0.0)
                {
                    double ve = st.ThrustNewtons / st.MassFlowKgPerSec;
                    double mEndStage = math.max(1e-6, st.StartMassKg - st.MassFlowKgPerSec * effDur);
                    double physDv = ve * math.log(st.StartMassKg / mEndStage);
                    if (stageDv <= 0.0 || stageDv > physDv)
                        stageDv = physDv;
                }
                if (stageDv > 0.0)
                    total += stageDv;
            }
            return total;
        }

        /// <summary>
        /// Computes exact multi-stage Tsiolkovsky duration for <paramref name="targetDv"/>.
        /// Returns total burn time in seconds and writes actual achievable dV.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static double ComputeDurationForDeltaV(
            BurnStageSpec* stages,
            int stageCount,
            double targetDv,
            out double achievedDv,
            out bool sufficient)
        {
            achievedDv = 0.0;
            sufficient = false;
            if (targetDv <= 0.0 || stages == null || stageCount <= 0)
            {
                sufficient = targetDv <= 0.0;
                return 0.0;
            }

            double remDv = targetDv;
            double totalT = 0.0;

            for (int i = 0; i < stageCount; i++)
            {
                BurnStageSpec st = stages[i];
                double effDur = GetEffectiveStageBurnDuration(in st);
                if (effDur <= 0.0)
                    continue;

                double stageDv = st.StageDeltaV;
                if (st.MassFlowKgPerSec > 0.0)
                {
                    double ve = st.ThrustNewtons / st.MassFlowKgPerSec;
                    double mEndStage = math.max(1e-6, st.StartMassKg - st.MassFlowKgPerSec * effDur);
                    double physDv = ve * math.log(st.StartMassKg / mEndStage);
                    if (stageDv <= 0.0 || stageDv > physDv)
                        stageDv = physDv;
                }
                if (stageDv <= 0.0)
                    continue;

                if (stageDv >= remDv - 1e-9)
                {
                    if (st.MassFlowKgPerSec > 0.0)
                    {
                        double ve = st.ThrustNewtons / st.MassFlowKgPerSec;
                        double mEnd = st.StartMassKg * math.exp(-remDv / ve);
                        double dt = math.clamp((st.StartMassKg - mEnd) / st.MassFlowKgPerSec, 0.0, effDur);
                        totalT += dt;
                    }
                    else
                    {
                        totalT += math.min(effDur, remDv / (st.ThrustNewtons / st.StartMassKg));
                    }
                    achievedDv = targetDv;
                    sufficient = true;
                    return totalT;
                }

                totalT += effDur;
                achievedDv += stageDv;
                remDv -= stageDv;
            }

            sufficient = false;
            return totalT;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static double GetThrustAccelAtElapsed(BurnStageSpec* stages, int stageCount, double elapsedSec)
        {
            double tCursor = 0.0;
            for (int i = 0; i < stageCount; i++)
            {
                BurnStageSpec st = stages[i];
                double effDur = GetEffectiveStageBurnDuration(in st);
                if (effDur <= 0.0)
                    continue;

                double tEnd = tCursor + effDur;
                if (elapsedSec <= tEnd + 1e-6)
                {
                    double localT = math.clamp(elapsedSec - tCursor, 0.0, effDur);
                    double mass = math.max(st.DryMassKg, st.StartMassKg - st.MassFlowKgPerSec * localT);
                    return mass > 0.0 ? (st.ThrustNewtons / mass) : 0.0;
                }
                tCursor = tEnd;
            }
            return 0.0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static double3 ComputeAccel(
            double3 pos,
            double3 vel,
            double elapsedSec,
            double mu,
            int steeringMode,
            double3 nodeDirFrac,
            double3 inertialDir,
            BurnStageSpec* stages,
            int stageCount)
        {
            double rSq = math.lengthsq(pos);
            double invR = math.rsqrt(math.max(1.0, rSq));
            double3 aGrav = (-mu * invR * invR * invR) * pos;

            double aThrustMag = GetThrustAccelAtElapsed(stages, stageCount, elapsedSec);
            double3 dir;
            if (steeringMode == FiniteBurnSteeringCode.ProgradeFollow)
            {
                ConicMath.GetManeuverBasis(pos, vel, out double3 radOut, out double3 normal, out double3 prograde);
                dir = ConicMath.SafeNormalize(radOut * nodeDirFrac.x + normal * nodeDirFrac.y + prograde * nodeDirFrac.z);
            }
            else
            {
                dir = inertialDir;
            }

            return aGrav + aThrustMag * dir;
        }

        private static void SimulateFiniteBurnCore(
            in FiniteBurnRequest req,
            BurnStageSpec* stages,
            int stageCount,
            double3* outArcPoints,
            double3* outPostOrbitPoints,
            out FiniteBurnResult res)
        {
            res = default;
            double dvMag = math.length(req.NodeDeltaV);
            if (dvMag <= 1e-6 || stages == null || stageCount <= 0)
            {
                ConicMath.ApplyManeuverDeltaV(in req.PreBurnOrbit, req.NodeUT, req.NodeDeltaV, out res.PostBurnOrbit);
                res.BurnStartUT = req.NodeUT;
                res.BurnEndUT = req.NodeUT;
                res.PostBurnPeA = res.PostBurnOrbit.PeR - req.BodyRadius;
                res.PostBurnApA = res.PostBurnOrbit.Eccentricity < 1.0 ? (res.PostBurnOrbit.ApR - req.BodyRadius) : double.PositiveInfinity;
                res.FuelSufficient = 1;
                return;
            }

            double totalT = ComputeDurationForDeltaV(stages, stageCount, dvMag, out double achievedDv, out bool sufficient);
            // Exact mass-weighted half-dV lead time (dramatically reduces phase error on high mass-ratio RSS stages)
            double preT = ComputeDurationForDeltaV(stages, stageCount, achievedDv * 0.5, out _, out _);
            double postT = math.max(0.0, totalT - preT);

            res.TotalBurnTime = totalT;
            res.PreBurnTime = preT;
            res.PostBurnTime = postT;
            res.ActualDeltaVApplied = achievedDv;
            res.FuelSufficient = sufficient ? (byte)1 : (byte)0;
            res.BurnStartUT = req.NodeUT - preT;
            res.BurnEndUT = res.BurnStartUT + totalT;

            // Compute inertial burn direction at NodeUT and local fraction vector for ProgradeFollow
            ConicMath.GetOrbitFramePosVelAtUT(in req.PreBurnOrbit, req.NodeUT, out double3 rNode, out double3 vNode);
            ConicMath.GetManeuverBasis(rNode, vNode, out double3 rad0, out double3 nrm0, out double3 pro0);
            double3 dvWorldImp = rad0 * req.NodeDeltaV.x + nrm0 * req.NodeDeltaV.y + pro0 * req.NodeDeltaV.z;
            double3 inertialDir = ConicMath.SafeNormalize(dvWorldImp);
            double3 nodeDirFrac = req.NodeDeltaV / dvMag;

            // Initial state at BurnStartUT
            ConicMath.GetOrbitFramePosVelAtUT(in req.PreBurnOrbit, res.BurnStartUT, out double3 pos, out double3 vel);

            int steps = math.clamp(req.Rk4Steps, 32, 320);
            double h = totalT / (double)steps;
            double halfH = h * 0.5;
            double sixthH = h / 6.0;

            bool recordArc = outArcPoints != null && req.MaxArcPoints >= 2;
            int arcCap = recordArc ? req.MaxArcPoints : 0;
            int arcCount = 0;
            if (recordArc)
                outArcPoints[arcCount++] = pos;

            double minR2 = math.lengthsq(pos);
            double bodyR = math.max(1.0, req.BodyRadius);
            double bodyR2 = bodyR * bodyR;
            bool hitArcSurface = minR2 < bodyR2;
            double3 arcImpactPos = hitArcSurface ? (ConicMath.SafeNormalize(pos) * bodyR) : double3.zero;

            double t = 0.0;
            for (int i = 0; i < steps; i++)
            {
                double3 prevPos = pos;
                double3 k1r = vel;
                double3 k1v = ComputeAccel(pos, vel, t, req.BodyMu, req.SteeringMode, nodeDirFrac, inertialDir, stages, stageCount);

                double3 p2 = pos + halfH * k1r;
                double3 v2 = vel + halfH * k1v;
                double3 k2r = v2;
                double3 k2v = ComputeAccel(p2, v2, t + halfH, req.BodyMu, req.SteeringMode, nodeDirFrac, inertialDir, stages, stageCount);

                double3 p3 = pos + halfH * k2r;
                double3 v3 = vel + halfH * k2v;
                double3 k3r = v3;
                double3 k3v = ComputeAccel(p3, v3, t + halfH, req.BodyMu, req.SteeringMode, nodeDirFrac, inertialDir, stages, stageCount);

                double3 p4 = pos + h * k3r;
                double3 v4 = vel + h * k3v;
                double3 k4r = v4;
                double3 k4v = ComputeAccel(p4, v4, t + h, req.BodyMu, req.SteeringMode, nodeDirFrac, inertialDir, stages, stageCount);

                pos += sixthH * (k1r + 2.0 * k2r + 2.0 * k3r + k4r);
                vel += sixthH * (k1v + 2.0 * k2v + 2.0 * k3v + k4v);
                t += h;

                double r2 = math.lengthsq(pos);
                if (r2 < minR2)
                    minR2 = r2;

                if (!hitArcSurface && r2 < bodyR2)
                {
                    hitArcSurface = true;
                    double rPrev = math.length(prevPos);
                    double rCur = math.sqrt(math.max(1.0, r2));
                    double denom = math.max(1e-6, rPrev - rCur);
                    double frac = math.clamp((rPrev - bodyR) / denom, 0.0, 1.0);
                    arcImpactPos = math.lerp(prevPos, pos, frac);
                }

                if (recordArc && arcCount < arcCap)
                {
                    int targetIdx = (int)((long)(i + 1) * (arcCap - 1) / steps);
                    if (targetIdx >= arcCount || i == steps - 1)
                        outArcPoints[arcCount++] = pos;
                }
            }

            double minArcR = math.sqrt(math.max(0.0, minR2));
            res.MinArcAltitude = minArcR - bodyR;
            res.BurnoutPos = pos;
            res.ArcPointCount = arcCount;

            res.PostBurnOrbit = ConicMath.BuildOrbitFromFixedState(pos, vel, req.BodyMu, req.BodySoi, res.BurnEndUT);
            res.PostBurnPeA = res.PostBurnOrbit.PeR - bodyR;
            res.PostBurnApA = res.PostBurnOrbit.Eccentricity < 1.0
                ? (res.PostBurnOrbit.ApR - bodyR)
                : double.PositiveInfinity;

            // Confirm whether the post-burn conic actually descends through periapsis (and hits surface / atmo)
            // before escaping SOI. An outbound hyperbolic trajectory with PeR < BodyRadius has already passed Pe.
            ConicOrbitData post = res.PostBurnOrbit;
            bool closedInsideSoi = post.Eccentricity < 1.0 && post.ApR <= req.BodySoi;
            bool inboundAtBurnout = math.dot(pos, vel) < 0.0;
            bool willPassPostPe = closedInsideSoi || inboundAtBurnout;

            double postImpactDt = -1.0;
            if (hitArcSurface)
            {
                res.ImpactWarning = 1;
                res.ImpactKind = FiniteImpactKind.BurnArcSurface;
                res.ImpactPos = arcImpactPos;
                res.HasImpactPoint = 1;
            }
            else if (willPassPostPe && post.PeR < bodyR)
            {
                res.ImpactWarning = 1;
                res.ImpactKind = FiniteImpactKind.PostBurnSurface;
                double rBurnout = math.length(pos);
                if (rBurnout <= bodyR)
                {
                    res.ImpactPos = pos;
                    res.HasImpactPoint = 1;
                    postImpactDt = 0.0;
                }
                else if (post.Eccentricity > 1e-6)
                {
                    double taSurface = ConicMath.TrueAnomalyAtRadius(in post, bodyR);
                    // Inbound crossing occurs at negative true anomaly (-taSurface)
                    double taImpact = -taSurface;
                    double dtImpact = ConicMath.GetDTforTrueAnomalyAtUT(in post, taImpact, res.BurnEndUT);
                    if (post.Eccentricity < 1.0 && dtImpact < 0.0)
                        dtImpact += post.Period;
                    if (dtImpact > 0.0 && math.isfinite(dtImpact))
                    {
                        postImpactDt = dtImpact;
                        res.ImpactPos = ConicMath.GetOrbitFramePositionAtUT(in post, res.BurnEndUT + dtImpact);
                        res.HasImpactPoint = 1;
                    }
                    else
                    {
                        res.ImpactPos = ConicMath.GetOrbitFramePositionFromTrueAnomaly(in post, taImpact);
                        res.HasImpactPoint = 1;
                    }
                }
            }

            double atmoR = bodyR + math.max(0.0, req.BodyAtmosphereDepth);
            res.EntersAtmosphere = (req.BodyAtmosphereDepth > 1.0 &&
                (minArcR < atmoR || (willPassPostPe && post.PeR < atmoR)))
                ? (byte)1
                : (byte)0;

            // Compute effective gravity/steering loss vs impulsive burn at NodeUT
            double rNodeMag = math.length(rNode);
            double vImpMag = math.length(vNode + dvWorldImp);
            double eAct = 0.5 * math.lengthsq(vel) - req.BodyMu / math.length(pos);
            double vEqSq = 2.0 * (eAct + req.BodyMu / rNodeMag);
            if (vEqSq > 0.0)
            {
                double vEq = math.sqrt(vEqSq);
                res.GravityLossDv = math.max(0.0, vImpMag - vEq);
            }
            else
            {
                res.GravityLossDv = 0.0;
            }

            // Sample post-burn finite orbit points using curvature-balanced anomaly spacing
            // (eliminates polygonal periapsis chords on high-eccentricity RSS transfers!)
            if (outPostOrbitPoints != null && req.MaxPostOrbitPoints >= 8)
            {
                int nPts = req.MaxPostOrbitPoints;
                double tStart = res.BurnEndUT;
                double tEnd;
                if (postImpactDt > 1.0)
                {
                    tEnd = tStart + postImpactDt;
                }
                else if (closedInsideSoi)
                {
                    tEnd = tStart + post.Period;
                }
                else
                {
                    double targetR = math.isinf(req.BodySoi) ? math.max(math.length(pos) * 5.0, bodyR * 20.0) : req.BodySoi;
                    double taExit = ConicMath.TrueAnomalyAtRadius(in post, targetR);
                    double dtExit = ConicMath.GetDTforTrueAnomaly(in post, taExit, 0.0);
                    if (dtExit <= 0.0 || !math.isfinite(dtExit))
                        dtExit = post.Eccentricity < 1.0 ? post.Period : (10.0 / math.max(1e-12, post.MeanMotion));
                    tEnd = tStart + dtExit;
                }

                res.PostOrbitPointCount = ConicMath.SampleOrbitArc(in post, tStart, tEnd, outPostOrbitPoints, nPts);
            }
        }

        /// <summary>
        /// Iterative Burst shooting compensator: adjusts (NodeUT, NodeDeltaV) so that the actual
        /// multi-stage RK4 finite burn produces the SAME specific energy, orbital plane, and
        /// apsis/asymptote direction as the intended impulsive maneuver node!
        /// </summary>
        private static void CompensateFiniteBurnCore(
            in FiniteBurnRequest req,
            BurnStageSpec* stages,
            int stageCount,
            out FiniteBurnCompensateResult res)
        {
            res = default;
            double dvMag0 = math.length(req.NodeDeltaV);
            if (dvMag0 <= 1e-3 || stages == null || stageCount <= 0)
            {
                res.CompensatedDeltaV = req.NodeDeltaV;
                res.CompensatedUT = req.NodeUT;
                res.Converged = 1;
                return;
            }

            // Target impulsive post-burn orbit
            ConicMath.ApplyManeuverDeltaV(in req.PreBurnOrbit, req.NodeUT, req.NodeDeltaV, out ConicOrbitData impOrbit);
            double targetEnergy = -req.BodyMu / (2.0 * impOrbit.SemiMajorAxis);
            double3 targetH = impOrbit.FrameZ;
            double3 targetDir = GetCharacteristicDirection(in impOrbit);

            double3 curDv = req.NodeDeltaV;
            double curUT = req.NodeUT;
            double nPre = math.max(1e-9, req.PreBurnOrbit.MeanMotion);

            FiniteBurnResult sim = default;
            double energyRelErr = 1.0;
            double dirAngleRad = 1.0;

            const int maxIter = 12;
            int iter;
            for (iter = 0; iter < maxIter; iter++)
            {
                FiniteBurnRequest trial = req;
                trial.NodeDeltaV = curDv;
                trial.NodeUT = curUT;
                trial.Rk4Steps = 80;
                trial.MaxArcPoints = 0;
                trial.MaxPostOrbitPoints = 0;

                SimulateFiniteBurnCore(in trial, stages, stageCount, null, null, out sim);

                double actEnergy = -req.BodyMu / (2.0 * sim.PostBurnOrbit.SemiMajorAxis);
                energyRelErr = math.abs(actEnergy - targetEnergy) / math.max(1.0, math.abs(targetEnergy));

                double3 actDir = GetCharacteristicDirection(in sim.PostBurnOrbit);
                // Signed rotation error around orbital normal (+ means actual is ahead of target -> burn earlier)
                double sinAng = math.dot(math.cross(targetDir, actDir), targetH);
                double cosAng = math.dot(targetDir, actDir);
                double phaseErr = math.atan2(sinAng, cosAng);
                dirAngleRad = math.abs(phaseErr);

                // Plane inclination error
                double3 hCross = math.cross(sim.PostBurnOrbit.FrameZ, targetH);
                double planeAngle = math.length(hCross);

                if (energyRelErr < 1e-4 && dirAngleRad < 0.002 && planeAngle < 0.002)
                {
                    res.Converged = 1;
                    break;
                }

                // 1) Correct specific energy via magnitude scaling (damped vis-viva correction)
                ConicMath.GetOrbitFramePosVelAtUT(in req.PreBurnOrbit, curUT, out double3 rCur, out double3 vCur);
                double vEndSq = 2.0 * (actEnergy + req.BodyMu / math.length(rCur));
                double vTgtSq = 2.0 * (targetEnergy + req.BodyMu / math.length(rCur));
                if (vEndSq > 0.0 && vTgtSq > 0.0)
                {
                    double dvAdjust = math.clamp((math.sqrt(vTgtSq) - math.sqrt(vEndSq)) * 0.85, -dvMag0 * 0.25, dvMag0 * 0.25);
                    double curMag = math.length(curDv);
                    if (curMag > 1e-3)
                        curDv *= math.max(0.1, (curMag + dvAdjust) / curMag);
                }

                // 2) Correct phase angle via UT shift
                double dtShift = math.clamp(-phaseErr / nPre * 0.75, -1800.0, 1800.0);
                curUT += dtShift;

                // 3) Correct tiny out-of-plane drift via Normal component
                if (planeAngle > 1e-4)
                {
                    double vCurMag = math.length(vCur);
                    double normalSign = math.dot(hCross, ConicMath.SafeNormalize(rCur)) >= 0.0 ? 1.0 : -1.0;
                    curDv.y += math.clamp(normalSign * planeAngle * vCurMag * 0.35, -100.0, 100.0);
                }
            }

            res.CompensatedDeltaV = curDv;
            res.CompensatedUT = curUT;
            res.ResidualSmaRelError = energyRelErr;
            res.ResidualAngleDeg = dirAngleRad * ConicMath.Rad2Deg;
            res.GravityLossDv = sim.GravityLossDv;
            res.PreBurnTime = sim.PreBurnTime;
            res.TotalBurnTime = sim.TotalBurnTime;
            res.IterationsUsed = iter + 1;
            if (energyRelErr < 5e-3 && dirAngleRad < 0.02)
                res.Converged = 1;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static double3 GetCharacteristicDirection(in ConicOrbitData o)
        {
            if (o.Eccentricity > 1.05)
            {
                // Outgoing hyperbolic asymptote direction in OrbitFrame
                double cosNuInf = -1.0 / o.Eccentricity;
                double sinNuInf = math.sqrt(math.max(0.0, 1.0 - cosNuInf * cosNuInf));
                return ConicMath.SafeNormalize(o.FrameX * cosNuInf + o.FrameY * sinNuInf);
            }
            // Elliptical apoapsis direction (-FrameX)
            return -o.FrameX;
        }

        // ==================== AUTO PERIAPSIS-KICK SPLITTER ====================

        private static int SplitPeriapsisKicksCore(
            in PeKickRequest req,
            BurnStageSpec* stages,
            int stageCount,
            PeKickNodeResult* outNodes,
            int maxNodes)
        {
            if (outNodes == null || maxNodes < 2 || req.PreBurnOrbit.Eccentricity >= 1.0)
                return 0;

            double totalDv = math.length(req.EjectionDeltaV);
            if (totalDv <= 10.0)
                return 0;

            // Determine kick count K in [2..min(6, maxNodes)]
            int capK = math.min(6, maxNodes);
            int K;
            if (req.DesiredKickCount >= 2)
            {
                K = math.clamp(req.DesiredKickCount, 2, capK);
            }
            else
            {
                double totalBurnT = ComputeDurationForDeltaV(stages, stageCount, totalDv, out _, out _);
                double maxSec = math.max(30.0, req.MaxBurnSecPerKick);
                K = math.clamp((int)math.ceil(totalBurnT / maxSec), 2, capK);
            }

            // Compute orbital state at the original ejection node
            ConicMath.GetOrbitFramePosVelAtUT(in req.PreBurnOrbit, req.EjectionUT, out double3 r0, out double3 v0);
            double r0Mag = math.length(r0);
            double v0Mag = math.length(v0);
            double mu = req.PreBurnOrbit.GravParameter;
            double soi = req.PreBurnOrbit.ReferenceBodySoi;

            // Cap maximum cumulative preparatory dV so intermediate orbits stay safely inside 50% SOI
            // (and never accidentally escape before the final ejection kick!)
            double maxSafeAp = math.isinf(soi) ? r0Mag * 80.0 : math.max(r0Mag * 2.5, soi * 0.45);
            double maxPrepSma = 0.5 * (r0Mag + maxSafeAp);
            double vMaxPrep = math.sqrt(math.max(0.0, mu * (2.0 / r0Mag - 1.0 / maxPrepSma)));
            double maxTotalPrepDv = math.max(0.0, vMaxPrep - v0Mag);

            // Only split prograde component across kicks; put radial/normal on the final ejection kick
            // (or small proportional share if total prograde is modest)
            double proTotal = req.EjectionDeltaV.z;
            if (proTotal <= 10.0)
                return 0;

            // Target preparatory prograde dV = min(proTotal * (K-1)/K, maxTotalPrepDv)
            double targetPrepTotal = math.min(proTotal * ((double)(K - 1) / (double)K), maxTotalPrepDv);
            double prepDvPerKick = targetPrepTotal / (double)(K - 1);
            double finalProDv = proTotal - targetPrepTotal;

            // Simulate stage fuel consumption progressively across kicks to get accurate per-kick burn durations
            BurnStageSpec* remStages = stackalloc BurnStageSpec[16];
            int stCount = math.min(stageCount, 16);
            for (int i = 0; i < stCount; i++)
                remStages[i] = stages[i];

            double* kickDvs = stackalloc double[6];
            double* kickDurs = stackalloc double[6];
            double* postPeriods = stackalloc double[6];
            double* postApRs = stackalloc double[6];

            double curSpeed = v0Mag;
            for (int i = 0; i < K; i++)
            {
                bool isLast = (i == K - 1);
                double3 dvVec = isLast
                    ? new double3(req.EjectionDeltaV.x, req.EjectionDeltaV.y, finalProDv)
                    : new double3(0.0, 0.0, prepDvPerKick);

                double dvMag = math.length(dvVec);
                kickDvs[i] = dvMag;
                kickDurs[i] = ConsumeStagesForDeltaV(remStages, stCount, dvMag);

                if (!isLast)
                {
                    curSpeed += prepDvPerKick;
                    double energy = 0.5 * curSpeed * curSpeed - mu / r0Mag;
                    double sma = -mu / (2.0 * energy);
                    double period = ConicMath.TwoPI * math.sqrt(sma * sma * sma / mu);
                    postPeriods[i] = period;
                    postApRs[i] = 2.0 * sma - r0Mag;
                }
                else
                {
                    ConicMath.ApplyManeuverDeltaV(in req.PreBurnOrbit, req.EjectionUT, req.EjectionDeltaV, out ConicOrbitData fin);
                    postPeriods[i] = fin.Period;
                    postApRs[i] = fin.ApR;
                }
            }

            // Work backward from EjectionUT so Kick K fires EXACTLY at the ejection window!
            double* kickUTs = stackalloc double[6];
            kickUTs[K - 1] = req.EjectionUT;
            for (int i = K - 2; i >= 0; i--)
                kickUTs[i] = kickUTs[i + 1] - postPeriods[i];

            // If Kick 0 ended up in the past (before NowUT + 120s), shift forward by integer parking orbits
            double minFirstUT = req.NowUT + 120.0;
            if (kickUTs[0] < minFirstUT && req.PreBurnOrbit.Period > 0.0)
            {
                double shiftOrbits = math.ceil((minFirstUT - kickUTs[0]) / req.PreBurnOrbit.Period);
                double shiftSec = shiftOrbits * req.PreBurnOrbit.Period;
                for (int i = 0; i < K; i++)
                    kickUTs[i] += shiftSec;
            }

            for (int i = 0; i < K; i++)
            {
                bool isLast = (i == K - 1);
                outNodes[i] = new PeKickNodeResult
                {
                    UT = kickUTs[i],
                    DeltaV = isLast
                        ? new double3(req.EjectionDeltaV.x, req.EjectionDeltaV.y, finalProDv)
                        : new double3(0.0, 0.0, prepDvPerKick),
                    BurnDurationSec = kickDurs[i],
                    PostKickPeriod = postPeriods[i],
                    PostKickApA = postApRs[i]
                };
            }

            return K;
        }

        public static double ConsumeStagesForDeltaV(BurnStageSpec* stages, int stageCount, double targetDv)
        {
            double remDv = targetDv;
            double totalT = 0.0;
            for (int i = 0; i < stageCount && remDv > 1e-9; i++)
            {
                ref BurnStageSpec st = ref stages[i];
                double effDur = GetEffectiveStageBurnDuration(in st);
                if (effDur <= 0.0 || st.StageDeltaV <= 1e-9)
                    continue;

                if (st.StageDeltaV >= remDv)
                {
                    if (st.MassFlowKgPerSec > 0.0)
                    {
                        double ve = st.ThrustNewtons / st.MassFlowKgPerSec;
                        double mEnd = st.StartMassKg * math.exp(-remDv / ve);
                        double dt = math.clamp((st.StartMassKg - mEnd) / st.MassFlowKgPerSec, 0.0, effDur);
                        totalT += dt;
                        st.StartMassKg = math.max(st.DryMassKg, mEnd);
                        st.BurnDurationSec = math.max(0.0, effDur - dt);
                    }
                    else
                    {
                        double dt = math.min(effDur, remDv / (st.ThrustNewtons / st.StartMassKg));
                        totalT += dt;
                        st.BurnDurationSec = math.max(0.0, effDur - dt);
                    }
                    st.StageDeltaV -= remDv;
                    return totalT;
                }

                totalT += effDur;
                remDv -= st.StageDeltaV;
                st.StartMassKg = st.DryMassKg;
                st.StageDeltaV = 0.0;
                st.BurnDurationSec = 0.0;
            }
            return totalT;
        }
    }
}
