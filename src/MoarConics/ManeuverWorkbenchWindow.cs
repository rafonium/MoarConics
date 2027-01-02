using System;
using System.Globalization;
using MoarConics.Burst;
using UnityEngine;

namespace MoarConics
{
    /// <summary>
    /// Calm, compact 4-tab Maneuver Workbench (<c>Alt+Shift+M</c> or Toolbar button):
    /// Tab 0: Tune (Precise Editor, Snap, Undo/Redo, MOAR Patches, Arrival Telemetry)
    /// Tab 1: Optimize (Burst Auto-Tune Encounter, Apollo Free-Return, Gravity-Assist Chain)
    /// Tab 2: Scan &amp; Lambert (Multi-Orbit Scanner + Real-Time 60 FPS Lambert Slider)
    /// Tab 3: Finite Burn (Multi-Stage RK4 Ghost Preview, Auto-Compensate, Auto Pe-Kick Splitter)
    /// Zero per-frame cost when closed; locks map click-through on hover.
    /// </summary>
    internal sealed class ManeuverWorkbenchWindow
    {
        private const int WindowId = 48192042;
        private const string ClickLockId = "MoarConics_WorkbenchLock";

        private readonly MoarConicsSettings settings;
        private readonly ManeuverNodeTools tools;

        private Rect windowRect = new Rect(60f, 80f, 445f, 470f);
        private int activeTab;
        private bool stylesReady;
        private bool hasClickLock;

        private GUISkin matteSkin;
        private Texture2D texPopupBg;
        private Texture2D texWellBg;
        private Texture2D texSurface1;
        private Texture2D texSurface2;
        private Texture2D texAccentFill;
        private Texture2D texAccent;

        private GUIStyle boldLabel;
        private GUIStyle mutedLabel;
        private GUIStyle accentLabel;
        private GUIStyle warnLabel;
        private GUIStyle monoLabel;
        private GUIStyle activeTabBtn;
        private GUIStyle inactiveTabBtn;

        // Tab 0 (Tune) state
        private double dvStep = 1.0;
        private double utStep = 10.0;
        private string proText = "0";
        private string nrmText = "0";
        private string radText = "0";
        private double syncedDvHash = double.NaN;

        // Tab 1 (Optimize) state
        private int optGoalMode = OptimizeGoalCode.FineTuneEncounter;
        private string optPeKmText = "150";
        private string optIncText = "0";
        private bool optMatchInc = false;
        private string optRetPeKmText = "60";
        private bool optAllowUT = true;
        private int optSecondaryBodyIdx = -1;

        // Tab 2 (Scan & Lambert) state
        private int scanMaxOrbits = 20;
        private float lamDepHours = 0.25f;
        private float lamTofHours = 6.0f;
        private float lamMaxDepHours = 24f;
        private float lamMaxTofHours = 120f;
        private int lamNumRevs = 0;
        private bool lamLiveScrub = false;
        private float lastLamDep = -1f;
        private float lastLamTof = -1f;
        private int lastLamRev = -1;

        // Tab 3 (Finite Burn) state
        private int desiredKicks = 0; // 0 = auto from MaxKickBurnSeconds

        public ManeuverWorkbenchWindow(MoarConicsSettings settings, ManeuverNodeTools tools)
        {
            this.settings = settings;
            this.tools = tools;
        }

        public void CheckHotkey()
        {
            bool alt = Input.GetKey(KeyCode.LeftAlt) || Input.GetKey(KeyCode.RightAlt);
            bool shift = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);
            if (alt && shift && Input.GetKeyDown(KeyCode.M))
                settings.ShowWorkbenchWindow = !settings.ShowWorkbenchWindow;
        }

        public void UpdateBackgroundWork()
        {
            tools.ForceShowGhostFromUi = settings.ShowWorkbenchWindow && activeTab == 3;
            tools.ActiveGhostNodeIndex = tools.SelectedNodeIndex;

            bool needFiniteBurn = (settings.GhostMode != FiniteBurnGhostMode.Off && MapView.MapIsEnabled) ||
                                  (settings.ShowWorkbenchWindow && activeTab == 3);
            if (needFiniteBurn)
                tools.RefreshFiniteBurnIfDirty();

            if (settings.ShowWorkbenchWindow && activeTab == 0)
                tools.RefreshArrivalTelemetryIfDirty();
        }

        public void OnGUI()
        {
            if (!settings.ShowWorkbenchWindow || !HighLogic.LoadedSceneIsFlight)
            {
                ReleaseClickLock();
                return;
            }

            EnsureStyles();

            GUISkin prevSkin = GUI.skin;
            GUI.skin = matteSkin;
            windowRect = GUILayout.Window(
                WindowId,
                windowRect,
                DrawWindow,
                "MoarConics — Maneuver Workbench (Alt+Shift+M)",
                matteSkin.window);
            GUI.skin = prevSkin;

            // Prevent mouse clicks inside Workbench from clicking through onto Map View orbit lines/nodes
            Vector2 mousePos = new Vector2(Input.mousePosition.x, Screen.height - Input.mousePosition.y);
            if (windowRect.Contains(mousePos))
                AcquireClickLock();
            else
                ReleaseClickLock();
        }

