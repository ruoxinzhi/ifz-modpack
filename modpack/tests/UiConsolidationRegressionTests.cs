using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using IFZ.ModPack;
using UnityEngine;
using static UiArtAuditRegressionTests;

internal static class UiConsolidationRegressionTests
{
    private const BindingFlags Hidden = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private sealed class Menu
    {
        private readonly UiRect panelsParent;
        internal Menu(UiRect parent) { panelsParent = parent; }
    }
    private static void Set(string name, object value) { typeof(NetMenus).GetField(name, Hidden).SetValue(null, value); }
    private static object Call(string name, params object[] args)
    { return typeof(NetMenus).GetMethods(Hidden).Single(m => m.Name == name && m.GetParameters().Length == args.Length).Invoke(null, args); }
    private static List<Label> Labels()
    { return UiGo.All.Where(g => g.activeInHierarchy).Select(g => g.GetComponent(typeof(Label))).OfType<Label>().ToList(); }
    private static Button Find(string text)
    {
        Label label = Labels().FirstOrDefault(l => l.text == text);
        return label?.gameObject.transform.parent?.gameObject.GetComponent(typeof(Button)) as Button;
    }
    private static bool Click(string text)
    {
        Button button = Find(text);
        if (button == null || !button.interactable) return false;
        button.onClick.Invoke(); return true;
    }
    private static NativeDialogOverhaulRegressionTests.Popup Popup()
    {
        DecisionPanel.Reset();
        var popup = new NativeDialogOverhaulRegressionTests.Popup();
        Type panel = typeof(DecisionPanel), button = typeof(NativeDialogOverhaulRegressionTests.Button);
        foreach (var item in new Dictionary<string, object> {
            { "_popup", popup }, { "_settingsType", button },
            { "_popupShow", popup.GetType().GetMethod("Show") },
            { "_settingsText", button.GetMethod("SetText") }, { "_settingsAction", button.GetMethod("SetAction") } })
            panel.GetField(item.Key, Hidden).SetValue(null, item.Value);
        return popup;
    }

