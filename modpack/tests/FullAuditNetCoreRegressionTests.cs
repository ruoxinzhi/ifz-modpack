using System;
using System.Collections;
using System.Collections.Generic;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using IFZ.ModPack;

internal static class FullAuditNetCoreRegressionTests
{
    private const BindingFlags Hidden = BindingFlags.NonPublic | BindingFlags.Static;
    private const string Version = "full-audit-net";
    private static object Get(string name) { return typeof(NetPatches).GetField(name, Hidden).GetValue(null); }
    private static void Set(string name, object value) { typeof(NetPatches).GetField(name, Hidden).SetValue(null, value); }
    private static object Call(string name, params object[] args)
    { return typeof(NetPatches).GetMethod(name, Hidden).Invoke(null, args); }

    private static NetMessage Hello(string steam, string key)
    { return new NetMessage(NetMsg.Hello, new NetWriter().I32(NetSession.ProtoVersion).Text(Version)
        .Text("audit guest").Text("").Text(steam).Text(key).Build()); }

    private static void Feed(SteamLink link, NetMessage message)
    {
        byte[] packet = new byte[SteamLink.ChunkHeader + 1 + message.Payload.Length];
        packet[3] = 1; packet[7] = 1; packet[SteamLink.ChunkHeader] = message.Type;
        ulong epoch = link.ConnectionEpoch == 0 ? 1937UL : link.ConnectionEpoch;
        for (int j = 0; j < 8; j++) packet[8 + j] = (byte)(epoch >> ((7 - j) * 8));
        Buffer.BlockCopy(message.Payload, 0, packet, SteamLink.ChunkHeader + 1, message.Payload.Length);
        link.Consume(packet, packet.Length);
    }

    public static void Run(Action<string, bool, string> check)
    {
        SteamIdentity(check);
        Admission(check);
        Headquarters(check);
        DeltaClock(check);
        PendingConnections(check);
        HandshakeBudget(check);
    }

    private static void SteamIdentity(Action<string, bool, string> check)
    {
        const ulong Remote = 76561198000000111UL;
        bool running = Steamworks.SteamAPI.Running; var oldSender = Steamworks.SteamNetworking.SendPacket;
        try
        {
            Steamworks.SteamAPI.Running = true; SteamBridge.Rebond();
            foreach (bool matching in new[] { false, true })
            {
                var sent = new List<NetMessage>();
                Steamworks.SteamNetworking.SendPacket = delegate(Steamworks.CSteamID id, byte[] bytes, uint count, Steamworks.EP2PSend mode, int channel)
                {
                    byte[] payload = new byte[(int)count - SteamLink.ChunkHeader - 1];
                    Buffer.BlockCopy(bytes, SteamLink.ChunkHeader + 1, payload, 0, payload.Length);
                    sent.Add(new NetMessage(bytes[SteamLink.ChunkHeader], payload)); return true;
                };
                var link = new SteamLink(Remote, true);
                using (var session = new NetSession(NetRole.Host, Version) { Diagnostic = true })
                {
                    int seats = 0; string identity = null; string bannedIdentity = null;
                    session.AuthenticatedSeatFor = delegate(string name, string legacy, string key, string remote)
                    { seats++; identity = remote; return "p1"; };
                    session.BanCheck = delegate(string steam, string name) { bannedIdentity = steam; return false; };
                    SignedHandshake.HostOn(session, link, 42);
                    Feed(link, Hello(matching ? Remote.ToString() : "76561198000000999", "fallback"));
                    session.Tick(0.01f);
                    NetMessage challenge = sent.Find(m => m.Type == NetMsg.IdentityChallenge);
                    if (matching && challenge != null) { Feed(link, SignedHandshake.Proof(challenge, "real-steam-audit")); session.Tick(0.01f); }
                    check(matching ? "Full audit net: real Steam sender proves its key and reaches admission with its transport identity"
                        : "Full audit net: forged Steam identity is rejected before bans or seating",
                        matching ? seats == 1 && identity == Remote.ToString() && bannedIdentity == Remote.ToString()
                            : seats == 0 && bannedIdentity == null && session.Phase == NetPhase.Dropped,
                        "seats=" + seats + " identity=" + identity + " phase=" + session.Phase);
                }
            }
        }
        finally { Steamworks.SteamNetworking.SendPacket = oldSender; Steamworks.SteamAPI.Running = running; SteamBridge.Rebond(); }
    }

