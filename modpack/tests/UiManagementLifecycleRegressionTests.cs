using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using IFZ.ModPack;
using static UiArtAuditRegressionTests;

internal static class UiManagementLifecycleRegressionTests
{
    private const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
    private static object Get(string name) { return typeof(NetMenus).GetField(name, Flags)?.GetValue(null); }
    private static void Set(string name, object value) { typeof(NetMenus).GetField(name, Flags).SetValue(null, value); }
    private static object Call(string name, params object[] args)
    { return typeof(NetMenus).GetMethods(Flags).Single(method => method.Name == name && method.GetParameters().Length == args.Length).Invoke(null, args); }
    private static List<Label> Captions(string text)
    { return UiGo.All.Where(go => go.activeInHierarchy).Select(go => go.GetComponent(typeof(Label))).OfType<Label>().Where(label => label.text.Contains(text)).ToList(); }
    private static void Click(Label label)
    { ((Button)label.gameObject.transform.parent.gameObject.GetComponent(typeof(Button))).onClick.Invoke(); }

    public static void Run(Action<string, bool, string> check)
    {
        Type[] owners = { typeof(NetMenus), typeof(NativeMount), typeof(DecisionPanel), typeof(NetTradeProtocol) };
        var saved = owners.SelectMany(type => type.GetFields(Flags)).Where(field => !field.IsLiteral && !field.IsInitOnly)
            .ToDictionary(field => field, field => field.GetValue(null));
        var lists = owners.SelectMany(type => type.GetFields(Flags)).Where(field => field.IsInitOnly)
            .Select(field => field.GetValue(null)).OfType<IList>().ToDictionary(list => list, list => list.Cast<object>().ToArray());
        var tasks = typeof(NetMenus).GetField("KnownTasks", Flags)?.GetValue(null) as HashSet<string>;
        string[] oldTasks = tasks == null ? new string[0] : tasks.ToArray();
        var peers = NetPeerRegistry.Snapshot();
        UiGo[] objects = UiGo.All.ToArray();
        float oldTime = UnityEngine.Time.unscaledTime;
        bool deferred = Input.DeferActivation;
        try
        {
            Input.DeferActivation = false;
            CheckPendingTradeFeedback(check);
            CheckRosterDraftAndSelection(check);
            CheckTaskLifecycle(check);
            CheckMessageDisplayDelivery(check);
            CheckRecoveryDetails(check);
            CheckNumericModalFocus(check);
            CheckChatMessageNavigation(check);
            CheckTradeDecisionReadiness(check);
            Prepare(2); NetMenus.OpenMessages(); Call("SwitchTab", 2);
            check("UI management lifecycle: returning from messages restores the trade tab even when it was already selected",
                Equals(Get("_managementView"), 0) && Get("_tradeGiveInput") != null && Captions("• 贸易").Count == 1,
                "view=" + Get("_managementView"));
        }
        catch (Exception error) { check("UI management lifecycle: runtime fixtures execute", false, error.ToString()); }
        finally
        {
            NetMenus.ResetRoom(); DecisionPanel.Reset();
            foreach (var pair in saved) pair.Key.SetValue(null, pair.Value);
            foreach (var pair in lists)
                if (pair.Key.IsFixedSize) for (int i = 0; i < pair.Value.Length; i++) pair.Key[i] = pair.Value[i];
                else { pair.Key.Clear(); foreach (object value in pair.Value) pair.Key.Add(value); }
            if (tasks != null) { tasks.Clear(); tasks.UnionWith(oldTasks); }
            NetPeerRegistry.ApplyRoster(peers);
            UnityEngine.Time.unscaledTime = oldTime; Input.DeferActivation = deferred;
            UiGo.All.Clear(); UiGo.All.AddRange(objects);
        }
    }