    internal static void Run(Action<string, bool, string> check)
    {
        var peers = NetPeerRegistry.Snapshot();
        var ending = NetEnding.Export();
        try
        {
            typeof(UiArtAuditRegressionTests).GetMethod("Bind", Hidden).Invoke(null, new object[] { typeof(NetMenus) });
            NetMenus.ResetRoom(); UiGo.All.Clear();
            NetPeerRegistry.Reset(); NetPact.Reset(); NetEnding.Reset();
            NetPeer host = NetPeerRegistry.Join("房主", "consolidation-host");
            NetPeer guest = NetPeerRegistry.Join("华北联合幸存者总部基地甲", "consolidation-guest");
            NetMenus.Hosting = () => true; NetMenus.MySeat = () => host.Owner;
            NetMenus.SessionActive = () => true; NetMenus.ConnectionPending = () => false;
            NetMenus.StatusLine = () => "已连接";
            string tradeTarget = null;
            NetMenus.SelectTradeTarget = owner => tradeTarget = owner;
            NetMenus.ShowModActions = () => { if (!ModActionHub.Show()) NetMenus.ActionFailed = true; };
            NetMenus.Kick = _ => { }; NetMenus.Ban = _ => { };
            NetMenus.OfferAlliance = _ => { }; NetMenus.SetTruceWith = (_, __) => { };
            Set("_bound", true); Set("_canvasType", typeof(Canvas)); Set("_root", null); Set("_tab", 0);
            var surface = new UiGo("consolidated native parent", new[] { typeof(UiRect) });
            ((UiRect)surface.transform).sizeDelta = new Vector2(1280, 900);
            Set("_menuType", typeof(Menu)); NativeMount.Remember(new Menu((UiRect)surface.transform));
            var popup = Popup();
            NetMenus.Open(); Call("SwitchTab", 1);
            check("UI consolidation: one roster owns identity and diplomacy",
                Find("外交") == null && Find("• 外交") == null && Find("玩家") == null
                    && Find("• 玩家") != null,
                "the player page must be the single relation entry");
            var identity = Labels().FirstOrDefault(l => l.text.Contains("华北"));
            var select = identity?.gameObject.transform.parent?.gameObject.GetComponent(typeof(Button)) as Button;
            if (select != null && select.interactable) select.onClick.Invoke();
            check("UI consolidation: selecting a roster row exposes complete identity inline",
                NetMenus.PanelOpen && !popup.Open && Labels().Any(l => l.text == guest.Name)
                    && Labels().Any(l => l.text.Contains("辖区")),
                "selection must retain the room and the full name rather than open another popup");
            check("UI consolidation: the selected peer has relation and host moderation actions",
                Find("邀请结盟") != null && Find("宣战") != null && Find("移出") != null && Find("封禁") != null,
                "merged details retain diplomacy and host powers");
            Click("打开贸易货单");
            check("UI consolidation: trade from a selected player targets that exact player",
                tradeTarget == guest.Owner && Labels().Any(l => l.text == "车队货单"),
                "target=" + tradeTarget);
            Call("SwitchTab", 1);
            NetMenus.Hosting = () => false; NetMenus.MySeat = () => guest.Owner; Call("TickRefresh", 1f);
            check("UI consolidation: guests never receive host moderation controls",
                Find("移出") == null && Find("封禁") == null && Find("管理") == null,
                "role changes rebuild the consolidated page");
            check("UI consolidation: combat remains on the real game map",
                Find("攻击最近敌队") == null && Find("掠夺最近敌方基地") == null,
                "no global target-search command is offered by a player card");

            string recipient = "同名收货总部甲", escort = "运输队甲" + new string('长', 160) + "队尾乙";
            NetMenus.TradeSelection = () => new NetMenus.TradeFields {
                Recipient = recipient, Cargo = "罐头", Amount = "30", ReturnCargo = "弹药", Escort = escort };
            NetMenus.TradeStatus = () => "在途车队 1";
            Call("SwitchTab", 2);
            string manifest = string.Join("\n", Labels().Select(l => l.text));
            for (int i = 0; i < 40 && Click("货单下一页"); i++)
                manifest += "\n" + string.Join("\n", Labels().Select(l => l.text));
            check("UI consolidation: inline trade pages retain the full cargo and escort",
                Find("查看完整货单") == null && manifest.Contains(recipient) && manifest.Contains("运出货物")
                    && manifest.Contains("罐头") && manifest.Contains("30") && manifest.Contains("弹药")
                    && manifest.Contains("队尾乙") && !popup.Open && NetMenus.PanelOpen,
                "long fields must stay inspectable without leaving trade");

            NetMenus.Hosting = () => true; NetMenus.MySeat = () => host.Owner;
            NetMenus.EndingLine = () => NetEnding.Line(); NetMenus.ScoreLine = () => "战功：房主 12";
            int reports = 0; NetMenus.ShowEnding = () => reports++;
            Call("SwitchTab", 0);
            check("UI consolidation: running results are visible in the overview",
                Find("查看战报") == null && Labels().Any(l => l.text.Contains("战功：房主 12")),
                "a running room does not need a separate report popup");
            NetMenus.ScoreLine = () => "战功：" + new string('甲', 100) + " 12 · 末位玩家乙 9";
            Call("Refresh");
            string scores = ((Label)typeof(NetMenus).GetField("_warStatusLabel", Hidden).GetValue(null)).text;
            for (int i = 0; i < 40 && Click("战绩下一页"); i++)
                scores += ((Label)typeof(NetMenus).GetField("_warStatusLabel", Hidden).GetValue(null)).text;
            check("UI consolidation: running score pages preserve the last player",
                scores.Contains("末位玩家乙 9"), "removing the running report cannot discard the end of its ranking");
            NetEnding.Current.Result = 2; Call("TickRefresh", 1f);
            check("UI consolidation: a native ending exposes the complete settlement",
                Click("查看结算") && reports == 1, "the final report stays reachable after an in-place ending");
            NetMenus.Open(); popup = Popup();
            ModPackHud.RemoveAll();
            var pending = typeof(GameplayPersistence).GetField("_pendingSaveError", Hidden);
            object savedWarning = pending.GetValue(null);
            try
            {
                pending.SetValue(null, null);
                Click("Mod 操作");
                check("UI consolidation: empty Mod actions keep the current page and show an inline reason",
                    NetMenus.PanelOpen && !popup.Open && Labels().Any(l => l.text.Contains("没有可执行")),
                    "an empty registry must not create a decision window");
            }
            finally { pending.SetValue(null, savedWarning); }
            MeasuredTrade(check);
            LiveState(check, guest);
            CompactIdentity(check, guest);
        }
        finally
        {
            NetMenus.Close(); DecisionPanel.Reset(); NetPact.Reset();
            NetEnding.Import(ending); NetPeerRegistry.ApplyRoster(peers);
        }
    }

