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
        private GUISkin matteSkin;
        private Texture2D texPopupBg;
        private Texture2D texWellBg;
        private Texture2D texSurface1;
        private Texture2D texSurface2;
        private Texture2D texAccentFill;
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
            GUISkin prevSkin = GUI.skin;
            GUI.skin = matteSkin;
            windowRect = GUILayout.Window(
                WindowId,
                windowRect,
                DrawWindow,
                "MoarConics — Burst Performance Telemetry (Alt+Shift+C)",
                matteSkin.window);
            GUI.skin = prevSkin;
        }

        private static Texture2D MakeSolidTex(Color c)
        {
            var t = new Texture2D(1, 1, TextureFormat.RGBA32, false) { hideFlags = HideFlags.HideAndDontSave };
            t.SetPixel(0, 0, c);
            t.Apply();
            return t;
        }

        private void EnsureStyles()
        {
            if (stylesInitialized)
                return;

            texPopupBg = MakeSolidTex(new Color(0.055f, 0.071f, 0.094f, 0.97f));
            texWellBg = MakeSolidTex(new Color(0.020f, 0.027f, 0.039f, 1.00f));
            texSurface1 = MakeSolidTex(new Color(0.075f, 0.094f, 0.133f, 1.00f));
            texSurface2 = MakeSolidTex(new Color(0.110f, 0.141f, 0.196f, 1.00f));
            texAccentFill = MakeSolidTex(new Color(0.100f, 0.255f, 0.355f, 1.00f));

            Color fg = new Color(0.957f, 0.969f, 0.980f, 1f);
            Color fg2 = new Color(0.780f, 0.820f, 0.875f, 1f);

            matteSkin = Object.Instantiate(HighLogic.Skin);
            matteSkin.hideFlags = HideFlags.HideAndDontSave;

            matteSkin.window = new GUIStyle(HighLogic.Skin.window) { border = new RectOffset(0, 0, 0, 0) };
            matteSkin.window.normal.background = texPopupBg;
            matteSkin.window.onNormal.background = texPopupBg;
            matteSkin.window.normal.textColor = fg;
            matteSkin.window.onNormal.textColor = fg;

            matteSkin.box = new GUIStyle(HighLogic.Skin.box) { border = new RectOffset(0, 0, 0, 0) };
            matteSkin.box.normal.background = texWellBg;
            matteSkin.box.normal.textColor = fg2;

            matteSkin.button = new GUIStyle(HighLogic.Skin.button) { border = new RectOffset(0, 0, 0, 0) };
            matteSkin.button.normal.background = texSurface1;
            matteSkin.button.hover.background = texSurface2;
            matteSkin.button.active.background = texAccentFill;
            matteSkin.button.onNormal.background = texAccentFill;
            matteSkin.button.onHover.background = texAccentFill;
            matteSkin.button.normal.textColor = fg2;
            matteSkin.button.hover.textColor = fg;
            matteSkin.button.active.textColor = fg;

            matteSkin.label = new GUIStyle(HighLogic.Skin.label);
            matteSkin.label.normal.textColor = fg2;

            headerStyle = new GUIStyle(matteSkin.label) { fontStyle = FontStyle.Bold };
            headerStyle.normal.textColor = fg;
            badgeActiveStyle = new GUIStyle(matteSkin.label) { fontStyle = FontStyle.Bold };
            badgeActiveStyle.normal.textColor = new Color(0.133f, 0.773f, 0.369f);

            badgeFallbackStyle = new GUIStyle(matteSkin.label) { fontStyle = FontStyle.Bold };
            badgeFallbackStyle.normal.textColor = new Color(0.961f, 0.620f, 0.043f);

            monoStyle = new GUIStyle(matteSkin.label) { fontSize = 11, wordWrap = false };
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

            GUILayout.Space(6f);
            GUILayout.Label("Vector Orbit Lines Overhaul (1-Draw-Call AA Renderer):", headerStyle);

            bool prevVec = settings.EnableVectorOrbitLines;
            settings.EnableVectorOrbitLines = GUILayout.Toggle(settings.EnableVectorOrbitLines, " Replace Stock Orbit Lines (Map + Tracking Station)");
            if (settings.EnableVectorOrbitLines != prevVec)
                settings.NotifyVisualChanged();

            if (settings.EnableVectorOrbitLines)
            {
                GUILayout.BeginHorizontal();
                if (GUILayout.Button($"Theme: {settings.OrbitTheme}"))
                {
                    settings.OrbitTheme = (OrbitLineTheme)(((int)settings.OrbitTheme + 1) % 3);
                    settings.NotifyVisualChanged();
                }
                if (GUILayout.Button($"Mnv: {settings.ManeuverLineStyle}"))
                {
                    settings.ManeuverLineStyle = (OrbitManeuverStyle)(((int)settings.ManeuverLineStyle + 1) % 3);
                    settings.NotifyVisualChanged();
                }
                if (GUILayout.Button($"FB: {settings.FiniteBurnDisplayMode}"))
                {
                    settings.FiniteBurnDisplayMode = (OrbitFiniteBurnMode)(((int)settings.FiniteBurnDisplayMode + 1) % 3);
                    settings.NotifyVisualChanged();
                }
                if (GUILayout.Button($"Perf: {settings.OrbitPerf}"))
                {
                    settings.OrbitPerf = (OrbitPerfMode)(((int)settings.OrbitPerf + 1) % 2);
                    settings.NotifyVisualChanged();
                }
                GUILayout.EndHorizontal();

                GUILayout.BeginHorizontal();
                bool prevFade = settings.OrbitDirectionalFade;
                bool prevAtmo = settings.OrbitAtmoHandoff;
                bool prevGizmo = settings.OrbitCalmGizmo;
                settings.OrbitDirectionalFade = GUILayout.Toggle(settings.OrbitDirectionalFade, " DirFade");
                settings.OrbitAtmoHandoff = GUILayout.Toggle(settings.OrbitAtmoHandoff, " AtmoClip");
                settings.OrbitEdgeOnClickFix = GUILayout.Toggle(settings.OrbitEdgeOnClickFix, " EdgeClick");
                settings.OrbitSmartSnap = GUILayout.Toggle(settings.OrbitSmartSnap, " AltSnap");
                settings.OrbitCalmGizmo = GUILayout.Toggle(settings.OrbitCalmGizmo, " CalmGizmo");
                if (settings.OrbitDirectionalFade != prevFade || settings.OrbitAtmoHandoff != prevAtmo || settings.OrbitCalmGizmo != prevGizmo)
                    settings.NotifyVisualChanged();
                GUILayout.EndHorizontal();

                GUILayout.Label(
                    $"Orbit Mesh: {(MoarConicsStats.OrbitRendererActive ? "1 DC" : "IDLE")} | " +
                    $"Orbits: {MoarConicsStats.OrbitRenderedCount} (culled {MoarConicsStats.OrbitCulledCount}) | " +
                    $"Verts: {MoarConicsStats.OrbitVertexCount:N0} | Last: {MoarConicsStats.OrbitLastRebuildMs:F2} ms",
                    monoStyle);
            }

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
