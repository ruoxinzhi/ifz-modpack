using System;
using System.IO;
using System.Collections.Generic;
using UnityEngine;

namespace IFZ.ModPack
{
    /// <summary>
    /// 曾经的常驻 uGUI HUD。2026-11-29 起按「全部用官方界面，不能自建」的约束重写：
    /// 这里不再创建任何 Canvas / Panel / Text / Image / Button，也不再加载 PNG。
    /// 保留下来的只有状态文字的生成与缓存——纯数据，供游戏官方控件读取：
    ///   · 决策 / 房间 / 配置 / 自检  -> DecisionPopup（游戏自己的弹窗）
    ///   · 士气与状态                -> 原版士气面板和时钟 Tooltip
    ///   · 一次性提示                -> DecisionPanel.ShowMessage（原生通知）
    /// SetAction / SetAction2 改为把动作登记到列表，由官方弹窗的动作菜单呈现。
    /// </summary>
    public static class ModPackHud
    {
        private static string _line1 = "";
        private static string _line2 = "";
        private static float _holdUntil;
        private static string _line3 = "";
        private static string _damageLine = "";
        private static string _moraleLine = "";
        private static string _netLine = "";
        private static int _maxLines = 5;
        private static int _fontSize = 15;
        private static bool _showSolarTerm = true;

        /// <summary>自建画布已经撤掉，永远没有 mod 自己的界面浮在游戏上面。</summary>
        public static bool Created { get { return false; } }
        public static string Text { get { return Combine(); } }

        public static void SetSolarTerm(string line) { _line1 = line ?? ""; }
        public static void SetStatus(string line) { _line2 = line ?? ""; _holdUntil = 0f; }

        /// <summary>同一条状态在一段时间内不被常规刷新覆盖。</summary>
        public static void SetStatus(string line, float holdSeconds)
        {
            _line2 = line ?? "";
            _holdUntil = holdSeconds > 0f ? UnityEngine.Time.unscaledTime + holdSeconds : 0f;
        }

        public static bool StatusHeld
        {
            get { return _holdUntil > 0f && UnityEngine.Time.unscaledTime < _holdUntil; }
        }
        public static void SetDecoyLine(string line) { _line3 = line ?? ""; }
        public static void SetDamageLine(string line) { _damageLine = line ?? ""; }
        public static void SetMoraleLine(string line) { _moraleLine = line ?? ""; }
        public static void SetNetLine(string line) { _netLine = line ?? ""; }

        public static string Combine()
        {
            // 面板能放几行由字号决定，不能写死。文字本身仍按优先级裁剪，
            // 因为官方悬浮面板的正文长度同样有限，最不重要的行先让路。
            string[] display = { _showSolarTerm ? _line1 : "", _line2, _damageLine, _moraleLine, _line3, _netLine };
            int[] priority = { 6, 1, 3, 5, 4, 2 };
            return Compose(display, priority, _maxLines);
        }

        internal static string[] ClockRows()
        {
            int split = _netLine.IndexOf('\n');
            string net = split < 0 ? _netLine : _netLine.Substring(0, split);
            string networkNotice = split < 0 ? "" : _netLine.Substring(split + 1);
            string alert = !string.IsNullOrEmpty(_damageLine) ? _damageLine
                : StatusHeld ? _line2 : !string.IsNullOrEmpty(networkNotice) ? networkNotice : "";
            string summary = !string.IsNullOrEmpty(net) ? net : _line2;
            if (summary == alert) summary = "";
            return new[] { summary, alert, _showSolarTerm ? _line1 : "" };
        }

        internal static int MaxLines(float height, int fontSize)
        {
            return UiText.MaxLines(height, fontSize);
        }

        /// <summary>按 display 顺序拼接，超过 max 行时丢弃 priority 最大（最不重要）的行。</summary>
        internal static string Compose(string[] display, int[] priority, int max)
        {
            int n = Math.Min(display.Length, priority.Length);
            var keep = new bool[n];
            int count = 0;
            for (int i = 0; i < n; i++)
            {
                keep[i] = !string.IsNullOrEmpty(display[i]);
                if (keep[i]) count++;
            }
            while (count > max)
            {
                int victim = -1, worst = int.MinValue;
                for (int i = 0; i < n; i++)
                {
                    if (!keep[i]) continue;
                    if (priority[i] > worst) { worst = priority[i]; victim = i; }
                }
                if (victim < 0) break;
                keep[victim] = false;
                count--;
            }
            var lines = new List<string>();
            for (int i = 0; i < n; i++)
                if (keep[i]) lines.Add(display[i]);
            return string.Join("\n", lines.ToArray());
        }

        public static string StatusLine(bool weather, bool logistics, float security, int budgetScale)
        {
            if (ContractBoard.Armed && ContractBoard.Active != null)
                return ContractBoard.StatusLine();
            string night = security > 0.66f ? "夜里安稳"
                          : (security > 0.33f ? "夜里有点动静" : "今夜难熬");
            string screen = budgetScale > 1 ? " · 画面略紧" : "";
            return "今日 | " + night + screen;
        }

        // ------------------------------------------------------------ 动作登记
        // 诱饵 / 维修 / 地雷原来挂在自建 HUD 的按钮上。现在把动作登记成
        // 「文字 + 回调」，由官方弹窗里的动作菜单统一呈现，不再造 uGUI Button。
        private sealed class ActionEntry
        {
            public string Key;
            public string Label;
            public Action Handler;
        }
        private static readonly List<ActionEntry> _actions = new List<ActionEntry>();
        private static readonly List<ActionEntry> _actions2 = new List<ActionEntry>();

