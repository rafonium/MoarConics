<div align="center">

<h1>MoarConics</h1>

<p>Performance-first KSPBurst LLVM-12 AVX2 patched conics, orbit solvers with KSPCommunityFixes BSP parity, soft-hooked MechJeb2 Porkchop acceleration, and a zero-idle-cost Maneuver Workbench for Kerbal Space Program 1.12.5.</p>

<p>
  <img src="https://img.shields.io/badge/KSP-1.12.5-0f172a?style=flat-square" alt="KSP 1.12.5">
  <img src="https://img.shields.io/badge/version-0.5.0-0284c7?style=flat-square" alt="Version 0.5.0">
  <img src="https://img.shields.io/badge/.NET-4.7.2-1e293b?style=flat-square" alt=".NET 4.7.2">
  <img src="https://img.shields.io/badge/KSPBurst-14%20AVX2%20Kernels-0284c7?style=flat-square" alt="14 KSPBurst AVX2 kernels">
  <img src="https://img.shields.io/badge/tests-16%2F16%20RSS%20pass-15803d?style=flat-square" alt="16 RSS tests passing">
  <img src="https://img.shields.io/badge/license-MIT-15803d?style=flat-square" alt="License MIT">
</p>

<p>
  <a href="#overview">Overview</a> |
  <a href="#fourteen-kspburst-avx2-kernels">Burst kernels</a> |
  <a href="#maneuver-workbench">Workbench</a> |
  <a href="#multi-stage-rk4-finite-burn-and-pe-kick-splitter">Finite burn</a> |
  <a href="#public-api-and-integrations">API and integrations</a> |
  <a href="#offline-rss-verification-suite">Tests</a> |
  <a href="#installation">Installation</a> |
  <a href="#building-from-source">Build</a>
</p>

</div>

## Overview

Stock KSP patched conics spend large amounts of main-thread CPU and GC memory allocating `Smooth.Pools`, `Dictionary`, and `List` structures inside `Targeting.Intercepts`, evaluating trigonometric Kepler conversions inside closest-approach loops, and re-scanning celestial sibling hierarchies every frame.

MoarConics isolates `14` unmanaged `[BurstCompile]` Cdecl kernels inside `MoarConics.Burst.dll` with zero Harmony or MechJeb2 compile dependencies and automatic managed C# fallbacks when Burst is unavailable. `PatchedConicsBridge` replaces KSP's stock `PatchedConics` and `Orbit` static delegates only when no foreign mod has replaced them, while `HarmonyOptionalBridge` accelerates `Orbit.NextCloseApproachTime` and `MuMech.TransferCalculator.StartThreads`. The same AVX2 math engine also powers a four-tab Maneuver Workbench, a zero-GC Map View finite-burn ghost ribbon, and the public `MoarConicsAPI` consumed by VectorHUD.

| Property | Value |
|---|---|
| Target game | Kerbal Space Program 1.12.5 on `.NET Framework 4.7.2` |
| Required dependencies | `000_KSPBurst` `1.7.4` or newer, `000_Harmony` |
| Soft-optional integrations | `KSPCommunityFixes` BSP parity, `MechJeb2` Porkchop, `VectorHUD` UI handover |
| Harmony ID | `rafonium.MoarConics` |
| Burst kernel assembly | `MoarConics.Burst.dll` registered via `GameData/MoarConics/KSPBurst.cfg` |
| Hotkeys | `Alt+Shift+M` Maneuver Workbench, `Alt+Shift+C` Burst Performance and A/B Benchmark |
| Idle runtime cost | `0` `Stopwatch` syscalls when telemetry is closed, `0` Map View mesh rebuilds when steady |

## Fourteen KSPBurst AVX2 kernels

