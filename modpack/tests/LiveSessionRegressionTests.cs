using System;
using System.Collections;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using IFZ.ModPack;

internal static class LiveSessionRegressionTests
{
    private static readonly BindingFlags PrivateStatic = BindingFlags.NonPublic | BindingFlags.Static;
    private static FieldInfo Field(string name) { return typeof(NetPatches).GetField(name, PrivateStatic); }
    private static object Call(string name, params object[] args)
    {
        return typeof(NetPatches).GetMethod(name, PrivateStatic).Invoke(null, args);
    }

    public static void Run(Action<string, bool, string> check)
    {
        var scene = new Zenject.SceneContext();
        var service = new SceneService();
        scene.Container.Values[typeof(SceneService)] = service;
        UnityEngine.Resources.All[typeof(Zenject.SceneContext)] = new UnityEngine.Object[] { scene };
        GameBridge.ClearResolveCache();

        object listParent = new object();
        var templateTransform = new MenuTransform { parent = listParent };
        MethodInfo chooseParent = typeof(NetMenus).GetMethod("ButtonParent", PrivateStatic);
        check("实机回归：Esc入口与原生设置按钮共用真正的按钮列表",
            chooseParent != null && ReferenceEquals(
                chooseParent.Invoke(null, new object[] { templateTransform, new object() }), listParent),
            "不能计算出listT却把按钮放回外层menuPanel");
        int opens = 0, oldClicks = 0;
        var nativeButton = new NativeMenuButton { Handler = delegate { oldClicks++; } };
        var oldLive = NetMenus.SessionActive;
        NetMenus.SessionActive = delegate { opens++; return false; };
        MethodInfo bindNative = typeof(NetMenus).GetMethod("BindNativeMenuClick", PrivateStatic);
        bool clickBound = bindNative != null && (bool)bindNative.Invoke(null, new object[] { nativeButton });
        nativeButton.Click();
        NetMenus.SessionActive = oldLive;
        check("实机回归：Esc入口使用MenuButton原生指针回调",
            clickBound && opens > 0 && oldClicks == 0,
            "只接Unity Button.onClick不会接通MenuButton的自定义点击链");
        check("实机回归：公共桥接能解析游戏场景中的服务",
            ReferenceEquals(GameBridge.ResolveType(typeof(SceneService)), service),
            "GameInstaller 的服务不在 ProjectContext 中");
        int dayBefore = Controllers.Time.TimeController.Day;
        int hourBefore = Controllers.Time.TimeController.HourInt;
        scene.Container.Values[typeof(Controllers.Time.TimeController)] = new Controllers.Time.TimeController();
        scene.Container.Values[typeof(Controllers.Time.TimeChangerController)] = new Controllers.Time.TimeChangerController();
        GameBridge.ClearResolveCache();
        bool clockBound = NetClock.Bind();
        Controllers.Time.TimeController.Day = 7;
        Controllers.Time.TimeController.HourInt = 8;
        Controllers.Time.TimeController.SpeedMultiplier = 7f;
        NetClock.Follow(7, 12, 0f);
        NetClock.Apply();
        check("实机回归：客人使用真实场景时钟接口跟随房主暂停和钟点",
            clockBound && Controllers.Time.TimeController.SpeedMultiplier == 0f
                && Controllers.Time.TimeController.HourInt == 12,
            "Bind/Resolve/Follow/Apply 必须完整执行，不能只断言消息字段");
        NetClock.Unbind();
        Controllers.Time.TimeController.Day = dayBefore;
        Controllers.Time.TimeController.HourInt = hourBefore;
        UnityEngine.Resources.All.Remove(typeof(Zenject.SceneContext));
        GameBridge.ClearResolveCache();

        object oldSettings = Field("_s").GetValue(null);
        object oldPending = Field("_pendingSession").GetValue(null);
        bool oldStarted = ZenjectExtensions.Installers.GameInitializer.IsGameStarted;
        TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
        try
        {
            listener.Start();
            Field("_s").SetValue(null, new MultiplayerSection
            {
                HostIp = "127.0.0.1", Port = ((IPEndPoint)listener.LocalEndpoint).Port
            });
            Field("_session").SetValue(null, null);
            ZenjectExtensions.Installers.GameInitializer.IsGameStarted = false;
            NetPatches.RequestSession("join");
            Call("TryPendingSession");
            check("实机回归：客人在主菜单即开始连接，不等自己选城",
                Field("_session").GetValue(null) != null && NetPatches.PendingSession == null,
                "加入连接必须先于选城，城市由 Welcome 提供");
        }
        finally
        {
            var client = Field("_session").GetValue(null) as NetSession;
            if (client != null) client.Dispose();
            Field("_session").SetValue(null, null);
            Field("_s").SetValue(null, oldSettings);
            Field("_pendingSession").SetValue(null, oldPending);
            ZenjectExtensions.Installers.GameInitializer.IsGameStarted = oldStarted;
            listener.Stop();
        }

        Commands.MenuConsoleCommandsHandler.Padding = -1;
        bool loaded = (bool)Call("LoadCity", 1234, 5678, 15);
        check("实机回归：自动进城提供有效的地图大小与远征范围",
            loaded && Commands.MenuConsoleCommandsHandler.Padding == 1
                && Commands.MenuConsoleCommandsHandler.ExpeditionSize == 9,
            "原生入口必填 padding/expeditionSize，不能猜为 0");
        var offerLink = new PacketLink();
        var offeredSession = new NetSession(NetRole.Client, "map-options-test");
        offeredSession.JoinOn(offerLink, 0);
        offeredSession.OnCityInfo += delegate { Call("LoadCity", 1234, 5678, 15); };
        Field("_session").SetValue(null, offeredSession);
        SignedHandshake.Welcome(offeredSession, offerLink.Incoming, new NetMessage(NetMsg.Welcome, new NetWriter()
            .I32(42).Text("host").I32(1234).I32(5678).I32(15).Text("p1")
            .I32(2).I32(15).Build()));
        offeredSession.Tick(0.01f);
        check("实机回归：自动进城保留房主的地图大小而非固定默认图",
            Commands.MenuConsoleCommandsHandler.Padding == 2
                && Commands.MenuConsoleCommandsHandler.ExpeditionSize == 15,
            "同一城市不同padding仍是不同大小的世界");
        offeredSession.Dispose();
        Field("_session").SetValue(null, null);

        TcpListener relay = new TcpListener(IPAddress.Loopback, 0);
        TcpClient peer = null;
        NetLink reserved = null;
        NetSession guest = null;
        IList seats = (IList)Field("_relaySeats").GetValue(null);
        var hostSessions = (List<NetSession>)Field("_hostSessions").GetValue(null);
        object oldHosting = Field("_hosting").GetValue(null);
        object oldRoomId = Field("_roomId").GetValue(null);
        string oldWorldId = NetCoop.WorldId;
        try
        {
            relay.Start();
            peer = new TcpClient();
            peer.Connect(IPAddress.Loopback, ((IPEndPoint)relay.LocalEndpoint).Port);
            reserved = NetLink.Accepted(relay.AcceptTcpClient());
            Type seatType = typeof(NetPatches).GetNestedType("RelaySeat", BindingFlags.NonPublic);
            object seat = Activator.CreateInstance(seatType, true);
            seatType.GetField("Link").SetValue(seat, reserved);
            seatType.GetField("Url").SetValue(seat, "http://127.0.0.1");
            seats.Clear();
            seats.Add(seat);
            hostSessions.Clear();
            Field("_session").SetValue(null, null);
            Field("_s").SetValue(null, new MultiplayerSection());
            Field("_hosting").SetValue(null, true);
            Call("ServiceRelayHosts");
            Call("PumpSessions", NetSession.HandshakeTimeoutSec + 1f);
            check("实机回归：中转预留座位不因尚无客人而握手超时",
                reserved.Connected && hostSessions.Count == 0,
                "HTTP CONNECT 成功只代表预留座位，不代表客人已到达");

            NetPeerRegistry.Reset();
            NetPeerRegistry.Join("host", "live-host");
            NetCoop.EnsureWorldId();
            Field("_roomId").SetValue(null, "live-relay-opening");
            guest = new NetSession(NetRole.Client, (string)Call("ModVersion"));
            int snapshots = 0;
            guest.OnSnapshot += delegate { snapshots++; };
            guest.ClientKey = "live-guest";
            guest.IdentityDirectory = SignedHandshake.DirectoryFor("live-guest");
            guest.JoinOn(NetLink.Accepted(peer), 0);
            guest.Tick(0.01f);
            for (int i = 0; i < 1000 && !guest.Active && guest.Phase != NetPhase.Dropped; i++)
            {
                Call("ServiceRelayHosts"); Call("PumpSessions", 0.005f);
                guest.Tick(0.005f); Thread.Sleep(1);
            }
            check("实机回归：真正到达的中转客人能够收到Welcome",
                guest.Active, "等到首个协议帧后才启动主机握手");
            int beforeReady = snapshots;
            guest.SendTo(new NetMessage(NetMsg.WorldReady, new byte[0]));
            for (int i = 0; i < 1000 && !guest.WorldSynchronized && guest.Phase != NetPhase.Dropped; i++)
            { Call("PumpSessions", 0.005f); guest.Tick(0.005f); Thread.Sleep(1); }
            check("实机回归：客人地图加载完成后可以重新请求初始状态",
                beforeReady == 0 && snapshots == 1 && guest.WorldSynchronized,
                "地图就绪后才发送一次完整基线，且客机必须收到结束确认");
        }
        finally
        {
            if (guest != null) guest.Dispose();
            if (reserved != null) reserved.Dispose();
            if (peer != null) peer.Close();
            relay.Stop();
            foreach (var session in hostSessions) session.Dispose();
            hostSessions.Clear();
            seats.Clear();
            Field("_session").SetValue(null, null);
            Field("_hosting").SetValue(null, oldHosting);
            Field("_roomId").SetValue(null, oldRoomId);
            typeof(NetCoop).GetProperty("WorldId").SetValue(null, oldWorldId);
            Field("_s").SetValue(null, oldSettings);
            Call("DrainMainThreadWork");
            NetRoom.Reset();
            NetPeerRegistry.Reset();
        }

        Steamworks.SteamAPI.Running = true;
        SteamP2P.AcceptIncoming = delegate { return false; };
        SteamBridge.Rebond();
        bool available = SteamBridge.Available;
        Steamworks.Callback<Steamworks.P2PSessionRequest_t>.Raise(
            new Steamworks.P2PSessionRequest_t { m_steamIDRemote = new Steamworks.CSteamID(77) });
        bool unsolicitedRejected = available && !Steamworks.SteamNetworking.Accepted.Contains(77);
        SteamP2P.AcceptIncoming = delegate { return true; };
        SteamBridge.Rebond();
        available = SteamBridge.Available;
        Steamworks.Callback<Steamworks.P2PSessionRequest_t>.Raise(
            new Steamworks.P2PSessionRequest_t { m_steamIDRemote = new Steamworks.CSteamID(78) });
        check("实机回归：Steam只在房主开房时接收未知客机请求，但接收发生在首包之前",
            unsolicitedRejected && available && Steamworks.SteamNetworking.Accepted.Contains(78),
            "未开房时不积累陌生会话；允许入房时先Accept再读取Hello");
        SteamLink outgoing = SteamP2P.Connect(79);
        SteamP2P.Reset();
        check("network regression: resetting the Steam room closes every accepted peer session",
            outgoing != null && outgoing.Closed
                && Steamworks.SteamNetworking.Closed.Contains(79)
                && SteamP2P.LinkCount == 0 && SteamP2P.PendingCount == 0,
            "room teardown must not leave Steam P2P sessions open");
        SteamP2P.AcceptIncoming = null;
        Steamworks.SteamAPI.Running = false;
        SteamBridge.Rebond();
    }

