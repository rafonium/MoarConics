using System;
using KSP.UI.Screens;
using MoarConics.Burst;
using UnityEngine;

namespace MoarConics
{
    /// <summary>
    /// Entry-point addon initialized at <see cref="KSPAddon.Startup.MainMenu"/> (once),
    /// strictly after KSPBurst compiles <c>lib_burst_generated.dll</c> and after
    /// <c>KSPCommunityFixes</c> installs its <c>Orbit.SolveSOI</c> delegate.
    /// </summary>
    [KSPAddon(KSPAddon.Startup.MainMenu, true)]
    public sealed class MoarConicsAddon : MonoBehaviour
    {
        public static MoarConicsAddon Instance { get; private set; }

        private MoarConicsSettings settings;
        private PatchedConicsBridge conicsBridge;
        private HarmonyOptionalBridge harmonyBridge;
        private TrajectoriesHandoffBridge trajBridge;
        private OrbitClickEnhancer clickEnhancer;
        private ManeuverNodeTools tools;
        private MoarConicsWindow telemetryWindow;
        private ManeuverWorkbenchWindow workbenchWindow;
        private VectorOrbitRenderer orbitRenderer;
        private ApplicationLauncherButton toolbarButton;
        private Texture2D toolbarIcon;
        private bool externalUiManaged;

        internal MoarConicsSettings Settings => settings;
        internal PatchedConicsBridge ConicsBridge => conicsBridge;
        internal HarmonyOptionalBridge HarmonyBridge => harmonyBridge;
        internal ManeuverNodeTools Tools => tools;
        internal OrbitClickEnhancer ClickEnhancer => clickEnhancer;

        internal bool ExternalUiManaged
        {
            get => externalUiManaged;
            set
            {
                if (externalUiManaged == value)
                    return;
                externalUiManaged = value;
                if (value)
                {
                    if (settings != null)
                    {
                        settings.ShowWorkbenchWindow = false;
                        settings.ShowTelemetryWindow = false;
                    }
                    workbenchWindow?.Dispose();
                    UnregisterToolbarButton(HighLogic.LoadedScene);
                }
                else
                {
                    if (ApplicationLauncher.Ready)
                        RegisterToolbarButton();
                }
            }
        }

        private void Awake()
        {
            if (Instance != null && Instance != this)
            {
                Destroy(gameObject);
                return;
            }

            Instance = this;
            DontDestroyOnLoad(gameObject);

            try
            {
                settings = MoarConicsSettings.Load();

                // Force-initialize all 13 Burst LLVM-12 function pointers after KSPBurst finishes loading
                OrbitSolverBurstKernels.ForceReinitialize();
                MechJebBurstKernels.ForceReinitialize();
                ManeuverOptimizerBurst.ForceReinitialize();
                MultiOrbitScannerBurst.ForceReinitialize();
                FiniteBurnBurst.ForceReinitialize();

                conicsBridge = new PatchedConicsBridge(settings);
                conicsBridge.Install();

                harmonyBridge = new HarmonyOptionalBridge();
                harmonyBridge.Install(settings);

                trajBridge = new TrajectoriesHandoffBridge();
                clickEnhancer = new OrbitClickEnhancer(settings);
                clickEnhancer.Install();

                tools = new ManeuverNodeTools(settings, conicsBridge);
                telemetryWindow = new MoarConicsWindow(settings, conicsBridge, harmonyBridge);
                workbenchWindow = new ManeuverWorkbenchWindow(settings, tools);

                GameEvents.onGameSceneLoadRequested.Add(OnSceneLoadRequested);
                GameEvents.onFlightReady.Add(OnFlightReady);
                GameEvents.onVesselChange.Add(OnVesselChange);
                GameEvents.onStageActivate.Add(OnStageActivate);
                GameEvents.onVesselWasModified.Add(OnVesselWasModified);
                GameEvents.onGUIApplicationLauncherReady.Add(RegisterToolbarButton);
                GameEvents.onGUIApplicationLauncherUnreadifying.Add(UnregisterToolbarButton);

                bool allBurst = OrbitSolverBurstKernels.IsBurstActive &&
                                MechJebBurstKernels.IsBurstActive &&
                                ManeuverOptimizerBurst.IsBurstActive &&
                                MultiOrbitScannerBurst.IsBurstActive &&
                                FiniteBurnBurst.IsBurstActive;

                string soiDesc = conicsBridge.EffectiveUseBspSoi
                    ? (conicsBridge.DetectedKspcfBsp ? "BSP (KSPCF anti-flicker preserved)" : "BSP")
                    : "Conic";

                Debug.Log(
                    "[MoarConics] Wernher's AVX2 Slide Rule v0.7 ONLINE! " +
                    $"BurstLLVM={allBurst} | SOI={settings.SoiSolverMode}->{soiDesc} | " +
                    $"VectorOrbits={settings.EnableVectorOrbitLines} (Hook={harmonyBridge.OrbitSuppressionPatched}, Theme={settings.OrbitTheme}, Style={settings.ManeuverLineStyle}, FB={settings.FiniteBurnDisplayMode}) | " +
                    $"NextCloseAppr={harmonyBridge.NextCloseApproachPatched} | " +
                    $"MechJebPorkchop={harmonyBridge.MechJebPorkchopPatched} | " +
                    $"MechJebIgnition={harmonyBridge.MechJebIgnitionPatched}");
            }
            catch (Exception ex)
            {
                Debug.LogError("[MoarConics] Startup failed cleanly without breaking KSP: " + ex);
            }
        }

