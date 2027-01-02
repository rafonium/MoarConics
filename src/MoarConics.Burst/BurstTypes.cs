using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Unity.Mathematics;

namespace MoarConics.Burst
{
    public static class PatchTransitionCode
    {
        public const int Initial = 0;
        public const int Final = 1;
        public const int Encounter = 2;
        public const int Escape = 3;
        public const int Maneuver = 4;
        public const int Impact = 5;
    }

    public static class EncounterLevelCode
    {
        public const int None = 0;
        public const int Escape = 1;
        public const int OrbitIntersect = 2;
        public const int SoiIntersect2 = 3;
        public const int SoiIntersect1 = 4;
    }

    public static class OptimizeGoalCode
    {
        public const int FineTuneEncounter = 0;
        public const int FreeReturn = 1;
        public const int GravityAssistChain = 2;
    }

    public static class FiniteBurnSteeringCode
    {
        public const int ProgradeFollow = 0;
        public const int HoldInertialNode = 1;
        public const int HoldManeuverBurnVector = 2;
    }

    /// <summary>
    /// Size of reusable 16-byte-aligned scratch buffer for <see cref="TargetingBurst"/>.
    /// Eliminates ~48 KB of per-call stack zero-initialization overhead.
    /// </summary>
    public static class BurstScratchSizes
    {
        public const int TargetingScratchBytes = 65536;
    }

