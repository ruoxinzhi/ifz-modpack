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
        public Handler OrdersQueue => this;
        public object CurrentOrder;
        public object FirstOrder => Orders.Count == 0 ? null : Orders[0];
        public object LastOrder => Orders.Count == 0 ? null : Orders[Orders.Count - 1];
        public void StartNext() { CurrentOrder = Orders[0]; Orders.RemoveAt(0); }
        public int Removed, DoubleDisposals;
        public void RemoveFromQueue(object order)
        {
            if (ReferenceEquals(order, CurrentOrder)) CurrentOrder = null;
            else if (!Orders.Remove(order)) { DoubleDisposals++; return; }
            Removed++;
        }
        public bool CheckLoop, ShiftOverride, Blocked;
        public void GiveOrder(object order, bool clearOrders = true, bool overrideClearByShifting = false,
                              bool checkLoop = false, bool clearRelatedData = true)
        {
            if (Blocked) return;
            if (clearOrders) { CurrentOrder = null; Orders.Clear(); }
            Orders.Add(order); CheckLoop = checkLoop; ShiftOverride = overrideClearByShifting;
        }
    }
    internal sealed class Group
    {
        public Handler OrdersHandlers { get; }
        public Group() { OrdersHandlers = new Handler(this); }
        public object CurrentOrder => OrdersHandlers.CurrentOrder;
        public object FirstOrder => OrdersHandlers.FirstOrder;
        public Transform transform { get; } = new Transform();
        public int DirectMoves;
        public Vector3 LastMove;
        public void MoveTo(Vector3 target) { DirectMoves++; LastMove = target; }
        public void ExecuteMove()
        {
            var move = CurrentOrder as Gameplay.Units.Orders.MoveOrder;
            if (move != null && Math.Abs(LastMove.x - move.Target.x) > 1f) MoveTo(move.Target);
        }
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
            GroundReconciliation(check);
        }
        finally
        {
            foreach (var entry in saved) entry.Key.SetValue(null, entry.Value);
            NetCoop.ResetSaveState(); NetCoop.Enter(keep);
        }
    }

    private static void GroundReconciliation(Action<string, bool, string> check)
    {
        var saved = new Dictionary<FieldInfo, object>();
        foreach (Type type in new[] { typeof(NetPatches), typeof(NetGroups) })
            foreach (FieldInfo field in type.GetFields(Hidden | BindingFlags.Public))
                if (!field.IsLiteral && !field.IsInitOnly) saved[field] = field.GetValue(null);
        var link = new ConnectionJourneyRegressionTests.Link();
        var guest = new NetSession(NetRole.Client, "move-test") { Diagnostic = true };
        float oldTime = Time.unscaledTime;
        try
        {
            NetGroups.Reset(); NetPatches.Apply(new ModPackConfig { Enabled = true });
            guest.JoinOn(link, 42);
            typeof(NetSession).GetField("_phase", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(guest, NetPhase.Active);
            typeof(NetSession).GetProperty("WorldSynchronized").SetValue(guest, true);
            Action<string, object> set = (name, value) => typeof(NetPatches).GetField(name, Hidden).SetValue(null, value);
            set("_session", guest); set("_hosting", false); set("_guestRecovery", false);
            set("_guestReadySent", true); set("_mySeat", "p1");
            typeof(NetPatches).GetMethod("Wire", Hidden).Invoke(null, new object[] { guest });
            typeof(NetGroups).GetField("_bound", Hidden).SetValue(null, true);
            typeof(NetGroups).GetField("_moveTo", Hidden).SetValue(null, typeof(Group).GetMethod("MoveTo"));
            typeof(NetGroups).GetField("_transform", Hidden).SetValue(null, typeof(Group).GetProperty("transform"));
            typeof(NetGroups).GetField("_position", Hidden).SetValue(null, typeof(Transform).GetProperty("position"));
            typeof(NetOrders).GetField("_selectedSquads", Hidden).SetValue(null, typeof(Controller).GetField("Selected"));
            typeof(NetOrders).GetField("_orderGroup", Hidden).SetValue(null,
                typeof(Handler).GetField("_group", BindingFlags.NonPublic | BindingFlags.Instance));
            var group = new Group(); var handler = group.OrdersHandlers;
            var controller = new Controller(); controller.Selected.Add(group);
            var state = new GroupState { Id = "idle", Handle = 3121, Members = 2, Owner = "p1" };
            NetGroups.Register(state.Id, group); NetGroups.IndexHandle(state.Handle, state.Id, group);
            NetCoop.NoteSquadOwner(state.Handle, state.Owner);
            Action<float> follow = x => {
                state.X = x; typeof(NetGroups).GetMethod("Follow", Hidden).Invoke(null, new object[] { state });
            };
            Func<float, bool, ushort> click = (x, queued) => {
                var order = new Gameplay.Units.Orders.MoveOrder(new Vector3(x, 0, 0));
                handler._gameKeysController.IsShifPressed = queued;
                bool input = false; int count = link.Sent.Count;
                NetOrders.GroundMove submitted = null;
                if (NetOrders.MoveInputPrefix(controller, order.Target, ref input)
                    && NetOrders.GroundOrderPrefix(handler, order, true, true, true, ref submitted))
                    handler.GiveOrder(order, !queued);
                NetOrders.GroundOrderPostfix(handler, order, submitted);
                NetOrders.MoveInputFinalizer(null, input);
                if (link.Sent.Count != count + 1 || link.Sent[count].Type != NetMsg.Command)
                    throw new InvalidOperationException("native ground click did not submit exactly once");
                return new NetReader(link.Sent[count].Payload).U16();
            };
            Action<ushort, bool> ack = (id, ok) => guest.OnCmdResult(NetCmd.EncResult(id, ok, "move"));
            Time.unscaledTime = 9; follow(2); group.DirectMoves = 0;
            Time.unscaledTime = 10; ushort first = click(40, false); NetGroups.ApplyPending();
            check("Movement reconciliation: stale idle settle cannot reverse a fresh click without a new packet",
                group.DirectMoves == 0, "repaths=" + group.DirectMoves);
            Time.unscaledTime = 10.03f; follow(2.1f); ack(first, true);
            Time.unscaledTime = 10.07f; follow(2.3f);
            check("Movement reconciliation: positions in flight before and just after acceptance do not restart a walk",
                group.DirectMoves == 0, "repaths=" + group.DirectMoves);
            Time.unscaledTime = 10.6f; NetGroups.ApplyPending();
            check("Movement reconciliation: the latest authoritative stop wins after the bounded guard",
                group.DirectMoves == 1 && group.LastMove.x == 2.3f, "repaths=" + group.DirectMoves + " x=" + group.LastMove.x);

            handler.Removed = 0; group.DirectMoves = 0; ushort older = click(50, false); ushort newer = click(60, false);
            ack(older, false); follow(3); NetGroups.ApplyPending();
            check("Movement reconciliation: late refusal cannot dispose or redirect a newer order",
                group.DirectMoves == 0 && handler.Orders.Count == 1 && handler.DoubleDisposals == 0,
                "repaths=" + group.DirectMoves + " orders=" + handler.Orders.Count);
            handler.StartNext();
            ushort appended = click(70, true); ack(appended, false);
            float tx, tz;
            check("Movement reconciliation: rejected Shift order is removed without replacing the active destination",
                NetGroups.LastTargetOf(state.Id, out tx, out tz) && tx == 60 && handler.Orders.Count == 0
                    && handler.CurrentOrder != null && handler.Removed == 1, "removed=" + handler.Removed);
            ack(newer, false); NetGroups.ApplyPending();
            check("Movement reconciliation: refusal stops exactly that native order and recovers the latest host point",
                handler.CurrentOrder == null && handler.Removed == 2 && group.DirectMoves == 1 && group.LastMove.x == 3,
                "removed=" + handler.Removed + " x=" + group.LastMove.x);

            group.DirectMoves = 0; ushort missing = click(80, false); Time.unscaledTime += .51f; NetGroups.ApplyPending();
            check("Movement reconciliation: a lost response cannot hold off authority for the command timeout",
                group.DirectMoves == 1 && group.LastMove.x == 3, "repaths=" + group.DirectMoves);
            ack(missing, false);

            Time.unscaledTime = 12; group.DirectMoves = 0;
            ushort march = click(120, false); handler.StartNext(); ack(march, true);
            for (int i = 1; i <= 20; i++)
            {
                Time.unscaledTime += .05f; group.transform.position = new Vector3(3 + i, 0, 0);
                follow(3 + i - .5f); NetGroups.ApplyPending();
            }
            check("Movement reconciliation: an acknowledged matching march does not repath to samples along its route",
                group.DirectMoves == 0, "repaths=" + group.DirectMoves);
            follow(19);
            group.ExecuteMove();
            check("Movement reconciliation: four metres of actual drift still triggers authority immediately",
                group.DirectMoves == 1 && group.LastMove.x == 19, "repaths=" + group.DirectMoves + " x=" + group.LastMove.x);

            group.DirectMoves = 0; march = click(130, false); handler.StartNext(); ack(march, true);
            Time.unscaledTime += .6f; follow(23); Time.unscaledTime += .26f; NetGroups.ApplyPending();
            group.ExecuteMove();
            check("Movement reconciliation: an unchanged host stop settles even during a matching native march",
                group.DirectMoves == 1 && group.LastMove.x == 23, "repaths=" + group.DirectMoves);
            group.DirectMoves = 0; march = click(140, false); handler.StartNext(); ack(march, true);
            handler.CurrentOrder = null; follow(28);
            check("Movement reconciliation: native cancellation releases the startup guard immediately",
                group.DirectMoves == 1 && group.LastMove.x == 28, "repaths=" + group.DirectMoves);
            group.DirectMoves = 0; march = click(150, false); handler.StartNext(); ack(march, true);
            handler.CurrentOrder = new Gameplay.Units.Orders.MoveOrder(new Vector3(150, 0, 0));
            Time.unscaledTime += .6f; follow(24);
            check("Movement reconciliation: the same destination on a different order is not this command",
                group.DirectMoves == 1 && group.LastMove.x == 24, "repaths=" + group.DirectMoves);
            handler.CurrentOrder = null; group.DirectMoves = 0;
            march = click(155, true); group.transform.position = new Vector3(24, 0, 0);
            check("Movement reconciliation: Shift on an empty queue begins a move without waiting for an earlier order",
                NetGroups.LastTargetOf(state.Id, out tx, out tz) && tx == 155,
                "remembered x=" + tx);
            handler.StartNext(); Time.unscaledTime += .55f; follow(25);
            check("Movement reconciliation: an unacknowledged move never gains the long march dead band",
                group.DirectMoves == 1 && group.LastMove.x == 25, "repaths=" + group.DirectMoves);
            ack(march, false);

            Func<bool, ushort> home = queued => {
                int index = link.Sent.Count;
                NetOrders.SendIntent(new NetOrders.Intent { Kind = NetOrders.ReturnHome, Handle = state.Handle, Queued = queued });
                return new NetReader(link.Sent[index].Payload).U16();
            };
            group.DirectMoves = 0; march = click(160, false); handler.StartNext(); ack(march, true);
            object active = handler.CurrentOrder;
            ack(home(false), false); ack(home(true), true);
            check("Movement reconciliation: a refused or queued return preserves the active march",
                ReferenceEquals(active, handler.CurrentOrder) && group.DirectMoves == 0, "repaths=" + group.DirectMoves);
            ushort lateHome = home(false); march = click(170, false); handler.StartNext(); ack(march, true);
            ack(lateHome, true);
            check("Movement reconciliation: an earlier return cannot cancel a later click",
                handler.CurrentOrder != null && group.DirectMoves == 0, "repaths=" + group.DirectMoves);
            handler.Blocked = true; ushort blocked = click(180, false); handler.Blocked = false; ack(blocked, false);
            check("Movement reconciliation: a discarded native order cannot overwrite the active target",
                NetGroups.LastTargetOf(state.Id, out tx, out tz) && tx == 170, "x=" + tx);
            ack(home(false), true); group.ExecuteMove();
            check("Movement reconciliation: accepted return stops exactly the displaced prediction",
                handler.CurrentOrder == null && handler.DoubleDisposals == 0 && group.LastMove.x == 25,
                "x=" + group.LastMove.x);

            ushort transferred = click(90, false); state.Owner = "p2"; NetCoop.NoteSquadOwner(state.Handle, state.Owner);
            follow(15);
            check("Movement reconciliation: control transfer bypasses the old owner's guard",
                group.LastMove.x == 15 && handler.Orders.Count == 0, "x=" + group.LastMove.x + " orders=" + handler.Orders.Count);
            int before = link.Sent.Count; bool scope = false;
            bool allowed = NetOrders.MoveInputPrefix(controller, new Vector3(), ref scope);
            NetOrders.MoveInputFinalizer(null, scope);
            check("Movement reconciliation: a new click on another player's squad never starts a prediction",
                !allowed && link.Sent.Count == before, "allowed=" + allowed);
            NetGroups.Reset(); var replacement = new Group();
            NetGroups.Register(state.Id, replacement); NetGroups.IndexHandle(state.Handle, state.Id, replacement);
            follow(44); ack(transferred, false);
            check("Movement reconciliation: room reset and handle reuse do not inherit old corrections",
                replacement.DirectMoves == 1 && replacement.LastMove.x == 44 && replacement.OrdersHandlers.DoubleDisposals == 0,
                "repaths=" + replacement.DirectMoves);
        }
        finally
        {
            NetPatches.RemoveAll(); NetGroups.Reset(); guest.Dispose(); Time.unscaledTime = oldTime;
            foreach (var field in saved) field.Key.SetValue(null, field.Value);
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
        NetOrders.GroundMove submitted = null;
        bool allowed = NetOrders.MoveInputPrefix(controller, new Vector3(50f, 7f, 70f), ref state);
        if (allowed && NetOrders.GroundOrderPrefix(group.OrdersHandlers, native, true, true, true, ref submitted))
            group.OrdersHandlers.GiveOrder(native, false, false, true);
        NetOrders.MoveInputFinalizer(null, state);
        check("Movement audit: native input forwards the validated formation point and executes prediction once",
            sent == 1 && forwarded.Handle == handle && forwarded.X == 51f && forwarded.Y == 6f
                && forwarded.Z == 72f && forwarded.MouseX == 50f && forwarded.MouseY == 7f
                && forwarded.Queued && forwarded.Offroad && forwarded.CheckLoop
                && group.OrdersHandlers.Orders.Count == before + 1,
            "sent=" + sent + " local orders=" + group.OrdersHandlers.Orders.Count);
        NetOrders.GroundOrderPrefix(group.OrdersHandlers, native, true, true, true, ref submitted);
        check("Movement audit: native simulation outside a player ground click cannot echo a network move",
            sent == 1, "sent=" + sent);
        state = false; NetOrders.MoveInputPrefix(controller, new Vector3(), ref state);
        NetOrders.SendGround = m => false;
        bool rejected = !NetOrders.GroundOrderPrefix(group.OrdersHandlers, native, true, true, true, ref submitted);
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
