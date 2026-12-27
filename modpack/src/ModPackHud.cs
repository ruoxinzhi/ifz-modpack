using System;
using System.Collections.Generic;

namespace IFZ.ModPack
{
    /// <summary>
    /// 为原生时钟提示保留状态摘要。显示开关只过滤文字。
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
                : !string.IsNullOrEmpty(_line3) ? _line3 : StatusHeld ? _line2
                : !string.IsNullOrEmpty(networkNotice) ? networkNotice : "";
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

        public static string StatusLine(float security)
        {
            return StatusLine(security, true);
        }

        internal static string StatusLine(float security, bool securityAvailable)
        {
            if (ContractBoard.Armed && ContractBoard.Active != null)
                return ContractBoard.StatusLine();
            return securityAvailable && !float.IsNaN(security) && !float.IsInfinity(security)
                ? "安防 " + security.ToString("P0", System.Globalization.CultureInfo.InvariantCulture)
                : "";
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
            RecoveryTaskRegistry.Clear();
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