    private sealed class SceneService { }
    private sealed class PacketLink : INetLink
    {
        public readonly Queue<NetMessage> Incoming = new Queue<NetMessage>();
        public bool Connected { get { return true; } }
        public bool HasPendingMessages { get { return Incoming.Count > 0; } }
        public float RttMs { get { return 0f; } }
        public event Action<string> OnDropped { add { } remove { } }
        public void Send(NetMessage message) { }
        public bool TryReceive(out NetMessage message)
        { message = Incoming.Count == 0 ? null : Incoming.Dequeue(); return message != null; }
        public void Tick(float dt) { }
        public void OnPong(ushort id) { }
        public void Dispose() { }
    }
    private sealed class MenuTransform { public object parent { get; set; } }
    private sealed class NativeMenuButton
    {
        public Action<object> Handler;
        public void AddClickListener(Action<object> action) { Handler = action; }
        public void Click() { Handler(null); }
    }
}

namespace Zenject
{
    public sealed class SceneContext : UnityEngine.Object
    {
        public SceneContainer Container { get; } = new SceneContainer();
    }
    public sealed class SceneContainer
    {
        public readonly Dictionary<Type, object> Values = new Dictionary<Type, object>();
        public object Resolve(Type type)
        {
            object value;
            return Values.TryGetValue(type, out value) ? value : null;
        }
    }
}

