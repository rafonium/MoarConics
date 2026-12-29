using MoarConics.Burst;
using UnityEngine;

namespace MoarConics
{
    /// <summary>
    /// Lightweight diagnostic &amp; A/B benchmark overlay (toggle with <c>Alt+Shift+C</c>).
    /// Zero rendering cost and zero Stopwatch syscall overhead when hidden.
    /// </summary>
    internal sealed class MoarConicsWindow
    {
        private const int WindowId = 48192041;
        private readonly MoarConicsSettings settings;
        private readonly PatchedConicsBridge conicsBridge;
        private readonly HarmonyOptionalBridge harmonyBridge;

        private Rect windowRect = new Rect(520f, 80f, 445f, 395f);
        private bool stylesInitialized;
        private GUIStyle headerStyle;
        private GUIStyle badgeActiveStyle;
        private GUIStyle badgeFallbackStyle;
        private GUIStyle monoStyle;

        public MoarConicsWindow(
            MoarConicsSettings settings,
            PatchedConicsBridge conicsBridge,
            HarmonyOptionalBridge harmonyBridge)
        {
            this.settings = settings;
            this.conicsBridge = conicsBridge;
            this.harmonyBridge = harmonyBridge;
        }

        public void CheckHotkey()
        {
            bool alt = Input.GetKey(KeyCode.LeftAlt) || Input.GetKey(KeyCode.RightAlt);
            bool shift = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);
            if (alt && shift && Input.GetKeyDown(KeyCode.C))
                settings.ShowTelemetryWindow = !settings.ShowTelemetryWindow;

            MoarConicsStats.CollectDetailedTimings = settings.ShowTelemetryWindow;
        }

        public void OnGUI()
        {
            if (!settings.ShowTelemetryWindow)
                return;

            EnsureStyles();
            windowRect = GUILayout.Window(
                WindowId,
                windowRect,
                DrawWindow,
                "MoarConics — Burst Performance Telemetry (Alt+Shift+C)",
                HighLogic.Skin.window);
        }

        private void EnsureStyles()
        {
            if (stylesInitialized)
                return;

            headerStyle = new GUIStyle(HighLogic.Skin.label) { fontStyle = FontStyle.Bold };
            badgeActiveStyle = new GUIStyle(HighLogic.Skin.label) { fontStyle = FontStyle.Bold };
            badgeActiveStyle.normal.textColor = new Color(0.45f, 0.95f, 0.55f);

            badgeFallbackStyle = new GUIStyle(HighLogic.Skin.label) { fontStyle = FontStyle.Bold };
            badgeFallbackStyle.normal.textColor = new Color(1.0f, 0.75f, 0.35f);

            monoStyle = new GUIStyle(HighLogic.Skin.label) { fontSize = 11, wordWrap = false };
            stylesInitialized = true;
        }

