using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using IFZ.ModPack;
using UnityEngine;
using static UiArtAuditRegressionTests;

internal static class UiPresentationPolishRegressionTests
{
    private const BindingFlags Hidden = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
    private sealed class NativeMenu
    {
        private readonly UiRect panelsParent;
        public NativeMenu(UiRect surface) { panelsParent = surface; }
    }
    private sealed class MeasuredLabel
    {
        public float fontSize { get; set; }
        public UiRect rectTransform { get; set; }
        public Vector2 GetPreferredValues(string text, float width, float height)
        { return new Vector2(fontSize * 3, fontSize * 1.4f); }
    }
    private static object Get(string name) { return typeof(NetMenus).GetField(name, Hidden).GetValue(null); }
    private static void Set(string name, object value) { typeof(NetMenus).GetField(name, Hidden).SetValue(null, value); }
    private static object Call(string name, params object[] args)
    { return typeof(NetMenus).GetMethods(Hidden).Single(m => m.Name == name && m.GetParameters().Length == args.Length).Invoke(null, args); }
    private static Label Caption(string value)
    { return UiGo.All.Where(g => g.activeInHierarchy).Select(g => g.GetComponent(typeof(Label))).OfType<Label>().FirstOrDefault(l => l.text == value); }
    private static void Click(string value)
    {
        Label caption = Caption(value);
        var button = caption?.gameObject.transform.parent?.gameObject.GetComponent(typeof(Button)) as Button;
        if (button != null && button.interactable) button.onClick.Invoke();
    }

    internal static void Run(Action<string, bool, string> check)
    {
        var peers = NetPeerRegistry.Snapshot();
        try
        {
            var tight = new MeasuredLabel { rectTransform = new UiRect { sizeDelta = new Vector2(138, 20) } };
            NativeTypography.Register(tight, 14f, .7f);
            check("UI polish: font compensation respects a fixed native line height",
                tight.GetPreferredValues("国Ag", 138, 20).y <= 20f && tight.fontSize >= 14f,
                "a readable-size target cannot grow glyphs beyond their actual text rectangle");
            typeof(UiArtAuditRegressionTests).GetMethod("Bind", Hidden).Invoke(null, new object[] { typeof(NetMenus) });
            NetPeerRegistry.Reset();
            var host = NetPeerRegistry.Join("房主", "ui-polish-host");
            NetMenus.Hosting = () => true; NetMenus.SessionActive = () => true; NetMenus.ConnectionPending = () => false;
            NetMenus.MySeat = () => host.Owner; NetMenus.RoomCode = () => "ABC234";
            NetMenus.StatusLine = () => "房间正常运行";
            Set("_bound", true); Set("_canvasType", typeof(Canvas)); Set("_root", null); Set("_tab", 0);
            var native = new UiGo("compact native parent", new[] { typeof(UiRect) });
            ((UiRect)native.transform).sizeDelta = new Vector2(720, 640);
            NativeMount.Remember(new NativeMenu((UiRect)native.transform));
            Set("_menuType", typeof(NativeMenu));
            UiGo.All.Clear(); NetMenus.Open();
            var panel = UiGo.All.Last(g => g.name == "Panel");
            float scale = panel.transform.localScale.x;
            var identity = (Label)Get("_identityLabel");
            var footer = (Label)Get("_noticeLabel");
            check("UI polish: compact native parents retain readable body and auxiliary type",
                identity.fontSize * scale >= 13.99f && footer.fontSize * scale >= 11.99f,
                "body=" + identity.fontSize * scale + " auxiliary=" + footer.fontSize * scale);
            check("UI polish: compact controls retain a usable native click surface",
                UiGo.All.Where(go => go.activeInHierarchy && go.GetComponent(typeof(Button)) is Button)
                    .All(go => ((UiRect)go.transform).sizeDelta.y * scale >= 31.99f),
                "small controls must not shrink below 32 logical screen units");

            ((UiRect)native.transform).sizeDelta = new Vector2(1280, 900);
            Call("FitPanel");
            check("UI polish: returning to a roomy parent restores normal typography",
                Math.Abs(panel.transform.localScale.x - 1f) < .001f && Math.Abs(identity.fontSize - 16f) < .001f,
                "font compensation must not accumulate after a resize");

            TacticalFooter(check, (UiRect)native.transform);
            TradeIdentity(check);
            ReadingAnchor(check, (UiRect)native.transform);
            DiplomacyAnchor(check);
            FullPlayerIdentity(check);
            CompactPlayerTargets(check, (UiRect)native.transform);
            AdminTargets(check, (UiRect)native.transform);
        }
        finally { UiArtAuditRegressionTests.Input.DeferActivation = false; NetPeerRegistry.ApplyRoster(peers); }
    }