    private static void Prepare(int tab)
    {
        NetMenus.ResetRoom(); NativeMount.Reset(); DecisionPanel.Reset(); UiGo.All.Clear();
        typeof(UiArtAuditRegressionTests).GetMethod("Bind", Flags).Invoke(null, new object[] { typeof(NetMenus) });
        Set("_bound", true); Set("_root", null); Set("_tab", tab);
        RememberPauseMenu();
        NetMenus.SessionActive = () => true; NetMenus.Hosting = () => true; NetMenus.ConnectionPending = () => false;
        NetMenus.MySeat = () => "p0"; NetMenus.CommandsReady = () => true;
        NetMenus.CommandPending = null; NetMenus.TradeOffers = () => new List<NetTradeConsent.OfferSnapshot>();
        NetPeerRegistry.ApplyRoster(new List<NetPeer> {
            new NetPeer { Owner = "p0", Name = "Host", Active = true },
            new NetPeer { Owner = "p1", Name = "东岸一号", Active = true },
            new NetPeer { Owner = "p2", Name = "东岸二号", Active = true }
        });
        NetMenus.Open();
    }

    private static void CheckPendingTradeFeedback(Action<string, bool, string> check)
    {
        Prepare(2);
        NetMenus.TradeTarget = () => "p1"; NetMenus.SubmitTrade = terms => true;
        NetMenus.CommandPending = kind => kind == NetCmd.Trade;
        NetMenus.TradeStatus = () => "木材车队正在返程";
        Call("Refresh");
        string pending = ((Label)Get("_tradeStatusLabel")).text;
        check("UI management lifecycle: normal trade refresh keeps the visible pending-command status",
            pending.Contains("等待") && pending.Contains("提交"), "status=" + pending);
    }

    private static void CheckRosterDraftAndSelection(Action<string, bool, string> check)
    {
        Prepare(1);
        var input = (Input)Get("_rosterInput");
        input.text = "东岸"; input.isFocused = true; input.caretPosition = 1;
        input.selectionAnchorPosition = 1; input.selectionFocusPosition = 2;
        var updated = NetPeerRegistry.Snapshot(); updated.Add(new NetPeer { Owner = "p3", Name = "南岸", Active = true });
        NetPeerRegistry.ApplyRoster(updated);
        Call("TickRefresh", 1.1f);
        var listed = (List<NetPeer>)Call("ListedPeers");
        var restored = (Input)Get("_rosterInput");
        check("UI management lifecycle: a roster update preserves unsubmitted search text without applying it",
            restored.text == "东岸" && listed.Count == 4,
            "draft=" + restored.text + " visiblePlayers=" + listed.Count);
        check("UI management lifecycle: a roster update restores the focused search caret and selection",
            restored.isFocused && restored.caretPosition == 1 && restored.selectionAnchorPosition == 1
                && restored.selectionFocusPosition == 2,
            "focused=" + restored.isFocused + " caret=" + restored.caretPosition);
        Set("_diplomacyOwner", "p2"); Call("RebuildPanel");
        Click(Captions("搜索").First(label => label.text == "搜索"));
        check("UI management lifecycle: applying a filter keeps an already selected matching identity",
            Equals(Get("_diplomacyOwner"), "p2"), "selected=" + Get("_diplomacyOwner"));
    }

