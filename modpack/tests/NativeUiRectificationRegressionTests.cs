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
        private readonly Queue<Tuple<string, NativeDialogOverhaulRegressionTests.Button[], string>> _queued
            = new Queue<Tuple<string, NativeDialogOverhaulRegressionTests.Button[], string>>();
        public string Body, CurrentContainerLabel;
        public bool Open, FailNext, FailNextUpdate;
        public int Shows, TextUpdates, ShowAttempts, UpdateAttempts;
        public NativeDialogOverhaulRegressionTests.Button[] Buttons;
        public int QueueCount { get { return _queued.Count; } }
        public bool IsLockedOrHasActivePopup() { return Open; }
        public void Show(string text, NativeDialogOverhaulRegressionTests.Button[] buttons, string label)
        {
            ShowAttempts++;
            if (Open) { _queued.Enqueue(Tuple.Create(text, buttons, label)); return; }
            if (FailNext) { FailNext = false; throw new InvalidOperationException("native view not ready"); }
            Body = text; Buttons = buttons; CurrentContainerLabel = label; Open = true; Shows++;
        }
        public void Tick()
        {
            if (Open || _queued.Count == 0) return;
            var next = _queued.Dequeue();
            Show(next.Item1, next.Item2, next.Item3);
        }
        public void ResetPopup() { Open = false; }
        public void UpdateCurrentPopupText(string text)
        {
            UpdateAttempts++;
            if (FailNextUpdate) { FailNextUpdate = false; throw new InvalidOperationException("native text not ready"); }
            Body = text; TextUpdates++;
        }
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
                LivePageContinuations(check);
                LiveRefreshRecovery(check);
                LiveRecoveryBoundaries(check);
                LiveInvalidatedActionRecovery(check);
                LiveSceneLifecycle(check);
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

    private static void LivePageContinuations(Action<string, bool, string> check)
    {
        string records = string.Join("\n", Enumerable.Range(1, 24).Select(i => "完整货单记录" + i + "：保留当前阅读位置。"));
        int accepted = 0, returned = 0;
        Func<List<KeyValuePair<string, Action>>> actions = () => new List<KeyValuePair<string, Action>> {
            new KeyValuePair<string, Action>("接受贸易", () => accepted++) };
        var popup = new Popup(); Bind(popup);
        bool opened = DecisionPanel.ShowLiveActions(() => records, "贸易货单", actions, () => returned++);
        popup.FailNext = true;
        bool navigated = popup.Press("下一页");
        bool failedFirst = !popup.Open && !popup.FailNext;
        UnityEngine.Time.unscaledTime += 1f; DecisionPanel.Tick();
        UnityEngine.Time.unscaledTime += 2f; DecisionPanel.Tick();
        check("UI rectification: a failed live next page recovers the selected page after the refresh tick",
            opened && navigated && failedFirst && popup.Open && popup.Body.Contains("　2 / ")
                && popup.Buttons.Any(button => button.Text == "上一页") && accepted == 0,
            "a temporary native Show failure must retain page two while the deferred retry waits");
        bool returnedAfterFailure = popup.Press("返回");
        UnityEngine.Time.unscaledTime += 3f; DecisionPanel.Tick();
        check("UI rectification: a recovered live next page keeps its return route",
            returnedAfterFailure && returned == 1 && accepted == 0 && !popup.Open,
            "return executes once and the live refresh cannot reopen the closed detail view");

        popup = new Popup(); Bind(popup); returned = 0;
        opened = DecisionPanel.ShowLiveActions(() => records, "贸易货单", actions, () => returned++);
        popup.Show("原生剧情暂时占用弹窗", new NativeDialogOverhaulRegressionTests.Button[0], "native story");
        navigated = popup.Press("下一页");
        popup.Tick();
        UnityEngine.Time.unscaledTime += 1f; DecisionPanel.Tick();
        check("UI rectification: a live page continuation leaves the queued native story in control",
            opened && navigated && popup.Open && popup.CurrentContainerLabel == "native story"
                && popup.Body == "原生剧情暂时占用弹窗" && accepted == 0 && returned == 0,
            "the live continuation waits outside the native queue while the story owns input");
        popup.ResetPopup();
        UnityEngine.Time.unscaledTime += 1f; DecisionPanel.Tick();
        check("UI rectification: a live page continuation resumes the selected page after native story dismissal",
            popup.Open && popup.CurrentContainerLabel == "贸易货单" && popup.Body.Contains("　2 / ")
                && popup.Buttons.Any(button => button.Text == "上一页") && accepted == 0,
            "the reader resumes page two without repeating the trade action");
        var retiredNext = popup.Buttons.FirstOrDefault(button => button.Text == "下一页");
        bool closed = popup.Press("返回");
        retiredNext?.Click();
        UnityEngine.Time.unscaledTime += 3f; DecisionPanel.Tick();
        check("UI rectification: returning from a resumed live detail retires old navigation",
            closed && returned == 1 && accepted == 0 && !popup.Open,
            "an old next-page callback and later live ticks cannot reopen a dismissed detail");
    }

    private static void LiveRefreshRecovery(Action<string, bool, string> check)
    {
        var popup = new Popup(); Bind(popup);
        int seconds = 5, accepted = 0, returned = 0;
        Func<List<KeyValuePair<string, Action>>> actions = () => new List<KeyValuePair<string, Action>> {
            new KeyValuePair<string, Action>("接受贸易", () => accepted++) };
        bool opened = DecisionPanel.ShowLiveActions(() => "剩余答复时间 " + seconds + " 秒", "贸易提案", actions, () => returned++);
        popup.FailNextUpdate = true; seconds = 4;
        UnityEngine.Time.unscaledTime += 1f; DecisionPanel.Tick();
        bool failedOnce = !popup.FailNextUpdate;
        for (int attempt = 0; attempt < 3; attempt++)
        { UnityEngine.Time.unscaledTime += 3f; DecisionPanel.Tick(); }
        check("UI rectification: a live text refresh failure retries the unrendered body",
            opened && failedOnce && popup.Open && popup.Body.Contains("4 秒") && accepted == 0 && returned == 0,
            "a failed native text update cannot commit the displayed signature or retire its live actions");
        var retiredAccept = popup.Buttons.FirstOrDefault(button => button.Text == "接受贸易");
        bool closed = popup.Press("返回");
        retiredAccept?.Click();
        UnityEngine.Time.unscaledTime += 3f; DecisionPanel.Tick();
        check("UI rectification: a recovered live text refresh retains return and retires dismissed actions",
            closed && returned == 1 && accepted == 0 && !popup.Open,
            "return remains executable once and the dismissed view cannot accept or reopen later");

        popup = new Popup(); Bind(popup); seconds = 5;
        opened = DecisionPanel.ShowLiveActions(() => "剩余答复时间 " + seconds + " 秒", "贸易提案", actions, () => returned++);
        popup.FailNextUpdate = true; seconds = 4;
        UnityEngine.Time.unscaledTime += 1f; DecisionPanel.Tick();
        bool refreshFailed = !popup.FailNextUpdate;
        DecisionPanel.Reset();
        for (int attempt = 0; attempt < 3; attempt++)
        { UnityEngine.Time.unscaledTime += 3f; DecisionPanel.Tick(); }
        check("UI rectification: resetting a pending live text refresh prevents later reopening",
            opened && refreshFailed && !popup.Open && returned == 1 && accepted == 0,
            "reset cancels any queued text recovery without executing a dismissed action or return");
    }

    private static void LiveRecoveryBoundaries(Action<string, bool, string> check)
    {
        string records = string.Join("\n", Enumerable.Range(1, 24).Select(i => "完整货单记录" + i + "：保留当前阅读位置。"));
        int accepted = 0, returned = 0;
        Func<List<KeyValuePair<string, Action>>> actions = () => new List<KeyValuePair<string, Action>> {
            new KeyValuePair<string, Action>("接受贸易", () => accepted++) };
        var popup = new Popup(); Bind(popup);
        bool opened = DecisionPanel.ShowLiveActions(() => records, "贸易货单", actions, () => returned++);
        int showsBefore = popup.ShowAttempts;
        var retiredNext = popup.Buttons.FirstOrDefault(button => button.Text == "下一页");
        popup.FailNext = true;
        bool navigated = popup.Press("下一页");
        popup.FailNext = true; UnityEngine.Time.unscaledTime += 2f; DecisionPanel.Tick();
        check("UI rectification: a live page keeps its return owner until the third failed render",
            opened && navigated && popup.ShowAttempts - showsBefore == 2 && returned == 0 && !popup.Open,
            "the initial failure and first retry cannot terminate the reading session early");
        popup.FailNext = true; UnityEngine.Time.unscaledTime += 2f; DecisionPanel.Tick();
        check("UI rectification: three failed live page renders return once",
            popup.ShowAttempts - showsBefore == 3 && returned == 1 && accepted == 0 && !popup.Open,
            "exhausted page recovery releases the unavailable detail and returns exactly once");
        retiredNext?.Click();
        UnityEngine.Time.unscaledTime += 10f; DecisionPanel.Tick();
        check("UI rectification: an exhausted live page cannot retry or navigate again",
            popup.ShowAttempts - showsBefore == 3 && returned == 1 && accepted == 0 && !popup.Open,
            "terminal failure retires both the deferred render and the prior page's navigation");

        popup = new Popup(); Bind(popup); returned = 0;
        opened = DecisionPanel.ShowLiveActions(() => records, "贸易货单", actions, () => returned++);
        showsBefore = popup.ShowAttempts;
        retiredNext = popup.Buttons.FirstOrDefault(button => button.Text == "下一页");
        popup.FailNext = true; navigated = popup.Press("下一页");
        DecisionPanel.Reset(); retiredNext?.Click();
        UnityEngine.Time.unscaledTime += 10f; DecisionPanel.Tick();
        check("UI rectification: resetting a pending live page cancels its deferred render",
            opened && navigated && popup.ShowAttempts - showsBefore == 1 && returned == 0 && accepted == 0 && !popup.Open,
            "reset drops the unavailable next page and invalidates its previous navigation callbacks");

        popup = new Popup(); Bind(popup); int seconds = 5;
        opened = DecisionPanel.ShowLiveActions(() => "剩余答复时间 " + seconds + " 秒", "贸易提案", actions, () => returned++);
        var retiredAccept = popup.Buttons.FirstOrDefault(button => button.Text == "接受贸易");
        seconds = 4; popup.FailNextUpdate = true;
        UnityEngine.Time.unscaledTime += 1f; DecisionPanel.Tick();
        popup.FailNextUpdate = true; UnityEngine.Time.unscaledTime += 2f; DecisionPanel.Tick();
        check("UI rectification: a live text refresh keeps its return owner until the third failure",
            opened && popup.UpdateAttempts == 2 && returned == 0 && accepted == 0,
            "a still-owned native window must permit its own deferred update retry");
        popup.FailNextUpdate = true; UnityEngine.Time.unscaledTime += 2f; DecisionPanel.Tick();
        check("UI rectification: three failed live text refreshes close the detail and return once",
            popup.UpdateAttempts == 3 && returned == 1 && accepted == 0 && !popup.Open,
            "terminal text failure cannot leave a visible window whose return button has lost ownership");
        retiredAccept?.Click();
        UnityEngine.Time.unscaledTime += 10f; DecisionPanel.Tick();
        check("UI rectification: an exhausted live text refresh retires its old action and retries",
            popup.UpdateAttempts == 3 && returned == 1 && accepted == 0 && !popup.Open,
            "neither an old accept callback nor a later tick can revive an exhausted detail");

        popup = new Popup(); Bind(popup); returned = 0; seconds = 5;
        opened = DecisionPanel.ShowLiveActions(() => "剩余答复时间 " + seconds + " 秒", "贸易提案", actions, () => returned++);
        popup.FailNextUpdate = true; seconds = 4;
        UnityEngine.Time.unscaledTime += 1f; DecisionPanel.Tick();
        UnityEngine.Time.unscaledTime += 3f; DecisionPanel.Tick();
        retiredAccept = popup.Buttons.FirstOrDefault(button => button.Text == "接受贸易");
        bool recovered = popup.Open && popup.Body.Contains("4 秒");
        bool submitted = popup.Press("接受贸易"); retiredAccept?.Click();
        UnityEngine.Time.unscaledTime += 3f; DecisionPanel.Tick();
        check("UI rectification: a recovered live refresh executes its current action once",
            opened && recovered && submitted && accepted == 1 && returned == 0 && !popup.Open,
            "render recovery preserves the active action while its retired callback cannot submit twice");
    }

    private static void LiveInvalidatedActionRecovery(Action<string, bool, string> check)
    {
        var popup = new Popup(); Bind(popup);
        bool expired = false; int accepted = 0, returned = 0;
        Func<List<KeyValuePair<string, Action>>> actions = () => expired
            ? new List<KeyValuePair<string, Action>>() : new List<KeyValuePair<string, Action>> {
                new KeyValuePair<string, Action>("接受贸易", () => accepted++) };
        bool opened = DecisionPanel.ShowLiveActions(() => expired ? "提案已过期" : "等待答复", "贸易提案", actions, () => returned++);
        expired = true; popup.FailNext = true;
        bool clicked = popup.Press("接受贸易");
        bool failedOnce = !popup.FailNext;
        UnityEngine.Time.unscaledTime += 3f; DecisionPanel.Tick();
        check("UI rectification: rejecting an expired live action recovers a failed replacement view",
            opened && clicked && failedOnce && accepted == 0 && popup.Open && popup.Body.Contains("过期")
                && popup.Buttons.All(button => button.Text != "接受贸易"),
            "a stale accept is rejected even when rendering its expired state initially fails");
        bool closed = popup.Press("返回");
        UnityEngine.Time.unscaledTime += 3f; DecisionPanel.Tick();
        check("UI rectification: an expired live action recovery preserves return once",
            closed && returned == 1 && accepted == 0 && !popup.Open,
            "the expired view retains its return route without reviving the rejected action");
    }

    private static void LiveSceneLifecycle(Action<string, bool, string> check)
    {
        bool switching = ZenjectExtensions.Installers.ScenesManager.IsSceneSwitching;
        bool started = ZenjectExtensions.Installers.GameInitializer.IsGameStarted;
        int queried = 0, accepted = 0, returned = 0;
        Func<string> body = () => { queried++; return "当前房间货单"; };
        Func<List<KeyValuePair<string, Action>>> actions = () => new List<KeyValuePair<string, Action>> {
            new KeyValuePair<string, Action>("接受贸易", () => accepted++) };
        try
        {
            ZenjectExtensions.Installers.GameInitializer.IsGameStarted = true;
            ZenjectExtensions.Installers.ScenesManager.IsSceneSwitching = false;
            var popup = new Popup(); Bind(popup);
            bool opened = DecisionPanel.ShowLiveActions(body, "贸易货单", actions, () => returned++);
            var oldAccept = popup.Buttons.FirstOrDefault(button => button.Text == "接受贸易");
            DecisionPanel.OnSceneChanging(); oldAccept?.Click();
            UnityEngine.Time.unscaledTime += 3f; DecisionPanel.Tick();
            check("UI rectification: scene retirement dismisses a live view without invoking its old action or return",
                opened && !popup.Open && accepted == 0 && returned == 0,
                "scene cleanup cannot reopen a prior room through the live view's Back callback");

            popup = new Popup(); Bind(popup);
            string records = string.Join("\n", Enumerable.Range(1, 24).Select(i => "完整货单记录" + i + "：保留当前阅读位置。"));
            opened = DecisionPanel.ShowLiveActions(() => records, "贸易货单", actions, () => returned++);
            popup.FailNext = true;
            bool navigated = popup.Press("下一页");
            bool pending = !popup.Open && !popup.FailNext;
            DecisionPanel.OnSceneChanging();
            UnityEngine.Time.unscaledTime += 10f; DecisionPanel.Tick();
            check("UI rectification: scene retirement cancels a failed live continuation without reopening or returning",
                opened && navigated && pending && !popup.Open && accepted == 0 && returned == 0,
                "deferred live renders belong to the scene that accepted them");

            popup = new Popup(); Bind(popup);
            int before = queried;
            ZenjectExtensions.Installers.ScenesManager.IsSceneSwitching = true;
            bool shown = DecisionPanel.ShowLiveActions(body, "旧场景货单", actions, () => returned++);
            check("UI rectification: a loading scene rejects live presentation before querying its providers",
                !shown && queried == before && !popup.Open && returned == 0,
                "providers may read scene-bound gameplay state and must wait for SceneReady");

            ZenjectExtensions.Installers.ScenesManager.IsSceneSwitching = false;
            bool reentrant = false;
            DecisionPanel.ShowActions("场景结束前的静态操作", "静态操作", actions(), delegate
            { reentrant = DecisionPanel.ShowLiveActions(body, "旧场景货单", actions, () => returned++); });
            before = queried; DecisionPanel.OnSceneChanging();
            check("UI rectification: pre-load retirement rejects reentrant live providers before the native switch flag",
                !reentrant && queried == before && !popup.Open && returned == 0,
                "cleanup callbacks cannot start querying another old-room detail while views retire");
        }
        finally
        {
            DecisionPanel.Reset();
            ZenjectExtensions.Installers.ScenesManager.IsSceneSwitching = switching;
            ZenjectExtensions.Installers.GameInitializer.IsGameStarted = started;
        }
    }
}