    private static void Admission(Action<string, bool, string> check)
    {
        object settings = Get("_s"), hosting = Get("_hosting");
        var oldPeers = NetPeerRegistry.Snapshot();
        var oldRoom = NetRoom.Snapshot;
        try
        {
            Set("_s", new MultiplayerSection()); Set("_hosting", true);
            SignedHandshake.PrepareNativeWorld();
            foreach (string mode in new[] { "host", "active", "offline", "new" })
            {
                NetRoom.Reset(); NetPeerRegistry.Reset();
                NetPeerRegistry.StartHost("host", "public-host-id");
                var original = new NetSession(NetRole.Host, Version) { Diagnostic = true };
                var originalLink = new ConnectionJourneyRegressionTests.Link();
                SignedHandshake.AutoHostOn(original, originalLink, 42);
                original.SeatFor = delegate { return "p1"; };
                originalLink.Incoming.Enqueue(Hello("", "public-guest-id")); original.Tick(0.01f);
                string knownKey = NetIdentity.PublicKey(SignedHandshake.DirectoryFor("public-guest-id"), original.WorldId);
                NetPeer guest = NetPeerRegistry.JoinAuthenticated("original guest", "public-guest-id", knownKey, "");
                NetRoom.Add(guest.Owner, original);
                if (mode == "offline") { NetRoom.Remove(guest.Owner); NetPeerRegistry.Leave(guest.Owner); original.Dispose(); }
                string key = mode == "host" ? "public-host-id" : mode == "new" ? "new-private-install" : "public-guest-id";
                var link = new ConnectionJourneyRegressionTests.Link();
                using (var session = new NetSession(NetRole.Host, Version) { Diagnostic = true })
                {
                    Call("Wire", session); session.OnActivated = null;
                    session.WorldId = original.WorldId; session.RoomId = original.RoomId;
                    SignedHandshake.AutoHostOn(session, link, 42, mode == "offline" ? "public-guest-id" : "new-proof-" + mode);
                    link.Incoming.Enqueue(Hello("", key)); session.Tick(0.01f);
                    check("Full audit net: TCP admission " + mode + " preserves colony authority",
                        session.Active && session.MyOwner == (mode == "offline" ? guest.Owner : "p2")
                            && NetPeerRegistry.Host.Name == "host"
                            && (mode == "offline" || ReferenceEquals(NetRoom.SessionOf(guest.Owner), original)),
                        "phase=" + session.Phase + " owner=" + session.MyOwner + " host=" + NetPeerRegistry.Host.Name);
                }
                original.Dispose();
            }
            var bypass = new ConnectionJourneyRegressionTests.Link();
            using (var session = new NetSession(NetRole.Host, Version) { Diagnostic = true })
            {
                session.SeatFor = delegate { return "p0"; }; SignedHandshake.AutoHostOn(session, bypass, 42);
                bypass.Incoming.Enqueue(Hello("", "new-id")); session.Tick(0.01f);
                check("Full audit net: session never welcomes a guest as p0", !session.Active
                    && !bypass.Sent.Exists(m => m.Type == NetMsg.Welcome), "phase=" + session.Phase);
            }
        }
        finally
        {
            NetRoom.Reset(); foreach (var item in oldRoom) NetRoom.Add(item.Owner, item.Session);
            NetPeerRegistry.ApplyRoster(oldPeers); Set("_s", settings); Set("_hosting", hosting);
        }
    }

    private sealed class Home : UnityEngine.Component
    { public string GetId() { return "audit-home"; } }

    private static void Headquarters(Action<string, bool, string> check)
    {
        object oldHome = Controllers.HqController.MainHeadquarter;
        object oldSeat = Get("_mySeat");
        FieldInfo property = typeof(NetHost).GetField("_hqProperty2", Hidden);
        object oldProperty = property.GetValue(null);
        var oldBases = NetBases.Export();
        try
        {
            var home = new Home(); home.transform.position = new UnityEngine.Vector3(123f, 7f, -456f);
            Controllers.HqController.MainHeadquarter = home; property.SetValue(null, null);
            NetWorld.Bind();
            float x, z; bool found = NetWorld.HqPosition(out x, out z);
            check("Full audit net: native instance MainHq contract yields real HQ coordinates",
                found && x == 123f && z == -456f, "found=" + found + " x=" + x + " z=" + z);
            NetBases.Reset(); Set("_mySeat", "p0"); Call("RegisterHostBase");
            NetBases.Base record = NetBases.Of("p0");
            check("Full audit net: host registration preserves nonzero HQ coordinates",
                record != null && record.X == 123f && record.Z == -456f && ReferenceEquals(record.Structure, home),
                record == null ? "no base" : "x=" + record.X + " z=" + record.Z);
            Controllers.HqController.MainHeadquarter = null;
            bool missing = NetWorld.HqPosition(out x, out z); Call("RegisterHostBase");
            check("Full audit net: missing HQ cannot overwrite a valid colony anchor", !missing
                && record != null && record.X == 123f && record.Z == -456f, "found=" + missing);
        }
        finally
        {
            Controllers.HqController.MainHeadquarter = oldHome; property.SetValue(null, oldProperty);
            Set("_mySeat", oldSeat); NetBases.Reset(); NetBases.Import(oldBases);
        }
    }

    private static NetMessage Delta(int tick, int id, float x)
    {
        var writer = new NetWriter().I32(tick).Var(id == 0 ? 0u : 1u);
        if (id != 0) writer.I32(id).U8(0).I32((int)(x * 100f)).I32(0).U8(1);
        return new NetMessage(NetMsg.Delta, writer.Var(0).Build());
    }