        public void Dispose()
        {
            ReleaseClickLock();
        }

        private void AcquireClickLock()
        {
            if (hasClickLock)
                return;
            InputLockManager.SetControlLock(ControlTypes.MAP_UI, ClickLockId);
            hasClickLock = true;
        }

        private void ReleaseClickLock()
        {
            if (!hasClickLock)
                return;
            InputLockManager.RemoveControlLock(ClickLockId);
            hasClickLock = false;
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
            if (stylesReady)
                return;

            texPopupBg = MakeSolidTex(new Color(0.055f, 0.071f, 0.094f, 0.97f));
            texWellBg = MakeSolidTex(new Color(0.020f, 0.027f, 0.039f, 1.00f));
            texSurface1 = MakeSolidTex(new Color(0.075f, 0.094f, 0.133f, 1.00f));
            texSurface2 = MakeSolidTex(new Color(0.110f, 0.141f, 0.196f, 1.00f));
            texAccentFill = MakeSolidTex(new Color(0.088f, 0.215f, 0.295f, 1.00f));
            texAccent = MakeSolidTex(new Color(0.220f, 0.741f, 0.973f, 1.00f));

            Color fg = new Color(0.957f, 0.969f, 0.980f, 1f);
            Color fg2 = new Color(0.780f, 0.820f, 0.875f, 1f);
            Color accent = new Color(0.220f, 0.741f, 0.973f, 1f);

            matteSkin = UnityEngine.Object.Instantiate(HighLogic.Skin);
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

            matteSkin.textField = new GUIStyle(HighLogic.Skin.textField) { border = new RectOffset(0, 0, 0, 0) };
            matteSkin.textField.normal.background = texWellBg;
            matteSkin.textField.hover.background = texWellBg;
            matteSkin.textField.focused.background = texSurface1;
            matteSkin.textField.active.background = texSurface1;
            matteSkin.textField.normal.textColor = fg;
            matteSkin.textField.focused.textColor = accent;

            matteSkin.horizontalSlider = new GUIStyle(HighLogic.Skin.horizontalSlider) { border = new RectOffset(0, 0, 0, 0) };
            matteSkin.horizontalSlider.normal.background = texWellBg;
            matteSkin.horizontalSliderThumb = new GUIStyle(HighLogic.Skin.horizontalSliderThumb) { border = new RectOffset(0, 0, 0, 0) };
            matteSkin.horizontalSliderThumb.normal.background = texAccent;
            matteSkin.horizontalSliderThumb.hover.background = texAccent;
            matteSkin.horizontalSliderThumb.active.background = texAccent;

            matteSkin.label = new GUIStyle(HighLogic.Skin.label);
            matteSkin.label.normal.textColor = fg2;

            boldLabel = new GUIStyle(matteSkin.label) { fontStyle = FontStyle.Bold };
            boldLabel.normal.textColor = fg;
            mutedLabel = new GUIStyle(matteSkin.label) { fontSize = 11 };
            mutedLabel.normal.textColor = new Color(0.56f, 0.62f, 0.70f);

            accentLabel = new GUIStyle(matteSkin.label) { fontStyle = FontStyle.Bold };
            accentLabel.normal.textColor = new Color(0.133f, 0.773f, 0.369f);

            warnLabel = new GUIStyle(matteSkin.label) { fontStyle = FontStyle.Bold };
            warnLabel.normal.textColor = new Color(0.961f, 0.620f, 0.043f);

            monoLabel = new GUIStyle(matteSkin.label) { fontSize = 11, wordWrap = false };

            activeTabBtn = new GUIStyle(matteSkin.button) { fontStyle = FontStyle.Bold };
            activeTabBtn.normal.background = texAccentFill;
            activeTabBtn.hover.background = texAccentFill;
            activeTabBtn.normal.textColor = accent;
            activeTabBtn.hover.textColor = fg;
            inactiveTabBtn = new GUIStyle(matteSkin.button);

            stylesReady = true;
        }

