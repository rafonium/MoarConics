using System;
using MoarConics.Burst;
using Unity.Mathematics;

namespace MoarConics
{
    public static class MissionObjectiveCode
    {
        public const int Flyby = 0;
        public const int Orbit = 1;
        public const int FreeReturn = 2;
        public const int GravityAssist = 3;
        public const int Intercept = 4;
        public const int Rendezvous = 5;
        public const int MatchVelocity = 6;
    }

    public struct FiniteBurnSnapshot
    {
        public bool Valid;
        public int NodeIndex;
        public CelestialBody Body;
        public FiniteBurnResult Result;
        public double RequestedDv;
        public double RemainingDv;
        public double AvailableDv;
        public double ImpulsivePeA;
        public double ImpulsiveApA;
        public bool ImpulsiveEscapes;
        public bool ImpulsiveHadEncounter;
        public bool EncounterChanged;
        public bool ShouldAutoShow;
        public double SolveMs;
    }

    public struct PreviewNodeSpec
    {
        public double UT;
        public Vector3d DeltaV;
        public string Label;
    }

    public sealed class ManeuverPreviewState
    {
        public bool Valid;
        public int Sequence;
        /// <summary>
        /// -1 = add new node(s) cleanly (without removing existing);
        /// >= 0 = replace that specific node index with proposed node(s);
        /// -2 = replace all existing nodes.
        /// </summary>
        public int ReplaceNodeIndex = -1;
        public int NodeCount;
        public readonly PreviewNodeSpec[] Nodes = new PreviewNodeSpec[6];

        public double DepartureDv;
        public double ArrivalDv;
        public double TotalDv;
        public double TravelTimeSec;
        public double ArrivalPeA;
        public double ArrivalIncDeg;
        public double ArrivalSunPhaseDeg;
        public double ReturnPeA;
        public double AvailableDv;
        public double FuelMarginDv;
        public bool FuelSufficient = true;
        public bool HasEncounter;
        public bool HasReturnEncounter;
        public bool IsFastProfile;
        public string TargetName = string.Empty;
        public string Summary = string.Empty;

        public CelestialBody Body;
        public readonly double3[] OrbitPoints = new double3[256];
        public int OrbitPointCount;
        public readonly double3[] BurnArcPoints = new double3[64];
        public int BurnArcPointCount;

        public void Clear()
        {
            if (!Valid && OrbitPointCount == 0 && BurnArcPointCount == 0)
                return;
            Valid = false;
            NodeCount = 0;
            OrbitPointCount = 0;
            BurnArcPointCount = 0;
            Body = null;
            Summary = string.Empty;
            Sequence++;
        }
    }

    public struct BurnStrategyComparison
    {
        public bool Valid;
        public int NodeIndex;

        // 0: Baseline Single Finite Burn
        public double SingleBurnSec;
        public double SingleGravLossDv;
        public double SingleDv;
        public double SinglePeAlt;
        public double SingleApAlt;
        public bool SingleFuelOk;
        public bool SingleImpactWarn;

        // 1: Compensated Single Burn
        public bool CompValid;
        public double CompBurnSec;
        public double CompGravLossDv;
        public double CompExtraDv;
        public double CompTotalDv;
        public double CompErrDeg;
        public double CompUT;
        public Vector3d CompDeltaV;

        // 2: Window-Locked Periapsis Kicks
        public bool KicksValid;
        public int KickCount;
        public double KickMaxBurnSec;
        public double KickTotalDv;
        public double KickExtraTimeSec;
        public double KickGravLossEst;
        public PeKickNodeResult Kick0;
        public PeKickNodeResult Kick1;
        public PeKickNodeResult Kick2;
        public PeKickNodeResult Kick3;
        public PeKickNodeResult Kick4;
        public PeKickNodeResult Kick5;

        public PeKickNodeResult GetKick(int idx)
        {
            switch (idx)
            {
                case 0: return Kick0;
                case 1: return Kick1;
                case 2: return Kick2;
                case 3: return Kick3;
                case 4: return Kick4;
                case 5: return Kick5;
                default: return default;
            }
        }

        public void SetKick(int idx, in PeKickNodeResult k)
        {
            switch (idx)
            {
                case 0: Kick0 = k; break;
                case 1: Kick1 = k; break;
                case 2: Kick2 = k; break;
                case 3: Kick3 = k; break;
                case 4: Kick4 = k; break;
                case 5: Kick5 = k; break;
            }
        }
    }

    /// <summary>
    /// Pure, deterministic heuristics for Smart Ghost Auto-Show (with hysteresis) and
    /// physics-derived Lambert search windows so they remain testable offline and zero-GC at runtime.
    /// </summary>
    public static class SmartConicsHeuristics
    {
        public static bool EvaluateAutoShowGhost(
            FiniteBurnGhostMode mode,
            bool forceShowFromUi,
            bool wasShownPreviously,
            bool fuelSufficient,
            byte impactWarning,
            bool encounterChanged,
            double totalBurnSec,
            double gravityLossDv,
            double bodyRadius,
            double impPeA,
            double impApA,
            bool impEscapes,
            double finPeA,
            double finApA,
            bool finEscapes)
        {
            if (mode == FiniteBurnGhostMode.Off)
                return false;
            if (mode == FiniteBurnGhostMode.Always || forceShowFromUi)
                return true;

            // High-priority operational warnings ALWAYS show regardless of burn duration
            if (!fuelSufficient || impactWarning != 0 || encounterChanged)
                return true;

            double rRef = Math.Max(10000.0, bodyRadius);
            bool escapeFlip = impEscapes != finEscapes;
            double peDiff = Math.Abs(finPeA - impPeA);
            double peThresh = wasShownPreviously ? Math.Max(8000.0, rRef * 0.024) : Math.Max(10000.0, rRef * 0.030);

            bool apDiverged = false;
            if (!impEscapes && !finEscapes && !double.IsInfinity(impApA) && !double.IsInfinity(finApA))
            {
                double apDiff = Math.Abs(finApA - impApA);
                double apScale = Math.Max(rRef, Math.Abs(impApA));
                double apThresh = wasShownPreviously ? Math.Max(20000.0, apScale * 0.032) : Math.Max(25000.0, apScale * 0.040);
                apDiverged = apDiff >= apThresh;
            }

            bool significantOrbitDiff = escapeFlip || peDiff >= peThresh || apDiverged;
            if (significantOrbitDiff)
                return true;

            double glThresh = wasShownPreviously ? 12.0 : 15.0;
            if (gravityLossDv >= glThresh)
                return true;

            double burnThresh = wasShownPreviously ? 38.0 : 45.0;
            double minGlForLong = wasShownPreviously ? 3.5 : 5.0;
            return totalBurnSec >= burnThresh && gravityLossDv >= minGlForLong;
        }
    }
}
