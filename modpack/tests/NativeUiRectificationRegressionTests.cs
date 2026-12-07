using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using IFZ.ModPack;

internal static class NativeUiRectificationRegressionTests
{
    private const BindingFlags Hidden = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
    private sealed class Extent { public float x, y; }
    private sealed class Rect { public float width, height; }
    private sealed class Transform
    {
        public Rect rect;
        public readonly Dictionary<Type, object> Parts = new Dictionary<Type, object>();
        public object GetComponent(Type type) { return Parts.TryGetValue(type, out object part) ? part : null; }
    }
    private sealed class Label
    {
        public float fontSize = 16;
        public Transform rectTransform;
        public int Calls;
        public string text { get; set; }
        public Extent GetPreferredValues(string value, float width, float height)
        {
            Calls++;
            return new Extent { x = UiText.StripTags(value).Sum(c => c > 0x2e80 ? fontSize : fontSize * .55f), y = fontSize * 1.4f };
        }
    }
    private sealed class Padding { public int left = 15, right = 15; }
    private sealed class ButtonRow
    {
        public bool enabled = true, childControlWidth = true;
        public Padding padding = new Padding();
        public float spacing = 5;
    }
    private sealed class Prefab { public Transform transform; public Label label; }
    private sealed class Window
    {
        public Transform buttonsContainer;
        public Prefab buttonPrefab;
        public Window()
        {
            buttonsContainer = new Transform { rect = new Rect { width = 400, height = 30 } };
            buttonsContainer.Parts[typeof(ButtonRow)] = new ButtonRow();
            buttonPrefab = new Prefab { transform = new Transform { rect = new Rect { width = 80, height = 30 } }, label = new Label() };
        }
    }
    private sealed class Popup
    {
        private readonly Window decisionPopupWindow = new Window();
        public string Body, CurrentContainerLabel;
        public bool Open;
        public int Shows, TextUpdates;
        public NativeDialogOverhaulRegressionTests.Button[] Buttons;
        public int QueueCount { get { return 0; } }
        public bool IsLockedOrHasActivePopup() { return Open; }
        public void Show(string text, NativeDialogOverhaulRegressionTests.Button[] buttons, string label)
        { Body = text; Buttons = buttons; CurrentContainerLabel = label; Open = true; Shows++; }
        public void ResetPopup() { Open = false; }
        public void UpdateCurrentPopupText(string text) { Body = text; TextUpdates++; }
        public bool Press(string label)
        {
            var button = Open ? Buttons.FirstOrDefault(item => item.Text == label) : null;
            if (button == null) return false;
            ResetPopup(); button.Click(); return true;
        }
    }

    internal sealed class Scope : IDisposable
    {
        private readonly Dictionary<FieldInfo, object> _fields = new Dictionary<FieldInfo, object>();
        private readonly Dictionary<IList, object[]> _lists = new Dictionary<IList, object[]>();
        private readonly Dictionary<IDictionary, DictionaryEntry[]> _maps = new Dictionary<IDictionary, DictionaryEntry[]>();
        public Scope(params Type[] types)
        {
            foreach (FieldInfo field in types.SelectMany(type => type.GetFields(Hidden)))
                if (!field.IsLiteral && !field.IsInitOnly) _fields[field] = field.GetValue(null);
                else if (field.IsInitOnly && field.GetValue(null) is IList list)
                { var entries = new object[list.Count]; list.CopyTo(entries, 0); _lists[list] = entries; }
                else if (field.IsInitOnly && field.GetValue(null) is IDictionary map)
                { var entries = new DictionaryEntry[map.Count]; map.CopyTo(entries, 0); _maps[map] = entries; }
        }
        public void Dispose()
        {
            foreach (var pair in _fields) pair.Key.SetValue(null, pair.Value);
            foreach (var pair in _lists)
            { pair.Key.Clear(); foreach (object entry in pair.Value) pair.Key.Add(entry); }
            foreach (var pair in _maps)
            { pair.Key.Clear(); foreach (DictionaryEntry entry in pair.Value) pair.Key.Add(entry.Key, entry.Value); }
        }
    }