        private void DrawWindow(int id)
        {
            ManeuverNode node = tools.GetSelectedNode(out Vessel vessel, out PatchedConicSolver solver);

            GUILayout.BeginVertical();

            // Header strip: Node selector + Undo/Redo + Perf shortcut
            DrawHeaderStrip(vessel, solver, node);

            // 4-tab bar
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Tune", activeTab == 0 ? activeTabBtn : inactiveTabBtn)) activeTab = 0;
            if (GUILayout.Button("Optimize", activeTab == 1 ? activeTabBtn : inactiveTabBtn)) activeTab = 1;
            if (GUILayout.Button("Scan & Lambert", activeTab == 2 ? activeTabBtn : inactiveTabBtn)) activeTab = 2;
            if (GUILayout.Button("Finite Burn", activeTab == 3 ? activeTabBtn : inactiveTabBtn)) activeTab = 3;
            GUILayout.EndHorizontal();

            GUILayout.Space(5f);

            switch (activeTab)
            {
                case 0: DrawTuneTab(vessel, solver, node); break;
                case 1: DrawOptimizeTab(vessel, node); break;
                case 2: DrawScanLambertTab(vessel, node); break;
                case 3: DrawFiniteBurnTab(vessel, node); break;
            }

            if (!string.IsNullOrEmpty(tools.StatusMessage))
            {
                GUILayout.Space(5f);
                GUILayout.Label(tools.StatusMessage, mutedLabel);
            }

            GUILayout.EndVertical();
            GUI.DragWindow();
        }

        private void DrawHeaderStrip(Vessel vessel, PatchedConicSolver solver, ManeuverNode node)
        {
            GUILayout.BeginHorizontal();

            int nodeCount = solver != null && solver.maneuverNodes != null ? solver.maneuverNodes.Count : 0;
            if (nodeCount > 0)
            {
                if (GUILayout.Button("<", GUILayout.Width(24f)))
                    tools.SelectedNodeIndex = (tools.SelectedNodeIndex - 1 + nodeCount) % nodeCount;
                GUILayout.Label($"Node {tools.SelectedNodeIndex + 1}/{nodeCount} ({node.DeltaV.magnitude:F1} m/s)", boldLabel, GUILayout.Width(160f));
                if (GUILayout.Button(">", GUILayout.Width(24f)))
                    tools.SelectedNodeIndex = (tools.SelectedNodeIndex + 1) % nodeCount;
            }
            else
            {
                GUILayout.Label("No Maneuver Nodes", mutedLabel, GUILayout.Width(150f));
                if (vessel != null && GUILayout.Button("+ Node", GUILayout.Width(60f)))
                    tools.CreateNodeAt(Planetarium.GetUniversalTime() + 120.0, Vector3d.zero);
            }

            GUILayout.FlexibleSpace();

            GUI.enabled = tools.Undo.CanUndo;
            if (GUILayout.Button("Undo", GUILayout.Width(46f)))
                tools.PerformUndo();
            GUI.enabled = tools.Undo.CanRedo;
            if (GUILayout.Button("Redo", GUILayout.Width(46f)))
                tools.PerformRedo();
            GUI.enabled = true;

            if (GUILayout.Button("Perf", GUILayout.Width(40f)))
                settings.ShowTelemetryWindow = !settings.ShowTelemetryWindow;
            if (GUILayout.Button("X", GUILayout.Width(24f)))
                settings.ShowWorkbenchWindow = false;

            GUILayout.EndHorizontal();
        }

        // ==================== TAB 0: TUNE (PRECISE + MOAR PATCHES + ARRIVAL) ====================

