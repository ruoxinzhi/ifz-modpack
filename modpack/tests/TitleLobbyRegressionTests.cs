using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using System.Diagnostics;
using IFZ.ModPack;
using static UiArtAuditRegressionTests;

internal static class TitleLobbyRegressionTests
{
    private const BindingFlags Hidden = BindingFlags.NonPublic | BindingFlags.Static;

    private sealed class NativeMenu
    {
        private readonly UiRect panelsParent = NativeSurface();
        public int NewCalls, LoadCalls;
        public void ShowCitySearch() { NewCalls++; }
        private void LoadGame() { LoadCalls++; }
    }

    private sealed class NativeTitleList
    {
        public NativeButton settingsBtn;
        public UiRect menuPanel;
        private readonly UiRect panelsParent;
        public NativeTitleList(UiRect panel) { menuPanel = panelsParent = panel; }
    }

    private sealed class NativeButton : Part
    {
        public Label buttonText;
        public Action<object> Listener;
    }

    private sealed class NativeLoadWindow : Part { }
    private sealed class NativeKeyboard { public bool IsCancelAction() { return true; } }

    public static void Run(Action<string, bool, string> check)
    {
        RegressionLifecycle.OpenNetworkWork();
        Type type = typeof(MenuInject);
        MethodInfo bind = typeof(UiArtAuditRegressionTests).GetMethod("Bind", Hidden);
        var saved = new[] { type, typeof(NativeMount) }.SelectMany(t => t.GetFields(Hidden)).Where(f => !f.IsInitOnly && !f.IsLiteral)
            .ToDictionary(f => f, f => f.GetValue(null));
        var rooms = (List<NetLobby.Room>)type.GetField("_lobbyRooms", Hidden).GetValue(null);
        var oldRooms = new List<NetLobby.Room>(rooms);
        try
        {
            bind.Invoke(null, new object[] { type });
            type.GetField("_root", Hidden).SetValue(null, null);
            Set(type, "_titleMenu", null);
            NativeMount.Remember(new NativeTitleList(NativeSurface()));
            MenuInject.Show();
            CheckInputTypography(type, check);

            check("UI title lobby: search starts in its own tab with direct and host actions available",
                Find("TitleLobby.Browse").activeSelf && !Find("TitleLobby.Direct").activeSelf && !Find("TitleLobby.Host").activeSelf
                && Find("TitleLobby.Tab.Direct") != null && Find("TitleLobby.Tab.Host") != null,
                "only discovery should be visible by default");

            var found = new List<NetLobby.Room>();
            for (int i = 0; i < 9; i++) found.Add(new NetLobby.Room
            {
                Code = "ABC23" + (i + 2), Name = "完整的房间名称" + i, City = "<b>长沙</b>",
                Players = i == 0 ? NetPeerRegistry.MaxPeers : 2, Ping = 118, Ip = "10.0.0." + (i + 1), Port = 7777
            });
            MethodInfo show = type.GetMethod("ShowLobbyResults", Hidden);
            show.Invoke(null, new object[] { found, 1, 2, "" });
            UiGo first = Find("TitleLobby.Room.0");
            var labels = UiGo.All.Where(g => g.transform.parent == first?.transform).Select(g => g.GetComponent(typeof(Label))).OfType<Label>().ToList();
            check("UI title lobby: the row identifies the directory round trip in milliseconds",
                labels.Exists(l => l.text == "大厅 " + found[0].Ping + " ms"), "directory ms=" + found[0].Ping);
            check("UI title lobby: complete room names and occupancy preserve proved reconnect access to a full room",
                labels.Exists(l => l.text == found[0].Name && !l.richText)
                && labels.Exists(l => l.text.Contains("长沙") && !l.richText)
                && ((Button)Find("TitleLobby.Join.0").GetComponent(typeof(Button))).interactable,
                "only the host can determine whether this key replaces an existing connection");
            check("UI title lobby: runtime layout fits the modal and search controls clear the first row",
                Into("TitleLobby.Title", "TitleLobby.Panel") && Into("TitleLobby.Feedback", "TitleLobby.Panel")
                && Into("TitleLobby.Close", "TitleLobby.Panel") && Into("TitleLobby.Tab.Host", "TitleLobby.Panel")
                && Into("TitleLobby.SearchInput", "TitleLobby.Browse")
                && Into("TitleLobby.Room.3", "TitleLobby.Browse") && Into("TitleLobby.Join.0", "TitleLobby.Room.0")
                && !Overlap("TitleLobby.SearchInput", "TitleLobby.Search") && !Overlap("TitleLobby.SearchStatus", "TitleLobby.Room.0")
                && !Overlap("TitleLobby.RoomName", "TitleLobby.Join.3") && !Overlap("TitleLobby.SearchInput", "TitleLobby.Room.0"),
                "uses production-built RectTransform children, not a second layout description");
            check("UI title lobby: switching to solo and dismissing the window have distinct hit areas",
                !Overlap("TitleLobby.Solo", "TitleLobby.Close") && !Overlap("TitleLobby.PlayerName", "TitleLobby.Solo"),
                "a close click must not share a hit area with a mode change");
            check("UI title lobby: clickables have a target graphic and centered non-raycast captions",
                UiGo.All.Where(g => g.name.StartsWith("TitleLobby.") && g.GetComponent(typeof(Button)) is Button)
                    .All(g => ((Button)g.GetComponent(typeof(Button))).targetGraphic is Image
                        && ((Label)Find(g.name + ".Label").GetComponent(typeof(Label))).alignment == Align.Center
                        && !((Label)Find(g.name + ".Label").GetComponent(typeof(Label))).raycastTarget),
                "the label must not intercept its native uGUI button");

            Click("TitleLobby.Next");
            Click("TitleLobby.Next");
            check("UI title lobby: the ninth result remains visible and joinable",
                Descendants(Find("TitleLobby.Room.0")).Any(l => l.text == found[8].Name)
                && ((Button)Find("TitleLobby.Join.0").GetComponent(typeof(Button))).interactable
                && !((Button)Find("TitleLobby.Next").GetComponent(typeof(Button))).interactable,
                "pagination must reach every result and stop on the last page");

            show.Invoke(null, new object[] { new List<NetLobby.Room>(), 0, 2, "" });
            string offline = ((Label)Find("TitleLobby.SearchStatus").GetComponent(typeof(Label))).text;
            show.Invoke(null, new object[] { new List<NetLobby.Room>(), 1, 2, "灰堡" });
            string empty = ((Label)Find("TitleLobby.SearchStatus").GetComponent(typeof(Label))).text;
            check("UI title lobby: unavailable directory and empty result are distinct and rows cannot be joined",
                offline.Contains("连不上") && !offline.Contains("更新") && empty.Contains("没有") && !Find("TitleLobby.Room.0").activeSelf,
                "offline=" + offline + " empty=" + empty);
            CheckSearchFeedback(type, show, check);

            Click("TitleLobby.Tab.Direct"); MenuInject.Hide(); MenuInject.Show();
            check("UI title lobby: reopened direct mode keeps its selected tab and LAN discovery affordance",
                Find("TitleLobby.Direct").activeSelf && !Find("TitleLobby.Browse").activeSelf && Find("TitleLobby.Lan.Join") != null
                && (bool)type.GetField("_scanningTitleLan", Hidden).GetValue(null),
                "the direct workflow must not be replaced by discovery when reopened");
            type.GetMethod("RenderTitleLan", Hidden).Invoke(null, new object[] { new List<NetDiscovery.Peer>() });
            check("UI title lobby: manual address stays available without a LAN beacon and parses an explicit port",
                Find("TitleLobby.DirectInput").activeSelf && !Find("TitleLobby.Lan.Room").activeSelf
                && ValidAddress(type, "192.168.1.80:8123", "192.168.1.80", 8123)
                && ValidAddress(type, " 26.4.5.6 ： 8111 ", "26.4.5.6", 8111)
                && ValidAddress(type, "ABC234", "ABC234", 7777),
                "a firewall that blocks broadcast does not block play");
            var mapping = new NetMenuConfig.Draft { Role = NetMenuConfig.RoleJoin };
            var parse = type.GetMethod("ReadDirectAddress", Hidden);
            parse.Invoke(null, new object[] { mapping, "localhost:17777", 7777 });
            bool mapped = NetMenuConfig.Refusal(mapping) == null && mapping.Port == 17777 && mapping.HostIp == "127.0.0.1";
            parse.Invoke(null, new object[] { mapping, "127.0.0.1", 7777 });
            check("Virtual LAN: local forwarding requires an explicit manual port and cannot come from a room row",
                mapped && NetMenuConfig.Refusal(mapping) != null && !NetMenuConfig.RemoteIp("127.0.0.1")
                && !NetMenuConfig.RemoteIp("127.0.0.2") && !NetMenuConfig.RemoteIp("0.0.0.0"), "manual address validation");
            Click("TitleLobby.Tab.Host");
            check("UI title lobby: create room keeps two distinct native transitions",
                Find("TitleLobby.Host").activeSelf && !Find("TitleLobby.Direct").activeSelf
                && Find("TitleLobby.Host.New") != null && Find("TitleLobby.Host.Load") != null,
                "new game and saved-game hosting are separate actions");
            MethodInfo transition = type.GetMethod("TitleHostTransition", Hidden);
            var native = new NativeMenu();
            ((MethodInfo)transition.Invoke(null, new object[] { native, false })).Invoke(native, null);
            ((MethodInfo)transition.Invoke(null, new object[] { native, true })).Invoke(native, null);
            check("UI title lobby: hosting reaches the native city picker and private native load path",
                native.LoadCalls == 1 && native.NewCalls == 1,
                "both actions call their own game menu handler");
            string unavailable = MenuInject.StartMode(NetMenuConfig.RoleHost);
            check("UI title lobby: unavailable native picker leaves an actionable error and an open lobby",
                MenuInject.PanelOpen && !string.IsNullOrEmpty(unavailable)
                && ((Label)Find("TitleLobby.Feedback").GetComponent(typeof(Label))).text == unavailable,
                "the dialog may not disappear or queue an unrelated game launch");
            CheckNativeEntryOwnership(type, check);
            CheckNativeSaveOwnership(type, check);
            CheckTitleJoinFeedback(type, bind, check);
        }
        catch (Exception e) { check("UI title lobby: runtime controls are present and wired", false, e.ToString()); }
        finally
        {
            MenuInject.Hide();
            foreach (var entry in saved) entry.Key.SetValue(null, entry.Value);
            rooms.Clear(); rooms.AddRange(oldRooms);
            UiGo.All.Clear();
        }
    }