    private static void CheckTaskLifecycle(Action<string, bool, string> check)
    {
        Prepare(0); UnityEngine.Time.unscaledTime = 0;
        var patchFields = new[] { "_hosting", "_mySeat", "_session" }.Select(name => typeof(NetPatches).GetField(name, Flags))
            .ToDictionary(field => field, field => field.GetValue(null));
        using var session = new NetSession(NetRole.Client, ModPackInfo.Version);
        try
        {
        typeof(NetPatches).GetField("_hosting", Flags).SetValue(null, false);
        typeof(NetPatches).GetField("_mySeat", Flags).SetValue(null, "p0");
        typeof(NetPatches).GetField("_session", Flags).SetValue(null, session);
        typeof(NetPatches).GetMethod("Wire", Flags).Invoke(null, new object[] { session });
        NetMenus.TradeOffers = () => NetTradeProtocol.Snapshot("p0", false);
        session.OnTradeState(new NetMessage(NetMsg.TradeState, new NetWriter().U8(1)
            .Text(new string('a', 32)).Text("p1").Text("p0").Text("res_wood").F32(20)
            .Text("").F32(0).I32(0).F32(60).Text("").Build()));
        Call("TickMessages", 1f); NetMenus.OpenMessages();
        check("UI management lifecycle: one live trade task appears once in the message page",
            Captions("待确认贸易").Count == 1 && Equals(Call("UnreadCount"), 1),
            "rows=" + Captions("待确认贸易").Count + " unread=" + Call("UnreadCount"));
        NativeDialogOverhaulRegressionTests.Popup popup = BindPopup();
        Click(Captions("查看").First(label => label.text == "查看"));
        popup.ResetPopup(); DecisionPanel.Reset(); NetMenus.OpenMessages();
        check("UI management lifecycle: reading a pending task remains read when the message page reopens",
            Equals(Call("UnreadCount"), 0) && Captions("未读 · 待确认贸易").Count == 0,
            "unread=" + Call("UnreadCount") + " unreadRows=" + Captions("未读 · 待确认贸易").Count);
        session.OnTradeState(new NetMessage(NetMsg.TradeState, new NetWriter().U8(0).Text("").Build()));
        UnityEngine.Time.unscaledTime = 101;
        Call("TickRefresh", 1.1f);
        check("UI management lifecycle: resolved or expired tasks stop looking like live pending requests",
            Captions("待确认贸易").Count <= 1 && Captions("未读 · 待确认贸易").Count == 0
                && (Captions("失效").Count + Captions("过期").Count + Captions("已处理").Count > 0 || Captions("待确认贸易").Count == 0),
            "rows=" + Captions("待确认贸易").Count + " unread=" + Call("UnreadCount"));
        }
        finally { foreach (var field in patchFields) field.Key.SetValue(null, field.Value); }
    }

    private static void CheckNumericModalFocus(Action<string, bool, string> check)
    {
        Prepare(2);
        NativeDialogOverhaulRegressionTests.Popup popup = BindPopup();
        var input = (Input)Get("_tradeGiveInput");
        input.text = "37.5"; input.isFocused = true; input.caretPosition = 1;
        input.selectionAnchorPosition = 1; input.selectionFocusPosition = 3;
        bool shown = DecisionPanel.ShowMessage("请先处理此通知。", "原生通知", "关闭", null);
        Call("TickInput");
        check("UI management lifecycle: native popup deactivates a focused trade quantity without discarding it",
            shown && DecisionPanel.InputBlocked && !input.isFocused && input.text == "37.5",
            "shown=" + shown + " blocked=" + DecisionPanel.InputBlocked + " focused=" + input.isFocused);
        popup.Press("关闭"); Call("TickInput");
        var restored = (Input)Get("_tradeGiveInput");
        check("UI management lifecycle: dismissing the popup restores the quantity caret and selection",
            restored.text == "37.5" && restored.isFocused && restored.caretPosition == 1
                && restored.selectionAnchorPosition == 1 && restored.selectionFocusPosition == 3,
            "focused=" + restored.isFocused + " caret=" + restored.caretPosition);
        DecisionPanel.ShowMessage("先关闭贸易页再处理此通知。", "原生通知", "关闭", null);
        Call("TickInput"); NetMenus.Close(); popup.Press("关闭"); Call("TickInput");
        check("UI management lifecycle: closing the trade page cancels any delayed modal focus restoration",
            !NetMenus.PanelOpen && !restored.isFocused, "panel=" + NetMenus.PanelOpen + " focused=" + restored.isFocused);
    }

