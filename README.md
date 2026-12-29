# MoarConics (v0.5.0)

*Wernher's AVX2 Slide Rule — Performance-first KSPBurst LLVM-12 AVX2 Patched Conics, Orbit Solvers, MechJeb2 Porkchop acceleration, and complete Maneuver Workbench for Kerbal Space Program 1.12.5.*

## Core Performance Engine (Always Lighter & Faster Than Stock)

- **14 Native KSPBurst LLVM-12 AVX2 Kernels** isolated in `MoarConics.Burst.dll` (zero Harmony/MechJeb2 compile dependencies, automatic C# fallback).
- **Direct-from-Eccentric-Anomaly Kepler Math:** Computes position, velocity, acceleration, and jerk directly from Eccentric/Hyperbolic Anomaly with `math.sincos`, eliminating hundreds of `atan2`, half-angle `sqrt`, and redundant `sin/cos` calls per encounter check.
- **Zero-Allocation `Targeting.Intercepts` (`Orbit.FindClosestPoints`):** Stack/slab-resident iterative solver backed by a single reusable 64 KB aligned `NativeArray<byte>` — eliminates all `Smooth.Pools`, `Dictionary<int, List<Sample>>` heap allocations and ~48 KB per-call stack zeroing.
- **O(1) Per-Frame Celestial Body Cache:** Per-parent unmanaged `SiblingBodyData` arrays validated at most once per Unity frame so 10–20 patch lookahead costs nanoseconds per patch.
- **100% `KSPCommunityFixes` (`PatchedConicEncounterFlickering`) Compatible:** Auto-detects KSPCF's anti-flicker BSP SOI solver, preserves exact accuracy, and strips stock KSP's wasteful 50× per-iteration `Debug.DrawLine` + `ScaledSpace` + 5th `getPositionAtUT` overhead.
- **Soft-Hooked `MechJeb2` Porkchop Accelerator:** Zero hard dependency; accelerates `TransferCalculator` / `AllGraphTransferCalculator` via Burst AVX2 rows with hoisted departure Kepler states and global `[-pi, +pi]` Brent burn bracketing.
- **Zero Idle Cost:** No `Stopwatch` syscalls when telemetry is closed, zero `OnGUI` layout when hidden, dirty-checked demand-driven solvers, and 0 B/frame GC Map View ghost mesh.

## Complete Maneuver Workbench (`Alt + Shift + M` or Toolbar Icon)

1. **Tune Tab:**
   - **Dynamic "MOAR Patches" (`1–20`):** Live `PatchedConicSolver.patchLimit` stepper + conic draw-mode switcher.
   - **Precise Node Editor:** `±0.01 / ±0.1 / ±1 / ±10 / ±100 m/s` per axis, UT steppers (`1s..1d`), direct numeric inputs, 1-click **Snap** (`Pe / Ap / AN / DN / +Orb / -Orb`), multi-node switcher, and **20-step Undo/Redo**.
   - **Arrival & Burn Telemetry:** Target Pe/Ap/Inc, `v_inf`, circular & elliptical capture Δv, Pe daylight/night phase angle, and exact multi-stage Tsiolkovsky burn & lead times.
2. **Optimize Tab (Burst Multi-SOI Nelder-Mead, ~1–3 ms):**
   - **Fine-Tune Encounter:** Lock target Pe altitude & inclination with minimal extra Δv.
   - **Apollo Free-Return:** 3-patch optimization (`Parent -> Moon Flyby -> Home Reentry Pe`).
   - **Gravity-Assist Chain:** Tune TCM to chain `Body A -> Body B` flybys.
3. **Scan & Lambert Tab:**
   - **Multi-Orbit Encounter Scanner:** Scans `1–50` future revolutions in `< 1 ms`, ranks top close approaches, and offers 1-click Jump or Auto Phasing Burn.
   - **Real-Time 60 FPS Burst Lambert Planner:** Live Departure/ToF sliders + Multi-Rev (`0/1/2`) for both Same-SOI Rendezvous and Interplanetary Ejection + 1-click Arrival Match Node.
4. **Finite Burn Tab (Low-TWR RSS Specialist):**
   - **Multi-Stage RK4 Simulator:** Reads real vessel stages (`VesselDeltaV` / `ModuleEngines`), simulates true mass depletion & gravity loss, computes exact mass-weighted half-Δv lead time (`T-start`), and renders a **0-GC Map View Ghost Ribbon** (amber thrust arc + cyan finite post-burn orbit).
   - **Auto-Compensate Node:** Iterative Burst shooting solver adjusts `(UT, Δv)` so the real finite burn lands on the exact intended impulsive orbit.
   - **Auto Periapsis-Kick Splitter:** Splits large low-TWR ejection burns into `2–6` window-locked periapsis kicks with 1-click Undo.

## Native `VectorHUD` Integration

When `VectorHUD` is installed alongside `MoarConics`, `VectorHUD` automatically takes over the UI seamlessly via compiled static delegates (`MoarConicsAPI`) with zero hard DLL dependencies:
- Suppresses duplicate IMGUI windows and the duplicate stock toolbar button (toggleable in `VectorHUD` Settings → `HIDE STOCK & MOD UI` → `MOARCON`).
- Adds a native matte-vector **`BURST`** tab inside `VectorHUD`'s `FlightPlannerPopup` (`OPT | SCAN | LAMB | FINITE | CFG`) plus **`PATCH -/+`** inside `EXEC`.
- Upgrades `ManeuverWidget` with mass-weighted finite-burn duration/lead countdowns, lead-aware `WARP`, context-auto-hiding encounter/gravity-loss readouts, and 20-step Undo/Redo in the `TUNE` wing.
- Adds 4 optional telemetry slots (`ARR PE`, `CAP ΔV`, `BURN T-`, `G-LOSS`) and 11 Command Palette actions (`Alt + Shift + M` → Burst Suite, `Alt + Shift + C` → Burst Perf/A-B).

## Hotkeys & API

- **`Alt + Shift + M`** (or Toolbar button): Toggle Maneuver Workbench (opens native `VectorHUD` `BURST` tab when `VectorHUD` is present)
- **`Alt + Shift + C`**: Toggle Burst Performance Telemetry & live Stock A/B benchmark (opens `VectorHUD` `BURST → CFG` when `VectorHUD` is present)
- **`MoarConicsAPI`**: Public zero-allocation static API for `VectorHUD` and third-party mods.

## License

MIT — see [LICENSE](LICENSE).
