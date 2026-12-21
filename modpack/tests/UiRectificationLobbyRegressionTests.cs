using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using IFZ.ModPack;
using Newtonsoft.Json.Linq;
using static UiArtAuditRegressionTests;

internal static class UiRectificationLobbyRegressionTests
{
    private const BindingFlags Hidden = BindingFlags.NonPublic | BindingFlags.Static;
    private static readonly Type Menu = typeof(MenuInject);

    private sealed class NativeMenu
    {
        private readonly UiRect panelsParent = NativeSurface();
        public int NewCalls;
        public void ShowCitySearch() { NewCalls++; }
        public Part _loadWindow;
        private void LoadGame() { Call("RetireTitleLobby"); }
    }

    private sealed class SearchLoad
    {
        public int Active, Peak;
        public void Enter()
        {
            int active = Interlocked.Increment(ref Active), before;
            do { before = Volatile.Read(ref Peak); if (active <= before) return; }
            while (Interlocked.CompareExchange(ref Peak, active, before) != before);
        }
    }

    private sealed class DirectoryServer : IDisposable
    {
        private readonly TcpListener _listener = new TcpListener(IPAddress.Loopback, 0);
        private readonly Thread _accept;
        private readonly List<TcpClient> _clients = new List<TcpClient>();
        private readonly SearchLoad _load;
        private readonly Func<string> _body;
        private volatile bool _closed;
        public readonly ManualResetEvent Seen = new ManualResetEvent(false);
        public readonly ManualResetEvent Release = new ManualResetEvent(false);
        public readonly ManualResetEvent Responded = new ManualResetEvent(false);
        public readonly ManualResetEvent ClosedByClient = new ManualResetEvent(false);
        public readonly string Url;

        public DirectoryServer(SearchLoad load, Func<string> body, bool held = true)
        {
            _load = load; _body = body;
            if (!held) Release.Set();
            _listener.Start();
            Url = "http://127.0.0.1:" + ((IPEndPoint)_listener.LocalEndpoint).Port;
            _accept = new Thread(delegate()
            {
                while (!_closed)
                    try
                    {
                        TcpClient client = _listener.AcceptTcpClient();
                        lock (_clients) _clients.Add(client);
                        var response = new Thread(delegate() { Handle(client); });
                        response.IsBackground = true;
                        response.Start();
                    }
                    catch (SocketException) { return; }
                    catch (ObjectDisposedException) { return; }
            });
            _accept.IsBackground = true;
            _accept.Start();
        }

        private void Handle(TcpClient client)
        {
            bool entered = false;
            try
            {
                NetworkStream stream = client.GetStream();
                stream.ReadTimeout = 2000;
                var request = new StringBuilder();
                while (request.Length < 16384)
                {
                    int next = stream.ReadByte();
                    if (next < 0) return;
                    request.Append((char)next);
                    if (request.Length >= 4 && request.ToString(request.Length - 4, 4) == "\r\n\r\n") break;
                }
                _load.Enter(); entered = true; Seen.Set();
                while (!Release.WaitOne(10))
                {
                    if (client.Client.Poll(0, SelectMode.SelectRead) && client.Client.Available == 0)
                    { Interlocked.Decrement(ref _load.Active); entered = false; ClosedByClient.Set(); return; }
                }
                byte[] body = Encoding.UTF8.GetBytes(_body());
                byte[] header = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nConnection: close\r\nContent-Length: "
                    + body.Length + "\r\n\r\n");
                stream.Write(header, 0, header.Length);
                stream.Write(body, 0, body.Length);
                Responded.Set();
            }
            catch (Exception error) when (error is IOException || error is SocketException || error is ObjectDisposedException)
            {
                if (!Release.WaitOne(0) && (error is SocketException || !client.Client.Connected))
                { if (entered) { Interlocked.Decrement(ref _load.Active); entered = false; } ClosedByClient.Set(); }
            }
            finally
            {
                if (entered) Interlocked.Decrement(ref _load.Active);
                client.Close();
            }
        }

