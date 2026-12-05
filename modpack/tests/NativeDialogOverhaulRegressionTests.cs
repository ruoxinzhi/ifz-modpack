using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using IFZ.ModPack;

internal static class NativeDialogOverhaulRegressionTests
{
    private const BindingFlags Static = BindingFlags.Static | BindingFlags.NonPublic;
    public enum Input { None, Confirm, Cancel }

    public sealed class Button
    {
        public string Text;
        public Action Click;
        public Input InputType { get; private set; }
        public void SetText(string text) { Text = text; }
        public void SetAction(Action action) { Click = action; }
    }

    public sealed class Popup
    {
        public bool Open, FailNext;
        public string Body, CurrentContainerLabel;
        public Button[] Buttons;
        public int QueueCount { get; private set; }
        public bool IsLockedOrHasActivePopup() { return Open; }
        public void Show(string text, Button[] buttons, string label)
        {
            if (Open) { QueueCount++; return; }
            if (FailNext) { FailNext = false; throw new InvalidOperationException("native view not ready"); }
            Body = text;
            Buttons = buttons;
            CurrentContainerLabel = label;
            Open = true;
        }
        public void ResetPopup() { Open = false; }
        public Button Find(string label) { return Buttons?.FirstOrDefault(button => button.Text == label); }
        public bool Press(string label)
        {
            Button button = Open ? Find(label) : null;
            if (button == null) return false;
            ResetPopup(); // DecisionButton.Init registers the native close before the action.
            button.Click();
            return true;
        }
    }

    public static void Run(Action<string, bool, string> check)
    {
        var bindings = new Dictionary<string, object>();
        foreach (string field in new[] { "_popup", "_settingsType", "_popupShow",
            "_settingsText", "_settingsAction", "_bindFailures", "_bindRetryAt" })
            bindings[field] = typeof(DecisionPanel).GetField(field, Static).GetValue(null);
        float previousTime = UnityEngine.Time.unscaledTime;
        try
        {
            DecisionPanel.Reset();
            var popup = new Popup();
            Set("_popup", popup);
            Set("_settingsType", typeof(Button));
            Set("_popupShow", typeof(Popup).GetMethod("Show"));
            Set("_settingsText", typeof(Button).GetMethod("SetText"));
            Set("_settingsAction", typeof(Button).GetMethod("SetAction"));
            Set("_bindFailures", 0);
            Ownership(popup, check);
            Deferred(popup, check);
            DecisionLayout(popup, check);
            ActionContext(popup, check);
            KeyboardRoles(popup, check);
            NoticeLifecycle(popup, check);
            ReportFallback(popup, check);
            MainMenuNotice(popup, check);
            NoticeOwners(popup, check);
        }
        finally
        {
            DecisionPanel.Reset();
            foreach (var entry in bindings) Set(entry.Key, entry.Value);
            UnityEngine.Time.unscaledTime = previousTime;
        }
    }

    private static void Ownership(Popup popup, Action<string, bool, string> check)
    {
        int acknowledged = 0;
        DecisionPanel.ShowMessage("门已修好。", "维修记录", "知道了", () => acknowledged++);
        var retired = popup.Find("知道了");
        popup.Press("知道了");
        DecisionPanel.ShowMessage("塔楼已修好。", "维修记录", "知道了", null);
        retired?.Click();
        check("Native dialog: a retired acknowledgment cannot fire twice",
            acknowledged == 1, "a previously closed button is not an active acknowledgment");
        DecisionPanel.Reset();
        check("Native dialog: a retired button cannot release ownership of the current notice",
            !popup.Open, "reset must still close the second notice even when its heading is identical");
        popup.ResetPopup();

        DecisionPanel.Push(new Decision { Id = "external-close", Title = "决定仍未作出",
            Options = { new DecisionOption { Label = "保留" } } });
        DecisionPanel.Tick();
        popup.ResetPopup();
        popup.Show("原版故事", new Button[0], "story");
        DecisionPanel.Tick();
        bool storyIntact = popup.Open && popup.CurrentContainerLabel == "story";
        popup.ResetPopup();
        DecisionPanel.Tick();
        check("Native dialog: an unanswered decision returns after native story preemption",
            storyIntact && popup.Open && popup.Body.Contains("决定仍未作出") && popup.QueueCount == 0,
            "the decision remains pending without replacing or joining the native story queue");
        DecisionPanel.Reset();
    }

