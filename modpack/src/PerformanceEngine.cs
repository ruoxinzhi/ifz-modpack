using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace IFZ.ModPack
{
    /// <summary>Applies Unity quality/framerate settings and disables optional heavy render components.</summary>
    public static class PerformanceEngine
    {
        private static bool _hasSnapshot;
        private static bool _usedGameFpsHandler;
        private static int _originalFrameRate;
        private static bool _hadFrameRatePref;
        private static int _frameRatePref;
        private static int _vSyncCount;
        private static int _maximumLODLevel;
        private static int _antiAliasing;
        private static float _lodBias;
        private static float _shadowDistance;
        private static int _originalMaxFrames = -1;
        private static float _lastRescan = -1f;
        private static int _rescanned;
        private static float _lastPopulationSample = -1f;
        private static int _lastPopulationDivider = -1;

        /// <summary>
        /// Vanilla ships UpdateFrameProvider.MaxFrames = 15: every character only does its full
        /// update once every 15 frames. The game's own console command SetCharactersUpdateDivider
        /// writes this exact field, so it is a real, officially-supported CPU knob - not a placebo.
        /// Raising it trades a little responsiveness for a lot less per-frame work in big cities.
        /// </summary>
        private const string UpdateFrameProviderType = "Gameplay.Units.Characters.UpdateFrameProvider";

        private static readonly Dictionary<UnityEngine.Object, PropertyInfo> Disabled =
            new Dictionary<UnityEngine.Object, PropertyInfo>();

        public static int Apply(PerformanceSection p, bool log)
        {
            if (p == null || !p.Enabled) return 0;
            if (!_hasSnapshot) Snapshot();
            _usedGameFpsHandler = false;
            int applied = 0;

            try
            {
                if (p.TargetFrameRate > 0)
                {
                    if (p.UseGameFpsHandler && TrySetGameFrameRate(p.TargetFrameRate))
                    {
                        _usedGameFpsHandler = true;
                        applied++;
                    }
                    else
                    {
                        Application.targetFrameRate = p.TargetFrameRate;
                        PlayerPrefs.SetInt("FrameRateTarget", p.TargetFrameRate);
                        applied++;
                    }
                }
                QualitySettings.vSyncCount = Mathf.Clamp(p.VSyncCount, 0, 4);
                QualitySettings.lodBias = Mathf.Max(0.1f, p.LodBias);
                QualitySettings.maximumLODLevel = Mathf.Max(0, p.MaximumLODLevel);
                QualitySettings.shadowDistance = Mathf.Max(0f, p.ShadowDistance);
                QualitySettings.antiAliasing = (p.AntiAliasing == 2 || p.AntiAliasing == 4 || p.AntiAliasing == 8)
                    ? p.AntiAliasing : 0;
                applied += 5;
                if (log) ModPackLog.Info("quality: fps=" + p.TargetFrameRate + " vsync=" + p.VSyncCount
                                        + " lodBias=" + p.LodBias + " shadows=" + p.ShadowDistance);
            }
            catch (Exception e)
            {
                ModPackLog.Warn("quality settings failed: " + e.Message);
            }

            if (p.DisableHeavyPostProcessing && p.DisableComponents != null)
            {
                applied += SweepHeavyComponents(p, log);
                _lastRescan = Time.time;
            }

            applied += ApplyUnitDivider(p, log);
            return applied;
        }

        /// <summary>Once per frame. Re-sweeps heavy render components so scene changes do not reintroduce them.</summary>
        public static void Tick(PerformanceSection p)
        {
            if (p == null || !p.Enabled) return;
            ApplyPopulationDivider(p);
            if (!p.DisableHeavyPostProcessing || p.HeavyComponentRescanSeconds <= 0) return;
            float now = Time.time;
            // F-008: a scene reload can reset the clock; re-anchor instead of stalling the sweep.
            if (now < _lastRescan) { _lastRescan = now; return; }
            if (now - _lastRescan < p.HeavyComponentRescanSeconds) return;
            _lastRescan = now;
            int n = SweepHeavyComponents(p, false);
            _rescanned += n;
            if (n > 0) ModPackLog.VerboseInfo("heavy render components disabled on rescan: " + n);
        }

        public static int RescanCount { get { return _rescanned; } }
        public static float LastRescanTime { get { return _lastRescan; } }

        /// <summary>
        /// Select the official character update divider from population and frame pressure.
        /// The game already distributes Character.CustomUpdate across MaxFrames; increasing
        /// that value is the supported late-game lever and does not skip simulation methods.
        /// </summary>
        public static int SelectCharacterDivider(int population, int configured, float frameMs)
        {
            int result = Mathf.Clamp(configured <= 0 ? 1 : configured, 1, 60);
            if (population >= 1500) result = Mathf.Max(result, 60);
            else if (population >= 1000) result = Mathf.Max(result, 45);
            else if (population >= 600) result = Mathf.Max(result, 36);
            else if (population >= 300) result = Mathf.Max(result, 28);

            if (frameMs > 33f) result = Mathf.Max(result, 60);
            else if (frameMs > 25f) result = Mathf.Max(result, 45);
            else if (frameMs > 20f) result = Mathf.Max(result, 36);
            return Mathf.Clamp(result, 1, 60);
        }

        private static void ApplyPopulationDivider(PerformanceSection p)
        {
            float now;
            try { now = Time.unscaledTime; }
            catch (Exception) { return; }
            if (_lastPopulationSample >= 0f && now >= _lastPopulationSample
                && now - _lastPopulationSample < 1f) return;
            if (_lastPopulationSample > now) { _lastPopulationSample = now; return; }
            _lastPopulationSample = now;
            int population = GameBridge.PlayerCitizenCount();
            int divider = SelectCharacterDivider(population, p.CharacterUpdateDivider,
                                                 FrameBudget.SmoothedFrameMs);
            if (divider == _lastPopulationDivider) return;
            if (SetUnitDivider(divider))
            {
                _lastPopulationDivider = divider;
                ModPackLog.Info("adaptive population divider: population=" + population
                                + " frame=" + FrameBudget.SmoothedFrameMs.ToString("0.0")
                                + "ms -> " + divider);
            }
        }

        private static bool SetUnitDivider(int divider)
        {
            try
            {
                Type t = ReflectionUtil.FindType(UpdateFrameProviderType);
                FieldInfo field = t == null ? null
                    : t.GetField("MaxFrames", BindingFlags.Public | BindingFlags.Static);
                if (field == null) return false;
                if (_originalMaxFrames < 0) _originalMaxFrames = (int)field.GetValue(null);
                field.SetValue(null, Mathf.Clamp(divider, 1, 60));
                return true;
            }
            catch (Exception) { return false; }
        }

        private static int SweepHeavyComponents(PerformanceSection p, bool log)
        {
            int applied = 0;
            if (p.DisableComponents == null) return 0;
            foreach (string typeName in p.DisableComponents)
            {
                try
                {
                    int n = DisableComponents(typeName);
                    applied += n;
                    if (log && n > 0) ModPackLog.Info("disabled " + n + " x " + typeName);
                }
                catch (Exception e)
                {
                    ModPackLog.Warn("disable " + typeName + " failed: " + e.Message);
                }
            }
            return applied;
        }

        private static int ApplyUnitDivider(PerformanceSection p, bool log)
        {
            int divider = p.CharacterUpdateDivider;
            if (divider <= 0) return 0;
            try
            {
                Type t = ReflectionUtil.FindType(UpdateFrameProviderType);
                FieldInfo field = t == null ? null
                    : t.GetField("MaxFrames", BindingFlags.Public | BindingFlags.Static);
                if (field == null)
                {
                    ModPackLog.Warn("unit update divider skipped: UpdateFrameProvider.MaxFrames not found");
                    return 0;
                }
                if (_originalMaxFrames < 0) _originalMaxFrames = (int)field.GetValue(null);
                int clamped = Mathf.Clamp(divider, 1, 60);   // same range as the game's console command
                field.SetValue(null, clamped);
                if (log) ModPackLog.Info("unit update divider: " + _originalMaxFrames + " -> " + clamped
                                         + " (official UpdateFrameProvider.MaxFrames)");
                return 1;
            }
            catch (Exception e)
            {
                ModPackLog.Warn("unit update divider failed: " + e.Message);
                return 0;
            }
        }

        /// <summary>
        /// Reverts quality settings and re-enables exactly the components this modpack disabled.
        /// Called when a Reload() turns the mod off; without it "Enabled=false" would be cosmetic.
        /// </summary>
        public static int Restore()
        {
            if (!_hasSnapshot) return 0;
            int restored = 0;
            try
            {
                if (_usedGameFpsHandler) TrySetGameFrameRate(_originalFrameRate);
                else Application.targetFrameRate = _originalFrameRate;
                if (_hadFrameRatePref) PlayerPrefs.SetInt("FrameRateTarget", _frameRatePref);
                QualitySettings.vSyncCount = _vSyncCount;
                QualitySettings.lodBias = _lodBias;
                QualitySettings.maximumLODLevel = _maximumLODLevel;
                QualitySettings.shadowDistance = _shadowDistance;
                QualitySettings.antiAliasing = _antiAliasing;
                restored += 6;
            }
            catch (Exception e)
            {
                ModPackLog.Warn("quality restore failed: " + e.Message);
            }
            foreach (KeyValuePair<UnityEngine.Object, PropertyInfo> kv in Disabled)
            {
                if (kv.Key == null) continue; // destroyed by a scene change
                try
                {
                    kv.Value.SetValue(kv.Key, true, null);
                    restored++;
                }
                catch (Exception e)
                {
                    ModPackLog.Warn("component re-enable failed: " + e.Message);
                }
            }
            if (_originalMaxFrames >= 0)
            {
                try
                {
                    Type t = ReflectionUtil.FindType(UpdateFrameProviderType);
                    FieldInfo field = t == null ? null
                        : t.GetField("MaxFrames", BindingFlags.Public | BindingFlags.Static);
                    if (field != null) { field.SetValue(null, _originalMaxFrames); restored++; }
                }
                catch (Exception e)
                {
                    ModPackLog.Warn("unit update divider restore failed: " + e.Message);
                }
                _originalMaxFrames = -1;
            }
            Disabled.Clear();
            _usedGameFpsHandler = false;
            _hasSnapshot = false;
            _lastRescan = -1f;
            _rescanned = 0;
            _lastPopulationSample = -1f;
            _lastPopulationDivider = -1;
            ModPackLog.Info("performance settings restored: " + restored);
            return restored;
        }

        private static void Snapshot()
        {
            _originalFrameRate = Application.targetFrameRate;
            _hadFrameRatePref = PlayerPrefs.HasKey("FrameRateTarget");
            _frameRatePref = _hadFrameRatePref ? PlayerPrefs.GetInt("FrameRateTarget") : 0;
            _vSyncCount = QualitySettings.vSyncCount;
            _lodBias = QualitySettings.lodBias;
            _maximumLODLevel = QualitySettings.maximumLODLevel;
            _shadowDistance = QualitySettings.shadowDistance;
            _antiAliasing = QualitySettings.antiAliasing;
            _hasSnapshot = true;
        }

        /// <summary>Use the game's own FpsHandler when available so the setting persists in its options menu.</summary>
        private static bool TrySetGameFrameRate(int fps)
        {
            foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type t = asm.GetType("FpsHandler", false);
                if (t == null) continue;
                MethodInfo m = t.GetMethod("SetTargetFrameRate",
                    BindingFlags.Public | BindingFlags.Static, null,
                    new Type[] { typeof(int), typeof(bool) }, null);
                if (m == null) continue;
                m.Invoke(null, new object[] { fps, true });
                return true;
            }
            return false;
        }

        private static int DisableComponents(string typeName)
        {
            Type type = ReflectionUtil.FindType(typeName);
            if (type == null) return 0;
            UnityEngine.Object[] objects = UnityEngine.Object.FindObjectsOfType(type);
            if (objects == null) return 0;
            int count = 0;
            foreach (UnityEngine.Object obj in objects)
            {
                if (obj == null) continue;
                PropertyInfo enabled = obj.GetType().GetProperty("enabled",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (enabled == null || !enabled.CanWrite) continue;
                if (!Disabled.ContainsKey(obj)) Disabled[obj] = enabled;
                enabled.SetValue(obj, false, null);
                count++;
            }
            return count;
        }
    }
}
