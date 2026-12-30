using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading.Tasks;
using HarmonyLib;
using UnityEngine;
using ZenjectExtensions.Installers;

namespace IFZ.ModPack
{
    /// <summary>Applies Unity quality/framerate settings and disables optional heavy render components.</summary>
    public static class PerformanceEngine
    {
        private static bool _hasSnapshot;
        private static DisplaySettings _original, _applied;
        private static readonly Harmony DisplayHooks = new Harmony("ifz.modpack.perf.display");
        private static readonly HashSet<MethodBase> DisplayTargets = new HashSet<MethodBase>();
        internal static int DisplayHookCount => DisplayTargets.Count;
        private static readonly List<Task> Generations = new List<Task>();
        private static bool _resumeAfterGeneration;
        private static bool _pendingExplicitApply;
        private static bool _pacingReleased;
        private static int _nativeRateWrites;
        private static int _originalMaxFrames = -1;
        private static int _pendingMaxFrames = -1;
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

        internal static bool ObserveDisplayChanges()
        {
            // Both features need the same observers. Their temporary frame caps must never
            // be treated as a saved setting, even when the selected value happens to match.
            if (_hasSnapshot || NetFramePacing.Enabled) return true;
            if (DisplayTargets.Count != 0) PerformanceHooks.RemoveTargets(DisplayHooks, DisplayTargets);
            if (DisplayTargets.Count != 0) return false;
            var apply = typeof(global::Settings.SettingsApplier).GetMethod("Apply", new[] { typeof(bool) });
            var generate = typeof(MapEssentials.Map).GetMethod("Generate", Type.EmptyTypes);
            var fps = typeof(global::FpsHandler).GetMethod("SetTargetFrameRate", new[] { typeof(int), typeof(bool) });
            if (apply == null || generate?.ReturnType != typeof(Task) || fps == null || !fps.IsStatic)
            {
                ModPackLog.Warn("Temporary display settings skipped: native display lifecycle unavailable");
                return false;
            }
            const BindingFlags hooks = BindingFlags.Static | BindingFlags.NonPublic;
            try
            {
                DisplayTargets.Add(apply);
                DisplayHooks.Patch(apply, new HarmonyMethod(typeof(PerformanceEngine).GetMethod(nameof(SettingsApplying), hooks)),
                    new HarmonyMethod(typeof(PerformanceEngine).GetMethod(nameof(SettingsApplied), hooks)));
                DisplayTargets.Add(fps);
                DisplayHooks.Patch(fps, null, new HarmonyMethod(typeof(PerformanceEngine).GetMethod(nameof(FrameRateSaved), hooks)));
                DisplayTargets.Add(generate);
                DisplayHooks.Patch(generate, new HarmonyMethod(typeof(PerformanceEngine).GetMethod(nameof(BeforeGenerate), hooks)),
                    new HarmonyMethod(typeof(PerformanceEngine).GetMethod(nameof(AfterGenerate), hooks)));
                return true;
            }
            catch (Exception e)
            {
                PerformanceHooks.RemoveTargets(DisplayHooks, DisplayTargets);
                ModPackLog.Warn("Temporary display settings skipped: " + e.Message);
                return false;
            }
        }

        // SettingsApplier.Apply precedes GameSettings.Save. Observe the completed
        // operation, including same-value choices; Dispose clears the game's event.
        internal static void SettingsApplying(out int __state) { __state = _nativeRateWrites; }

        internal static void SettingsApplied(int __state, bool __runOriginal)
        {
            if (!__runOriginal) return;
            if (NetFramePacing.Enabled)
            {
                // The temporary 120 Hz value alone is not proof that Apply actually
                // wrote 120 FPS. Require its successful native setter call as well.
                if (__state == _nativeRateWrites) return;
                NetFramePacing.ReleaseTarget();
            }
            if (!_hasSnapshot) return;
            _original.AcceptSettings(DisplaySettings.Read());
            _pacingReleased = true;
        }

