using System;
using System.Collections.Generic;
using System.Reflection;
using IFZ.ModPack;
using UnityEngine;

internal static class FunctionalMovementAuditRegressionTests
{
    private const BindingFlags Hidden = BindingFlags.Static | BindingFlags.NonPublic;
    internal sealed class Handler
    {
        private readonly Group _group;
        public readonly Keys _gameKeysController = new Keys();
        public Handler(Group group) { _group = group; }
        public readonly List<object> Orders = new List<object>();
        public bool CheckLoop, ShiftOverride;
        public void GiveOrder(object order, bool clearOrders = true, bool overrideClearByShifting = false,
                              bool checkLoop = false, bool clearRelatedData = true)
        {
            if (clearOrders) Orders.Clear();
            Orders.Add(order); CheckLoop = checkLoop; ShiftOverride = overrideClearByShifting;
        }
    }
    internal sealed class Group
    {
        public Handler OrdersHandlers { get; }
        public Group() { OrdersHandlers = new Handler(this); }
        public int DirectMoves;
        public void MoveTo(Vector3 target) { DirectMoves++; }
    }
    internal sealed class Keys { public bool IsShifPressed { get; set; } }
    private sealed class Controller { public readonly List<object> Selected = new List<object>(); }

    public static void Run(Action<string, bool, string> check)
    {
        var saved = new Dictionary<FieldInfo, object>();
        foreach (Type type in new[] { typeof(NetWorld), typeof(NetOrders) })
            foreach (var field in type.GetFields(Hidden | BindingFlags.Public))
                if (!field.IsLiteral && !field.IsInitOnly) saved[field] = field.GetValue(null);
        string keep = NetCoop.CurrentOwner;
        try
        {
            NetCoop.ResetSaveState();
            typeof(NetWorld).GetField("_bound", Hidden).SetValue(null, true);
            var direct = typeof(NetWorld).GetField("_moveTo", Hidden);
            if (direct != null) direct.SetValue(null, typeof(Group).GetMethod("MoveTo"));
            var group = new Group(); object previousAttack = new object();
            group.OrdersHandlers.Orders.Add(previousAttack);
            NetWorld.MoveGroup(group, 25f, 40f);
            var move = group.OrdersHandlers.Orders[0] as Gameplay.Units.Orders.MoveOrder;
            check("Movement audit: ground move replaces an ongoing native attack or follow order",
                group.DirectMoves == 0 && group.OrdersHandlers.Orders.Count == 1
                    && move != null && move.Target.x == 25f && move.Target.z == 40f,
                "direct=" + group.DirectMoves + " native=" + (move != null));

            int handle = NetHost.HandleOf(group); NetCoop.NoteSquadOwner(handle, "p1"); NetCoop.Enter("p1");
            var env = new NetCmd.Env { ResolveGroup = h => h == handle ? group : null,
                OrderMoveGroup = (g, x, z) => NetWorld.MoveGroup(g, x, z) };
            var extended = typeof(NetCmd.Env).GetField("GroundMove");
            if (extended != null)
                extended.SetValue(env, Delegate.CreateDelegate(extended.FieldType,
                    typeof(FunctionalMovementAuditRegressionTests).GetMethod("ExecuteGround", BindingFlags.NonPublic | BindingFlags.Static)));
            var command = new NetMessage(NetMsg.Command, new NetWriter().U16(640).U8(NetCmd.SquadMove)
                .I32(handle).I32(NetFixed.FromMeters(26f)).I32(NetFixed.FromMeters(42f))
                .Bool(true).Bool(true).F32(8f).I32(NetFixed.FromMeters(30f))
                .F32(9f).I32(NetFixed.FromMeters(45f)).Build());
            var result = new NetReader(NetCmd.Execute(command, env).Payload); result.U16(); bool ok = result.Bool();
            move = group.OrdersHandlers.Orders[group.OrdersHandlers.Orders.Count - 1] as Gameplay.Units.Orders.MoveOrder;
            check("Movement audit: Shift movement queues the native order and preserves altitude, Alt and click position",
                ok && group.OrdersHandlers.Orders.Count == 2 && move != null
                    && move.Target.y == 8f && move.DonUseMovePenalty && move.MouseTarget.x == 30f
                    && move.MouseTarget.y == 9f && move.MouseTarget.z == 45f
                    && group.OrdersHandlers.CheckLoop && !group.OrdersHandlers.ShiftOverride,
                "accepted=" + ok + " orders=" + group.OrdersHandlers.Orders.Count);

            int before = group.OrdersHandlers.Orders.Count;
            var bad = new NetMessage(NetMsg.Command, new NetWriter().U16(641).U8(NetCmd.SquadMove)
                .I32(handle).I32(0).I32(0).Bool(false).Bool(false).F32(float.NaN)
                .I32(0).F32(0f).I32(0).Build());
            result = new NetReader(NetCmd.Execute(bad, env).Payload); result.U16();
            check("Movement audit: malformed extended destinations are rejected before changing native orders",
                !result.Bool() && group.OrdersHandlers.Orders.Count == before, "orders=" + group.OrdersHandlers.Orders.Count);
            NetCoop.Enter("p2");
            result = new NetReader(NetCmd.Execute(command, env).Payload); result.U16();
            check("Movement audit: queued movement never bypasses the squad owner check",
                !result.Bool() && group.OrdersHandlers.Orders.Count == before, "owner checked before dispatch");
            NetCoop.Enter("p1");
            result = new NetReader(NetCmd.Execute(NetCmd.EncSquadMove(handle, 4f, 7f, 642), env).Payload); result.U16();
            move = group.OrdersHandlers.Orders[0] as Gameplay.Units.Orders.MoveOrder;
            check("Movement audit: legacy destinations remain valid native replacement orders",
                result.Bool() && group.OrdersHandlers.Orders.Count == 1 && move != null && move.Target.x == 4f,
                "legacy wire remains supported");
            NativeGroundForwarding(group, handle, check);
        }
        finally
        {
            foreach (var entry in saved) entry.Key.SetValue(null, entry.Value);
            NetCoop.ResetSaveState(); NetCoop.Enter(keep);
        }
    }

