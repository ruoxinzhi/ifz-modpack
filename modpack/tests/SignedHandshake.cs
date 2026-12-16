using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using IFZ.ModPack;

/// <summary>Exercises the current protocol through real signed frames, without a diagnostic bypass.</summary>
internal static class SignedHandshake
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "ifz-signed-fixtures-" + Guid.NewGuid().ToString("N"));

    static SignedHandshake()
    {
        AppDomain.CurrentDomain.ProcessExit += delegate
        { try { if (Directory.Exists(Root)) Directory.Delete(Root, true); } catch (Exception) { } };
    }

    internal static string DirectoryFor(string fixtureIdentity)
    { return Path.Combine(Root, NetSession.Hash(fixtureIdentity ?? "fixture")); }

    internal static void PrepareNativeWorld()
    {
        // Tests that enter through Wire skip Apply's normal native binding stage.
        if (!NetUnits.Bind() || !NetCombat.Bind() || !NetCombat.DeathCaptureReady)
            throw new InvalidOperationException("Native host fixture is incomplete: " + NetCombat.Unavailable);
    }

    internal static void HostOn(NetSession host, INetLink link, int map)
    {
        if (string.IsNullOrEmpty(host.WorldId)) host.WorldId = "signed-fixture-world";
        if (string.IsNullOrEmpty(host.RoomId)) host.RoomId = "signed-fixture-room";
        host.HostOn(link, map);
    }

    internal static void AutoHostOn(NetSession host, INetLink fakeLink, int map, string fixtureIdentity = null)
    { HostOn(host, new AnsweringLink(fakeLink, fixtureIdentity), map); }

    private sealed class AnsweringLink : INetLink
    {
        private readonly INetLink _inner;
        private readonly string _fixtureIdentity;
        private readonly Queue<NetMessage> _answers = new Queue<NetMessage>();
        internal AnsweringLink(INetLink inner, string identity) { _inner = inner; _fixtureIdentity = identity; }
        public bool Connected { get { return _inner.Connected; } }
        public bool HasPendingMessages { get { return _inner.HasPendingMessages || _answers.Count > 0; } }
        public float RttMs { get { return _inner.RttMs; } }
        public event Action<string> OnDropped { add { _inner.OnDropped += value; } remove { _inner.OnDropped -= value; } }
        public void Send(NetMessage message)
        {
            _inner.Send(message);
            if (message.Type != NetMsg.IdentityChallenge) return;
            var reader = new NetReader(message.Payload); reader.Text(); reader.Text(); reader.Text(); reader.Text();
            string claim = reader.Text();
            _answers.Enqueue(Proof(message, _fixtureIdentity ?? claim));
        }
        public bool TryReceive(out NetMessage message)
        {
            if (_inner.TryReceive(out message)) return true;
            message = _answers.Count == 0 ? null : _answers.Dequeue(); return message != null;
        }
        public void Tick(float dt) { _inner.Tick(dt); }
        public void OnPong(ushort id) { _inner.OnPong(id); }
        public void Dispose() { _answers.Clear(); _inner.Dispose(); }
    }

    internal static void Welcome(NetSession guest, Queue<NetMessage> incoming, NetMessage welcome)
    {
        var reader = new NetReader(welcome.Payload);
        int map = reader.I32(); string name = reader.Text();
        int tx = reader.I32(), ty = reader.I32(), zoom = reader.I32(); string owner = reader.Text();
        int padding = reader.HasMore() ? reader.I32() : 1, expedition = reader.HasMore() ? reader.I32() : 9;
        string world = reader.HasMore() ? reader.Text() : "signed-fixture-world";
        string room = reader.HasMore() ? reader.Text() : "signed-fixture-room";
        string relay = reader.HasMore() ? reader.Text() : "";
        guest.IdentityDirectory = DirectoryFor(guest.ClientKey);
        string steam = SteamBridge.MySteamIdText;
        string claim = string.IsNullOrEmpty(steam) ? guest.ClientKey : steam;
        incoming.Enqueue(new NetMessage(NetMsg.IdentityChallenge, new NetWriter().Text(world).Text(room)
            .Text(NetIdentity.Nonce()).Text(relay).Text(claim).Build()));
        Stopwatch watch = Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < 10000 && !ProofWasPrepared(guest)
            && guest.Phase != NetPhase.Dropped)
        {
            guest.Tick(0.01f);
            System.Threading.Thread.Sleep(1);
        }
        incoming.Enqueue(new NetMessage(NetMsg.Welcome, new NetWriter().I32(map).Text(name).I32(tx).I32(ty).I32(zoom)
            .Text(owner).I32(padding).I32(expedition).Text(world).Text(room).Text(relay).Build()));
    }

    internal static bool PumpIdentityProof(NetSession guest, ConnectionJourneyRegressionTests.Link link,
        int timeoutMilliseconds = 10000)
    {
        Stopwatch watch = Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < timeoutMilliseconds && guest.Phase != NetPhase.Dropped
            && !link.Sent.Exists(message => message.Type == NetMsg.IdentityProof))
        {
            guest.Tick(0.01f);
            System.Threading.Thread.Sleep(1);
        }
        return link.Sent.Exists(message => message.Type == NetMsg.IdentityProof);
    }

    private static bool ProofWasPrepared(NetSession guest)
    {
        FieldInfo field = typeof(NetSession).GetField("_proofSent", BindingFlags.Instance | BindingFlags.NonPublic);
        return field != null && (bool)field.GetValue(guest);
    }

    internal static NetMessage Proof(NetMessage challenge, string fixtureIdentity)
    {
        var reader = new NetReader(challenge.Payload);
        string world = reader.Text(), room = reader.Text(), nonce = reader.Text(); reader.Text();
        string claim = reader.Text();
        string directory = DirectoryFor(fixtureIdentity);
        return new NetMessage(NetMsg.IdentityProof, new NetWriter().Text(NetIdentity.PublicKey(directory, world))
            .Text(NetIdentity.SignClaim(directory, world, room, nonce, claim)).Build());
    }

    internal static void Answer(NetSession host, object fakeLink, string fixtureIdentity)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var sent = (List<NetMessage>)fakeLink.GetType().GetField("Sent", flags).GetValue(fakeLink);
        NetMessage challenge = sent.FindLast(m => m.Type == NetMsg.IdentityChallenge);
        if (challenge == null || host.Phase != NetPhase.Handshaking) return;
        var incoming = (Queue<NetMessage>)fakeLink.GetType().GetField("Incoming", flags).GetValue(fakeLink);
        incoming.Enqueue(Proof(challenge, fixtureIdentity)); host.Tick(0.01f);
    }
}
