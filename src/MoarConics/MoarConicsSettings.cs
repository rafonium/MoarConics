using System;
using System.IO;
using System.Reflection;
using MoarConics.Burst;
using UnityEngine;

namespace MoarConics
{
    public enum SoiSolverPreference
    {
        Auto = 0,
        BSP = 1,
        Conic = 2
    }

    public enum FiniteBurnGhostMode
    {
        Auto = 0,
        Always = 1,
        Off = 2
    }

    public enum OrbitLineTheme
    {
        Tactical = 0,
        StockPlus = 1,
        HighContrast = 2
    }

    public enum OrbitManeuverStyle
    {
        Dashed = 0,
        Dotted = 1,
        Solid = 2
    }

    public enum OrbitFiniteBurnMode
    {
        Unified = 0,
        Compare = 1,
        Impulsive = 2
    }

    public enum OrbitPerfMode
    {
        Balanced = 0,
        Eco = 1
    }

    public enum OrbitDashScale
    {
        Compact = 0,
        Normal = 1,
        Wide = 2
    }

    public sealed class MoarConicsSettings
    {
        public bool Enabled = true;
        public bool EnablePatchedConics = true;
        public bool EnableOrbitSolvers = true;
        public bool EnableNextCloseApproach = true;
        public bool EnableMechJebBurst = true;
        public bool SyncMechJebIgnitionTiming = true;
        public SoiSolverPreference SoiSolverMode = SoiSolverPreference.Auto;

        // UI & Maneuver Workbench settings
        public bool ShowTelemetryWindow = false;
        public bool ShowWorkbenchWindow = false;
        public FiniteBurnGhostMode GhostMode = FiniteBurnGhostMode.Auto;
        public bool ShowFiniteBurnGhost
        {
            get => GhostMode != FiniteBurnGhostMode.Off;
            set => GhostMode = value ? FiniteBurnGhostMode.Always : FiniteBurnGhostMode.Off;
        }
        public int DefaultPatchLimit = 0; // 0 = use KSP GameSettings.CONIC_PATCH_LIMIT
        public int FiniteBurnSteeringMode = FiniteBurnSteeringCode.ProgradeFollow;
        public double MaxKickBurnSeconds = 240.0;

        // Total KSP Orbit Line Overhaul settings (user-friendly defaults + full advanced controls)
        public bool EnableVectorOrbitLines = true;
        public OrbitLineTheme OrbitTheme = OrbitLineTheme.Tactical;
        public OrbitManeuverStyle ManeuverLineStyle = OrbitManeuverStyle.Dashed;
        public OrbitFiniteBurnMode FiniteBurnDisplayMode = OrbitFiniteBurnMode.Unified;
        public OrbitPerfMode OrbitPerf = OrbitPerfMode.Balanced;
        public OrbitDashScale DashScale = OrbitDashScale.Normal;
        public float OrbitWidthScale = 1.0f;
        public float BackgroundOrbitDim = 0.48f;
        public bool OrbitDirectionalFade = true;
        public bool OrbitAtmoHandoff = true;
        public bool OrbitBodyFixedDim = true;
        public bool OrbitContractAnimated = true;
        public bool OrbitEdgeOnClickFix = true;
        public bool OrbitSmartSnap = true;
        public bool OrbitCalmGizmo = true;

        /// <summary>Incremented whenever a visual orbit setting mutates so VectorOrbitRenderer rebuilds immediately.</summary>
        public int VisualRevision;

        public void NotifyVisualChanged()
        {
            VisualRevision++;
        }

        public string SettingsPath { get; private set; }