```mermaid
flowchart TB
    KSP[KSP Core Delegates and Harmony\nPatchedConics, Orbit, MechJeb2 Porkchop] --> Bridge[MoarConics.dll\nCelestialBodyOrbitCache + 64 KB NativeArray slab]
    UI[Maneuver Workbench or VectorHUD\nMoarConicsAPI] --> Tools[ManeuverNodeTools + 20-step Undo]
    Tools --> Bridge
    Bridge --> Burst[MoarConics.Burst.dll\n14 Unmanaged LLVM-12 AVX2 Kernels]
    Burst --> K1[6 Orbit and SOI Kernels\nCalculatePatch, FindClosestPoints, CA, BSP, Conic, NextCA]
    Burst --> K2[3 Lambert and Porkchop Kernels\nGooding, PorkchopRow, LambertNode]
    Burst --> K3[2 Search Kernels\nMulti-SOI Nelder-Mead, Multi-Orbit Scanner]
    Burst --> K4[3 Finite-Burn Kernels\nRK4 Simulate, RK4 Compensate, Pe-Kick Splitter]
    K4 --> Ribbon[FiniteBurnMapOverlay\nZero-GC PlanetariumCamera ribbon mesh]
```

| Kernel class | Count | Unmanaged `[BurstCompile]` entry points | Core method |
|---|---:|---|---|
| `OrbitSolverBurstKernels` | `6` | `FindClosestPointsImpl`, `SolveClosestApproachImpl`, `SolveSoiBspImpl`, `SolveSoiConicImpl`, `NextCloseApproachTimeImpl`, `CalculatePatchImpl` | Direct-from-`E`/`H` Kepler state vectors, 64 KB slab `TargetingBurst`, 3rd-order Halley closest approach, KSPCF binary-search SOI anti-flicker parity, and 8-level by 20-sample hierarchical zoom. |
| `MechJebBurstKernels` | `3` | `SolveGoodingImpl`, `ComputePorkchopRowImpl`, `SolveLambertNodeImpl` | Full Gooding Lambert `VLamb`/`XLamb`/`TLamb` with 3-iteration Halley refinement and `0`/`1`/`2` revolutions, hoisted date-row worker pool across `ProcessorCount - 1` threads, and 16-sample global coarse bracket plus Brent minimization (`rtol = 1e-7`, `35` iterations) for single-impulse ejection burns. |
| `ManeuverOptimizerBurst` | `1` | `OptimizeManeuverImpl` | Two-pass 3D `dV` or 4D `dV + UT` Nelder-Mead simplex across up to `5` conic patches with 24-sample plus 16-step golden-section `QuickMinSeparation` miss guidance. |
| `MultiOrbitScannerBurst` | `1` | `ScanMultiOrbitImpl` | Scans `1` to `50` future orbits at `16` samples plus `18` golden-section refinements per revolution and computes exact vis-viva phasing prograde delta-V. |
| `FiniteBurnBurst` | `3` | `SimulateFiniteBurnImpl`, `CompensateFiniteBurnImpl`, `SplitPeriapsisKicksImpl` | Multi-stage Tsiolkovsky RK4 propagation across up to `16` stages, 12-iteration 80-step RK4 shooting compensation, and window-locked `2` to `6` periapsis-kick splitting. |

### Performance invariants

- **Direct-from-eccentric-anomaly Kepler math.** `ConicMath` solves elliptic orbits at `e < 0.8` via Newton-Raphson to `1e-7` error in up to `64` iterations, near-parabolic orbits at `0.8 <= e < 1.0` via 5th-order Laguerre-Conway in `8` iterations, and hyperbolic trajectories at `e >= 1.0` via `math.exp(H)`. Position, velocity, acceleration, and jerk evaluate straight from `E` or `H` using precomputed `SemiMinorAxis` and `SqrtMuOverP`, removing `atan2` and half-angle `sqrt` calls from inner Halley loops.
- **Persistent 64 KB aligned targeting slab.** `CelestialBodyOrbitCache` caches unmanaged `NativeArray<SiblingBodyData>` per parent body at most once per frame alongside a reusable `65,536`-byte scratch buffer for `TargetingBurst.FindClosestPoints`, removing `Smooth.Pools` churn and `48 KB` per-call stack zero-initialization on the main thread while keeping an automatic `stackalloc` path for background threads.
- **KSPCF anti-flicker SOI parity.** Startup checks `Orbit.SolveSOI.Method.Name == "_SolveSOI_BSP"`. In `Auto` or `BSP` mode, `SolveSoiBspCore` performs binary-search partitioning on `PairSeparationSqr - Rsoi^2` until `dT <= epsilon`.

