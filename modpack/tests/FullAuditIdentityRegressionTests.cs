using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Diagnostics;
using System.Net.Sockets;
using System.Threading;
using System.Collections;
using IFZ.ModPack;

internal static class FullAuditIdentityRegressionTests
{
    private const BindingFlags Hidden = BindingFlags.NonPublic | BindingFlags.Static;
    private static readonly Type Identity = typeof(NetSession).Assembly.GetType("IFZ.ModPack.NetIdentity");
    private static object Invoke(string method, params object[] args)
    { return Identity.GetMethod(method, BindingFlags.Public | BindingFlags.Static).Invoke(null, args); }
    private static string Public(string directory, string world) { return (string)Invoke("PublicKey", directory, world); }
    private static string Sign(string directory, string world, string room, string nonce)
    { return (string)Invoke("Sign", directory, world, room, nonce); }
    private static bool Verify(string key, string world, string room, string nonce, string proof)
    { return (bool)Invoke("Verify", key, world, room, nonce, proof); }
    private static FieldInfo PeerField(string name) { return typeof(NetPeer).GetField(name); }
    private static void SetPeer(NetPeer peer, string name, object value) { PeerField(name).SetValue(peer, value); }
    private static string TextPeer(NetPeer peer, string name) { return (string)PeerField(name).GetValue(peer); }

