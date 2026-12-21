using System;
using System.Collections.Generic;
using System.Reflection;
using IFZ.ModPack;

internal static class FullAuditTradeNoticeRegressionTests
{
    private const BindingFlags Hidden = BindingFlags.Static | BindingFlags.NonPublic;
    private static void Set(string name, object value) { typeof(NetPatches).GetField(name, Hidden).SetValue(null, value); }
    private static object Call(string name, params object[] args) { return typeof(NetPatches).GetMethod(name, Hidden).Invoke(null, args); }

    internal static void Run(Action<string, bool, string> check)
    {
        Case(check, "failed exchange returns source cargo without telling the host recipient it received goods", f =>
        {
            f.Send("p0", "res_ammo", 10f); Balance("p0", "res_ammo", 1f);
            f.Target(); string refused = NetPatches.NoticeLine(); f.Home(); string returned = NetPatches.NoticeLine();
            return NetCoop.Holdings("p1", "res_wood") == 100f && NetCoop.Holdings("p0", "res_wood") == 0f
                && refused.Contains("返回") && !(returned.Contains("收到") && returned.Contains("一车货"));
        });
        Case(check, "failed exchange return feedback goes only to the sender after the earlier refusal", f =>
        {
            f.Send("p2", "res_ammo", 10f); Balance("p2", "res_ammo", 1f); f.Target();
            f.First.Sent.Clear(); f.Second.Sent.Clear(); f.Other.Sent.Clear(); f.Home();
            string sender = Notice(f.First), recipient = Notice(f.Second), other = Notice(f.Other);
            return sender.Contains("返回") && sender.Contains("入库") && recipient == "" && other == ""
                && NetCoop.Holdings("p2", "res_wood") == 0f;
        });
        Case(check, "one-way delivery gives both participants truthful private feedback", f =>
        {
            f.Send("p2", "", 0f); f.First.Sent.Clear(); f.Second.Sent.Clear(); f.Other.Sent.Clear(); f.Target();
            return NetCoop.Holdings("p2", "res_wood") == 20f && Notice(f.First).Contains("送达")
                && Notice(f.Second).Contains("收到") && Notice(f.Other) == "";
        });
        Case(check, "guest wire displays delivery notice and the existing trade event feed", f =>
        {
            f.Send("p2", "", 0f); f.Second.Sent.Clear(); f.Target();
            var frames = new List<NetMessage>(f.Second.Sent); NetEvents.Reset();
            using (var guest = new NetSession(NetRole.Client, ModPackInfo.Version))
            {
                Set("_hosting", false); Set("_mySeat", "p2"); Set("_session", guest); Call("Wire", guest);
                foreach (NetMessage message in frames)
                    if (message.Type == NetMsg.TradeState) guest.OnTradeState(message);
                    else if (message.Type == NetMsg.Event) guest.OnEvent(message);
                return NetPatches.NoticeLine().Contains("收到") && NetEvents.Count == 1
                    && NetEvents.Lines(5).Contains("车队到了 target");
            }
        });
        Case(check, "successful exchange reports target receipt at delivery and return only to the owner", f =>
        {
            f.Send("p2", "res_ammo", 10f); f.First.Sent.Clear(); f.Second.Sent.Clear(); f.Target();
            bool deal = Notice(f.First).Contains("付了回程货") && Notice(f.Second).Contains("收到");
            f.First.Sent.Clear(); f.Second.Sent.Clear(); f.Home();
            return deal && NetCoop.Holdings("p1", "res_ammo") == 10f && Notice(f.First).Contains("入库") && Notice(f.Second) == "";
        });
        Case(check, "trade status lists only this recipient's active convoy and identifies the recall target", f =>
        {
            f.Send("p2", "", 0f);
            string mine = Call("LocalTradeStatus", "p1") as string ?? "";
            string observer = Call("LocalTradeStatus", "p3") as string ?? "";
            return mine.Contains("在途 1") && mine.Contains("运往 target")
                && mine.Contains("木料 20") && mine.Contains("召回车队")
                && observer.Contains("你相关 0 支") && !observer.Contains("运往 target");
        });
        Case(check, "finished convoy history no longer counts as currently in transit", f =>
        {
            f.Send("p2", "", 0f); f.Target();
            string status = Call("LocalTradeStatus", "p1") as string ?? "";
            return NetTrade.Count == 1 && NetTrade.All[0].State == 1
                && status.Contains("当前没有在途车队") && status.Contains("送达 1");
        });
        check("Trade notice: native hook teardown clears trade callbacks and cached private state",
            NetTrade.OnEvent == null && NetTrade.Snapshot == null && NetTrade.OrderMove == null
                && NetTradeConsent.IsReady == null && NetTradeConsent.OnChanged == null
                && NetTradeProtocol.Snapshot("p2", false).Count == 0, "Apply/RemoveAll executed for every case");
    }