namespace Commands
{
    public static class MenuConsoleCommandsHandler
    {
        public static bool ThrowOnLoad;
        public static int Padding, ExpeditionSize, X, Y, Zoom, LoadCalls;
        public static Action OnLoad;
        public static void LoadTileWithConfiguration(int x, int y, int zoom, int padding,
            int expeditionSize, object offset, bool fromSuggestedCitiesList,
            object cacheParameters = null, string saveFolderPath = null)
        {
            if (ThrowOnLoad) throw new InvalidOperationException("native city loader unavailable");
            if (ZenjectExtensions.Installers.ScenesManager.IsSceneSwitching) return;
            LoadCalls++; X = x; Y = y; Zoom = zoom;
            Padding = padding;
            ExpeditionSize = expeditionSize;
            if (OnLoad != null) OnLoad();
        }
    }
}

namespace Controllers.Time
{
    public sealed class TimeChangerController
    {
        public void SetSpeedMultiplier(float speed, bool shouldPlaySound = true)
        { TimeController.SpeedMultiplier = speed; }
    }
}

namespace Steamworks
{
    public struct CSteamID
    {
        public ulong m_SteamID;
        public CSteamID(ulong value) { m_SteamID = value; }
    }
    public struct P2PSessionRequest_t { public CSteamID m_steamIDRemote; }
    public enum EP2PSend { Unreliable, UnreliableNoDelay, Reliable }
    public static class SteamAPI
    {
        public static bool Running;
        public static bool IsSteamRunning() { return Running; }
    }
    public static class SteamUser
    {
        public static CSteamID GetSteamID() { return new CSteamID(99); }
    }
    public static class SteamNetworking
    {
        public static Func<CSteamID, byte[], uint, EP2PSend, int, bool> SendPacket;
        public static readonly HashSet<ulong> Accepted = new HashSet<ulong>();
        public static readonly HashSet<ulong> Closed = new HashSet<ulong>();
        public static bool AcceptP2PSessionWithUser(CSteamID id) { Accepted.Add(id.m_SteamID); return true; }
        public static bool CloseP2PSessionWithUser(CSteamID id) { Closed.Add(id.m_SteamID); return true; }
        public static bool AllowP2PPacketRelay(bool allow) { return true; }
        public static bool IsP2PPacketAvailable(out uint size, int channel) { size = 0; return false; }
        public static bool ReadP2PPacket(byte[] data, uint count, out uint size, out CSteamID id, int channel)
        { size = 0; id = default(CSteamID); return false; }
        public static bool SendP2PPacket(CSteamID id, byte[] data, uint count, EP2PSend kind, int channel)
        { return SendPacket == null || SendPacket(id, data, count, kind, channel); }
    }
    public sealed class Callback<T> : IDisposable
    {
        public delegate void DispatchDelegate(T value);
        private static DispatchDelegate _callback;
        public static Callback<T> Create(DispatchDelegate callback)
        { _callback = callback; return new Callback<T>(); }
        public static void Raise(T value) { if (_callback != null) _callback(value); }
        public void Dispose() { _callback = null; }
    }
}
