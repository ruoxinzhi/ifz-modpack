using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;

namespace IFZ.ModPack
{
    /// <summary>
    /// Tells the player when a game update broke the mod, instead of failing silently.
    ///
    /// Every layer here reaches into the game by reflection. A renamed type, method or field
    /// makes that layer vanish with no error - the worst possible failure mode after a patch.
    /// This module records the game version it last ran against and, when the version changes,
    /// probes the critical spines and reports exactly which ones are gone.
    ///
    /// Pure parts (version comparison, missing-name formatting) are asserted offline.
    /// </summary>
    public static class VersionGuard
    {
        private const string StampFile = "game-version.txt";

        /// <summary>Types the mod cannot work without, grouped by the layer that needs them.</summary>
        private static readonly string[][] CriticalSpines =
        {
            // The real namespace is plural (Gameplay.Units.Characters.Character). The old
            // single-form name made the guard report 人物 as missing on every launch, a
            // warning that could never be acted on.
            new[] { "Gameplay.Units.Characters.Character", "Gameplay.Units.Character" },
            new[] { "Gameplay.Rebuilding.Structure" },
            new[] { "Controllers.HqController" },
            new[] { "Controllers.StockroomsController" },
            new[] { "Gameplay.GameResources.ResourceID" },
            new[] { "Data.Building.BuildingsDatas" },
            new[] { "Controllers.Time.TimeController" }
        };

        /// <summary>Human label for each spine (parallel to CriticalSpines).</summary>
        private static readonly string[] SpineLabels =
        {
            "人物", "建筑", "基地", "库房", "资源", "建筑目录", "时间"
        };

        /// <summary>Compare two version strings: true when the game changed under us.</summary>
        public static bool VersionChanged(string last, string now)
        {
            if (string.IsNullOrEmpty(last)) return false;   // first run: nothing to compare
            if (string.IsNullOrEmpty(now)) return false;
            return !string.Equals(last.Trim(), now.Trim(), StringComparison.Ordinal);
        }

        /// <summary>
        /// Probe the critical spines. Returns the labels of those that no longer resolve.
        /// Missing types are the clearest signal that a game update renamed things.
        /// </summary>
        public static List<string> MissingSpines()
        {
            var missing = new List<string>();
            for (int i = 0; i < CriticalSpines.Length; i++)
            {
                bool found = false;
                for (int n = 0; n < CriticalSpines[i].Length; n++)
                    if (ReflectionUtil.FindType(CriticalSpines[i][n]) != null) { found = true; break; }
                if (!found) missing.Add(SpineLabels[i]);
            }
            return missing;
        }

        /// <summary>One line for the log/HUD: empty when everything is fine.</summary>
        public static string Summary(string lastVersion, string nowVersion, List<string> missing)
        {
            bool changed = VersionChanged(lastVersion, nowVersion);
            bool broken = missing != null && missing.Count > 0;
            if (!changed && !broken) return "";
            string s = "";
            if (changed)
                s = "游戏版本已更新（" + (lastVersion ?? "?") + " → " + (nowVersion ?? "?") + "）";
            if (broken)
            {
                if (s.Length > 0) s += "；";
                s += "以下模块可能失效：" + string.Join("、", missing.ToArray());
            }
            return s;
        }

        /// <summary>Read the recorded version, or null on the first run.</summary>
        public static string ReadStamp(string directory)
        {
            try
            {
                string p = Path.Combine(directory ?? "", StampFile);
                return File.Exists(p) ? File.ReadAllText(p, Encoding.UTF8).Trim() : null;
            }
            catch (Exception) { return null; }
        }

        public static void WriteStamp(string directory, string version)
        {
            try
            {
                if (string.IsNullOrEmpty(directory) || string.IsNullOrEmpty(version)) return;
                Directory.CreateDirectory(directory);
                File.WriteAllText(Path.Combine(directory, StampFile), version, Encoding.UTF8);
            }
            catch (Exception) { }
        }

        /// <summary>Unity's Application.version, read by reflection so the host compiles.</summary>
        public static string GameVersion()
        {
            try
            {
                Type app = ReflectionUtil.FindType("UnityEngine.Application");
                PropertyInfo v = app == null ? null : app.GetProperty("version",
                    BindingFlags.Public | BindingFlags.Static);
                return v == null ? "" : (v.GetValue(null, null) as string ?? "");
            }
            catch (Exception) { return ""; }
        }

        /// <summary>
        /// Startup check: read the current game version, compare with the last one we ran on,
        /// probe the spines, log a clear warning when something changed. Returns the warning
        /// line (empty when the game is unchanged and every spine resolves).
        /// </summary>
        public static string Check(string directory)
        {
            string now = GameVersion();
            string last = ReadStamp(directory);
            List<string> missing = MissingSpines();
            string line = Summary(last, now, missing);
            if (!string.IsNullOrEmpty(line))
                ModPackLog.Warn("game update check: " + line);
            if (VersionChanged(last, now) || string.IsNullOrEmpty(last))
                WriteStamp(directory, now);
            return line;
        }
    }
}
