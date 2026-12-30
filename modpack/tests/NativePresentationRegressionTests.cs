using System;
using IFZ.ModPack;
using Newtonsoft.Json;
using UnityEngine;
using UnityEngine.Rendering;
using ZenjectExtensions.Installers;
using Object = UnityEngine.Object;
using Fog = VolumetricFogAndMist.VolumetricFog;
using Slots = Gameplay.Units.Characters.UpdateFrameProvider;

namespace MapEssentials
{
    public class MapConfig : Object { public bool trees = true; public int budget = 30; }
}

internal static class NativePresentationRegressionTests
{
    // Legacy configurations specified these values in every profile; none is consent
    // to replace graphics settings or reduce the cadence of a HUD update.
    private const string PreviousConfig = @"{
      'Enabled': true,
      'ConfigOverrides': [{'Group':'loadspeed','Type':'MapEssentials.MapConfig',
                            'Field':'trees','Enabled':true,'Mode':'set','Value':false}],
      'Performance': {'Enabled':true,'TargetFrameRate':60,'VSyncCount':0,'LodBias':0.85,
        'MaximumLODLevel':0,'ShadowDistance':60,'AntiAliasing':0,'UseGameFpsHandler':false,
        'DisableHeavyPostProcessing':true,'HeavyComponentRescanSeconds':1,
        'CharacterUpdateDivider':30,'MinRepathIntervalGts':3,'AdaptiveFrameBudget':true,
        'FrameSkips':[{'Type':'Gameplay.Notifications.Notificator','Method':'CustomUpdate','Interval':3}]}}";

    private static void Apply(ModPackConfig config)
    {
        ConfigOverrideEngine.Apply(config);
        PerformanceEngine.Apply(config.Performance, false);
        PerformanceHooks.Apply(config.Performance);
    }

    private static bool Original(Fog fog, MapEssentials.MapConfig scenery, int slots, int interval)
    {
        return fog.enabled && scenery.trees && Slots.MaxFrames == slots
            && Application.targetFrameRate == 75 && PlayerPrefs.GetInt("FrameRateTarget") == 72
            && QualitySettings.vSyncCount == 2 && QualitySettings.antiAliasing == 8
            && QualitySettings.shadowDistance == 193 && QualitySettings.lodBias == 1.8f
            && QualitySettings.maximumLODLevel == 1 && OnDemandRendering.renderFrameInterval == interval
            && PerformanceHooks.PathHookCount == 0 && PerformanceHooks.AppliedCount == 0;
    }

    public static void Run(Action<string, bool, string> check)
    {
        PerformanceEngine.Restore();
        int fps = Application.targetFrameRate, sync = QualitySettings.vSyncCount;
        int aa = QualitySettings.antiAliasing, lod = QualitySettings.maximumLODLevel;
        int slots = Slots.MaxFrames, interval = OnDemandRendering.renderFrameInterval;
        float bias = QualitySettings.lodBias, shadow = QualitySettings.shadowDistance, time = Time.time;
        bool hadPref = PlayerPrefs.HasKey("FrameRateTarget");
        int pref = PlayerPrefs.GetInt("FrameRateTarget");
        Object[] originalFog, originalMap;
        Object.Registry.TryGetValue(typeof(Fog), out originalFog);
        Resources.All.TryGetValue(typeof(MapEssentials.MapConfig), out originalMap);
        var fog = new Fog { enabled = true };
        var scenery = new MapEssentials.MapConfig();
        try
        {
            Application.targetFrameRate = 75;
            PlayerPrefs.SetInt("FrameRateTarget", 72);
            QualitySettings.vSyncCount = 2; QualitySettings.antiAliasing = 8;
            QualitySettings.lodBias = 1.8f; QualitySettings.shadowDistance = 193;
            QualitySettings.maximumLODLevel = 1;
            Object.Registry[typeof(Fog)] = new Object[] { fog };
            Resources.All[typeof(MapEssentials.MapConfig)] = new Object[] { scenery };
            var config = JsonConvert.DeserializeObject<ModPackConfig>(PreviousConfig);
            var p = config.Performance;
            int scans = Object.FindObjectsOfTypeCalls;
            Apply(config);
            Time.time += 60;
            PerformanceEngine.Tick(p);
            PerformanceEngine.Apply(p, false);
            check("Old settings preserve the native display, scenery, path and HUD cadence across replays",
                Original(fog, scenery, slots, interval) && Object.FindObjectsOfTypeCalls == scans
                && !new PerformanceSection().UseLegacyTuning, PerformanceHooks.StatsLine());

            var aliases = JsonConvert.DeserializeObject<ModPackConfig>(@"{'ConfigOverrides':[
                {'Type':'MapEssentials.MapConfig','Field':'budget','Enabled':true,'Mode':'set','Value':45},
                {'Type':'mapconfig','Field':'trees','Enabled':true,'Mode':'set','Value':false},
                {'Group':'other','Type':'MAPESSENTIALS.MAPCONFIG','Field':'trees','Enabled':true,'Mode':'set','Value':false}]}");
            int changed = ConfigOverrideEngine.Apply(aliases);
            check("Scenery protection follows the map field across aliases without blocking unrelated overrides",
                changed == 1 && scenery.budget == 45 && scenery.trees, "changed=" + changed);

            p.LegacyTuning = true;
            Apply(config);
            bool optedIn = !fog.enabled && !scenery.trees && Application.targetFrameRate == 60
                && PerformanceHooks.AppliedCount == 1 && PerformanceHooks.PathHookCount == 1;
            p.LegacyTuning = false;
            Apply(config);
            check("Switching back from legacy tuning restores native settings and removes cadence hooks",
                optedIn && Original(fog, scenery, slots, interval), "optedIn=" + optedIn + " " + PerformanceHooks.StatsLine());

            p.LegacyTuning = true;
            Apply(config);
            QualitySettings.shadowDistance = 230;
            Application.targetFrameRate = 90;
            PlayerPrefs.DeleteKey("FrameRateTarget");
            p.LegacyTuning = false;
            Apply(config);
            check("Leaving legacy tuning keeps player edits made during play and restores untouched fields",
                QualitySettings.shadowDistance == 230 && Application.targetFrameRate == 90
                && !PlayerPrefs.HasKey("FrameRateTarget") && QualitySettings.antiAliasing == 8
                && QualitySettings.vSyncCount == 2 && fog.enabled && scenery.trees, PerformanceHooks.StatsLine());

            p.LegacyTuning = true;
            Apply(config);
            PlayerPrefs.SetInt("FrameRateTarget", 120);
            Apply(config);
            Application.targetFrameRate = 85;
            p.LegacyTuning = false;
            Apply(config);
            check("Reapplying tuning remembers a preference-only edit independently of a later runtime FPS change",
                PlayerPrefs.GetInt("FrameRateTarget") == 120 && Application.targetFrameRate == 85
                && QualitySettings.shadowDistance == 230 && QualitySettings.lodBias == 1.8f
                && fog.enabled && scenery.trees, PerformanceHooks.StatsLine());
            PlayerPrefs.DeleteKey("FrameRateTarget");
            p.Enabled = false;
            Apply(config);
            check("Disabling after native tuning preserves later player changes",
                QualitySettings.shadowDistance == 230 && !PlayerPrefs.HasKey("FrameRateTarget")
                && PerformanceHooks.OptimizationCount == 0, PerformanceHooks.StatsLine());
            LegacyDisplay(check);
            PacingTransitions(check);
        }
        finally
        {
            PerformanceHooks.RemoveAll(); PerformanceEngine.Restore(); ConfigOverrideEngine.Restore();
            if (originalFog == null) Object.Registry.Remove(typeof(Fog));
            else Object.Registry[typeof(Fog)] = originalFog;
            if (originalMap == null) Resources.All.Remove(typeof(MapEssentials.MapConfig));
            else Resources.All[typeof(MapEssentials.MapConfig)] = originalMap;
            if (hadPref) PlayerPrefs.SetInt("FrameRateTarget", pref);
            else PlayerPrefs.DeleteKey("FrameRateTarget");
            Application.targetFrameRate = fps; QualitySettings.vSyncCount = sync;
            QualitySettings.antiAliasing = aa; QualitySettings.maximumLODLevel = lod;
            QualitySettings.lodBias = bias; QualitySettings.shadowDistance = shadow;
            Time.time = time;
        }
    }

    private static void LegacyDisplay(Action<string, bool, string> check)
    {
        var p = new PerformanceSection { LegacyTuning = true, TargetFrameRate = 60, CharacterUpdateDivider = 0 };
        var failure = HarmonyLib.Harmony.PatchFailure;
        try
        {
            HarmonyLib.Harmony.PatchFailure = method => method.DeclaringType == typeof(MapEssentials.Map)
                ? new InvalidOperationException("map hook unavailable") : null;
            int before = Application.targetFrameRate;
            check("Failed map observer leaves no partial display hooks or temporary cap",
                PerformanceEngine.Apply(p, false) == 0 && Application.targetFrameRate == before
                && HarmonyLib.Harmony.CountFor("ifz.modpack.perf.display") == 0, "");
        }
        finally { HarmonyLib.Harmony.PatchFailure = failure; }

        foreach (bool handler in new[] { true, false })
        {
            p.UseGameFpsHandler = handler;
            Application.targetFrameRate = 30; QualitySettings.antiAliasing = 8; QualitySettings.vSyncCount = 2;
            PlayerPrefs.SetInt("FrameRateTarget", 30);
            PerformanceEngine.Apply(p, false);
            bool transient = PlayerPrefs.GetInt("FrameRateTarget") == 30;
            // The real SettingsPanel applies all three before GameSettings.Save, even
            // when the player's selection coincides with our temporary values.
            PerformanceEngine.SettingsApplying(out int before);
            FpsHandler.SetTargetFrameRate(60, false);
            PerformanceEngine.FrameRateSaved(60, false, true);
            QualitySettings.antiAliasing = 0; QualitySettings.vSyncCount = 0;
            PerformanceEngine.SettingsApplied(before, true);
            PlayerPrefs.SetInt("FrameRateTarget", 60);
            PerformanceEngine.Replay(p);
            PerformanceEngine.Restore();
            check("Explicit same-value FPS, AA and vsync survive legacy replay and disable, handler=" + handler,
                transient && Application.targetFrameRate == 60 && QualitySettings.antiAliasing == 0
                && QualitySettings.vSyncCount == 0 && PlayerPrefs.GetInt("FrameRateTarget") == 60
                && QualitySettings.shadowDistance == 230, "");
        }

        foreach (int outcome in new[] { 0, 1, 2 })
        {
            Application.targetFrameRate = 75; QualitySettings.vSyncCount = 2;
            PlayerPrefs.SetInt("FrameRateTarget", 75);
            PerformanceEngine.Apply(p, false);
            var generation = new System.Threading.Tasks.TaskCompletionSource<bool>();
            PerformanceEngine.BeforeGenerate();
            int saved = Application.targetFrameRate, savedSync = QualitySettings.vSyncCount;
            Application.targetFrameRate = 360; QualitySettings.vSyncCount = 0;
            PerformanceEngine.AfterGenerate(generation.Task);
            PerformanceEngine.Apply(p, false);
            if (outcome == 2) PerformanceEngine.Restore();
            bool loading = Application.targetFrameRate == 360 && QualitySettings.vSyncCount == 0;
            Application.targetFrameRate = saved; QualitySettings.vSyncCount = savedSync;
            if (outcome == 0) generation.SetResult(true);
            else if (outcome == 1) { generation.SetException(new Exception("map failed")); _ = generation.Task.Exception; }
            else generation.SetCanceled();
            PerformanceEngine.Tick(outcome == 2 ? null : p);
            bool resumed = Application.targetFrameRate == (outcome == 2 ? 75 : 60);
            PerformanceEngine.Restore();
            check("Map loading owns pacing until completion, outcome=" + outcome,
                loading && resumed && Application.targetFrameRate == 75 && QualitySettings.vSyncCount == 2
                && PlayerPrefs.GetInt("FrameRateTarget") == 75, "");
        }
    }

    private static void PacingTransitions(Action<string, bool, string> check)
    {
        var p = new PerformanceSection { LegacyTuning = true, TargetFrameRate = 60, CharacterUpdateDivider = 0 };
        bool main = ScenesManager.IsMainSceneActive, started = GameInitializer.IsGameStarted;
        bool switching = ScenesManager.IsSceneSwitching;
        try
        {
            foreach (int original in new[] { 60, 75, 360 })
            {
                GameInitializer.IsGameStarted = false;
                ScenesManager.IsMainSceneActive = true;
                ScenesManager.IsSceneSwitching = true;
                Application.targetFrameRate = 360;
                QualitySettings.vSyncCount = 0;
                PlayerPrefs.SetInt("FrameRateTarget", original);
                PerformanceEngine.Apply(p, true);
                ScenesManager.IsMainSceneActive = false;
                ScenesManager.IsSceneSwitching = false;
                PerformanceEngine.Tick(p);
                bool deferred = Application.targetFrameRate == 360 && PerformanceEngine.DisplayHookCount == 0;
                Application.targetFrameRate = original;
                GameInitializer.IsGameStarted = true;
                PerformanceEngine.Tick(p);
                bool active = Application.targetFrameRate == 60;
                PerformanceEngine.Restore();
                check("First activation while loading waits for the real cap, original=" + original,
                    deferred && active && Application.targetFrameRate == original
                    && PlayerPrefs.GetInt("FrameRateTarget") == original, "");
            }

            foreach (int selected in new[] { 60, 90 })
            {
                p.TargetFrameRate = 60;
                Application.targetFrameRate = 30;
                PlayerPrefs.SetInt("FrameRateTarget", 30);
                PerformanceEngine.Apply(p, true);
                FpsHandler.SetTargetFrameRate(selected, true);
                PerformanceEngine.FrameRateSaved(selected, true, true);
                PerformanceEngine.FrameRateSaved(45, false, true);
                PerformanceEngine.FrameRateSaved(45, true, false);
                PerformanceEngine.Replay(p);
                PerformanceEngine.Restore();
                check("Only completed console saves change the restored cap, selected=" + selected,
                    Application.targetFrameRate == selected && PlayerPrefs.GetInt("FrameRateTarget") == selected, "");

                PerformanceEngine.Apply(p, true);
                PerformanceEngine.SettingsApplying(out int before);
                FpsHandler.SetTargetFrameRate(selected, false);
                PerformanceEngine.FrameRateSaved(selected, false, true);
                QualitySettings.vSyncCount = 2;
                PerformanceEngine.SettingsApplied(before, true);
                PlayerPrefs.SetInt("FrameRateTarget", selected);
                PerformanceEngine.Replay(p);
                PerformanceEngine.BeforeGenerate();
                PerformanceEngine.AfterGenerate(System.Threading.Tasks.Task.CompletedTask);
                PerformanceEngine.Tick(p);
                bool passive = Application.targetFrameRate == selected && QualitySettings.vSyncCount == 2;
                p.TargetFrameRate = 120;
                PerformanceEngine.Apply(p, true);
                bool immediate = Application.targetFrameRate == 120 && QualitySettings.vSyncCount == p.VSyncCount;
                PerformanceEngine.BeforeGenerate();
                PerformanceEngine.AfterGenerate(System.Threading.Tasks.Task.CompletedTask);
                PerformanceEngine.Tick(p);
                bool resumed = Application.targetFrameRate == 120;
                PerformanceEngine.Restore();
                check("Only an explicit reload retakes pacing across maps, selected=" + selected,
                    passive && immediate && resumed && Application.targetFrameRate == selected
                    && QualitySettings.vSyncCount == 2 && PlayerPrefs.GetInt("FrameRateTarget") == selected, "");
            }
        }
        finally
        {
            ScenesManager.IsMainSceneActive = main;
            ScenesManager.IsSceneSwitching = switching;
            GameInitializer.IsGameStarted = started;
            PerformanceEngine.Restore();
        }
    }
}

namespace Gameplay.Notifications
{
    public sealed class Notificator { public void CustomUpdate() { } }
}
