using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using IFZ.ModPack;

internal static class NativePopupLayoutRegressionTests
{
    private const BindingFlags Hidden = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private sealed class Extent { public float x, y; }
    private sealed class Rect { public float width, height; }
    private sealed class Transform
    {
        public Rect rect;
        public Transform parent;
        public readonly Dictionary<Type, object> Components = new Dictionary<Type, object>();
        public object GetComponent(Type type) { object component; return Components.TryGetValue(type, out component) ? component : null; }
    }
    private sealed class Padding { public int top = 20, bottom = 20; }
    private sealed class LayoutGroup
    {
        public bool enabled = true, childControlHeight = true;
        public Padding padding = new Padding(); public float spacing = 8;
    }
    private enum FitMode { Unconstrained, MinSize, PreferredSize }
    private sealed class Fitter { public bool enabled = true; public FitMode verticalFit = FitMode.PreferredSize; }
    private sealed class Canvas { public Transform transform; public float scaleFactor = 1; }
    private sealed class Mask { public bool enabled = true; }
    private sealed class NativeLabel
    {
        public float fontSize;
        public Transform rectTransform;
        public int Calls;
        public float LastWidth;
        public Extent GetPreferredValues(string text, float width, float height)
        {
            Calls++; LastWidth = width;
            float used = 0f, widest = 0f; int rows = 1;
            var elements = StringInfo.GetTextElementEnumerator(UiText.StripTags(text).Replace("\r\n", "\n").Replace('\r', '\n'));
            while (elements.MoveNext())
            {
                string element = elements.GetTextElement();
                if (element == "\n") { widest = Math.Max(widest, used); used = 0f; rows++; continue; }
                float advance = element[0] > 0x2e80 ? fontSize : fontSize * .55f;
                if (used > 0f && used + advance > width) { widest = Math.Max(widest, used); used = 0f; rows++; }
                used += advance;
            }
            return new Extent { x = Math.Max(widest, used), y = rows * fontSize * 1.4f };
        }
    }
    private sealed class Window { private readonly NativeLabel messageContainer; public Window(NativeLabel label) { messageContainer = label; } }
    private sealed class Popup
    {
        private readonly Window decisionPopupWindow;
        public bool Open;
        public string Body, CurrentContainerLabel;
        public NativeDialogOverhaulRegressionTests.Button[] Buttons;
        public Popup(NativeLabel label = null) { if (label != null) decisionPopupWindow = new Window(label); }
        public int QueueCount { get { return 0; } }
        public bool IsLockedOrHasActivePopup() { return Open; }
        public void Show(string text, NativeDialogOverhaulRegressionTests.Button[] buttons, string label)
        { if (Open) throw new InvalidOperationException("native window already active"); Body = text; Buttons = buttons; CurrentContainerLabel = label; Open = true; }
        public void ResetPopup() { Open = false; }
        public bool Press(string label)
        {
            var button = Open ? Buttons.FirstOrDefault(b => b.Text == label) : null;
            if (button == null) return false;
            ResetPopup(); button.Click(); return true;
        }
    }

    private static void Set(string name, object value) { typeof(DecisionPanel).GetField(name, Hidden).SetValue(null, value); }
    private static void Bind(Popup popup)
    {
        DecisionPanel.Reset();
        Set("_popup", popup); Set("_settingsType", typeof(NativeDialogOverhaulRegressionTests.Button));
        Set("_popupShow", typeof(Popup).GetMethod("Show"));
        Set("_settingsText", typeof(NativeDialogOverhaulRegressionTests.Button).GetMethod("SetText"));
        Set("_settingsAction", typeof(NativeDialogOverhaulRegressionTests.Button).GetMethod("SetAction"));
        Set("_bindFailures", 0); Set("_bindRetryAt", 0f);
    }