        public static MoarConicsSettings Load()
        {
            MoarConicsSettings s = new MoarConicsSettings();
            s.SettingsPath = ResolveSettingsPath();
            try
            {
                if (!File.Exists(s.SettingsPath))
                    return s;

                ConfigNode root = ConfigNode.Load(s.SettingsPath);
                if (root == null)
                    return s;

                ConfigNode node = root.GetNode("MOAR_CONICS_SETTINGS") ?? root;
                TryReadBool(node, "enabled", ref s.Enabled);
                TryReadBool(node, "enablePatchedConics", ref s.EnablePatchedConics);
                TryReadBool(node, "enableOrbitSolvers", ref s.EnableOrbitSolvers);
                TryReadBool(node, "enableNextCloseApproach", ref s.EnableNextCloseApproach);
                TryReadBool(node, "enableMechJebBurst", ref s.EnableMechJebBurst);
                TryReadBool(node, "syncMechJebIgnitionTiming", ref s.SyncMechJebIgnitionTiming);
                TryReadBool(node, "showTelemetryWindow", ref s.ShowTelemetryWindow);
                TryReadBool(node, "showWorkbenchWindow", ref s.ShowWorkbenchWindow);

                string ghostModeStr = node.GetValue("ghostMode");
                if (!string.IsNullOrEmpty(ghostModeStr) && Enum.TryParse(ghostModeStr, true, out FiniteBurnGhostMode parsedGhost))
                {
                    s.GhostMode = parsedGhost;
                }
                else
                {
                    bool legacyShow = true;
                    if (node.HasValue("showFiniteBurnGhost"))
                    {
                        TryReadBool(node, "showFiniteBurnGhost", ref legacyShow);
                        s.GhostMode = legacyShow ? FiniteBurnGhostMode.Auto : FiniteBurnGhostMode.Off;
                    }
                }

                TryReadInt(node, "defaultPatchLimit", ref s.DefaultPatchLimit);
                TryReadInt(node, "finiteBurnSteeringMode", ref s.FiniteBurnSteeringMode);
                TryReadDouble(node, "maxKickBurnSeconds", ref s.MaxKickBurnSeconds);

                // Orbit Line Overhaul settings
                TryReadBool(node, "enableVectorOrbitLines", ref s.EnableVectorOrbitLines);
                TryReadEnum(node, "orbitTheme", ref s.OrbitTheme);
                TryReadEnum(node, "maneuverLineStyle", ref s.ManeuverLineStyle);
                TryReadEnum(node, "finiteBurnDisplayMode", ref s.FiniteBurnDisplayMode);
                TryReadEnum(node, "orbitPerf", ref s.OrbitPerf);
                TryReadEnum(node, "dashScale", ref s.DashScale);
                TryReadFloat(node, "orbitWidthScale", ref s.OrbitWidthScale);
                TryReadFloat(node, "backgroundOrbitDim", ref s.BackgroundOrbitDim);
                TryReadBool(node, "orbitDirectionalFade", ref s.OrbitDirectionalFade);
                TryReadBool(node, "orbitAtmoHandoff", ref s.OrbitAtmoHandoff);
                TryReadBool(node, "orbitBodyFixedDim", ref s.OrbitBodyFixedDim);
                TryReadBool(node, "orbitContractAnimated", ref s.OrbitContractAnimated);
                TryReadBool(node, "orbitEdgeOnClickFix", ref s.OrbitEdgeOnClickFix);
                TryReadBool(node, "orbitSmartSnap", ref s.OrbitSmartSnap);
                TryReadBool(node, "orbitCalmGizmo", ref s.OrbitCalmGizmo);

                string modeStr = node.GetValue("soiSolverMode");
                if (!string.IsNullOrEmpty(modeStr) && Enum.TryParse(modeStr, true, out SoiSolverPreference parsed))
                    s.SoiSolverMode = parsed;

                s.DefaultPatchLimit = Mathf.Clamp(s.DefaultPatchLimit, 0, 20);
                s.FiniteBurnSteeringMode = Mathf.Clamp(s.FiniteBurnSteeringMode, 0, 1);
                s.MaxKickBurnSeconds = Math.Max(30.0, Math.Min(3600.0, s.MaxKickBurnSeconds));
                s.OrbitWidthScale = Mathf.Clamp(s.OrbitWidthScale, 0.70f, 1.60f);
                s.BackgroundOrbitDim = Mathf.Clamp(s.BackgroundOrbitDim, 0.0f, 0.85f);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[MoarConics] Failed to load settings from " + s.SettingsPath + ": " + ex.Message);
            }
            return s;
        }