        public void Dispose()
        {
            _closed = true; Release.Set(); _listener.Stop();
            lock (_clients) foreach (TcpClient client in _clients) client.Close();
            _accept.Join(1000);
        }
    }

    public static void Run(Action<string, bool, string> check)
    {
        RegressionLifecycle.OpenNetworkWork();
        Type[] types = { Menu, typeof(NetPatches), typeof(NetServers), typeof(NetMenus), typeof(NativeMount), typeof(NetMenuConfig) };
        var saved = types.SelectMany(type => type.GetFields(Hidden | BindingFlags.Public))
            .Where(field => !field.IsLiteral && !field.IsInitOnly).ToDictionary(field => field, field => field.GetValue(null));
        var rooms = Rooms;
        var savedRooms = new List<NetLobby.Room>(rooms);
        object savedRunner = UnityEngine.Object.Found;
        string oldData = UnityEngine.Application.dataPath, oldPersistent = UnityEngine.Application.persistentDataPath;
        float oldTime = UnityEngine.Time.unscaledTime, oldDelta = UnityEngine.Time.unscaledDeltaTime;
        string directory = Path.Combine(Path.GetTempPath(), "ifz-ui-lobby-rectification-" + Guid.NewGuid().ToString("N"));
        try
        {
            // This fixture owns its synthetic UI tree. A runner left by an earlier
            // harness stage would hot-reload config writes and tear that tree down.
            UnityEngine.Object.Found = null;
            Directory.CreateDirectory(Path.Combine(directory, "IFZ.ModPack"));
            UnityEngine.Application.dataPath = Path.Combine(directory, "Game_Data");
            UnityEngine.Application.persistentDataPath = directory;
            File.WriteAllText(ConfigPath, "{\"Multiplayer\":{\"PlayerName\":\"原昵称\"}}");
            typeof(UiArtAuditRegressionTests).GetMethod("Bind", Hidden).Invoke(null, new object[] { Menu });
            typeof(UiArtAuditRegressionTests).GetMethod("Bind", Hidden).Invoke(null, new object[] { typeof(NetMenus) });
            Set(Menu, "_root", null);
            Set(Menu, "_titleMenu", null);
            NativeMount.Remember(new NativeMenu());
            Set(Menu, "_draft", new NetMenuConfig.Draft());
            ClearSession();
            MenuInject.Show();
            CheckSharedNickname(check);
            CheckPortAndWriteRecovery(check);
            CheckProgressiveSearch(check);
            CheckSearchGenerationIsolation(check);
            CheckVisibleRefresh(check);
            CheckStaleJoin(check, false, false);
            CheckStaleJoin(check, true, false);
            CheckStaleJoin(check, false, true);
            CheckRetiredLobbyRecovery(check);
        }
        catch (Exception error) { check("UI rectification lobby: behavioral fixtures execute", false, error.ToString()); }
        finally
        {
            MenuInject.Hide();
            WaitUntil(() => !(Get(Menu, "_lobbySearchWorkers") is int workers) || workers == 0, 4500);
            Drain();
            foreach (var field in saved) field.Key.SetValue(null, field.Value);
            rooms.Clear(); rooms.AddRange(savedRooms);
            UnityEngine.Application.dataPath = oldData; UnityEngine.Application.persistentDataPath = oldPersistent;
            UnityEngine.Object.Found = savedRunner;
            UnityEngine.Time.unscaledTime = oldTime; UnityEngine.Time.unscaledDeltaTime = oldDelta;
            UiGo.All.Clear();
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }

    private static void CheckSharedNickname(Action<string, bool, string> check)
    {
        Input nickname = InputFor("TitleLobby.PlayerName");
        check("UI rectification lobby: one visible nickname input is shared by host, browse, and direct join",
            nickname != null && nickname.text == "原昵称" && nickname.textComponent.fontSize == 17f
                && nickname.gameObject.activeInHierarchy, "shared nickname must load the persisted player label");
        if (nickname != null) nickname.text = "  新的共用昵称  ";
        foreach (string role in new[] { NetMenuConfig.RoleHost, NetMenuConfig.RoleJoin })
        {
            var draft = (NetMenuConfig.Draft)Call("TitleDraft", role);
            string error = MenuInject.WriteConfig(draft);
            check("UI rectification lobby: " + role + " persists the nickname entered in the shared field",
                error == null && (string)JObject.Parse(File.ReadAllText(ConfigPath))["Multiplayer"]["PlayerName"] == "新的共用昵称",
                "error=" + error + " player=" + draft.PlayerName);
        }
    }

    private static void CheckPortAndWriteRecovery(Action<string, bool, string> check)
    {
        ClearSession();
        // Successful config writes hot-reload and hide the lobby when a runner is live.
        MenuInject.Show();
        Click("TitleLobby.Tab.Host");
        var native = new NativeMenu(); Set(Menu, "_titleMenu", native);
        Set(Menu, "_showHostPort", false); Call("RefreshHostPort");
        Input port = InputFor("TitleLobby.Host.Port");
        port.text = "abc"; port.isFocused = false;
        string invalid = MenuInject.StartMode(NetMenuConfig.RoleHost);
        check("UI rectification lobby: invalid collapsed host port expands, marks, and focuses the unchanged field",
            invalid != null && Find("TitleLobby.Host.PortRow").activeSelf && port.isFocused && port.text == "abc"
                && Labels("TitleLobby.Host.PortRow").Any(label => label.text.Contains("1") && label.text.Contains("65535"))
                && native.NewCalls == 0,
            "invalid=" + invalid + " expanded=" + Find("TitleLobby.Host.PortRow").activeSelf + " focused=" + port.isFocused);
        port.text = "8123";
        InputFor("TitleLobby.Host.Name").text = "保留的房间草稿";
        Set(Menu, "_draft", new NetMenuConfig.Draft { Role = NetMenuConfig.RoleHost });
        Click("TitleLobby.Host.Lan");
        string locked;
        using (var held = new FileStream(ConfigPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            locked = MenuInject.ApplyAndClose();
        check("UI rectification lobby: a locked config produces a short actionable Chinese error and retains the draft",
            locked != null && locked.Length <= 65 && locked.Contains("占用") && locked.Contains("重试")
                && !locked.Contains(directoryName(ConfigPath)) && MenuInject.PanelOpen
                && port.text == "8123" && InputFor("TitleLobby.Host.Name").text == "保留的房间草稿",
            "feedback=" + locked);
        ModPackLog.Pump();
        check("UI rectification lobby: configuration failures retain the complete exception in the diagnostic log",
            UnityEngine.Debug.Messages.Any(message => message.Contains("net menu configuration save failed")
                && message.Contains(ConfigPath) && message.Contains("IOException")),
            "the short player-facing error must retain its full technical cause in the existing log");
        string retry = MenuInject.ApplyAndClose();
        JObject stored = JObject.Parse(File.ReadAllText(ConfigPath));
        check("UI rectification lobby: retry after releasing the config saves the same room and port",
            retry == null && (int)stored["Multiplayer"]["Port"] == 8123
                && (string)stored["Multiplayer"]["RoomName"] == "保留的房间草稿", "retry=" + retry);
        MenuInject.Show(); Set(Menu, "_titleMenu", null);
        Click("TitleLobby.Host.Public");
        bool published = ((NetMenuConfig.Draft)Call("TitleDraft", NetMenuConfig.RoleHost)).LobbyEnabled;
        Call("LoadDraft");
        check("Virtual LAN: the host mode survives save and reload and the public option still works",
            published && (bool?)stored["Multiplayer"]["LobbyEnabled"] == false
                && !((NetMenuConfig.Draft)Call("TitleDraft", NetMenuConfig.RoleHost)).LobbyEnabled,
            "host mode must not reset to public on save");
        var join = (NetMenuConfig.Draft)Call("TitleDraft", NetMenuConfig.RoleJoin);
        Call("ReadDirectAddress", join, "127.0.0.1:17777", 7777);
        string mappingError = MenuInject.WriteConfig(join);
        port.text = "";
        Call("LoadDraft");
        check("Virtual LAN: a local forward never becomes the next listener or a prefilled dial",
            mappingError == null && (int)JObject.Parse(File.ReadAllText(ConfigPath))["Multiplayer"]["Port"] == 17777
                && port.text == "8123" && InputFor("TitleLobby.DirectInput").text == "", "listener=" + port.text);
        Call("ReadDirectAddress", join, "26.1.2.3:8124", 7777);
        string joinError = MenuInject.WriteConfig(join);
        var host = (NetMenuConfig.Draft)Call("TitleDraft", NetMenuConfig.RoleHost);
        Call("ReadTitleHostFields", host);
        string hostError = MenuInject.WriteConfig(host);
        Call("LoadDraft");
        check("Virtual LAN: returning to host preserves the remote endpoint separately",
            joinError == null && hostError == null && port.text == "8123"
                && InputFor("TitleLobby.DirectInput").text == "26.1.2.3:8124", "listener=" + port.text);
        Click("TitleLobby.Host.Public");
        string good = File.ReadAllText(ConfigPath);
        File.WriteAllText(ConfigPath, "{not-json");
        string malformed = MenuInject.WriteConfig(new NetMenuConfig.Draft());
        check("UI rectification lobby: malformed configuration identifies format recovery without exposing raw exceptions",
            malformed != null && malformed.Length <= 65 && malformed.Contains("格式")
                && (malformed.Contains("恢复") || malformed.Contains("修复")), "feedback=" + malformed);
        File.WriteAllText(ConfigPath, good);
        string temp = ConfigPath + ".tmp";
        File.WriteAllText(temp, "held"); File.SetAttributes(temp, FileAttributes.ReadOnly);
        try
        {
            string denied = MenuInject.WriteConfig(new NetMenuConfig.Draft());
            check("UI rectification lobby: denied writes identify permissions and the action needed to retry",
                denied != null && denied.Length <= 65 && denied.Contains("权限") && denied.Contains("重试"), "feedback=" + denied);
        }
        finally { File.SetAttributes(temp, FileAttributes.Normal); File.Delete(temp); }
    }

    private static void CheckRetiredLobbyRecovery(Action<string, bool, string> check)
    {
        ClearSession();
        MenuInject.Show(); Click("TitleLobby.Tab.Host");
        var window = new UiGo("Unavailable load window");
        window.SetActive(false);
        Set(Menu, "_titleMenu", new NativeMenu { _loadWindow = new Part { gameObject = window } });
        Set(Menu, "_titleSaveHooksReady", true);
        InputFor("TitleLobby.Host.Port").text = "8125";
        InputFor("TitleLobby.Host.Name").text = "读档重试";
        string message = (string)Call("StartHostFromTitle", true);
        check("UI rectification lobby: native load refusal restores the retired form with the submitted room",
            MenuInject.PanelOpen && Find("TitleLobby.Host").activeInHierarchy && NetPatches.PendingSession == null
                && message != null && message.Contains("存档") && LabelFor("TitleLobby.Feedback").text == message
                && InputFor("TitleLobby.Host.Port").text == "8125" && InputFor("TitleLobby.Host.Name").text == "读档重试",
            "feedback=" + message);
    }

    private static void CheckProgressiveSearch(Action<string, bool, string> check)
    {
        MenuInject.Hide(); MenuInject.Show(); Click("TitleLobby.Tab.Browse");
        var load = new SearchLoad();
        var servers = new List<DirectoryServer>();
        try
        {
            for (int index = 0; index < 5; index++)
            {
                int room = index == 1 ? 0 : index;
                servers.Add(new DirectoryServer(load, () => Json(Room(room))));
            }
            ConfigureNodes(servers.Select(server => server.Url));
            MenuInject.SearchLobby();
            bool firstThree = WaitUntil(() => servers.Take(3).All(server => server.Seen.WaitOne(0)), 2200, false);
            check("UI rectification lobby: lobby node concurrency reaches three and leaves later nodes queued",
                firstThree && !servers[3].Seen.WaitOne(0) && !servers[4].Seen.WaitOne(0) && load.Peak == 3,
                "seen=" + servers.Count(server => server.Seen.WaitOne(0)) + " peak=" + load.Peak + SearchState());
            servers[1].Release.Set();
            bool response = servers[1].Responded.WaitOne(2000);
            Thread.Sleep(25);
            bool untouchedBeforeDrain = Rooms.Count == 0;
            bool progressive = WaitUntil(() => Rooms.Any(room => room.RoomId == "room-0"), 1800);
            check("UI rectification lobby: a fast node becomes joinable on the main thread while a slow node is pending",
                response && untouchedBeforeDrain && progressive && servers[0].Release.WaitOne(0) == false && Pending,
                "response=" + response + " beforeDrain=" + untouchedBeforeDrain + " rows=" + Rooms.Count + " pending=" + Pending + SearchState());
            foreach (DirectoryServer server in servers) server.Release.Set();
            bool complete = WaitUntil(() => !Pending, 3000);
            check("UI rectification lobby: progressively merged nodes deduplicate identical WorldId and RoomId",
                complete && Rooms.Count == 4 && Rooms.Count(room => room.RoomId == "room-0") == 1 && load.Peak <= 3,
                "rooms=" + Rooms.Count + " peak=" + load.Peak + SearchState());
        }
        finally { MenuInject.Hide(); foreach (DirectoryServer server in servers) server.Dispose(); Drain(); }
    }

    private static void CheckSearchGenerationIsolation(Action<string, bool, string> check)
    {
        MenuInject.Hide(); MenuInject.Show(); Click("TitleLobby.Tab.Browse");
        var combinedLoad = new SearchLoad(); var oldServers = new List<DirectoryServer>();
        var freshServers = new List<DirectoryServer>();
        try
        {
            for (int i = 0; i < 3; i++) oldServers.Add(new DirectoryServer(combinedLoad, () => Json(Room(10 + i))));
            ConfigureNodes(oldServers.Select(server => server.Url));
            MenuInject.SearchLobby();
            bool oldStarted = WaitUntil(() => oldServers.All(server => server.Seen.WaitOne(0)), 2200, false);
            object oldSearch = Get(Menu, "_lobbySearch");
            for (int i = 0; i < 3; i++) freshServers.Add(new DirectoryServer(combinedLoad, () => Json(Room(15 + i))));
            ConfigureNodes(freshServers.Select(server => server.Url));
            InputFor("TitleLobby.SearchInput").text = "replacement generation";
            var cancellationWatch = Stopwatch.StartNew();
            MenuInject.SearchLobby();
            bool freshStarted = WaitUntil(() => freshServers.All(server => server.Seen.WaitOne(0)), 2200, false);
            FieldInfo oldWorkersField = oldSearch.GetType().GetField("Workers",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            bool drained = WaitUntil(() => (int)oldWorkersField.GetValue(oldSearch) == 0
                && oldServers.All(server => server.ClosedByClient.WaitOne(0))
                && freshServers.All(server => server.Seen.WaitOne(0))
                && combinedLoad.Active == 3, 7000, false);
            freshStarted = freshStarted || freshServers.All(server => server.Seen.WaitOne(0));
            bool oldConnectionsClosed = oldServers.All(server => server.ClosedByClient.WaitOne(0));
            bool oldWorkersExited = (int)oldWorkersField.GetValue(oldSearch) == 0;
            int currentWorkers = (int)Get(Menu, "_lobbySearchWorkers");
            ModPackLog.Pump();
            check("UI rectification lobby: replacing a search promptly cancels old work and starts the replacement within the worker cap",
                oldStarted && oldConnectionsClosed && freshStarted && drained
                    && cancellationWatch.ElapsedMilliseconds < 2000 && currentWorkers <= 3,
                "oldStarted=" + oldStarted + " oldConnectionsClosed=" + oldConnectionsClosed
                    + " freshStarted=" + freshStarted + " remoteHandlerPeak=" + combinedLoad.Peak
                    + " oldWorkersExited=" + oldWorkersExited + " drained=" + drained
                    + " elapsedMs=" + cancellationWatch.ElapsedMilliseconds
                    + " workers=" + currentWorkers + SearchState());
        }
        finally
        {
            foreach (DirectoryServer server in oldServers) server.Release.Set();
            foreach (DirectoryServer server in freshServers) server.Release.Set();
            MenuInject.Hide();
            foreach (DirectoryServer server in oldServers) server.Dispose();
            foreach (DirectoryServer server in freshServers) server.Dispose();
            Drain();
        }
    }

    private static void CheckVisibleRefresh(Action<string, bool, string> check)
    {
        ClearSession(); Set(Menu, "_titleMenu", null); MenuInject.Show(); Click("TitleLobby.Tab.Browse");
        var found = Enumerable.Range(0, 9).Select(Room).ToList();
        Call("ShowLobbyResults", found, 1, 1, "");
        Set(Menu, "_page", 1); Call("RenderRoomPage");
        var load = new SearchLoad();
        using (var server = new DirectoryServer(load, () => Json(found.ToArray())))
        {
            ConfigureNodes(new[] { server.Url });
            UnityEngine.Time.unscaledTime = 200;
            UnityEngine.Time.unscaledDeltaTime = .3f;
            Set(Menu, "_lastTitleSearchAt", 160f); Set(Menu, "_openClock", .3f);
            MenuInject.TickInput();
            bool refresh = server.Seen.WaitOne(1600);
            check("UI rectification lobby: a visible stale browse page refreshes without blanking its rows or resetting its page",
                refresh && Pending && Rooms.Count == 9 && (int)Get(Menu, "_page") == 1
                    && LabelFor("TitleLobby.SearchStatus").text.Contains("更新"),
                "started=" + refresh + " rows=" + Rooms.Count + " page=" + Get(Menu, "_page"));
            if (refresh) Click("TitleLobby.Next");
            server.Release.Set();
            if (refresh) WaitUntil(() => !Pending, 2500);
            check("UI rectification lobby: completed refresh retains the browsed page and displays result freshness",
                refresh && Rooms.Count == 9 && (int)Get(Menu, "_page") == 2
                    && (LabelFor("TitleLobby.SearchStatus").text.Contains("刚刚") || LabelFor("TitleLobby.SearchStatus").text.Contains("秒前")),
                "a page selected while updating must remain selected; status=" + LabelFor("TitleLobby.SearchStatus").text + " page=" + Get(Menu, "_page"));
        }
        MenuInject.Hide(); Drain();
    }

    private static void CheckStaleJoin(Action<string, bool, string> check, bool replacement, bool cancel)
    {
        ClearSession(); Set(Menu, "_titleMenu", null); MenuInject.Show(); Click("TitleLobby.Tab.Browse");
        UnityEngine.Time.unscaledTime = 200f;
        var found = Enumerable.Range(0, 9).Select(Room).ToList();
        Call("ShowLobbyResults", found, 1, 1, "");
        Set(Menu, "_page", 1); Call("RenderRoomPage");
        NetLobby.Room target = Room(5);
        target.Ip = "10.4.4.2"; target.Port = 8888;
        if (replacement) target.RoomId = "reopened-room";
        var load = new SearchLoad();
        using (var server = new DirectoryServer(load, () => Json(Room(7), target)))
        {
            ConfigureNodes(new[] { server.Url });
            UnityEngine.Time.unscaledTime = 300;
            Set(Menu, "_lastTitleSearchAt", 200f);
            Call("PickLobbyRoom", 1);
            bool requested = server.Seen.WaitOne(2200);
            if (cancel) MenuInject.Hide();
            server.Release.Set();
            WaitUntil(() => !Pending, 3000);
            string configTarget = (string)JObject.Parse(File.ReadAllText(ConfigPath))["Multiplayer"]?["HostIp"];
            NetLobby.Room selected = NetMenuConfig.SelectedRoomFor("10.4.4.2", 8888);
            if (cancel)
                check("UI rectification lobby: hiding a pending stale join cancels its intent and late node callbacks",
                    requested && !MenuInject.PanelOpen && NetPatches.PendingSession == null && Rooms.Count == 0,
                    "requested=" + requested + " pending=" + NetPatches.PendingSession + " rows=" + Rooms.Count);
            else if (replacement)
                check("UI rectification lobby: a reopened room never replaces the WorldId and RoomId pinned by the click",
                    requested && MenuInject.PanelOpen && NetPatches.PendingSession == null
                        && (LabelFor("TitleLobby.Feedback").text.Contains("变化") || LabelFor("TitleLobby.Feedback").text.Contains("离线")),
                    "feedback=" + LabelFor("TitleLobby.Feedback").text + " pending=" + NetPatches.PendingSession);
            else
                check("UI rectification lobby: stale join automatically continues the exact pinned room despite result reorder and route changes",
                    requested && NetPatches.PendingSession == NetMenuConfig.RoleJoin && configTarget == "10.4.4.2"
                        && selected?.WorldId == "world-5" && selected.RoomId == "room-5",
                    "requested=" + requested + " pending=" + NetPatches.PendingSession + " host=" + configTarget);
        }
        MenuInject.Hide(); ClearSession(); Drain();
    }

    private static string directoryName(string path) { return Path.GetDirectoryName(path); }
    private static string ConfigPath { get { return NetMenuConfig.ConfigPath(EmbeddedResources.GameRoot()); } }
    private static List<NetLobby.Room> Rooms { get { return (List<NetLobby.Room>)Get(Menu, "_lobbyRooms"); } }
    private static bool Pending { get { return (bool)Get(Menu, "_searchPending"); } }
    private static UiGo Find(string name) { return UiGo.All.LastOrDefault(go => go.name == name); }
    private static Input InputFor(string name) { return Find(name)?.GetComponent(typeof(Input)) as Input; }
    private static Label LabelFor(string name) { return Find(name)?.GetComponent(typeof(Label)) as Label; }
    private static IEnumerable<Label> Labels(string parent)
    { return (Find(parent)?.GetComponentsInChildren(typeof(Label), true) ?? new object[0]).OfType<Label>(); }
    private static void Click(string name) { ((Button)Find(name).GetComponent(typeof(Button))).onClick.Invoke(); }
    private static object Get(Type type, string name) { return type.GetField(name, Hidden)?.GetValue(null); }
    private static void Set(Type type, string name, object value) { type.GetField(name, Hidden).SetValue(null, value); }
    private static object Call(string name, params object[] arguments)
    { return Menu.GetMethods(Hidden).Single(method => method.Name == name && method.GetParameters().Length == arguments.Length).Invoke(null, arguments); }
    private static void Drain() { typeof(NetPatches).GetMethod("DrainMainThreadWork", Hidden).Invoke(null, null); }
    private static string SearchState()
    {
        object search = Get(Menu, "_lobbySearch");
        string state = search == null ? "none" : "next=" + search.GetType().GetField("Next").GetValue(search)
            + " completed=" + search.GetType().GetField("Completed").GetValue(search)
            + " urls=" + string.Join(",", (List<string>)search.GetType().GetField("Urls").GetValue(search));
        ThreadPool.GetAvailableThreads(out int available, out int io);
        return " workers=" + Get(Menu, "_lobbySearchWorkers") + " pool=" + available + "/" + io
            + " threads=" + ThreadPool.ThreadCount + " queued=" + ThreadPool.PendingWorkItemCount
            + " search={" + state + "} error=" + NetLobby.LastError
            + " log=" + string.Join(" | ", UnityEngine.Debug.Messages.Where(message => message.Contains("lobby request failed:")).TakeLast(3));
    }
    private static bool WaitUntil(Func<bool> ready, int timeout = 2500, bool drain = true)
    {
        var watch = Stopwatch.StartNew();
        do { if (drain) Drain(); if (ready()) return true; Thread.Sleep(2); } while (watch.ElapsedMilliseconds < timeout);
        return false;
    }
    private static void ClearSession()
    {
        NetPatches.CancelPendingSession();
        Set(typeof(NetPatches), "_session", null); Set(typeof(NetPatches), "_hosting", false);
        Set(typeof(NetPatches), "_reconnectAllowed", false); Set(typeof(NetPatches), "_guestRecovery", false);
        NetMenuConfig.ClearLobbySelection();
    }
    private static void ConfigureNodes(IEnumerable<string> urls)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        List<string> configured = urls.ToList();
        Set(Menu, "_lobbyUrlOverride", configured);
        Set(typeof(NetServers), "_known", configured); Set(typeof(NetServers), "_knownAt", now);
        Set(typeof(NetServers), "_lastTry", now);
        Set(typeof(NetServers), "_path", NetServers.CachePath(ConfigPath));
    }
    private static NetLobby.Room Room(int number)
    {
        return new NetLobby.Room { Code = "ABC" + NetLobby.CodeChars[number + 2] + "23", Name = "房间" + number,
            Ip = "10.0.0." + (number + 1), Port = 7777, Players = 1, WorldId = "world-" + number,
            RoomId = "room-" + number, Ping = 30 };
    }
    private static string Json(params NetLobby.Room[] rooms)
    {
        var list = new JArray();
        foreach (NetLobby.Room room in rooms)
            list.Add(new JObject { ["code"] = room.Code, ["name"] = room.Name, ["ip"] = room.Ip, ["port"] = room.Port,
                ["players"] = room.Players, ["world_id"] = room.WorldId, ["room_id"] = room.RoomId, ["age"] = room.Age });
        return new JObject { ["ok"] = true, ["rooms"] = list }.ToString();
    }
}