    private static void TacticalFooter(Action<string, bool, string> check, UiRect surface)
    {
        string hint = new string('辖', 80);
        var board = NetView.BuildBoard(null, false, 0, 0, true, 1, 15, null, hint);
        check("UI polish: tactical footer retains text for its actual full-width destination",
            board.Footer.Contains(hint), "80 characters fit the two full-width rows instead of a retired side column");
        NetMenus.Hosting = () => false; NetMenus.Situation = () => board;
        Set("_tab", 5); Call("RebuildPanel");
        var map = (Label)Get("_situationLabel");
        var bounds = (UiRect)map.gameObject.transform;
        check("UI polish: tactical map is centered in a column proportionate to the square map",
            map.alignment == Align.Center && bounds.sizeDelta.x - 29f * .6f * map.fontSize <= 48f,
            "column=" + bounds.sizeDelta.x + " glyph span=" + 29f * .6f * map.fontSize);
        check("UI polish: full-width tactical footer displays the retained long hint",
            ((Label)Get("_situationFooter")).text.Contains(hint), "the display layer must use the same width budget as the data");
        surface.sizeDelta = new Vector2(640, 480); Call("FitPanel");
        map = (Label)Get("_situationLabel"); bounds = (UiRect)map.gameObject.transform;
        check("UI polish: compact tactical maps retain every grid column and row",
            (NetView.BoardCols + 2) * .6f * map.fontSize <= bounds.sizeDelta.x - 4
                && (NetView.BoardRows + 2) * 1.25f * map.fontSize <= bounds.sizeDelta.y - 4,
            "grid font=" + map.fontSize + " area=" + bounds.sizeDelta.x + "x" + bounds.sizeDelta.y);
        surface.sizeDelta = new Vector2(1280, 900); Call("FitPanel");
        NetView.ShowChat(new string('界', 4096));
        board = NetView.BuildBoard(null, false, 0, 0, true, 1, 15); Call("RefreshSituation", true);
        var boundedFooter = (Label)Get("_situationFooter");
        check("UI polish: oversized tactical chat is capped by the actual footer rectangle",
            boundedFooter.text.EndsWith(UiText.Ellipsis)
                && Math.Ceiling(UiText.WidthEm(UiText.StripTags(boundedFooter.text)) / ((764f - 4f) / boundedFooter.fontSize))
                    * boundedFooter.fontSize * 1.25f <= 94f - 4f
                && board.Footer.Contains(new string('界', 4096)),
            "the full report and compact footer have distinct, verified presentation budgets");
        NetView.ShowChat("");
        NetMenus.Hosting = () => true;
    }

    private static void TradeIdentity(Action<string, bool, string> check)
    {
        string recipient = "华北联合幸存者总部基地甲";
        NetMenus.TradeSelection = () => new NetMenus.TradeFields { Recipient = recipient, Cargo = "罐头", Amount = "10", ReturnCargo = "弹药", Escort = "第一小队" };
        Set("_tab", 2); Call("RebuildPanel");
        var first = ((object[])Get("_tradeValues"))[0] as Label;
        string before = first?.text;
        recipient = "华北联合幸存者总部基地乙"; Call("RefreshTradeSelection");
        check("UI polish: long trade recipients with a shared prefix remain distinguishable",
            before != first.text && before.Contains("甲") && first.text.Contains("乙"),
            "first=" + before + " second=" + first.text);
        check("UI polish: trade offers a visible route to the complete order identity",
            Caption("查看完整货单") != null, "truncation must retain a full recipient and cargo inspection route");
        var popup = BindPopup();
        Click("查看完整货单");
        check("UI polish: the complete trade order exposes the exact untruncated recipient",
            popup.Open && popup.Body.Contains("华北联合幸存者总部基地乙") && popup.Body.Contains("第一小队"),
            "the actual native details action must show the chosen identity and escort");
        popup.Press("知道了"); NetMenus.Open();
    }