    public static void Run(Action<string, bool, string> check)
    {
        var fields = new Dictionary<FieldInfo, object>();
        var lists = new Dictionary<IList, object[]>();
        foreach (Type type in new[] { typeof(DecisionPanel), typeof(NetBases), typeof(ModPackHud) })
            foreach (FieldInfo field in type.GetFields(Hidden))
                if (!field.IsInitOnly && !field.IsLiteral) fields[field] = field.GetValue(null);
                else if (field.IsInitOnly && field.GetValue(null) is IList list)
                { var copy = new object[list.Count]; list.CopyTo(copy, 0); lists[list] = copy; }
        foreach (string name in new[] { "_notice", "_noticeUntil" })
        { FieldInfo field = typeof(NetPatches).GetField(name, Hidden); fields[field] = field.GetValue(null); }
        foreach (string name in new[] { "_noticeLabel", "_roomFeedback", "_roomFeedbackUntil", "_feedbackRevision" })
        { FieldInfo field = typeof(NetMenus).GetField(name, Hidden); fields[field] = field.GetValue(null); }
        var peers = NetPeerRegistry.Snapshot();
        float previousTime = UnityEngine.Time.unscaledTime;
        var hostField = typeof(NetPatches).GetField("_hosting", Hidden);
        object hosting = hostField.GetValue(null);
        try
        {
            Set("_view", null); Set("_current", null); Set("_recoveryCanvas", null);
            typeof(NetMenus).GetField("_noticeLabel", Hidden).SetValue(null, null);
            foreach (IList list in lists.Keys) list.Clear();
            ShortActionContext(check);
            ShortDecisionContext(check);
            NativeMeasurements(check);
            GrowingNativeLayout(check);
            ChoiceCounterBudget(check);
            ChangedNativeGeometry(check);
            LegacyPagination(check);
        }
        finally
        {
            DecisionPanel.Reset(); hostField.SetValue(null, hosting); NetPeerRegistry.ApplyRoster(peers);
            UnityEngine.Time.unscaledTime = previousTime;
            foreach (var entry in fields) entry.Key.SetValue(null, entry.Value);
            foreach (var entry in lists)
            { entry.Key.Clear(); foreach (object item in entry.Value) entry.Key.Add(item); }
        }
    }

    private static void ShortActionContext(Action<string, bool, string> check)
    {
        var popup = new Popup(); Bind(popup); int chosen = 0, closed = 0;
        var actions = Enumerable.Range(1, 7).Select(i => new KeyValuePair<string, Action>("操作" + i, () => chosen++)).ToList();
        DecisionPanel.ShowActions("当前殖民地仍有待修复建筑。", "殖民地操作", actions, () => closed++);
        bool retained = true, bounded = true; int pages = 0;
        while (popup.Open && pages++ < 10)
        {
            retained &= popup.Body.Contains("仍有待修复建筑"); bounded &= popup.Buttons.Length <= 6;
            if (popup.Buttons.Any(b => b.Text == "操作7")) { popup.Press("操作7"); break; }
            if (!popup.Press("下一页")) break;
            bounded &= chosen == 0 && closed == 0;
        }
        check("Native popup layout: later action pages retain their short context", retained && pages > 1, "each action page must explain what the choices affect");
        check("Native popup layout: context-preserving navigation never executes an action", bounded && chosen == 1 && closed == 1, "only the final chosen command executes once");
        DecisionPanel.Reset();
    }

    private static void ShortDecisionContext(Action<string, bool, string> check)
    {
        var popup = new Popup(); Bind(popup); int chosen = 0;
        var decision = new Decision { Id = "native-layout-context", Title = "夜间补给", Body = "巡逻队正在等待分配补给。" };
        for (int i = 1; i <= 7; i++) decision.Options.Add(new DecisionOption { Label = "方案" + i, Resolve = () => chosen++ });
        DecisionPanel.Push(decision); DecisionPanel.Tick();
        bool retained = true; int pages = 0;
        while (popup.Open && pages++ < 10)
        {
            retained &= popup.Body.Contains("正在等待分配补给");
            if (popup.Buttons.Any(b => b.Text == "方案7")) { popup.Press("方案7"); break; }
            if (!popup.Press("下一页")) break;
        }
        check("Native popup layout: later decision pages retain the choice context", retained && pages > 1 && chosen == 1, "decisions retain their background alongside every page of answers");
        DecisionPanel.Reset();
    }

