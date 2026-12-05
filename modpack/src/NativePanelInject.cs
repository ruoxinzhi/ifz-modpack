using System;
using System.Reflection;
using System.Runtime.CompilerServices;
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

        internal const string Sentinel = "\n\n<b>模组状态</b>\n";

        /// <summary>Tooltip 正文的估算宽度与字号（按 UiText 同一个 em 模型）。</summary>
        internal const float TooltipWidth = 430f;
        internal const int TooltipFontSize = 14;
        internal const int MaxTooltipLines = 6;

        private static readonly Harmony Harmony = new Harmony(HarmonyId);
        private static readonly object ClockMarker = new object();
        private static ConditionalWeakTable<object, object> _clockTriggers = new ConditionalWeakTable<object, object>();
        private static FieldInfo _fTriggers;
        private static FieldInfo _fUiElementId;
        private static bool _bound;

        private sealed class TooltipMutation
        {
            internal FieldInfo Field;
            internal string Original;
        }

        public static bool Injected { get { return _bound; } }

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
                _fUiElementId = triggerType.GetField("_uiElementID", native);
                MethodInfo show = triggerType.GetMethod("ShowWithDelay", native, null, Type.EmptyTypes, null);
                if (show == null || _fUiElementId == null || _fUiElementId.FieldType != typeof(string))
                {
                    ModPackLog.VerboseInfo("native panel skipped: TooltipTriggerUI presentation surface changed");
                    return 0;
                }

                Type self = typeof(NativePanelInject);
                const BindingFlags patches = BindingFlags.NonPublic | BindingFlags.Static;
                var track = new HarmonyMethod(self.GetMethod(nameof(RefreshPostfix), BindingFlags.Public | BindingFlags.Static));
                Harmony.Patch(setDayTooltip, null, track);
                Harmony.Patch(updateClock, null, track);
                Harmony.Patch(show, new HarmonyMethod(self.GetMethod(nameof(TooltipShowPrefix), patches)), null, null,
                    new HarmonyMethod(self.GetMethod(nameof(TooltipShowFinalizer), patches)));
                _bound = true;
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
            _fUiElementId = null;
            _bound = false;
            _clockTriggers = new ConditionalWeakTable<object, object>();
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
                if (triggers == null) return;
                foreach (object trigger in triggers)
                {
                    if (trigger != null) _clockTriggers.GetValue(trigger, _ => ClockMarker);
                }
            }
            catch (Exception e)
            {
                ModPackLog.VerboseInfo("clock tooltip ownership failed: " + e.Message);
            }
        }

        private static void TooltipShowPrefix(object __instance, out TooltipMutation __state)
        {
            __state = null;
            if (!_bound || __instance == null || !_clockTriggers.TryGetValue(__instance, out _)) return;
            try
            {
                string addon = BuildAddon();
                if (addon.Length == 0) return;
                FieldInfo field = _fUiElementId;
                string original = field.GetValue(__instance) as string;
                string native = Strip(original);
                var mutation = new TooltipMutation { Field = field, Original = original };
                field.SetValue(__instance, native.Length == 0 ? "<b>模组状态</b>\n" + addon : native + Sentinel + addon);
                __state = mutation;
            }
            catch (Exception e)
            {
                ModPackLog.VerboseInfo("clock tooltip append failed: " + e.Message);
            }
        }

        private static Exception TooltipShowFinalizer(object __instance, TooltipMutation __state, Exception __exception)
        {
            // TooltipManager.Show copies the native text before returning. Hide is keyed by invoker, not by text.
            if (__state != null)
            {
                try { __state.Field.SetValue(__instance, __state.Original); }
                catch (Exception e) { ModPackLog.VerboseInfo("clock tooltip restore failed: " + e.Message); }
            }
            return __exception;
        }

        internal static string Strip(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            int at = text.IndexOf(Sentinel, StringComparison.Ordinal);
            return at < 0 ? text : text.Substring(0, at);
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