    private static void ReadingAnchor(Action<string, bool, string> check, UiRect surface)
    {
        var history = Enumerable.Range(1, 40).Select(i => "消息" + i.ToString("D2")).ToList();
        NetMenus.ChatHistory = () => history;
        Set("_chatPage", 0); Set("_tab", 6); Call("RebuildPanel");
        var input = (UiArtAuditRegressionTests.Input)Get("_chatInput");
        input.text = "正在编辑的消息"; input.isFocused = true;
        input.caretPosition = 3; input.selectionAnchorPosition = 1; input.selectionFocusPosition = 3;
        Call("RebuildPanel");
        var restored = (UiArtAuditRegressionTests.Input)Get("_chatInput");
        check("UI polish: automatic body refresh preserves chat focus and text selection",
            restored.isFocused && restored.text == "正在编辑的消息" && restored.caretPosition == 3
                && restored.selectionAnchorPosition == 1 && restored.selectionFocusPosition == 3,
            "a roster or viewport update cannot interrupt typing or move its selection");
        UiArtAuditRegressionTests.Input.DeferActivation = true;
        Call("RebuildPanel");
        Call("RebuildPanel");
        var deferred = (UiArtAuditRegressionTests.Input)Get("_chatInput");
        deferred.CompleteActivation();
        Call("TickInput");
        check("UI polish: deferred native input activation restores the original selection after repeated refreshes",
            deferred.isFocused && deferred.caretPosition == 3 && deferred.selectionAnchorPosition == 1
                && deferred.selectionFocusPosition == 3,
            "TMP LateUpdate activation must not replace the saved selection with the end of the draft");
        Call("RebuildPanel");
        var closed = (UiArtAuditRegressionTests.Input)Get("_chatInput");
        NetMenus.Close(); closed.CompleteActivation(); Call("TickInput");
        check("UI polish: closing chat cancels a pending input focus restoration",
            !closed.isFocused && !closed.ActivationPending,
            "an obsolete restoration cannot run after the room panel has closed");
        UiArtAuditRegressionTests.Input.DeferActivation = false;
        NetMenus.Open();
        var editing = (UiArtAuditRegressionTests.Input)Get("_chatInput"); editing.isFocused = true;
        UiArtAuditRegressionTests.Input.DeferActivation = true;
        Call("RebuildPanel");
        var interrupted = (UiArtAuditRegressionTests.Input)Get("_chatInput");
        var popup = BindPopup(); DecisionPanel.ShowMessage("原生窗口正在等待操作。", "原生通知", "知道了", null);
        Call("TickInput"); interrupted.CompleteActivation();
        check("UI polish: a native notification cancels deferred chat activation",
            popup.Open && !interrupted.isFocused && !interrupted.ActivationPending,
            "chat restoration must not take keyboard focus from a native modal");
        popup.Press("知道了"); UiArtAuditRegressionTests.Input.DeferActivation = false;
        var spaced = (UiArtAuditRegressionTests.Input)Get("_chatInput");
        spaced.text = "  正在编辑的消息  "; spaced.isFocused = true;
        spaced.caretPosition = spaced.selectionAnchorPosition = spaced.selectionFocusPosition = 2;
        Call("RebuildPanel");
        check("UI polish: rebuilding chat preserves draft whitespace and its caret position",
            ((UiArtAuditRegressionTests.Input)Get("_chatInput")).text == "  正在编辑的消息  "
                && ((UiArtAuditRegressionTests.Input)Get("_chatInput")).caretPosition == 2,
            "draft storage must preserve what the player is editing before submission");
        Call("StepChatPage", 1);
        string read = ((Label)Get("_chatHistoryLabel")).text;
        history.RemoveAt(0); history.Add("消息41"); Call("RefreshChat");
        check("UI polish: incoming messages do not move an older chat reading page",
            ((Label)Get("_chatHistoryLabel")).text == read, "history refresh must keep the visible reading context");
        string anchor = read.Split('\n')[0];
        surface.sizeDelta = new Vector2(640, 480); Call("FitPanel");
        check("UI polish: shrinking chat keeps the message being read in view",
            ((Label)Get("_chatHistoryLabel")).text.Contains(anchor), "reading anchor=" + anchor);
        surface.sizeDelta = new Vector2(1280, 900); Call("FitPanel");
        check("UI polish: enlarging chat keeps the same history anchor",
            ((Label)Get("_chatHistoryLabel")).text.Contains(anchor), "reading anchor=" + anchor);
        for (int i = 0; i < 5; i++) Call("StepChatPage", -1);
        check("UI polish: explicitly returning to newest chat resumes live messages",
            ((Label)Get("_chatHistoryLabel")).text.Contains("消息41"), "the stable history view must not freeze the live page");
        CheckNotificationInputOwnership(check);
    }

