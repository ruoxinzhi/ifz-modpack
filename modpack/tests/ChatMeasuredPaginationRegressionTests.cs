using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using IFZ.ModPack;
using UnityEngine;
using static UiArtAuditRegressionTests;

internal static class ChatMeasuredPaginationRegressionTests
{
    private const BindingFlags Hidden = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
    private static object Get(string name) { return typeof(NetMenus).GetField(name, Hidden).GetValue(null); }
    private static void Set(string name, object value) { typeof(NetMenus).GetField(name, Hidden).SetValue(null, value); }
    private static void Call(string name, params object[] args)
    { typeof(NetMenus).GetMethods(Hidden).Single(m => m.Name == name && m.GetParameters().Length == args.Length).Invoke(null, args); }

    // TMP wraps whole Latin words and uses the native font's line height. The old
    // width-only page estimate does neither, so the real renderer boundary is needed.
    internal sealed class MeasuredLabel : Part
    {
        public string text { get; set; } = "";
        public object font { get; set; }
        public object color { get; set; } = new Tint { r = 1, g = 1, b = 1 };
        public float fontSize { get; set; } = 36f;
        public bool richText { get; set; } = true;
        public bool raycastTarget { get; set; } = true;
        public Align alignment { get; set; } = Align.TopLeft;
        public Overflow overflowMode { get; set; }
        public UiRect rectTransform { get { return gameObject?.transform as UiRect; } }

        private static bool Word(string element)
        { return element[0] < 128 && char.IsLetterOrDigit(element[0]); }

        public Vector2 GetPreferredValues(string value, float width, float height)
        {
            var elements = new List<string>();
            TextElementEnumerator scan = StringInfo.GetTextElementEnumerator(value ?? "");
            while (scan.MoveNext()) elements.Add(scan.GetTextElement());
            float used = 0f, widest = 0f; int rows = 1;
            for (int i = 0; i < elements.Count; i++)
            {
                string element = elements[i];
                if (element == "\n") { widest = Math.Max(widest, used); used = 0f; rows++; continue; }
                if (Word(element))
                {
                    int end = i + 1;
                    while (end < elements.Count && Word(elements[end])) end++;
                    float wordWidth = (end - i) * .55f * fontSize;
                    if (used > 0f && wordWidth <= width && used + wordWidth > width)
                    { widest = Math.Max(widest, used); used = 0f; rows++; }
                    for (; i < end; i++) Advance(.55f * fontSize, width, ref used, ref widest, ref rows);
                    i--;
                }
                else Advance((element[0] < 128 ? .55f : 1f) * fontSize, width, ref used, ref widest, ref rows);
            }
            return new Vector2(Math.Max(widest, used), rows * fontSize * 1.4f);
        }

        private static void Advance(float amount, float width, ref float used, ref float widest, ref int rows)
        {
            if (used > 0f && used + amount > width)
            { widest = Math.Max(widest, used); used = 0f; rows++; }
            used += amount;
        }
    }