    private static void Deferred(Popup popup, Action<string, bool, string> check)
    {
        popup.Show("原版故事", new Button[0], "story");
        bool accepted = DecisionPanel.ShowMessage("下一班再巡查。", "值班报告", "知道了", null);
        popup.ResetPopup();
        popup.FailNext = true;
        DecisionPanel.Tick();
        bool failedFirst = !popup.Open && !popup.FailNext;
        UnityEngine.Time.unscaledTime += 3f;
        DecisionPanel.Tick();
        check("Native dialog: a deferred report survives a transient native render failure",
            accepted && failedFirst && popup.Open && popup.Body.Contains("下一班再巡查。"),
            "an accepted report must not disappear on its first failed attempt");
        DecisionPanel.Reset();

        string report = string.Join("\n", Enumerable.Range(0, 30).Select(row => "巡查记录 " + row.ToString("00")));
        DecisionPanel.ShowMessage(report, "记录", "知道了", null);
        popup.FailNext = true;
        bool navigated = popup.Press("下一页");
        UnityEngine.Time.unscaledTime += 3f;
        DecisionPanel.Tick();
        check("Native dialog: a temporarily unavailable next page is recovered",
            navigated && popup.Open && popup.Find("上一页") != null && popup.Body.Contains("巡查记录"),
            "a failed flip cannot silently close the report");
        DecisionPanel.Reset();
    }

    private static void DecisionLayout(Popup popup, Action<string, bool, string> check)
    {
        int resolved = -1;
        var records = Enumerable.Range(0, 27).Select(row => "决定原文 " + row.ToString("00")).ToList();
        var decision = new Decision { Id = "shared-dialog-overhaul", Title = "夜间事件：巡逻",
            Body = string.Join("\n", records), ExpiresOnDay = 3,
            OnExpire = () => resolved = -2, Hint = "默认：维持巡逻。" };
        for (int i = 0; i < 7; i++)
        {
            int choice = i;
            decision.Options.Add(new DecisionOption { Label = "巡逻 " + i,
                Resolve = () => resolved = choice, Enabled = i != 1 });
        }
        DecisionPanel.Push(decision);
        DecisionPanel.Tick();
        var seen = new HashSet<string>();
        bool bounded = true, namedDeadline = false, disabledExplained = false, fakeChoice = false, choseLast = false;
        for (int page = 0; page < 15 && popup.Open; page++)
        {
            foreach (string record in records) if (popup.Body.Contains(record)) seen.Add(record);
            bounded &= popup.Body.Split('\n').Length <= 14 && popup.Buttons.Length <= 6
                && popup.Body.StartsWith("<b>夜间事件：巡逻", StringComparison.Ordinal);
            namedDeadline |= popup.Body.Contains("第 3 天") && popup.Body.Contains("默认：维持巡逻。");
            disabledExplained |= popup.Body.Contains("暂不可选") && popup.Body.Contains("巡逻 1");
            fakeChoice |= popup.Buttons.Any(button => button.Text.StartsWith("巡逻 1", StringComparison.Ordinal));
            if (popup.Find("巡逻 6") != null) { choseLast = popup.Press("巡逻 6"); break; }
            if (!popup.Press("下一页")) break;
        }
        check("Native dialog: long decisions retain every detail and original option index",
            bounded && namedDeadline && seen.Count == 27 && choseLast && resolved == 6,
            "seen=" + seen.Count + "/27; native button and body budgets; choice=" + resolved);
        check("Native dialog: unavailable choices are explained without a pretend button",
            disabledExplained && !fakeChoice, "unavailable text remains visible; no clickable dead end");
        DecisionPanel.Reset();

        int expired = 0;
        DecisionPanel.Push(new Decision { Id = "close-default", Title = "默认处理",
            ExpiresOnDay = 5, OnExpire = () => expired++ });
        DecisionPanel.Tick();
        bool settled = DecisionPanel.ExpireNow();
        check("Native dialog: direct default resolution closes its visible window",
            settled && expired == 1 && !popup.Open && DecisionPanel.Pending == 0,
            "the native window must not remain open after a non-button resolution");
        DecisionPanel.Reset();
        popup.ResetPopup();
    }

    private static void ActionContext(Popup popup, Action<string, bool, string> check)
    {
        var context = Enumerable.Range(0, 30).Select(row => "行动背景 " + row.ToString("00")).ToList();
        var seen = new HashSet<string>();
        int chosen = -1, closed = 0;
        DecisionPanel.ShowActions(string.Join("\n", context), "收复建筑",
            new List<KeyValuePair<string, Action>> { new KeyValuePair<string, Action>("提交", () => chosen = 1) },
            () => closed++);
        for (int page = 0; page < 15 && popup.Open; page++)
        {
            foreach (string row in context) if (popup.Body.Contains(row)) seen.Add(row);
            if (popup.Find("提交") != null) { popup.Press("提交"); break; }
            if (!popup.Press("下一页")) break;
        }
        check("Native dialog: action menus preserve all decision context before presenting the command",
            seen.Count == 30 && chosen == 1 && closed == 1,
            "context=" + seen.Count + "/30; the deliberate command and close run once");
        DecisionPanel.Reset();
    }

