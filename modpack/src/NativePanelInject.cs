using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using HarmonyLib;

namespace IFZ.ModPack
{
    /// <summary>
    /// 在游戏自己的时钟 Tooltip 打开时追加模组状态。日期、定位和布局仍由原版管理。
    /// </summary>
    public static class NativePanelInject
    {
        private const string HarmonyId = "ifz.modpack.nativepanel";

        private const string Heading = "<b>模组状态</b>\n";

        /// <summary>Tooltip 正文的估算宽度与字号（按 UiText 同一个 em 模型）。</summary>
        internal const float TooltipWidth = 430f;
        internal const int TooltipFontSize = 14;
        internal const int MaxTooltipLines = 3;

        private static readonly Harmony Harmony = new Harmony(HarmonyId);
        private static readonly Dictionary<int, object> ClockTriggers = new Dictionary<int, object>();
        private static object _clock;
        private static Array _triggerArray;
        private static FieldInfo _fTriggers;
        private static FieldInfo _fTooltipId;
        private static bool _bound;

        public static bool Injected
        {
            get { return _bound && ModPackHud.ShowStatus && ClockTriggers.Count > 0 && GameBridge.Alive(_clock); }
        }

        public static int Apply()
        {
            if (_bound) return 1;
            try
            {
                Type clockType = ReflectionUtil.FindType("ClockUI") ?? ReflectionUtil.FindType("Ifz.ClockUI");
                if (clockType == null)
                {
                    ModPackLog.VerboseInfo("native panel skipped: ClockUI missing");
                    return 0;
                }
                const BindingFlags native = BindingFlags.NonPublic | BindingFlags.Instance;
                _fTriggers = clockType.GetField("tooltipTriggerUI", native);
                MethodInfo setDayTooltip = clockType.GetMethod("SetDayTooltip", native, null, new[] { typeof(int) }, null);
                MethodInfo updateClock = clockType.GetMethod("UpdateClockText", native, null, Type.EmptyTypes, null);
                if (_fTriggers == null || setDayTooltip == null || updateClock == null)
                {
                    ModPackLog.VerboseInfo("native panel skipped: clock tooltip surface changed");
                    return 0;
                }

                Type triggerType = _fTriggers.FieldType.IsArray
                    ? _fTriggers.FieldType.GetElementType() : null;
                if (triggerType == null)
                {
                    ModPackLog.VerboseInfo("native panel skipped: tooltip trigger array missing");
                    return 0;
                }
                _fTooltipId = triggerType.GetField("tooltipId", native);
                Type manager = ReflectionUtil.FindType("UI.Tooltips.TooltipManager");
                Type anchor = ReflectionUtil.FindType("UI.Tooltips.EToolTipCursorAnchor");
                MethodInfo show = manager == null || anchor == null ? null : manager.GetMethod("Show", native,
                    null, new[] { typeof(string), typeof(string), anchor, typeof(int) }, null);
                if (show == null || _fTooltipId == null || _fTooltipId.FieldType != typeof(string))
                {
                    ModPackLog.VerboseInfo("native panel skipped: TooltipManager presentation surface changed");
                    return 0;
                }

                Type self = typeof(NativePanelInject);
                const BindingFlags patches = BindingFlags.NonPublic | BindingFlags.Static;
                var track = new HarmonyMethod(self.GetMethod(nameof(RefreshPostfix), BindingFlags.Public | BindingFlags.Static));
                Harmony.Patch(setDayTooltip, null, track);
                Harmony.Patch(updateClock, null, track);
                MethodInfo destroy = clockType.GetMethod("OnDestroy", native, null, Type.EmptyTypes, null);
                if (destroy != null) Harmony.Patch(destroy, new HarmonyMethod(self.GetMethod(nameof(ClockDestroyed), patches)), null);
                Harmony.Patch(show, new HarmonyMethod(self.GetMethod(nameof(TooltipShowPrefix), patches)), null);
                _bound = true;
                // Reload can occur after Init while paused, when UpdateClockText won't run again.
                RefreshPostfix(NativeMount.FindLive(clockType.FullName));
                ModPackLog.Info("native panel armed | mod status appended to the clock tooltip");
                return 1;
            }
            catch (Exception e)
            {
                RemoveAll();
                ModPackLog.Warn("native panel patch failed: " + e.Message);
                return 0;
            }
        }

        public static void RemoveAll()
        {
            try { Harmony.UnpatchAll(HarmonyId); }
            catch (Exception) { }
            _fTriggers = null;
            _fTooltipId = null;
            _bound = false;
            ForgetClock();
        }

        private static void ClockDestroyed(object __instance)
        {
            if (ReferenceEquals(_clock, __instance)) ForgetClock();
        }

        internal static void ForgetClock()
        {
            _clock = null;
            _triggerArray = null;
            ClockTriggers.Clear();
        }

        public static void SetLine(string line)
        {
            ModPackHud.SetNetLine(line);
        }

        public static void RefreshPostfix(object __instance)
        {
            if (!_bound || __instance == null) return;
            try
            {
                Array triggers = _fTriggers.GetValue(__instance) as Array;
                if (ReferenceEquals(_clock, __instance) && ReferenceEquals(_triggerArray, triggers)) return;
                ForgetClock();
                if (triggers == null) return;
                foreach (object trigger in triggers)
                {
                    if (!GameBridge.Alive(trigger)) continue;
                    object owner = GameBridge.Member(trigger, "gameObject");
                    if (!GameBridge.Alive(owner)) continue;
                    object id = GameBridge.Method(owner.GetType(), "GetInstanceID", 0)?.Invoke(owner, null);
                    if (id is int && (int)id != 0) ClockTriggers[(int)id] = trigger;
                }
                _clock = __instance;
                _triggerArray = triggers;
            }
            catch (Exception e)
            {
                ForgetClock();
                ModPackLog.VerboseInfo("clock tooltip ownership failed: " + e.Message);
            }
        }

        // TooltipManager.Show(type, text, anchor, invokerId) receives the trigger's text by value.
        // Modify this invocation only. The game and other extensions can reassign the trigger at any time.
        private static void TooltipShowPrefix(string __0, ref string __1, int __3)
        {
            if (!_bound || !ModPackHud.ClockEnabled || !ClockTriggers.TryGetValue(__3, out object trigger)) return;
            try
            {
                if (!GameBridge.Alive(_clock) || !GameBridge.Alive(trigger) || !ModPackRunner.GameStarted()
                    || !string.Equals(__0, (string)_fTooltipId.GetValue(trigger), StringComparison.Ordinal)) return;
                string addon = BuildAddon();
                if (addon.Length == 0) return;
                __1 = (string.IsNullOrEmpty(__1) ? "" : __1 + "\n\n") + Heading + addon;
            }
            catch (Exception e)
            {
                ModPackLog.VerboseInfo("clock tooltip append failed: " + e.Message);
            }
        }

        internal static string BuildAddon()
        {
            var text = new StringBuilder();
            int lines = 0;
            foreach (string status in ModPackHud.ClockRows())
            {
                if (string.IsNullOrWhiteSpace(status)) continue;
                string row = status.Replace('\r', ' ').Replace('\n', ' ').Replace('<', '＜').Replace('>', '＞').Trim();
                if (row.Length == 0) continue;
                if (lines > 0) text.Append('\n');
                text.Append(UiText.Clip(row, TooltipWidth / TooltipFontSize - 1f));
                if (++lines >= MaxTooltipLines) break;
            }
            return text.ToString();
        }
    }
}
