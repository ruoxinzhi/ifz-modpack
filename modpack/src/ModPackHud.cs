using System;
using System.Collections.Generic;

namespace IFZ.ModPack
{
    /// <summary>
    /// 为原生时钟提示和动作菜单保留摘要和可执行操作。显示开关只过滤文字。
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
        private static HudSection _display = new HudSection();

        public static string Text { get { return Combine(); } }
        internal static bool ShowStatus { get { return _display != null && _display.Enabled && _display.ShowModStatus; } }
        private static bool ShowSolarTerm { get { return _display != null && _display.Enabled && _display.ShowSolarTerm; } }
        internal static bool ClockEnabled { get { return ShowStatus || ShowSolarTerm; } }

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
            string term = ShowSolarTerm ? _line1 : "";
            if (!ShowStatus) return term;
            string[] display = { term, _line2, _damageLine, _moraleLine, _line3, _netLine };
            int[] priority = { 6, 1, 3, 5, 4, 2 };
            return Compose(display, priority, _maxLines);
        }

        internal static string[] ClockRows()
        {
            string term = ShowSolarTerm ? _line1 : "";
            if (!ShowStatus) return new[] { term };
            int split = _netLine.IndexOf('\n');
            string net = split < 0 ? _netLine : _netLine.Substring(0, split);
            string networkNotice = split < 0 ? "" : _netLine.Substring(split + 1);
            string alert = !string.IsNullOrEmpty(_damageLine) ? _damageLine
                : StatusHeld ? _line2 : !string.IsNullOrEmpty(networkNotice) ? networkNotice : "";
            string summary = !string.IsNullOrEmpty(net) ? net : _line2;
            if (summary == alert) summary = "";
            return new[] { summary, alert, term };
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
        /// <summary>显示偏好只过滤输出。游戏动作和模拟采样由各自的系统维护，直到离场。</summary>
        public static void Apply(HudSection section)
        {
            _display = section;
            _maxLines = section == null ? 5 : MaxLines(Math.Max(96f, section.Height), section.FontSize);
        }

        public static void RemoveAll()
        {
            _actions.Clear();
            _actions2.Clear();
            _line1 = _line2 = _line3 = _netLine = "";
            _damageLine = _moraleLine = "";
            _holdUntil = 0f;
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

}
