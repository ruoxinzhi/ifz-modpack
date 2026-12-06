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
        private static float _lastDividerRestoreCheck = -1f;
        private const float DividerRestoreCheckInterval = 1f;

        /// <summary>
        /// Character caches its update slot in Awake but reads MaxFrames for its per-frame modulo.
        /// Therefore this field may only be changed before any Character instance exists.
        /// </summary>
        private const string UpdateFrameProviderType = "Gameplay.Units.Characters.UpdateFrameProvider";
        private const string CharacterType = "Gameplay.Units.Characters.Character";

        private static readonly Dictionary<UnityEngine.Object, PropertyInfo> Disabled =
            new Dictionary<UnityEngine.Object, PropertyInfo>();

        public static int Apply(PerformanceSection p, bool log)
        {
            if (p == null || !p.Enabled) return Restore();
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

            applied += RestoreHeavyComponents();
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
            if (p == null || !p.Enabled)
            {
                if (_hasSnapshot || Disabled.Count > 0) Restore();
                else if (_originalMaxFrames >= 0)
                {
                    bool scanned;
                    string reason;
                    if (TryRestoreUnitDivider(false, out scanned, out reason))
                        ModPackLog.Info("unit update divider restored after all characters despawned");
                    else if (scanned)
                        ModPackLog.VerboseInfo("unit update divider restore deferred: " + reason);
                }
                return;
            }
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

        private static int SweepHeavyComponents(PerformanceSection p, bool log)
        {
            List<UnityEngine.Object> destroyed = null;
            foreach (UnityEngine.Object component in Disabled.Keys)
                if (component == null)
                {
                    if (destroyed == null) destroyed = new List<UnityEngine.Object>();
                    destroyed.Add(component);
                }
            if (destroyed != null)
                foreach (UnityEngine.Object component in destroyed) Disabled.Remove(component);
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
                int clamped = Mathf.Clamp(divider, 1, 60);   // same range as the game's console command
                int current = (int)field.GetValue(null);
                if (current == clamped) return 0;
                string reason;
                if (!CanChangeUnitDivider(out reason))
                {
                    ModPackLog.Warn("unit update divider unchanged: " + reason);
                    return 0;
                }
                if (_originalMaxFrames < 0) _originalMaxFrames = current;
                field.SetValue(null, clamped);
                if (log) ModPackLog.Info("unit update divider: " + _originalMaxFrames + " -> " + clamped
                                         + " before Character creation (UpdateFrameProvider.MaxFrames)");
                return 1;
            }
            catch (Exception e)
            {
                ModPackLog.Warn("unit update divider failed: " + e.Message);
                return 0;
            }
        }

        private static bool CanChangeUnitDivider(out string reason)
        {
            Type characterType = ReflectionUtil.FindType(CharacterType);
            if (characterType == null)
            {
                reason = "Character type is unavailable; cannot verify slot ownership";
                return false;
            }

            try
            {
                // Prefer inactive-object enumeration when the game's Unity version exposes it.
                // Older supported Unity APIs only expose the active-object overload.
                MethodInfo findAll = typeof(UnityEngine.Object).GetMethod("FindObjectsOfType",
                    BindingFlags.Public | BindingFlags.Static, null,
                    new Type[] { typeof(Type), typeof(bool) }, null);
                UnityEngine.Object[] characters = findAll == null
                    ? UnityEngine.Object.FindObjectsOfType(characterType)
                    : findAll.Invoke(null, new object[] { characterType, true }) as UnityEngine.Object[];
                if (characters == null)
                {
                    reason = "Character enumeration failed; preserving existing divider";
                    return false;
                }
                for (int i = 0; i < characters.Length; i++)
                {
                    if (characters[i] == null) continue;
                    reason = "characters already exist; their native update slots are fixed for this session";
                    return false;
                }
                reason = null;
                return true;
            }
            catch (Exception e)
            {
                reason = "Character enumeration failed (" + e.GetType().Name + "); preserving existing divider";
                return false;
            }
        }

        /// <summary>
        /// Reverts quality settings and re-enables exactly the components this modpack disabled.
        /// Called when a Reload() turns the mod off; without it "Enabled=false" would be cosmetic.
        /// </summary>
        public static int Restore()
        {
            if (!_hasSnapshot && _originalMaxFrames < 0 && Disabled.Count == 0) return 0;
            int restored = 0;
            if (_hasSnapshot)
            {
                try
                {
                    if (_usedGameFpsHandler) TrySetGameFrameRate(_originalFrameRate);
                    else Application.targetFrameRate = _originalFrameRate;
                    if (_hadFrameRatePref) PlayerPrefs.SetInt("FrameRateTarget", _frameRatePref);
                    else PlayerPrefs.DeleteKey("FrameRateTarget");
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
            }
            restored += RestoreHeavyComponents();
            if (_originalMaxFrames >= 0)
            {
                bool scanned;
                string reason;
                if (TryRestoreUnitDivider(true, out scanned, out reason))
                {
                    restored++;
                }
                else if (scanned)
                {
                    ModPackLog.Warn("unit update divider restore deferred: " + reason);
                }
            }
            _usedGameFpsHandler = false;
            _hasSnapshot = false;
            _lastRescan = -1f;
            _rescanned = 0;
            ModPackLog.Info("performance settings restored: " + restored);
            return restored;
        }

        private static int RestoreHeavyComponents()
        {
            int restored = 0;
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
            Disabled.Clear();
            return restored;
        }

        private static bool TryRestoreUnitDivider(bool forceScan, out bool scanned, out string reason)
        {
            scanned = false;
            reason = null;
            if (_originalMaxFrames < 0) return false;

            float now;
            try { now = Time.unscaledTime; }
            catch (Exception e)
            {
                reason = "clock unavailable (" + e.GetType().Name + ")";
                return false;
            }
            if (!forceScan && _lastDividerRestoreCheck >= 0f && now >= _lastDividerRestoreCheck
                && now - _lastDividerRestoreCheck < DividerRestoreCheckInterval) return false;
            _lastDividerRestoreCheck = now;
            scanned = true;

            if (!CanChangeUnitDivider(out reason)) return false;
            try
            {
                Type t = ReflectionUtil.FindType(UpdateFrameProviderType);
                FieldInfo field = t == null ? null
                    : t.GetField("MaxFrames", BindingFlags.Public | BindingFlags.Static);
                if (field == null)
                {
                    reason = "UpdateFrameProvider.MaxFrames not found";
                    return false;
                }
                field.SetValue(null, _originalMaxFrames);
                _originalMaxFrames = -1;
                _lastDividerRestoreCheck = -1f;
                return true;
            }
            catch (Exception e)
            {
                reason = "divider restore failed (" + e.GetType().Name + ")";
                ModPackLog.Warn("unit update divider restore failed: " + e.Message);
                return false;
            }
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
                if (enabled == null || !enabled.CanRead || !enabled.CanWrite
                    || enabled.PropertyType != typeof(bool)) continue;
                if (!(bool)enabled.GetValue(obj, null)) continue;
                enabled.SetValue(obj, false, null);
                if (!Disabled.ContainsKey(obj)) Disabled[obj] = enabled;
                count++;
            }
            return count;
        }
    }
}