## Maneuver Workbench

Press `Alt+Shift+M` in Flight or Map View to open the four-tab `445 x 470` Workbench, or press `Alt+Shift+C` for the live Stock and Burst A/B benchmark overlay. When VectorHUD is installed, `MoarConicsAPI.ExternalUiManaged` hands the UI directly to VectorHUD's `FlightPlanner` `BURST` tab and suppresses the duplicate toolbar button.

| Tab | Controls and capabilities |
|---|---|
| `Tune` | Per-vessel patch limit from `1` to `20`, 5 conic draw-mode cycler, `±0.01` to `±100 m/s` axis steppers and direct numeric inputs, UT steppers from `1 s` to `1 d`, snap to `Pe`, `Ap`, `AN`, `DN`, `-Orb`, `+Orb`, or zero `dV`, multi-node navigation, `20`-step full multi-node Undo and Redo, plus dirty-cached arrival telemetry showing `Pe`, `Ap`, `Inc`, `v_inf`, circular and `85%` SOI elliptical capture delta-V, and periapsis daylight or terminator phase angle. |
| `Optimize` | Runs two-pass Nelder-Mead `Fine-Tune Pe/Inc` across `4` patches, `Free-Return` across `5` patches from Planet to Moon to Home reentry periapsis, or `Gravity Assist Chain` from Body A to Body B with optional 4D `Tune UT`, optional inclination lock with `0 deg` and `90 deg` presets, and Undo snapshots. |
| `Scan and Lambert` | Multi-Orbit Encounter Scanner over `10`, `25`, or `50` orbits listing `[SOI]` hits, miss distance, phasing delta-V, and one-click `Jump` or `Phase`. Paired with a 60 FPS Gooding Lambert planner supporting `LEO 6h`, `Moon 7d`, and `Planet 400d` range presets, `0`, `1`, or `2` revolutions, live node updates, and `+ Arrival Match Node`. |
| `Finite Burn` | Toggles the Map View finite-burn ghost ribbon, switches between `Prograde Follow` and `Hold Inertial Node` steering, displays multi-stage RK4 duration, mass-weighted lead split, gravity loss, and actual finite `Pe`/`Ap` with impact warnings, and executes one-click `AUTO-COMPENSATE` or `Auto Periapsis-Kick Splitter`. |

## Multi-stage RK4 finite burn and Pe-kick splitter

- **Multi-stage RK4 simulation.** `OrbitMarshal` packs up to `16` stages from `VesselDeltaV.OperatingStageInfo` with a `ModuleEngines` fallback when `VesselDeltaV` is unavailable. `SimulateFiniteBurnCore` computes mass-weighted half-delta-V lead time `PreBurnTime = Duration(achievedDv * 0.5)`, integrates `112` RK4 steps, emits `64` thrust-arc points plus `96` post-burn orbit points, and reports gravity loss via vis-viva equivalent velocity.
- **Zero-GC Map View ghost ribbon.** `FiniteBurnMapOverlay` renders an amber-to-orange `3.6 px` solid thrust arc and a `2.2 px` dashed cyan post-burn orbit, switching to red on impact warning, on a single pooled `1,024`-vertex dynamic mesh rebuilt only when maneuver state or camera framing changes.
- **Finite-burn auto-compensator.** Runs up to `12` iterations of `80`-step RK4 shooting adjusting delta-V magnitude, `UT` phase shift within `±1,800 s`, and normal plane drift within `±100 m/s` until energy error drops below `1e-4` and direction and plane errors fall below `0.002 rad`.
- **Window-locked periapsis-kick splitter.** Splits long low-TWR prograde ejection burns into `2` to `6` kicks based on `MaxKickBurnSeconds` with default `240 s` and range `30` to `3,600 s`. Preparatory apogees cap at `45%` of SOI radius to prevent premature escape, fuel depletion tracks across all `16` stages, and scheduling works backward from `EjectionUT` so the final burn lands on the transfer window.