        public void Save()
        {
            if (string.IsNullOrEmpty(SettingsPath))
                SettingsPath = ResolveSettingsPath();

            try
            {
                string dir = Path.GetDirectoryName(SettingsPath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    Directory.CreateDirectory(dir);

                ConfigNode root = new ConfigNode();
                ConfigNode node = root.AddNode("MOAR_CONICS_SETTINGS");
                node.AddValue("enabled", Enabled);
                node.AddValue("enablePatchedConics", EnablePatchedConics);
                node.AddValue("enableOrbitSolvers", EnableOrbitSolvers);
                node.AddValue("enableNextCloseApproach", EnableNextCloseApproach);
                node.AddValue("enableMechJebBurst", EnableMechJebBurst);
                node.AddValue("syncMechJebIgnitionTiming", SyncMechJebIgnitionTiming);
                node.AddValue("soiSolverMode", SoiSolverMode.ToString());
                node.AddValue("showTelemetryWindow", ShowTelemetryWindow);
                node.AddValue("showWorkbenchWindow", ShowWorkbenchWindow);
                node.AddValue("ghostMode", GhostMode.ToString());
                node.AddValue("showFiniteBurnGhost", ShowFiniteBurnGhost);
                node.AddValue("defaultPatchLimit", DefaultPatchLimit);
                node.AddValue("finiteBurnSteeringMode", FiniteBurnSteeringMode);
                node.AddValue("maxKickBurnSeconds", MaxKickBurnSeconds);
                node.AddValue("enableVectorOrbitLines", EnableVectorOrbitLines);
                node.AddValue("orbitTheme", OrbitTheme.ToString());
                node.AddValue("maneuverLineStyle", ManeuverLineStyle.ToString());
                node.AddValue("finiteBurnDisplayMode", FiniteBurnDisplayMode.ToString());
                node.AddValue("orbitPerf", OrbitPerf.ToString());
                node.AddValue("dashScale", DashScale.ToString());
                node.AddValue("orbitWidthScale", OrbitWidthScale.ToString("F2", System.Globalization.CultureInfo.InvariantCulture));
                node.AddValue("backgroundOrbitDim", BackgroundOrbitDim.ToString("F2", System.Globalization.CultureInfo.InvariantCulture));
                node.AddValue("orbitDirectionalFade", OrbitDirectionalFade);
                node.AddValue("orbitAtmoHandoff", OrbitAtmoHandoff);
                node.AddValue("orbitBodyFixedDim", OrbitBodyFixedDim);
                node.AddValue("orbitContractAnimated", OrbitContractAnimated);
                node.AddValue("orbitEdgeOnClickFix", OrbitEdgeOnClickFix);
                node.AddValue("orbitSmartSnap", OrbitSmartSnap);
                node.AddValue("orbitCalmGizmo", OrbitCalmGizmo);
                root.Save(SettingsPath);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[MoarConics] Failed to save settings to " + SettingsPath + ": " + ex.Message);
            }
        }

        private static void TryReadBool(ConfigNode node, string key, ref bool target)
        {
            string val = node.GetValue(key);
            if (!string.IsNullOrEmpty(val) && bool.TryParse(val, out bool b))
                target = b;
        }

        private static void TryReadInt(ConfigNode node, string key, ref int target)
        {
            string val = node.GetValue(key);
            if (!string.IsNullOrEmpty(val) && int.TryParse(val, out int v))
                target = v;
        }

        private static void TryReadDouble(ConfigNode node, string key, ref double target)
        {
            string val = node.GetValue(key);
            if (!string.IsNullOrEmpty(val) && double.TryParse(val, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double v))
                target = v;
        }

        private static void TryReadFloat(ConfigNode node, string key, ref float target)
        {
            string val = node.GetValue(key);
            if (!string.IsNullOrEmpty(val) && float.TryParse(val, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float v))
                target = v;
        }

        private static void TryReadEnum<TEnum>(ConfigNode node, string key, ref TEnum target) where TEnum : struct
        {
            string val = node.GetValue(key);
            if (!string.IsNullOrEmpty(val) && Enum.TryParse(val, true, out TEnum parsed))
                target = parsed;
        }

        private static string ResolveSettingsPath()
        {
            string asmPath = Assembly.GetExecutingAssembly().Location;
            string asmDir = string.IsNullOrEmpty(asmPath) ? string.Empty : Path.GetDirectoryName(asmPath);
            if (string.IsNullOrEmpty(asmDir))
                return Path.Combine("GameData", "MoarConics", "PluginData", "settings.cfg");

            string parentDir = Directory.GetParent(asmDir)?.FullName;
            if (!string.IsNullOrEmpty(parentDir) &&
                string.Equals(Path.GetFileName(asmDir), "Plugins", StringComparison.OrdinalIgnoreCase) &&
                Directory.Exists(Path.Combine(parentDir, "PluginData")))
            {
                return Path.Combine(parentDir, "PluginData", "settings.cfg");
            }

            return Path.Combine(asmDir, "PluginData", "MoarConics.cfg");
        }
    }
}
