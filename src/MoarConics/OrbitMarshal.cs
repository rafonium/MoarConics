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

        /// <summary>
        /// Extracts active and upcoming propulsion stages in SI units (kg, N, kg/s) from
        /// stock <see cref="VesselDeltaV"/>, with an automatic <see cref="ModuleEngines"/> fallback.
        /// Ordered from current stage downward to final upper stage.
        /// </summary>
        public static int PackVesselBurnStages(Vessel vessel, BurnStageSpec* outStages, int maxStages)
        {
            if (vessel == null || outStages == null || maxStages <= 0)
                return 0;

            int count = 0;

            // 1. Prefer stock VesselDeltaV multi-stage model when ready
            VesselDeltaV vdv = vessel.VesselDeltaV;
            if (vdv != null && vdv.IsReady && vdv.OperatingStageInfo != null && vdv.OperatingStageInfo.Count > 0)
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

                    double thrustN = best.thrustVac * 1000.0;
                    double isp = best.ispVac;
                    double startMassKg = best.startMass * 1000.0;
                    double dryMassKg = best.endMass * 1000.0;
                    double dv = best.deltaVinVac;
                    double burnT = best.stageBurnTime;

                    if (thrustN <= 1e-3 || isp <= 1.0 || startMassKg <= 1e-3 || dv <= 1e-3)
                        continue;

                    double mdot = thrustN / (isp * G0);
                    if (dryMassKg <= 0.0 || dryMassKg >= startMassKg)
                        dryMassKg = Math.Max(1.0, startMassKg * Math.Exp(-dv / (isp * G0)));
                    if (burnT <= 0.0 && mdot > 0.0)
                        burnT = (startMassKg - dryMassKg) / mdot;

                    outStages[count++] = new BurnStageSpec
                    {
                        StartMassKg = startMassKg,
                        DryMassKg = dryMassKg,
                        ThrustNewtons = thrustN,
                        MassFlowKgPerSec = mdot,
                        BurnDurationSec = burnT,
                        StageDeltaV = dv
                    };
                }

                if (count > 0)
                    return count;
            }

            // 2. Fallback: active/ignited ModuleEngines on the vessel (single equivalent stage)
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
    }
}