        private void OnSceneLoadRequested(GameScenes scene)
        {
            conicsBridge?.InvalidateCache();
            tools?.InvalidateCaches();
            DetachMapOverlay();
        }

        private void OnFlightReady()
        {
            AttachMapOverlay();
            tools?.ApplyDefaultPatchLimitIfConfigured(FlightGlobals.ActiveVessel);
        }

        private void OnVesselChange(Vessel v)
        {
            tools?.CancelPreview();
            tools?.InvalidateCaches();
            tools?.ApplyDefaultPatchLimitIfConfigured(v);
        }

        private void OnStageActivate(int stage)
        {
            tools?.InvalidateCaches();
        }

        private void OnVesselWasModified(Vessel v)
        {
            if (v != null && v == FlightGlobals.ActiveVessel)
                tools?.InvalidateCaches();
        }

        private void AttachMapOverlay()
        {
            if (orbitRenderer != null)
                return;
            if (PlanetariumCamera.Camera == null)
                return;

            orbitRenderer = PlanetariumCamera.Camera.gameObject.GetComponent<VectorOrbitRenderer>();
            if (orbitRenderer == null)
                orbitRenderer = PlanetariumCamera.Camera.gameObject.AddComponent<VectorOrbitRenderer>();
            orbitRenderer.Bind(tools, settings, trajBridge, clickEnhancer);
        }

        private void DetachMapOverlay()
        {
            OrbitSuppressionPatches.RendererReady = false;
            OrbitSuppressionPatches.ClearFrameData();
            if (orbitRenderer != null)
            {
                Destroy(orbitRenderer);
                orbitRenderer = null;
            }
        }

        private void RegisterToolbarButton()
        {
            if (externalUiManaged || toolbarButton != null || ApplicationLauncher.Instance == null)
                return;
            if (toolbarIcon == null)
                toolbarIcon = BuildProceduralConicIcon();

            toolbarButton = ApplicationLauncher.Instance.AddModApplication(
                onTrue: () => settings.ShowWorkbenchWindow = true,
                onFalse: () => settings.ShowWorkbenchWindow = false,
                onHover: null,
                onHoverOut: null,
                onEnable: null,
                onDisable: null,
                visibleInScenes: ApplicationLauncher.AppScenes.FLIGHT | ApplicationLauncher.AppScenes.MAPVIEW,
                texture: toolbarIcon);
        }

        private void UnregisterToolbarButton(GameScenes scene)
        {
            if (toolbarButton != null && ApplicationLauncher.Instance != null)
            {
                ApplicationLauncher.Instance.RemoveModApplication(toolbarButton);
                toolbarButton = null;
            }
        }