        private void DrawTuneTab(Vessel vessel, PatchedConicSolver solver, ManeuverNode node)
        {
            // MOAR Patches bar
            int curLimit = tools.GetPatchLimit(vessel);
            GUILayout.BeginHorizontal();
            GUILayout.Label($"MOAR Patches: {curLimit}", boldLabel, GUILayout.Width(120f));
            if (GUILayout.Button("-", GUILayout.Width(26f))) tools.SetPatchLimit(vessel, curLimit - 1);
            if (GUILayout.Button("+", GUILayout.Width(26f))) tools.SetPatchLimit(vessel, curLimit + 1);
            if (GUILayout.Button("6", GUILayout.Width(26f))) tools.SetPatchLimit(vessel, 6);
            if (GUILayout.Button("10", GUILayout.Width(30f))) tools.SetPatchLimit(vessel, 10);

            GUILayout.FlexibleSpace();
            PatchRendering.RelativityMode drawMode = tools.GetDrawMode(vessel);
            if (GUILayout.Button("Mode: " + ShortDrawMode(drawMode), GUILayout.Width(115f)))
            {
                int next = ((int)drawMode + 1) % 5;
                tools.SetDrawMode(vessel, (PatchRendering.RelativityMode)next);
            }
            GUILayout.EndHorizontal();

            if (node == null)
            {
                GUILayout.Space(8f);
                GUILayout.Label("Create a maneuver node on the orbit (or click '+ Node' above) to edit.", mutedLabel);
                return;
            }

            // Sync text fields when node changes externally
            double hash = node.DeltaV.x * 13.0 + node.DeltaV.y * 37.0 + node.DeltaV.z * 97.0 + node.UT * 0.1;
            if (hash != syncedDvHash)
            {
                syncedDvHash = hash;
                proText = node.DeltaV.z.ToString("F2", CultureInfo.InvariantCulture);
                nrmText = node.DeltaV.y.ToString("F2", CultureInfo.InvariantCulture);
                radText = node.DeltaV.x.ToString("F2", CultureInfo.InvariantCulture);
            }

            GUILayout.Space(4f);
            // dV Step selector
            GUILayout.BeginHorizontal();
            GUILayout.Label("dV Step:", mutedLabel, GUILayout.Width(58f));
            DrawStepBtn(0.01, "0.01", ref dvStep);
            DrawStepBtn(0.1, "0.1", ref dvStep);
            DrawStepBtn(1.0, "1", ref dvStep);
            DrawStepBtn(10.0, "10", ref dvStep);
            DrawStepBtn(100.0, "100", ref dvStep);
            GUILayout.EndHorizontal();

            // 3 Axes (Prograde = z, Normal = y, RadialOut = x)
            DrawAxisRow("Prograde", ref proText, new Vector3d(0, 0, dvStep), node, 2);
            DrawAxisRow("Normal", ref nrmText, new Vector3d(0, dvStep, 0), node, 1);
            DrawAxisRow("Radial", ref radText, new Vector3d(dvStep, 0, 0), node, 0);

            GUILayout.Space(3f);
            // UT Step & Snap row
            GUILayout.BeginHorizontal();
            GUILayout.Label("UT Step:", mutedLabel, GUILayout.Width(58f));
            DrawStepBtn(1.0, "1s", ref utStep);
            DrawStepBtn(10.0, "10s", ref utStep);
            DrawStepBtn(60.0, "1m", ref utStep);
            DrawStepBtn(3600.0, "1h", ref utStep);
            DrawStepBtn(86400.0, "1d", ref utStep);
            GUILayout.EndHorizontal();

            double dtFromNow = node.UT - Planetarium.GetUniversalTime();
            GUILayout.BeginHorizontal();
            GUILayout.Label($"T {FormatDuration(dtFromNow)}", monoLabel, GUILayout.Width(145f));
            if (GUILayout.Button("-UT", GUILayout.Width(42f))) tools.NudgeSelectedNode(Vector3d.zero, -utStep);
            if (GUILayout.Button("+UT", GUILayout.Width(42f))) tools.NudgeSelectedNode(Vector3d.zero, utStep);
            if (GUILayout.Button("-Orb", GUILayout.Width(42f))) tools.SnapSelectedNode("-Orb");
            if (GUILayout.Button("+Orb", GUILayout.Width(42f))) tools.SnapSelectedNode("+Orb");
            if (GUILayout.Button("Del", GUILayout.Width(36f))) tools.DeleteSelectedNode();
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            GUILayout.Label("Snap:", mutedLabel, GUILayout.Width(42f));
            if (GUILayout.Button("Pe")) tools.SnapSelectedNode("Pe");
            if (GUILayout.Button("Ap")) tools.SnapSelectedNode("Ap");
            if (GUILayout.Button("AN")) tools.SnapSelectedNode("AN");
            if (GUILayout.Button("DN")) tools.SnapSelectedNode("DN");
            if (GUILayout.Button("Zero dV")) tools.SetSelectedNodeExact(Vector3d.zero, node.UT);
            GUILayout.EndHorizontal();

            // Live Arrival & Burn Readout
            GUILayout.Space(6f);
            ArrivalTelemetry arr = tools.ArrivalSummary;
            if (arr.Valid)
            {
                string header = arr.HasEncounter ? $"Encounter Arrival -> {arr.BodyName}" : $"Post-Burn Orbit ({arr.BodyName})";
                GUILayout.Label(header, arr.HasEncounter ? accentLabel : boldLabel);

                string apStr = double.IsInfinity(arr.ApAltitude) ? "Escape" : FormatAlt(arr.ApAltitude);
                GUILayout.Label($"Pe: {FormatAlt(arr.PeAltitude)}   Ap: {apStr}   Inc: {arr.InclinationDeg:F2} deg", monoLabel);

                if (arr.HasEncounter)
                {
                    string lighting = arr.SunPhaseDeg < 75.0 ? "Day" : (arr.SunPhaseDeg > 105.0 ? "Night" : "Terminator");
                    GUILayout.Label($"v_inf: {arr.VInfinity:F0} m/s   Cap(Circ): {arr.CaptureDvCircular:F0} m/s   Cap(Ell): {arr.CaptureDvElliptical:F0} m/s", monoLabel);
                    GUILayout.Label($"Pe Lighting: {lighting} ({arr.SunPhaseDeg:F0} deg)   ETA: {FormatDuration(arr.ArrivalUT - Planetarium.GetUniversalTime())}", monoLabel);
                }

                string fuelTag = arr.FuelSufficient ? "OK" : "INSUFFICIENT DV";
                GUILayout.Label(
                    $"Burn: {FormatDuration(arr.BurnDurationSec)}  |  Start T-{FormatDuration(arr.PreBurnLeadSec)}  |  Fuel: {fuelTag}",
                    arr.FuelSufficient ? monoLabel : warnLabel);
            }
        }

