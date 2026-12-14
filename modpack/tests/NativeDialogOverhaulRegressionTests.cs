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

    private sealed class PauseKeyboard
    {
        private readonly Popup _decisionPopupController;
        public bool Cancel;
        public PauseKeyboard(Popup popup) { _decisionPopupController = popup; }
        private bool IsCancelAction() { return Cancel; }
    }

    public sealed class Popup
    {
        public sealed class DecisionButton
        {
            public readonly UiArtAuditRegressionTests.Button button = new UiArtAuditRegressionTests.Button();
            public DecisionButton(Button settings, Action reset)
            {
                button.onClick.AddListener(reset);
                button.onClick.AddListener(settings.Click);
            }
        }
        public sealed class Window { public readonly List<DecisionButton> _buttons = new List<DecisionButton>(); }
        public readonly Window decisionPopupWindow = new Window();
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
            decisionPopupWindow._buttons.Clear();
            foreach (Button settings in buttons) decisionPopupWindow._buttons.Add(new DecisionButton(settings, ResetPopup));
            CurrentContainerLabel = label;
            Open = true;
        }
        public void ResetPopup() { Open = false; }
        public void ClearReferences() { decisionPopupWindow._buttons.Clear(); Buttons = new Button[0]; }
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
    private sealed class RecoveryCanvas
    {
        public bool Open;
        public Button Retry, Close;
        public void Setup(string text, Button retry, Button close)
        { Open = true; Retry = retry; Close = close; }
        public void Clear() { Open = false; }
    }
    private sealed class RecoverySetter
    {
        public readonly RecoveryCanvas _hqSelectionCanvas = new RecoveryCanvas();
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
            SceneLifecycle(popup, check);
            RecoverySceneLifecycle(popup, check);
            SceneMenuLifecycle(popup, check);
            ReportFallback(popup, check);
            MainMenuNotice(popup, check);
            NoticeOwners(popup, check);
            StartupNoticeBoundaries(popup, check);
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

    private static void SceneLifecycle(Popup popup, Action<string, bool, string> check)
    {
        bool oldSwitching = ZenjectExtensions.Installers.ScenesManager.IsSceneSwitching;
        float oldTime = UnityEngine.Time.unscaledTime;
        try
        {
            DecisionPanel.Reset();
            int acknowledged = 0, discarded = 0;
            DecisionPanel.ShowMessage("旧场景中的联机提示", "联机提示", "知道了", () => acknowledged++, () => discarded++);
            Button oldButton = popup.Find("知道了");
            popup.ClearReferences(); DecisionPanel.Tick(); oldButton?.Click();
            check("Native dialog: native reference clearing cannot strand a buttonless Mod modal",
                !popup.Open && !DecisionPanel.InputBlocked && acknowledged == 0 && discarded == 1,
                "only a live player acknowledgment can run OnOk; a dead modal must release input");
            DecisionPanel.Reset(); popup.ResetPopup();

            int closed = 0, commands = 0;
            DecisionPanel.ShowActions("旧房间操作", "房间操作",
                new List<KeyValuePair<string, Action>> { new KeyValuePair<string, Action>("执行", () => commands++) },
                () => closed++);
            oldButton = popup.Find("执行"); popup.ClearReferences(); DecisionPanel.Tick(); oldButton?.Click();
            check("Native dialog: cleared action windows release their owner without executing stale commands",
                !popup.Open && closed == 1 && commands == 0, "a dead action menu must release its UI owner exactly once");
            DecisionPanel.Reset(); popup.ResetPopup();

            popup.Show("原版剧情", new Button[0], "story");
            bool queued = DecisionPanel.ShowMessage("旧场景排队提示", "旧提示", "知道了", null, () => discarded++);
            ZenjectExtensions.Installers.ScenesManager.IsSceneSwitching = true; DecisionPanel.Tick();
            check("Native dialog: scene change retires queued Mod notices while preserving the native story",
                queued && popup.Open && popup.CurrentContainerLabel == "story" && discarded == 2,
                "scene cleanup is scoped to Mod-owned views and notices");
            popup.ResetPopup(); ZenjectExtensions.Installers.ScenesManager.IsSceneSwitching = false; DecisionPanel.Tick();
            check("Native dialog: old-scene deferred notices cannot reappear over the new world",
                !popup.Open, "accepted notices expire with their scene instead of leaking into another map");

            int resolved = 0;
            DecisionPanel.Push(new Decision { Id = "scene-pending", Title = "尚未作出的决定",
                Options = { new DecisionOption { Label = "同意", Resolve = () => resolved++ } } });
            DecisionPanel.Tick();
            ZenjectExtensions.Installers.ScenesManager.IsSceneSwitching = true;
            popup.ClearReferences(); DecisionPanel.Tick();
            bool held = !popup.Open && DecisionPanel.Pending == 1 && resolved == 0;
            ZenjectExtensions.Installers.ScenesManager.IsSceneSwitching = false; DecisionPanel.Tick();
            check("Native dialog: scene cleanup preserves a gameplay decision without answering or reopening during loading",
                held && popup.Open && DecisionPanel.Pending == 1 && resolved == 0,
                "the owning gameplay system still controls whether its pending decision survives a world change");
            DecisionPanel.Reset();

            NetMenus.Close();
            bool oldStarted = ZenjectExtensions.Installers.GameInitializer.IsGameStarted;
            ZenjectExtensions.Installers.GameInitializer.IsGameStarted = false;
            NetPatches.PushNotice("本次连接错误", 15f);
            bool visible = popup.Open;
            UnityEngine.Time.unscaledTime += 16f; DecisionPanel.Tick();
            check("Native dialog: temporary connection notices retire their visible modal when their lifetime ends",
                visible && !popup.Open, "expiring the status line must also retire its native fallback");
            DecisionPanel.Reset(); popup.ResetPopup();
            DecisionPanel.ShowMessage("Mod message", "Shared heading", "知道了", null);
            popup.ResetPopup();
            popup.Show("Native message with the same heading", new[] { new Button { Text = "Native choice" } }, "Shared heading");
            DecisionPanel.Tick(); DecisionPanel.Reset();
            check("Native dialog: native button identity preserves a replacing story even when its heading is identical",
                popup.Open && popup.Body == "Native message with the same heading",
                "matching container labels alone do not prove ownership of the current native controls");
            popup.ResetPopup();
            bool reopened = false;
            DecisionPanel.ShowMessage("连接前的旧提示", "旧提示", "知道了", null,
                () => reopened = DecisionPanel.ShowMessage("过期回调重新打开的提示", "过期提示", "知道了", null));
            DecisionPanel.OnSceneChanging();
            check("Native dialog: scene-retirement callbacks cannot reopen another old-scene modal",
                !reopened && !popup.Open,
                "the explicit pre-load boundary must reject reentrant presentation before the native transition flag is set");
            DecisionPanel.Reset(); popup.ResetPopup();
            ZenjectExtensions.Installers.GameInitializer.IsGameStarted = oldStarted;
        }
        finally
        {
            DecisionPanel.Reset();
            ZenjectExtensions.Installers.ScenesManager.IsSceneSwitching = oldSwitching;
            UnityEngine.Time.unscaledTime = oldTime;
        }
    }

    private static void RecoverySceneLifecycle(Popup popup, Action<string, bool, string> check)
    {
        var types = (Dictionary<string, Type>)typeof(ReflectionUtil).GetField("Resolved", Static).GetValue(null);
        var oldTypes = new Dictionary<string, Type>(types);
        FieldInfo assemblyCount = typeof(ReflectionUtil).GetField("_assemblyCount", Static);
        object oldCount = assemblyCount.GetValue(null);
        var resolved = (Dictionary<Type, object>)typeof(GameBridge).GetField("Resolved", Static).GetValue(null);
        var times = (Dictionary<Type, float>)typeof(GameBridge).GetField("ResolvedAt", Static).GetValue(null);
        var oldResolved = new Dictionary<Type, object>(resolved);
        var oldTimes = new Dictionary<Type, float>(times);
        FieldInfo selecting = typeof(NetHeadquarters).GetField("_selecting", Static);
        object oldSelecting = selecting.GetValue(null);
        bool started = ZenjectExtensions.Installers.GameInitializer.IsGameStarted;
        bool switching = ZenjectExtensions.Installers.ScenesManager.IsSceneSwitching;
        try
        {
            DecisionPanel.Reset(); popup.ResetPopup();
            ZenjectExtensions.Installers.GameInitializer.IsGameStarted = true;
            ZenjectExtensions.Installers.ScenesManager.IsSceneSwitching = false;
            selecting.SetValue(null, false);
            assemblyCount.SetValue(null, AppDomain.CurrentDomain.GetAssemblies().Length);
            types["Controllers.HqSetterController"] = typeof(RecoverySetter);
            var setter = new RecoverySetter();
            resolved[typeof(RecoverySetter)] = setter;
            times[typeof(RecoverySetter)] = UnityEngine.Time.unscaledTime;
            int answered = 0, cancelled = 0, expired = 0;
            var decision = new Decision { Id = "scene-recovery", Title = "待恢复的同一决定",
                OnCancel = () => cancelled++, OnExpire = () => expired++,
                Options = { new DecisionOption { Label = "同意", Resolve = () => answered++ } } };
            popup.FailNext = true;
            DecisionPanel.Push(decision); DecisionPanel.Tick();
            RecoveryCanvas canvas = setter._hqSelectionCanvas;
            Action oldRetry = canvas.Retry == null ? null : canvas.Retry.Click;
            Action oldClose = canvas.Close == null ? null : canvas.Close.Click;
            check("Native dialog: shared-popup failure really opens the separate HQ recovery canvas",
                canvas.Open && !popup.Open && oldRetry != null && oldClose != null
                    && ReferenceEquals(DecisionPanel.Current, decision),
                "the scene regression must exercise Show's real fallback instead of assigning recovery state");

            ZenjectExtensions.Installers.ScenesManager.IsSceneSwitching = true;
            DecisionPanel.Tick();
            check("Native dialog: scene retirement clears a fallback-only recovery view without settling its decision",
                !canvas.Open && ReferenceEquals(DecisionPanel.Current, decision) && DecisionPanel.Pending == 1
                    && answered == 0 && cancelled == 0 && expired == 0
                    && !ModPackHud.AvailableActions().Any(action => action.Key == "重试打开决定" || action.Key == "关闭未显示的决定"),
                "scene-bound recovery controls retire while gameplay ownership remains unchanged");
            oldClose?.Invoke(); oldRetry?.Invoke(); DecisionPanel.Tick();
            check("Native dialog: retired recovery buttons cannot cancel or reopen a decision while loading",
                !canvas.Open && !popup.Open && ReferenceEquals(DecisionPanel.Current, decision)
                    && answered == 0 && cancelled == 0 && expired == 0,
                "retired recovery actions have no player intent in the next scene");

            ZenjectExtensions.Installers.ScenesManager.IsSceneSwitching = false;
            DecisionPanel.Tick();
            bool restored = popup.Open && popup.Body.Contains("待恢复的同一决定")
                && ReferenceEquals(DecisionPanel.Current, decision) && !canvas.Open;
            popup.Press("同意");
            check("Native dialog: a fallback decision resumes after loading and settles only on its new live button",
                restored && answered == 1 && cancelled == 0 && expired == 0 && DecisionPanel.Pending == 0,
                "returning to SceneReady recreates the unanswered decision without resolving it during cleanup");
        }
        finally
        {
            DecisionPanel.Reset(); popup.ResetPopup(); popup.FailNext = false;
            types.Clear(); foreach (var entry in oldTypes) types.Add(entry.Key, entry.Value);
            assemblyCount.SetValue(null, oldCount);
            resolved.Clear(); foreach (var entry in oldResolved) resolved.Add(entry.Key, entry.Value);
            times.Clear(); foreach (var entry in oldTimes) times.Add(entry.Key, entry.Value);
            selecting.SetValue(null, oldSelecting);
            ZenjectExtensions.Installers.GameInitializer.IsGameStarted = started;
            ZenjectExtensions.Installers.ScenesManager.IsSceneSwitching = switching;
        }
    }

    private static void SceneMenuLifecycle(Popup popup, Action<string, bool, string> check)
    {
        Type[] owners = { typeof(NetMenus), typeof(NativeMount), typeof(NativeMessageEntry) };
        var fields = owners.SelectMany(type => type.GetFields(Static | BindingFlags.Public))
            .Where(field => !field.IsLiteral && !field.IsInitOnly).ToDictionary(field => field, field => field.GetValue(null));
        var lists = owners.SelectMany(type => type.GetFields(Static | BindingFlags.Public)).Where(field => field.IsInitOnly)
            .Select(field => field.GetValue(null)).OfType<System.Collections.IList>()
            .ToDictionary(list => list, list => list.Cast<object>().ToArray());
        var maps = owners.SelectMany(type => type.GetFields(Static | BindingFlags.Public)).Where(field => field.IsInitOnly)
            .Select(field => field.GetValue(null)).OfType<System.Collections.IDictionary>()
            .ToDictionary(map => map, map => map.Cast<System.Collections.DictionaryEntry>().ToArray());
        var objects = UiArtAuditRegressionTests.UiGo.All.ToArray();
        bool started = ZenjectExtensions.Installers.GameInitializer.IsGameStarted;
        bool switching = ZenjectExtensions.Installers.ScenesManager.IsSceneSwitching;
        try
        {
            DecisionPanel.Reset(); popup.ResetPopup();
            typeof(NetMenus).GetField("_root", Static).SetValue(null, null);
            NetMenus.ResetRoom(); NativeMount.Reset(); UiArtAuditRegressionTests.UiGo.All.Clear();
            ZenjectExtensions.Installers.GameInitializer.IsGameStarted = true;
            ZenjectExtensions.Installers.ScenesManager.IsSceneSwitching = false;
            typeof(UiArtAuditRegressionTests).GetMethod("Bind", Static).Invoke(null, new object[] { typeof(NetMenus) });
            typeof(NetMenus).GetField("_bound", Static).SetValue(null, true);
            UiArtAuditRegressionTests.RememberPauseMenu();
            NetMenus.SessionActive = () => false; NetMenus.Hosting = () => false; NetMenus.ConnectionPending = () => false;
            NetMenus.Open();
            int executed = 0;
            typeof(NetMenus).GetMethod("Confirm", Static).Invoke(null,
                new object[] { "确认操作", "切场景前尚未执行的房间操作", (Action)(() => executed++), true });
            Button retired = popup.Find("确认操作");
            check("Native dialog: a native room confirmation closes its owner until the player decides",
                popup.Open && !NetMenus.PanelOpen && retired != null && executed == 0,
                "the fixture uses the real Confirm, ShowActions and room-panel ownership path");
            DecisionPanel.OnSceneChanging(); retired?.Click();
            check("Native dialog: pre-load confirmation cleanup cannot reopen its old room panel",
                !popup.Open && !NetMenus.PanelOpen && executed == 0
                    && !ZenjectExtensions.Installers.ScenesManager.IsSceneSwitching,
                "discard must release the owner without treating scene retirement as a return command");

            NetMenus.Close(); ZenjectExtensions.Installers.ScenesManager.IsSceneSwitching = true;
            NetMenus.Open();
            check("Native dialog: room panels cannot open while the native scene is loading",
                !NetMenus.PanelOpen, "both retained panels and new panels wait for SceneReady");
            NetMenus.Close(); ZenjectExtensions.Installers.ScenesManager.IsSceneSwitching = false;
            NetMenus.Open();
            check("Native dialog: a room panel remains available when the scene becomes interactive again",
                NetMenus.PanelOpen, "scene retirement must not permanently disable the ordinary menu entry");
        }
        finally
        {
            DecisionPanel.Reset(); popup.ResetPopup(); NetMenus.ResetRoom();
            foreach (var entry in fields) entry.Key.SetValue(null, entry.Value);
            foreach (var entry in lists)
                if (entry.Key.IsFixedSize) for (int i = 0; i < entry.Value.Length; i++) entry.Key[i] = entry.Value[i];
                else { entry.Key.Clear(); foreach (object value in entry.Value) entry.Key.Add(value); }
            foreach (var entry in maps) { entry.Key.Clear(); foreach (var value in entry.Value) entry.Key.Add(value.Key, value.Value); }
            UiArtAuditRegressionTests.UiGo.All.Clear(); UiArtAuditRegressionTests.UiGo.All.AddRange(objects);
            ZenjectExtensions.Installers.GameInitializer.IsGameStarted = started;
            ZenjectExtensions.Installers.ScenesManager.IsSceneSwitching = switching;
        }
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

        var keyboard = new PauseKeyboard(popup);
        int commands = 0, cancelled = 0;
        var choices = new List<KeyValuePair<string, Action>> { new KeyValuePair<string, Action>("Execute", () => commands++) };
        DecisionPanel.ShowActions("Confirm a command", "Confirmation", choices, () => cancelled++);
        Button cancel = popup.Buttons.SingleOrDefault(button => button.InputType == Input.Cancel);
        DecisionPanel.PauseKeyboardPostfix(keyboard);
        DecisionPanel.PauseKeyboardPostfix(new PauseKeyboard(new Popup()) { Cancel = true });
        check("Native dialog: a pause confirmation ignores idle input and another controller's cancel",
            popup.Open && cancelled == 0 && commands == 0, "only the active controller's cancel input belongs to this view");
        keyboard.Cancel = true;
        DecisionPanel.PauseKeyboardPostfix(keyboard);
        DecisionPanel.PauseKeyboardPostfix(keyboard);
        check("Native dialog: native Escape cancels an action confirmation and restores its owner once",
            cancel != null && cancelled == 1 && commands == 0 && !popup.Open,
            "having an on-close callback must not disable the safe native cancel shortcut");
        DecisionPanel.ShowLiveActions(() => "Detail", "Trade", () => choices,
            () => DecisionPanel.ShowActions("Parent", "Offers", choices, () => cancelled++));
        DecisionPanel.PauseKeyboardPostfix(keyboard);
        check("Native dialog: cancelling a live detail returns to its parent without closing both",
            popup.Open && popup.CurrentContainerLabel == "Offers" && cancelled == 1 && commands == 0,
            "the parent owns the next input after its native child closes");
        DecisionPanel.PauseKeyboardPostfix(keyboard);
        check("Native dialog: the newly opened parent can still be cancelled",
            !popup.Open && cancelled == 2 && commands == 0, "the previous callback cannot clear a new view's bindings");
        DecisionPanel.ShowActions("Mod confirmation", "Confirmation", choices, () => cancelled++);
        popup.ResetPopup();
        popup.Show("Original game", new[] { new Button { Text = "Proceed" }, new Button { Text = "Back" } }, "Confirmation");
        DecisionPanel.PauseKeyboardPostfix(keyboard);
        check("Native dialog: pause cancel leaves a same-title vanilla replacement untouched",
            popup.Open && cancelled == 2 && commands == 0, "only the original native button instances prove ownership");
        DecisionPanel.Reset();
        popup.ResetPopup();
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

    private static void StartupNoticeBoundaries(Popup popup, Action<string, bool, string> check)
    {
        var saved = new Dictionary<FieldInfo, object>();
        foreach (Type type in new[] { typeof(AutoUpdate), typeof(TelemetryNotice), typeof(Telemetry) })
            foreach (FieldInfo field in type.GetFields(Static | BindingFlags.Public))
                if (!field.IsLiteral && !field.IsInitOnly) saved[field] = field.GetValue(null);
        bool started = ZenjectExtensions.Installers.GameInitializer.IsGameStarted;
        bool switching = ZenjectExtensions.Installers.ScenesManager.IsSceneSwitching;
        bool main = ZenjectExtensions.Installers.ScenesManager.IsMainSceneActive;
        float time = UnityEngine.Time.unscaledTime, delta = UnityEngine.Time.unscaledDeltaTime;
        Action<Type, string, object> set = (type, name, value) => type.GetField(name, Static).SetValue(null, value);
        try
        {
            DecisionPanel.Reset(); popup.ResetPopup(); TelemetryNotice.ResetForTests();
            ZenjectExtensions.Installers.GameInitializer.IsGameStarted = false;
            ZenjectExtensions.Installers.ScenesManager.IsSceneSwitching = false;
            ZenjectExtensions.Installers.ScenesManager.IsMainSceneActive = false;
            set(typeof(AutoUpdate), "_booted", true); set(typeof(AutoUpdate), "_enabled", true);
            set(typeof(AutoUpdate), "_checked", true); set(typeof(AutoUpdate), "_state", 1);
            set(typeof(AutoUpdate), "_offerTried", false); set(typeof(AutoUpdate), "_wasInGame", false);
            set(typeof(AutoUpdate), "_remote", "9.9.9");
            AutoUpdate.Tick();
            check("Native dialog: a loading game scene cannot queue a main-menu update offer",
                DecisionPanel.Pending == 0 && !(bool)typeof(AutoUpdate).GetField("_offerTried", Static).GetValue(null),
                "GameStarted=false also covers map generation; only the actual Main scene may offer an update");
            DecisionPanel.Reset(); set(typeof(AutoUpdate), "_offerTried", false);

            set(typeof(Telemetry), "_booted", true); set(typeof(Telemetry), "_enabled", true);
            UnityEngine.Time.unscaledDeltaTime = 3f;
            UnityEngine.Time.unscaledTime = Math.Max(time, MenuInject.MenuAwakeAt + 3f);
            TelemetryNotice.Tick();
            check("Native dialog: a loading game scene cannot consume or show its startup notice",
                !popup.Open && !TelemetryNotice.Pending
                    && !(bool)typeof(TelemetryNotice).GetField("_done", Static).GetValue(null),
                "an invisible loading-stage attempt must not count as the launch notice");
            DecisionPanel.Reset(); popup.ResetPopup(); TelemetryNotice.ResetForTests();

            ZenjectExtensions.Installers.ScenesManager.IsMainSceneActive = true;
            TelemetryNotice.Tick();
            bool startup = popup.Open && TelemetryNotice.Pending;
            popup.Press("我知道了"); AutoUpdate.Tick(); DecisionPanel.Tick();
            check("Native dialog: startup disclosure and update offer still appear in order on the real main menu",
                startup && popup.Open && DecisionPanel.Current != null && DecisionPanel.Current.Id.StartsWith("update_"),
                "deferral must preserve the player's ordinary main-menu notifications");
            ZenjectExtensions.Installers.ScenesManager.IsMainSceneActive = false;
            AutoUpdate.Tick(); DecisionPanel.Tick();
            check("Native dialog: leaving the main scene retires an already queued or visible update decision",
                !popup.Open && DecisionPanel.Pending == 0,
                "a main-menu offer must not follow the guest into HQ selection");
        }
        finally
        {
            DecisionPanel.Reset(); popup.ResetPopup();
            foreach (var entry in saved) entry.Key.SetValue(null, entry.Value);
            ZenjectExtensions.Installers.GameInitializer.IsGameStarted = started;
            ZenjectExtensions.Installers.ScenesManager.IsSceneSwitching = switching;
            ZenjectExtensions.Installers.ScenesManager.IsMainSceneActive = main;
            UnityEngine.Time.unscaledTime = time; UnityEngine.Time.unscaledDeltaTime = delta;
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
