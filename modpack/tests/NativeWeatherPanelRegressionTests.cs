using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using IFZ.ModPack;
using static UiArtAuditRegressionTests;

internal static class NativeWeatherPanelRegressionTests
{
    private const BindingFlags Hidden = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private sealed class WeatherPanel
    {
        public Controllers.Weather.WeatherController _weatherController;
        public Label _currentTemperatureText = new Label();
        public Label _temperatureUnitText = new Label();
        public void UpdateCurrentTemperature(float temperature) { }
        public string GetWeatherTooltipText(Controllers.Weather.WeatherState state, bool isNight) { return "原生天气"; }
    }

    public static void Run(Action<string, bool, string> check)
    {
        Dictionary<FieldInfo, object> modelState = Save(typeof(EnvironmentModel));
        Dictionary<FieldInfo, object> patchState = Save(typeof(WeatherPatches));
        var settings = Settings.GameSettings.Instance;
        Settings.TemperatureUnits priorUnits = settings.Temperature;
        var types = (Dictionary<string, Type>)typeof(ReflectionUtil).GetField("Resolved", Hidden).GetValue(null);
        Type oldPanelType = types.ContainsKey("Gameplay.Weather.UI.WeatherPanel") ? types["Gameplay.Weather.UI.WeatherPanel"] : null;
        Type oldStateType = types.ContainsKey("Controllers.Weather.WeatherState") ? types["Controllers.Weather.WeatherState"] : null;
        int oldAssemblyCount = (int)typeof(ReflectionUtil).GetField("_assemblyCount", Hidden).GetValue(null);
        bool oldApplied = (bool)typeof(NativeWeatherPanel).GetField("_applied", Hidden).GetValue(null);
        string harmonyId = "ifz.modpack.native-weather";
        bool hadHarmony = HarmonyLib.Harmony.Active.Any(patch => patch.StartsWith(harmonyId + "|", StringComparison.Ordinal));
        string[] oldHarmony = HarmonyLib.Harmony.Active.Where(patch => patch.StartsWith(harmonyId + "|", StringComparison.Ordinal)).ToArray();
        float oldUnscaled = UnityEngine.Time.unscaledTime;
        bool oldPaused = Controllers.Time.TimeController.IsPaused;
        try
        {
            var section = new WeatherSection { Enabled = true, SampleSeconds = 5f };
            var weather = new Controllers.Weather.WeatherController();
            weather.CurrentWeather.temperature = 30f;
            UnityEngine.Time.unscaledTime = 100f;
            Controllers.Time.TimeController.IsPaused = true;
            types["Gameplay.Weather.UI.WeatherPanel"] = typeof(WeatherPanel);
            types["Controllers.Weather.WeatherState"] = typeof(Controllers.Weather.WeatherState);
            typeof(ReflectionUtil).GetField("_assemblyCount", Hidden).SetValue(null, AppDomain.CurrentDomain.GetAssemblies().Length);
            int hooks = NativeWeatherPanel.Apply();
            check("Native weather panel: current conditions and temperature use native update hooks",
                hooks == 2 && HarmonyLib.Harmony.CountFor("ifz.modpack.native-weather") == 2,
                "installed hooks=" + HarmonyLib.Harmony.CountFor("ifz.modpack.native-weather"));
            EnvironmentModel.ResetSession();
            EnvironmentModel.Configure(section);
            EnvironmentModel.Capture(weather);
            Set(typeof(WeatherPatches), "_applied", true);
            Set(typeof(WeatherPatches), "_s", section);
            Set(typeof(WeatherPatches), "_lastLog", -1f);

            WeatherPatches.Tick();
            bool sampledAtPause = EnvironmentModel.Valid && Math.Abs(EnvironmentModel.Temperature - 30f) < 0.001f;
            UnityEngine.Time.unscaledTime += 6f;
            weather.CurrentWeather.temperature = 31f;
            WeatherPatches.Tick();
            check("Weather sampling: paused simulation still acquires and refreshes live temperature",
                sampledAtPause && EnvironmentModel.Valid && Math.Abs(EnvironmentModel.Temperature - 31f) < 0.001f,
                "valid=" + EnvironmentModel.Valid + " temperature=" + EnvironmentModel.Temperature);

            weather.CurrentWeather.temperature = -10f;
            EnvironmentModel.Refresh(true);
            var panel = new WeatherPanel { _weatherController = weather };
            panel._currentTemperatureText.text = "stale";
            panel._temperatureUnitText.text = "?";
            NativeWeatherPanel.TemperaturePostfix(panel, -10f);
            check("Native weather panel: the native temperature controls use the live Celsius setting",
                panel._currentTemperatureText.text == "-10" && panel._temperatureUnitText.text == "C",
                panel._currentTemperatureText.text + " °" + panel._temperatureUnitText.text);
            settings.Temperature = Settings.TemperatureUnits.Fahrenheit;
            NativeWeatherPanel.TemperaturePostfix(panel, -10f);
            check("Native weather panel: the native temperature controls use the live Fahrenheit setting",
                panel._currentTemperatureText.text == "14" && panel._temperatureUnitText.text == "F",
                panel._currentTemperatureText.text + " °" + panel._temperatureUnitText.text);
            settings.Temperature = Settings.TemperatureUnits.Celsius;
            string tooltip = "晴朗";
            NativeWeatherPanel.TooltipPostfix(panel,
                new object[] { weather.CurrentWeather, false }, ref tooltip);
            check("Native weather panel: the native current-weather tooltip shows live temperature and applied impact",
                tooltip.Contains("晴朗") && tooltip.Contains("当前气温 -10 °C")
                    && tooltip.Contains("模组工作效率 ×") && tooltip.Contains("模组感染风险 ×"),
                tooltip);

            string forecast = "预报";
            NativeWeatherPanel.TooltipPostfix(panel,
                new object[] { new Controllers.Weather.WeatherState { temperature = 12f }, false }, ref forecast);
            check("Native weather panel: forecast tooltips are not mislabeled with current conditions",
                forecast == "预报", forecast);
        }
        finally
        {
            foreach (var field in modelState) field.Key.SetValue(null, field.Value);
            foreach (var field in patchState) field.Key.SetValue(null, field.Value);
            NativeWeatherPanel.RemoveAll();
            settings.Temperature = priorUnits;
            if (oldPanelType == null) types.Remove("Gameplay.Weather.UI.WeatherPanel");
            else types["Gameplay.Weather.UI.WeatherPanel"] = oldPanelType;
            if (oldStateType == null) types.Remove("Controllers.Weather.WeatherState");
            else types["Controllers.Weather.WeatherState"] = oldStateType;
            typeof(ReflectionUtil).GetField("_assemblyCount", Hidden).SetValue(null, oldAssemblyCount);
            if (oldApplied && hadHarmony)
            {
                foreach (string patch in oldHarmony) HarmonyLib.Harmony.Active.Add(patch);
                typeof(NativeWeatherPanel).GetField("_applied", Hidden).SetValue(null, true);
            }
            UnityEngine.Time.unscaledTime = oldUnscaled;
            Controllers.Time.TimeController.IsPaused = oldPaused;
        }
    }

    private static Dictionary<FieldInfo, object> Save(Type type)
    {
        var result = new Dictionary<FieldInfo, object>();
        foreach (FieldInfo field in type.GetFields(Hidden))
            if (!field.IsLiteral && !field.IsInitOnly) result[field] = field.GetValue(null);
        return result;
    }

    private static void Set(Type type, string name, object value)
    { type.GetField(name, Hidden).SetValue(null, value); }
}
