using System;
using System.Collections.Generic;
using System.Reflection;
using IFZ.ModPack;

public static class MultiplayerFeaturesRegressionTests
{
    private const BindingFlags Static = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

    public static void Run(Action<string, bool, string> check)
    {
        AllianceTests(check);
        RelationLifecycleTests(check);
        RepairEligibilityTests(check);
        AlliancePersistenceTests(check);
        ChatTests(check);
        ChatPanelRefreshTests(check);
        ChatSendFeedbackTests(check);
        TerritoryTests(check);
        TwoPlayerTabs(check);
        NetPeerRegistry.Reset();
        NetPact.Reset();
        NetCoop.Reset();
    }

    private static void RelationLifecycleTests(Action<string, bool, string> check)
    {
        NetPeerRegistry.Reset();
        NetPeerRegistry.Join("Host");
        NetPeerRegistry.Join("Guest A");
        NetPeerRegistry.Join("Guest B");
        NetPact.Reset();

        NetPact.TryOfferAlliance("p0", "p1");
        NetPact.TryAcceptAlliance("p1", "p0");
        NetPact.TryOfferAlliance("p2", "p0");
        NetPact.TryOfferAlliance("p0", "p2");
        int forgotten = NetPact.Forget("p0");
        check("pact teardown removes alliances and directed offers for a departed seat",
              forgotten == 2 && !NetPact.AreAllied("p0", "p1")
              && !NetPact.HasAllianceOffer("p2", "p0")
              && !NetPact.HasAllianceOffer("p0", "p2"),
              "forgotten relations=" + forgotten);

        NetPact.Reset();
        NetPact.TryOfferAlliance("p0", "p1");
        NetPact.TryAcceptAlliance("p1", "p0");
        bool warChanged = NetPact.SetTruce("p0", "p1", false);
        check("allied seats cannot be put into a contradictory war state",
              !warChanged && !NetPact.CanFight("p0", "p1")
              && NetPact.RelationLine("p0", "p1") == "同盟",
              "war change accepted=" + warChanged);

        NetPact.Reset();
        NetPeerRegistry.Reset();
        NetPeerRegistry.Join("Host");
        NetPeerRegistry.Join("Guest");
        NetPeerRegistry.Leave("p1");
        string offerToOffline = NetPact.TryOfferAlliance("p0", "p1");
        check("alliance offers reject seats that are in the roster but offline",
              !string.IsNullOrEmpty(offerToOffline)
              && !NetPact.HasAllianceOffer("p0", "p1"),
              offerToOffline ?? "offline seat accepted");
        NetPact.Reset();
        NetPeerRegistry.Reset();
    }

    private sealed class FakeRepairState
    {
        public bool IsCompleted { get; set; }
        public bool IsRuined { get; set; }
    }

    private sealed class FakeRepairStructure
    {
        public bool IsClaimedByPlayer { get; set; }
        public FakeRepairState StateMachine { get; set; }
    }

    private static void RepairEligibilityTests(Action<string, bool, string> check)
    {
        MethodInfo eligible = typeof(BaseDamagePatches).GetMethod("IsPlayerOwnedStructure", Static);
        if (eligible == null)
        {
            check("repair-all only starts native-repairable owned structures", false,"missing predicate");
            return;
        }
        Func<bool, bool, bool, bool> isEligible = delegate(bool claimed, bool completed, bool ruined)
        {
            var structure = new FakeRepairStructure
            {
                IsClaimedByPlayer = claimed,
                StateMachine = new FakeRepairState { IsCompleted = completed, IsRuined = ruined }
            };
            return (bool)eligible.Invoke(null, new object[] { structure });
        };
        check("repair-all only starts native-repairable owned structures",
              isEligible(true, true, false) && isEligible(true, false, true)
              && !isEligible(true, false, false) && !isEligible(false, true, false),
              "complete/ruined are repairable; construction and unclaimed are not");
    }

