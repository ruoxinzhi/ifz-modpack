using System;
using UnityEngine;
using UnityEngine.Rendering;

namespace IFZ.ModPack
{
    // Main thread only. The menu opts in; an active session never opts in by itself.
    internal static class NetFramePacing
    {
        private const int OriginalFps = 30, UpdateHz = 120, RenderInterval = UpdateHz / OriginalFps;
        private const double WindowSeconds = 2.5, MinimumHz = UpdateHz * 0.95;
        private const float LongUpdateSeconds = 2f / OriginalFps;
        private const string Off = "未开启";
        private static int _lastFrame, _samples;
        private static double _seconds, _sinceLongUpdate;
        private static bool _targetReleased;

        internal static bool Enabled { get; private set; }
        internal static string Status { get; private set; } = Off;

        private static bool SettingsMatch()
        {
            return !_targetReleased && Application.targetFrameRate == UpdateHz && QualitySettings.vSyncCount == 0
                && OnDemandRendering.renderFrameInterval == RenderInterval;
        }

        // Called by the native settings observers. Leave teardown to Tick or an explicit
        // close; never unpatch a method from inside its own Harmony callback.
        internal static void ReleaseTarget() { if (Enabled) _targetReleased = true; }

        internal static bool TryEnable(out string reason)
        {
            reason = "";
            try
            {
                if (Enabled)
                {
                    if (SettingsMatch()) return true;
                    Stop("显示设置已更改，已关闭");
                    reason = Status;
                    return false;
                }
                if (QualitySettings.vSyncCount != 0) reason = "请先关闭垂直同步";
                else if (Application.targetFrameRate != OriginalFps) reason = "仅适用于限帧 30 FPS";
                else if (OnDemandRendering.renderFrameInterval != 1) reason = "渲染间隔已被其他设置调整";
                if (reason.Length != 0)
                {
                    Status = reason;
                    return false;
                }

                _lastFrame = Time.frameCount;
                if (!PerformanceEngine.ObserveDisplayChanges())
                {
                    reason = Status = "无法跟踪游戏显示设置，未开启低延迟模式";
                    return false;
                }
                _targetReleased = false;
                _samples = 0;
                _seconds = 0;
                _sinceLongUpdate = double.PositiveInfinity;
                // Take ownership before either setter, so even a partial write can roll back.
                Enabled = true;
                Application.targetFrameRate = UpdateHz;
                OnDemandRendering.renderFrameInterval = RenderInterval;
                if (SettingsMatch())
                {
                    Status = "本局目标：120 Hz 更新，30 FPS 画面";
                    return true;
                }
                Stop("未能应用帧率设置");
            }
            catch (Exception)
            {
                Stop("当前环境无法调整帧率");
            }
            reason = Status;
            return false;
        }

        internal static void Tick(bool active)
        {
            if (!Enabled) return;
            if (!active) { Disable(); return; }
            try
            {
                if (!SettingsMatch()) { Stop("显示设置已更改，已关闭"); return; }
                int frame = Time.frameCount;
                if (frame == _lastFrame) return;
                _lastFrame = frame;
                float delta = Time.unscaledDeltaTime;
                if (delta <= 0 || float.IsNaN(delta)) return;
                // A good mean can hide repeated gaps spanning two target picture periods.
                // Keep the gap history across adjacent sampling windows.
                _sinceLongUpdate += delta;
                if (delta >= LongUpdateSeconds)
                {
                    if (_sinceLongUpdate <= WindowSeconds) { Stop("多次出现长帧，已关闭"); return; }
                    _sinceLongUpdate = 0;
                }
                _samples++;
                _seconds += delta;
                if (_seconds < WindowSeconds) return;
                double hz = _samples / _seconds;
                _seconds = 0;
                _samples = 0;
                if (hz < MinimumHz) Stop("更新不足（" + hz.ToString("0") + " Hz），已关闭");
                else Status = "更新 " + hz.ToString("0") + " Hz，目标画面 30 FPS";
            }
            catch (Exception)
            {
                Stop("无法检查帧率，已关闭");
            }
        }

        internal static void Disable() { Stop(Off); }

        private static void Stop(string status)
        {
            Status = status;
            if (!Enabled) return;
            Enabled = false;
            // A display change can replace one field without touching the other.
            // Release only our values, independently even if a Unity call fails.
            bool intervalRestored = false, rateRestored = _targetReleased;
            // A setter can fail before or after the write. Re-read ownership before a single retry.
            for (int attempt = 0; attempt < 2 && (!intervalRestored || !rateRestored); attempt++)
            {
                if (!intervalRestored) try
                {
                    if (OnDemandRendering.renderFrameInterval == RenderInterval)
                        OnDemandRendering.renderFrameInterval = 1;
                    intervalRestored = OnDemandRendering.renderFrameInterval != RenderInterval;
                }
                catch (Exception) { }
                if (!rateRestored) try
                {
                    if (Application.targetFrameRate == UpdateHz)
                        Application.targetFrameRate = OriginalFps;
                    rateRestored = Application.targetFrameRate != UpdateHz;
                }
                catch (Exception) { }
            }
            PerformanceEngine.RetryDisplayCleanup();
            if (!intervalRestored || !rateRestored)
            {
                Status = "帧率设置未完全恢复，请检查显示设置";
                ModPackLog.Warn(Status);
            }
        }
    }
}
