using System;
using System.Collections.Generic;
using System.Reflection;
using IFZ.ModPack;

internal static class FullAuditTradeFlowRegressionTests
{
    private static readonly Type Protocol = typeof(NetCmd).Assembly.GetType("IFZ.ModPack.NetTradeProtocol");
    private static object Call(string method, params object[] args)
    { return Protocol.GetMethod(method, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static).Invoke(null, args); }
    private static NetMessage Frame(string id, string owner = "p1", string target = "p2", float lifetime = 40f, bool trailing = false)
    {
        var writer = new NetWriter().U8(1).Text(id).Text(owner).Text(target).Text("res_wood").F32(20f)
            .Text("res_ammo").F32(10f).I32(8101).F32(lifetime);
        writer.Text(""); if (trailing) writer.U8(1);
        return new NetMessage(33, writer.Build());
    }
    private static bool Reject(NetMessage message, string owner)
    { try { Call("Receive", message, owner); return false; } catch (TargetInvocationException error) { return error.InnerException is InvalidOperationException; } }
    internal static void Run(Action<string, bool, string> check)
    {
        if (Protocol == null) { check("Trade flow: host-owned offers have a private transport and client mirror", false, "protocol missing"); return; }
        float clock = UnityEngine.Time.unscaledTime;
        try
        {
            string id = Guid.NewGuid().ToString("N");
            UnityEngine.Time.unscaledTime = 1000f; Call("Reset");
            Call("Receive", Frame(id), "p2");
            var offers = (List<NetTradeConsent.OfferSnapshot>)Call("Snapshot", "p2", false);
            check("Trade flow: countdown uses recipient clock and exact agreed terms", offers.Count == 1
                && offers[0].Id == id && offers[0].ExpiresAt == 1040f && offers[0].GiveAmount == 20f
                && offers[0].WantAmount == 10f && offers[0].Escort == 8101, "count=" + offers.Count);
            offers[0].WantAmount = 500f;
            check("Trade flow: UI snapshots cannot alter the received terms",
                ((List<NetTradeConsent.OfferSnapshot>)Call("Snapshot", "p2", false))[0].WantAmount == 10f, "");
            check("Trade flow: another owner cannot read cached proposals",
                ((List<NetTradeConsent.OfferSnapshot>)Call("Snapshot", "p3", false)).Count == 0, "");
            foreach (NetMessage invalid in new[] { Frame(id, "p3", "p4"), Frame("not-an-id"), Frame(id, lifetime:float.NaN),
                Frame(id, lifetime:61f), Frame(id, trailing:true), new NetMessage(33, new byte[] { 33 }),
                new NetMessage(33, new byte[] { 1 }) })
                check("Trade flow: malformed or unrelated state is rejected atomically", Reject(invalid, "p2")
                    && ((List<NetTradeConsent.OfferSnapshot>)Call("Snapshot", "p2", false)).Count == 1, "bytes=" + invalid.Payload.Length);
            UnityEngine.Time.unscaledTime = 1040f;
            check("Trade flow: elapsed offers stop being actionable locally",
                ((List<NetTradeConsent.OfferSnapshot>)Call("Snapshot", "p2", false)).Count == 0, "");
            Call("Receive", Frame(id), "p2"); Call("Receive", new NetMessage(33, new NetWriter().U8(0).Text("").Build()), "p2");
            check("Trade flow: authoritative empty snapshot removes resolved offers",
                ((List<NetTradeConsent.OfferSnapshot>)Call("Snapshot", "p2", false)).Count == 0, "");
            Call("Receive", Frame(id), "p2"); Call("Reset");
            check("Trade flow: transport reset clears another room's proposals",
                ((List<NetTradeConsent.OfferSnapshot>)Call("Snapshot", "p2", false)).Count == 0, "");
        }
        finally { UnityEngine.Time.unscaledTime = clock; Call("Reset"); }
        SignedJourney(check);
    }