        private void DrawWindow(int id)
        {
            bool burstOrbit = OrbitSolverBurstKernels.IsBurstActive;
            bool burstAll = burstOrbit &&
                            MechJebBurstKernels.IsBurstActive &&
                            ManeuverOptimizerBurst.IsBurstActive &&
                            MultiOrbitScannerBurst.IsBurstActive &&
                            FiniteBurnBurst.IsBurstActive;

            GUILayout.BeginVertical();

            GUILayout.BeginHorizontal();
            GUILayout.Label("KSPBurst Engine:", headerStyle, GUILayout.Width(120f));
            if (burstAll)
                GUILayout.Label("ALL 14 KERNELS ACTIVE (AVX2 Native)", badgeActiveStyle);
            else if (burstOrbit)
                GUILayout.Label("PARTIAL BURST ACTIVE", badgeFallbackStyle);
            else
                GUILayout.Label("MANAGED FALLBACK (Burst disabled)", badgeFallbackStyle);
            GUILayout.EndHorizontal();

            string soiEffective = conicsBridge.EffectiveUseBspSoi
                ? (conicsBridge.DetectedKspcfBsp ? "BSP (KSPCF anti-flicker)" : "BSP")
                : "Conic (Stock Newton)";
            GUILayout.Label($"SOI Solver: {settings.SoiSolverMode} -> {soiEffective}  |  Cached Bodies: {conicsBridge.CachedBodyCount}", monoStyle);
            GUILayout.Label($"MechJeb2 Porkchop: {(harmonyBridge.MechJebPorkchopPatched ? "Hooked (AVX2)" : "Off")}  |  NextCloseAppr: {(harmonyBridge.NextCloseApproachPatched ? "Hooked" : "Off")}", monoStyle);

            GUILayout.Space(6f);

            settings.Enabled = GUILayout.Toggle(settings.Enabled, " Master Enable (uncheck for live Stock A/B benchmark)");

            GUILayout.BeginHorizontal();
            settings.EnablePatchedConics = GUILayout.Toggle(settings.EnablePatchedConics, " CalculatePatch");
            settings.EnableOrbitSolvers = GUILayout.Toggle(settings.EnableOrbitSolvers, " Orbit Solvers");
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            settings.EnableNextCloseApproach = GUILayout.Toggle(settings.EnableNextCloseApproach, " NextCloseAppr");
            settings.EnableMechJebBurst = GUILayout.Toggle(settings.EnableMechJebBurst, " MechJeb Porkchop");
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            GUILayout.Label("SOI Mode:", GUILayout.Width(68f));
            if (GUILayout.Button(settings.SoiSolverMode == SoiSolverPreference.Auto ? "[Auto]" : "Auto"))
                settings.SoiSolverMode = SoiSolverPreference.Auto;
            if (GUILayout.Button(settings.SoiSolverMode == SoiSolverPreference.BSP ? "[BSP]" : "BSP"))
                settings.SoiSolverMode = SoiSolverPreference.BSP;
            if (GUILayout.Button(settings.SoiSolverMode == SoiSolverPreference.Conic ? "[Conic]" : "Conic"))
                settings.SoiSolverMode = SoiSolverPreference.Conic;
            GUILayout.EndHorizontal();

            GUILayout.Space(8f);
            GUILayout.Label("Live Solver Telemetry (avg us/call while open):", headerStyle);

            DrawMetricRow("CalculatePatch", MoarConicsStats.CalculatePatch);
            DrawMetricRow("FindClosestPts", MoarConicsStats.FindClosestPoints);
            DrawMetricRow("ClosestAppr", MoarConicsStats.SolveClosestApproach);
            DrawMetricRow("SolveSOI", MoarConicsStats.SolveSOI);
            DrawMetricRow("NextCloseAppr", MoarConicsStats.NextCloseApproach);

            GUILayout.Label(
                $"AutoTune: {MoarConicsStats.OptimizerRuns} ({MoarConicsStats.LastOptimizerMs:F1}ms) | " +
                $"Scan: {MoarConicsStats.MultiOrbitScans} ({MoarConicsStats.LastScanMs:F2}ms) | " +
                $"RK4: {MoarConicsStats.FiniteBurnRuns} ({MoarConicsStats.LastFiniteBurnMs:F2}ms)",
                monoStyle);

            if (MoarConicsStats.PorkchopGrids > 0)
            {
                GUILayout.Label(
                    $"MJ Porkchop: {MoarConicsStats.PorkchopGrids} grids | {MoarConicsStats.PorkchopCells:N0} cells | last={MoarConicsStats.LastPorkchopMs:F1} ms",
                    monoStyle);
            }

            GUILayout.Space(8f);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Workbench"))
                settings.ShowWorkbenchWindow = !settings.ShowWorkbenchWindow;
            if (GUILayout.Button("Reset Stats"))
                MoarConicsStats.Reset();
            if (GUILayout.Button("Save"))
                settings.Save();
            if (GUILayout.Button("Close"))
                settings.ShowTelemetryWindow = false;
            GUILayout.EndHorizontal();

            GUILayout.EndVertical();
            GUI.DragWindow();
        }

        private void DrawMetricRow(string label, TimingMetric m)
        {
            GUILayout.Label(
                $"{label,-15} Burst: {m.BurstCalls,7} ({m.BurstAvgUs,5:F1} us) | Stock: {m.StockCalls,7} ({m.StockAvgUs,5:F1} us)",
                monoStyle);
        }
    }
}