        /// <summary>
        /// Generates a crisp 38x38 orbital conic + maneuver vector icon procedurally (zero asset files needed).
        /// </summary>
        private static Texture2D BuildProceduralConicIcon()
        {
            const int sz = 38;
            Texture2D tex = new Texture2D(sz, sz, TextureFormat.ARGB32, false);
            Color32 bg = new Color32(20, 26, 34, 225);
            Color32 border = new Color32(66, 86, 108, 255);
            Color32 orbitCol = new Color32(72, 218, 255, 255);
            Color32 burnCol = new Color32(255, 168, 48, 255);
            Color32 planetCol = new Color32(95, 232, 138, 255);

            Color32[] px = new Color32[sz * sz];
            float cx = sz * 0.5f;
            float cy = sz * 0.5f;

            for (int y = 0; y < sz; y++)
            {
                for (int x = 0; x < sz; x++)
                {
                    bool edge = x == 0 || y == 0 || x == sz - 1 || y == sz - 1;
                    Color32 c = edge ? border : bg;

                    // Elliptical conic ring
                    float dx = (x - cx) * 0.85f + (y - cy) * 0.52f;
                    float dy = -(x - cx) * 0.52f + (y - cy) * 0.85f;
                    float ell = (dx * dx) / (13.5f * 13.5f) + (dy * dy) / (8.5f * 8.5f);
                    if (Mathf.Abs(ell - 1.0f) < 0.22f)
                        c = orbitCol;

                    // Focus planet dot
                    float pd = Mathf.Sqrt((x - (cx - 4.5f)) * (x - (cx - 4.5f)) + (y - (cy - 2.5f)) * (y - (cy - 2.5f)));
                    if (pd < 3.6f)
                        c = planetCol;

                    // Amber maneuver node burn flare on top-right
                    float nd = Mathf.Sqrt((x - (cx + 8.5f)) * (x - (cx + 8.5f)) + (y - (cy + 5.5f)) * (y - (cy + 5.5f)));
                    if (nd < 3.2f)
                        c = burnCol;

                    px[y * sz + x] = c;
                }
            }

            tex.SetPixels32(px);
            tex.Apply(false, true);
            return tex;
        }

        private void Update()
        {
            if (!externalUiManaged)
            {
                telemetryWindow?.CheckHotkey();
                workbenchWindow?.CheckHotkey();
            }

            if (HighLogic.LoadedSceneIsFlight)
            {
                Vessel v = FlightGlobals.ActiveVessel;
                tools?.TickStockGizmoUndoTracker(v);

                // Keep unified VectorOrbitRenderer attached in Flight Map View
                if (orbitRenderer == null && MapView.MapIsEnabled && PlanetariumCamera.Camera != null)
                    AttachMapOverlay();
                orbitRenderer?.SyncReadyBeforeLateUpdate();

                if (externalUiManaged)
                {
                    bool needFb = MapView.MapIsEnabled && settings != null &&
                                  (settings.EnableVectorOrbitLines
                                      ? settings.FiniteBurnDisplayMode != OrbitFiniteBurnMode.Impulsive
                                      : settings.GhostMode != FiniteBurnGhostMode.Off);
                    if (needFb)
                        tools?.RefreshFiniteBurnIfDirty();
                }
                else
                {
                    workbenchWindow?.UpdateBackgroundWork();
                    if (MapView.MapIsEnabled && settings != null && settings.EnableVectorOrbitLines &&
                        settings.FiniteBurnDisplayMode != OrbitFiniteBurnMode.Impulsive)
                    {
                        tools?.RefreshFiniteBurnIfDirty();
                    }
                }
            }
            else if (HighLogic.LoadedScene == GameScenes.TRACKSTATION)
            {
                // Full Vector Orbit Overhaul in Tracking Station too!
                if (orbitRenderer == null && PlanetariumCamera.Camera != null)
                    AttachMapOverlay();
                orbitRenderer?.SyncReadyBeforeLateUpdate();
            }
            else if (OrbitSuppressionPatches.RendererReady)
            {
                OrbitSuppressionPatches.RendererReady = false;
            }
        }

        private void OnGUI()
        {
            if (externalUiManaged)
                return;
            telemetryWindow?.OnGUI();
            workbenchWindow?.OnGUI();
        }

        private void OnDestroy()
        {
            if (Instance == this)
                Instance = null;

            GameEvents.onGameSceneLoadRequested.Remove(OnSceneLoadRequested);
            GameEvents.onFlightReady.Remove(OnFlightReady);
            GameEvents.onVesselChange.Remove(OnVesselChange);
            GameEvents.onStageActivate.Remove(OnStageActivate);
            GameEvents.onVesselWasModified.Remove(OnVesselWasModified);
            GameEvents.onGUIApplicationLauncherReady.Remove(RegisterToolbarButton);
            GameEvents.onGUIApplicationLauncherUnreadifying.Remove(UnregisterToolbarButton);

            UnregisterToolbarButton(GameScenes.MAINMENU);
            if (toolbarIcon != null)
            {
                Destroy(toolbarIcon);
                toolbarIcon = null;
            }

            DetachMapOverlay();
            clickEnhancer?.Dispose();
            workbenchWindow?.Dispose();
            harmonyBridge?.Dispose();
            conicsBridge?.Dispose();
        }
    }
}