    private static readonly BindingFlags Hidden = BindingFlags.Static | BindingFlags.NonPublic;
    private static void Set(string name, object value) { typeof(NetPatches).GetField(name, Hidden).SetValue(null, value); }
    private static object Patch(string method, params object[] args) { return typeof(NetPatches).GetMethod(method, Hidden).Invoke(null, args); }
    private static NetSession Join(ConnectionJourneyRegressionTests.Link link, string name)
    {
        var session = new NetSession(NetRole.Host, ModPackInfo.Version) { Diagnostic = true };
        Patch("Wire", session); session.OnActivated = null; SignedHandshake.AutoHostOn(session, link, 42, name);
        link.Incoming.Enqueue(new NetMessage(NetMsg.Hello, new NetWriter().I32(NetSession.ProtoVersion).Text(ModPackInfo.Version)
            .Text(name).Text("").Text("").Text(name).Build()));
        session.Tick(.01f);
        if (!session.Active) throw new InvalidOperationException(session.Reason);
        NetRoom.Add(session.MyOwner, session); session.BeginBaseline(new[] { new NetMessage(NetMsg.BaselineReady, new byte[0]) });
        for (int i = 0; i < 10 && !session.WorldSynchronized; i++) session.Tick(.01f);
        link.Sent.Clear(); return session;
    }
    private static bool? Send(NetSession session, ConnectionJourneyRegressionTests.Link link, NetMessage command)
    {
        link.Sent.Clear(); link.Incoming.Enqueue(command); session.Tick(.01f);
        var reply = link.Sent.FindLast(m => m.Type == NetMsg.CmdResult);
        if (reply == null) return null; var reader = new NetReader(reply.Payload); reader.U16(); return reader.Bool();
    }
    private static void SignedJourney(Action<string, bool, string> check)
    {
        var ready = NetTradeConsent.IsReady; var changed = NetTradeConsent.OnChanged;
        var snapshot = NetTrade.Snapshot; var move = NetTrade.OrderMove; var events = NetTrade.OnEvent;
        NetSession receiver = null, observer = null, client = null;
        try
        {
            NetTradeConsent.OnChanged = null; NetTrade.Reset();
            using (var fixture = new FullAuditGuestAuthorityRegressionTests.Fixture())
            {
                fixture.Synchronize(); Set("_mySeat", "p0"); Patch("BindTradeConsent");
                var receiverLink = new ConnectionJourneyRegressionTests.Link(); receiver = Join(receiverLink, "trade-recipient");
                var observerLink = new ConnectionJourneyRegressionTests.Link(); observer = Join(observerLink, "trade-observer");
                string owner = fixture.Owner, target = receiver.MyOwner;
                NetBases.Register("trade-flow-source", owner, 0, 0, null); NetBases.Register("trade-flow-target", target, 500, 0, null);
                NetCoop.Enter(owner); NetTreasury.Set("res_wood", 100f);
                NetCoop.Enter(target); NetTreasury.Set("res_ammo", 100f); NetCoop.Exit();
                float senderAmmo = NetCoop.Holdings(owner, "res_ammo"), targetWood = NetCoop.Holdings(target, "res_wood");
                NetCoop.BindSquad(8101, owner);
                var group = new GroupState { Handle = 8101, Id = "trade-flow-carrier", Members = 4 };
                int moves = 0; NetTrade.Snapshot = () => new List<GroupState> { group };
                NetTrade.OrderMove = delegate { moves++; }; NetTrade.OnEvent = null;
                bool? proposal = fixture.Send(NetCmd.EncTrade(target, "res_wood", 20f, "res_ammo", 10f, 8101, 41));
                var offers = NetTradeConsent.SnapshotFor(target);
                check("Trade journey: signed sender proposes without dispatching or spending", proposal == true
                    && offers.Count == 1 && moves == 0 && NetTrade.Count == 0 && NetCoop.Holdings(owner, "res_wood") == 100f, "ack=" + proposal);
                if (offers.Count != 1) return;
                string id = offers[0].Id;
                NetMessage privateState = receiverLink.Sent.FindLast(m => m.Type == NetMsg.TradeState);
                check("Trade journey: real host callback sends recipient its private proposal", privateState != null, "");
                var bystanderState = observerLink.Sent.FindLast(m => m.Type == NetMsg.TradeState);
                bool privateOnly = bystanderState != null && new NetReader(bystanderState.Payload).U8() == 0;
                check("Trade journey: unrelated online player receives no proposal terms", privateOnly, "");
                client = new NetSession(NetRole.Client, ModPackInfo.Version) { Diagnostic = true }; Patch("Wire", client);
                Set("_hosting", false); Set("_session", client); Set("_mySeat", target);
                typeof(NetSession).GetMethod("Dispatch", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(client, new object[] { privateState });
                check("Trade journey: actual client dispatcher makes the proposal available to UI",
                    NetTradeProtocol.Snapshot(target, false).Count == 1 && NetTradeProtocol.Snapshot(target, false)[0].Id == id, "");
                Set("_hosting", true); Set("_mySeat", "p0"); Set("_session", fixture.Session);
                bool? forged = Send(observer, observerLink, NetCmd.EncTradeDecision(id, NetTradeConsent.Decision.Accept, 42));
                check("Trade journey: another admitted player cannot accept the recipient's offer", forged == false
                    && NetTradeConsent.PendingCount == 1 && moves == 0, "ack=" + forged);
                bool? accepted = Send(receiver, receiverLink, NetCmd.EncTradeDecision(id, NetTradeConsent.Decision.Accept, 43));
                check("Trade journey: recipient acceptance dispatches and deducts sender cargo once", accepted == true
                    && NetTradeConsent.PendingCount == 0 && NetTrade.Count == 1 && moves == 1
                    && NetCoop.Holdings(owner, "res_wood") == 80f && NetCoop.Holdings(target, "res_ammo") == 100f, "ack=" + accepted);
                check("Trade journey: repeated signed acceptance cannot dispatch twice",
                    Send(receiver, receiverLink, NetCmd.EncTradeDecision(id, NetTradeConsent.Decision.Accept, 44)) == false
                    && moves == 1 && NetTrade.Count == 1, "");
                group.X = 500; NetTrade.Tick(10f); NetTrade.Tick(11f); group.X = 0; NetTrade.Tick(12f);
                check("Trade journey: agreed return cargo reaches original sender", NetCoop.Holdings(owner, "res_ammo") == senderAmmo + 10f
                    && NetCoop.Holdings(target, "res_ammo") == 90f && NetCoop.Holdings(target, "res_wood") == targetWood + 20f,
                    "senderAmmo=" + NetCoop.Holdings(owner, "res_ammo") + " targetAmmo=" + NetCoop.Holdings(target, "res_ammo")
                    + " targetWood=" + NetCoop.Holdings(target, "res_wood") + " leg=" + NetTrade.All[0].Leg
                    + " state=" + NetTrade.All[0].State + " valid=" + NetTrade.All[0].ConsentValid);
                NetPeerRegistry.Leave(target);
                check("Trade journey: offline recipient cannot be sent a new proposal", fixture.Send(NetCmd.EncTrade(target, "res_wood", 20f, "", 0f, 8101, 45)) == false
                    && NetTradeConsent.PendingCount == 0 && NetCoop.Holdings(owner, "res_wood") == 80f, "");
            }
        }
        finally
        {
            if (receiver != null) receiver.Dispose(); if (observer != null) observer.Dispose(); if (client != null) client.Dispose();
            NetTradeConsent.OnChanged = null; NetTrade.Reset(); NetTradeProtocol.Reset();
            NetTradeConsent.IsReady = ready; NetTradeConsent.OnChanged = changed;
            NetTrade.Snapshot = snapshot; NetTrade.OrderMove = move; NetTrade.OnEvent = events;
        }
    }
}