    public static void Run(Action<string, bool, string> check)
    {
        IdentityCredentialRegressionTests.Run(check);
        SteamRequestBudget(check);
        Roster(check);
        if (Identity == null)
        { check("Full audit identity: a world credential can prove possession without sending its private key", false, "identity proof boundary unavailable"); return; }
        string directory = Path.Combine(Path.GetTempPath(), "ifz-identity-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try { Proof(directory, check); Registry(directory, check); Session(directory, check); AsyncIdentityPump(directory, check); GuestBoundaries(directory, check); TcpAdmission(directory, check); MigrationSources(directory, check); FieldBudgets(directory, check); }
        finally { Directory.Delete(directory, true); }
    }

    private static void SteamRequestBudget(Action<string, bool, string> check)
    {
        bool running = Steamworks.SteamAPI.Running;
        var allow = SteamP2P.AcceptIncoming;
        try
        {
            SteamP2P.Reset(); Steamworks.SteamAPI.Running = true; SteamBridge.Rebond();
            SteamP2P.AcceptIncoming = delegate { return true; };
            int accepted = 0;
            for (ulong id = 76561198001000000UL; id < 76561198001000024UL; id++)
                if (SteamP2P.AcceptRequest(id)) accepted++;
            check("Full audit identity: callback-only Steam peers reserve a bounded handshake slot before their first packet",
                accepted == NetServer.MaxPendingConnections && SteamP2P.PendingCount == accepted
                    && SteamP2P.LinkCount == accepted,
                "accepted=" + accepted + " pending=" + SteamP2P.PendingCount + " links=" + SteamP2P.LinkCount);
            SteamLink pending;
            while ((pending = SteamP2P.TakePending()) != null)
            {
                using (var session = new NetSession(NetRole.Host, "callback-budget") { Diagnostic = true })
                { session.HostOn(pending, 1); session.Tick(0.01f); session.Tick(NetSession.HandshakeTimeoutSec + 1); }
            }
            check("Full audit identity: silent Steam request timeouts release their native sessions and admit a later peer",
                SteamP2P.LinkCount == 0 && SteamP2P.AcceptRequest(76561198001000099UL)
                    && SteamP2P.PendingCount == 1, "links=" + SteamP2P.LinkCount + " pending=" + SteamP2P.PendingCount);
        }
        finally
        {
            SteamP2P.Reset(); SteamP2P.AcceptIncoming = allow; Steamworks.SteamAPI.Running = running; SteamBridge.Rebond();
            for (ulong id = 76561198001000000UL; id < 76561198001000024UL; id++)
            { Steamworks.SteamNetworking.Accepted.Remove(id); Steamworks.SteamNetworking.Closed.Remove(id); }
            Steamworks.SteamNetworking.Accepted.Remove(76561198001000099UL); Steamworks.SteamNetworking.Closed.Remove(76561198001000099UL);
        }
    }

    private static void Roster(Action<string, bool, string> check)
    {
        var peer = new NetPeer { Owner = "p1", Name = "guest", Key = "old-install-key", Active = false };
        NetMessage message = NetCmd.EncRoster(new List<NetPeer> { peer }, new List<string>());
        NetCmd.RoomState state = NetCmd.DecRoster(message.Payload);
        check("Full audit identity: public roster never discloses a colony recovery identity",
            state.Seats.Count == 1 && string.IsNullOrEmpty(state.Seats[0].Key),
            "disclosed=" + (state.Seats.Count == 0 ? "missing peer" : state.Seats[0].Key));
    }

    private static void Proof(string directory, Action<string, bool, string> check)
    {
        string key = Public(directory, "world-A"), again = Public(directory, "world-A");
        string proof = Sign(directory, "world-A", "room-A", "nonce-A");
        check("Full audit identity: same saved world retains the signing identity", key == again
            && Verify(key, "world-A", "room-A", "nonce-A", proof), "private credential must survive reload");
        string other = Public(directory, "world-B");
        check("Full audit identity: public credentials cannot forge another world or challenge", key != other
            && !Verify(key, "world-A", "room-B", "nonce-A", proof)
            && !Verify(key, "world-B", "room-A", "nonce-A", proof)
            && !Verify(key, "world-A", "room-A", "nonce-B", proof)
            && !Verify(other, "world-A", "room-A", "nonce-A", proof), "world, opening and nonce are signed");
        check("Full audit identity: malformed public keys and signatures are refused",
            !Verify("<!DOCTYPE RSAKeyValue [<!ENTITY x SYSTEM=\"file:///not-used\">]><RSAKeyValue>&x;</RSAKeyValue>",
                "world-A", "room-A", "nonce-A", proof)
            && !Verify(key, "world-A", "room-A", "nonce-A", "invalid-base64"), "untrusted parser failures stay contained");
        string blocked = Path.Combine(directory, "blocked-directory"); File.WriteAllText(blocked, "file");
        bool refused = false;
        try { Public(blocked, "world-C"); } catch (Exception) { refused = true; }
        check("Full audit identity: credential persistence failure never creates a temporary recovery identity",
            refused, "an unsaved key cannot receive a colony and silently change after restart");
        string[] files = Directory.GetFiles(Path.Combine(directory, "identities"), "*.json");
        string saved = File.ReadAllText(files[0]); File.WriteAllText(files[0], "{broken");
        bool corruptionRefused = false;
        try
        {
            string world = Newtonsoft.Json.Linq.JObject.Parse(saved).Value<string>("World");
            try { Public(directory, world); } catch (Exception) { corruptionRefused = true; }
        }
        finally { File.WriteAllText(files[0], saved); }
        check("Full audit identity: a damaged private credential is refused instead of silently replacing a saved identity",
            corruptionRefused, "local recovery key must remain stable across a corrupt read");
    }

    private static NetPeer Join(string name, string legacy, string key, string remote)
    { return (NetPeer)typeof(NetPeerRegistry).GetMethod("JoinAuthenticated").Invoke(null, new object[] { name, legacy, key, remote }); }

    private static void Registry(string directory, Action<string, bool, string> check)
    {
        var old = NetPeerRegistry.Snapshot();
        try
        {
            string a = Public(directory, "world-A"), b = Public(directory, "world-B");
            NetPeerRegistry.Reset(); NetPeerRegistry.StartHost("host", "public-host");
            NetPeer victim = NetPeerRegistry.Join("victim", "leaked-key"); NetPeerRegistry.Leave(victim.Owner);
            NetPeer intruder = Join("intruder", "leaked-key", a, "");
            check("Full audit identity: leaked legacy key cannot recover an offline colony",
                intruder != null && intruder.Owner != victim.Owner && NetPeerRegistry.Of(victim.Owner).Key == "leaked-key",
                "new proof may create a new identity but cannot choose the old owner");
            NetPeerRegistry.Leave(intruder.Owner);
            NetPeer restored = Join("renamed", "different-public-key", a, "");
            check("Full audit identity: only matching saved public key restores a colony across reconnect",
                restored != null && restored.Owner == intruder.Owner, "reconnect keys on proof, not legacy display identity");
            NetPeerRegistry.Leave(restored.Owner);
            string migration = NetPeerRegistry.RestoreLegacyIdentity(victim.Owner, restored.Owner);
            check("Full audit identity: migration requires a currently connected recipient", migration != null, "offline candidates cannot receive another colony");
            restored.Active = true; migration = NetPeerRegistry.RestoreLegacyIdentity(victim.Owner, restored.Owner);
            NetPeer migrated = Join("victim restored", "leaked-key", a, "");
            check("Full audit identity: host-confirmed migration preserves the original owner",
                migration == null && migrated != null && migrated.Owner == victim.Owner
                    && TextPeer(migrated, "PublicKey") == a, "owner=" + (migrated == null ? "none" : migrated.Owner));
            NetPeerRegistry.Leave(migrated.Owner);
            var saved = Newtonsoft.Json.JsonConvert.DeserializeObject<List<NetPeer>>(
                Newtonsoft.Json.JsonConvert.SerializeObject(NetPeerRegistry.Snapshot()));
            NetPeerRegistry.RestoreHistory(saved, null);
            check("Full audit identity: authenticated ownership survives the production save-history roundtrip",
                Join("after load", "leaked-key", a, "").Owner == victim.Owner
                    && Join("other key", "leaked-key", b, "").Owner != victim.Owner, "public auth metadata must be persisted");
            NetPeer steamOld = NetPeerRegistry.Join("steam old", "76561198000000222"); NetPeerRegistry.Leave(steamOld.Owner);
            NetPeer steamMigrated = Join("steam verified", "76561198000000222", Public(directory, "world-S"), "76561198000000222");
            check("Full audit identity: actual Steam sender migrates its own legacy seat",
                steamMigrated != null && steamMigrated.Owner == steamOld.Owner, "TCP declarations never supply the verified remote argument");
            string migratedKey = TextPeer(steamMigrated, "PublicKey");
            NetPeer lostKey = Join("same Steam with a lost key", "76561198000000222", Public(directory, "world-T"), "76561198000000222");
            check("Full audit identity: a public Steam identity cannot silently overwrite an already proved recovery key",
                lostKey != null && lostKey.Owner != steamOld.Owner && TextPeer(steamMigrated, "PublicKey") == migratedKey,
                "existing key binding requires host-confirmed recovery");
            NetPeerRegistry.Leave(steamMigrated.Owner);
            string recovered = NetPeerRegistry.RestoreLegacyIdentity(steamMigrated.Owner, lostKey.Owner);
            check("Full audit identity: host-confirmed lost-key recovery also works for an authenticated saved colony",
                recovered == null && TextPeer(steamMigrated, "PublicKey") == Public(directory, "world-T")
                    && string.IsNullOrEmpty(TextPeer(lostKey, "PublicKey")), "recovery replaces one explicit offline binding");
            check("Full audit identity: host seat cannot be migrated to a remote key",
                NetPeerRegistry.RestoreLegacyIdentity("p0", steamMigrated.Owner) != null, "p0 remains native host authority");
            NetPeerRegistry.Reset(); NetPeerRegistry.StartHost("full host", "full-host-key");
            NetPeer proven = Join("known", "legacy", a, "");
            for (int i = 0; i < 6; i++) NetPeerRegistry.Join("other " + i, "other-key-" + i);
            check("Full audit identity: a proved player can replace its own stale connection in an eight-player room",
                NetPeerRegistry.ActiveCount == 8 && Join("known again", "legacy", a, "").Owner == proven.Owner
                    && Join("ninth player", "legacy", b, "") == null, "full admission excludes new identities, not proved reconnects");
        }
        finally { NetPeerRegistry.ApplyRoster(old); }
    }

    private static void Session(string directory, Action<string, bool, string> check)
    {
        FieldInfo authSeat = typeof(NetSession).GetField("AuthenticatedSeatFor");
        FieldInfo identityDirectory = typeof(NetSession).GetField("IdentityDirectory");
        check("Full audit identity: protocol 9 is required by the transport-capability handshake", NetSession.ProtoVersion == 9, "protocol=" + NetSession.ProtoVersion);
        foreach (string mode in new[] { "valid", "wrong-proof", "replay", "cancel", "timeout", "duplicate-hello" })
        {
            var hostLink = new ConnectionJourneyRegressionTests.Link();
            var guestLink = new ConnectionJourneyRegressionTests.Link(); int seated = 0;
            using (var host = new NetSession(NetRole.Host, "identity-test") { Diagnostic = true, WorldId = "world-A", RoomId = "room-A" })
            using (var guest = new NetSession(NetRole.Client, "identity-test") { Diagnostic = true, ClientKey = "leaked-key",
                ExpectedWorldId = "world-A", ExpectedRoomId = "room-A" })
            {
                authSeat.SetValue(host, (Func<string, string, string, string, string>)delegate(string name, string legacy, string key, string remote)
                    { seated++; return "p1"; });
                identityDirectory.SetValue(guest, directory);
                host.HostOn(hostLink, 42); guest.JoinOn(guestLink, 42); guest.Tick(0.01f);
                foreach (var message in guestLink.Sent) hostLink.Incoming.Enqueue(message); guestLink.Sent.Clear(); host.Tick(0.01f);
                check("Full audit identity: " + mode + " receives no world authority before proof",
                    seated == 0 && !host.Active && !hostLink.Sent.Exists(m => m.Type == NetMsg.Welcome), "seats=" + seated);
                foreach (var message in hostLink.Sent) guestLink.Incoming.Enqueue(message); hostLink.Sent.Clear(); guest.Tick(0.01f);
                var proof = guestLink.Sent.Find(m => m.Type == 27);
                if (mode != "cancel")
                {
                    bool produced = SignedHandshake.PumpIdentityProof(guest, guestLink);
                    proof = guestLink.Sent.Find(m => m.Type == 27);
                    if (!produced)
                    {
                        check("Full audit identity: " + mode + " credential proof completes within the bounded task interval",
                            false, "asynchronous proof was not produced");
                        continue;
                    }
                }
                if (mode == "cancel") { host.Dispose(); }
                else if (mode == "timeout") { host.Tick(61f); hostLink.Incoming.Enqueue(proof); }
                else if (mode == "duplicate-hello")
                {
                    hostLink.Incoming.Enqueue(new NetMessage(NetMsg.Hello, new NetWriter().I32(NetSession.ProtoVersion)
                        .Text("identity-test").Text("duplicate").Text("").Text("").Text("leaked-key").Build()));
                    hostLink.Incoming.Enqueue(proof);
                }
                else if (mode == "wrong-proof")
                {
                    var r = new NetReader(proof.Payload); string key = r.Text();
                    hostLink.Incoming.Enqueue(new NetMessage(27, new NetWriter().Text(key).Text("invalid").Build()));
                }
                else if (mode == "replay")
                {
                    host.Dispose(); hostLink = new ConnectionJourneyRegressionTests.Link(); host.HostOn(hostLink, 42);
                    hostLink.Incoming.Enqueue(new NetMessage(NetMsg.Hello, new NetWriter().I32(NetSession.ProtoVersion)
                        .Text("identity-test").Text("replay").Text("").Text("").Text("leaked-key").Build()));
                    host.Tick(0.01f); hostLink.Incoming.Enqueue(proof);
                }
                else hostLink.Incoming.Enqueue(proof);
                host.Tick(0.01f);
                check("Full audit identity: " + mode + " handshake grants only proved authority",
                    mode == "valid" ? host.Active && seated == 1 : !host.Active && seated == 0,
                    "phase=" + host.Phase + " seats=" + seated);
            }
        }
    }

    private static void GuestBoundaries(string directory, Action<string, bool, string> check)
    {
        foreach (string mode in new[] { "world", "room", "claim", "cancel" })
        {
            string local = Path.Combine(directory, "refused-" + mode);
            var link = new ConnectionJourneyRegressionTests.Link(); int loaded = 0;
            using (var guest = new NetSession(NetRole.Client, "guest-boundary")
            { Diagnostic = true, ClientKey = "expected-claim", ExpectedWorldId = "world-A", ExpectedRoomId = "room-A", IdentityDirectory = local })
            {
                guest.OnCityInfo = delegate { loaded++; }; guest.JoinOn(link, 42); guest.Tick(0.01f);
                var hello = new NetReader(link.Sent.Find(m => m.Type == NetMsg.Hello).Payload);
                hello.I32(); hello.Text(); hello.Text(); hello.Text();
                string steam = hello.Text(), client = hello.Text(); string claim = steam.Length == 0 ? client : steam;
                if (mode == "cancel") guest.Dispose();
                link.Incoming.Enqueue(new NetMessage(NetMsg.IdentityChallenge, new NetWriter().Text(mode == "world" ? "world-B" : "world-A")
                    .Text(mode == "room" ? "room-B" : "room-A").Text(NetIdentity.Nonce()).Text("")
                    .Text(mode == "claim" ? "tampered-claim" : claim).Build()));
                guest.Tick(0.01f);
                check("Full audit identity: guest " + mode + " rejects a changed or cancelled challenge before credentials or map loading",
                    !guest.Active && !Directory.Exists(local) && loaded == 0
                        && !link.Sent.Exists(m => m.Type == NetMsg.IdentityProof), "phase=" + guest.Phase + " loads=" + loaded);
            }
        }
    }

    private static void AsyncIdentityPump(string directory, Action<string, bool, string> check)
    {
        FieldInfo gateField = Identity.GetField("Gate", BindingFlags.NonPublic | BindingFlags.Static);
        object gate = gateField == null ? null : gateField.GetValue(null);
        if (gate == null)
        {
            check("Full audit identity: a slow credential store cannot block the handshake pump", false,
                "identity storage lock unavailable");
            return;
        }

        var releaseStore = new ManualResetEvent(false);
        var storeHeld = new ManualResetEvent(false);
        var tickStarted = new ManualResetEvent(false);
        var tickReturned = new ManualResetEvent(false);
        var storeThread = new Thread(delegate()
        {
            lock (gate)
            {
                storeHeld.Set();
                releaseStore.WaitOne();
            }
        }) { IsBackground = true };
        var link = new ConnectionJourneyRegressionTests.Link();
        string identityDirectory = Path.Combine(directory, "async-identity");
        using (var guest = new NetSession(NetRole.Client, "async-identity")
        {
            Diagnostic = true,
            ClientKey = "async-claim",
            IdentityDirectory = identityDirectory
        })
        {
            guest.JoinOn(link, 42);
            guest.Tick(0.01f);
            string claim = string.IsNullOrEmpty(SteamBridge.MySteamIdText)
                ? "async-claim" : SteamBridge.MySteamIdText;
            link.Incoming.Enqueue(new NetMessage(NetMsg.IdentityChallenge, new NetWriter()
                .Text("async-world").Text("async-room").Text(NetIdentity.Nonce()).Text("").Text(claim).Build()));

            storeThread.Start();
            bool lockAcquired = storeHeld.WaitOne(2000);
            Exception tickError = null;
            var pumpThread = new Thread(delegate()
            {
                tickStarted.Set();
                try { guest.Tick(0.01f); }
                catch (Exception error) { tickError = error; }
                finally { tickReturned.Set(); }
            }) { IsBackground = true };
            pumpThread.Start();
            tickStarted.WaitOne(2000);
            bool pumpStayedResponsive = lockAcquired && tickReturned.WaitOne(250);
            bool pendingProofStayedWithinItsOwnBudget = false;
            if (pumpStayedResponsive)
            {
                guest.Tick(NetSession.HandshakeTimeoutSec + 1f);
                pendingProofStayedWithinItsOwnBudget = guest.Phase == NetPhase.Handshaking;
            }
            releaseStore.Set();
            pumpThread.Join(5000);
            storeThread.Join(5000);

            var watch = Stopwatch.StartNew();
            while (!link.Sent.Exists(message => message.Type == NetMsg.IdentityProof)
                && guest.Phase != NetPhase.Dropped && watch.ElapsedMilliseconds < 10000)
            {
                guest.Tick(0.01f);
                Thread.Sleep(1);
            }
            bool proofSent = link.Sent.Exists(message => message.Type == NetMsg.IdentityProof);
            check("Full audit identity: a slow credential store cannot block the handshake pump",
                pumpStayedResponsive && tickError == null,
                "lockAcquired=" + lockAcquired + " pumpReturnedBeforeRelease=" + pumpStayedResponsive
                    + " error=" + (tickError == null ? "none" : tickError.GetType().Name));
            check("Full audit identity: an in-flight credential proof has a bounded budget separate from network setup",
                pendingProofStayedWithinItsOwnBudget && guest.Phase == NetPhase.Handshaking,
                "pendingWithinBudget=" + pendingProofStayedWithinItsOwnBudget + " phase=" + guest.Phase);
            check("Full audit identity: the asynchronous credential result returns through the session pump",
                proofSent && guest.Phase == NetPhase.Handshaking,
                "proofSent=" + proofSent + " phase=" + guest.Phase);
        }
        releaseStore.Set();
        storeThread.Join(2000);
        releaseStore.Dispose(); storeHeld.Dispose(); tickStarted.Dispose(); tickReturned.Dispose();
    }

    private static void TcpAdmission(string directory, Action<string, bool, string> check)
    {
        var old = NetPeerRegistry.Snapshot();
        try
        {
            NetPeerRegistry.Reset(); NetPeerRegistry.StartHost("full TCP host", "host");
            string world = "full-TCP-world", room = "full-TCP-opening";
            string key = Public(directory, world);
            NetPeer known = Join("known TCP guest", "legacy", key, "");
            for (int i = 0; i < 6; i++) NetPeerRegistry.Join("other " + i, "full-TCP-" + i);
            foreach (bool returning in new[] { true, false })
            {
                if (!NetServer.Start(0)) { check("Full audit identity: full-room TCP listener starts", false, NetServer.LastError); return; }
                string local = returning ? directory : Path.Combine(directory, "ninth");
                Public(local, world);
                using (var guest = new NetSession(NetRole.Client, "full-TCP") { Diagnostic = true, ClientKey = "legacy",
                    ExpectedWorldId = world, ExpectedRoomId = room, IdentityDirectory = local })
                using (var host = new NetSession(NetRole.Host, "full-TCP") { Diagnostic = true, WorldId = world, RoomId = room })
                {
                    int seats = 0; host.AuthenticatedSeatFor = delegate(string name, string hint, string proofKey, string remote)
                    { seats++; NetPeer peer = NetPeerRegistry.JoinAuthenticated(name, hint, proofKey, remote); return peer == null ? null : peer.Owner; };
                    guest.Join("127.0.0.1", NetServer.Port, 42);
                    TcpClient accepted = null; var watch = Stopwatch.StartNew();
                    while (watch.ElapsedMilliseconds < 3000 && accepted == null)
                    { guest.Tick(0.001f); accepted = NetServer.Take(); Thread.Sleep(1); }
                    if (accepted != null) host.HostOn(NetLink.Accepted(accepted), 42);
                    while (watch.ElapsedMilliseconds < 5000 && !guest.Active && guest.Phase != NetPhase.Dropped)
                    { host.Tick(0.001f); guest.Tick(0.001f); Thread.Sleep(1); }
                    check("Full audit identity: actual full-room TCP " + (returning ? "reconnect replaces its proved owner" : "new identity is refused after proof"),
                        accepted != null && seats == 1 && NetPeerRegistry.ActiveCount == 8
                            && (returning ? host.Active && guest.Active && guest.MyOwner == known.Owner
                                : !host.Active && !guest.Active && guest.Reason == "room full"),
                        "accepted=" + (accepted != null) + " seats=" + seats + " guest=" + guest.Phase + " reason=" + guest.Reason);
                }
                NetServer.Stop();
            }
        }
        finally { NetServer.Stop(); NetPeerRegistry.ApplyRoster(old); }
    }

    private static void MigrationSources(string directory, Action<string, bool, string> check)
    {
        var oldPeers = NetPeerRegistry.Snapshot();
        string keep = NetCoop.CurrentOwner, keepPurse = NetTreasury.CurrentOwner;
        string key = Public(directory, "migration-source-world");
        var colonies = (IDictionary)typeof(NetCoop).GetField("Colonies", Hidden).GetValue(null);
        var squads = (IDictionary)typeof(NetCoop).GetField("SquadOwner", Hidden).GetValue(null);
        var structures = (IDictionary)typeof(NetCoop).GetField("StructureOwners", Hidden).GetValue(null);
        var controlled = (IDictionary)typeof(NetCoop).GetField("Controlled", Hidden).GetValue(null);
        var people = (IDictionary)typeof(NetPopulation).GetField("People", Hidden).GetValue(null);
        var purses = (IDictionary)typeof(NetTreasury).GetField("Purses", Hidden).GetValue(null);
        var homes = (IList)typeof(NetBases).GetField("Bases", Hidden).GetValue(null);
        var convoys = (IList)typeof(NetTrade).GetField("Convoys", Hidden).GetValue(null);
        var claims = (IList)typeof(NetAdopt).GetField("PendingClaims", Hidden).GetValue(null);
        try
        {
            int index = 0;
            foreach (string asset in new[] { "none", "fallen-base", "squad", "person", "structure", "purse", "job", "ledger", "convoy", "adoption" })
            {
                string owner = "p" + (900000000 + index++), oldOwner = "p899999999";
                int handle = 900000000 + index; string nativeKey = "migration-source-" + asset;
                object baseRecord = null, convoyRecord = null, claimRecord = null;
                try
                {
                    NetPeerRegistry.ApplyRoster(new List<NetPeer> {
                        new NetPeer { Owner = oldOwner, Name = "old colony", Key = "legacy", Active = false },
                        new NetPeer { Owner = owner, Name = "recovering player", AuthVersion = 1, PublicKey = key, Active = true } });
                    string error = NetPeerRegistry.RestoreLegacyIdentity(oldOwner, owner);
                    if (asset == "fallen-base")
                    { var home = NetBases.Register(nativeKey, owner, 1, 2, new object()); home.Alive = false; baseRecord = home; }
                    if (asset == "squad") NetCoop.BindSquad(handle, owner);
                    if (asset == "person") people.Add(nativeKey, owner);
                    if (asset == "structure") NetCoop.RegisterControlledStructure(nativeKey, owner, 1, 2, new object());
                    if (asset == "job" || asset == "ledger")
                    {
                        NetCoop.Enter(owner); NetCoop.RegisterNativeJob("wall", "wall", 1, 2, 4);
                        if (asset == "ledger") { ((IList)NetCoop.Jobs).Clear(); NetCoop.LedgerOf(owner)["res_food_rations"] = 1; }
                    }
                    if (asset == "purse")
                    {
                        Type seatType = typeof(NetTreasury).GetNestedType("Seat", BindingFlags.NonPublic);
                        object purse = Activator.CreateInstance(seatType, true);
                        ((IDictionary)seatType.GetField("Ledger").GetValue(purse))["res_food_rations"] = 1f; purses.Add(owner, purse);
                    }
                    if (asset == "convoy")
                    {
                        var convoy = new NetTrade.Convoy { Owner = owner, State = 0 }; convoy.Cargo["res_food_rations"] = 1;
                        convoys.Add(convoy); convoyRecord = convoy;
                    }
                    if (asset == "adoption")
                    {
                        var claim = new NetAdopt.SaveData { Owner = owner, Key = nativeKey, DraftId = "draft" };
                        claims.Add(claim); claimRecord = claim;
                    }
                    List<string> list = NetPeerRegistry.UnlinkedColonies();
                    check("Full audit identity: migration source with " + asset + " is " + (asset == "none" ? "hidden without removing its history" : "retained for explicit recovery"),
                        error == null && list.Contains(oldOwner) && (asset == "none" ? !list.Contains(owner) : list.Contains(owner))
                            && NetPeerRegistry.Of(owner) != null, "sourceListed=" + list.Contains(owner) + " originalListed=" + list.Contains(oldOwner));
                }
                finally
                {
                    colonies.Remove(owner); squads.Remove(handle); structures.Remove(nativeKey); controlled.Remove(nativeKey);
                    people.Remove(nativeKey); purses.Remove(owner);
                    if (baseRecord != null) homes.Remove(baseRecord); if (convoyRecord != null) convoys.Remove(convoyRecord);
                    if (claimRecord != null) claims.Remove(claimRecord);
                }
            }
        }
        finally { NetPeerRegistry.ApplyRoster(oldPeers); NetCoop.Enter(keep); NetTreasury.Enter(keepPurse); }
    }

    private static void FieldBudgets(string directory, Action<string, bool, string> check)
    {
        var link = new ConnectionJourneyRegressionTests.Link(); string storedName = null;
        using (var host = new NetSession(NetRole.Host, "field-budgets") { Diagnostic = true })
        {
            host.AuthenticatedSeatFor = delegate(string name, string legacy, string key, string remote) { storedName = name; return "p1"; };
            SignedHandshake.AutoHostOn(host, link, 42, "oversized-name");
            link.Incoming.Enqueue(new NetMessage(NetMsg.Hello, new NetWriter().I32(NetSession.ProtoVersion)
                .Text("field-budgets").Text("name\r\n" + new string('N', 4096)).Text("").Text("").Text("name-owner").Build()));
            host.Tick(0.01f);
            check("Full audit identity: admitted display names have a finite single-line roster budget",
                host.Active && storedName != null && storedName.Length <= 64 && !storedName.Contains("\r") && !storedName.Contains("\n"),
                "storedLength=" + (storedName == null ? -1 : storedName.Length));
        }
        foreach (string malformed in new[] { "world", "nonce" })
        {
            var guestLink = new ConnectionJourneyRegressionTests.Link();
            string local = Path.Combine(directory, "malformed-field-" + malformed);
            using (var guest = new NetSession(NetRole.Client, "field-budgets") { Diagnostic = true, IdentityDirectory = local, ClientKey = "claim" })
            {
                guest.JoinOn(guestLink, 42); guest.Tick(0.01f);
                var hello = new NetReader(guestLink.Sent.Find(m => m.Type == NetMsg.Hello).Payload);
                hello.I32(); hello.Text(); hello.Text(); hello.Text(); string steam = hello.Text(), client = hello.Text();
                guestLink.Incoming.Enqueue(new NetMessage(NetMsg.IdentityChallenge, new NetWriter()
                    .Text(malformed == "world" ? new string('W', 257) : "valid-world").Text("room")
                    .Text(malformed == "nonce" ? new string('!', 44) : NetIdentity.Nonce()).Text("")
                    .Text(steam.Length > 0 ? steam : client).Build()));
                guest.Tick(0.01f);
                check("Full audit identity: malformed challenge " + malformed + " is rejected before local key I/O",
                    guest.Phase == NetPhase.Dropped && guest.Reason == "invalid identity challenge"
                        && !Directory.Exists(local), "phase=" + guest.Phase + " reason=" + guest.Reason);
            }
        }
    }
}
