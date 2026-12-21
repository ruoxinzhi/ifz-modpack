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

        /// <summary>
        /// Game builds checked by native API signatures and offline behavior probes.
        /// This list does not imply Unity gameplay acceptance. Other builds show a notice.
        /// </summary>
        public static readonly string[] TestedGameVersions = { "0.26.10.21", ModPackInfo.LegacyGameBuild, ModPackInfo.GameBuild };
        internal static string RunningBuild { get; private set; } = ModPackInfo.GameBuild;

        /// <summary>
        /// Members whose shape the mod depends on beyond "the type exists". A type-level
        /// spine survives a renamed or re-signed method, which is exactly how 0.26.10 broke
        /// the purse and recruiting while every spine still resolved. Each probe returns
        /// null when the mod can drive the member, otherwise a short reason.
        /// </summary>
        private static readonly KeyValuePair<string, Func<string>>[] SurfaceProbes =
        {
            new KeyValuePair<string, Func<string>>("联机钱包", NetTreasury.ProbeSurface),
            new KeyValuePair<string, Func<string>>("联机招兵", NetRecruit.ProbeSurface),
            new KeyValuePair<string, Func<string>>("节气农业", delegate
            {
                return MemberProbe("Gameplay.Production.ProductionWork",
                                   "GetCurrentTemperatureEfficiency", 0);
            }),
            new KeyValuePair<string, Func<string>>("天气", delegate
            {
                Type w = ReflectionUtil.FindType("Controllers.Weather.WeatherController");
                if (w == null) return "WeatherController 不存在";
                const BindingFlags any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                return w.GetProperty("CurrentWeather", any) != null || w.GetField("CurrentWeather", any) != null
                    ? null : "CurrentWeather 不存在";
            })
        };

        /// <summary>Null when type.method exists with exactly that many parameters.</summary>
        public static string MemberProbe(string typeName, string method, int parameters)
        {
            Type t = ReflectionUtil.FindType(typeName);
            if (t == null) return typeName + " 不存在";
            foreach (MethodInfo m in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic
                                                  | BindingFlags.Instance | BindingFlags.Static))
                if (m.Name == method && m.GetParameters().Length == parameters) return null;
            return method + "(" + parameters + " 个参数) 不存在";
        }

        /// <summary>
        /// Run every surface probe. Returns "label（reason）" for each one that fails; a probe
        /// that throws counts as failed.
        /// </summary>
        public static List<string> BrokenSurfaces()
        {
            List<string> broken = new List<string>();
            for (int i = 0; i < SurfaceProbes.Length; i++)
            {
                string why;
                try { why = SurfaceProbes[i].Value(); }
                catch (Exception e) { why = e.GetType().Name + ": " + e.Message; }
                if (!string.IsNullOrEmpty(why)) broken.Add(SurfaceProbes[i].Key + "（" + why + "）");
            }
            return broken;
        }

        /// <summary>True when the running game is one this build was verified on.</summary>
        public static bool IsTested(string version)
        {
            if (string.IsNullOrEmpty(version)) return false;
            string v = version.Trim();
            for (int i = 0; i < TestedGameVersions.Length; i++)
            {
                string tested = TestedGameVersions[i];
                if (v == tested || v.StartsWith(tested + " ", StringComparison.Ordinal)) return true;
            }
            return false;
        }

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
            return Summary(lastVersion, nowVersion, missing, null);
        }

        /// <summary>
        /// Same, plus the surface probes. A broken surface is reported on every launch, not
        /// only on the launch where the version changed - the stamp is rewritten on that
        /// first launch, and a warning that shows once and then vanishes is how a broken
        /// layer went unnoticed after 0.26.10.
        /// </summary>
        public static string Summary(string lastVersion, string nowVersion, List<string> missing,
                                     List<string> brokenSurfaces)
        {
            bool changed = VersionChanged(lastVersion, nowVersion);
            bool broken = missing != null && missing.Count > 0;
            bool surfaces = brokenSurfaces != null && brokenSurfaces.Count > 0;
            if (!changed && !broken && !surfaces) return "";
            string s = "";
            if (changed)
                s = "游戏版本已更新（" + (lastVersion ?? "?") + " → " + (nowVersion ?? "?") + "）";
            if (changed && !string.IsNullOrEmpty(nowVersion) && !IsTested(nowVersion))
                s += "，此版本未经 mod 验证（已验证：" + string.Join("、", TestedGameVersions) + "）";
            if (broken)
            {
                if (s.Length > 0) s += "；";
                s += "以下模块可能失效：" + string.Join("、", missing.ToArray());
            }
            if (surfaces)
            {
                if (s.Length > 0) s += "；";
                s += "接口已变化：" + string.Join("、", brokenSurfaces.ToArray());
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
            string now = GameVersion().Trim();
            RunningBuild = now;
            string last = ReadStamp(directory);
            List<string> missing = MissingSpines();
            List<string> surfaces = BrokenSurfaces();
            string line = Summary(last, now, missing, surfaces);
            ModPackLog.Info("game build " + (string.IsNullOrEmpty(now) ? "?" : now)
                            + (IsTested(now) ? " (verified)" : " (not verified by this mod build)"));
            if (!string.IsNullOrEmpty(line))
                ModPackLog.Warn("game update check: " + line);
            if (VersionChanged(last, now) || string.IsNullOrEmpty(last))
                WriteStamp(directory, now);
            return line;
        }
    }
}