    private static UiGo Find(string name) { return UiGo.All.LastOrDefault(g => g.name == name); }

    private static void CheckInputTypography(Type type, Action<string, bool, string> check)
    {
        var inputs = new[] { "TitleLobby.SearchInput", "TitleLobby.DirectInput", "TitleLobby.Host.Name", "TitleLobby.Host.Port" }
            .Select(Find).Where(go => go != null).Select(go => go.GetComponent(typeof(Input))).OfType<Input>().ToList();
        check("UI title lobby: input text and placeholders retain the intended normal size",
            inputs.Count == 4 && inputs.All(input => input.textComponent.fontSize == 17f && input.placeholder.fontSize == 17f),
            "normal-size inputs=" + inputs.Count);
        check("UI title lobby: all four input texts and placeholders are vertically centered",
            inputs.Count == 4 && inputs.All(input => input.textComponent.alignment == Align.Left
                && input.placeholder.alignment == Align.Left),
            "search, direct address, room name and expanded port must align with adjacent buttons");
        type.GetField("_titleTextScale", Hidden).SetValue(null, .7f);
        NativeTypography.Apply(type.GetField("_titlePanel", Hidden).GetValue(null), typeof(Label), .7f);
        bool readable = inputs.All(input => input.textComponent.fontSize * .7f >= 13.99f);
        type.GetField("_titleTextScale", Hidden).SetValue(null, 1f);
        NativeTypography.Apply(type.GetField("_titlePanel", Hidden).GetValue(null), typeof(Label), 1f);
        check("UI title lobby: input typography restores after compact scaling",
            readable && inputs.All(input => input.textComponent.fontSize == 17f && input.placeholder.fontSize == 17f),
            "readable compensation must not replace the registered 17-point design");
    }