        // The native console bypasses SettingsApplier. A runtime-only write
        // (including our own) must never be imported as a saved choice.
        internal static void FrameRateSaved(int __0, bool __1, bool __runOriginal)
        {
            if (!__runOriginal || Application.targetFrameRate != __0) return;
            _nativeRateWrites++;
            if (!__1) return;
            NetFramePacing.ReleaseTarget();
            if (!_hasSnapshot) return;
            _original.Rate = __0;
            _pacingReleased = true;
        }

        internal static void RetryDisplayCleanup()
        {
            if (!_hasSnapshot && !NetFramePacing.Enabled && DisplayTargets.Count != 0)
                PerformanceHooks.RemoveTargets(DisplayHooks, DisplayTargets);
        }

        // Map.Generate captures these values before awaiting work and writes them
        // back in finally. Give it the player's values so disabling or shutting down
        // during generation cannot leave a temporary cap in that saved state.
        internal static void BeforeGenerate()
        {
            if (!_hasSnapshot || Generating()) return;
            var current = DisplaySettings.Read();
            if (!current.SamePacing(_applied)) _pacingReleased = true;
            _original.RestorePacing(_applied, current);
            if (!_pacingReleased) _applied.CopyPacing(DisplaySettings.Read());
            _resumeAfterGeneration = true;
        }

        internal static void AfterGenerate(Task __result)
        {
            if (_resumeAfterGeneration && __result != null && !__result.IsCompleted) Generations.Add(__result);
        }

        private static bool Generating()
        {
            // Observe completion on Unity's main thread without wrapping the Task,
            // changing its exception/cancellation semantics or touching a worker.
            for (int i = Generations.Count - 1; i >= 0; i--)
                if (Generations[i].IsCompleted) Generations.RemoveAt(i);
            return Generations.Count != 0;
        }

        public static int Apply(PerformanceSection p, bool log)
        {
            return ApplySettings(p, log, true);
        }

        internal static int Replay(PerformanceSection p)
        {
            return ApplySettings(p, false, false);
        }