    private static void AllianceTests(Action<string, bool, string> check)
    {
        NetPeerRegistry.Reset();
        NetPeerRegistry.Join("房主");
        NetPeerRegistry.Join("客人");
        NetPeerRegistry.Join("第三人");
        NetPact.Reset();

        MethodInfo offer = typeof(NetPact).GetMethod("TryOfferAlliance", Static, null,
            new[] { typeof(string), typeof(string) }, null);
        MethodInfo accept = typeof(NetPact).GetMethod("TryAcceptAlliance", Static, null,
            new[] { typeof(string), typeof(string) }, null);
        MethodInfo allied = typeof(NetPact).GetMethod("AreAllied", Static, null,
            new[] { typeof(string), typeof(string) }, null);
        MethodInfo leave = typeof(NetPact).GetMethod("LeaveAlliance", Static, null,
            new[] { typeof(string) }, null);
        bool api = offer != null && accept != null && allied != null && leave != null;
        check("外交：具备邀请、接受、共同防卫和退出接口", api, "联盟 API");
        if (!api) return;

        string first = (string)offer.Invoke(null, new object[] { "p0", "p1" });
        bool pendingNotAlliance = !(bool)allied.Invoke(null, new object[] { "p0", "p1" });
        string wrongRecipient = (string)accept.Invoke(null, new object[] { "p2", "p0" });
        string accepted = (string)accept.Invoke(null, new object[] { "p1", "p0" });
        check("外交：邀请不等于结盟，且只有受邀方能接受", first == null && pendingNotAlliance
            && !string.IsNullOrEmpty(wrongRecipient) && accepted == null
            && (bool)allied.Invoke(null, new object[] { "p0", "p1" }), "必须双方确认");

        NetPact.SetTruce("p0", "p2", false);
        check("外交：盟友会共同防御被宣战的一方", !(NetPact.CanFight("p0", "p1"))
            && NetPact.CanFight("p1", "p2") && NetPact.CanFight("p0", "p2"), "联盟战争关系闭包");
        NetPact.SetTruce("p1", "p2", true);
        check("外交：对敌方联盟停战后共同防御解除", !NetPact.CanFight("p0", "p2")
            && !NetPact.CanFight("p1", "p2"), "联盟范围停战");
        check("外交：退出联盟后双方恢复独立和平关系", (int)leave.Invoke(null, new object[] { "p1" }) > 0
            && !(bool)allied.Invoke(null, new object[] { "p0", "p1" })
            && !NetPact.CanFight("p0", "p1"), "解除联盟不等于宣战");
    }

    private static void AlliancePersistenceTests(Action<string, bool, string> check)
    {
        NetPeerRegistry.Reset();
        NetPeerRegistry.Join("host");
        NetPeerRegistry.Join("guest");
        NetPact.Reset();
        string offer = NetPact.TryOfferAlliance("p0", "p1");
        List<string> offers = NetPact.ExportAllianceOffers();
        NetPact.Reset();
        NetPact.ImportAlliances(null, offers);
        bool pending = NetPact.HasAllianceOffer("p0", "p1");
        string accepted = NetPact.TryAcceptAlliance("p1", "p0");
        check("外交：未接受的邀请和已生效的联盟都能跨状态恢复",
              offer == null && pending && accepted == null && NetPact.AreAllied("p0", "p1"),
              "pending=" + pending + " accepted=" + accepted);
    }

