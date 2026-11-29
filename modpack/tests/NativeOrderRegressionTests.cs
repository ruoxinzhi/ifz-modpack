using System;
using System.Collections.Generic;
using System.Reflection;
using IFZ.ModPack;

internal static class NativeOrderRegressionTests
{
    private sealed class Group { public int Handle; public Handler OrdersHandlers { get; } = new Handler(); }
    private sealed class Handler
    {
        public int Calls; public string Owner;
        public void GiveOrder(object order, bool clearOrders = true, bool overrideClearByShifting = true)
        { Calls++; Owner = NetCoop.CurrentOwner; }
    }
    private sealed class Building { public string GetId() { return "target-building"; } }
    private sealed class Keys { public bool IsShifPressed { get { return true; } } }
    private sealed class Controller
    {
        public readonly List<object> Selected = new List<object>();
        public IEnumerable<object> Squads { get { return Selected; } }
        public readonly Keys _gameKeysController = new Keys();
        public void MoveSelected(Building building, UnityEngine.Vector3 point) { }
        public void AttackBuildingSelected(Building building) { }
        public void AttackGroupSelected(Group group) { }
        public void FollowWithSelected(Group group) { }
    }
    private static readonly List<object> Intents = new List<object>();
    public static void Capture(object intent) { Intents.Add(intent); }
    private static int _applied;
    public static string Execute(object intent) { _applied++; return null; }

    public static void Run(Action<string, bool, string> check)
    {
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static;
        var selected = typeof(NetOrders).GetField("_selectedSquads", flags);
        object oldSelected = selected.GetValue(null);
        var oldGuest = NetOrders.GuestMode; var oldControl = NetOrders.CanControl;
        var oldHandle = NetOrders.HandleOf;
        var send = typeof(NetOrders).GetField("SendIntent");
        object oldSend = send == null ? null : send.GetValue(null);
        var prefix = typeof(NetOrders).GetMethod("IntentPrefix");
        string owner = NetCoop.CurrentOwner;
        try
        {
            var mine = new Group { Handle = 801 }; var theirs = new Group { Handle = 802 };
            var controller = new Controller();
            controller.Selected.Add(mine); controller.Selected.Add(theirs);
            NetOrders.GuestMode = () => true;
            NetOrders.CanControl = value => ReferenceEquals(value, mine);
            NetOrders.HandleOf = value => value is Group ? ((Group)value).Handle : 0;
            selected.SetValue(null, typeof(Controller).GetField("Selected"));
            if (send != null) send.SetValue(null, Delegate.CreateDelegate(send.FieldType,
                typeof(NativeOrderRegressionTests).GetMethod("Capture")));
            var building = new Building();
            string[] names = { "MoveSelected", "AttackBuildingSelected", "AttackGroupSelected", "FollowWithSelected" };
            byte[] kinds = { 1, 2, 3, 4 };
            for (int i = 0; i < names.Length; i++)
            {
                Intents.Clear();
                controller.Selected.Clear(); controller.Selected.Add(mine); controller.Selected.Add(theirs);
                object[] args = i == 0 ? new object[] { building, new UnityEngine.Vector3(11, 0, 22) }
                    : new object[] { i == 1 ? (object)building : theirs };
                if (prefix != null) prefix.Invoke(null, new object[] { controller,
                    typeof(Controller).GetMethod(names[i]), args });
                bool routed = Intents.Count == 1
                    && Convert.ToByte(GameBridge.Member(Intents[0], "Kind")) == kinds[i]
                    && Convert.ToInt32(GameBridge.Member(Intents[0], "Handle")) == 801
                    && Convert.ToBoolean(GameBridge.Member(Intents[0], "Queued"));
                check("原生操作：" + names[i] + "只转发本玩家意图并保留Shift队列", routed,
                    "不能只过滤选择列表而让操作停在客机");
            }
            MethodInfo encode = typeof(NetCmd).GetMethod("EncSquadIntent");
            FieldInfo execute = typeof(NetCmd.Env).GetField("SquadIntent");
            _applied = 0;
            if (Intents.Count > 0 && encode != null && execute != null)
            {
                NetCoop.BindSquad(801, "p1"); NetCoop.BindSquad(802, "p0");
                var env = new NetCmd.Env();
                execute.SetValue(env, Delegate.CreateDelegate(execute.FieldType,
                    typeof(NativeOrderRegressionTests).GetMethod("Execute")));
                NetCoop.Enter("p1");
                var message = (NetMessage)encode.Invoke(null, new object[] { Intents[0], (ushort)890 });
                var ok = NetCmd.Execute(message, env);
                NetCoop.Enter("p0");
                var refused = NetCmd.Execute(message, env);
                check("原生操作：意图到达权威执行且其他玩家不能借用小队",
                    Accepted(ok) && !Accepted(refused) && _applied == 1,
                    "房主侧必须再检查来源小队归属");
            }
            else check("原生操作：意图到达权威执行且其他玩家不能借用小队", false,
                "缺少意图编码或权威执行入口");
            var bases = NetBases.Export();
            try
            {
                NetOrders.GuestMode = () => false; NetOrders.HandleOf = NetHost.HandleOf;
                NetCoop.BindSquad(NetHost.HandleOf(mine), "p0");
                NetCoop.BindSquad(NetHost.HandleOf(theirs), "p1");
                NetBases.Register("return-home", "p0", 0, 0, building);
                controller.Selected.Clear(); controller.Selected.Add(mine); controller.Selected.Add(theirs);
                NetCoop.Enter("p1"); bool returned = false;
                NetOrders.ReturnAllPrefix(controller, ref returned);
                check("原生操作：房主全员回总部使用自己的上下文并恢复默认席位",
                    returned && mine.OrdersHandlers.Calls == 1 && mine.OrdersHandlers.Owner == "p0"
                        && theirs.OrdersHandlers.Calls == 0 && NetCoop.CurrentOwner == "p1",
                    "默认命令上下文p1不能让房主的全员撤回被拒绝");
            }
            finally { NetBases.Import(bases); }
        }
        finally
        {
            selected.SetValue(null, oldSelected); NetOrders.GuestMode = oldGuest;
            NetOrders.CanControl = oldControl; NetOrders.HandleOf = oldHandle;
            if (send != null) send.SetValue(null, oldSend); NetCoop.Enter(owner); Intents.Clear();
        }
    }

    private static bool Accepted(NetMessage message)
    { var r = new NetReader(message.Payload); r.U16(); return r.Bool(); }
}

namespace Gameplay.Units.Orders
{
    public sealed class MoveToBuildingOrder { public MoveToBuildingOrder(object building) { } }
}