    private static void NativeMeasurements(Action<string, bool, string> check)
    {
        var records = Enumerable.Range(1, 18).Select(i => "记录" + i.ToString("00") + "：这一行是完整的巡逻结果。").ToList();
        string report = string.Join("\n", records);
        int narrow = ReadMeasuredReport(check, report, records, 236, 224, 20, "narrow native body");
        int wide = ReadMeasuredReport(check, report, records, 600, 420, 14, "wide native body");
        check("Native popup layout: page count follows the actual native font and rectangle", narrow > wide && wide > 0, "narrow=" + narrow + " wide=" + wide);
        check("Native popup layout: pagination does not reserve four-digit counters for a short report", narrow == 9,
            "the native fixture fits two complete records plus the real one-digit heading per page");

        var label = new NativeLabel { fontSize = 20, rectTransform = new Transform { rect = new Rect { width = 0, height = 0 } } };
        var popup = new Popup(label); Bind(popup);
        bool shown = DecisionPanel.ShowMessage("原生布局尚未完成时仍能看到这条通知。", "备用布局", "知道了", null);
        check("Native popup layout: an unlaid-out native body retains the bounded legacy fallback", shown && popup.Body.Contains("仍能看到") && label.Calls == 0, "zero geometry must not become a one-character page loop");
        DecisionPanel.Reset();
    }

    private static int ReadMeasuredReport(Action<string, bool, string> check, string report, List<string> records,
        float width, float height, float fontSize, string name)
    {
        var label = new NativeLabel { fontSize = fontSize, rectTransform = new Transform { rect = new Rect { width = width, height = height } } };
        var popup = new Popup(label); Bind(popup);
        DecisionPanel.ShowMessage(report, "完整巡逻报告", "知道了", null);
        var seen = new HashSet<string>(); bool fits = true, intact = true; int pages = 0;
        while (popup.Open && pages++ < 60)
        {
            fits &= label.GetPreferredValues(popup.Body, width - 4, height).y <= height - 3f;
            foreach (string record in records) if (popup.Body.Contains(record)) seen.Add(record);
            intact &= !popup.Body.Any(char.IsSurrogate);
            if (!popup.Press("下一页")) { popup.Press("知道了"); break; }
        }
        check("Native popup layout: " + name + " measures the complete title and body", fits && label.Calls > pages, "pages=" + pages + " calls=" + label.Calls);
        check("Native popup layout: " + name + " retains every report record", seen.Count == records.Count && intact, "seen=" + seen.Count + "/" + records.Count);
        check("Native popup layout: " + name + " keeps native font and geometry unchanged", label.fontSize == fontSize && label.rectTransform.rect.width == width && label.rectTransform.rect.height == height, "the mod must measure rather than resize the native prefab");
        check("Native popup layout: " + name + " bounds measurement work", label.Calls < 40 * Math.Max(1, pages), "calls=" + label.Calls);
        DecisionPanel.Reset(); return pages;
    }

    private static void ChangedNativeGeometry(Action<string, bool, string> check)
    {
        var label = new NativeLabel { fontSize = 20, rectTransform = new Transform { rect = new Rect { width = 300, height = 16 } } };
        var popup = new Popup(label); Bind(popup);
        bool accepted = DecisionPanel.ShowMessage("", "放不下的标题", "知道了", null);
        check("Native popup layout: a native body too short for its title rejects presentation", !accepted && !popup.Open,
            "a positive but unusable rectangle must not render clipped text");
        DecisionPanel.Reset(); popup.ResetPopup(); label.rectTransform.rect.height = 280;
        int failed = 0, acknowledged = 0;
        DecisionPanel.ShowMessage(string.Join("\n", Enumerable.Range(1, 30).Select(i => "等待查看的记录" + i)),
            "可恢复的记录", "知道了", () => acknowledged++, null, () => failed++);
        label.rectTransform.rect.height = 40;
        bool flipped = popup.Press("下一页");
        for (int i = 0; i < 4; i++) { UnityEngine.Time.unscaledTime += 3f; DecisionPanel.Tick(); }
        check("Native popup layout: a resized native body cannot render an oversized retained page", flipped && !popup.Open && failed == 1 && acknowledged == 0,
            "the bounded display-failure route retains recovery without pretending that the report was read");
        DecisionPanel.Reset();
    }

