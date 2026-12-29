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
        private ManeuverNodeTools tools;
        private MoarConicsWindow telemetryWindow;
        private ManeuverWorkbenchWindow workbenchWindow;
        private FiniteBurnMapOverlay mapOverlay;
        private ApplicationLauncherButton toolbarButton;
        private Texture2D toolbarIcon;
        private bool externalUiManaged;

        internal MoarConicsSettings Settings => settings;
        internal PatchedConicsBridge ConicsBridge => conicsBridge;
        internal HarmonyOptionalBridge HarmonyBridge => harmonyBridge;
        internal ManeuverNodeTools Tools => tools;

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

                tools = new ManeuverNodeTools(settings, conicsBridge);
                telemetryWindow = new MoarConicsWindow(settings, conicsBridge, harmonyBridge);
                workbenchWindow = new ManeuverWorkbenchWindow(settings, tools);

                GameEvents.onGameSceneLoadRequested.Add(OnSceneLoadRequested);
                GameEvents.onFlightReady.Add(OnFlightReady);
                GameEvents.onVesselChange.Add(OnVesselChange);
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
                    "[MoarConics] Wernher's AVX2 Slide Rule v0.5 ONLINE! " +
                    $"BurstLLVM={allBurst} | SOI={settings.SoiSolverMode}->{soiDesc} | " +
                    $"NextCloseAppr={harmonyBridge.NextCloseApproachPatched} | " +
                    $"MechJebPorkchop={harmonyBridge.MechJebPorkchopPatched} | " +
                    "Workbench: Alt+Shift+M | Perf: Alt+Shift+C");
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
            tools?.InvalidateCaches();
            tools?.ApplyDefaultPatchLimitIfConfigured(v);
        }

        private void AttachMapOverlay()
        {
            if (mapOverlay != null)
                return;
            if (PlanetariumCamera.Camera == null)
                return;

            mapOverlay = PlanetariumCamera.Camera.gameObject.GetComponent<FiniteBurnMapOverlay>();
            if (mapOverlay == null)
                mapOverlay = PlanetariumCamera.Camera.gameObject.AddComponent<FiniteBurnMapOverlay>();
            mapOverlay.Bind(tools, settings);
        }

        private void DetachMapOverlay()
        {
            if (mapOverlay != null)
            {
                Destroy(mapOverlay);
                mapOverlay = null;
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
                if (mapOverlay == null && settings != null && settings.ShowFiniteBurnGhost && MapView.MapIsEnabled)
                    AttachMapOverlay();

                if (externalUiManaged)
                {
                    if (settings != null && settings.ShowFiniteBurnGhost && MapView.MapIsEnabled)
                        tools?.RefreshFiniteBurnIfDirty();
                }
                else
                {
                    workbenchWindow?.UpdateBackgroundWork();
                }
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
            GameEvents.onGUIApplicationLauncherReady.Remove(RegisterToolbarButton);
            GameEvents.onGUIApplicationLauncherUnreadifying.Remove(UnregisterToolbarButton);

            UnregisterToolbarButton(GameScenes.MAINMENU);
            if (toolbarIcon != null)
            {
                Destroy(toolbarIcon);
                toolbarIcon = null;
            }

            DetachMapOverlay();
            workbenchWindow?.Dispose();
            harmonyBridge?.Dispose();
            conicsBridge?.Dispose();
        }
    }
}