    private static void KeyboardRoles(Popup popup, Action<string, bool, string> check)
    {
        DecisionPanel.ShowMessage("网络已恢复。", "联机通知", "知道了", null);
        check("Native dialog: plain acknowledgment uses the game's native confirm role",
            popup.Find("知道了")?.InputType == Input.Confirm, "no global keyboard hook is needed");
        popup.Press("知道了");
        DecisionPanel.ShowActions("两项操作", "Mod 操作",
            new List<KeyValuePair<string, Action>> { new KeyValuePair<string, Action>("开战", () => { }) }, null);
        check("Native dialog: only the safe close is assigned the game's native cancel role",
            popup.Find("开战")?.InputType == Input.None && popup.Find("关闭")?.InputType == Input.Cancel,
            "a shortcut must never select the dangerous action");
        DecisionPanel.Reset();

        int commands = 0, cancelled = 0;
        DecisionPanel.ShowActions("Confirm a command", "Confirmation",
            new List<KeyValuePair<string, Action>> { new KeyValuePair<string, Action>("Execute", () => commands++) },
            () => cancelled++);
        Button cancel = popup.Buttons.SingleOrDefault(button => button.InputType == Input.Cancel);
        if (cancel != null) popup.Press(cancel.Text);
        check("Native dialog: native Escape cancels an action confirmation and restores its owner once",
            cancel != null && cancelled == 1 && commands == 0 && !popup.Open,
            "having an on-close callback must not disable the safe native cancel shortcut");
        DecisionPanel.Reset();
    }

    private static void NoticeLifecycle(Popup popup, Action<string, bool, string> check)
    {
        int acknowledged = 0, discarded = 0;
        Action onOk = () => acknowledged++, onDiscard = () => discarded++;
        Func<bool> offer = () => DecisionPanel.ShowMessage("说明正文", "试验通知", "知道了", onOk, onDiscard);

        popup.Show("原版剧情", new Button[0], "story");
        bool queued = offer();
        DecisionPanel.Reset();
        check("Native dialog: resetting a queued notice releases its owner without acknowledgment",
            queued && discarded == 1 && acknowledged == 0 && popup.Open && popup.CurrentContainerLabel == "story",
            "only the mod's waiting notice is canceled");
        popup.ResetPopup();

        bool visible = offer();
        var retired = popup.Find("知道了");
        popup.ResetPopup();
        DecisionPanel.Tick();
        retired?.Click();
        check("Native dialog: losing the native notice clears its pending state exactly once",
            visible && discarded == 2 && acknowledged == 0,
            "native close or scene teardown must never be treated as acceptance");

        popup.Show("原版剧情", new Button[0], "story");
        bool accepted = offer();
        popup.ResetPopup();
        for (int i = 0; i < 3; i++)
        {
            UnityEngine.Time.unscaledTime += 3f;
            popup.FailNext = true;
            DecisionPanel.Tick();
        }
        check("Native dialog: an exhausted deferred notice releases its owner",
            accepted && discarded == 3 && acknowledged == 0 && !popup.Open,
            "retry exhaustion cannot leave a notice marked open");

        popup.FailNext = false;
        bool clicked = offer() && popup.Press("知道了");
        DecisionPanel.Reset();
        check("Native dialog: a player's acknowledgment is distinct from system dismissal",
            clicked && acknowledged == 1 && discarded == 3,
            "the same notice cannot complete in both ways");
    }

    private static void ReportFallback(Popup popup, Action<string, bool, string> check)
    {
        string report = string.Join("\n", Enumerable.Range(0, 18).Select(row => "Sector report " + row));
        int closed = 0;
        Action close = () => closed++;

        popup.Show("Native story", new Button[0], "story");
        bool accepted = BoardPanel.Show(report, "Report", close);
        popup.ResetPopup();
        for (int i = 0; i < 3; i++)
        {
            UnityEngine.Time.unscaledTime += 3f;
            popup.FailNext = true;
            DecisionPanel.Tick();
        }
        check("Native dialog: a report that cannot open after queuing preserves the complete report",
            accepted && !popup.Open && closed == 1 && BoardPanel.LastFallback == report,
            "exhausting the retries must preserve the full report and release its entry once");

        bool opened = BoardPanel.Show(report, "Report", close);
        popup.FailNext = true;
        bool paged = popup.Press("下一页");
        for (int i = 0; i < 2; i++)
        {
            UnityEngine.Time.unscaledTime += 3f;
            popup.FailNext = true;
            DecisionPanel.Tick();
        }
        check("Native dialog: a report that cannot show its next page preserves the complete report",
            opened && paged && !popup.Open && closed == 2 && BoardPanel.LastFallback == report,
            "the fallback must preserve every page, not just the one that failed");

        popup.Show("Native story", new Button[0], "story");
        bool cancelled = BoardPanel.Show(report, "Report", close);
        DecisionPanel.Reset();
        check("Native dialog: intentional reset discards a report without reporting a display failure",
            cancelled && popup.Open && closed == 3 && BoardPanel.LastFallback.Length == 0,
            "reset should release the report and leave the original game window alone");
        popup.ResetPopup();
    }