    private static void Set(Type owner, string name, object value) { owner.GetField(name, Hidden).SetValue(null, value); }
    private static void Bind(Popup popup)
    {
        DecisionPanel.Reset();
        Set(typeof(DecisionPanel), "_popup", popup);
        Set(typeof(DecisionPanel), "_settingsType", typeof(NativeDialogOverhaulRegressionTests.Button));
        Set(typeof(DecisionPanel), "_popupShow", typeof(Popup).GetMethod("Show"));
        Set(typeof(DecisionPanel), "_settingsText", typeof(NativeDialogOverhaulRegressionTests.Button).GetMethod("SetText"));
        Set(typeof(DecisionPanel), "_settingsAction", typeof(NativeDialogOverhaulRegressionTests.Button).GetMethod("SetAction"));
        Set(typeof(DecisionPanel), "_bindFailures", 0);
    }

    public static void Run(Action<string, bool, string> check)
    {
        using (new Scope(typeof(DecisionPanel), typeof(ReflectionUtil)))
        {
            var types = (Dictionary<string, Type>)typeof(ReflectionUtil).GetField("Resolved", Hidden).GetValue(null);
            types["UnityEngine.UI.HorizontalLayoutGroup"] = typeof(ButtonRow);
            Set(typeof(ReflectionUtil), "_assemblyCount", AppDomain.CurrentDomain.GetAssemblies().Length);
            float oldTime = UnityEngine.Time.unscaledTime;
            try
            {
                Captions(check);
                LiveActions(check);
            }
            finally { DecisionPanel.Reset(); UnityEngine.Time.unscaledTime = oldTime; }
        }
    }

    private static void Captions(Action<string, bool, string> check)
    {
        foreach (int count in new[] { 2, 3, 4, 6 })
        {
            var popup = new Popup(); Bind(popup);
            string caption = count == 2 ? "确认加入房间" : count == 3 ? "接受贸易" : count == 4 ? "交还旧城" : "加入";
            int selected = -1;
            var actions = new List<KeyValuePair<string, Action>>();
            for (int i = 0; i < count - 1; i++)
            { int index = i; actions.Add(new KeyValuePair<string, Action>(caption + (i == 0 ? "" : i.ToString()), () => selected = index)); }
            bool shown = DecisionPanel.ShowActions("当前选项", "原生操作", actions, null);
            check("UI rectification: " + count + " controls use their final native slot before shortening",
                shown && popup.Buttons.Length == count && popup.Buttons[0].Text == caption && !popup.Body.Contains("1 · " + caption),
                string.Join(" / ", popup.Buttons.Select(button => button.Text)));
            popup.Press(caption);
            check("UI rectification: " + count + " controls retain their original command mapping", selected == 0, "first caption executes the first command once");
        }
        var longPopup = new Popup(); Bind(longPopup);
        var names = new[] { new string('名', 18) + "甲", new string('名', 18) + "乙" };
        int chosen = 0;
        DecisionPanel.ShowActions("选择玩家", "完整身份", new List<KeyValuePair<string, Action>> {
            new KeyValuePair<string, Action>(names[0], () => chosen = 1), new KeyValuePair<string, Action>(names[1], () => chosen = 2) }, null);
        check("UI rectification: truly clipped captions retain complete and distinct mappings",
            names.All(name => longPopup.Body.Contains(name)) && longPopup.Buttons.Select(button => button.Text).Distinct().Count() == 3,
            "full identities stay readable and numeric keys distinguish shared prefixes");
        longPopup.Press(longPopup.Buttons[1].Text);
        check("UI rectification: long captions resolve their exact choice", chosen == 2, "second full identity");
        var pages = new Popup(); Bind(pages); int ran = 0, closed = 0;
        DecisionPanel.ShowActions("分页操作", "分页", Enumerable.Range(1, 9).Select(i => new KeyValuePair<string, Action>("操作" + i, () => ran++)).ToList(), () => closed++);
        bool next = pages.Press("下一页");
        check("UI rectification: page navigation does not execute or close an action", next && ran == 0 && closed == 0, "navigation only changes the displayed page");

        var decisionPopup = new Popup(); Bind(decisionPopup);
        var decision = new Decision { Title = "请求确认", Body = "确认当前请求" };
        decision.Options.Add(new DecisionOption { Label = "确认加入房间", Resolve = () => ran++ });
        decision.Options.Add(new DecisionOption { Label = "暂不加入", Resolve = () => ran++ });
        DecisionPanel.Push(decision); DecisionPanel.Tick();
        check("UI rectification: short decisions also preserve the complete two-button action",
            decisionPopup.Buttons[0].Text == "确认加入房间" && !decisionPopup.Body.Contains("1 · 确认加入房间"), "gameplay decisions use the same final geometry");
    }

