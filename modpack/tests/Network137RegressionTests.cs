using System;
using System.Collections.Generic;
using System.Reflection;
using IFZ.ModPack;

internal static class Network137RegressionTests
{
    private const BindingFlags Hidden = BindingFlags.NonPublic | BindingFlags.Static;
    private const string Version = "network-137-regression";

    private sealed class RejectWelcomeLink : INetLink
    {
        private readonly ConnectionJourneyRegressionTests.Link _inner = new ConnectionJourneyRegressionTests.Link();
        public bool Connected { get { return _inner.Connected; } }
        public bool HasPendingMessages { get { return _inner.HasPendingMessages; } }
        public float RttMs { get { return _inner.RttMs; } }
        public event Action<string> OnDropped { add { _inner.OnDropped += value; } remove { _inner.OnDropped -= value; } }
        public void Send(NetMessage message)
        {
            if (message.Type == NetMsg.Welcome) throw new InvalidOperationException("simulated socket write failure");
            _inner.Send(message);
        }
        public bool TryReceive(out NetMessage message) { return _inner.TryReceive(out message); }
        public void Tick(float dt) { _inner.Tick(dt); }
        public void OnPong(ushort id) { _inner.OnPong(id); }
        public void Dispose() { _inner.Dispose(); }
    }

    private static object Get(string name) { return typeof(NetPatches).GetField(name, Hidden).GetValue(null); }
    private static void Set(string name, object value) { typeof(NetPatches).GetField(name, Hidden).SetValue(null, value); }
    private static object Call(string name, params object[] args)
    { return typeof(NetPatches).GetMethod(name, Hidden).Invoke(null, args); }

    public static void Run(Action<string, bool, string> check)
    {
        RegressionLifecycle.OpenNetworkWork();
        var oldPeers = NetPeerRegistry.Snapshot();
        var oldGuests = NetRoom.Snapshot;
        var hostSessions = (List<NetSession>)Get("_hostSessions");
        var oldSessions = new List<NetSession>(hostSessions);
        var awaySeats = (Dictionary<string, float>)Get("_awaySeats");
        var oldAwaySeats = new Dictionary<string, float>(awaySeats, StringComparer.Ordinal);
        object oldSession = Get("_session"), oldSettings = Get("_s"), oldHosting = Get("_hosting");
        object oldSeat = Get("_mySeat"), oldRoomId = Get("_roomId");
        var session = new NetSession(NetRole.Host, Version);
        try
        {
            SignedHandshake.PrepareNativeWorld();
            NetRoom.Reset();
            NetPeerRegistry.ApplyRoster(new List<NetPeer>
            {
                new NetPeer { Owner = "p0", Name = "host", Active = true },
                new NetPeer { Owner = "p900000000", Name = "reserved fixture", Active = false }
            });
            Set("_s", new MultiplayerSection()); Set("_hosting", true);
            Set("_mySeat", "p0"); Set("_roomId", "network-137-room"); Set("_session", session);
            hostSessions.Clear();
            Call("Wire", session);
            session.WorldId = "network-137-world";
            session.BanCheck = (steam, name) => false;
            var link = new RejectWelcomeLink();
            SignedHandshake.AutoHostOn(session, link, 42, "network-137-unseated-player");
            Call("TrackHostSession", session);
            // AnsweringLink signs the real challenge. Its inner link rejects Welcome only,
            // after the host has committed the authenticated seat but before OnActivated.
            var raw = typeof(RejectWelcomeLink).GetField("_inner", BindingFlags.NonPublic | BindingFlags.Instance)
                .GetValue(link) as ConnectionJourneyRegressionTests.Link;
            raw.Incoming.Enqueue(new NetMessage(NetMsg.Hello, new NetWriter()
                .I32(NetSession.ProtoVersion).Text(Version).Text("late player")
                .Text("").Text("").Text("network-137-unseated-player")
                .Text(session.WorldId).Text(session.RoomId).Text("").Build()));
            session.Tick(0.01f);
            // A second accept can precede the posted cleanup when the main-thread queue is busy.
            using (var nextConnection = new NetSession(NetRole.Host, Version))
            {
                nextConnection.HostOn(new ConnectionJourneyRegressionTests.Link(), 42);
                Call("TrackHostSession", nextConnection);
                Call("DrainMainThreadWork");
            }

            NetPeer admitted = NetPeerRegistry.ByName("late player");
            int activeAfterFailedActivation = NetPeerRegistry.ActiveCount;
            int liveRoomBindings = NetRoom.Count;
            // Six legitimate new guests fill p2..p7. If failed activation leaked p1 as
            // active, the next real identity is rejected despite only seven live humans.
            for (int i = 0; i < 6; i++)
            {
                string identity = "network-137-fill-" + i;
                string publicKey = NetIdentity.PublicKey(SignedHandshake.DirectoryFor(identity), session.WorldId);
                NetPeerRegistry.JoinAuthenticated("filler " + i, identity, publicKey, "");
            }
            string nextIdentity = "network-137-next";
            string nextKey = NetIdentity.PublicKey(SignedHandshake.DirectoryFor(nextIdentity), session.WorldId);
            NetPeer next = NetPeerRegistry.JoinAuthenticated("next player", nextIdentity, nextKey, "");

            check("network 1.3.7: authenticated identity is released when Welcome fails before the room binds its session",
                admitted != null && session.Phase == NetPhase.Dropped && liveRoomBindings == 0
                    && activeAfterFailedActivation == 1 && next != null && next.Owner == "p900000008"
                    && NetPeerRegistry.ActiveCount == 8,
                "owner=" + (admitted == null ? "none" : admitted.Owner)
                    + " phase=" + session.Phase + " roomBindings=" + liveRoomBindings
                    + " activeAfterDrop=" + activeAfterFailedActivation
                    + " next=" + (next == null ? "refused" : next.Owner)
                    + " peerActive=" + (admitted == null ? "missing" : NetPeerRegistry.Of(admitted.Owner).Active)
                    + " hosting=" + Get("_hosting") + " tracked=" + hostSessions.Contains(session)
                    + " sessionOwner=" + session.MyOwner
                    + " sessionRole=" + session.Role
                    + " logs=" + string.Join(" | ", UnityEngine.Debug.Messages.FindAll(x =>
                        x.Contains("peer-left") || x.Contains("peer left") || x.Contains("seat offline"))));
        }
        catch (Exception error)
        {
            check("network 1.3.7 fixture reaches the authenticated pre-activation failure path", false, error.ToString());
        }
        finally
        {
            session.Dispose();
            Call("DrainMainThreadWork");
            NetRoom.Reset(); foreach (NetRoom.Entry entry in oldGuests) NetRoom.Add(entry.Owner, entry.Session);
            NetPeerRegistry.ApplyRoster(oldPeers);
            awaySeats.Clear(); foreach (var pair in oldAwaySeats) awaySeats.Add(pair.Key, pair.Value);
            hostSessions.Clear(); hostSessions.AddRange(oldSessions);
            Set("_session", oldSession); Set("_s", oldSettings); Set("_hosting", oldHosting);
            Set("_mySeat", oldSeat); Set("_roomId", oldRoomId);
        }
    }
}
