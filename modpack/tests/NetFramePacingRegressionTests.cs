using System;
using IFZ.ModPack;
using UnityEngine;
using UnityEngine.Rendering;

internal static class NetFramePacingRegressionTests
{
    private static bool Matches(int target, int sync, int interval)
    {
        return Application.targetFrameRate == target && QualitySettings.vSyncCount == sync
            && OnDemandRendering.renderFrameInterval == interval;
    }

    private static void Frames(int count, int hz)
    {
        Time.unscaledDeltaTime = 1f / hz;
        for (int i = 0; i < count; i++)
        {
            Time.frameCount++;
            NetFramePacing.Tick(true);
        }
    }

    public static void Run(Action<string, bool, string> check)
    {
        int oldTarget = Application.targetFrameRate, oldSync = QualitySettings.vSyncCount;
        int oldInterval = OnDemandRendering.renderFrameInterval, oldFrame = Time.frameCount;
        float oldDelta = Time.unscaledDeltaTime;
        const string pref = "FrameRateTarget";
        bool hadPref = PlayerPrefs.HasKey(pref);
        int oldPref = PlayerPrefs.GetInt(pref);
        try
        {
            NetFramePacing.Disable();
            PlayerPrefs.SetInt(pref, 47);
            string reason;
            foreach (int[] values in new[] { new[] { -1, 0, 1 }, new[] { 60, 0, 1 },
                new[] { 30, 1, 1 }, new[] { 30, 0, 2 } })
            {
                Application.targetFrameRate = values[0];
                QualitySettings.vSyncCount = values[1];
                OnDemandRendering.renderFrameInterval = values[2];
                bool refused = !NetFramePacing.TryEnable(out reason);
                check("Frame pacing: reject incompatible settings " + string.Join("/", values),
                    refused && !NetFramePacing.Enabled && !string.IsNullOrEmpty(reason)
                    && Matches(values[0], values[1], values[2]), reason);
            }

            OnDemandRendering.renderFrameInterval = 1;
            Frames(120, 30);
            check("Frame pacing: an active session alone leaves 30 FPS untouched",
                !NetFramePacing.Enabled && Matches(30, 0, 1), NetFramePacing.Status);

            var failure = HarmonyLib.Harmony.PatchFailure;
            try
            {
                HarmonyLib.Harmony.PatchFailure = method => method.DeclaringType == typeof(FpsHandler)
                    ? new InvalidOperationException("cannot observe the native FPS setter") : null;
                bool refused = !NetFramePacing.TryEnable(out reason);
                check("Frame pacing: unavailable native display observer leaves no hooks or temporary settings",
                    refused && !NetFramePacing.Enabled && Matches(30, 0, 1) && PerformanceEngine.DisplayHookCount == 0, reason);
            }
            finally { HarmonyLib.Harmony.PatchFailure = failure; NetFramePacing.Disable(); }

            OnDemandRendering.FailNextIntervalWrite = true;
            bool failed = !NetFramePacing.TryEnable(out reason);
            check("Frame pacing: a partially applied Unity setting rolls back",
                failed && !NetFramePacing.Enabled && Matches(30, 0, 1) && !string.IsNullOrEmpty(reason), reason);

            bool started = NetFramePacing.TryEnable(out reason);
            Frames(720, 120);
            check("Frame pacing: explicit opt-in keeps 120 Hz updates and 30 FPS rendering",
                started && NetFramePacing.Enabled && Matches(120, 0, 4) && PlayerPrefs.GetInt(pref) == 47,
                NetFramePacing.Status);
            NetFramePacing.Tick(false);
            Frames(120, 30);
            check("Frame pacing: leaving restores the cap and never enables the next session",
                !NetFramePacing.Enabled && Matches(30, 0, 1), NetFramePacing.Status);

            started = NetFramePacing.TryEnable(out reason);
            OnDemandRendering.SkipNextIntervalWrite = true;
            NetFramePacing.Disable();
            check("Frame pacing: a lost render interval restoration is detected and retried",
                started && !NetFramePacing.Enabled && Matches(30, 0, 1), NetFramePacing.Status);

            started = NetFramePacing.TryEnable(out reason);
            Frames(120, 60);
            bool grace = NetFramePacing.Enabled;
            Frames(60, 60);
            check("Frame pacing: sustained low update rate restores rendering after the grace period",
                started && grace && !NetFramePacing.Enabled && Matches(30, 0, 1)
                && !string.IsNullOrEmpty(NetFramePacing.Status), NetFramePacing.Status);

            started = NetFramePacing.TryEnable(out reason);
            Frames(288, 120);
            Frames(1, 10);
            NetFramePacing.Tick(true); // Same Unity frame; not another hitch.
            bool isolated = NetFramePacing.Enabled;
            Frames(60, 120);
            Frames(1, 15);
            check("Frame pacing: repeated stalls spanning sample windows restore normal rendering despite a healthy mean",
                started && isolated && !NetFramePacing.Enabled && Matches(30, 0, 1), NetFramePacing.Status);
            NetFramePacing.Disable();

            started = NetFramePacing.TryEnable(out reason);
            Frames(1, 15);
            for (int i = 0; i < 180; i++) { Frames(1, 110); Frames(1, 132); }
            Frames(1, 15);
            check("Frame pacing: restart forgets earlier stalls; mild variation and separated hitches do not disable",
                started && NetFramePacing.Enabled && Matches(120, 0, 4), NetFramePacing.Status);
            NetFramePacing.Disable();

            started = NetFramePacing.TryEnable(out reason);
            Application.targetFrameRate = 75;
            NetFramePacing.Tick(true);
            check("Frame pacing: an external FPS change wins while the old render interval is restored",
                started && !NetFramePacing.Enabled && Matches(75, 0, 1), NetFramePacing.Status);

            Application.targetFrameRate = 30;
            started = NetFramePacing.TryEnable(out reason);
            OnDemandRendering.renderFrameInterval = 2;
            NetFramePacing.Disable();
            NetFramePacing.Disable();
            check("Frame pacing: manual shutdown leaves an external render interval alone",
                started && !NetFramePacing.Enabled && Matches(30, 0, 2), NetFramePacing.Status);

            OnDemandRendering.renderFrameInterval = 1;
            started = NetFramePacing.TryEnable(out reason);
            QualitySettings.vSyncCount = 2;
            NetFramePacing.Tick(true);
            check("Frame pacing: external VSync changes restore only owned fields and leave prefs alone",
                started && !NetFramePacing.Enabled && Matches(30, 2, 1) && PlayerPrefs.GetInt(pref) == 47,
                NetFramePacing.Status);

            QualitySettings.vSyncCount = 0;
            started = NetFramePacing.TryEnable(out reason);
            FpsHandler.SetTargetFrameRate(120, true);
            PerformanceEngine.FrameRateSaved(120, true, true);
            NetFramePacing.Disable();
            check("Frame pacing: closing immediately after a console save keeps the selected 120 FPS",
                started && !NetFramePacing.Enabled && Matches(120, 0, 1) && PlayerPrefs.GetInt(pref) == 120,
                NetFramePacing.Status);

            foreach (int sync in new[] { 0, 2 })
            {
                Application.targetFrameRate = 30;
                QualitySettings.vSyncCount = 0;
                started = NetFramePacing.TryEnable(out reason);
                PerformanceEngine.SettingsApplying(out int before);
                QualitySettings.vSyncCount = sync;
                FpsHandler.SetTargetFrameRate(120, false);
                PerformanceEngine.FrameRateSaved(120, false, true);
                PerformanceEngine.SettingsApplied(before, true);
                NetFramePacing.Tick(true);
                check("Frame pacing: applying a native 120 FPS cap returns rendering to the game, vsync=" + sync,
                    started && !NetFramePacing.Enabled && Matches(120, sync, 1), NetFramePacing.Status);
                NetFramePacing.Disable();
            }

            QualitySettings.vSyncCount = 0;
            Application.targetFrameRate = 30;
            started = NetFramePacing.TryEnable(out reason);
            PerformanceEngine.FrameRateSaved(120, false, true); // Outside SettingsApplier, not a save.
            PerformanceEngine.SettingsApplying(out int prior);
            PerformanceEngine.FrameRateSaved(120, false, false); // Suppressed native setter.
            PerformanceEngine.FrameRateSaved(90, false, true);   // Native setter failed to write 90.
            PerformanceEngine.SettingsApplied(prior, true);
            PerformanceEngine.SettingsApplying(out prior);
            PerformanceEngine.FrameRateSaved(120, false, true);
            PerformanceEngine.SettingsApplied(prior, false);     // Suppressed native application.
            PerformanceEngine.FrameRateSaved(120, true, false);
            NetFramePacing.Tick(true);
            bool retained = NetFramePacing.Enabled && Matches(120, 0, 4);
            NetFramePacing.Disable();
            check("Frame pacing: an incomplete native application cannot claim the temporary target",
                started && retained && Matches(30, 0, 1) && PerformanceEngine.DisplayHookCount == 0, NetFramePacing.Status);

            Application.targetFrameRate = 75;
            var legacy = new PerformanceSection { LegacyTuning = true, TargetFrameRate = 30, CharacterUpdateDivider = 0 };
            PerformanceEngine.Apply(legacy, false);
            started = NetFramePacing.TryEnable(out reason);
            PerformanceEngine.Restore();
            NetFramePacing.Disable();
            check("Frame pacing: releasing legacy first restores the player's original cap",
                started && Matches(75, 0, 1) && PerformanceEngine.DisplayHookCount == 0, NetFramePacing.Status);

            Application.targetFrameRate = 75;
            PerformanceEngine.Apply(legacy, false);
            started = NetFramePacing.TryEnable(out reason);
            PerformanceEngine.Replay(legacy);
            bool stillPacing = NetFramePacing.Enabled && Matches(120, 0, 4);
            NetFramePacing.Disable();
            bool stillLegacy = Matches(30, 0, 1) && PerformanceEngine.DisplayHookCount > 0;
            PerformanceEngine.Restore();
            check("Frame pacing: disabling low latency first keeps legacy observation until its own teardown",
                started && stillPacing && stillLegacy && Matches(75, 0, 1) && PerformanceEngine.DisplayHookCount == 0,
                NetFramePacing.Status);

            Application.targetFrameRate = 30;
            started = NetFramePacing.TryEnable(out reason);
            legacy.TargetFrameRate = 60;
            PerformanceEngine.Apply(legacy, false);
            NetFramePacing.Tick(true);
            bool applied = Matches(60, 0, 1);
            PerformanceEngine.Restore();
            check("Frame pacing: enabling legacy cannot snapshot the temporary 120 Hz as the player's cap",
                started && applied && Matches(30, 0, 1) && PerformanceEngine.DisplayHookCount == 0, NetFramePacing.Status);
        }
        finally
        {
            OnDemandRendering.FailNextIntervalWrite = false;
            OnDemandRendering.SkipNextIntervalWrite = false;
            NetFramePacing.Disable();
            PerformanceEngine.Restore();
            Application.targetFrameRate = oldTarget;
            QualitySettings.vSyncCount = oldSync;
            OnDemandRendering.renderFrameInterval = oldInterval;
            Time.unscaledDeltaTime = oldDelta;
            Time.frameCount = oldFrame;
            if (hadPref) PlayerPrefs.SetInt(pref, oldPref);
            else PlayerPrefs.DeleteKey(pref);
        }
    }
}