    private static void GrowingNativeLayout(Action<string, bool, string> check)
    {
        var types = (Dictionary<string, Type>)typeof(ReflectionUtil).GetField("Resolved", Hidden).GetValue(null);
        var saved = new Dictionary<string, Type>(types);
        object assemblyCount = typeof(ReflectionUtil).GetField("_assemblyCount", Hidden).GetValue(null);
        try
        {
            types["UnityEngine.UI.VerticalLayoutGroup"] = typeof(LayoutGroup);
            types["UnityEngine.UI.ContentSizeFitter"] = typeof(Fitter);
            types["UnityEngine.Canvas"] = typeof(Canvas);
            types["UnityEngine.UI.RectMask2D"] = typeof(Mask);
            typeof(ReflectionUtil).GetField("_assemblyCount", Hidden).SetValue(null, AppDomain.CurrentDomain.GetAssemblies().Length);
            var canvas = new Transform { rect = new Rect { width = 1600, height = 900 } };
            canvas.Components[typeof(Canvas)] = new Canvas { transform = canvas };
            var content = new Transform { parent = canvas, rect = new Rect { width = 650, height = 80 } };
            content.Components[typeof(LayoutGroup)] = new LayoutGroup();
            content.Components[typeof(Fitter)] = new Fitter();
            var label = new NativeLabel { fontSize = 20, rectTransform = new Transform {
                parent = content, rect = new Rect { width = 620, height = 39.78f } } };
            var popup = new Popup(label); Bind(popup);
            string report = string.Join(Environment.NewLine, Enumerable.Range(1, 18).Select(i => "动态布局记录" + i + "：正文应由原生布局自动撑开。"));
            bool shown = DecisionPanel.ShowMessage(report, "原生自适应报告", "知道了", null);
            check("Native popup layout: a layout-driven one-line placeholder can grow for a real report",
                shown && popup.Open && label.Calls > 0 && label.LastWidth > 610,
                "the actual native 620x39.78 label is a layout input, not a fixed text viewport");
            bool safe = shown; int pages = 0;
            while (popup.Open && pages++ < 60)
            {
                float needed = label.GetPreferredValues(popup.Body, 616, 900).y;
                safe &= needed < 800;
                label.rectTransform.rect.height = needed;
                if (!popup.Press("下一页")) { popup.Press("知道了"); break; }
            }
            check("Native popup layout: layout growth and later page changes stay inside the canvas budget",
                safe && pages > 0 && pages < 18 && content.rect.height == 80,
                "measuring content never rewrites the original layout parameters");
            DecisionPanel.Reset(); popup.ResetPopup();
            label.rectTransform.rect.height = 39.78f;
            content.Components[typeof(Mask)] = new Mask(); content.rect.height = 48;
            bool clipped = DecisionPanel.ShowMessage("标题下的正文放不进这个固定裁剪区。", "很小的裁剪区", "知道了", null);
            check("Native popup layout: a clipping ancestor still limits an otherwise growing native label",
                !clipped && !popup.Open, "auto-layout must not ignore an actual fixed mask");
            DecisionPanel.Reset();
            content.Components.Remove(typeof(Mask)); canvas.rect.height = 180;
            bool noRoom = DecisionPanel.ShowMessage("很小画布中的通知。", "画布放不下", "知道了", null);
            check("Native popup layout: an undersized live canvas rejects growth rather than using an unbounded fallback",
                !noRoom && !popup.Open, "known insufficient space is different from uninitialized geometry");
            DecisionPanel.Reset();
            canvas.rect.height = 900;
            int displayFailures = 0;
            bool retained = DecisionPanel.ShowMessage(report, "缩放中的原生报告", "知道了", null, null, () => displayFailures++);
            canvas.rect.height = 180;
            bool requestedNext = popup.Press("下一页");
            for (int i = 0; i < 4; i++) { UnityEngine.Time.unscaledTime += 3f; DecisionPanel.Tick(); }
            check("Native popup layout: a resized growing canvas retires an oversized retained page through display failure",
                retained && requestedNext && !popup.Open && displayFailures == 1,
                "retained=" + retained + " next=" + requestedNext + " open=" + popup.Open + " failures=" + displayFailures
                    + " buttons=" + string.Join(",", (popup.Buttons ?? Array.Empty<NativeDialogOverhaulRegressionTests.Button>()).Select(button => button.Text)));
            DecisionPanel.Reset();
        }
        finally
        {
            types.Clear(); foreach (var pair in saved) types[pair.Key] = pair.Value;
            typeof(ReflectionUtil).GetField("_assemblyCount", Hidden).SetValue(null, assemblyCount);
        }
    }