        /// <summary>官方弹窗动作菜单读取的可见动作。返回副本，调用方改不到内部状态。</summary>
        public static List<KeyValuePair<string, Action>> AvailableActions()
        {
            var result = new List<KeyValuePair<string, Action>>();
            for (int i = 0; i < _actions.Count; i++)
                result.Add(new KeyValuePair<string, Action>(_actions[i].Label, _actions[i].Handler));
            for (int i = 0; i < _actions2.Count; i++)
                result.Add(new KeyValuePair<string, Action>(_actions2[i].Label, _actions2[i].Handler));
            return result;
        }

        public static void SetAction(string label, Action onClick)
        {
            if (string.IsNullOrEmpty(label) || onClick == null) { HideAction(); return; }
            SetSlot(_actions, label, label, onClick);
        }

        public static void HideAction() { _actions.Clear(); }

        public static void SetAction2(string label, Action onClick)
        {
            if (string.IsNullOrEmpty(label) || onClick == null) { HideAction2(); return; }
            SetSlot(_actions2, label, label, onClick);
        }

        public static void HideAction2() { _actions2.Clear(); }

        public static void SetAction2(string key, string label, Action onClick)
        {
            if (string.IsNullOrEmpty(key)) return;
            if (string.IsNullOrEmpty(label) || onClick == null) { HideAction2(key); return; }
            SetSlot(_actions2, key, label, onClick);
        }

        public static void HideAction2(string key)
        {
            if (string.IsNullOrEmpty(key)) return;
            for (int i = _actions2.Count - 1; i >= 0; i--)
                if (_actions2[i].Key == key) _actions2.RemoveAt(i);
        }

        private static void SetSlot(List<ActionEntry> slot, string key, string label, Action onClick)
        {
            for (int i = 0; i < slot.Count; i++)
            {
                if (slot[i].Key == key)
                {
                    slot[i].Label = label;
                    slot[i].Handler = onClick;
                    return;
                }
            }
            slot.Add(new ActionEntry { Key = key, Label = label, Handler = onClick });
        }

        // -------------------------------------------------------------- 生命周期
        /// <summary>只记录排版参数；不再创建画布。保留方法签名供装配层调用。</summary>
        public static void Apply(HudSection section)
        {
            RemoveView();
            _fontSize = section == null ? 15 : section.FontSize;
            _showSolarTerm = section == null || section.ShowSolarTerm;
            float h = section == null ? 96f : section.Height;
            if (h < 96f) h = 96f;
            _maxLines = MaxLines(h, _fontSize);
        }

        public static void Tick(float dt) { }

        public static void RemoveAll()
        {
            RemoveView();
            _line1 = _line2 = _line3 = _netLine = "";
            _damageLine = _moraleLine = "";
            _holdUntil = 0f;
        }

        internal static void RemoveView()
        {
            _actions.Clear();
            _actions2.Clear();
        }

        // ------------------------------------------- 兼容签名（不再加载 PNG）
        // 保留这两个入口，避免老调用方和离线断言编译失败；它们现在明确返回
        // 「没有图片」，因为官方控件不需要 mod 自己往屏幕上贴美术。
        public static object LoadSpriteFromPng(string path) { return null; }
        public static bool TryReplaceSprite(object target, string member, string pngPath) { return false; }

        public static string AssetPath(string fileName)
        {
            try
            {
                return Path.Combine(Application.dataPath, "..", "IFZ.ModPack", "assets", fileName);
            }
            catch (Exception) { return fileName; }
        }

        internal const float DecisionMinHeight = 170f;
        internal const float DecisionMaxHeight = 300f;
        private const float DecisionLineHeight = 20f;
        private const float DecisionTextWidth = 716f;
        private const float DecisionFontSize = 16f;

        /// <summary>一段文字在官方面板里占用的行数。纯函数，离线可断言。</summary>
        internal static float DecisionHeight(string text)
        {
            if (string.IsNullOrEmpty(text)) return DecisionMinHeight;
            string[] rows = UiText.StripTags(text).Replace("\r", "").Split('\n');
            float perLine = DecisionTextWidth / DecisionFontSize;
            int lines = 0;
            for (int i = 0; i < rows.Length; i++)
            {
                int need = (int)Math.Ceiling(UiText.WidthEm(rows[i]) / perLine);
                lines += need < 1 ? 1 : need;
            }
            float want = 28f + lines * DecisionLineHeight;
            if (want < DecisionMinHeight) return DecisionMinHeight;
            return want > DecisionMaxHeight ? DecisionMaxHeight : want;
        }
    }

    /// <summary>弹窗动效的数学。保留纯计算，官方控件自带表现，这里只作兼容契约。</summary>
    public static class HudMotion
    {
        public const float EnterSeconds = 0.24f;
        public const float ExitSeconds = 0.18f;
        public const float SlidePixels = 26f;
        public const float ScaleFrom = 0.96f;

        public static float Clamp01(float v)
        {
            if (v < 0f) return 0f;
            return v > 1f ? 1f : v;
        }

        public static float EaseOutExpo(float t)
        {
            t = Clamp01(t);
            if (t >= 1f) return 1f;
            return 1f - (float)Math.Pow(2, -10 * t);
        }

        public static float Slide(float t) { return -SlidePixels * (1f - EaseOutExpo(t)); }
        public static float Scale(float t) { return ScaleFrom + (1f - ScaleFrom) * EaseOutExpo(t); }
        public static float Alpha(float t) { return Clamp01(t); }
    }
}