## Public API and integrations

`MoarConicsAPI` exposes zero-allocation static methods for third-party HUDs including `TryGetArrivalTelemetry`, `TryGetFiniteBurnTelemetry`, `RunAutoTune`, `RunMultiOrbitScan`, `GetScanResult`, `ApplyScanCandidate`, `SolveInteractiveLambert`, `CreateLambertArrivalNode`, `RunFiniteBurnCompensate`, `RunSplitPeriapsisKicks`, `RecordUndoBeforeEdit`, `PerformUndo`, `PerformRedo`, `GetPerfSnapshot`, and `ExternalUiManaged`.

Settings persist under `GameData/MoarConics/PluginData/settings.cfg` inside `MOAR_CONICS_SETTINGS` with keys `enabled`, `enablePatchedConics`, `enableOrbitSolvers`, `enableNextCloseApproach`, `enableMechJebBurst`, `soiSolverMode`, `showTelemetryWindow`, `showWorkbenchWindow`, `showFiniteBurnGhost`, `defaultPatchLimit`, `finiteBurnSteeringMode`, and `maxKickBurnSeconds`.

## Offline RSS verification suite

`Tests/MoarConics.Tests/Program.cs` verifies `16` physics and math invariants against Real Solar System Earth, Moon, Mars, and Jupiter parameters:

- Kepler roundtrip across eccentricities `0.0` to `2.4` below `1e-5` residual and vis-viva state vectors below `1e-9`.
- `TargetingBurst` coplanar, inclined, and hyperbolic intercepts; Halley closest approach below `100 m` and `1 s`; BSP and Conic SOI parity below `50 m` and `0.05 s`.
- `CalculatePatch` Earth-Moon encounter, 4-moon Jupiter Galilean sibling selection, escape, and closed LEO.
- Gooding Lambert 0-rev 259-day and 1-rev 680-day Earth-Mars transfers below `1e-10` energy error, plus a `40 x 40` Earth-Mars Porkchop grid.
- Nelder-Mead Moon TLI lock to `150 km ± 25 km`, 12-orbit resonant phasing scan, 10-minute `3,100 m/s` RK4 finite-burn compensation below `0.25 deg`, and 3-kick `3,600 m/s` NTR Mars transfer locking Kick 2 to `EjectionUT` below `50%` SOI.

## Known limitations

- Skips `CalculatePatch` and `FindClosestPoints` Burst paths when `GameSettings.LEGACY_ORBIT_TARGETING` is enabled or when another mod has replaced stock `PatchedConics` or `Orbit` static delegates.
- Multi-Orbit Scanner and interplanetary Lambert require closed elliptical starting orbits with `e < 1`.
- Periapsis-Kick Splitter distributes prograde delta-V across preparatory kicks and places radial and normal components on the final ejection kick.

## Installation

1. Install [KSPBurst](https://github.com/KSPModdingLibs/KSPBurst) `1.7.4` or newer and [HarmonyKSP](https://github.com/KSPModdingLibs/HarmonyKSP).
2. Download the latest release archive from [GitHub Releases](https://github.com/rafonium/MoarConics/releases).
3. Extract `MoarConics` into `GameData/`.

```text
GameData/
└── MoarConics/
    ├── PluginData/
    │   └── settings.cfg
    ├── Plugins/
    │   ├── MoarConics.Burst.dll
    │   └── MoarConics.dll
    ├── KSPBurst.cfg
    └── MoarConics.version
```

## Building from source

Targets `.NET Framework 4.7.2` with `AllowUnsafeBlocks=true`.

From the `ksp-mod-dev` workspace root:

```powershell
.\ksp-dev.cmd build MoarConics -Configuration Release
.\ksp-dev.cmd dotnet run --project projects\MoarConics\Tests\MoarConics.Tests\MoarConics.Tests.csproj -c Release
```

## License

Released under the [MIT License](LICENSE). Copyright 2026 rafonium.