    private static void CheckNotificationInputOwnership(Action<string, bool, string> check)
    {
        object mounted = Get("_mountedInNative");
        var send = NetMenus.SendChat;
        bool hadEscape = UnityEngine.Input.Down.TryGetValue(KeyCode.Escape, out bool escape);
        int sent = 0;
        var input = (UiArtAuditRegressionTests.Input)Get("_chatInput");
        try
        {
            Set("_mountedInNative", false); Set("_openClock", 1f);
            NetMenus.SendChat = (line, id) => { if (line == "保留的聊天草稿") sent++; };
            input.text = "保留的聊天草稿"; input.isFocused = true;
            var popup = BindPopup();
            DecisionPanel.ShowMessage("请先处理当前通知。", "原生通知", "知道了", null);
            UnityEngine.Input.Down[KeyCode.Escape] = true;
            Call("TickInput");
            check("UI polish: a notification owns Escape over the private-canvas room",
                popup.Open && NetMenus.PanelOpen, "the first Escape may not close the page behind a native notification");
            check("UI polish: a notification releases ordinary chat focus without losing the draft",
                !input.isFocused && input.text == "保留的聊天草稿",
                "already focused chat is covered as well as pending TMP activation");
            input.onSubmit.Invoke(input.text);
            check("UI polish: submit from the covered chat input cannot send through a notification",
                sent == 0 && input.text == "保留的聊天草稿", "the event remains bound to the production chat builder");
            popup.Press("知道了"); input.onSubmit.Invoke(input.text);
            check("UI polish: dismissing the notification restores normal draft submission",
                sent == 1 && input.text == "保留的聊天草稿", "submission resumes and still waits for the host receipt");
        }
        finally
        {
            DecisionPanel.Reset(); NetMenus.SendChat = send;
            Set("_mountedInNative", mounted); Set("_chatPendingId", 0);
            if (hadEscape) UnityEngine.Input.Down[KeyCode.Escape] = escape; else UnityEngine.Input.Down.Remove(KeyCode.Escape);
        }
    }

    private static void DiplomacyAnchor(Action<string, bool, string> check)
    {
        NetPeerRegistry.Reset(); NetPeerRegistry.Join("房主", "ui-polish-host");
        var others = new List<NetPeer>();
        for (int i = 1; i <= 9; i++)
        {
            if (i >= 8) others[i - 2].Active = false;
            var peer = NetPeerRegistry.Join("殖民地" + i, "ui-polish-peer-" + i);
            if (peer != null) others.Add(peer);
        }
        if (others.Count != 9) { check("UI polish: historical diplomacy fixture has a second page", false, "count=" + others.Count); return; }
        NetPeer target = others[8]; target.Active = false;
        Set("_diplomacyOwner", target.Owner);
        ((int[])Get("ListPages"))[4] = 1; Set("_tab", 4); Call("RebuildPanel");
        string before = (string)Get("_diplomacyOwner");
        target.Active = true; Call("RebuildPanel");
        check("UI polish: presence sorting never silently changes the selected diplomacy target",
            before == target.Owner && (string)Get("_diplomacyOwner") == target.Owner && Caption("殖民地9") != null,
            "selection follows the same colony across the eight-row page boundary");
        Click("下一页");
        check("UI polish: explicit diplomacy paging can still choose the next page",
            ((int[])Get("ListPages"))[4] == 1 && (string)Get("_diplomacyOwner") != target.Owner,
            "only deliberate paging may replace the selected page's context");
    }

    private static NativeDialogOverhaulRegressionTests.Popup BindPopup()
    {
        DecisionPanel.Reset();
        var popup = new NativeDialogOverhaulRegressionTests.Popup();
        Type panel = typeof(DecisionPanel), button = typeof(NativeDialogOverhaulRegressionTests.Button);
        foreach (var field in new Dictionary<string, object> {
            { "_popup", popup }, { "_settingsType", button },
            { "_popupShow", popup.GetType().GetMethod("Show") },
            { "_settingsText", button.GetMethod("SetText") }, { "_settingsAction", button.GetMethod("SetAction") } })
            panel.GetField(field.Key, Hidden).SetValue(null, field.Value);
        return popup;
    }

    private static void FullPlayerIdentity(Action<string, bool, string> check)
    {
        var peer = NetPeerRegistry.Peers.First(p => p.Owner != NetMenus.MySeat());
        peer.Name = "华北联合幸存者总部基地甲";
        Set("_tab", 1); ((int[])Get("ListPages"))[1] = 0; Call("RebuildPanel");
        Label name = UiGo.All.Where(go => go.activeInHierarchy).Select(go => go.GetComponent(typeof(Label))).OfType<Label>()
            .FirstOrDefault(label => label.text.Contains("华北"));
        var button = name?.gameObject.transform.parent?.gameObject.GetComponent(typeof(Button)) as Button;
        var popup = BindPopup();
        if (button != null && button.interactable) button.onClick.Invoke();
        check("UI polish: the player list exposes a complete name through its native identity action",
            button != null && popup.Open && popup.Body.Contains(peer.Name),
            "an ellipsis may shorten the row but must not hide the player's identity permanently");
        popup.Press("知道了"); NetMenus.Open();
    }