    private static void CheckMessageDisplayDelivery(Action<string, bool, string> check)
    {
        Prepare(0); UnityEngine.Time.unscaledTime = 0;
        var popup = BindPopup();
        NetMenus.ReceiveMessage("殖民地报告", "东岸粮仓已经恢复供给。", "notice", "");
        NetMenus.OpenMessages(); popup.FailNext = true;
        Click(Captions("查看").Single(label => label.text == "查看"));
        check("UI management lifecycle: a notice stays unread when its native detail cannot open",
            Equals(Call("UnreadCount"), 1) && !popup.Open && NetMenus.PanelOpen,
            "unread=" + Call("UnreadCount") + " popup=" + popup.Open);
        Click(Captions("查看").Single(label => label.text == "查看"));
        check("UI management lifecycle: displaying the retried notice clears its unread reminder",
            popup.Open && popup.Body.Contains("东岸粮仓已经恢复供给。") && Equals(Call("UnreadCount"), 0),
            "unread=" + Call("UnreadCount") + " popup=" + popup.Open);

        Prepare(0); popup = BindPopup();
        NetMenus.ReceiveMessage("巡查报告", "西岸巡查已完成。", "notice", "");
        object entry = ((IList)Get("Messages"))[0];
        popup.Show("原生故事", new NativeDialogOverhaulRegressionTests.Button[0], "story");
        Call("OpenMessage", entry);
        check("UI management lifecycle: queuing a notice behind a native story does not mark unseen content read",
            Equals(Call("UnreadCount"), 1) && popup.CurrentContainerLabel == "story",
            "unread=" + Call("UnreadCount"));
        popup.ResetPopup();
        for (int attempt = 0; attempt < 3; attempt++)
        {
            popup.FailNext = true; UnityEngine.Time.unscaledTime += 3;
            DecisionPanel.Tick();
        }
        NetMenus.OpenMessages();
        check("UI management lifecycle: exhausting deferred display retries preserves the notice reminder",
            Captions("未读 · 巡查报告").Count == 1 && !popup.Open,
            "original unread reminders=" + Captions("未读 · 巡查报告").Count + " popup=" + popup.Open);
        Call("OpenMessage", entry);
        bool recovered = popup.Open && popup.Body.Contains("西岸巡查已完成。");
        popup.Press("返回");
        check("UI management lifecycle: a deferred failure can be read successfully from the original message entry",
            recovered && Captions("巡查报告").Count == 1 && Captions("未读 · 巡查报告").Count == 0,
            "original unread reminders=" + Captions("未读 · 巡查报告").Count);

        Prepare(0); popup = BindPopup();
        NetMenus.ReceiveMessage("旧房间报告", "不应进入下一间房的旧消息。", "notice", "");
        entry = ((IList)Get("Messages"))[0];
        popup.Show("原生故事", new NativeDialogOverhaulRegressionTests.Button[0], "story");
        Call("OpenMessage", entry); NetMenus.ResetRoom(); popup.ResetPopup();
        UnityEngine.Time.unscaledTime += 3; DecisionPanel.Tick();
        check("UI management lifecycle: leaving the room retires deferred message details from that room",
            !popup.Open && Equals(Call("UnreadCount"), 0),
            "popup=" + popup.Open + " body=" + popup.Body);

        Prepare(0); popup = BindPopup();
        NetMenus.ReceiveMessage("阅读中的报告", "报告详情应保留到玩家主动返回。", "notice", "");
        entry = ((IList)Get("Messages"))[0]; Call("OpenMessage", entry);
        for (int i = 0; i < 41; i++) NetMenus.ReceiveMessage("后续事件", "事件 " + i, "notice", "");
        UnityEngine.Time.unscaledTime += 1; DecisionPanel.Tick();
        bool reading = popup.Open && popup.Body.Contains("报告详情应保留到玩家主动返回。");
        bool back = popup.Press("返回");
        check("UI management lifecycle: history retention cannot close a report the player is still reading",
            reading && back && NetMenus.PanelOpen,
            "reading=" + reading + " returned=" + back + " panel=" + NetMenus.PanelOpen);

        Prepare(0); popup = BindPopup();
        NetMenus.TradeOffers = () => new List<NetTradeConsent.OfferSnapshot> {
            new NetTradeConsent.OfferSnapshot { Id = "ui-unread-trade", Owner = "p1", Target = "p0",
                GiveResource = "res_wood", GiveAmount = 20, WantResource = "", WantAmount = 0,
                ExpiresAt = UnityEngine.Time.unscaledTime + 100 }
        };
        NetMenus.OpenMessages(); popup.FailNext = true;
        Click(Captions("查看").Single(label => label.text == "查看"));
        check("UI management lifecycle: a pending trade stays unread when its live detail cannot open",
            Equals(Call("UnreadCount"), 1) && !popup.Open,
            "unread=" + Call("UnreadCount") + " popup=" + popup.Open);
        NetMenus.OpenMessages();
        Click(Captions("查看").Single(label => label.text == "查看"));
        check("UI management lifecycle: a successfully displayed trade detail clears its existing task reminder",
            popup.Open && popup.Body.Contains("确认贸易货单") && Equals(Call("UnreadCount"), 0),
            "unread=" + Call("UnreadCount") + " popup=" + popup.Open);
    }