        private static int ApplySettings(PerformanceSection p, bool log, bool explicitApply)
        {
            if (p == null || !p.UseLegacyTuning) return Restore();
            // First activation can occur *inside* the asynchronous Generate call,
            // before we had an observer. Never snapshot a transition's temporary cap.
            if (Generating() || (!_hasSnapshot && (ScenesManager.IsSceneSwitching
                || (!GameInitializer.IsGameStarted && !ScenesManager.IsMainSceneActive))))
            {
                _resumeAfterGeneration = true;
                _pendingExplicitApply |= explicitApply;
                return 0;
            }
            explicitApply |= _pendingExplicitApply;
            _pendingExplicitApply = false;
            _resumeAfterGeneration = false;
            // A fresh profile must snapshot the real cap, never the temporary 120 Hz.
            if (NetFramePacing.Enabled && (explicitApply || !_hasSnapshot)) NetFramePacing.Disable();
            if (!_hasSnapshot && !ObserveDisplayChanges()) return 0;
            DisplaySettings before = DisplaySettings.Read();
            // A foreign runtime cap is not a settings commit. Leave it in place
            // without importing it as the player's baseline on periodic replay.
            if (!_hasSnapshot) { _original = before; _pacingReleased = false; }
            else
            {
                _original.AcceptChanges(before, _applied);
                if (explicitApply)
                {
                    _original.AcceptPacingChanges(before, _applied);
                    _pacingReleased = false;
                }
                else if (!NetFramePacing.Enabled && !before.SamePacing(_applied)) _pacingReleased = true;
            }
            bool ownPacing = !_pacingReleased && !NetFramePacing.Enabled;
            int applied = 0;

            try
            {
                if (ownPacing && p.TargetFrameRate > 0)
                {
                    if (p.UseGameFpsHandler) global::FpsHandler.SetTargetFrameRate(p.TargetFrameRate, false);
                    else Application.targetFrameRate = p.TargetFrameRate;
                    applied++;
                }
                else if (ownPacing && _hasSnapshot && before.Rate == _applied.Rate && before.Rate != _original.Rate)
                {
                    // A reload can turn off only the cap. Keep an intervening native
                    // selection and leave the rest of the quality profile in effect.
                    Application.targetFrameRate = _original.Rate;
                    applied++;
                }
                if (ownPacing) QualitySettings.vSyncCount = Mathf.Clamp(p.VSyncCount, 0, 4);
                QualitySettings.lodBias = Mathf.Max(0.1f, p.LodBias);
                QualitySettings.maximumLODLevel = Mathf.Max(0, p.MaximumLODLevel);
                QualitySettings.shadowDistance = Mathf.Max(0f, p.ShadowDistance);
                QualitySettings.antiAliasing = (p.AntiAliasing == 2 || p.AntiAliasing == 4 || p.AntiAliasing == 8)
                    ? p.AntiAliasing : 0;
                applied += ownPacing ? 5 : 4;
                if (log) ModPackLog.Info("quality: fps=" + p.TargetFrameRate + " vsync=" + p.VSyncCount
                                        + " lodBias=" + p.LodBias + " shadows=" + p.ShadowDistance);
            }
            catch (Exception e)
            {
                ModPackLog.Warn("quality settings failed: " + e.Message);
            }
            var after = DisplaySettings.Read();
            if (!ownPacing) after.CopyPacing(_applied);
            _applied = after;
            _hasSnapshot = true;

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
            if (p == null || !p.UseLegacyTuning)
            {
                _resumeAfterGeneration = false;
                _pendingExplicitApply = false;
                if (Generations.Count != 0) Generating();
                if (_hasSnapshot || Disabled.Count > 0) Restore();
                else
                {
                    _pendingMaxFrames = -1;
                    if (_originalMaxFrames >= 0)
                    {
                        bool scanned;
                        string reason;
                        if (TryRestoreUnitDivider(false, out scanned, out reason))
                            ModPackLog.Info("unit update divider restored after all characters despawned");
                        else if (scanned)
                            ModPackLog.VerboseInfo("unit update divider restore deferred: " + reason);
                    }
                }
                return;
            }
            if (Generations.Count != 0 && Generating()) return;
            if (_resumeAfterGeneration) Replay(p);
            if (_pendingMaxFrames > 0)
            {
                bool scanned;
                string reason;
                int appliedDivider = _pendingMaxFrames;
                if (TryApplyPendingUnitDivider(false, out scanned, out reason))
                    ModPackLog.Info("deferred unit update divider applied: " + appliedDivider);
                else if (scanned)
                    ModPackLog.VerboseInfo("unit update divider still deferred: " + reason);
            }
            else if (p.CharacterUpdateDivider <= 0 && _originalMaxFrames >= 0)
                TryRestoreUnitDivider(false, out _, out _);
            if (!_hasSnapshot || !p.DisableHeavyPostProcessing || p.HeavyComponentRescanSeconds <= 0) return;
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
            if (divider <= 0)
            {
                _pendingMaxFrames = -1;
                return TryRestoreUnitDivider(true, out _, out _) ? 1 : 0;
            }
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
                if (current == clamped)
                {
                    _pendingMaxFrames = -1;
                    return 0;
                }
                string reason;
                if (!CanChangeUnitDivider(out reason))
                {
                    _pendingMaxFrames = clamped;
                    ModPackLog.Warn("unit update divider deferred: " + reason);
                    return 0;
                }
                _pendingMaxFrames = -1;
                bool recordOriginal = _originalMaxFrames < 0;
                field.SetValue(null, clamped);
                if (recordOriginal) _originalMaxFrames = current;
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
            _resumeAfterGeneration = false;
            _pendingExplicitApply = false;
            _pendingMaxFrames = -1;
            _pacingReleased = false;
            // Unwind the later override first; its 30 FPS baseline may itself be temporary.
            if (_hasSnapshot && NetFramePacing.Enabled) NetFramePacing.Disable();
            if (!_hasSnapshot && _originalMaxFrames < 0 && Disabled.Count == 0)
            {
                RetryDisplayCleanup();
                return 0;
            }
            int restored = 0;
            if (_hasSnapshot)
            {
                try
                {
                    restored += _original.RestoreOwned(_applied, !Generating());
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
            _hasSnapshot = false;
            RetryDisplayCleanup();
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

        private static bool TryApplyPendingUnitDivider(bool forceScan, out bool scanned, out string reason)
        {
            scanned = false;
            reason = null;
            int target = _pendingMaxFrames;
            if (target <= 0) return false;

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
                int current = (int)field.GetValue(null);
                if (current != target) field.SetValue(null, target);
                if (_originalMaxFrames < 0 && current != target) _originalMaxFrames = current;
                _pendingMaxFrames = -1;
                _lastDividerRestoreCheck = -1f;
                return true;
            }
            catch (Exception e)
            {
                reason = "divider apply failed (" + e.GetType().Name + ")";
                ModPackLog.Warn("deferred unit update divider failed: " + e.Message);
                return false;
            }
        }

        private struct DisplaySettings
        {
            internal int Rate;
            private int Sync, Lod, Aa;
            private float Bias, Shadows;

            internal static DisplaySettings Read()
            {
                return new DisplaySettings {
                    Rate = Application.targetFrameRate,
                    Sync = QualitySettings.vSyncCount, Bias = QualitySettings.lodBias,
                    Lod = QualitySettings.maximumLODLevel, Shadows = QualitySettings.shadowDistance,
                    Aa = QualitySettings.antiAliasing
                };
            }

            internal bool SamePacing(DisplaySettings other) => Rate == other.Rate && Sync == other.Sync;

            internal void CopyPacing(DisplaySettings other) { Rate = other.Rate; Sync = other.Sync; }

            internal void AcceptPacingChanges(DisplaySettings current, DisplaySettings applied)
            {
                if (current.Rate != applied.Rate) Rate = current.Rate;
                if (current.Sync != applied.Sync) Sync = current.Sync;
            }

            internal void AcceptSettings(DisplaySettings current)
            {
                CopyPacing(current);
                Aa = current.Aa;
            }

            internal void AcceptChanges(DisplaySettings current, DisplaySettings applied)
            {
                if (current.Bias != applied.Bias) Bias = current.Bias;
                if (current.Lod != applied.Lod) Lod = current.Lod;
                if (current.Shadows != applied.Shadows) Shadows = current.Shadows;
                if (current.Aa != applied.Aa) Aa = current.Aa;
            }

            internal int RestorePacing(DisplaySettings applied, DisplaySettings current)
            {
                int count = 0;
                if (current.Rate == applied.Rate && current.Rate != Rate) { Application.targetFrameRate = Rate; count++; }
                if (current.Sync == applied.Sync && current.Sync != Sync) { QualitySettings.vSyncCount = Sync; count++; }
                return count;
            }

            internal int RestoreOwned(DisplaySettings applied, bool pacing)
            {
                var current = Read();
                AcceptChanges(current, applied);
                int count = pacing ? RestorePacing(applied, current) : 0;
                if (current.Bias != Bias) { QualitySettings.lodBias = Bias; count++; }
                if (current.Lod != Lod) { QualitySettings.maximumLODLevel = Lod; count++; }
                if (current.Shadows != Shadows) { QualitySettings.shadowDistance = Shadows; count++; }
                if (current.Aa != Aa) { QualitySettings.antiAliasing = Aa; count++; }
                return count;
            }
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