    private static void ChoiceCounterBudget(Action<string, bool, string> check)
    {
        var label = new NativeLabel { fontSize = 20, rectTransform = new Transform { rect = new Rect { width = 236, height = 190 } } };
        var popup = new Popup(label); Bind(popup);
        string report = string.Join("\n", Enumerable.Range(1, 18).Select(i => "记录" + i.ToString("00") + "：这一行是完整的巡逻结果。"));
        int chosen = 0;
        var actions = Enumerable.Range(1, 7).Select(i => new KeyValuePair<string, Action>("执行" + i, () => chosen++)).ToList();
        bool shown = DecisionPanel.ShowActions(report, "完整巡逻结果报", actions, null);
        int pages = 0; bool fits = shown;
        while (popup.Open && pages++ < 60)
        {
            fits &= label.GetPreferredValues(popup.Body, 232, 190).y <= 186;
            if (popup.Buttons.Any(b => b.Text == "执行7")) { popup.Press("执行7"); break; }
            if (!popup.Press("下一页")) break;
        }
        check("Native popup layout: total-page measurement includes the later choice pages", fits && chosen == 1 && pages > 10,
            "choice pages can increase the heading from one-digit to two-digit pagination");
        DecisionPanel.Reset();
    }

    private static void LegacyPagination(Action<string, bool, string> check)
    {
        var popup = new Popup(); Bind(popup);
        NetPeerRegistry.RestoreHistory(null, Enumerable.Range(0, 9).Select(i => "p" + i).ToArray());
        NetPeerRegistry.StartHost("房主", "popup-layout-host");
        var bases = (IList)typeof(NetBases).GetField("Bases", Hidden).GetValue(null); bases.Clear();
        for (int i = 1; i <= 8; i++) NetBases.Register("popup-old-" + i, "p" + i, i * 100, 200, null);
        typeof(NetPatches).GetField("_hosting", Hidden).SetValue(null, true);
        int generation = (int)typeof(NetPatches).GetField("_roomGeneration", Hidden).GetValue(null);
        typeof(NetPatches).GetMethod("ShowLegacyRecovery", Hidden).Invoke(null, new object[] { null, 0, generation });
        var seen = new HashSet<string>(); bool single = true; int pages = 0;
        while (popup.Open && pages++ < 10)
        {
            foreach (var button in popup.Buttons)
            {
                if (button.Text.StartsWith("总部（", StringComparison.Ordinal)) seen.Add(button.Text);
                if (button.Text.StartsWith("下一页（", StringComparison.Ordinal)) single = false;
            }
            single &= popup.Buttons.Length <= 6;
            if (!popup.Press("下一页")) break;
        }
        check("Native popup layout: legacy colonies use one consistent native pagination", single && seen.Count == 8, "pages=" + pages + " colonies=" + seen.Count + "/8");
        DecisionPanel.Reset();
    }
}