    /// <summary>
    /// Blittable mirror of <c>Planetarium.CelestialFrame</c>.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct CelestialFrameData
    {
        public double3 X;
        public double3 Y;
        public double3 Z;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly double3 WorldToLocal(double3 r)
        {
            return new double3(math.dot(r, X), math.dot(r, Y), math.dot(r, Z));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly double3 LocalToWorld(double3 r)
        {
            return r.x * X + r.y * Y + r.z * Z;
        }
    }

    /// <summary>
    /// Blittable snapshot of a KSP <c>Orbit</c> with precomputed <see cref="SemiMinorAxis"/>
    /// and <see cref="SqrtMuOverP"/> for branch-lean, trig-minimal Burst Kepler evaluation.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct ConicOrbitData
    {
        public double Eccentricity;
        public double SemiMajorAxis;
        public double Epoch;
        public double MeanAnomalyAtEpoch;
        public double MeanMotion;
        public double Period;
        public double ObT;
        public double ObTAtEpoch;
        public double TimeToPe;
        public double SemiLatusRectum;
        public double SemiMinorAxis;
        public double SqrtMuOverP;
        public double PeR;
        public double ApR;
        public double GravParameter;
        public double ReferenceBodySoi;
        public double3 FrameX;
        public double3 FrameY;
        public double3 FrameZ;
    }

    /// <summary>
    /// Cached sibling celestial body entry orbiting a shared parent body.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct SiblingBodyData
    {
        public ConicOrbitData Orbit;
        public double SphereOfInfluence;
        public int BodyIndex;
        public byte IsTargetBody;
        public byte Pad0;
        public byte Pad1;
        public byte Pad2;
    }

    /// <summary>
    /// Flat solar-system hierarchy node enabling full multi-SOI patch chain propagation
    /// inside Burst LLVM-12 (e.g. Earth -> Moon -> Earth Free-Return, Jupiter moon tours).
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct BodyHierarchyNode
    {
        public ConicOrbitData Orbit;
        public double GravParameter;
        public double Radius;
        public double SphereOfInfluence;
        public double AtmosphereDepth;
        public int ParentIndex;       // -1 for Sun / root body
        public int FirstChildOffset;  // Offset into flat child index table
        public int ChildCount;
        public int FlightGlobalsIndex;
    }

    /// <summary>
    /// Blittable mirror of <c>Orbit.State</c> in celestial (OrbitFrame) coordinates.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct OrbitStateData
    {
        public double3 Pos;
        public double3 Vel;
        public double3 Acc;
        public double3 Jrk;
        public double W;
    }

    /// <summary>
    /// Result of <c>Orbit.FindClosestPoints</c> / <c>Targeting.Intercepts</c>.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct ClosestPointsResult
    {
        public int NumClosePoints;
        public int Iterations;
        public double CD;
        public double CCD;
        public double FFp;
        public double FFs;
        public double SFp;
        public double SFs;
    }

    /// <summary>
    /// Input parameters for a full <c>PatchedConics.CalculatePatch</c> Burst pass.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct CalculatePatchInput
    {
        public ConicOrbitData Primary;
        public CelestialFrameData Zup;
        public double3 ReferenceBodyPos;
        public double StartEpoch;
        public double StartUT;
        public double EndUT;
        public double OuterReaches;
        public double Epsilon;
        public double InitialFEVp;
        public double InitialFEVs;
        public double InitialSEVp;
        public double InitialSEVs;
        public double InitialClEctr1;
        public double InitialClEctr2;
        public double InitialUTappr;
        public double InitialUTsoi;
        public double InitialClAppr;
        public double InitialTimeToTransition1;
        public double InitialTimeToTransition2;
        public double InitialNearestTT;
        public double InitialNextTT;
        public double InitialClosestTgtApprUT;
        public int MaxGeoIterations;
        public int MaxTimeIterations;
        public int TargetSiblingIndex;
        public byte UseBspSoi;
        public byte AlwaysShowTargetMarkers;
        public byte DisableEscapeCheck;
        public byte IsBackground;
        public byte HasTargetBody;
        public byte HasParentBody;
        public byte HasAnyOtherCelestialBody;
        public byte Pad0;
    }

    /// <summary>
    /// Output state produced by <c>CalculatePatchKernel</c> to write back onto <c>Orbit p</c>.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct CalculatePatchOutput
    {
        public int PatchEndTransition;
        public int ClosestEncounterLevel;
        public int ClosestEncounterSiblingIndex;
        public int EncounterSiblingIndex;
        public int NumClosePoints;
        public int GeoIterations;
        public int TimeIterations1;
        public double StartUT;
        public double EndUT;
        public double FEVp;
        public double FEVs;
        public double SEVp;
        public double SEVs;
        public double ClEctr1;
        public double ClEctr2;
        public double UTappr;
        public double UTsoi;
        public double ClAppr;
        public double TimeToTransition1;
        public double TimeToTransition2;
        public double NearestTT;
        public double NextTT;
        public double ClosestTgtApprUT;
        public double3 SecondaryPosAtTransition1;
        public double3 SecondaryPosAtTransition2;
        public byte SecondaryPosValid;
        public byte Pad0;
        public byte Pad1;
        public byte Pad2;
    }

    /// <summary>
    /// Result of a single Gooding Lambert solve.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct GoodingResult
    {
        public double3 Vi;
        public double3 Vf;
        /// <summary>
        /// 0 = OK, -1 = zero TOF, -2 = no tminimum, -3 = no solution time.
        /// </summary>
        public int Status;
    }

    /// <summary>
    /// Parameters for a MechJeb2 Porkchop transfer grid row computation.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct PorkchopGridParams
    {
        public ConicOrbitData OriginParkingOrbit;
        public ConicOrbitData OriginBodyOrbit;
        public ConicOrbitData DestinationOrbit;
        public CelestialFrameData Zup;
        public double ParentGravParameter;
        public double OriginBodyGravParameter;
        public double MinDepartureTime;
        public double MaxDepartureTime;
        public double MinTransferTime;
        public double MaxTransferTime;
        public int DateSamples;
        public int MaxDurationSamples;
        public byte IncludeCaptureBurn;
        public byte Pad0;
        public byte Pad1;
        public byte Pad2;
    }

    /// <summary>
    /// Input for real-time interactive Lambert node generation (same-SOI rendezvous or interplanetary ejection).
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct LambertNodeRequest
    {
        public ConicOrbitData OriginOrbit;       // Parking orbit (interplanetary) or vessel orbit (same-SOI)
        public ConicOrbitData OriginBodyOrbit;   // Only used when Interplanetary != 0
        public ConicOrbitData TargetOrbit;       // Target vessel/body orbit in transfer frame
        public double TransferMu;                // Parent mu (interplanetary) or current body mu (same-SOI)
        public double OriginBodyMu;              // Current body mu (interplanetary)
        public double DepartureUT;
        public double TimeOfFlight;
        public int NumRevs;
        public byte Interplanetary;              // 0 = same-SOI rendezvous/intercept, 1 = hyperbolic ejection from parking orbit
        public byte Pad0;
        public byte Pad1;
        public byte Pad2;
    }

    /// <summary>
    /// Output for real-time interactive Lambert node generation.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct LambertNodeResult
    {
        public double3 BurnDeltaV;     // KSP ManeuverNode.DeltaV = (RadialOut, Normal, Prograde)
        public double3 ArrivalDeltaV;  // Match-velocity vector at arrival (m/s, OrbitFrame)
        public double BurnUT;
        public double ArrivalUT;
        public double DepartureDvMag;
        public double ArrivalDvMag;
        public int Status;             // 0 = OK, < 0 = failed
    }

    /// <summary>
    /// Request for the Burst multi-SOI Nelder-Mead maneuver optimizer.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct ManeuverOptimizeRequest
    {
        public ConicOrbitData PreBurnOrbit;
        public double InitialUT;
        public double3 InitialDeltaV;      // KSP ManeuverNode.DeltaV = (RadialOut, Normal, Prograde)
        public int StartBodyIdx;           // Index into BodyHierarchyNode[]
        public int PrimaryTargetBodyIdx;   // Target body (Moon / Mars / Flyby A)
        public int SecondaryTargetBodyIdx; // Return body (Free-Return) or Flyby B (Gravity-Assist Chain), -1 if unused
        public int GoalMode;               // OptimizeGoalCode
        public int MaxPatches;             // Typically 4 or 5
        public int MaxIterations;          // Typically 180-300
        public double TargetPeAltitude;    // Meters above PrimaryTargetBody radius
        public double TargetInclinationDeg;// Degrees [0..180], ignored if OptimizeInclination == 0
        public double ReturnPeAltitude;    // Meters above SecondaryTargetBody radius (Free-Return / Assist B)
        public double MinUT;               // Clamp UT >= MinUT
        public double MaxUT;               // Clamp UT <= MaxUT
        public double DvPenaltyWeight;     // Soft penalty on extra dV
        public byte OptimizeUT;            // 1 = 4D (dV + UT), 0 = 3D (dV only)
        public byte OptimizeInclination;   // 1 = match TargetInclinationDeg
        public byte UseBspSoi;
        public byte Pad0;
    }

    /// <summary>
    /// Output from the Burst multi-SOI maneuver optimizer.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct ManeuverOptimizeResult
    {
        public double3 BestDeltaV;
        public double BestUT;
        public double AchievedPrimaryPeA;
        public double AchievedPrimaryIncDeg;
        public double AchievedSecondaryPeA;
        public double AchievedMissDistance;
        public double BestCost;
        public int IterationsUsed;
        public byte HitPrimaryEncounter;
        public byte HitSecondaryEncounter;
        public byte Converged;
        public byte Pad0;
    }

    /// <summary>
    /// Input for Multi-Orbit Encounter Scanner (scans N future revolutions in < 1 ms).
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct MultiOrbitScanRequest
    {
        public ConicOrbitData VesselOrbit;
        public ConicOrbitData TargetOrbit;
        public double StartUT;
        public double TargetSoi;
        public int MaxOrbits;
        public int MaxResults;
    }

    /// <summary>
    /// Candidate close-approach / encounter found on future revolution <see cref="OrbitNumber"/>.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct OrbitEncounterCandidate
    {
        public int OrbitNumber;         // 0 = current rev, 1 = +1 orbit, ...
        public double ClosestUT;
        public double MissDistance;
        public double PhasingProgradeDv;// Approximate prograde dV at StartUT to synchronize arrival on this rev
        public byte InsideSoi;
        public byte Pad0;
        public byte Pad1;
        public byte Pad2;
    }

    /// <summary>
    /// Single propulsion stage specification for Burst multi-stage RK4 finite-burn simulation.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct BurnStageSpec
    {
        public double StartMassKg;
        public double DryMassKg;
        public double ThrustNewtons;
        public double MassFlowKgPerSec;
        public double BurnDurationSec;
        public double StageDeltaV;
    }

    /// <summary>
    /// Request for Burst multi-stage RK4 finite-burn simulation or compensation.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct FiniteBurnRequest
    {
        public ConicOrbitData PreBurnOrbit;
        public double NodeUT;
        public double3 NodeDeltaV;         // KSP ManeuverNode.DeltaV = (RadialOut, Normal, Prograde)
        public double BodyRadius;
        public double BodyAtmosphereDepth; // 0 if airless
        public double BodyMu;
        public double BodySoi;
        public int SteeringMode;           // FiniteBurnSteeringCode
        public int Rk4Steps;               // e.g. 96..160
        public int MaxArcPoints;
        public int MaxPostOrbitPoints;
    }

    public static class FiniteImpactKind
    {
        public const byte None = 0;
        public const byte PostBurnSurface = 1;
        public const byte BurnArcSurface = 2;
    }

    /// <summary>
    /// Output from Burst multi-stage RK4 finite-burn simulation.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct FiniteBurnResult
    {
        public ConicOrbitData PostBurnOrbit;
        public double TotalBurnTime;
        public double PreBurnTime;         // Exact mass-weighted lead time before NodeUT
        public double PostBurnTime;
        public double GravityLossDv;       // Impulsive dV equivalent lost to finite-burn arc
        public double ActualDeltaVApplied;
        public double PostBurnPeA;
        public double PostBurnApA;
        public double MinArcAltitude;
        public double BurnStartUT;
        public double BurnEndUT;
        public double3 BurnoutPos;         // Exact OrbitFrame position at engine cutoff
        public double3 ImpactPos;          // Exact OrbitFrame surface intersection when HasImpactPoint != 0
        public int ArcPointCount;
        public int PostOrbitPointCount;
        public byte FuelSufficient;
        public byte ImpactWarning;         // 1 if confirmed surface impact (burn arc or inbound post-burn conic)
        public byte ImpactKind;            // FiniteImpactKind
        public byte HasImpactPoint;
        public byte EntersAtmosphere;
        public byte Pad0;
        public byte Pad1;
        public byte Pad2;
    }

    /// <summary>
    /// Output from iterative finite-burn shooting compensation.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct FiniteBurnCompensateResult
    {
        public double3 CompensatedDeltaV;
        public double CompensatedUT;
        public double ResidualSmaRelError;
        public double ResidualAngleDeg;
        public double GravityLossDv;
        public double PreBurnTime;
        public double TotalBurnTime;
        public int IterationsUsed;
        public byte Converged;
        public byte Pad0;
        public byte Pad1;
        public byte Pad2;
    }

    /// <summary>
    /// Request for Auto Periapsis-Kick Splitter.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct PeKickRequest
    {
        public ConicOrbitData PreBurnOrbit;
        public double EjectionUT;
        public double3 EjectionDeltaV;     // Original impulsive ejection node DeltaV
        public double NowUT;
        public double MaxBurnSecPerKick;
        public int DesiredKickCount;       // 0 = auto from MaxBurnSecPerKick, else 2..6
    }

    /// <summary>
    /// One generated periapsis-kick maneuver node from <c>SplitPeriapsisKicksKernel</c>.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct PeKickNodeResult
    {
        public double UT;
        public double3 DeltaV;             // KSP ManeuverNode.DeltaV = (RadialOut, Normal, Prograde)
        public double BurnDurationSec;
        public double PostKickPeriod;
        public double PostKickApA;
    }
}
