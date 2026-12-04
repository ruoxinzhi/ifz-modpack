using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace IFZ.ModPack
{
    /// <summary>
    /// Host-authoritative room chat. The transport carries only a line; this layer
    /// supplies identity, filtering, rate limiting and a bounded history so a guest
    /// cannot impersonate another seat or grow every client's UI without a limit.
    /// </summary>
    public static class NetChat
    {
        public const int MaxHistory = 40;
        public const int MaxTextLength = 180;
        private const int MaxLineLength = MaxTextLength + 65;
        public const float MinIntervalSeconds = 0.75f;

        private static readonly List<string> Lines = new List<string>();
        private static readonly Dictionary<string, float> LastSend =
            new Dictionary<string, float>(StringComparer.Ordinal);

        public static IReadOnlyList<string> History { get { return Lines.AsReadOnly(); } }

        public static string FormatLine(string owner, string text)
        { return NetPeerRegistry.NameOf(owner) + "：" + Clean(text); }

        public static void Reset()
        {
            Lines.Clear();
            LastSend.Clear();
        }

        /// <summary>Validate and format one host-accepted line.</summary>
        public static bool TryAccept(string owner, string name, string text, float now,
                                     out string line, out string reason)
        {
            line = null;
            reason = null;
            if (string.IsNullOrEmpty(owner) || NetPeerRegistry.Of(owner) == null)
            {
                reason = "玩家不在房间";
                return false;
            }
            string clean = Clean(text);
            if (clean.Length == 0)
            {
                reason = "消息不能为空";
                return false;
            }
            float previous;
            if (LastSend.TryGetValue(owner, out previous)
                && now - previous < MinIntervalSeconds)
            {
                reason = "发送太快";
                return false;
            }
            LastSend[owner] = now;
            string display = NetPeerRegistry.NameOf(owner);
            if (string.IsNullOrEmpty(display)) display = Clean(name);
            if (display.Length == 0) display = "玩家";
            line = display + "：" + clean;
            Receive(line);
            return true;
        }

        /// <summary>Add a host-approved line to the bounded room history.</summary>
        public static void Receive(string line)
        {
            string clean = Clean(line, MaxLineLength);
            if (clean.Length == 0) return;
            Lines.Add(clean);
            if (Lines.Count > MaxHistory) Lines.RemoveAt(0);
        }

        private static string Clean(string value, int limit = MaxTextLength)
        {
            if (string.IsNullOrEmpty(value)) return "";
            StringBuilder b = new StringBuilder(Math.Min(value.Length, limit));
            TextElementEnumerator elements = StringInfo.GetTextElementEnumerator(value);
            while (elements.MoveNext())
            {
                string element = elements.GetTextElement();
                char c = element[0];
                if (b.Length + element.Length > limit) break;
                if (char.IsControl(c))
                {
                    if (c == '\n' || c == '\r' || c == '\t') element = " ";
                    else continue;
                }
                if (c == '<') element = "＜";
                else if (c == '>') element = "＞";
                b.Append(element);
            }
            return b.ToString().Trim();
        }
    }
}
