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
        public int Attempts;
        public int QueueCount { get; private set; }
        public bool IsLockedOrHasActivePopup() { return Open; }
        public void Show(string text, Button[] buttons, string label)
        {
            Attempts++;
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
    private sealed class HeadquarterBuilding { public bool IsHq { get { return true; } } }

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
            SaveFailureDelivery(popup, check);
            HeadquartersFailureDelivery(popup, check);
            HeadquartersMirrorRecovery(popup, check);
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

    private static void SaveFailureDelivery(Popup popup, Action<string, bool, string> check)
    {
        Type persistence = typeof(GameplayPersistence);
        FieldInfo pending = persistence.GetField("_pendingSaveError", Static);
        FieldInfo config = persistence.GetField("_config", Static);
        FieldInfo startedField = persistence.GetField("_gameStartedField", Static);
        object oldPending = pending.GetValue(null), oldConfig = config.GetValue(null), oldStarted = startedField.GetValue(null);
        MethodInfo report = persistence.GetMethod("ReportSaveFailure", Static);
        var queue = (System.Collections.IList)typeof(DecisionPanel).GetField("Deferred", Static).GetValue(null);
        Action failSave = () => report.Invoke(null, new object[] { "probe sidecar write failure" });
        try
        {
            DecisionPanel.Reset(); config.SetValue(null, null); startedField.SetValue(null, null);
            pending.SetValue(null, null);
            popup.Show("Original story", new Button[0], "story");
            failSave(); GameplayPersistence.Tick(); GameplayPersistence.Tick();
            check("Native dialog: a queued save failure remains pending without duplicate windows",
                pending.GetValue(null) != null && queue.Count == 1 && popup.Body == "Original story",
                "accepting a queue item is not a player acknowledgment");
            popup.ResetPopup();
            for (int i = 0; i < 3; i++)
            { UnityEngine.Time.unscaledTime += 3f; popup.FailNext = true; DecisionPanel.Tick(); }
            popup.FailNext = false; UnityEngine.Time.unscaledTime += 6f;
            GameplayPersistence.Tick(); DecisionPanel.Tick();
            check("Native dialog: an exhausted queued save warning can recover its original explanation",
                popup.Open && popup.Body.Contains("未完整保存") && popup.Body.Contains("重新保存"),
                "the full save warning must survive the native queue retry failure");
            bool acknowledged = popup.Press("知道了");
            UnityEngine.Time.unscaledTime += 6f; GameplayPersistence.Tick();
            check("Native dialog: acknowledging a save warning ends its delivery exactly once",
                acknowledged && pending.GetValue(null) == null && !popup.Open,
                "a confirmed warning must not return on later ticks");

            DecisionPanel.Reset(); failSave();
            int attempts = popup.Attempts;
            for (int i = 0; i < 5; i++)
            { UnityEngine.Time.unscaledTime += 6f; popup.FailNext = true; GameplayPersistence.Tick(); }
            check("Native dialog: automatic save warning delivery keeps its three-attempt bound",
                popup.Attempts - attempts == 3 && pending.GetValue(null) != null,
                "automatic retries stay bounded while the unread explanation remains available");
            popup.FailNext = false; ModActionHub.Show();
            bool reviewed = popup.Press("查看未保存警告");
            check("Native dialog: an unread save warning is recoverable from Mod actions after automatic retries end",
                reviewed && popup.Open && popup.Body.Contains("未完整保存"),
                "the recovery action displays the full warning after native UI becomes available");
            popup.Press("知道了"); DecisionPanel.Reset();

            popup.Show("Original story", new Button[0], "story");
            failSave(); GameplayPersistence.Tick();
            pending.SetValue(null, null); // The existing successful-save path retires this exact pointer.
            popup.ResetPopup(); DecisionPanel.Tick();
            check("Native dialog: a queued save warning retired by success cannot appear later",
                !popup.Open && queue.Count == 0, "completed recovery cancels only the obsolete warning");
            DecisionPanel.Reset();

            popup.Show("Original story", new Button[0], "story");
            failSave(); GameplayPersistence.Tick();
            GameplayPersistence.ResetSession(); popup.ResetPopup(); DecisionPanel.Tick();
            check("Native dialog: a new world cancels its predecessor's queued save warning",
                !popup.Open && pending.GetValue(null) == null && queue.Count == 0,
                "world changes must retire both delivery state and the accepted queue item");
            DecisionPanel.Reset();

            popup.Show("Original story", new Button[0], "story");
            failSave(); GameplayPersistence.Tick();
            failSave(); object newer = pending.GetValue(null); GameplayPersistence.Tick();
            popup.ResetPopup(); DecisionPanel.Tick(); DecisionPanel.Tick();
            check("Native dialog: superseding a save warning cannot discard its replacement",
                popup.Open && ReferenceEquals(pending.GetValue(null), newer) && queue.Count == 0,
                "obsolete callbacks may not clear or revive another save attempt");
            Button oldButton = popup.Find("知道了");
            failSave(); object newest = pending.GetValue(null);
            popup.ResetPopup(); DecisionPanel.Tick(); oldButton?.Click();
            check("Native dialog: a stale save acknowledgment cannot clear a newer failure",
                newest != null && ReferenceEquals(pending.GetValue(null), newest), "notice ownership is checked on completion");
            DecisionPanel.Reset();

            failSave(); GameplayPersistence.Tick();
            pending.SetValue(null, null); DecisionPanel.Tick();
            check("Native dialog: a visible save warning retired by success closes its own native window",
                !popup.Open, "obsolete errors must not remain visible after complete recovery");
            DecisionPanel.Reset();
            failSave(); GameplayPersistence.Tick();
            popup.ResetPopup(); popup.Show("New native story", new Button[0], "story");
            pending.SetValue(null, null); DecisionPanel.Tick();
            check("Native dialog: retiring a save warning cannot close a native story that replaced it",
                popup.Open && popup.Body == "New native story",
                "cancellation must be scoped to the warning's own native view");
            popup.ResetPopup();
        }
        finally
        {
            DecisionPanel.Reset(); pending.SetValue(null, oldPending);
            config.SetValue(null, oldConfig); startedField.SetValue(null, oldStarted);
            ModPackHud.SetNetLine("");
        }
    }

    private static void HeadquartersFailureDelivery(Popup popup, Action<string, bool, string> check)
    {
        Type type = typeof(NetHeadquarters);
        var saved = type.GetFields(Static | BindingFlags.Public)
            .Where(field => !field.IsLiteral && !field.IsInitOnly).ToDictionary(field => field, field => field.GetValue(null));
        MethodInfo failure = type.GetMethod("ReportFailure", Static);
        MethodInfo recovered = type.GetMethod("ClearFailure", Static);
        Action<string> report = message => failure.Invoke(null, new object[] { message });
        try
        {
            DecisionPanel.Reset();
            type.GetField("_controller", Static).SetValue(null, null);
            type.GetField("_failureCanvas", Static).SetValue(null, null);
            NetHeadquarters.GuestMode = () => true;
            popup.Show("Native story", new Button[0], "story");
            report("总部暂未绑定，请重试。");
            recovered.Invoke(null, null);
            DecisionPanel.Tick();
            bool keptStory = popup.Open && popup.Body == "Native story";
            popup.ResetPopup(); DecisionPanel.Tick();
            check("Native dialog: recovered headquarters cannot show its obsolete queued error",
                keptStory && !popup.Open, "successful HQ binding retires only its own stale notice");
            DecisionPanel.Reset();

            report("总部错误仍可见。");
            bool opened = popup.Open;
            recovered.Invoke(null, null); DecisionPanel.Tick();
            check("Native dialog: headquarters recovery dismisses its obsolete visible error",
                opened && !popup.Open, "a recovered HQ must not keep offering a misleading retry");
            DecisionPanel.Reset();

            popup.Show("Another native story", new Button[0], "story");
            report("旧房间总部尚未就绪。");
            NetHeadquarters.Reset();
            popup.ResetPopup(); DecisionPanel.Tick();
            check("Native dialog: leaving a room cancels its queued headquarters failure",
                !popup.Open, "the old retry window must not spill into the next room");
        }
        finally
        {
            DecisionPanel.Reset();
            recovered.Invoke(null, null);
            foreach (var field in saved) field.Key.SetValue(null, field.Value);
        }
    }

    private static void HeadquartersMirrorRecovery(Popup popup, Action<string, bool, string> check)
    {
        Type type = typeof(NetHeadquarters);
        var saved = new[] { type, typeof(NetBases) }.SelectMany(owner => owner.GetFields(Static | BindingFlags.Public))
            .Where(field => !field.IsLiteral && !field.IsInitOnly).ToDictionary(field => field, field => field.GetValue(null));
        var bases = (List<NetBases.Base>)typeof(NetBases).GetField("Bases", Static).GetValue(null);
        var oldBases = new List<NetBases.Base>(bases);
        var resolved = (Dictionary<Type, object>)typeof(GameBridge).GetField("Resolved", Static).GetValue(null);
        var resolvedAt = (Dictionary<Type, float>)typeof(GameBridge).GetField("ResolvedAt", Static).GetValue(null);
        var oldResolved = new Dictionary<Type, object>(resolved);
        var oldTimes = new Dictionary<Type, float>(resolvedAt);
        var oldEconomy = NetEconomy.Active;
        float oldTime = UnityEngine.Time.unscaledTime;
        try
        {
            DecisionPanel.Reset();
            type.GetField("_controller", Static).SetValue(null, null);
            type.GetField("_failureCanvas", Static).SetValue(null, null);
            type.GetField("_selecting", Static).SetValue(null, false);
            type.GetField("_presentationCaptured", Static).SetValue(null, false);
            NetHeadquarters.Reset(); NetBases.Reset();
            NetHeadquarters.GuestMode = () => true; NetHeadquarters.HostMode = () => false;
            NetHeadquarters.MySeat = () => "ui-local-mirror"; NetEconomy.Active = () => false;
            var local = new HeadquarterBuilding();
            var native = new Controllers.HqController { MainHq = local };
            var buildings = new Controllers.BuildingsController { Buildings = new object[0] };
            NetBases.Register("ui-mirror-local", "ui-local-mirror", 0, 0, local);
            var remote = NetBases.Register("ui-mirror-missing", "ui-remote-mirror", 10, 10, null);
            NetHeadquarters.WorldReady(); NetHeadquarters.RosterReceived();
            type.GetField("_mirrorAttempts", Static).SetValue(null, 9);
            type.GetField("_homeRevision", Static).SetValue(null, NetBases.Revision);
            Action tick = () =>
            {
                resolved[typeof(Controllers.HqController)] = native;
                resolvedAt[typeof(Controllers.HqController)] = UnityEngine.Time.unscaledTime;
                resolved[typeof(Controllers.BuildingsController)] = buildings;
                resolvedAt[typeof(Controllers.BuildingsController)] = UnityEngine.Time.unscaledTime;
                NetHeadquarters.Tick(); DecisionPanel.Tick();
            };
            tick();
            bool reported = popup.Open && popup.Body.Contains("基地还没同步完整");
            UnityEngine.Time.unscaledTime += 1.1f; tick();
            check("Native dialog: a healthy local HQ cannot dismiss an unresolved remote mirror failure",
                reported && popup.Open && popup.Body.Contains("基地还没同步完整")
                    && ModPackHud.AvailableActions().Any(action => action.Key == "重新打开总部选择"),
                "a different successful stage cannot retire the exhausted mirror's recovery path");
            remote.Structure = new HeadquarterBuilding();
            NetHeadquarters.RosterReceived(); tick();
            check("Native dialog: the remote mirror warning closes only when the mirror really recovers",
                !popup.Open && !ModPackHud.AvailableActions().Any(action => action.Key == "重新打开总部选择"),
                "production Tick observes both native mirrors ready before retiring that error");
        }
        finally
        {
            DecisionPanel.Reset();
            type.GetMethod("ClearFailure", Static).Invoke(null, null);
            foreach (var field in saved) field.Key.SetValue(null, field.Value);
            bases.Clear(); bases.AddRange(oldBases); NetEconomy.Active = oldEconomy;
            resolved.Clear(); foreach (var entry in oldResolved) resolved.Add(entry.Key, entry.Value);
            resolvedAt.Clear(); foreach (var entry in oldTimes) resolvedAt.Add(entry.Key, entry.Value);
            UnityEngine.Time.unscaledTime = oldTime;
        }
    }

    private static void Set(string field, object value)
    { typeof(DecisionPanel).GetField(field, Static).SetValue(null, value); }
}
