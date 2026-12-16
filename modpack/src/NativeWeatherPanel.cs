using System;
using System.Globalization;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace IFZ.ModPack
{
    /// <summary>Adds live mod impact to the game's existing current-weather tooltip.</summary>
    internal static class NativeWeatherPanel
    {
        private const string HarmonyId = "ifz.modpack.native-weather";
        private static readonly Harmony Harmony = new Harmony(HarmonyId);
        private static bool _applied;

        internal static int Apply()
        {
            RemoveAll();
            Type panel = ReflectionUtil.FindType("Gameplay.Weather.UI.WeatherPanel");
            int applied = 0;
            MethodInfo temperature = panel == null ? null : panel.GetMethod("UpdateCurrentTemperature",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null,
                new[] { typeof(float) }, null);
            if (temperature != null)
            {
                try
                {
                    Harmony.Patch(temperature, null, new HarmonyMethod(typeof(NativeWeatherPanel).GetMethod(
                        "TemperaturePostfix", BindingFlags.Public | BindingFlags.Static)), null, null);
                    applied++;
                }
                catch (Exception e) { ModPackLog.Warn("native weather temperature hook: " + ModPackLog.Detail(e)); }
            }
            MethodInfo tooltip = panel == null ? null : panel.GetMethod("GetWeatherTooltipText",
                BindingFlags.Public | BindingFlags.Instance, null, new[]
                {
                    ReflectionUtil.FindType("Controllers.Weather.WeatherState") ?? typeof(object),
                    typeof(bool)
                }, null);
            if (tooltip == null && panel != null)
            {
                foreach (MethodInfo candidate in panel.GetMethods(BindingFlags.Public | BindingFlags.Instance))
                {
                    ParameterInfo[] parameters = candidate.GetParameters();
                    if (candidate.Name == "GetWeatherTooltipText" && parameters.Length == 2
                        && parameters[1].ParameterType == typeof(bool))
                    { tooltip = candidate; break; }
                }
            }
            if (tooltip != null)
            {
                try
                {
                    Harmony.Patch(tooltip, null, new HarmonyMethod(typeof(NativeWeatherPanel).GetMethod(
                        "TooltipPostfix", BindingFlags.Public | BindingFlags.Static)), null, null);
                    applied++;
                }
                catch (Exception e) { ModPackLog.Warn("native weather tooltip hook: " + ModPackLog.Detail(e)); }
            }
            _applied = applied > 0;
            return applied;
        }

        public static void TemperaturePostfix(object __instance, float temperature)
        {
            if (__instance == null) return;
            try
            {
                object controller = GameBridge.Member(__instance, "_weatherController");
                object weather = GameBridge.Member(controller, "CurrentWeather");
                float current = temperature;
                if (controller != null && weather != null)
                {
                    EnvironmentModel.Capture(controller);
                    EnvironmentModel.Refresh(true);
                    if (EnvironmentModel.Valid) current = EnvironmentModel.Temperature;
                }
                object value = GameBridge.Member(__instance, "_currentTemperatureText");
                object unit = GameBridge.Member(__instance, "_temperatureUnitText");
                bool fahrenheit;
                string display = TemperatureValue(current, out fahrenheit);
                if (!NativeSkin.Set(value, "text", display) || !NativeSkin.Set(unit, "text", fahrenheit ? "F" : "C"))
                    ModPackLog.VerboseInfo("native weather temperature labels unavailable");
            }
            catch (Exception e)
            {
                ModPackLog.VerboseInfo("native weather temperature refresh: " + ModPackLog.Detail(e));
            }
        }

        public static void TooltipPostfix(object __instance, object[] __args, ref string __result)
        {
            if (__instance == null || __args == null || __args.Length != 2 || __args[0] == null) return;
            try
            {
                object controller = GameBridge.Member(__instance, "_weatherController");
                object current = GameBridge.Member(controller, "CurrentWeather");
                if (!ReferenceEquals(current, __args[0])) return;
                EnvironmentModel.Capture(controller);
                EnvironmentModel.Refresh(true);
                if (!EnvironmentModel.Valid) return;

                string addition = "当前天气：" + WeatherLabel(EnvironmentModel.Regime)
                    + "\n当前气温 " + DisplayTemperature(EnvironmentModel.Temperature);
                if (WeatherPatches.Applied)
                {
                    string owner = GameplayColonies.LocalOwner;
                    float coverage; int checks, shortChecks;
                    bool settled = LogisticsState.TryHeatingFor(owner, out coverage, out checks, out shortChecks);
                    float work = EnvironmentModel.EfficiencyFactor(settled ? coverage : 0f);
                    float infection = EnvironmentModel.InfectionRisk;
                    addition += settled
                        ? "\n供暖覆盖 " + (coverage * 100f).ToString("0", CultureInfo.InvariantCulture)
                            + "%（短缺 " + shortChecks.ToString(CultureInfo.InvariantCulture) + "/"
                            + checks.ToString(CultureInfo.InvariantCulture) + " 次）"
                        : LogisticsPatches.Applied ? "\n供暖：尚无结算记录" : "\n供暖系统：未启用";
                    if (Math.Abs(work - 1f) > 0.001f)
                        addition += "\n模组工作效率 ×" + work.ToString("0.00", CultureInfo.InvariantCulture);
                    if (Math.Abs(infection - 1f) > 0.001f)
                        addition += "\n模组感染风险 ×" + infection.ToString("0.00", CultureInfo.InvariantCulture);
                }
                __result = string.IsNullOrEmpty(__result) ? addition : __result + "\n\n" + addition;
            }
            catch (Exception e)
            {
                ModPackLog.VerboseInfo("native weather tooltip refresh: " + ModPackLog.Detail(e));
            }
        }

        internal static string DisplayTemperature(float celsius)
        {
            bool fahrenheit;
            return TemperatureValue(celsius, out fahrenheit) + " °" + (fahrenheit ? "F" : "C");
        }

        private static string TemperatureValue(float celsius, out bool fahrenheit)
        {
            fahrenheit = false;
            Type settingsType = ReflectionUtil.FindType("Settings.GameSettings");
            PropertyInfo instance = settingsType == null ? null : settingsType.GetProperty("Instance",
                BindingFlags.Public | BindingFlags.Static);
            object settings = instance == null ? null : instance.GetValue(null, null);
            object units = GameBridge.Member(settings, "Temperature");
            if (units != null) fahrenheit = string.Equals(units.ToString(), "Fahrenheit", StringComparison.Ordinal);
            float value = fahrenheit ? celsius * 9f / 5f + 32f : celsius;
            return Math.Truncate(value).ToString("0", CultureInfo.InvariantCulture);
        }

        private static string WeatherLabel(string regime)
        {
            switch (regime)
            {
                case "overcast": return "多云";
                case "rain": return "降雨";
                case "storm": return "暴雨";
                case "snow": return "降雪";
                case "freeze": return "严寒";
                case "blizzard": return "暴雪";
                case "heatwave": return "热浪";
                default: return "晴朗";
            }
        }

        internal static void RemoveAll()
        {
            try { Harmony.UnpatchAll(HarmonyId); }
            catch (Exception e) { ModPackLog.VerboseInfo("native weather tooltip unpatch: " + e.Message); }
            _applied = false;
        }
    }
}
