using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using AOT;
using Unity.Burst;
using Unity.Mathematics;

namespace MoarConics.Burst
{
    /// <summary>
    /// Burst LLVM-12 AVX2 multi-SOI Nelder-Mead maneuver node optimizer supporting:
    /// 1) Fine-Tune Encounter (Target Pe altitude + Inclination + minimum dV)
    /// 2) Apollo Free-Return Trajectory (Planet -> Moon Flyby -> Planet Reentry Pe)
    /// 3) Gravity-Assist / Moon-Tour Chain (TCM tuning Body A -> Body B)
    /// Executes 150-300 full multi-SOI patch evaluations in ~1-3 ms with zero GC.
    /// </summary>
    [BurstCompile]
    public static unsafe class ManeuverOptimizerBurst
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void OptimizeManeuverDelegate(
            ManeuverOptimizeRequest* req,
            BodyHierarchyNode* bodies,
            int bodyCount,
            int* childIndices,
            int childIndexCount,
            byte* scratch64KB,
            ManeuverOptimizeResult* result);

        private static bool initialized;
        private static readonly object initLock = new object();
        private static bool burstActive;
        private static FunctionPointer<OptimizeManeuverDelegate> optimizeFn;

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
                        optimizeFn = BurstCompiler.CompileFunctionPointer<OptimizeManeuverDelegate>(OptimizeManeuverImpl);
                        burstActive = optimizeFn.IsCreated;
                    }
                }
                catch
                {
                    burstActive = false;
                }
                initialized = true;
            }
        }

        public static void OptimizeManeuver(
            in ManeuverOptimizeRequest req,
            BodyHierarchyNode* bodies,
            int bodyCount,
            int* childIndices,
            int childIndexCount,
            byte* scratch64KB,
            out ManeuverOptimizeResult result)
        {
            EnsureInitialized();
            ManeuverOptimizeRequest lr = req;
            ManeuverOptimizeResult lo = default;
            if (burstActive)
                optimizeFn.Invoke(&lr, bodies, bodyCount, childIndices, childIndexCount, scratch64KB, &lo);
            else
                OptimizeManeuverImpl(&lr, bodies, bodyCount, childIndices, childIndexCount, scratch64KB, &lo);
            result = lo;
        }

        [BurstCompile]
        [MonoPInvokeCallback(typeof(OptimizeManeuverDelegate))]
        private static void OptimizeManeuverImpl(
            ManeuverOptimizeRequest* req,
            BodyHierarchyNode* bodies,
            int bodyCount,
            int* childIndices,
            int childIndexCount,
            byte* scratch64KB,
            ManeuverOptimizeResult* result)
        {
            OptimizeManeuverCore(in *req, bodies, bodyCount, childIndices, childIndexCount, scratch64KB, out *result);
        }

        private struct ChainEval
        {
            public double Cost;
            public double PrimaryPeA;
            public double PrimaryIncDeg;
            public double SecondaryPeA;
            public double PrimaryMissDist;
            public double SecondaryMissDist;
            public byte HitPrimary;
            public byte HitSecondary;
        }

        private static double QuickMinSeparation(in ConicOrbitData vessel, in ConicOrbitData target, double startUT, double endUT)
        {
            if (math.isinf(endUT) || endUT <= startUT)
            {
                double span = vessel.Eccentricity < 1.0 ? vessel.Period : (10.0 / math.max(1e-12, vessel.MeanMotion));
                endUT = startUT + span;
            }

            const int samples = 24;
            double dt = (endUT - startUT) / samples;
            double bestT = startUT;
            double bestSq = double.MaxValue;
            for (int i = 0; i <= samples; i++)
            {
                double t = startUT + i * dt;
                double3 d = ConicMath.GetOrbitFramePositionAtUT(in vessel, t) - ConicMath.GetOrbitFramePositionAtUT(in target, t);
                double sq = math.lengthsq(d);
                if (sq < bestSq)
                {
                    bestSq = sq;
                    bestT = t;
                }
            }

            // Refine with golden section inside [bestT - dt, bestT + dt]
            double a = math.max(startUT, bestT - dt);
            double b = math.min(endUT, bestT + dt);
            const double invPhi = 0.6180339887498949;
            double c = b - (b - a) * invPhi;
            double dT = a + (b - a) * invPhi;
            double fc = math.lengthsq(ConicMath.GetOrbitFramePositionAtUT(in vessel, c) - ConicMath.GetOrbitFramePositionAtUT(in target, c));
            double fd = math.lengthsq(ConicMath.GetOrbitFramePositionAtUT(in vessel, dT) - ConicMath.GetOrbitFramePositionAtUT(in target, dT));

            for (int iter = 0; iter < 16; iter++)
            {
                if (fc < fd)
                {
                    b = dT;
                    dT = c;
                    fd = fc;
                    c = b - (b - a) * invPhi;
                    fc = math.lengthsq(ConicMath.GetOrbitFramePositionAtUT(in vessel, c) - ConicMath.GetOrbitFramePositionAtUT(in target, c));
                }
                else
                {
                    a = c;
                    c = dT;
                    fc = fd;
                    dT = a + (b - a) * invPhi;
                    fd = math.lengthsq(ConicMath.GetOrbitFramePositionAtUT(in vessel, dT) - ConicMath.GetOrbitFramePositionAtUT(in target, dT));
                }
            }

            double minSq = math.min(bestSq, math.min(fc, fd));
            return math.sqrt(math.max(0.0, minSq));
        }

        private static ChainEval EvaluateCandidate(
            in ManeuverOptimizeRequest req,
            BodyHierarchyNode* bodies,
            int bodyCount,
            int* childIndices,
            int childIndexCount,
            byte* scratch64KB,
            double3 dv,
            double ut)
        {
            ChainEval ev = default;
            ev.PrimaryMissDist = double.MaxValue;
            ev.SecondaryMissDist = double.MaxValue;

            if (req.StartBodyIdx < 0 || req.StartBodyIdx >= bodyCount ||
                req.PrimaryTargetBodyIdx < 0 || req.PrimaryTargetBodyIdx >= bodyCount)
            {
                ev.Cost = 1e18;
                return ev;
            }

            ConicMath.ApplyManeuverDeltaV(in req.PreBurnOrbit, ut, dv, out ConicOrbitData curOrbit);
            if (!math.isfinite(curOrbit.SemiMajorAxis) || !math.isfinite(curOrbit.Eccentricity))
            {
                ev.Cost = 1e18;
                return ev;
            }

            int curBodyIdx = req.StartBodyIdx;
            double curStartUT = ut;
            double curEndUT = curOrbit.Eccentricity < 1.0 ? curStartUT + curOrbit.Period : double.PositiveInfinity;

            SiblingBodyData* sibs = stackalloc SiblingBodyData[32];
            int maxPatches = math.clamp(req.MaxPatches, 1, 6);

            int primParent = bodies[req.PrimaryTargetBodyIdx].ParentIndex;
            int secParent = (req.SecondaryTargetBodyIdx >= 0 && req.SecondaryTargetBodyIdx < bodyCount)
                ? bodies[req.SecondaryTargetBodyIdx].ParentIndex
                : -1;

            for (int patch = 0; patch < maxPatches; patch++)
            {
                BodyHierarchyNode curBody = bodies[curBodyIdx];
                int childCount = math.min(curBody.ChildCount, 32);
                int firstOff = curBody.FirstChildOffset;

                for (int i = 0; i < childCount; i++)
                {
                    int childIdx = childIndices[firstOff + i];
                    BodyHierarchyNode cb = bodies[childIdx];
                    sibs[i] = new SiblingBodyData
                    {
                        Orbit = cb.Orbit,
                        SphereOfInfluence = cb.SphereOfInfluence,
                        BodyIndex = childIdx,
                        IsTargetBody = (childIdx == req.PrimaryTargetBodyIdx || childIdx == req.SecondaryTargetBodyIdx) ? (byte)1 : (byte)0
                    };
                }

                CalculatePatchInput patchInp = new CalculatePatchInput
                {
                    Primary = curOrbit,
                    StartEpoch = curStartUT,
                    StartUT = curStartUT,
                    EndUT = curEndUT,
                    OuterReaches = 1e20,
                    Epsilon = 1e-3,
                    MaxGeoIterations = 25,
                    MaxTimeIterations = 45,
                    UseBspSoi = req.UseBspSoi,
                    AlwaysShowTargetMarkers = 1,
                    DisableEscapeCheck = 0,
                    IsBackground = 1,
                    HasTargetBody = 1,
                    HasParentBody = curBody.ParentIndex >= 0 ? (byte)1 : (byte)0,
                    HasAnyOtherCelestialBody = childCount > 0 ? (byte)1 : (byte)0
                };

                OrbitSolverBurstKernels.CalculatePatchCore(in patchInp, sibs, childCount, out CalculatePatchOutput po, scratch64KB);

                // Smooth miss-distance tracking when in the target's parent SOI
                if (ev.HitPrimary == 0 && curBodyIdx == primParent)
                {
                    double miss = QuickMinSeparation(in curOrbit, in bodies[req.PrimaryTargetBodyIdx].Orbit, curStartUT, po.EndUT);
                    if (miss < ev.PrimaryMissDist)
                        ev.PrimaryMissDist = miss;
                }
                if (ev.HitPrimary != 0 && ev.HitSecondary == 0 && req.GoalMode == OptimizeGoalCode.GravityAssistChain && curBodyIdx == secParent)
                {
                    double miss = QuickMinSeparation(in curOrbit, in bodies[req.SecondaryTargetBodyIdx].Orbit, curStartUT, po.EndUT);
                    if (miss < ev.SecondaryMissDist)
                        ev.SecondaryMissDist = miss;
                }

                if (po.PatchEndTransition == PatchTransitionCode.Encounter &&
                    po.EncounterSiblingIndex >= 0 && po.EncounterSiblingIndex < childCount)
                {
                    int nextBodyIdx = sibs[po.EncounterSiblingIndex].BodyIndex;
                    double tSoi = po.EndUT;
                    ConicMath.GetOrbitFramePosVelAtUT(in curOrbit, tSoi, out double3 pPos, out double3 pVel);
                    ConicMath.GetOrbitFramePosVelAtUT(in bodies[nextBodyIdx].Orbit, tSoi, out double3 cPos, out double3 cVel);

                    curOrbit = ConicMath.BuildOrbitFromFixedState(
                        pPos - cPos,
                        pVel - cVel,
                        bodies[nextBodyIdx].GravParameter,
                        bodies[nextBodyIdx].SphereOfInfluence,
                        tSoi);
                    curBodyIdx = nextBodyIdx;
                    curStartUT = tSoi;
                    curEndUT = curOrbit.Eccentricity < 1.0 ? curStartUT + curOrbit.Period : double.PositiveInfinity;

                    if (nextBodyIdx == req.PrimaryTargetBodyIdx && ev.HitPrimary == 0)
                    {
                        ev.HitPrimary = 1;
                        ev.PrimaryPeA = curOrbit.PeR - bodies[nextBodyIdx].Radius;
                        ev.PrimaryIncDeg = ConicMath.GetInclinationDeg(in curOrbit);
                        ev.PrimaryMissDist = 0.0;

                        if (req.GoalMode == OptimizeGoalCode.FineTuneEncounter)
                            break;
                    }
                    else if (nextBodyIdx == req.SecondaryTargetBodyIdx && ev.HitPrimary != 0 && ev.HitSecondary == 0)
                    {
                        ev.HitSecondary = 1;
                        ev.SecondaryPeA = curOrbit.PeR - bodies[nextBodyIdx].Radius;
                        ev.SecondaryMissDist = 0.0;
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
                        pPos + bPos,
                        pVel + bVel,
                        bodies[parentIdx].GravParameter,
                        bodies[parentIdx].SphereOfInfluence,
                        tEsc);
                    curBodyIdx = parentIdx;
                    curStartUT = tEsc;
                    curEndUT = curOrbit.Eccentricity < 1.0 ? curStartUT + curOrbit.Period : double.PositiveInfinity;

                    if (req.GoalMode == OptimizeGoalCode.FreeReturn && ev.HitPrimary != 0 && parentIdx == req.SecondaryTargetBodyIdx)
                    {
                        ev.HitSecondary = 1;
                        ev.SecondaryPeA = curOrbit.PeR - bodies[parentIdx].Radius;
                        ev.SecondaryMissDist = 0.0;
                        break;
                    }
                }
                else
                {
                    break;
                }
            }

            // Compute smooth continuous objective cost
            BodyHierarchyNode primBody = bodies[req.PrimaryTargetBodyIdx];
            double primScale = math.max(1e4, primBody.Radius * 0.1);
            double cost = 0.0;

            if (ev.HitPrimary == 0)
            {
                double missNorm = ev.PrimaryMissDist < 1e30
                    ? ev.PrimaryMissDist / math.max(1e3, primBody.SphereOfInfluence)
                    : 1e6;
                cost = 1e6 + missNorm * 2000.0;
            }
            else
            {
                double peErr = (ev.PrimaryPeA - req.TargetPeAltitude) / primScale;
                cost += peErr * peErr * 100.0;

                if (ev.PrimaryPeA < 0.0 && req.TargetPeAltitude >= 0.0)
                {
                    double crashPen = -ev.PrimaryPeA / math.max(1e3, primBody.Radius);
                    cost += 2000.0 * (1.0 + crashPen * crashPen);
                }

                if (req.OptimizeInclination != 0)
                {
                    double incErr = (ev.PrimaryIncDeg - req.TargetInclinationDeg) / 5.0;
                    cost += incErr * incErr * 25.0;
                }

                if (req.GoalMode == OptimizeGoalCode.FreeReturn && req.SecondaryTargetBodyIdx >= 0 && req.SecondaryTargetBodyIdx < bodyCount)
                {
                    BodyHierarchyNode retBody = bodies[req.SecondaryTargetBodyIdx];
                    if (ev.HitSecondary == 0)
                    {
                        cost += 5e4;
                    }
                    else
                    {
                        double retScale = math.max(1e4, retBody.Radius * 0.05);
                        double retErr = (ev.SecondaryPeA - req.ReturnPeAltitude) / retScale;
                        cost += retErr * retErr * 200.0;
                    }
                }
                else if (req.GoalMode == OptimizeGoalCode.GravityAssistChain && req.SecondaryTargetBodyIdx >= 0 && req.SecondaryTargetBodyIdx < bodyCount)
                {
                    BodyHierarchyNode secBody = bodies[req.SecondaryTargetBodyIdx];
                    if (ev.HitSecondary == 0)
                    {
                        double secMissNorm = ev.SecondaryMissDist < 1e30
                            ? ev.SecondaryMissDist / math.max(1e3, secBody.SphereOfInfluence)
                            : 1e5;
                        cost += 5e4 + secMissNorm * 1000.0;
                    }
                    else
                    {
                        double secScale = math.max(1e4, secBody.Radius * 0.1);
                        double secErr = (ev.SecondaryPeA - req.ReturnPeAltitude) / secScale;
                        cost += secErr * secErr * 100.0;
                    }
                }
            }

            // Soft regularization favoring minimal extra delta-V change from initial node
            double dvDiffSq = math.lengthsq(dv - req.InitialDeltaV);
            cost += req.DvPenaltyWeight * dvDiffSq * 1e-6;

            ev.Cost = cost;
            return ev;
        }

        private static void RunNelderMeadPass(
            in ManeuverOptimizeRequest req,
            BodyHierarchyNode* bodies,
            int bodyCount,
            int* childIndices,
            int childIndexCount,
            byte* scratch64KB,
            int dim,
            int maxIter,
            double stepDv,
            double stepUT,
            ref double4 bestVec,
            ref ChainEval bestEval,
            ref int totalIters)
        {
            // Max 4D simplex -> 5 vertices
            double4* v = stackalloc double4[5];
            double* f = stackalloc double[5];
            ChainEval* evs = stackalloc ChainEval[5];

            int nVerts = dim + 1;
            v[0] = bestVec;
            evs[0] = bestEval;
            f[0] = bestEval.Cost;

            for (int i = 0; i < dim; i++)
            {
                double4 p = bestVec;
                if (i == 0) p.x += stepDv;
                else if (i == 1) p.y += stepDv;
                else if (i == 2) p.z += stepDv;
                else p.w = math.clamp(p.w + stepUT, req.MinUT, req.MaxUT);

                v[i + 1] = p;
                evs[i + 1] = EvaluateCandidate(in req, bodies, bodyCount, childIndices, childIndexCount, scratch64KB, p.xyz, p.w);
                f[i + 1] = evs[i + 1].Cost;
                totalIters++;
            }

            const double alpha = 1.0;
            const double gamma = 2.0;
            const double rho = 0.5;
            const double sigma = 0.5;

            for (int iter = 0; iter < maxIter; iter++)
            {
                // Insertion sort vertices ascending by f
                for (int i = 1; i < nVerts; i++)
                {
                    double fi = f[i];
                    double4 vi = v[i];
                    ChainEval ei = evs[i];
                    int j = i - 1;
                    while (j >= 0 && f[j] > fi)
                    {
                        f[j + 1] = f[j];
                        v[j + 1] = v[j];
                        evs[j + 1] = evs[j];
                        j--;
                    }
                    f[j + 1] = fi;
                    v[j + 1] = vi;
                    evs[j + 1] = ei;
                }

                if (f[0] < bestEval.Cost)
                {
                    bestVec = v[0];
                    bestEval = evs[0];
                }

                // Convergence check
                if (f[0] < 1e-4 && (f[dim] - f[0]) < 1e-5)
                    break;

                // Centroid of all vertices except worst
                double4 centroid = double4.zero;
                for (int i = 0; i < dim; i++)
                    centroid += v[i];
                centroid /= (double)dim;

                // Reflection
                double4 xr = centroid + alpha * (centroid - v[dim]);
                xr.w = math.clamp(xr.w, req.MinUT, req.MaxUT);
                ChainEval er = EvaluateCandidate(in req, bodies, bodyCount, childIndices, childIndexCount, scratch64KB, xr.xyz, xr.w);
                totalIters++;

                if (er.Cost >= f[0] && er.Cost < f[dim - 1])
                {
                    v[dim] = xr; f[dim] = er.Cost; evs[dim] = er;
                    continue;
                }

                if (er.Cost < f[0])
                {
                    // Expansion
                    double4 xe = centroid + gamma * (xr - centroid);
                    xe.w = math.clamp(xe.w, req.MinUT, req.MaxUT);
                    ChainEval ee = EvaluateCandidate(in req, bodies, bodyCount, childIndices, childIndexCount, scratch64KB, xe.xyz, xe.w);
                    totalIters++;

                    if (ee.Cost < er.Cost)
                    {
                        v[dim] = xe; f[dim] = ee.Cost; evs[dim] = ee;
                    }
                    else
                    {
                        v[dim] = xr; f[dim] = er.Cost; evs[dim] = er;
                    }
                    continue;
                }

                // Contraction
                double4 xc = er.Cost < f[dim]
                    ? centroid + rho * (xr - centroid)
                    : centroid + rho * (v[dim] - centroid);
                xc.w = math.clamp(xc.w, req.MinUT, req.MaxUT);
                ChainEval ec = EvaluateCandidate(in req, bodies, bodyCount, childIndices, childIndexCount, scratch64KB, xc.xyz, xc.w);
                totalIters++;

                if (ec.Cost < math.min(er.Cost, f[dim]))
                {
                    v[dim] = xc; f[dim] = ec.Cost; evs[dim] = ec;
                    continue;
                }

                // Shrink toward best vertex
                for (int i = 1; i < nVerts; i++)
                {
                    v[i] = v[0] + sigma * (v[i] - v[0]);
                    v[i].w = math.clamp(v[i].w, req.MinUT, req.MaxUT);
                    evs[i] = EvaluateCandidate(in req, bodies, bodyCount, childIndices, childIndexCount, scratch64KB, v[i].xyz, v[i].w);
                    f[i] = evs[i].Cost;
                    totalIters++;
                }
            }

            // Final check
            for (int i = 0; i < nVerts; i++)
            {
                if (f[i] < bestEval.Cost)
                {
                    bestVec = v[i];
                    bestEval = evs[i];
                }
            }
        }

        private static void OptimizeManeuverCore(
            in ManeuverOptimizeRequest req,
            BodyHierarchyNode* bodies,
            int bodyCount,
            int* childIndices,
            int childIndexCount,
            byte* scratch64KB,
            out ManeuverOptimizeResult res)
        {
            res = default;
            int dim = req.OptimizeUT != 0 ? 4 : 3;
            int totalBudget = math.clamp(req.MaxIterations, 40, 600);
            int pass1Budget = (totalBudget * 2) / 3;
            int pass2Budget = totalBudget - pass1Budget;

            double4 bestVec = new double4(req.InitialDeltaV.x, req.InitialDeltaV.y, req.InitialDeltaV.z, math.clamp(req.InitialUT, req.MinUT, req.MaxUT));
            ChainEval bestEval = EvaluateCandidate(in req, bodies, bodyCount, childIndices, childIndexCount, scratch64KB, bestVec.xyz, bestVec.w);
            int totalIters = 1;

            double dvMag = math.length(req.InitialDeltaV);
            double period = req.PreBurnOrbit.Eccentricity < 1.0 ? req.PreBurnOrbit.Period : 3600.0;

            double stepDv1 = bestEval.HitPrimary != 0
                ? math.clamp(dvMag * 0.015, 1.5, 35.0)
                : math.clamp(dvMag * 0.08, 15.0, 180.0);
            double stepUT1 = bestEval.HitPrimary != 0
                ? math.clamp(period * 0.015, 15.0, 600.0)
                : math.clamp(period * 0.06, 60.0, 3600.0);

            RunNelderMeadPass(
                in req, bodies, bodyCount, childIndices, childIndexCount, scratch64KB,
                dim, pass1Budget, stepDv1, stepUT1, ref bestVec, ref bestEval, ref totalIters);

            // Second tight polish pass for meter-level Pe & inclination accuracy
            double stepDv2 = bestEval.HitPrimary != 0 ? 0.5 : 8.0;
            double stepUT2 = bestEval.HitPrimary != 0 ? 5.0 : 45.0;

            RunNelderMeadPass(
                in req, bodies, bodyCount, childIndices, childIndexCount, scratch64KB,
                dim, pass2Budget, stepDv2, stepUT2, ref bestVec, ref bestEval, ref totalIters);

            res.BestDeltaV = bestVec.xyz;
            res.BestUT = bestVec.w;
            res.AchievedPrimaryPeA = bestEval.PrimaryPeA;
            res.AchievedPrimaryIncDeg = bestEval.PrimaryIncDeg;
            res.AchievedSecondaryPeA = bestEval.SecondaryPeA;
            res.AchievedMissDistance = bestEval.HitPrimary != 0 ? 0.0 : bestEval.PrimaryMissDist;
            res.BestCost = bestEval.Cost;
            res.IterationsUsed = totalIters;
            res.HitPrimaryEncounter = bestEval.HitPrimary;
            res.HitSecondaryEncounter = bestEval.HitSecondary;
            res.Converged = (byte)(bestEval.HitPrimary != 0 && bestEval.Cost < 10.0 ? 1 : 0);
        }
    }
}