    private static void CheckRecoveryDetails(Action<string, bool, string> check)
    {
        const string key = "ui-history-recovery";
        var pending = typeof(GameplayPersistence).GetField("_pendingSaveError", Flags);
        object prior = pending.GetValue(null);
        try
        {
            Prepare(0); var popup = BindPopup();
            typeof(GameplayPersistence).GetMethod("ReportSaveFailure", Flags).Invoke(null, new object[] { "UI save warning fixture" });
            NetMenus.OpenMessages();
            Click(Captions("查看").Single(label => label.text == "查看"));
            bool explained = popup.Open && popup.Body.Contains("未完整保存") && popup.Body.Contains("重新保存")
                && GameplayPersistence.HasUnsavedWarning;
            bool acknowledged = popup.Press("知道了");
            check("UI management lifecycle: viewing an unsaved-progress warning opens its original actionable notice",
                explained && acknowledged && !GameplayPersistence.HasUnsavedWarning,
                "explained=" + explained + " acknowledged=" + acknowledged);

            pending.SetValue(null, null); Prepare(0); popup = BindPopup();
            int attempts = 0;
            RecoveryTaskRegistry.Register(key, "重试归队", "未能恢复原小队。", () => attempts++);
            NetMenus.OpenMessages();
            RecoveryTaskRegistry.Remove(key);
            NetMenus.SynchronizeTasks(false); NetMenus.OpenMessages();
            Click(Captions("查看").Single(label => label.text == "查看"));
            check("UI management lifecycle: completed recovery history is readable without re-executing the task",
                popup.Open && popup.Body.Contains("未能恢复原小队") && popup.Body.Contains("无需继续重试") && attempts == 0,
                "open=" + popup.Open + " attempts=" + attempts);
        }
        finally { RecoveryTaskRegistry.Remove(key); pending.SetValue(null, prior); }
    }