    private static void MainMenuNotice(Popup popup, Action<string, bool, string> check)
    {
        FieldInfo bound = typeof(NativePanelInject).GetField("_bound", Static);
        bool oldBound = (bool)bound.GetValue(null);
        bool oldStarted = ZenjectExtensions.Installers.GameInitializer.IsGameStarted;
        try
        {
            DecisionPanel.Reset();
            NetMenus.Close();
            bound.SetValue(null, true);
            ZenjectExtensions.Installers.GameInitializer.IsGameStarted = false;
            NetPatches.PushNotice("Main menu connection failure", 15f);
            check("Native dialog: installed clock hooks cannot hide an important main-menu notice",
                popup.Open && popup.Body.Contains("Main menu connection failure"),
                "an installed hook does not mean the in-game clock is visible on the title screen");
        }
        finally
        {
            DecisionPanel.Reset();
            bound.SetValue(null, oldBound);
            ZenjectExtensions.Installers.GameInitializer.IsGameStarted = oldStarted;
        }
    }

    private static void NoticeOwners(Popup popup, Action<string, bool, string> check)
    {
        FieldInfo diagOpen = typeof(NetPatches).GetField("_diagOpen", Static);
        FieldInfo endingOpen = typeof(NetPatches).GetField("_endingOpen", Static);
        MethodInfo openDiagnostics = typeof(NetPatches).GetMethod("ToggleDiag", Static);
        FieldInfo booted = typeof(Telemetry).GetField("_booted", Static);
        FieldInfo enabled = typeof(Telemetry).GetField("_enabled", Static);
        object oldDiag = diagOpen.GetValue(null), oldEnding = endingOpen.GetValue(null);
        object oldBoot = booted.GetValue(null), oldEnabled = enabled.GetValue(null);
        float oldDelta = UnityEngine.Time.unscaledDeltaTime;
        bool oldGame = ZenjectExtensions.Installers.GameInitializer.IsGameStarted;
        var savedNotice = new Dictionary<FieldInfo, object>();
        foreach (string field in new[] { "_elapsed", "_done", "_showing" })
        {
            FieldInfo info = typeof(TelemetryNotice).GetField(field, Static);
            savedNotice.Add(info, info.GetValue(null));
        }
        try
        {
            diagOpen.SetValue(null, false);
            endingOpen.SetValue(null, false);
            openDiagnostics.Invoke(null, null);
            bool opened = popup.Open && (bool)diagOpen.GetValue(null);
            popup.ResetPopup();
            DecisionPanel.Tick();
            bool released = !(bool)diagOpen.GetValue(null);
            openDiagnostics.Invoke(null, null);
            check("Native dialog: the self-check entry reopens after its window is dismissed externally",
                opened && released && popup.Open && (bool)diagOpen.GetValue(null),
                "abandoning an old native window cannot lock subsequent self-check requests");
            DecisionPanel.Reset();

            TelemetryNotice.ResetForTests();
            booted.SetValue(null, true);
            enabled.SetValue(null, true);
            ZenjectExtensions.Installers.GameInitializer.IsGameStarted = false;
            UnityEngine.Time.unscaledDeltaTime = 3f;
            UnityEngine.Time.unscaledTime = Math.Max(UnityEngine.Time.unscaledTime, MenuInject.MenuAwakeAt + 3f);
            TelemetryNotice.Tick();
            bool pending = popup.Open && TelemetryNotice.Pending;
            DecisionPanel.Reset();
            check("Native dialog: a discarded telemetry notice cannot block the update prompt",
                pending && !TelemetryNotice.Pending && !popup.Open,
                "the updater waits only while its preceding native notice is pending");
        }
        finally
        {
            DecisionPanel.Reset();
            diagOpen.SetValue(null, oldDiag);
            endingOpen.SetValue(null, oldEnding);
            booted.SetValue(null, oldBoot);
            enabled.SetValue(null, oldEnabled);
            foreach (var saved in savedNotice) saved.Key.SetValue(null, saved.Value);
            UnityEngine.Time.unscaledDeltaTime = oldDelta;
            ZenjectExtensions.Installers.GameInitializer.IsGameStarted = oldGame;
        }
    }

    private static void Set(string field, object value)
    { typeof(DecisionPanel).GetField(field, Static).SetValue(null, value); }
}
