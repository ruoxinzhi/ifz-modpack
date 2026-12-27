using System;
using System.Collections.Generic;
using System.Reflection;
using IFZ.ModPack;

internal static class SquadNameSyncRegressionTests
{
    private const BindingFlags Static = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private sealed class Squad
    {
        public string Fraction { get { return "Player"; } }
        public string GroupName { get; private set; } = "原名";
        public void SetGroupName(string name) { GroupName = name; }
    }

    internal static void Run(Action<string, bool, string> check)
    {
        var peers = NetPeerRegistry.Snapshot();
        var guest = NetOrders.GuestMode; var active = NetOrders.Active;
        var canSend = NetOrders.CanSend; var canControl = NetOrders.CanControl;
        var handleOf = NetOrders.HandleOf;
        var previousSay = NetOrders.Say;
        string previousOwner = NetCoop.CurrentOwner;
        FieldInfo send = typeof(NetOrders).GetField("SendRename", Static);
        object oldSend = send?.GetValue(null);
        try
        {
            NetPeerRegistry.Reset(); NetCoop.Reset();
            NetPeerRegistry.Join("房主", "name-host"); NetPeerRegistry.Join("客人", "name-guest");
            var squad = new Squad(); int handle = NetHost.HandleOf(squad);
            NetCoop.NoteSquadOwner(handle, "p1");
            NetCoop.Enter("p1");
            NetMessage request = NetCmd.EncSquadRename(handle, "河岸巡逻队乙", 31);
            var env = new NetCmd.Env { ResolveGroup = h => h == handle ? squad : null };
            var answer = new NetReader(NetCmd.Execute(request, env).Payload); answer.U16();
            check("Squad names: the owning guest can rename its squad through the authoritative command",
                answer.Bool() && squad.GroupName == "河岸巡逻队乙", squad.GroupName);
            NetCoop.Enter("p0");
            request = NetCmd.EncSquadRename(handle, "越权改名", 32);
            answer = new NetReader(NetCmd.Execute(request, env).Payload); answer.U16();
            check("Squad names: another player's rename is rejected before changing the native squad",
                !answer.Bool() && squad.GroupName != "越权改名", squad.GroupName);
            NetCoop.Enter("p1");
            request = NetCmd.EncSquadRename(handle, new string('长', 257), 33);
            answer = new NetReader(NetCmd.Execute(request, env).Payload); answer.U16();
            check("Squad names: an oversized native name is refused",
                !answer.Bool() && squad.GroupName.Length < 257, squad.GroupName);

            FieldInfo name = typeof(GroupState).GetField("Name");
            var state = new GroupState { Id = "name-squad", Draft = "squad", Members = 0, Handle = handle, Owner = "p1" };
            name?.SetValue(state, "河岸巡逻队乙");
            List<GroupState> decoded = NetCmd.DecGroups(NetCmd.EncGroups(new List<GroupState> { state }).Payload);
            check("Squad names: the complete custom name survives a group message round trip",
                name != null && (string)name.GetValue(decoded[0]) == "河岸巡逻队乙", "optional group name extension");
            var old = new GroupState { Id = state.Id, Draft = state.Draft, Handle = handle, Owner = "p1" };
            name?.SetValue(old, "河岸巡逻队甲");
            check("Squad names: a rename is sent immediately even when a squad is stationary",
                NetGroups.ShouldSend(state, old), "only the custom name changed");
            var legacy = new NetWriter().U16(1).Text(state.Id).Text(state.Draft).I32(0).I32(0)
                .U16(0).I32(handle).Var(NetPeerRegistry.SlotOf("p1")).U16(0).Build();
            decoded = NetCmd.DecGroups(legacy);
            check("Squad names: a protocol-7 legacy group message remains readable without clearing a local name",
                decoded.Count == 1 && (name == null || name.GetValue(decoded[0]) == null), "absent extension means no rename");

            int forwarded = 0;
            Action<int, string> forward = (h, n) => { if (h == handle && n == "客人改名") forwarded++; };
            send?.SetValue(null, forward);
            NetOrders.Active = () => true; NetOrders.GuestMode = () => true;
            NetOrders.CanSend = () => true; NetOrders.CanControl = _ => true; NetOrders.HandleOf = _ => handle;
            MethodInfo prefix = typeof(NetOrders).GetMethod("RenamePrefix", Static);
            bool runLocal = prefix == null || (bool)prefix.Invoke(null, new object[] { squad, "客人改名" });
            check("Squad names: the guest's native edit forwards one intent and waits for host state",
                !runLocal && forwarded == 1 && squad.GroupName != "客人改名", "forwarded=" + forwarded);

            int alerts = 0, attempts = 0;
            NetOrders.Say = _ => alerts++;
            NetOrders.CanControl = _ => false;
            NetOrders.SendRename = (_, __) => attempts++;
            var spawning = new Squad();
            spawning.SetGroupName(null);
            string generated = "小队 1";
            if (NetOrders.RenamePrefix(spawning, ref generated)) spawning.SetGroupName(generated);
            check("Squad names: native creation can name an unregistered group without sending edits or ownership alerts",
                spawning.GroupName == "小队 1" && alerts == 0 && attempts == 0,
                "name=" + spawning.GroupName + " alerts=" + alerts);
            alerts = 0;
            string existing = squad.GroupName;
            for (int i = 0; i < 22; i++) NetOrders.RenamePrefix(squad, ref existing);
            check("Squad names: an unchanged name never produces repeated ownership notices or orders",
                alerts == 0 && attempts == 0, "alerts=" + alerts + " requests=" + attempts);
            alerts = 0;
            string different = "更改其他玩家的名字";
            bool denied = !NetOrders.RenamePrefix(squad, ref different);
            squad.SetGroupName(null);
            bool unnamedDenied = !NetOrders.RenamePrefix(squad, ref different);
            check("Squad names: even a temporarily unnamed registered foreign squad still rejects edits",
                denied && unnamedDenied && alerts == 2 && attempts == 0,
                "alerts=" + alerts + " requests=" + attempts);
        }
        finally
        {
            NetOrders.GuestMode = guest; NetOrders.Active = active; NetOrders.CanSend = canSend;
            NetOrders.CanControl = canControl; NetOrders.HandleOf = handleOf;
            NetOrders.Say = previousSay;
            send?.SetValue(null, oldSend);
            NetCoop.Reset(); NetCoop.Enter(previousOwner); NetPeerRegistry.ApplyRoster(peers);
        }
    }
}