    private static void NativeGroundForwarding(Group group, int handle, Action<string, bool, string> check)
    {
        var controller = new Controller(); controller.Selected.Add(group);
        typeof(NetOrders).GetField("_selectedSquads", Hidden).SetValue(null, typeof(Controller).GetField("Selected"));
        typeof(NetOrders).GetField("_orderGroup", Hidden).SetValue(null,
            typeof(Handler).GetField("_group", BindingFlags.NonPublic | BindingFlags.Instance));
        NetOrders.Active = () => true; NetOrders.GuestMode = () => true;
        NetOrders.CanSend = () => true; NetOrders.CanControl = g => ReferenceEquals(g, group);
        NetOrders.HandleOf = g => ReferenceEquals(g, group) ? handle : 0;
        int sent = 0; NetOrders.GroundMove forwarded = null;
        NetOrders.SendGround = m => { sent++; forwarded = m; return true; };
        var native = new Gameplay.Units.Orders.MoveOrder(new Vector3(51f, 6f, 72f), true,
            new Vector3(50f, 7f, 70f));
        group.OrdersHandlers._gameKeysController.IsShifPressed = true;
        bool state = false; int before = group.OrdersHandlers.Orders.Count;
        bool allowed = NetOrders.MoveInputPrefix(controller, new Vector3(50f, 7f, 70f), ref state);
        if (allowed && NetOrders.GroundOrderPrefix(group.OrdersHandlers, native, true, true, true))
            group.OrdersHandlers.GiveOrder(native, false, false, true);
        NetOrders.MoveInputFinalizer(null, state);
        check("Movement audit: native input forwards the validated formation point and executes prediction once",
            sent == 1 && forwarded.Handle == handle && forwarded.X == 51f && forwarded.Y == 6f
                && forwarded.Z == 72f && forwarded.MouseX == 50f && forwarded.MouseY == 7f
                && forwarded.Queued && forwarded.Offroad && forwarded.CheckLoop
                && group.OrdersHandlers.Orders.Count == before + 1,
            "sent=" + sent + " local orders=" + group.OrdersHandlers.Orders.Count);
        NetOrders.GroundOrderPrefix(group.OrdersHandlers, native, true, true, true);
        check("Movement audit: native simulation outside a player ground click cannot echo a network move",
            sent == 1, "sent=" + sent);
        state = false; NetOrders.MoveInputPrefix(controller, new Vector3(), ref state);
        NetOrders.SendGround = m => false;
        bool rejected = !NetOrders.GroundOrderPrefix(group.OrdersHandlers, native, true, true, true);
        var error = new InvalidOperationException("native input interrupted");
        bool preserved = ReferenceEquals(NetOrders.MoveInputFinalizer(error, state), error);
        check("Movement audit: a failed send blocks shadow orders and exceptional input clears forwarding scope",
            rejected && preserved && (int)typeof(NetOrders).GetField("_groundInputDepth", Hidden).GetValue(null) == 0,
            "failure leaves no live forwarding scope");
    }

    private static string ExecuteGround(object group, object move)
    {
        var method = typeof(NetWorld).GetMethod("MoveGround");
        return method == null ? "native ground order bridge missing" : (string)method.Invoke(null, new[] { group, move });
    }
}

namespace Gameplay.Units.Orders
{
    public sealed class MoveOrder
    {
        public readonly Vector3 Target;
        public readonly bool DonUseMovePenalty;
        public readonly Vector3 MouseTarget;
        public MoveOrder(Vector3 target, bool donUsePenalty = true, Vector3? mouseTarget = null)
        { Target = target; DonUseMovePenalty = donUsePenalty; MouseTarget = mouseTarget ?? target; }
    }
}