    private static bool ValidAddress(Type type, string input, string target, int port)
    {
        object[] args = { input, 7777 };
        type.GetMethod("SplitTitleAddress", Hidden).Invoke(null, args);
        return (string)args[0] == target && (int)args[1] == port;
    }

    private static void CheckNativeEntryOwnership(Type type, Action<string, bool, string> check)
    {
        int settingsClicks = 0;
        Action<object> original = unused => settingsClicks++;
        var list = new UiGo("Native title list", new[] { typeof(UiRect) });
        ((UiRect)list.transform).sizeDelta = new UnityEngine.Vector2(1280, 900);
        var go = new UiGo("Native title button", new[] { typeof(UiRect) });
        go.transform.parent = list.transform;
        ((UiRect)go.transform).sizeDelta = new UnityEngine.Vector2(300, 60);
        var native = (NativeButton)go.AddComponent(typeof(NativeButton));
        native.buttonText = new Label { text = "设置" }; native.Listener = original;
        var menu = new NativeTitleList((UiRect)list.transform) { settingsBtn = native };
        Set(type, "_menuButtonType", typeof(NativeButton));
        Set(type, "_sourceButton", typeof(NativeTitleList).GetField("settingsBtn"));
        Set(type, "_exitButton", null);
        Set(type, "_menuPanel", typeof(NativeTitleList).GetField("menuPanel"));
        Set(type, "_buttonText", typeof(NativeButton).GetField("buttonText"));
        var fallbackList = new UiGo("early title fallback list", new[] { typeof(UiRect) });
        type.GetMethod("AddFallback", Hidden).Invoke(null, new object[] { fallbackList.transform });
        var earlyEntry = type.GetField("_pendingClone", Hidden).GetValue(null) as UiTransform;
        MenuInject.ShowPanelPostfix(menu);
        check("UI title lobby: a new title menu retires an earlier fallback",
            earlyEntry != null && !earlyEntry.gameObject.activeSelf && earlyEntry.parent == null
                && type.GetField("_pendingClone", Hidden).GetValue(null) is UiTransform pending && pending.parent == list.transform,
            "the new native list must own the only multiplayer entry");
        MenuInject.TickPlace(); MenuInject.TickPlace();
        MenuInject.ShowPanelPostfix(menu);
        var entry = list.transform.Children.Single(t => t.name == "IFZ.ModPack.MultiplayerButton").gameObject;
        var button = (Button)entry.GetComponent(typeof(Button));
        var handler = (Delegate)typeof(ClickEvent).GetField("_handler", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(button.onClick);
        bool ownsExactlyOne = handler.GetInvocationList().Length == 1 && entry.activeSelf;
        bool oldStarted = ZenjectExtensions.Installers.GameInitializer.IsGameStarted;
        ZenjectExtensions.Installers.GameInitializer.IsGameStarted = false;
        try
        {
            button.onClick.Invoke();
            bool opened = MenuInject.PanelOpen;
            Click("TitleLobby.Close");
            bool closed = opened && !MenuInject.PanelOpen;
            button.onClick.Invoke();
            bool reopened = MenuInject.PanelOpen;
            Set(type, "_openClock", .3f);
            Set(type, "_titleCancelInput", typeof(NativeKeyboard).GetMethod("IsCancelAction"));
            type.GetMethod("TitleKeyboardPrefix", Hidden).Invoke(null, new object[] { new NativeKeyboard() });
            check("UI title lobby: the owned entry opens and closes through button and Escape",
                closed && reopened && !MenuInject.PanelOpen && settingsClicks == 0,
                "the native settings action must stay untouched throughout both cycles");
            type.GetMethod("DropOwnedEntry", Hidden).Invoke(null, null);
            button.onClick.Invoke();
            check("UI title lobby: a retired entry cannot reopen the lobby",
                !entry.activeSelf && entry.transform.parent == null && !MenuInject.PanelOpen,
                "callbacks must be invalidated before Unity destroys the old object");
        }
        finally { ZenjectExtensions.Installers.GameInitializer.IsGameStarted = oldStarted; }
        native.Listener(null);
        check("UI title lobby: an owned entry binds once and leaves the native button intact",
            ownsExactlyOne && ReferenceEquals(original, native.Listener) && settingsClicks == 1
            && native.buttonText.text == "设置" && go.activeSelf,
            "reopening must not add another click route or alter native state");
    }

    private static void CheckSearchFeedback(Type type, MethodInfo show, Action<string, bool, string> check)
    {
        // Bind each footer to the generation that produced it, then complete that search.
        MethodInfo error = type.GetMethod("TitleError", Hidden);
        foreach (int answered in new[] { 0, 1 })
        {
            Set(type, "_lobbySearchGeneration", 54 + answered);
            error.Invoke(null, error.GetParameters().Length == 1
                ? new object[] { "正在更新房间列表" } : new object[] { "正在更新房间列表", 54 + answered });
            show.Invoke(null, new object[] { new List<NetLobby.Room>(), answered, 1, "" });
            string footer = ((Label)Find("TitleLobby.Feedback").GetComponent(typeof(Label))).text;
            check("UI title lobby: a completed search retires its own footer for answered=" + answered,
                footer.Length == 0, "footer=" + footer);
        }
        Set(type, "_lobbySearchGeneration", 60);
        error.Invoke(null, error.GetParameters().Length == 1
            ? new object[] { "正在更新房间列表" } : new object[] { "正在更新房间列表", 60 });
        error.Invoke(null, error.GetParameters().Length == 1
            ? new object[] { "新操作失败，地址无效" } : new object[] { "新操作失败，地址无效", 0 });
        show.Invoke(null, new object[] { new List<NetLobby.Room>(), 1, 1, "" });
        check("UI title lobby: search completion preserves a newer unrelated operation error",
            ((Label)Find("TitleLobby.Feedback").GetComponent(typeof(Label))).text.Contains("地址无效"),
            "an asynchronous search only owns its own footer");
    }

    private static void CheckNativeSaveOwnership(Type type, Action<string, bool, string> check)
    {
        Type network = typeof(NetPatches);
        var saved = new[] { "_pendingSession", "_pendingSince", "_pendingWarned", "_session", "_hosting", "_reconnectAllowed", "_guestRecovery" }
            .Select(name => network.GetField(name, Hidden)).ToDictionary(f => f, f => f.GetValue(null));
        try
        {
            NetPatches.CancelPendingSession();
            Set(network, "_session", null); Set(network, "_hosting", false);
            Set(network, "_reconnectAllowed", false); Set(network, "_guestRecovery", false);
            var window = new NativeLoadWindow { gameObject = new UiGo("Native load window") };
            var data = new object();
            Action<string, object[]> invoke = (name, args) => type.GetMethod(name, Hidden).Invoke(null, args);

            Set(type, "_titleLoadWindow", window);
            invoke("TitleCloseLoadPrefix", null);
            invoke("TitleLoadPathPrefix", new[] { window, "ordinary-save", data });
            invoke("TitleSaveValidationPrefix", new[] { "ordinary-save", data });
            invoke("TitleRunLoadPostfix", new[] { "ordinary-save", data });
            bool cancelled = NetPatches.PendingSession == null;

            Set(type, "_titleLoadWindow", window);
            invoke("TitleLoadPathPrefix", new[] { window, "chosen-save", data });
            invoke("TitleCloseLoadPrefix", null);
            invoke("TitleSaveValidationPrefix", new[] { "chosen-save", data });
            bool waitsForNativeLoad = NetPatches.PendingSession == null;
            invoke("TitleRunLoadPostfix", new[] { "chosen-save", new object() });
            bool rejectsDifferentSave = NetPatches.PendingSession == null;
            invoke("TitleRunLoadPostfix", new[] { "chosen-save", data });
            bool queuesChosenSave = NetPatches.PendingSession == NetMenuConfig.RoleHost;

            Set(type, "_titleHostNewGame", true);
            invoke("CancelTitleNewGame", null);
            bool backsOutOfCity = NetPatches.PendingSession == null;
            check("UI title lobby: cancelling native selection cannot host an unrelated game",
                cancelled && waitsForNativeLoad && rejectsDifferentSave && queuesChosenSave && backsOutOfCity,
                "closing the load list, validation, matching actual load, and backing out of city selection are distinct");
        }
        finally
        {
            foreach (var entry in saved) entry.Key.SetValue(null, entry.Value);
            ModPackHud.SetNetLine("");
        }
    }

    private static void CheckTitleJoinFeedback(Type title, MethodInfo bind, Action<string, bool, string> check)
    {
        Type room = typeof(NetMenus), network = typeof(NetPatches);
        var snapshot = new[] { room, network, typeof(NativeMount), typeof(DecisionPanel) }
            .SelectMany(t => t.GetFields(Hidden | BindingFlags.Public))
            .Where(f => !f.IsLiteral && !f.IsInitOnly).ToDictionary(f => f, f => f.GetValue(null));
        string oldData = UnityEngine.Application.dataPath;
        object oldFound = UnityEngine.Object.Found;
        bool oldStarted = ZenjectExtensions.Installers.GameInitializer.IsGameStarted;
        string directory = Path.Combine(Path.GetTempPath(), "ifz-title-join-" + Guid.NewGuid().ToString("N"));
        var listener = new TcpListener(IPAddress.Loopback, 0);
        Action<string, object[]> call = (name, args) => network.GetMethod(name, Hidden).Invoke(null, args);
        try
        {
            UnityEngine.Application.dataPath = Directory.CreateDirectory(Path.Combine(directory, "Game_Data")).FullName;
            string config = NetMenuConfig.ConfigPath(directory);
            Directory.CreateDirectory(Path.GetDirectoryName(config));
            File.WriteAllText(config, "{}");
            // This UI fixture supplies its own surfaces; an earlier runner stub would
            // rebind them to the minimal non-UI Unity stubs when WriteConfig reloads.
            UnityEngine.Object.Found = null;
            ZenjectExtensions.Installers.GameInitializer.IsGameStarted = false;
            Set(network, "_session", null); Set(network, "_hosting", false);
            Set(network, "_guestRecovery", false); Set(network, "_reconnectAllowed", false);
            NetPatches.CancelPendingSession();
            var nativeTitle = new NativeMenu();
            Set(title, "_titleMenu", nativeTitle);
            NativeMount.Remember(nativeTitle);
            bind.Invoke(null, new object[] { room });
            Set(room, "_bound", true); Set(room, "_root", null);
            NetMenus.Hosting = () => NetPatches.Hosting;
            NetMenus.SessionActive = () => NetPatches.SessionActive;
            NetMenus.ConnectionPending = () => NetPatches.ConnectionPending;
            NetMenus.Leave = () => call("CancelConnectionOrLeave", new object[] { "left by player" });

            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            // The simulated runner is absent. Keep the direct-join fixture on the local listener.
            Set(network, "_applied", false);
            Set(network, "_s", new MultiplayerSection { HostIp = "127.0.0.1", Port = port });
            MenuInject.Show();
            Click("TitleLobby.Tab.Direct");
            ((Input)Find("TitleLobby.DirectInput").GetComponent(typeof(Input))).text = "192.0.2.12:" + port;
            Click("TitleLobby.Direct.Join");
            bool queued = NetPatches.PendingSession == NetMenuConfig.RoleJoin && NetMenus.PanelOpen;
            call("TryPendingSession", null);
            var session = (NetSession)network.GetField("_session", Hidden).GetValue(null);
            bool cancelVisible = UiGo.All.Any(go => go.activeInHierarchy && go.GetComponent(typeof(Label)) is Label label
                && label.text == "退出连接" && go.transform.parent?.gameObject.GetComponent(typeof(Button)) is Button button
                && button.interactable);
            check("UI title lobby: starting the first dial keeps join progress and cancel visible",
                queued && session != null && NetPatches.ConnectionPending && NetMenus.PanelOpen && cancelVisible,
                "queued=" + queued + " session=" + (session != null) + " pending=" + NetPatches.ConnectionPending
                    + " panel=" + NetMenus.PanelOpen + " cancel=" + cancelVisible + " notice=" + NetPatches.NoticeLine());

            session.OnPeerLeft("room full");
            call("DrainMainThreadWork", null);
            check("UI title lobby: room refusal returns to the original tab with the reason",
                MenuInject.PanelOpen && !NetMenus.PanelOpen && !NetPatches.ConnectionPending
                && Find("TitleLobby.Direct").activeInHierarchy
                && ((Label)Find("TitleLobby.Feedback").GetComponent(typeof(Label))).text.Contains("已满"),
                "a terminal refusal must not leave a generic or invisible connection screen");

            MenuInject.Show();
            Click("TitleLobby.Direct.Join"); call("TryPendingSession", null);
            session = (NetSession)network.GetField("_session", Hidden).GetValue(null);
            string blocked = Path.Combine(directory, "blocked-identity"); File.WriteAllText(blocked, "file");
            session.IdentityDirectory = blocked; session.Diagnostic = true;
            var identityLink = new ConnectionJourneyRegressionTests.Link();
            session.JoinOn(identityLink, 42); session.Tick(0.01f);
            string claim = SteamBridge.MySteamIdText;
            if (string.IsNullOrEmpty(claim)) claim = session.ClientKey;
            identityLink.Incoming.Enqueue(new NetMessage(NetMsg.IdentityChallenge, new NetWriter()
                .Text("title-credential-world").Text("title-credential-room").Text(NetIdentity.Nonce()).Text("").Text(claim).Build()));
            Stopwatch failureWait = Stopwatch.StartNew();
            while (session.Phase != NetPhase.Dropped && failureWait.ElapsedMilliseconds < 10000)
            { session.Tick(0.01f); Thread.Sleep(1); }
            bool rejectedBeforeProof = session.Phase == NetPhase.Dropped
                && !identityLink.Sent.Any(m => m.Type == NetMsg.IdentityProof);
            call("DrainMainThreadWork", null);
            check("UI title lobby: a real credential failure returns its reason without leaving a retry or stale join pending",
                rejectedBeforeProof && MenuInject.PanelOpen && !NetMenus.PanelOpen && !NetPatches.ConnectionPending
                    && !(bool)network.GetField("_reconnectAllowed", Hidden).GetValue(null)
                    && network.GetField("_session", Hidden).GetValue(null) == null
                    && ((Label)Find("TitleLobby.Feedback").GetComponent(typeof(Label))).text.Contains("凭据"),
                "credential rejection is terminal and the original join form remains usable");

            // Start the next request from the same form and exercise the transport backoff.
            MenuInject.Show();
            Click("TitleLobby.Direct.Join");
            call("TryPendingSession", null);
            session = (NetSession)network.GetField("_session", Hidden).GetValue(null);
            session.OnPeerLeft("could not reach peer");
            call("DrainMainThreadWork", null);
            check("UI title lobby: automatic retry backoff stays cancellable",
                NetPatches.ConnectionPending && NetMenus.PanelOpen && !MenuInject.PanelOpen,
                "the transport gap must not look like the player has returned to single-player");
            Set(network, "_reconnectTries", int.MaxValue);
            Set(network, "_retryRelayNext", true);
            call("ServiceReconnect", null);
            check("UI title lobby: exhausted retries return with a usable next step",
                !NetPatches.ConnectionPending && !NetMenus.PanelOpen && MenuInject.PanelOpen
                && !(bool)network.GetField("_retryRelayNext", Hidden).GetValue(null)
                && Find("TitleLobby.Direct").activeInHierarchy
                && ((Label)Find("TitleLobby.Feedback").GetComponent(typeof(Label))).text.Contains("重试"),
                "a failed retry must restore the form and describe how to continue");

            MenuInject.Show();
            Click("TitleLobby.Direct.Join");
            call("TryPendingSession", null);
            var popup = (UiArtAuditRegressionTests.Popup)typeof(UiArtAuditRegressionTests)
                .GetMethod("BindPopup", Hidden).Invoke(null, null);
            Label cancel = UiGo.All.Where(go => go.activeInHierarchy)
                .Select(go => go.GetComponent(typeof(Label)) as Label).Single(label => label?.text == "退出连接");
            ((Button)cancel.gameObject.transform.parent.gameObject.GetComponent(typeof(Button))).onClick.Invoke();
            bool protectedByConfirmation = popup.Open && NetPatches.ConnectionPending;
            if (popup.Open) popup.Click(popup.Buttons.Single(button => button.Text == "退出连接"));
            check("UI title lobby: confirming cancellation stops the connection and restores the direct form",
                protectedByConfirmation && MenuInject.PanelOpen && !NetMenus.PanelOpen
                    && !NetPatches.ConnectionPending && network.GetField("_session", Hidden).GetValue(null) == null
                    && Find("TitleLobby.Direct").activeInHierarchy,
                "the actual visible cancel control must complete the return journey");

            bool running = Steamworks.SteamAPI.Running;
            try
            {
                Steamworks.SteamAPI.Running = false; SteamBridge.Rebond();
                bool unavailable = !SteamBridge.Available;
                Steamworks.SteamAPI.Running = true;
                MenuInject.Show();
                check("UI title lobby: reopening the lobby after Steam starts restores the Steam route",
                    unavailable && SteamBridge.Available, SteamBridge.Unavailable);
            }
            finally { Steamworks.SteamAPI.Running = running; SteamBridge.Rebond(); }
            Click("TitleLobby.Tab.Browse");
            var firstRoom = new NetLobby.Room { Ip = "192.0.2.14", Port = port, WorldId = "world", RoomId = "first" };
            var replacement = new NetLobby.Room { Ip = "192.0.2.15", Port = port, WorldId = "world", RoomId = "second" };
            var state = Find("TitleLobby.Join.0").GetComponent(typeof(NativeButtonState));
            const BindingFlags instance = BindingFlags.NonPublic | BindingFlags.Instance;
            title.GetMethod("ShowLobbyResults", Hidden).Invoke(null, new object[] { new List<NetLobby.Room> { firstRoom }, 1, 1, "" });
            typeof(NativeButtonState).GetMethod("PointerDown", instance).Invoke(state, new object[] { null });
            title.GetMethod("ShowLobbyResults", Hidden).Invoke(null, new object[] { new List<NetLobby.Room> { replacement }, 1, 1, "" });
            typeof(NativeButtonState).GetMethod("PointerUp", instance).Invoke(state, new object[] { null });
            Click("TitleLobby.Join.0");
            check("UI title lobby: a refreshed row between press and release cannot join the replacement room",
                NetPatches.PendingSession == null && MenuInject.PanelOpen, "pending=" + NetPatches.PendingSession);
            if (NetPatches.PendingSession != null) { call("Leave", new object[] { "replaced row cleanup", true, false }); MenuInject.Show(); }
            var settings = new MultiplayerSection { HostIp = "192.0.2.14", Port = 1, PlayerName = "old", RoomName = "saved" };
            Set(network, "_s", settings); Set(network, "_applied", true);
            ((Input)Find("TitleLobby.PlayerName").GetComponent(typeof(Input))).text = "  joining  ";
            title.GetMethod("ShowLobbyResults", Hidden).Invoke(null, new object[] {
                new List<NetLobby.Room> { new NetLobby.Room { Code = "ABC234", Ip = "192.0.2.15", Port = port,
                    Name = "full returning room", Players = NetPeerRegistry.MaxPeers, WorldId = "full-world", RoomId = "full-room" } },
                1, 1, "" });
            Click("TitleLobby.Join.0");
            check("UI title lobby: a running module adopts the new target and player without rebuilding the mod",
                settings.HostIp == "192.0.2.15" && settings.Port == port && settings.PlayerName == "joining"
                    && settings.RoomName == "saved" && ReferenceEquals(network.GetField("_s", Hidden).GetValue(null), settings),
                "target=" + settings.HostIp + ":" + settings.Port + " player=" + settings.PlayerName);
            check("UI title lobby: a cached full room still queues identity verification for a returning player",
                NetPatches.PendingSession == NetMenuConfig.RoleJoin && NetMenus.PanelOpen
                    && NetMenuConfig.SelectedRoomFor("192.0.2.15", port)?.RoomId == "full-room",
                "cached occupancy cannot decide which player owns a live seat");
            call("Leave", new object[] { "full-room entry fixture cleanup", true, false });
            MenuInject.Show(); Click("TitleLobby.Tab.Direct");
            var lan = new NetDiscovery.Peer { Ip = "192.0.2.16", Port = port, Room = "full LAN room",
                Players = NetPeerRegistry.MaxPeers, WorldId = "lan-full-world", RoomId = "lan-full-room" };
            var renderLan = title.GetMethod("RenderTitleLan", Hidden);
            void RefreshLan(params string[] addresses)
            {
                var peers = new List<NetDiscovery.Peer>();
                if (addresses.Length > 0) peers.Add(new NetDiscovery.Peer { Ip = addresses[0], Port = port, Room = lan.Room,
                    Players = lan.Players, WorldId = lan.WorldId, RoomId = lan.RoomId, Routes = addresses.ToList() });
                renderLan.Invoke(null, new object[] { peers });
            }
            RefreshLan("192.0.2.16");
            RefreshLan("26.5.4.3", "192.0.2.16");
            check("UI title lobby: automatic selection follows a newly discovered virtual adapter",
                ((Label)Find("TitleLobby.Lan.Details").GetComponent(typeof(Label))).text.StartsWith("26.5.4.3:"),
                "no route was selected manually");
            RefreshLan();
            RefreshLan("26.5.4.3");
            RefreshLan("192.0.2.16");
            check("UI title lobby: an expired automatic route disappears from the row and adapter selector",
                ((Label)Find("TitleLobby.Lan.Details").GetComponent(typeof(Label))).text.StartsWith("192.0.2.16:")
                    && !((Button)Find("TitleLobby.Lan.Route").GetComponent(typeof(Button))).interactable,
                ((Label)Find("TitleLobby.Lan.Details").GetComponent(typeof(Label))).text);
            RefreshLan();
            lan.Routes.Add("26.5.4.3");
            var lanPeers = new List<NetDiscovery.Peer> { lan };
            renderLan.Invoke(null, new object[] { lanPeers });
            check("UI title lobby: a full LAN beacon preserves its identity verification action",
                ((Button)Find("TitleLobby.Lan.Join").GetComponent(typeof(Button))).interactable,
                "the host remains the seat authority for LAN and directory joining");
            check("UI title lobby: a discovered room exposes its alternate virtual adapter route",
                Find("TitleLobby.Lan.Route") != null
                    && ((Button)Find("TitleLobby.Lan.Route").GetComponent(typeof(Button))).interactable
                    && ((Label)Find("TitleLobby.Lan.Route.Label").GetComponent(typeof(Label))).text == "地址 1/2"
                    && ((Label)Find("TitleLobby.Lan.Details").GetComponent(typeof(Label))).text.Contains("26.5.4.3")
                    && lanPeers[0].Routes.Count == 2 && lanPeers[0].Ip == "26.5.4.3",
                "routes=" + string.Join(",", lan.Routes.ToArray()));
            Click("TitleLobby.Lan.Route");
            check("UI title lobby: the player can select the Radmin adapter explicitly",
                ((Label)Find("TitleLobby.Lan.Route.Label").GetComponent(typeof(Label))).text == "地址 2/2"
                    && ((Label)Find("TitleLobby.Lan.Details").GetComponent(typeof(Label))).text.StartsWith("192.0.2.16:"),
                ((Label)Find("TitleLobby.Lan.Details").GetComponent(typeof(Label))).text);
            var vpnOnly = new NetDiscovery.Peer
            {
                Ip = "26.5.4.3", Port = port, Room = lan.Room, Players = lan.Players,
                WorldId = lan.WorldId, RoomId = lan.RoomId
            };
            title.GetMethod("RenderTitleLan", Hidden).Invoke(null,
                new object[] { new List<NetDiscovery.Peer> { vpnOnly } });
            check("UI title lobby: a manual adapter choice survives a refresh while its route is temporarily unseen",
                ((Label)Find("TitleLobby.Lan.Details").GetComponent(typeof(Label))).text.StartsWith("192.0.2.16:")
                    && ((Button)Find("TitleLobby.Lan.Route").GetComponent(typeof(Button))).interactable
                    && vpnOnly.Routes.Contains("192.0.2.16"),
                ((Label)Find("TitleLobby.Lan.Details").GetComponent(typeof(Label))).text);
            var freshPeer = new NetDiscovery.Peer
            {
                Ip = "26.5.4.3", Port = port, Room = lan.Room, Players = lan.Players,
                WorldId = lan.WorldId, RoomId = lan.RoomId
            };
            object book = typeof(NetDiscovery).GetField("Book", Hidden).GetValue(null);
            string endpoint = freshPeer.Ip + ":" + freshPeer.Port;
            var peerRows = (System.Collections.IDictionary)book.GetType()
                .GetField("_peers", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(book);
            var peerSeen = (System.Collections.IDictionary)book.GetType()
                .GetField("_seen", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(book);
            try
            {
                book.GetType().GetMethod("Add").Invoke(book, new object[] { freshPeer, 1e9f });
                string joinResult = MenuInject.UseFoundRoom();
                NetLobby.Room remembered = NetMenuConfig.SelectedRoomFor("192.0.2.16", port);
                check("UI title lobby: joining uses the manually selected adapter even when only another adapter was rescanned",
                    joinResult == null && settings.HostIp == "192.0.2.16"
                        && remembered != null && remembered.DirectRoutes != null
                        && remembered.DirectRoutes.Contains("192.0.2.16")
                        && remembered.DirectRoutes.Contains("26.5.4.3"),
                    "result=" + (joinResult ?? "ok") + " target=" + settings.HostIp);
                call("Leave", new object[] { "manual adapter join fixture cleanup", true, false });
                MenuInject.Show(); Click("TitleLobby.Tab.Direct");
                RefreshLan();
                RefreshLan("192.0.2.16");
                book.GetType().GetMethod("Add").Invoke(book, new object[] { freshPeer, 1e9f });
                joinResult = MenuInject.UseFoundRoom();
                remembered = NetMenuConfig.SelectedRoomFor("26.5.4.3", port);
                check("UI title lobby: joining rechecks automatic routes when a beacon expires between paint and click",
                    joinResult == null && settings.HostIp == "26.5.4.3" && remembered != null
                        && remembered.DirectRoutes.SequenceEqual(new[] { "26.5.4.3" }),
                    "result=" + (joinResult ?? "ok") + " target=" + settings.HostIp);
            }
            finally
            {
                peerRows.Remove(endpoint); peerSeen.Remove(endpoint);
                call("Leave", new object[] { "automatic adapter join fixture cleanup", true, false });
            }
            FieldInfo runningBuild = typeof(VersionGuard).GetField("<RunningBuild>k__BackingField", Hidden);
            object oldRunningBuild = runningBuild.GetValue(null);
            try
            {
                runningBuild.SetValue(null, ModPackInfo.GameBuild);
                var otherBuild = new NetDiscovery.Peer
                {
                    Ip = "192.0.2.21", Port = port, Room = "other build room", Players = 1,
                    WorldId = "old-world", RoomId = "old-room", GameBuild = ModPackInfo.LegacyGameBuild
                };
                var sameBuild = new NetDiscovery.Peer
                {
                    Ip = "192.0.2.20", Port = port, Room = "current build room", Players = 1,
                    WorldId = "new-world", RoomId = "new-room", GameBuild = ModPackInfo.GameBuild
                };
                title.GetMethod("RenderTitleLan", Hidden).Invoke(null,
                    new object[] { new List<NetDiscovery.Peer> { otherBuild, sameBuild } });
                check("UI title lobby: LAN discovery hides rooms advertised for the other game branch",
                    ((Label)Find("TitleLobby.Lan.Name").GetComponent(typeof(Label))).text.Contains("current build room"),
                    ((Label)Find("TitleLobby.Lan.Name").GetComponent(typeof(Label))).text);
            }
            finally { runningBuild.SetValue(null, oldRunningBuild); }
        }
        finally
        {
            DecisionPanel.Reset();
            call("Leave", new object[] { "title fixture cleanup", true, false });
            listener.Stop();
            foreach (var field in snapshot) field.Key.SetValue(null, field.Value);
            ZenjectExtensions.Installers.GameInitializer.IsGameStarted = oldStarted;
            UnityEngine.Application.dataPath = oldData;
            UnityEngine.Object.Found = oldFound;
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }

    private static void Set(Type type, string field, object value) { type.GetField(field, Hidden).SetValue(null, value); }

    private static bool Into(string child, string parent)
    {
        UiRect item = Find(child).transform as UiRect, area = Find(parent).transform as UiRect;
        return item != null && area != null && item.parent == area
            && Math.Abs(item.anchoredPosition.x) + item.sizeDelta.x / 2 <= area.sizeDelta.x / 2
            && Math.Abs(item.anchoredPosition.y) + item.sizeDelta.y / 2 <= area.sizeDelta.y / 2;
    }

    private static bool Overlap(string first, string second)
    {
        UiRect a = Find(first).transform as UiRect, b = Find(second).transform as UiRect;
        return Math.Abs(a.anchoredPosition.x - b.anchoredPosition.x) < (a.sizeDelta.x + b.sizeDelta.x) / 2
            && Math.Abs(a.anchoredPosition.y - b.anchoredPosition.y) < (a.sizeDelta.y + b.sizeDelta.y) / 2;
    }

    private static IEnumerable<Label> Descendants(UiGo root)
    {
        foreach (UiGo go in UiGo.All)
            for (UiTransform parent = go.transform.parent; parent != null; parent = parent.parent)
                if (parent == root.transform)
                {
                    if (go.GetComponent(typeof(Label)) is Label label) yield return label;
                    break;
                }
    }

    private static void Click(string name) { ((Button)Find(name).GetComponent(typeof(Button))).onClick.Invoke(); }
}