    private static void Case(Action<string, bool, string> check, string name, Func<Fixture, bool> test)
    {
        bool good = false; string detail = "";
        try { using (var f = new Fixture()) good = test(f); } catch (Exception e) { detail = e.ToString(); }
        check("Trade notice: " + name, good, detail);
    }
    private static void Balance(string owner, string id, float amount)
    { string keep = NetCoop.CurrentOwner; try { NetCoop.Enter(owner); NetTreasury.Set(id, amount); } finally { NetCoop.Enter(keep); } }
    private static string Notice(ConnectionJourneyRegressionTests.Link link)
    {
        string result = "";
        foreach (NetMessage message in link.Sent)
        {
            if (message.Type != NetMsg.TradeState) continue;
            var r = new NetReader(message.Payload); int count = r.U8();
            for (int i = 0; i < count; i++)
            { r.Text(); r.Text(); r.Text(); r.Text(); r.F32(); r.Text(); r.F32(); r.I32(); r.F32(); }
            string notice = r.Text(); if (notice.Length > 0) result = notice;
        }
        return result;
    }

    private sealed class Fixture : IDisposable
    {
        private readonly Dictionary<FieldInfo, object> _fields = new Dictionary<FieldInfo, object>();
        private readonly List<NetSession> _sessions = new List<NetSession>();
        internal readonly ConnectionJourneyRegressionTests.Link First = new ConnectionJourneyRegressionTests.Link();
        internal readonly ConnectionJourneyRegressionTests.Link Second = new ConnectionJourneyRegressionTests.Link();
        internal readonly ConnectionJourneyRegressionTests.Link Other = new ConnectionJourneyRegressionTests.Link();
        private readonly GroupState _carrier = new GroupState { Id = "trade-notice-carrier", Handle = 99101, Members = 4 };
        private float _now = 100f;
        internal Fixture()
        {
            foreach (FieldInfo field in typeof(NetPatches).GetFields(Hidden | BindingFlags.Public))
                if (!field.IsLiteral && !field.IsInitOnly) _fields[field] = field.GetValue(null);
            NetPatches.Apply(new ModPackConfig { Enabled = true });
            Set("_hosting", true); Set("_mySeat", "p0"); Set("_session", null);
            NetCoop.ResetSaveState(); NetRoom.Reset(); NetTrade.Reset();
            NetPeerRegistry.StartHost("host", "trade-notice-host");
            NetPeerRegistry.Join("sender", "trade-notice-sender"); NetPeerRegistry.Join("target", "trade-notice-target");
            NetPeerRegistry.Join("observer", "trade-notice-observer");
            Attach("p1", First); Attach("p2", Second); Attach("p3", Other);
            NetBases.Register("trade-notice-source", "p1", 0f, 0f, null);
            NetBases.Register("trade-notice-host", "p0", 500f, 0f, null);
            NetBases.Register("trade-notice-target", "p2", 500f, 0f, null);
            NetCoop.BindSquad(_carrier.Handle, "p1");
            NetTrade.Snapshot = () => new List<GroupState> { _carrier }; NetTrade.OrderMove = delegate { };
            Call("BindTradeConsent");
            Balance("p1", "res_wood", 100f); Balance("p1", "res_ammo", 0f);
            Balance("p0", "res_wood", 0f); Balance("p0", "res_ammo", 100f);
            Balance("p2", "res_wood", 0f); Balance("p2", "res_ammo", 100f);
        }
        private void Attach(string owner, ConnectionJourneyRegressionTests.Link link)
        {
            var session = new NetSession(NetRole.Host, ModPackInfo.Version);
            typeof(NetSession).GetField("_phase", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(session, NetPhase.Active);
            typeof(NetSession).GetField("_link", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(session, link);
            session.BeginBaseline(new[] { new NetMessage(NetMsg.BaselineReady, new byte[0]) });
            _sessions.Add(session); NetRoom.Add(owner, session);
        }
        internal void Send(string target, string resource, float amount)
        {
            string id; string error = NetTradeConsent.Request("p1", target, "res_wood", 20f, resource, amount, _carrier.Handle, out id);
            if (error == null) error = NetTradeConsent.Decide(target, id, NetTradeConsent.Decision.Accept);
            if (error != null) throw new InvalidOperationException(error);
        }
        internal void Target() { _carrier.X = 500f; NetTrade.Tick(_now++); NetTrade.Tick(_now++); }
        internal void Home() { _carrier.X = 0f; NetTrade.Tick(_now++); NetTrade.Tick(_now++); }
        public void Dispose()
        {
            Set("_session", null); NetPatches.RemoveAll();
            foreach (NetSession session in _sessions) session.Dispose();
            NetRoom.Reset(); NetCoop.ResetSaveState(); NetPeerRegistry.Reset(); NetTrade.Reset();
            foreach (var field in _fields) field.Key.SetValue(null, field.Value);
        }
    }
}
