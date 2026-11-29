using System;
using System.Reflection;
using HarmonyLib;

namespace IFZ.ModPack
{
    /// <summary>
    /// 把 mod 状态写进游戏自己的时钟 Tooltip，而不是往屏幕上再贴一行自建 TMP。
    ///
    /// 2026-11-29 的硬约束是「所有 UI 用官方界面，不许自建」。旧实现在时钟容器里
    /// 造控件并手工设矩形：既是自建控件，260px 的行又被 37em 的文字撑爆，压住时钟。
    /// 现在只做两件事：
    ///   1. postfix 官方 ClockUI.SetDayTooltip / UpdateClockText；
    ///   2. 通过官方 TooltipTriggerUI.SetId 把状态文本追加到它自己的内容里。
    /// 没有自建画布或控件，也没有手写的坐标和字体。
    ///
    /// 玩家把鼠标移到时钟上就能看到状态；这和士气走 MoodCanvas.OnPointerEnter
    /// 追加文本是同一条官方路径。文字按 UiText 的行预算裁剪，绝不挤爆原生面板。
    /// </summary>
    public static class NativePanelInject
    {
        private const string HarmonyId = "ifz.modpack.nativepanel";

        /// <summary>时钟 Tooltip 里我们那一段的分隔标记，用于刷新时先剥掉旧内容。</summary>
        internal const string Sentinel = "\n── Mod ──\n";

        /// <summary>Tooltip 正文的估算宽度与字号（按 UiText 同一个 em 模型）。</summary>
        internal const float TooltipWidth = 430f;
        internal const int TooltipFontSize = 14;
        internal const int MaxTooltipLines = 6;

        private static readonly Harmony Harmony = new Harmony(HarmonyId);
        private static Type _clockType;
        private static FieldInfo _fTriggers;
        private static MethodInfo _mSetDayTooltip, _mUpdateClockText, _mSetId;
        private static FieldInfo _fUiElementId;
        private static bool _bound;
        private static string _pending = "";

        /// <summary>官方时钟 Tooltip 已绑定且可写。离线宿主里永远为 false。</summary>
        public static bool Injected { get { return _bound; } }

        public static int Apply()
        {
            if (_bound) return 1;
            try
            {
                // 反编译目录带 Ifz 前缀，实际类型在全局命名空间；两个名字都试一次。
                _clockType = ReflectionUtil.FindType("ClockUI")
                             ?? ReflectionUtil.FindType("Ifz.ClockUI");
                if (_clockType == null)
                {
                    ModPackLog.VerboseInfo("native panel skipped: ClockUI missing");
                    return 0;
                }
                _fTriggers = _clockType.GetField("tooltipTriggerUI",
                    BindingFlags.NonPublic | BindingFlags.Instance);
                _mSetDayTooltip = _clockType.GetMethod("SetDayTooltip",
                    BindingFlags.NonPublic | BindingFlags.Instance,
                    null, new[] { typeof(int) }, null);
                _mUpdateClockText = _clockType.GetMethod("UpdateClockText",
                    BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
                if (_fTriggers == null || _mSetDayTooltip == null || _mUpdateClockText == null)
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
                _mSetId = triggerType.GetMethod("SetId",
                    BindingFlags.NonPublic | BindingFlags.Instance,
                    null, new[] { typeof(string) }, null);
                _fUiElementId = triggerType.GetField("_uiElementID",
                    BindingFlags.NonPublic | BindingFlags.Instance);
                if (_mSetId == null || _fUiElementId == null)
                {
                    ModPackLog.VerboseInfo("native panel skipped: SetId surface changed");
                    return 0;
                }

                MethodInfo refresh = typeof(NativePanelInject).GetMethod("RefreshPostfix",
                    BindingFlags.Public | BindingFlags.Static);
                Harmony.Patch(_mSetDayTooltip, null, new HarmonyMethod(refresh));
                Harmony.Patch(_mUpdateClockText, null, new HarmonyMethod(refresh));
                _bound = true;
                ModPackLog.Info("native panel armed | mod status appended to the clock tooltip");
                return 1;
            }
            catch (Exception e)
            {
                ModPackLog.Warn("native panel patch failed: " + e.Message);
                return 0;
            }
        }

        public static void RemoveAll()
        {
            try { Harmony.UnpatchAll(HarmonyId); }
            catch (Exception) { }
            _clockType = null;
            _fTriggers = null;
            _mSetDayTooltip = null;
            _mUpdateClockText = null;
            _mSetId = null;
            _fUiElementId = null;
            _bound = false;
            _pending = "";
        }

        /// <summary>
        /// 更新待显示的状态。仍写 ModPackHud 的缓存，由 Combine() 统一取出，
        /// 不再同时维护「自建行」和「数据层」两份文本。
        /// </summary>
        public static void SetLine(string line)
        {
            _pending = line ?? "";
            ModPackHud.SetNetLine(_pending);
        }

        /// <summary>官方方法执行后，把 mod 状态接在它自己生成的 Tooltip 正文后面。</summary>
        public static void RefreshPostfix(object __instance)
        {
            if (!_bound || __instance == null) return;
            try
            {
                Array triggers = _fTriggers.GetValue(__instance) as Array;
                if (triggers == null || triggers.Length == 0) return;
                object first = triggers.GetValue(0);
                if (first == null) return;
                string baseText = _fUiElementId.GetValue(first) as string ?? "";
                string original = Strip(baseText);
                string addon = BuildAddon();
                string next = addon.Length == 0 ? original : original + Sentinel + addon;
                if (next == baseText) return;
                for (int i = 0; i < triggers.Length; i++)
                {
                    object trigger = triggers.GetValue(i);
                    if (trigger != null) _mSetId.Invoke(trigger, new object[] { next });
                }
            }
            catch (Exception e)
            {
                ModPackLog.VerboseInfo("clock tooltip append failed: " + e.Message);
            }
        }

        /// <summary>把上一次追加的段落剥掉，避免刷新时越接越长。</summary>
        internal static string Strip(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            int at = text.IndexOf(Sentinel, StringComparison.Ordinal);
            return at < 0 ? text : text.Substring(0, at);
        }

        /// <summary>按官方 Tooltip 的行预算裁剪，超出部分用省略号收口。</summary>
        internal static string BuildAddon()
        {
            string body = ModPackHud.Combine();
            if (string.IsNullOrEmpty(body)) return "";
            return UiText.Cap(body, MaxTooltipLines, TooltipFontSize, TooltipWidth);
        }
    }
}