    private static void CompactPlayerTargets(Action<string, bool, string> check, UiRect surface)
    {
        surface.sizeDelta = new Vector2(640, 480); Call("FitPanel");
        var rows = UiGo.All.Where(go => go.activeInHierarchy && go.name == "Player identity")
            .Select(go => (UiRect)go.transform).OrderByDescending(rect => rect.anchoredPosition.y).ToList();
        bool separate = rows.Count == 8;
        for (int i = 1; i < rows.Count; i++)
            separate &= rows[i - 1].anchoredPosition.y - rows[i - 1].sizeDelta.y / 2f
                >= rows[i].anchoredPosition.y + rows[i].sizeDelta.y / 2f + 1f;
        check("UI polish: compact eight-player identity controls never overlap adjacent rows",
            separate, "a minimum click target must respect the fixed row slot; rows=" + rows.Count);
        surface.sizeDelta = new Vector2(1280, 900); Call("FitPanel");
    }

    private static void AdminTargets(Action<string, bool, string> check, UiRect surface)
    {
        var ids = (HashSet<string>)typeof(NetAdmin).GetField("BannedIds", Hidden).GetValue(null);
        var names = (HashSet<string>)typeof(NetAdmin).GetField("BannedNames", Hidden).GetValue(null);
        string[] savedIds = ids.ToArray(), savedNames = names.ToArray();
        Action<string> savedUnban = NetMenus.Unban;
        try
        {
            ids.Clear(); names.Clear();
            for (int i = 1; i <= 8; i++) names.Add("placement-player-" + i);
            string[] keys = NetAdmin.Keys().ToArray();
            string clicked = null;
            NetMenus.Unban = key => clicked = key;
            Set("_tab", 3); ((int[])Get("ListPages"))[3] = 0; Call("RebuildPanel");
            foreach (Vector2 size in new[] { new Vector2(1280, 900), new Vector2(720, 640),
                new Vector2(640, 480), new Vector2(1280, 900) })
            {
                surface.sizeDelta = size; Call("FitPanel");
                var rows = AdminRows();
                bool separate = rows.Count == 8, correctTargets = separate;
                for (int i = 0; i < rows.Count; i++)
                {
                    UiRect row = rows[i];
                    float bottom = row.anchoredPosition.y - row.sizeDelta.y / 2f;
                    if (i + 1 < rows.Count)
                        separate &= bottom >= rows[i + 1].anchoredPosition.y + rows[i + 1].sizeDelta.y / 2f + 1f;
                    foreach (float y in new[] { row.anchoredPosition.y, bottom + 1f })
                    {
                        // Later siblings win raycasts where two button rectangles overlap.
                        UiRect hit = AdminRows().LastOrDefault(rect => y <= rect.anchoredPosition.y + rect.sizeDelta.y / 2f
                            && y >= rect.anchoredPosition.y - rect.sizeDelta.y / 2f);
                        clicked = null;
                        (hit?.gameObject.GetComponent(typeof(Button)) as Button)?.onClick.Invoke();
                        correctTargets &= clicked == keys[i];
                    }
                }
                string viewport = size.x + "x" + size.y;
                check("UI placement: all eight admin buttons remain separated at " + viewport,
                    separate && rows.All(rect => rect.anchoredPosition.y + rect.sizeDelta.y / 2f <= 102f
                        && rect.anchoredPosition.y - rect.sizeDelta.y / 2f >= -239f),
                    "scaled click surfaces must fit between the heading and footer; rows=" + rows.Count);
                check("UI placement: admin row edges act on the displayed player at " + viewport,
                    correctTargets, "clicks near a row edge must never unban its neighbour");
                if (size.x == 1280)
                    check("UI placement: enlarging admin restores its original button height",
                        rows.Count == 8 && rows.All(rect => Math.Abs(rect.sizeDelta.y - 32f) < .001f),
                        "minimum click-target compensation cannot accumulate across resizes");
            }
        }
        finally
        {
            ids.Clear(); foreach (string id in savedIds) ids.Add(id);
            names.Clear(); foreach (string name in savedNames) names.Add(name);
            NetMenus.Unban = savedUnban;
        }
    }

    private static List<UiRect> AdminRows()
    {
        return UiGo.All.Where(go => go.activeInHierarchy).Select(go => go.GetComponent(typeof(Label)))
            .OfType<Label>().Where(label => label.text == "解封")
            .Select(label => (UiRect)label.gameObject.transform.parent)
            .OrderByDescending(rect => rect.anchoredPosition.y).ToList();
    }
}