    private static void CheckTradeDecisionReadiness(Action<string, bool, string> check)
    {
        Prepare(2);
        bool ready = false, pending = false; int answered = 0;
        NetMenus.CommandsReady = () => ready;
        NetMenus.CommandPending = kind => pending && kind == NetCmd.TradeDecision;
        NetMenus.TradeOffers = () => new List<NetTradeConsent.OfferSnapshot> {
            new NetTradeConsent.OfferSnapshot { Id = "ui-pending-trade", Owner = "p1", Target = "p0",
                GiveResource = "res_wood", GiveAmount = 20, WantResource = "", WantAmount = 0,
                ExpiresAt = UnityEngine.Time.unscaledTime + 100 }
        };
        NetMenus.AnswerTrade = (id, decision) => { answered++; pending = true; };
        var popup = BindPopup(); NetMenus.Close(); Call("ShowTradeProposal", "ui-pending-trade");
        check("UI management lifecycle: an unsynchronized trade detail explains why no answer can be submitted",
            popup.Open && popup.Find("接受贸易") == null && popup.Body.Contains("同步"), popup.Body);
        ready = true; UnityEngine.Time.unscaledTime += 1; DecisionPanel.Tick();
        var accept = popup.Find("接受贸易"); pending = true;
        popup.Press("接受贸易");
        check("UI management lifecycle: a stale trade accept cannot bypass a newly pending decision",
            accept != null && answered == 0, "answers=" + answered);
        UnityEngine.Time.unscaledTime += 1; DecisionPanel.Tick();
        check("UI management lifecycle: a pending trade decision has visible waiting feedback and a return route",
            popup.Open && popup.Find("接受贸易") == null && popup.Find("返回") != null && popup.Body.Contains("等待"), popup.Body);
        pending = false; UnityEngine.Time.unscaledTime += 1; DecisionPanel.Tick();
        popup.Press("接受贸易");
        check("UI management lifecycle: answering a trade returns to its form with the request still pending",
            answered == 1 && NetMenus.PanelOpen && Equals(Get("_managementView"), 0) && Get("_tradeGiveInput") != null,
            "answers=" + answered + " panel=" + NetMenus.PanelOpen);
    }

    private static void CheckChatMessageNavigation(Action<string, bool, string> check)
    {
        Prepare(4);
        var history = Enumerable.Range(0, 24).Select(i => "Historical chat " + i + ": " + new string('x', 80)).ToList();
        NetMenus.ChatHistory = () => history;
        NetMenus.OpenChat(); Call("StepChatPage", 1);
        const string incoming = "New chat opened from the message page must be visible.";
        history.Add(incoming); NetMenus.ReceiveMessage("房间聊天", incoming, "chat", "");
        NetMenus.OpenMessages(); Click(Captions("查看").Single(label => label.text == "查看"));
        string visible = ((Label)Get("_chatHistoryLabel")).text;
        check("UI management lifecycle: viewing a new chat message leaves frozen history and presents the new chat before clearing unread",
            visible.Contains(incoming) && Equals(Call("UnreadCount"), 0),
            "unread=" + Call("UnreadCount") + " visible=" + visible);

        Prepare(4); NetMenus.ChatHistory = () => history;
        NetMenus.ReceiveMessage("房间聊天", incoming, "chat", ""); NetMenus.OpenMessages();
        NetMenus.ConnectionPending = () => true;
        Click(Captions("查看").Single(label => label.text == "查看"));
        check("UI management lifecycle: a chat message stays unread when reconnecting prevents its presentation",
            Equals(Get("_builtForConnecting"), true) && Equals(Call("UnreadCount"), 1),
            "connecting=" + Get("_builtForConnecting") + " unread=" + Call("UnreadCount"));
    }

    private static NativeDialogOverhaulRegressionTests.Popup BindPopup()
    {
        var popup = new NativeDialogOverhaulRegressionTests.Popup();
        void Bind(string name, object value) { typeof(DecisionPanel).GetField(name, Flags).SetValue(null, value); }
        Bind("_current", null); Bind("_view", null); Bind("_popup", popup);
        Bind("_settingsType", typeof(NativeDialogOverhaulRegressionTests.Button));
        Bind("_popupShow", popup.GetType().GetMethod("Show"));
        Bind("_settingsText", typeof(NativeDialogOverhaulRegressionTests.Button).GetMethod("SetText"));
        Bind("_settingsAction", typeof(NativeDialogOverhaulRegressionTests.Button).GetMethod("SetAction"));
        return popup;
    }
}