    internal static void Run(Action<string, bool, string> check)
    {
        var saved = typeof(NetMenus).GetFields(Hidden).Where(f => !f.IsLiteral && !f.IsInitOnly)
            .ToDictionary(f => f, f => f.GetValue(null));
        UiGo[] oldObjects = UiGo.All.ToArray();
        try
        {
            typeof(UiArtAuditRegressionTests).GetMethod("Bind", Hidden).Invoke(null, new object[] { typeof(NetMenus) });
            Set("_textType", typeof(MeasuredLabel)); Set("_inputType", null);
            string word = new string('w', 54);
            var messages = Enumerable.Range(0, 8).Select(i => "玩家：M" + i + " " + word + " " + word + " " + word).ToList();
            Build(messages, 1f);
            bool fits; List<string> pages = ReadPages(out fits);
            pages.Reverse();
            string[] shown = string.Join("\n", pages).Split('\n');
            check("Chat measured pagination: every complete word-wrapped message is reachable exactly once",
                shown.SequenceEqual(messages), "expected=8 shown=" + shown.Length + " pages=" + pages.Count);
            check("Chat measured pagination: every displayed page fits the actual font measurement",
                fits && pages.All(p => !p.Contains(UiText.Ellipsis)), "no page may rely on whole-page truncation");

            string unit = "界e\u0301\U0001F642";
            string longMessage = "玩家：" + new string('界', 160) + string.Concat(Enumerable.Repeat(unit, 4));
            Build(new List<string> { longMessage }, .5f);
            pages = ReadPages(out fits); pages.Reverse();
            int[] boundaries = StringInfo.ParseCombiningCharacters(longMessage);
            int offset = 0; bool intact = true;
            foreach (string page in pages)
            { offset += page.Length; intact &= offset == longMessage.Length || Array.IndexOf(boundaries, offset) >= 0; }
            check("Chat measured pagination: a legal oversized Unicode message survives all compact pages",
                pages.Count > 1 && string.Concat(pages) == longMessage && fits && intact,
                "pages=" + pages.Count + " characters=" + string.Concat(pages).Length + "/" + longMessage.Length);

            // Use a unique body so a retained fragment cannot match a different
            // repeated word in the same message after repagination.
            string unique = "玩家：" + string.Concat(Enumerable.Range(0, 180).Select(i => ((char)(0x4e00 + i)).ToString()));
            var history = new List<string> { "更早的消息", unique, "最新消息" };
            Build(history, .35f); Call("StepChatPage", 1);
            string reading = ((MeasuredLabel)Get("_chatHistoryLabel")).text;
            string fragment = reading.Split('\n')[0];
            int anchorOffset = unique.IndexOf(fragment, StringComparison.Ordinal);
            string anchor = fragment.Length == 0 ? "" : StringInfo.GetNextTextElement(fragment);
            history.RemoveAt(0); history.Add("后来消息"); Call("RefreshChat");
            check("Chat measured pagination: incoming history changes do not replace a reading fragment",
                ((MeasuredLabel)Get("_chatHistoryLabel")).text == reading, "the reading snapshot remains frozen");
            ((MeasuredLabel)Get("_chatHistoryLabel")).fontSize = 52f; Call("RefreshChat");
            bool smaller = anchorOffset > 0 && ((MeasuredLabel)Get("_chatHistoryLabel")).text.Contains(anchor);
            ((MeasuredLabel)Get("_chatHistoryLabel")).fontSize = 20f; Call("RefreshChat");
            check("Chat measured pagination: resizing retains the exact fragment anchor within a long message",
                smaller && ((MeasuredLabel)Get("_chatHistoryLabel")).text.Contains(anchor),
                "anchor offset=" + anchorOffset + " within the same message");
            for (int i = 0; i < 50; i++) Call("StepChatPage", -1);
            check("Chat measured pagination: returning to newest resumes the live history",
                ((MeasuredLabel)Get("_chatHistoryLabel")).text.Contains("后来消息") && Get("_chatReadingSnapshot") == null,
                "explicit navigation exits the frozen snapshot");
        }
        finally
        {
            foreach (var pair in saved) pair.Key.SetValue(null, pair.Value);
            UiGo.All.Clear(); UiGo.All.AddRange(oldObjects);
        }
    }

    private static void Build(List<string> messages, float scale)
    {
        NetMenus.ChatHistory = () => messages; NetMenus.ClearChatDraft();
        Set("_panelTextScale", scale); UiGo.All.Clear();
        Call("BuildChat", new UiGo("measured chat", new[] { typeof(UiRect) }));
    }

    private static List<string> ReadPages(out bool fits)
    {
        var pages = new List<string>(); fits = true;
        int count = (int)Get("_chatPageCount");
        for (int i = 0; i < count; i++)
        {
            var label = (MeasuredLabel)Get("_chatHistoryLabel");
            pages.Add(label.text);
            Vector2 wanted = label.GetPreferredValues(label.text, 740f, float.PositiveInfinity);
            fits &= wanted.x <= 741f && wanted.y <= 268f;
            if (i + 1 < count) Call("StepChatPage", 1);
        }
        return pages;
    }
}
