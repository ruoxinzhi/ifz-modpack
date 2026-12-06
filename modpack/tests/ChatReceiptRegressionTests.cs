using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using IFZ.ModPack;

internal static class ChatReceiptRegressionTests
{
    private const BindingFlags Hidden = BindingFlags.Static | BindingFlags.NonPublic;
    private static void Set(string name, object value)
    { typeof(NetPatches).GetField(name, Hidden).SetValue(null, value); }
    private static void Wire(NetSession session)
    { typeof(NetPatches).GetMethod("Wire", Hidden).Invoke(null, new object[] { session }); }
    private static void Dispatch(NetSession session, NetMessage message)
    { typeof(NetSession).GetMethod("Dispatch", BindingFlags.Instance | BindingFlags.NonPublic)
        .Invoke(session, new object[] { message }); }

    public static void Run(Action<string, bool, string> check)
    {
        var fields = typeof(NetPatches).GetFields(Hidden | BindingFlags.Public)
            .Where(f => !f.IsLiteral && !f.IsInitOnly).ToDictionary(f => f, f => f.GetValue(null));
        var peers = NetPeerRegistry.Snapshot();
        var connections = NetRoom.Snapshot;
        try
        {
            NetRoom.Reset(); NetPeerRegistry.Reset(); NetChat.Reset();
            NetPeerRegistry.StartHost("host", "chat-receipt-host");
            NetPeer first = NetPeerRegistry.Join("same name", "chat-receipt-first");
            NetPeer second = NetPeerRegistry.Join("same name", "chat-receipt-second");
            Set("_s", new MultiplayerSection { PlayerName = "host" });
            Set("_hosting", true);
            SignedHandshake.PrepareNativeWorld();
            var firstLink = new ConnectionJourneyRegressionTests.Link();
            var secondLink = new ConnectionJourneyRegressionTests.Link();
            using (var host = new NetSession(NetRole.Host, ModPackInfo.Version) { Diagnostic = true })
            using (var other = new NetSession(NetRole.Host, ModPackInfo.Version) { Diagnostic = true })
            {
                Wire(host); host.OnActivated = null; host.SeatFor = (name, identity) => first.Owner;
                host.AuthenticatedSeatFor = delegate { return first.Owner; };
                SignedHandshake.AutoHostOn(host, firstLink, 42);
                firstLink.Incoming.Enqueue(new NetMessage(NetMsg.Hello, new NetWriter()
                    .I32(NetSession.ProtoVersion).Text(ModPackInfo.Version).Text(first.Name)
                    .Text("").Text("").Text("chat-receipt-first").Build()));
                host.Tick(0.01f);
                other.HostOn(secondLink, 42);
                NetRoom.Add(first.Owner, host); NetRoom.Add(second.Owner, other);
                firstLink.Sent.Clear();
                Dispatch(host, new NetMessage(NetMsg.Chat, new NetWriter().Text("hello").I32(71).Build()));
                NetMessage accepted = firstLink.Sent.SingleOrDefault(m => m.Type == NetMsg.ChatReceipt);
                NetReader receipt = accepted == null ? null : new NetReader(accepted.Payload);
                check("Chat receipt: host broadcasts the message but acknowledges only its sending connection",
                    receipt != null && receipt.I32() == 71 && receipt.Bool() && !receipt.HasMore()
                        && firstLink.Sent.Count(m => m.Type == NetMsg.Chat) == 1
                        && secondLink.Sent.Count(m => m.Type == NetMsg.Chat) == 1
                        && !secondLink.Sent.Any(m => m.Type == NetMsg.ChatReceipt) && NetChat.History.Count == 1,
                    "the recipient identity comes from the admitted socket, not the display name");

                firstLink.Sent.Clear(); secondLink.Sent.Clear();
                Dispatch(host, new NetMessage(NetMsg.Chat, new NetWriter().Text("too soon").I32(72).Build()));
                NetMessage rejected = firstLink.Sent.SingleOrDefault(m => m.Type == NetMsg.ChatReceipt);
                receipt = rejected == null ? null : new NetReader(rejected.Payload);
                check("Chat receipt: rejection identifies the rejected submission without entering room history",
                    receipt != null && receipt.I32() == 72 && !receipt.Bool() && receipt.Text().Length > 0
                        && !receipt.HasMore() && secondLink.Sent.Count == 0 && NetChat.History.Count == 1,
                    "rate limiting must preserve the local draft and keep refusal text private");

                firstLink.Sent.Clear(); NetChat.Reset();
                Dispatch(host, new NetMessage(NetMsg.Chat, new NetWriter().Text("legacy message").Build()));
                check("Chat receipt: admitted guests can chat without requesting a submission receipt",
                    firstLink.Sent.Count(m => m.Type == NetMsg.Chat) == 1
                        && !firstLink.Sent.Any(m => m.Type == NetMsg.ChatReceipt) && NetChat.History.Count == 1,
                    "an absent submission tail stays supported");
                int forged = 0; host.OnChatReceipt += (id, ok, why) => forged++;
                Dispatch(host, new NetMessage(NetMsg.ChatReceipt, new NetWriter().I32(71).Bool(true).Build()));
                check("Chat receipt: a guest cannot inject a host acknowledgment", forged == 0,
                    "the session direction gate rejects receipts from clients");
            }

            var guestLink = new ConnectionJourneyRegressionTests.Link();
            using (var guest = new NetSession(NetRole.Client, ModPackInfo.Version) { Diagnostic = true })
            using (var stale = new NetSession(NetRole.Client, ModPackInfo.Version) { Diagnostic = true })
            {
                guest.JoinOn(guestLink, 42);
                guest.SendChat("compatible", 88);
                var payload = new NetReader(guestLink.Sent.Single().Payload);
                check("Chat receipt: submitted text retains its optional receipt tail",
                    payload.Text() == "compatible" && payload.I32() == 88 && !payload.HasMore(),
                    "the text and its submission id retain their distinct wire fields");
                Set("_hosting", false); Set("_session", guest); Wire(guest); Wire(stale);
                int seen = 0; guest.OnChatReceipt += (id, ok, why) => { if (id == 88 && ok) seen++; };
                Dispatch(guest, new NetMessage(NetMsg.ChatReceipt, new NetWriter().I32(88).Bool(true).Build()));
                check("Chat receipt: the guest parses the accepted submission once", seen == 1,
                    "a valid receipt reaches the current connection callback");
                int count = NetChat.History.Count;
                Dispatch(stale, new NetMessage(NetMsg.Chat, new NetWriter().Text("stale room message").Build()));
                check("Chat receipt: a previous room connection cannot append chat to the current room",
                    NetChat.History.Count == count, "stale callbacks are rejected by connection identity");
            }
        }
        finally
        {
            NetRoom.Reset(); foreach (var entry in connections) NetRoom.Add(entry.Owner, entry.Session);
            NetChat.Reset(); NetPeerRegistry.Reset(); NetPeerRegistry.ApplyRoster(peers);
            foreach (var pair in fields) pair.Key.SetValue(null, pair.Value);
        }
    }
}
