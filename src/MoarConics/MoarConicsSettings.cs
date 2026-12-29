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

    public sealed class MoarConicsSettings
    {
        public bool Enabled = true;
        public bool EnablePatchedConics = true;
        public bool EnableOrbitSolvers = true;
        public bool EnableNextCloseApproach = true;
        public bool EnableMechJebBurst = true;
        public SoiSolverPreference SoiSolverMode = SoiSolverPreference.Auto;

        // UI & Maneuver Workbench settings
        public bool ShowTelemetryWindow = false;
        public bool ShowWorkbenchWindow = false;
        public bool ShowFiniteBurnGhost = true;
        public int DefaultPatchLimit = 0; // 0 = use KSP GameSettings.CONIC_PATCH_LIMIT
        public int FiniteBurnSteeringMode = FiniteBurnSteeringCode.ProgradeFollow;
        public double MaxKickBurnSeconds = 240.0;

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
                TryReadBool(node, "showTelemetryWindow", ref s.ShowTelemetryWindow);
                TryReadBool(node, "showWorkbenchWindow", ref s.ShowWorkbenchWindow);
                TryReadBool(node, "showFiniteBurnGhost", ref s.ShowFiniteBurnGhost);
                TryReadInt(node, "defaultPatchLimit", ref s.DefaultPatchLimit);
                TryReadInt(node, "finiteBurnSteeringMode", ref s.FiniteBurnSteeringMode);
                TryReadDouble(node, "maxKickBurnSeconds", ref s.MaxKickBurnSeconds);

                string modeStr = node.GetValue("soiSolverMode");
                if (!string.IsNullOrEmpty(modeStr) && Enum.TryParse(modeStr, true, out SoiSolverPreference parsed))
                    s.SoiSolverMode = parsed;

                s.DefaultPatchLimit = Mathf.Clamp(s.DefaultPatchLimit, 0, 20);
                s.FiniteBurnSteeringMode = Mathf.Clamp(s.FiniteBurnSteeringMode, 0, 1);
                s.MaxKickBurnSeconds = Math.Max(30.0, Math.Min(3600.0, s.MaxKickBurnSeconds));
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
                node.AddValue("soiSolverMode", SoiSolverMode.ToString());
                node.AddValue("showTelemetryWindow", ShowTelemetryWindow);
                node.AddValue("showWorkbenchWindow", ShowWorkbenchWindow);
                node.AddValue("showFiniteBurnGhost", ShowFiniteBurnGhost);
                node.AddValue("defaultPatchLimit", DefaultPatchLimit);
                node.AddValue("finiteBurnSteeringMode", FiniteBurnSteeringMode);
                node.AddValue("maxKickBurnSeconds", MaxKickBurnSeconds);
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