    private static void DeltaClock(Action<string, bool, string> check)
    {
        var viewer = new NetDelta(); float x, z;
        viewer.ApplyDelta(Delta(1, 1, 0f)); viewer.ApplyDelta(Delta(2, 1, 1f));
        viewer.ApplyDelta(Delta(3, 0, 0f));
        bool shown = viewer.TryRender(1, 0f, out x, out z);
        check("Full audit net: empty delta advances a stopped marker to its last position",
            shown && Math.Abs(x - 1f) < 0.0001f, "x=" + x);
        viewer.ApplyDelta(Delta(4, 0, 0f));
        shown = viewer.TryRender(1, 0f, out x, out z);
        check("Full audit net: later empty deltas do not replay old motion", shown && x == 1f, "x=" + x);
        viewer.ApplyDelta(Delta(2, 1, -20f));
        shown = viewer.TryRender(1, 0f, out x, out z);
        check("Full audit net: delayed deltas never roll a marker backwards", shown && x == 1f, "x=" + x);
        var sparse = new NetDelta(); sparse.ApplyDelta(Delta(1, 1, 0f)); sparse.ApplyDelta(Delta(4, 1, 3f));
        shown = sparse.TryRender(1, 0f, out x, out z);
        check("Full audit net: sparse sample interpolation uses its actual three tick interval",
            shown && Math.Abs(x - 2f) < 0.0001f, "x=" + x);
        shown = sparse.TryRender(1, 0.2f, out x, out z);
        check("Full audit net: sparse sample extrapolation preserves metres per tick",
            shown && Math.Abs(x - 4f) < 0.0001f, "x=" + x);
    }

    private static void PendingConnections(Action<string, bool, string> check)
    {
        var clients = new List<TcpClient>();
        var oldPeers = NetPeerRegistry.Snapshot();
        try
        {
            NetPeerRegistry.Reset(); NetPeerRegistry.StartHost("host", "host-key");
            if (!NetServer.Start(0)) { check("Full audit net: pending TCP listener starts", false, NetServer.LastError); return; }
            for (int i = 0; i < 24; i++)
            {
                var client = new TcpClient(); clients.Add(client); client.Connect("127.0.0.1", NetServer.Port);
            }
            SpinWait.SpinUntil(() => NetServer.PendingCount + NetServer.Refused >= 24, 3000);
            check("Full audit net: accepted sockets waiting for Hello have a finite eight-connection budget",
                NetServer.PendingCount <= 8 && NetServer.Refused >= 16,
                "pending=" + NetServer.PendingCount + " refused=" + NetServer.Refused);
            NetServer.Stop();
            check("Full audit net: stopping clears pending TCP admission", NetServer.PendingCount == 0, "pending=" + NetServer.PendingCount);
            NetServer.Start(0); var renewed = new TcpClient(); clients.Add(renewed); renewed.Connect("127.0.0.1", NetServer.Port);
            SpinWait.SpinUntil(() => NetServer.PendingCount > 0, 1000);
            check("Full audit net: a new room can admit after the prior queue is closed",
                NetServer.PendingCount == 1, "pending=" + NetServer.PendingCount);
        }
        finally { NetServer.Stop(); foreach (var client in clients) client.Close(); NetPeerRegistry.ApplyRoster(oldPeers); }
    }

    private static void HandshakeBudget(Action<string, bool, string> check)
    {
        IList sessions = (IList)Get("_hostSessions"); var old = new List<NetSession>();
        foreach (NetSession session in sessions) old.Add(session);
        object primary = Get("_session"); var created = new List<NetSession>(); int refused = 0;
        try
        {
            sessions.Clear(); Set("_session", null);
            for (int i = 0; i < 12; i++)
            {
                var link = new ConnectionJourneyRegressionTests.Link();
                var session = new NetSession(NetRole.Host, Version) { Diagnostic = true }; created.Add(session);
                session.HostOn(link, 42); session.Tick(0.01f); Call("TrackHostSession", session);
                if (link.Sent.Exists(m => m.Type == NetMsg.Bye)) refused++;
            }
            check("Full audit net: room handshake budget rejects excess before they become live sessions",
                sessions.Count == 8 && refused == 4, "tracked=" + sessions.Count + " refused=" + refused);
            foreach (NetSession session in created) session.Dispose();
            var next = new NetSession(NetRole.Host, Version) { Diagnostic = true }; created.Add(next);
            next.HostOn(new ConnectionJourneyRegressionTests.Link(), 42); next.Tick(0.01f); Call("TrackHostSession", next);
            check("Full audit net: closed handshakes release admission without waiting for another room",
                sessions.Contains(next), "closed sessions must not consume the budget");
        }
        finally
        {
            foreach (var session in created) session.Dispose(); sessions.Clear();
            foreach (var session in old) sessions.Add(session); Set("_session", primary);
        }
    }
}