        private void DrawAxisRow(string label, ref string text, Vector3d stepVec, ManeuverNode node, int axisIdx)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(label, GUILayout.Width(64f));
            if (GUILayout.Button("-", GUILayout.Width(28f)))
                tools.NudgeSelectedNode(-stepVec, 0.0);

            string edited = GUILayout.TextField(text, GUILayout.Width(96f));
            if (edited != text)
            {
                text = edited;
                if (double.TryParse(edited, NumberStyles.Float, CultureInfo.InvariantCulture, out double val))
                {
                    Vector3d dv = node.DeltaV;
                    if (axisIdx == 0) dv.x = val;
                    else if (axisIdx == 1) dv.y = val;
                    else dv.z = val;
                    tools.SetSelectedNodeExact(dv, node.UT);
                }
            }

            if (GUILayout.Button("+", GUILayout.Width(28f)))
                tools.NudgeSelectedNode(stepVec, 0.0);

            if (GUILayout.Button("0", GUILayout.Width(24f)))
            {
                Vector3d dv = node.DeltaV;
                if (axisIdx == 0) dv.x = 0.0;
                else if (axisIdx == 1) dv.y = 0.0;
                else dv.z = 0.0;
                tools.SetSelectedNodeExact(dv, node.UT);
            }
            GUILayout.EndHorizontal();
        }

        private void DrawStepBtn(double val, string text, ref double current)
        {
            bool active = Math.Abs(current - val) < 1e-9;
            if (GUILayout.Button(active ? "[" + text + "]" : text))
                current = val;
        }

        // ==================== TAB 1: BURST AUTO-TUNE OPTIMIZER ====================

        private void DrawOptimizeTab(Vessel vessel, ManeuverNode node)
        {
            GUILayout.Label("Burst Multi-SOI Nelder-Mead Optimizer", boldLabel);

            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Fine-Tune Pe/Inc", optGoalMode == OptimizeGoalCode.FineTuneEncounter ? activeTabBtn : inactiveTabBtn))
                optGoalMode = OptimizeGoalCode.FineTuneEncounter;
            if (GUILayout.Button("Free-Return", optGoalMode == OptimizeGoalCode.FreeReturn ? activeTabBtn : inactiveTabBtn))
                optGoalMode = OptimizeGoalCode.FreeReturn;
            if (GUILayout.Button("Assist Chain", optGoalMode == OptimizeGoalCode.GravityAssistChain ? activeTabBtn : inactiveTabBtn))
                optGoalMode = OptimizeGoalCode.GravityAssistChain;
            GUILayout.EndHorizontal();

            CelestialBody primaryTgt = ManeuverNodeTools.GetTargetBodyOrDefaultChild(vessel);
            GUILayout.Label("Primary Target: " + (primaryTgt != null ? primaryTgt.bodyName : "(Set target body in Map View)"), accentLabel);

            GUILayout.BeginHorizontal();
            GUILayout.Label("Target Pe (km):", GUILayout.Width(115f));
            optPeKmText = GUILayout.TextField(optPeKmText, GUILayout.Width(80f));
            optAllowUT = GUILayout.Toggle(optAllowUT, " Tune UT (4D)");
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            optMatchInc = GUILayout.Toggle(optMatchInc, " Lock Inc (deg):", GUILayout.Width(115f));
            optIncText = GUILayout.TextField(optIncText, GUILayout.Width(60f));
            if (GUILayout.Button("0°", GUILayout.Width(32f))) { optMatchInc = true; optIncText = "0"; }
            if (GUILayout.Button("90°", GUILayout.Width(36f))) { optMatchInc = true; optIncText = "90"; }
            GUILayout.EndHorizontal();

            CelestialBody secondaryTgt = null;
            if (optGoalMode == OptimizeGoalCode.FreeReturn)
            {
                secondaryTgt = node != null && node.patch != null ? node.patch.referenceBody : vessel?.mainBody;
                GUILayout.BeginHorizontal();
                GUILayout.Label($"Return Pe ({secondaryTgt?.bodyName ?? "Home"} km):", GUILayout.Width(170f));
                optRetPeKmText = GUILayout.TextField(optRetPeKmText, GUILayout.Width(70f));
                GUILayout.EndHorizontal();
            }
            else if (optGoalMode == OptimizeGoalCode.GravityAssistChain)
            {
                CelestialBody parent = primaryTgt != null ? primaryTgt.referenceBody : vessel?.mainBody;
                if (parent != null && parent.orbitingBodies != null && parent.orbitingBodies.Count > 0)
                {
                    if (optSecondaryBodyIdx < 0 || optSecondaryBodyIdx >= parent.orbitingBodies.Count)
                        optSecondaryBodyIdx = 0;
                    secondaryTgt = parent.orbitingBodies[optSecondaryBodyIdx];

                    GUILayout.BeginHorizontal();
                    GUILayout.Label("Next Body:", GUILayout.Width(75f));
                    if (GUILayout.Button("<", GUILayout.Width(24f)))
                        optSecondaryBodyIdx = (optSecondaryBodyIdx - 1 + parent.orbitingBodies.Count) % parent.orbitingBodies.Count;
                    GUILayout.Label(secondaryTgt.bodyName, boldLabel, GUILayout.Width(100f));
                    if (GUILayout.Button(">", GUILayout.Width(24f)))
                        optSecondaryBodyIdx = (optSecondaryBodyIdx + 1) % parent.orbitingBodies.Count;
                    GUILayout.Label("Pe(km):", GUILayout.Width(48f));
                    optRetPeKmText = GUILayout.TextField(optRetPeKmText, GUILayout.Width(55f));
                    GUILayout.EndHorizontal();
                }
            }

            GUILayout.Space(6f);
            GUI.enabled = node != null && primaryTgt != null;
            if (GUILayout.Button("RUN BURST AUTO-TUNE (Undo-Safe)", GUILayout.Height(28f)))
            {
                double peM = ParseDouble(optPeKmText, 150.0) * 1000.0;
                double incDeg = ParseDouble(optIncText, 0.0);
                double retPeM = ParseDouble(optRetPeKmText, 60.0) * 1000.0;
                tools.RunAutoTune(optGoalMode, primaryTgt, secondaryTgt, peM, incDeg, optMatchInc, retPeM, optAllowUT);
            }
            GUI.enabled = true;

            if (tools.HasOptimizeResult)
            {
                ManeuverOptimizeResult r = tools.LastOptimizeResult;
                GUILayout.Space(4f);
                GUILayout.Label(
                    $"Last Run ({MoarConicsStats.LastOptimizerMs:F1} ms, {r.IterationsUsed} evals): " +
                    (r.HitPrimaryEncounter != 0 ? $"Pe={FormatAlt(r.AchievedPrimaryPeA)}, Inc={r.AchievedPrimaryIncDeg:F2}°" : $"Miss={FormatAlt(r.AchievedMissDistance)}"),
                    monoLabel);
            }
        }

        // ==================== TAB 2: MULTI-ORBIT SCANNER + REAL-TIME LAMBERT ====================

        private void DrawScanLambertTab(Vessel vessel, ManeuverNode node)
        {
            GUILayout.Label("Multi-Orbit Encounter Scanner", boldLabel);
            GUILayout.BeginHorizontal();
            GUILayout.Label($"Orbits: {scanMaxOrbits}", GUILayout.Width(72f));
            if (GUILayout.Button("10", GUILayout.Width(32f))) scanMaxOrbits = 10;
            if (GUILayout.Button("25", GUILayout.Width(32f))) scanMaxOrbits = 25;
            if (GUILayout.Button("50", GUILayout.Width(32f))) scanMaxOrbits = 50;
            if (GUILayout.Button("Scan Now"))
                tools.RunMultiOrbitScan(scanMaxOrbits);
            GUILayout.EndHorizontal();

            int showRows = Math.Min(tools.ScanResultCount, 4);
            for (int i = 0; i < showRows; i++)
            {
                OrbitEncounterCandidate c = tools.ScanResults[i];
                GUILayout.BeginHorizontal();
                string tag = c.InsideSoi != 0 ? "[SOI]" : "     ";
                GUILayout.Label($"+{c.OrbitNumber,-2} {tag} {FormatAlt(c.MissDistance),-9} Ph:{c.PhasingProgradeDv,+6:F1}", monoLabel);
                if (GUILayout.Button("Jump", GUILayout.Width(44f)))
                    tools.JumpOrPhaseToCandidate(in c, applyPhasingBurn: false);
                if (GUILayout.Button("Phase", GUILayout.Width(48f)))
                    tools.JumpOrPhaseToCandidate(in c, applyPhasingBurn: true);
                GUILayout.EndHorizontal();
            }

            GUILayout.Space(8f);
            GUILayout.Label("Real-Time Burst Lambert Planner (60 FPS)", boldLabel);

            // Range presets (LEO/Moon vs Interplanetary)
            GUILayout.BeginHorizontal();
            GUILayout.Label("Range:", mutedLabel, GUILayout.Width(48f));
            if (GUILayout.Button("LEO (6h)")) { lamMaxDepHours = 4f; lamMaxTofHours = 6f; lamDepHours = 0.25f; lamTofHours = 1.5f; }
            if (GUILayout.Button("Moon (7d)")) { lamMaxDepHours = 24f; lamMaxTofHours = 168f; lamDepHours = 1f; lamTofHours = 96f; }
            if (GUILayout.Button("Planet (400d)")) { lamMaxDepHours = 720f; lamMaxTofHours = 9600f; lamDepHours = 24f; lamTofHours = 4800f; }
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            GUILayout.Label($"Dep +{lamDepHours:F1}h", monoLabel, GUILayout.Width(90f));
            lamDepHours = GUILayout.HorizontalSlider(lamDepHours, 0.05f, lamMaxDepHours);
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            GUILayout.Label($"ToF {lamTofHours:F1}h", monoLabel, GUILayout.Width(90f));
            lamTofHours = GUILayout.HorizontalSlider(lamTofHours, 0.1f, lamMaxTofHours);
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            GUILayout.Label("Revs:", mutedLabel, GUILayout.Width(38f));
            if (GUILayout.Button(lamNumRevs == 0 ? "[0]" : "0", GUILayout.Width(30f))) lamNumRevs = 0;
            if (GUILayout.Button(lamNumRevs == 1 ? "[1]" : "1", GUILayout.Width(30f))) lamNumRevs = 1;
            if (GUILayout.Button(lamNumRevs == 2 ? "[2]" : "2", GUILayout.Width(30f))) lamNumRevs = 2;
            lamLiveScrub = GUILayout.Toggle(lamLiveScrub, " Live 60FPS Node");
            GUILayout.EndHorizontal();

            if (lamLiveScrub && (lamDepHours != lastLamDep || lamTofHours != lastLamTof || lamNumRevs != lastLamRev))
            {
                lastLamDep = lamDepHours;
                lastLamTof = lamTofHours;
                lastLamRev = lamNumRevs;
                tools.ComputeAndApplyLambert(lamDepHours * 3600.0, lamTofHours * 3600.0, lamNumRevs, applyToNode: true, recordUndo: false);
            }

            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Solve & Apply Node"))
                tools.ComputeAndApplyLambert(lamDepHours * 3600.0, lamTofHours * 3600.0, lamNumRevs, applyToNode: true, recordUndo: true);
            GUI.enabled = tools.HasLambertResult;
            if (GUILayout.Button("+ Arrival Match Node"))
                tools.CreateArrivalMatchNode();
            GUI.enabled = true;
            GUILayout.EndHorizontal();

            if (tools.HasLambertResult)
            {
                LambertNodeResult lr = tools.LastLambertResult;
                GUILayout.Label($"Dep dV: {lr.DepartureDvMag:F1} m/s  |  Arr dV: {lr.ArrivalDvMag:F1} m/s  |  Total: {lr.DepartureDvMag + lr.ArrivalDvMag:F1} m/s", accentLabel);
            }
        }

        // ==================== TAB 3: FINITE-BURN RK4 & PE-KICK SPLITTER ====================

        private void DrawFiniteBurnTab(Vessel vessel, ManeuverNode node)
        {
            GUILayout.Label("Multi-Stage RK4 Finite-Burn Simulator", boldLabel);

            GUILayout.BeginHorizontal();
            GUILayout.Label("Map Ghost:", mutedLabel, GUILayout.Width(68f));
            if (GUILayout.Button("Auto", settings.GhostMode == FiniteBurnGhostMode.Auto ? activeTabBtn : inactiveTabBtn))
                settings.GhostMode = FiniteBurnGhostMode.Auto;
            if (GUILayout.Button("Always", settings.GhostMode == FiniteBurnGhostMode.Always ? activeTabBtn : inactiveTabBtn))
                settings.GhostMode = FiniteBurnGhostMode.Always;
            if (GUILayout.Button("Off", settings.GhostMode == FiniteBurnGhostMode.Off ? activeTabBtn : inactiveTabBtn))
                settings.GhostMode = FiniteBurnGhostMode.Off;
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            GUILayout.Label("Steering:", mutedLabel, GUILayout.Width(64f));
            if (GUILayout.Button("Prograde Follow", settings.FiniteBurnSteeringMode == FiniteBurnSteeringCode.ProgradeFollow ? activeTabBtn : inactiveTabBtn))
                settings.FiniteBurnSteeringMode = FiniteBurnSteeringCode.ProgradeFollow;
            if (GUILayout.Button("Hold Inertial Node", settings.FiniteBurnSteeringMode == FiniteBurnSteeringCode.HoldInertialNode ? activeTabBtn : inactiveTabBtn))
                settings.FiniteBurnSteeringMode = FiniteBurnSteeringCode.HoldInertialNode;
            GUILayout.EndHorizontal();

            if (node != null && tools.HasFiniteBurnCache)
            {
                FiniteBurnResult fb = tools.LastFiniteBurn;
                GUILayout.Space(4f);
                GUILayout.Label($"Burn: {FormatDuration(fb.TotalBurnTime)}  |  Start T-{FormatDuration(fb.PreBurnTime)}  (Post +{FormatDuration(fb.PostBurnTime)})", monoLabel);
                GUILayout.Label($"Gravity Loss: {fb.GravityLossDv:F1} m/s  |  RK4: {MoarConicsStats.LastFiniteBurnMs:F2} ms  |  Fuel: {(fb.FuelSufficient != 0 ? "OK" : "SHORT")}",
                    fb.FuelSufficient != 0 ? accentLabel : warnLabel);
                string apStr = double.IsInfinity(fb.PostBurnApA) ? "Escape" : FormatAlt(fb.PostBurnApA);
                GUILayout.Label($"Actual Finite Pe: {FormatAlt(fb.PostBurnPeA)}   Ap: {apStr}", fb.ImpactWarning != 0 ? warnLabel : monoLabel);
                if (fb.ImpactWarning != 0)
                    GUILayout.Label("WARNING: Finite-burn arc dips below body radius!", warnLabel);
            }
            else
            {
                GUILayout.Label("Create a maneuver node with an active engine stage to simulate.", mutedLabel);
            }

            GUILayout.Space(4f);
            GUI.enabled = node != null;
            if (GUILayout.Button("AUTO-COMPENSATE NODE FOR FINITE BURN", GUILayout.Height(26f)))
                tools.RunFiniteBurnCompensate();

            GUILayout.Space(8f);
            GUILayout.Label("Auto Periapsis-Kick Splitter (Low-TWR RSS)", boldLabel);

            GUILayout.BeginHorizontal();
            GUILayout.Label($"Max/Kick: {settings.MaxKickBurnSeconds:F0}s", monoLabel, GUILayout.Width(105f));
            if (GUILayout.Button("2m", GUILayout.Width(34f))) settings.MaxKickBurnSeconds = 120.0;
            if (GUILayout.Button("4m", GUILayout.Width(34f))) settings.MaxKickBurnSeconds = 240.0;
            if (GUILayout.Button("6m", GUILayout.Width(34f))) settings.MaxKickBurnSeconds = 360.0;
            if (GUILayout.Button("8m", GUILayout.Width(34f))) settings.MaxKickBurnSeconds = 480.0;
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            GUILayout.Label("Kicks:", mutedLabel, GUILayout.Width(48f));
            if (GUILayout.Button(desiredKicks == 0 ? "[Auto]" : "Auto")) desiredKicks = 0;
            if (GUILayout.Button(desiredKicks == 2 ? "[2]" : "2")) desiredKicks = 2;
            if (GUILayout.Button(desiredKicks == 3 ? "[3]" : "3")) desiredKicks = 3;
            if (GUILayout.Button(desiredKicks == 4 ? "[4]" : "4")) desiredKicks = 4;
            if (GUILayout.Button(desiredKicks == 5 ? "[5]" : "5")) desiredKicks = 5;
            GUILayout.EndHorizontal();

            if (GUILayout.Button("SPLIT INTO PERIAPSIS KICKS (Window-Locked)", GUILayout.Height(26f)))
                tools.RunSplitPeriapsisKicks(desiredKicks);
            GUI.enabled = true;
        }

        // ==================== FORMATTERS ====================

        private static string ShortDrawMode(PatchRendering.RelativityMode m)
        {
            switch (m)
            {
                case PatchRendering.RelativityMode.LOCAL_TO_BODIES: return "Local";
                case PatchRendering.RelativityMode.LOCAL_AT_SOI_ENTRY_UT: return "SOI Entry";
                case PatchRendering.RelativityMode.LOCAL_AT_SOI_EXIT_UT: return "SOI Exit";
                case PatchRendering.RelativityMode.RELATIVE: return "Relative";
                case PatchRendering.RelativityMode.DYNAMIC: return "Dynamic";
                default: return m.ToString();
            }
        }

        private static string FormatAlt(double meters)
        {
            double abs = Math.Abs(meters);
            if (abs >= 1e9) return (meters * 1e-9).ToString("F2", CultureInfo.InvariantCulture) + " Gm";
            if (abs >= 1e6) return (meters * 1e-6).ToString("F1", CultureInfo.InvariantCulture) + " Mm";
            if (abs >= 1e3) return (meters * 1e-3).ToString("F1", CultureInfo.InvariantCulture) + " km";
            return meters.ToString("F0", CultureInfo.InvariantCulture) + " m";
        }

        private static string FormatDuration(double seconds)
        {
            string sign = seconds < 0.0 ? "-" : "+";
            double s = Math.Abs(seconds);
            if (s < 60.0) return $"{sign}{s:F1}s";
            if (s < 3600.0) return $"{sign}{(int)(s / 60)}m {(int)(s % 60):D2}s";
            if (s < 86400.0) return $"{sign}{(int)(s / 3600)}h {(int)((s % 3600) / 60):D2}m";
            return $"{sign}{(int)(s / 86400)}d {(int)((s % 86400) / 3600):D2}h";
        }

        private static double ParseDouble(string s, double fallback)
        {
            return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : fallback;
        }
    }
}