    private static void ChatTests(Action<string, bool, string> check)
    {
        NetPeerRegistry.Reset();
        NetPeerRegistry.Join("鎴夸富");
        NetPeerRegistry.Join("瀹汉");
        Type chat = typeof(NetPact).Assembly.GetType("IFZ.ModPack.NetChat");
        MethodInfo reset = chat == null ? null : chat.GetMethod("Reset", Static);
        MethodInfo accept = chat == null ? null : chat.GetMethod("TryAccept", Static);
        MethodInfo receive = chat == null ? null : chat.GetMethod("Receive", Static);
        PropertyInfo history = chat == null ? null : chat.GetProperty("History", Static);
        check("聊天：存在房主校验与近期记录模型", chat != null && reset != null && accept != null
            && receive != null && history != null, "NetChat");
        if (chat == null || reset == null || accept == null || receive == null || history == null) return;

        reset.Invoke(null, null);
        object[] args = { "p1", "客人", "你好 <b>所有人</b>", 0f, null, null };
        bool first = (bool)accept.Invoke(null, args);
        string line = (string)args[4];
        object[] tooFastArgs = { "p1", "客人", "再发一条", 0.2f, null, null };
        bool tooFast = (bool)accept.Invoke(null, tooFastArgs);
        check("聊天：按房主座位标注、过滤富文本并限制刷屏", first
            && line.Length > 0 && !line.Contains("<b>") && !tooFast, line);

        for (int i = 0; i < 45; i++) receive.Invoke(null, new object[] { "玩家：消息" + i });
        var lines = history.GetValue(null, null) as System.Collections.ICollection;
        check("聊天：历史长度有上限，避免面板和会话状态无限增长", lines != null && lines.Count == 40,
            lines == null ? "无记录" : "记录数=" + lines.Count);
    }

    private sealed class ChatLabel
    {
        public string text { get; set; }
    }

    private static void ChatPanelRefreshTests(Action<string, bool, string> check)
    {
        Type menus = typeof(NetMenus);
        MethodInfo refresh = menus.GetMethod("RefreshChat", Static);
        FieldInfo historySource = menus.GetField("ChatHistory", Static);
        FieldInfo historyLabel = menus.GetField("_chatHistoryLabel", Static);
        FieldInfo oldSource = historySource;
        object oldHistorySource = oldSource == null ? null : oldSource.GetValue(null);
        object oldHistoryLabel = historyLabel == null ? null : historyLabel.GetValue(null);
        ChatLabel label = new ChatLabel();
        bool updated = false;
        try
        {
            if (refresh == null || historySource == null || historyLabel == null)
            {
                check("聊天界面：打开期间新消息进入当前记录", false, "缺少可刷新的记录标签");
                return;
            }
            NetChat.Reset();
            historySource.SetValue(null, new Func<IReadOnlyList<string>>(delegate { return NetChat.History; }));
            historyLabel.SetValue(null, label);
            NetChat.Receive("房主：旧消息");
            refresh.Invoke(null, null);
            bool initial = label.text != null && label.text.Contains("旧消息");
            NetChat.Receive("客人：新消息");
            refresh.Invoke(null, null);
            bool newLineVisible = initial && label.text.Contains("旧消息") && label.text.Contains("新消息");
            NetChat.Reset();
            NetChat.Receive(new string('旧', 180));
            NetChat.Receive(new string('旧', 180));
            NetChat.Receive(new string('旧', 180));
            NetChat.Receive("客人：最新消息");
            refresh.Invoke(null, null);
            updated = newLineVisible && label.text.Contains("最新消息");
        }
        finally
        {
            if (historySource != null) historySource.SetValue(null, oldHistorySource);
            if (historyLabel != null) historyLabel.SetValue(null, oldHistoryLabel);
            NetChat.Reset();
        }
        check("聊天界面：打开期间新消息进入当前记录", updated, label.text ?? "记录没有刷新");
    }

    private static void ChatSendFeedbackTests(Action<string, bool, string> check)
    {
        MethodInfo submit = typeof(NetMenus).GetMethod("SubmitChat", Static);
        FieldInfo handler = typeof(NetMenus).GetField("SendChat", Static);
        if (submit == null || handler == null)
        {
            check("聊天界面：发送失败时保留草稿", false, "缺少可判断发送结果的入口");
            return;
        }
        object oldHandler = handler.GetValue(null);
        object oldFailed = typeof(NetMenus).GetField("ActionFailed", Static).GetValue(null);
        bool delivered = false;
        try
        {
            handler.SetValue(null, new Action<string>(delegate { delivered = true; }));
            bool accepted = (bool)submit.Invoke(null, new object[] { "保留我的消息" });
            handler.SetValue(null, new Action<string>(delegate { NetMenus.ActionFailed = true; }));
            bool rejected = (bool)submit.Invoke(null, new object[] { "保留我的消息" });
            check("聊天界面：发送失败时保留草稿", accepted && delivered && !rejected,
                  "发送结果必须控制输入框是否清空");
        }
        finally
        {
            handler.SetValue(null, oldHandler);
            typeof(NetMenus).GetField("ActionFailed", Static).SetValue(null, oldFailed);
        }
    }

