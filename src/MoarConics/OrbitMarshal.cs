using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using MoarConics.Burst;
using Unity.Mathematics;

namespace MoarConics
{
    internal static unsafe class OrbitMarshal
    {
        private const double G0 = 9.80665;
        private const int ExtStageBufLen = 16;

        // Zero-GC reusable scratch arrays for optional external propulsion provider (e.g. VectorHUD VesselDeltaVProvider)
        private static readonly double[] ExtStartMassKg = new double[ExtStageBufLen];
        private static readonly double[] ExtDryMassKg = new double[ExtStageBufLen];
        private static readonly double[] ExtThrustN = new double[ExtStageBufLen];
        private static readonly double[] ExtIspVac = new double[ExtStageBufLen];
        private static readonly double[] ExtStageDv = new double[ExtStageBufLen];

        private static Func<Vessel, double[], double[], double[], double[], double[], int, int> externalStageProvider;

        public static bool HasExternalStageProvider => externalStageProvider != null;

        public static void SetExternalStageProvider(
            Func<Vessel, double[], double[], double[], double[], double[], int, int> provider)
        {
            externalStageProvider = provider;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static double3 ToDouble3(Vector3d v)
        {
            return new double3(v.x, v.y, v.z);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector3d ToVector3d(double3 v)
        {
            return new Vector3d(v.x, v.y, v.z);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static CelestialFrameData PackZup()
        {
            CelestialFrameData f;
            f.X = ToDouble3(Planetarium.Zup.X);
            f.Y = ToDouble3(Planetarium.Zup.Y);
            f.Z = ToDouble3(Planetarium.Zup.Z);
            return f;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ConicOrbitData PackOrbit(Orbit o)
        {
            ConicOrbitData d;
            CelestialBody body = o.referenceBody;
            double mu = body != null ? body.gravParameter : 0.0;
            double soi = body != null ? body.sphereOfInfluence : double.PositiveInfinity;
            double e = o.eccentricity;
            double sma = o.semiMajorAxis;
            double p = mu != 0.0 ? o.h.sqrMagnitude / mu : sma * (1.0 - e * e);
            double oneMinusE2Abs = Math.Abs(1.0 - e * e);

            d.Eccentricity = e;
            d.SemiMajorAxis = sma;
            d.Epoch = o.epoch;
            d.MeanAnomalyAtEpoch = o.meanAnomalyAtEpoch;
            d.MeanMotion = o.meanMotion;
            d.Period = o.period;
            d.ObT = o.ObT;
            d.ObTAtEpoch = o.ObTAtEpoch;
            d.TimeToPe = o.timeToPe;
            d.SemiLatusRectum = p;
            d.SemiMinorAxis = Math.Abs(sma) * Math.Sqrt(oneMinusE2Abs);
            d.SqrtMuOverP = (mu > 0.0 && p > 0.0) ? Math.Sqrt(mu / p) : 0.0;
            d.PeR = (1.0 - e) * sma;
            d.ApR = (1.0 + e) * sma;
            d.GravParameter = mu;
            d.ReferenceBodySoi = soi;
            d.FrameX = ToDouble3(o.OrbitFrame.X);
            d.FrameY = ToDouble3(o.OrbitFrame.Y);
            d.FrameZ = ToDouble3(o.OrbitFrame.Z);
            return d;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryBuildValidatedStage(
            double startMassKg,
            double dryMassKg,
            double thrustN,
            double isp,
            double dv,
            out BurnStageSpec spec)
        {
            spec = default;
            if (double.IsNaN(thrustN) || double.IsInfinity(thrustN) || thrustN <= 1e-3 ||
                double.IsNaN(isp) || double.IsInfinity(isp) || isp <= 1.0 ||
                double.IsNaN(startMassKg) || double.IsInfinity(startMassKg) || startMassKg <= 1e-3 ||
                double.IsNaN(dv) || double.IsInfinity(dv) || dv <= 1e-3)
                return false;

            double ve = isp * G0;
            double mdot = thrustN / ve;
            if (double.IsNaN(dryMassKg) || double.IsInfinity(dryMassKg) || dryMassKg <= 0.0 || dryMassKg >= startMassKg)
                dryMassKg = Math.Max(1.0, startMassKg * Math.Exp(-dv / ve));

            // Always derive full-vacuum-thrust burn duration from mass flow rather than stock
            // DeltaVStageInfo.stageBurnTime, which KSP 1.12.5 scales by 1/currentThrottle
            // whenever mainThrottle > 0 (up to 100,000 s on throttle ramp/low throttle).
            double propMassKg = Math.Max(0.0, startMassKg - dryMassKg);
            double burnT = mdot > 1e-9 ? (propMassKg / mdot) : 0.0;
            if (double.IsNaN(burnT) || double.IsInfinity(burnT) || burnT <= 1e-6)
                return false;

            double physMaxDv = ve * Math.Log(startMassKg / Math.Max(1e-6, dryMassKg));
            if (dv > physMaxDv)
                dv = physMaxDv;

            spec = new BurnStageSpec
            {
                StartMassKg = startMassKg,
                DryMassKg = dryMassKg,
                ThrustNewtons = thrustN,
                MassFlowKgPerSec = mdot,
                BurnDurationSec = burnT,
                StageDeltaV = dv
            };
            return true;
        }

        /// <summary>
        /// Extracts active and upcoming propulsion stages in SI units (kg, N, kg/s):
        /// 1. Optional unified external stage provider (e.g. VectorHUD multi-backend MJ2/KER/Stock).
        /// 2. Stock <see cref="VesselDeltaV"/> multi-stage model (gated by IsReady &amp;&amp; !SimulationRunning).
        /// 3. Active/ignited <see cref="ModuleEngines"/> analytical fallback.
        /// Ordered from current burning stage downward to final upper stage.
        /// </summary>
        public static int PackVesselBurnStages(Vessel vessel, BurnStageSpec* outStages, int maxStages)
        {
            if (vessel == null || outStages == null || maxStages <= 0)
                return 0;

            int count = 0;

            // 1. Optional unified external propulsion source (0 B/frame GC, validated per stage)
            var ext = externalStageProvider;
            if (ext != null)
            {
                try
                {
                    int cap = Math.Min(maxStages, ExtStageBufLen);
                    int extCount = ext(vessel, ExtStartMassKg, ExtDryMassKg, ExtThrustN, ExtIspVac, ExtStageDv, cap);
                    if (extCount > 0)
                    {
                        int lim = Math.Min(extCount, cap);
                        for (int i = 0; i < lim && count < maxStages; i++)
                        {
                            if (TryBuildValidatedStage(ExtStartMassKg[i], ExtDryMassKg[i], ExtThrustN[i], ExtIspVac[i], ExtStageDv[i], out BurnStageSpec spec))
                                outStages[count++] = spec;
                        }
                        if (count > 0)
                            return count;
                    }
                }
                catch
                {
                    count = 0;
                }
            }

            // 2. Stock VesselDeltaV multi-stage model when ready and not mid-simulation
            VesselDeltaV vdv = vessel.VesselDeltaV;
            if (vdv != null && vdv.IsReady && !vdv.SimulationRunning && vdv.OperatingStageInfo != null && vdv.OperatingStageInfo.Count > 0)
            {
                List<DeltaVStageInfo> stages = vdv.OperatingStageInfo;
                // Collect stages sorted descending by stage number (current burning stage first)
                // Use small inline selection scan (typical vessel has <= 12 stages -> zero allocations!)
                int n = stages.Count;
                int lastPickedStage = int.MaxValue;
                for (int pick = 0; pick < n && count < maxStages; pick++)
                {
                    DeltaVStageInfo best = null;
                    int bestStageNum = int.MinValue;
                    for (int i = 0; i < n; i++)
                    {
                        DeltaVStageInfo st = stages[i];
                        if (st == null || st.stage >= lastPickedStage)
                            continue;
                        if (st.stage > bestStageNum)
                        {
                            bestStageNum = st.stage;
                            best = st;
                        }
                    }
                    if (best == null)
                        break;
                    lastPickedStage = bestStageNum;

                    if (TryBuildValidatedStage(
                        best.startMass * 1000.0,
                        best.endMass * 1000.0,
                        best.thrustVac * 1000.0,
                        best.ispVac,
                        best.deltaVinVac,
                        out BurnStageSpec spec))
                    {
                        outStages[count++] = spec;
                    }
                }

                if (count > 0)
                    return count;
            }

            // 3. Fallback: active/ignited ModuleEngines on the vessel (single equivalent stage)
            double totalMassKg = vessel.GetTotalMass() * 1000.0;
            if (totalMassKg <= 1.0)
                return 0;

            double sumThrustN = 0.0;
            double sumMdot = 0.0;
            List<Part> parts = vessel.parts;
            if (parts != null)
            {
                int pCount = parts.Count;
                for (int i = 0; i < pCount; i++)
                {
                    Part part = parts[i];
                    if (part == null)
                        continue;
                    PartModuleList mods = part.Modules;
                    int mCount = mods.Count;
                    for (int m = 0; m < mCount; m++)
                    {
                        ModuleEngines eng = mods[m] as ModuleEngines;
                        if (eng == null || !eng.EngineIgnited || eng.engineShutdown)
                            continue;
                        double thrN = eng.maxThrust * (eng.thrustPercentage * 0.01) * 1000.0;
                        double isp = eng.atmosphereCurve != null ? eng.atmosphereCurve.Evaluate(0f) : 300.0;
                        if (thrN > 1e-3 && isp > 1.0)
                        {
                            sumThrustN += thrN;
                            sumMdot += thrN / (isp * G0);
                        }
                    }
                }
            }

            if (sumThrustN > 1e-3 && sumMdot > 1e-6)
            {
                double ve = sumThrustN / sumMdot;
                // Conservative fallback fuel mass estimate (60% of wet mass)
                double dryMassKg = totalMassKg * 0.4;
                double dv = ve * Math.Log(totalMassKg / dryMassKg);
                double burnT = (totalMassKg - dryMassKg) / sumMdot;
                outStages[0] = new BurnStageSpec
                {
                    StartMassKg = totalMassKg,
                    DryMassKg = dryMassKg,
                    ThrustNewtons = sumThrustN,
                    MassFlowKgPerSec = sumMdot,
                    BurnDurationSec = burnT,
                    StageDeltaV = dv
                };
                return 1;
            }

            return 0;
        }

        /// <summary>
        /// Packs propulsion stages for maneuver node <paramref name="nodeIndex"/>, deducting
        /// propellant already committed to earlier maneuver nodes (0 .. nodeIndex - 1) so
        /// downstream burn durations, mass-weighted lead times, and fuel margins stay physically accurate.
        /// </summary>
        public static int PackVesselBurnStagesForNode(
            Vessel vessel,
            PatchedConicSolver solver,
            int nodeIndex,
            BurnStageSpec* outStages,
            int maxStages,
            out double availableDv)
        {
            availableDv = 0.0;
            int count = PackVesselBurnStages(vessel, outStages, maxStages);
            if (count <= 0)
                return 0;

            if (solver != null && solver.maneuverNodes != null && nodeIndex > 0)
            {
                int priorCount = Math.Min(nodeIndex, solver.maneuverNodes.Count);
                for (int i = 0; i < priorCount; i++)
                {
                    ManeuverNode prior = solver.maneuverNodes[i];
                    if (prior == null)
                        continue;

                    double priorDv;
                    if (i == 0 && vessel != null && vessel.orbit != null && ReferenceEquals(prior.patch, vessel.orbit) && prior.nextPatch != null)
                        priorDv = prior.GetBurnVector(vessel.orbit).magnitude;
                    else
                        priorDv = prior.DeltaV.magnitude;

                    if (priorDv > 1e-3 && !double.IsNaN(priorDv) && !double.IsInfinity(priorDv))
                        FiniteBurnBurst.ConsumeStagesForDeltaV(outStages, count, priorDv);
                }
            }

            availableDv = FiniteBurnBurst.ComputeTotalAvailableDeltaV(outStages, count);
            return count;
        }
    }
}