    private static void LiveActions(Action<string, bool, string> check)
    {
        MethodInfo show = typeof(DecisionPanel).GetMethod("ShowLiveActions");
        check("UI rectification: dynamic native detail views are available", show != null, "countdown, cancellation and expiry need a retained provider");
        if (show == null) return;
        var popup = new Popup(); Bind(popup);
        int seconds = 5, accepted = 0, returned = 0;
        Func<List<KeyValuePair<string, Action>>> actions = () => seconds > 0 ? new List<KeyValuePair<string, Action>> {
            new KeyValuePair<string, Action>("接受贸易", () => accepted++) } : new List<KeyValuePair<string, Action>>();
        bool opened = (bool)show.Invoke(null, new object[] { (Func<string>)(() => seconds > 0 ? "剩余答复时间 " + seconds + " 秒" : "提案已过期"), "贸易提案", actions, (Action)(() => returned++) });
        int shows = popup.Shows;
        UnityEngine.Time.unscaledTime += 1;
        DecisionPanel.Tick();
        check("UI rectification: unchanged live content does not rebuild the native popup", opened && popup.Shows == shows, "stable content retains focus and the current page");
        seconds = 4; UnityEngine.Time.unscaledTime += 1; DecisionPanel.Tick();
        check("UI rectification: a live native countdown updates text without replacing focused controls",
            popup.Body.Contains("4 秒") && popup.Shows == shows && popup.TextUpdates == 1, popup.Body);
        seconds = 0;
        popup.Press("接受贸易");
        check("UI rectification: an offer expiring between ticks rejects the stale accept action", accepted == 0 && popup.Open && popup.Body.Contains("过期"), "revalidate providers at the click boundary");
        check("UI rectification: an expired live view retains a return route", popup.Buttons.Length == 1 && popup.Press(popup.Buttons[0].Text) && returned == 1, "expiry must not strand the player");

        var paged = new Popup(); Bind(paged); int actionsRun = 0;
        seconds = 10;
        string records = string.Join("\n", Enumerable.Range(1, 24).Select(i => "完整记录" + i + "：保留当前阅读位置。"));
        show.Invoke(null, new object[] { (Func<string>)(() => records + "\n剩余" + seconds + "秒"), "动态分页",
            (Func<List<KeyValuePair<string, Action>>>)(() => Enumerable.Range(1, 7)
                .Select(i => new KeyValuePair<string, Action>("操作" + i, () => actionsRun++)).ToList()), (Action)(() => returned++) });
        bool navigated = paged.Press("下一页");
        string heading = paged.Body.Split('\n')[0];
        seconds--; UnityEngine.Time.unscaledTime += 1; DecisionPanel.Tick();
        check("UI rectification: live refresh retains the selected native page and never executes navigation",
            navigated && heading == paged.Body.Split('\n')[0] && actionsRun == 0,
            "a changing countdown cannot send the reader back to page one");
    }
}