    private static void MeasuredTrade(Action<string, bool, string> check)
    {
        Type measured = typeof(ChatMeasuredPaginationRegressionTests.MeasuredLabel);
        Set("_textType", measured);
        Set("_tradeDetailsPage", 0);
        UiGo.All.Clear();
        Call("BuildTrade", new UiGo("measured inline trade", new[] { typeof(UiRect) }));
        bool fit = true; int count = 0;
        for (int i = 0; i < 40; i++)
        {
            var label = (ChatMeasuredPaginationRegressionTests.MeasuredLabel)
                typeof(NetMenus).GetField("_tradeDetailsLabel", Hidden).GetValue(null);
            Vector2 wanted = label.GetPreferredValues(label.text, 310f, float.PositiveInfinity);
            fit &= wanted.x <= 310f && wanted.y <= 228f;
            count++;
            var next = (UiGo)typeof(NetMenus).GetField("_tradeNextButton", Hidden).GetValue(null);
            var button = next.GetComponent(typeof(Button)) as Button;
            if (!button.interactable) break;
            button.onClick.Invoke();
        }
        check("UI consolidation: trade pages fit the native font measurement",
            fit && count > 1, "line heights and word wrapping come from the actual label; pages=" + count);
        Set("_textType", typeof(Label));
    }

    private static void LiveState(Action<string, bool, string> check, NetPeer guest)
    {
        NetMenus.ResetRoom(); UiGo.All.Clear(); NetMenus.Open(); Call("SwitchTab", 1);
        string before = string.Join("\n", Labels().Select(l => l.text).Where(t => t.StartsWith("辖区")));
        NetBases.Register("consolidation-live-hq", guest.Owner, 2150f, 430f, null);
        Call("TickRefresh", 1f);
        string after = string.Join("\n", Labels().Select(l => l.text).Where(t => t.StartsWith("辖区")));
        check("UI consolidation: a newly confirmed headquarters updates open player details",
            before != after && after == NetRegions.Line(guest.Owner),
            "inline identity must refresh its district after authoritative HQ registration");
        bool ready = true;
        NetMenus.TradeSelection = () => ready ? new NetMenus.TradeFields {
            Recipient = guest.Name, Cargo = "罐头", Amount = "10", ReturnCargo = "弹药", Escort = "承运队" } : null;
        NetMenus.TradeTarget = () => guest.Owner;
        int sent = 0; NetMenus.SendConvoy = () => sent++;
        Call("SwitchTab", 2);
        ready = false; Call("Refresh");
        Click("派出车队");
        check("UI consolidation: unavailable trade drafts clear stale details and disable dispatch",
            sent == 0 && Labels().Any(l => l.text.Contains("货单尚未准备好"))
                && !Labels().Any(l => l.text.Contains("承运小队：承运队")),
            "a missing draft cannot leave a paid action enabled against obsolete fields");
        NetBases.Fallen("consolidation-live-hq", 0);
    }

    private static void CompactIdentity(Action<string, bool, string> check, NetPeer guest)
    {
        NetMenus.ResetRoom(); UiGo.All.Clear();
        guest.Name = new string('界', 24);
        Set("_textType", typeof(ChatMeasuredPaginationRegressionTests.MeasuredLabel));
        var surface = new UiGo("compact identity parent", new[] { typeof(UiRect) });
        ((UiRect)surface.transform).sizeDelta = new Vector2(640, 480);
        NativeMount.Remember(new Menu((UiRect)surface.transform));
        NetBases.Register("consolidation-compact-hq", guest.Owner, 2150f, 430f, null);
        NetMenus.Open(); Call("SwitchTab", 1);
        var labels = UiGo.All.Where(g => g.activeInHierarchy)
            .Select(g => g.GetComponent(typeof(ChatMeasuredPaginationRegressionTests.MeasuredLabel)))
            .OfType<ChatMeasuredPaginationRegressionTests.MeasuredLabel>().ToList();
        var name = labels.FirstOrDefault(l => l.text == guest.Name);
        check("UI consolidation: a compact player card fits a full legal native name",
            name != null && name.GetPreferredValues(name.text, 450f, float.PositiveInfinity).y
                <= name.rectTransform.sizeDelta.y - 4f,
            "the 24-em name must survive native line-height measurement at 640x480");
        var district = labels.FirstOrDefault(l => l.text.StartsWith("辖区"));
        var identity = labels.FirstOrDefault(l => l.text == "玩家 · 在线");
        float scale = ((UiGo)typeof(NetMenus).GetField("_panel", Hidden).GetValue(null)).transform.localScale.x;
        check("UI consolidation: compact identity metadata and district remain readable and complete",
            district != null && identity != null && identity.fontSize * scale >= 11.99f
                && district.GetPreferredValues(district.text, 450f, float.PositiveInfinity).y
                    <= district.rectTransform.sizeDelta.y - 4f,
            "identity pixels=" + identity?.fontSize * scale + " district=" + district?.text);
        Set("_textType", typeof(Label));
        NetBases.Fallen("consolidation-compact-hq", 0);
    }
}