    private static void TerritoryTests(Action<string, bool, string> check)
    {
        NetCoop.Reset();
        NetPact.Reset();
        NetPeerRegistry.Reset();
        NetPeerRegistry.Join("房主");
        NetPeerRegistry.Join("客人");
        MethodInfo register = typeof(NetCoop).GetMethod("RegisterControlledStructure", Static, null,
            new[] { typeof(string), typeof(string), typeof(float), typeof(float), typeof(object) }, null);
        MethodInfo owner = typeof(NetCoop).GetMethod("StructureOwner", Static, null,
            new[] { typeof(string) }, null);
        check("地盘：控制建筑登记与归属变更有可测试接口", register != null && owner != null, "建筑控制权 API");
        if (register == null || owner == null) return;

        NetPact.SetTruce("p0", "p1", false);
        bool registered = (bool)register.Invoke(null, new object[] { "controlled-1", "p0", 12f, 20f, null });
        NetCoop.NoteSquadOwner(70, "p1");
        NetWar.Reset();
        NetWar.Snapshot = delegate
        {
            return new List<GroupState> { new GroupState { Handle = 70, Owner = "p1",
                X = 12f, Z = 20f, Members = 5 } };
        };
        int captured = NetWar.Tick(NetWar.CaptureSeconds);
        string newOwner = (string)owner.Invoke(null, new object[] { "controlled-1" });
        check("地盘：敌方小队完成围攻后实际转移普通控制建筑", registered && captured == 1
            && newOwner == "p1", "占领数=" + captured + " owner=" + newOwner);

        NetCoop.Reset();
        NetPact.Reset();
        NetPeerRegistry.Reset();
        NetPeerRegistry.Join("房主");
        NetPeerRegistry.Join("客人");
        NetPact.SetTruce("p0", "p1", false);
        register.Invoke(null, new object[] { "controlled-2", "p0", 0f, 0f, null });
        NetCoop.NoteSquadOwner(71, "p1");
        NetCoop.NoteSquadOwner(72, "p0");
        NetWar.Snapshot = delegate
        {
            return new List<GroupState>
            {
                new GroupState { Handle = 71, Owner = "p1", X = 0f, Z = 0f, Members = 5 },
                new GroupState { Handle = 72, Owner = "p0", X = 0f, Z = 0f, Members = 4 }
            };
        };
        NetWar.Tick(NetWar.CaptureSeconds);
        check("地盘：守方小队在场时围攻不能完成占领", (string)owner.Invoke(null,
            new object[] { "controlled-2" }) == "p0", "守方争夺应打断占领");
        NetWar.Snapshot = null;
        NetWar.Reset();
    }

    private static void TwoPlayerTabs(Action<string, bool, string> check)
    {
        NetPeerRegistry.Reset();
        NetPeerRegistry.Join("房主");
        NetPeerRegistry.Join("客人");
        FieldInfo hosting = typeof(NetMenus).GetField("Hosting", Static);
        object oldHosting = hosting == null ? null : hosting.GetValue(null);
        if (hosting != null) hosting.SetValue(null, new Func<bool>(delegate { return false; }));
        MethodInfo visible = typeof(NetMenus).GetMethod("VisibleTabs", Static);
        bool relations = false, chat = false;
        if (visible != null)
        {
            object[] args = { null };
            int[] ids = visible.Invoke(null, args) as int[];
            if (ids != null)
            {
                relations = Array.IndexOf(ids, 4) >= 0;
                chat = Array.IndexOf(ids, 6) >= 0;
            }
        }
        if (hosting != null) hosting.SetValue(null, oldHosting);
        check("两人房：关系和聊天入口均可见", relations && chat,
            "relations=" + relations + " chat=" + chat);
    }
}
