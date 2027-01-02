using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;

namespace IFZ.ModPack
{
    /// <summary>
    /// The two squad orders the game already has, routed to the world that owns them.
    ///
    /// Why hook instead of a hotkey: the guest's world runs the same code, so clicking the
    /// ground and clicking "adapt" produce real native calls here too. Locally those calls
    /// move ghost units and burn a mirrored purse - the host never hears about them. So we
    /// intercept at the exact method the player's action reaches and forward the same
    /// order. The player uses the game, not a key.
    ///
    /// One hook:
    ///   SquadsController.MoveSelectedTo(Vector3) - the click/right-click that commands squads
    ///
    /// Adaptation (taking over a building) is already routed by NetNative's postfix on
    /// AdaptController.StartFullAdapt, so it needs nothing here.
    ///
    /// Both keep running locally after forwarding: the squad really walks on the guest's
    /// screen and the adaptation starts immediately, then the host's state corrects it.
    /// A press that waits for the round trip looks broken.
    ///
    /// <see cref="Mirror"/> guards the echo: state pushed *from* the host must never travel
    /// back as if the guest had ordered it.
    /// </summary>
    public static class NetOrders
    {
        public const byte Enter = 1, AttackBuilding = 2, AttackGroup = 3, Follow = 4,
            Disband = 5, ReturnHome = 6, AreaEnter = 7, MoveToStructure = 8,
            Replenish = 9, BoardVehicle = 10, AttackSwarm = 11,
            AttackVirtualGroup = 12, AttackOnGround = 13;
        public sealed class Intent
        {
            public byte Kind;
            public int Handle, TargetHandle;
            public string StructureKey = "";
            public float X, Y, Z, Radius;
            public string Weapon = "";
            public bool Queued;
        }
        public sealed class GroundMove
        {
            public int Handle;
            public float X, Y, Z, MouseX, MouseY, MouseZ;
            public bool Queued, Offroad, CheckLoop = true;
            internal ushort Request; // Local Harmony state only; not part of the wire format.
        }
        private const string HarmonyId = "ifz.modpack.orders";
        private static readonly Harmony Harmony = new Harmony(HarmonyId);

        private static Type _squadsControllerType;
        private static FieldInfo _selectedSquads;
        private static MethodInfo _moveSelected;
        private static MethodInfo _giveOrder;
        private static FieldInfo _orderGroup;
        private static int _groundInputDepth;
        private static int _areaSearchDepth;
        private static int _applied;
        private static int _mirror;

        /// <summary>True while this machine is a guest in a live session.</summary>
        public static Func<bool> GuestMode;
        public static Func<bool> Active;
        public static Func<bool> CanSend;
        public static Func<object, bool> CanControl;
        /// <summary>Group -> wire handle, 0 when the group is not one we sync.</summary>
        public static Func<object, int> HandleOf;
        /// <summary>Send one squad's destination to the host.</summary>
        public static Action<int, float, float> SendMove;
        public static Func<GroundMove, bool> SendGround;
        public static Action<Intent> SendIntent;
        public static Action<int, string> SendRename;
        /// <summary>A real, non-mirrored native order now owns this squad.</summary>
        public static Action<object> PlayerOrderGiven;
        /// <summary>One line for the player.</summary>
        public static Action<string> Say;

        public static int HookCount { get { return _applied; } }

        /// <summary>State pushed from the host: run the native method, forward nothing.</summary>
        public static void BeginMirror() { _mirror++; }
        public static void EndMirror() { if (_mirror > 0) _mirror--; }

        private static void Notify(string text)
        {
            Action<string> say = Say;
            if (say != null) say(text);
        }

        private static bool IsGuest()
        {
            return GuestMode != null && GuestMode();
        }

        public static bool Bind()
        {
            try
            {
                _squadsControllerType = ReflectionUtil.FindType("Gameplay.Units.SquadsController");
                if (_squadsControllerType == null)
                {
                    ModPackLog.Warn("order layer skipped: SquadsController missing");
                    return false;
                }
                _selectedSquads = _squadsControllerType.GetField("_selectedSquads",
                    BindingFlags.NonPublic | BindingFlags.Instance);
                _moveSelected = _squadsControllerType.GetMethod("MoveSelectedTo",
                    BindingFlags.Public | BindingFlags.Instance, null,
                    new[] { typeof(UnityEngine.Vector3) }, null);
                Type handlers = ReflectionUtil.FindType("Gameplay.Units.Player.OrdersHandlers");
                _giveOrder = handlers == null ? null : handlers.GetMethod("GiveOrder");
                _orderGroup = handlers == null ? null : handlers.GetField("_group",
                    BindingFlags.NonPublic | BindingFlags.Instance);
                return _moveSelected != null && _selectedSquads != null
                    && _giveOrder != null && _orderGroup != null;
            }
            catch (Exception e)
            {
                ModPackLog.Warn("order bind failed: " + e.Message);
                return false;
            }
        }

        public static int Apply()
        {
            RemoveAll();
            if (!Bind()) return 0;
            int applied = 0;
            try
            {
                Harmony.Patch(_moveSelected,
                    new HarmonyMethod(typeof(NetOrders)
                        .GetMethod("MoveInputPrefix", BindingFlags.Public | BindingFlags.Static)),
                    null, null, new HarmonyMethod(typeof(NetOrders).GetMethod("MoveInputFinalizer")));
                Harmony.Patch(_giveOrder,
                    new HarmonyMethod(typeof(NetOrders).GetMethod("GroundOrderPrefix")),
                    new HarmonyMethod(typeof(NetOrders).GetMethod("GroundOrderPostfix")));
                applied++;
                applied++;
                // Shift-drag queues both kinds directly on OrdersHandlers, bypassing
                // SquadsController. Let native sorting and disposal run on every peer.
                var area = ReflectionUtil.FindType("Gameplay.Units.Workers.WorkSystem.AreaWorkSystem.AreaScavengeCursor");
                var finish = GameBridge.Method(area, "FinishSortJob", 0);
                if (finish != null)
                {
                    Harmony.Patch(finish, new HarmonyMethod(typeof(NetOrders).GetMethod("AreaSearchPrefix")),
                        null, null, new HarmonyMethod(typeof(NetOrders).GetMethod("AreaSearchFinalizer")));
                    applied++;
                }
                foreach (MethodInfo method in _squadsControllerType.GetMethods(
                    BindingFlags.Public | BindingFlags.Instance))
                {
                    if (method.Name != "MoveSelected" && method.Name != "AttackGroupSelected"
                        && method.Name != "AttackBuildingSelected" && method.Name != "FollowWithSelected"
                        && method.Name != "DisbandAllSquads" && method.Name != "MoveToHqAllSquads") continue;
                    Harmony.Patch(method, new HarmonyMethod(typeof(NetOrders)
                        .GetMethod("IntentPrefix")), null);
                    applied++;
                }
                MethodInfo allHome = _squadsControllerType.GetMethod("ReturnAllToHq");
                if (allHome != null)
                {
                    Harmony.Patch(allHome, new HarmonyMethod(typeof(NetOrders).GetMethod("ReturnAllPrefix")), null);
                    applied++;
                }
                MethodInfo select = _squadsControllerType.GetMethod("SquadSelected",
                    BindingFlags.NonPublic | BindingFlags.Instance);
                if (select != null)
                {
                    Harmony.Patch(select, new HarmonyMethod(typeof(NetOrders).GetMethod("SelectPrefix")), null);
                    applied++;
                }
                Type selection = ReflectionUtil.FindType("Gameplay.Units.Player.GroupSelectionHandler");
                MethodInfo selectGroup = selection == null ? null : selection.GetMethod("Select");
                if (selectGroup != null)
                {
                    Harmony.Patch(selectGroup, new HarmonyMethod(typeof(NetOrders).GetMethod("SelectGroupPrefix")), null);
                    applied++;
                }
                Type group = ReflectionUtil.FindType("Gameplay.Units.Group");
                MethodInfo rename = group == null ? null : group.GetMethod("SetGroupName", new[] { typeof(string) });
                if (rename != null)
                {
                    Harmony.Patch(rename, new HarmonyMethod(typeof(NetOrders).GetMethod("RenamePrefix")), null);
                    applied++;
                }
            }
            catch (Exception e) { ModPackLog.Warn("order patch failed: " + e.Message); }
            _applied = applied;
            ModPackLog.Info("order layer armed | hooks=" + applied
                            + "（点地移动走原生入口，不再用快捷键）");
            return applied;
        }

        public static void RemoveAll()
        {
            try { Harmony.UnpatchAll(HarmonyId); }
            catch (Exception) { }
            _applied = 0;
            _mirror = 0;
            _groundInputDepth = 0;
            _areaSearchDepth = 0;
            _giveOrder = null;
            _orderGroup = null;
        }

        public static bool RenamePrefix(object __instance, ref string __0)
        {
            if (_mirror > 0 || Active == null || !Active() || !GameBridge.IsPlayer(__instance)) return true;
            string current = GameBridge.Member(__instance, "GroupName") as string;
            if (string.Equals(current, __0, StringComparison.Ordinal)) return false;
            // GroupBuilder assigns a name before publishing GroupCreateSignal.
            // Looking up an existing handle must not register the group early.
            if (string.IsNullOrEmpty(current) && !NetHost.TryHandleOf(__instance, out _)
                && NetGroups.HandleOf(__instance) == 0) return true;
            if (CanControl == null || !CanControl(__instance))
            { Notify("那是别人的小队"); return false; }
            if (!NetGroups.ValidName(__0)) { Notify("小队名称为空、过长或含控制字符"); return false; }
            __0 = __0.Trim().Replace('<', '\uff1c').Replace('>', '\uff1e');
            if (!IsGuest()) { NetPlayerView.Invalidate(); return true; }
            int handle = HandleOf == null ? 0 : HandleOf(__instance);
            if (handle == 0 || SendRename == null || CanSend == null || !CanSend())
            { Notify("联机指令尚未就绪，请稍后再改名"); return false; }
            SendRename(handle, __0);
            return false;
        }

        /// <summary>
        /// The player clicked the ground with squads selected. Forward one destination per
        /// squad and let the local native call run, so the walk starts on this screen too.
        /// </summary>
        public static bool MoveSelectedPrefix(object __instance, UnityEngine.Vector3 target)
        {
            if (!IsGuest() && Active != null && !Active()) return true;
            if (_mirror == 0 && !Ready()) return false;
            if (_mirror == 0 && !GuardSelectionPrefix(__instance)) return false;
            return true;
        }

        public static bool MoveInputPrefix(object __instance, UnityEngine.Vector3 target, ref bool __state)
        {
            __state = false;
            if (!MoveSelectedPrefix(__instance, target)) return false;
            if (_mirror == 0 && IsGuest() && (Active == null || Active()))
            { _groundInputDepth++; __state = true; }
            return true;
        }

        public static Exception MoveInputFinalizer(Exception __exception, bool __state)
        {
            if (__state && _groundInputDepth > 0) _groundInputDepth--;
            return __exception;
        }

        public static void AreaSearchPrefix(ref bool __state)
        {
            __state = _mirror == 0 && IsGuest() && (Active == null || Active());
            if (__state) _areaSearchDepth++;
        }

        public static Exception AreaSearchFinalizer(Exception __exception, bool __state)
        {
            if (__state && _areaSearchDepth > 0) _areaSearchDepth--;
            return __exception;
        }

        // Capture the native order after map/slope checks and formation spacing, before
        // its one local execution. Sending the raw click would lose all three decisions.
        public static bool GroundOrderPrefix(object __instance, object order, bool clearOrders,
                                              bool overrideClearByShifting, bool checkLoop, ref GroundMove __state)
        {
            __state = null;
            bool area = _areaSearchDepth > 0;
            if (_mirror > 0 || !IsGuest()) return true;
            if (Active != null && !Active()) return true;
            if (order == null) return true;
            string type = order.GetType().FullName;
            if (type == "Gameplay.Units.Orders.TakeVehicleOrder") return true;
            if (type == "Gameplay.Units.Orders.MoveOrder"
                && !area && _groundInputDepth == 0) return true;
            try
            {
                object group = _orderGroup == null ? null : _orderGroup.GetValue(__instance);
                if (group == null || CanControl != null && !CanControl(group)) return false;
                int handle = HandleOf == null ? 0 : HandleOf(group);
                if (handle == 0) { Notify("小队身份尚未同步，请稍后重试"); return false; }
                bool shift = Convert.ToBoolean(GameBridge.Member(GameBridge.Member(__instance,
                    "_gameKeysController"), "IsShifPressed") ?? false);
                bool queued = !clearOrders || overrideClearByShifting && shift;
                if (type == "Gameplay.Units.Orders.MoveOrder")
                {
                    if (SendGround == null || !Ready())
                    { Notify("小队的移动通道尚未就绪，请稍后重试"); return false; }
                    object target = GameBridge.Member(order, "Target");
                    object mouse = GameBridge.Member(order, "MouseTarget");
                    if (!(target is UnityEngine.Vector3) || !(mouse is UnityEngine.Vector3)) return false;
                    var point = (UnityEngine.Vector3)target; var click = (UnityEngine.Vector3)mouse;
                    var move = new GroundMove
                    {
                        Handle = handle, X = point.x, Y = point.y, Z = point.z,
                        MouseX = click.x, MouseY = click.y, MouseZ = click.z,
                        Queued = queued,
                        Offroad = Convert.ToBoolean(GameBridge.Member(order, "DonUseMovePenalty") ?? false),
                        CheckLoop = checkLoop
                    };
                    if (!SendGround(move)) return false;
                    if (area) return false; // Local prediction would jump past the preceding building order.
                    __state = move;
                    return true;
                }
                if (SendIntent == null || !Ready()) { Notify("小队指令通道尚未就绪，请稍后重试"); return false; }
                if (type == "Gameplay.Units.Orders.MoveToBuildingOrder"
                    || type == "Gameplay.Units.Orders.MoveToConvoyStructureOrder")
                {
                    object target = GameBridge.Member(order, "Building")
                        ?? GameBridge.Member(order, "ConvoyStructure");
                    string key = NetHeadquarters.Key(target);
                    if (string.IsNullOrEmpty(key)) { Notify("目标建筑尚未同步，请稍后重试"); return false; }
                    object point = GameBridge.Member(order, "MoveToPosition")
                        ?? GameBridge.Member(order, "ClickPosition");
                    byte kind = area ? AreaEnter : point is UnityEngine.Vector3 ? Enter : MoveToStructure;
                    var intent = new Intent { Kind = kind, Handle = handle, StructureKey = key, Queued = queued };
                    if (!area && point is UnityEngine.Vector3)
                    {
                        var at = (UnityEngine.Vector3)point;
                        intent.X = at.x; intent.Y = at.y; intent.Z = at.z;
                    }
                    SendIntent(intent);
                    return false;
                }
                if (type == "Gameplay.Units.Orders.DisbandOrder")
                { SendIntent(new Intent { Kind = Disband, Handle = handle, Queued = queued }); return false; }
                if (type == "Gameplay.Units.Orders.ReplenishOrder")
                { SendIntent(new Intent { Kind = Replenish, Handle = handle, Queued = queued }); return false; }
                if (type == "Gameplay.Units.Orders.BoardVehicleOrder")
                {
                    object vehicle = GameBridge.Member(order, "Vehicle");
                    string key = Convert.ToString(GameBridge.Member(vehicle, "Id"));
                    if (string.IsNullOrEmpty(key)) { Notify("车辆尚未同步，请稍后重试"); return false; }
                    SendIntent(new Intent
                    { Kind = BoardVehicle, Handle = handle, StructureKey = key, Queued = queued });
                    return false;
                }
                if (type == "Gameplay.Units.Orders.FollowOrder")
                {
                    object target = GameBridge.Member(order, "GroupToFollow");
                    int targetHandle = HandleOf == null ? 0 : HandleOf(target);
                    if (targetHandle == 0) { Notify("目标小队尚未同步"); return false; }
                    SendIntent(new Intent
                    { Kind = Follow, Handle = handle, TargetHandle = targetHandle, Queued = queued });
                    return false;
                }
                if (type == "Gameplay.Units.Orders.AttackGroupOrder")
                {
                    int targetHandle = HandleOf == null ? 0 : HandleOf(GameBridge.Member(order, "Target"));
                    if (targetHandle == 0) { Notify("目标小队尚未同步"); return false; }
                    SendIntent(new Intent
                    { Kind = AttackGroup, Handle = handle, TargetHandle = targetHandle, Queued = queued });
                    return false;
                }
                if (type == "Gameplay.Units.Orders.AttackBuildingOrder")
                {
                    string key = NetHeadquarters.Key(GameBridge.Member(order, "Building"));
                    if (string.IsNullOrEmpty(key)) { Notify("目标建筑尚未同步"); return false; }
                    SendIntent(new Intent
                    { Kind = AttackBuilding, Handle = handle, StructureKey = key, Queued = queued });
                    return false;
                }
                if (type == "Gameplay.Units.Orders.AttackSwarmOrder")
                {
                    object swarm = GameBridge.Member(order, "_swarm") ?? GameBridge.Member(order, "Swarm");
                    string key = Convert.ToString(GameBridge.Member(swarm, "Id"));
                    if (string.IsNullOrEmpty(key)) { Notify("目标虫群尚未同步"); return false; }
                    SendIntent(new Intent
                    { Kind = AttackSwarm, Handle = handle, StructureKey = key, Queued = queued });
                    return false;
                }
                if (type == "Gameplay.Units.Orders.AttackVirtualGroupOrder")
                {
                    object virtualGroup = GameBridge.Member(order, "_virtualGroup")
                        ?? GameBridge.Member(order, "VirtualGroup");
                    string key = Convert.ToString(GameBridge.Member(virtualGroup, "ID"));
                    if (string.IsNullOrEmpty(key)) { Notify("目标敌群尚未同步"); return false; }
                    SendIntent(new Intent
                    { Kind = AttackVirtualGroup, Handle = handle, StructureKey = key, Queued = queued });
                    return false;
                }
                if (type == "Gameplay.Units.Orders.AttackOnGroundOrder")
                {
                    object info = GameBridge.Member(order, "_attackOnGroundInfo")
                        ?? GameBridge.Member(order, "Info");
                    object point = GameBridge.Member(info, "AttackPoint");
                    object weapon = GameBridge.Member(info, "AttackableAccessoryResourceWeaponID");
                    if (!(point is UnityEngine.Vector3) || weapon == null) return false;
                    var at = (UnityEngine.Vector3)point;
                    SendIntent(new Intent
                    {
                        Kind = AttackOnGround, Handle = handle, X = at.x, Y = at.y, Z = at.z,
                        Radius = Convert.ToSingle(GameBridge.Member(info, "Radius") ?? 0f),
                        Weapon = weapon.ToString(), Queued = queued
                    });
                    return false;
                }
                Notify("这项小队指令尚未同步，未在本地执行");
                return false;
            }
            catch (Exception e)
            { Notify("移动命令未发出：" + (e.InnerException ?? e).Message); return false; }
        }

        public static void GroundOrderPostfix(object __instance, object order, GroundMove __state)
        {
            // A blocked/full queue can discard a submitted order inside GiveOrder.
            if (__state != null && ContainsOrder(GameBridge.Member(__instance, "OrdersQueue"), order))
                NetPatches.TrackGroundOrder(__state, order);
            if (_mirror > 0 || IsGuest() || _orderGroup == null || !OrderAccepted(__instance, order)) return;
            try { NotifyOrderGiven(_orderGroup.GetValue(__instance)); }
            catch (Exception e) { ModPackLog.VerboseInfo("native order observer: " + e.Message); }
        }

        public static bool SelectPrefix(object __0)
        {
            if (_mirror > 0 || CanControl == null || CanControl(__0)) return true;
            Notify("这支小队属于其他玩家");
            return false;
        }

        public static bool SelectGroupPrefix(object __instance)
        {
            if (_mirror > 0 || CanControl == null || Active != null && !Active()) return true;
            return CanControl(GameBridge.Member(__instance, "_group"));
        }

        public static bool IntentPrefix(object __instance, MethodBase __originalMethod, object[] __args)
        {
            if (!IsGuest() && Active != null && !Active()) return true;
            if (_mirror == 0 && !Ready()) return false;
            if (_mirror > 0 || !GuardSelectionPrefix(__instance)) return _mirror > 0;
            string name = __originalMethod.Name;
            bool guest = IsGuest();
            object target = __args != null && __args.Length > 0 ? __args[0] : null;
            string targetOwner = name == "FollowWithSelected" ? NetCoop.OwnerOfGroup(target) : null;
            IList selected = _selectedSquads.GetValue(__instance) as IList;
            bool attackPlayer = false;
            if (NetPvp.Enabled && targetOwner != null && selected != null)
                foreach (object group in selected)
                    if (NetPact.CanFight(NetCoop.OwnerOfGroup(group), targetOwner)) { attackPlayer = true; break; }
            if (!guest && name != "MoveToHqAllSquads" && !attackPlayer) return true;
            byte kind = name == "MoveSelected" ? Enter : name == "AttackBuildingSelected" ? AttackBuilding
                : name == "AttackGroupSelected" || attackPlayer ? AttackGroup : name == "FollowWithSelected" ? Follow
                : name == "DisbandAllSquads" ? Disband : ReturnHome;
            if (kind == Enter && (target == null || !GameBridge.HasMember(target, "GetId")
                && target.GetType().GetMethod("GetId", Type.EmptyTypes) == null))
            { Notify("这项远征操作还不能同步，未执行本地指令"); return false; }
            if (selected == null || guest && SendIntent == null) { Notify("原生操作通道未就绪"); return false; }
            string key = kind == Enter || kind == AttackBuilding ? NetHeadquarters.Key(target) : "";
            int targetHandle = kind == Follow || kind == AttackGroup
                ? (HandleOf == null ? 0 : HandleOf(target)) : 0;
            if ((kind == Enter || kind == AttackBuilding) && string.IsNullOrEmpty(key)
                || (kind == Follow || kind == AttackGroup) && targetHandle == 0)
            { Notify("目标的身份尚未同步，请稍后重试"); return false; }
            UnityEngine.Vector3 point = __args != null && __args.Length > 1
                && __args[1] is UnityEngine.Vector3 ? (UnityEngine.Vector3)__args[1] : new UnityEngine.Vector3();
            bool queued = kind != Disband && Convert.ToBoolean(GameBridge.Member(GameBridge.Member(__instance,
                "_gameKeysController"), "IsShifPressed") ?? false);
            foreach (object group in selected)
            {
                if (kind == Follow && ReferenceEquals(group, target)) continue;
                int handle = HandleOf == null ? 0 : HandleOf(group);
                if (handle == 0) continue;
                var intent = new Intent { Kind = kind, Handle = handle, TargetHandle = targetHandle,
                    StructureKey = key, X = point.x, Z = point.z, Queued = queued };
                if (guest) SendIntent(intent);
                else
                {
                    string keep = NetCoop.CurrentOwner;
                    try
                    {
                        NetCoop.Enter(NetCoop.OwnerOfSquad(handle));
                        string refusal = ExecuteIntent(intent);
                        if (refusal != null) Notify(refusal);
                    }
                    finally { NetCoop.Enter(keep); }
                }
            }
            // Orders with irreversible local effects (disband, scavenging on entry) wait
            // for the host. The regular unit stream supplies their native presentation.
            return false;
        }

        public static bool ReturnAllPrefix(object __instance, ref bool __result)
        {
            if (!IsGuest() && Active != null && !Active()) return true;
            if (_mirror == 0 && !Ready()) { __result = false; return false; }
            if (_mirror > 0 || CanControl == null) return true;
            IEnumerable groups = GameBridge.Member(__instance, "Squads") as IEnumerable;
            if (groups == null) { __result = false; return false; }
            __result = true;
            foreach (object group in groups)
            {
                if (!CanControl(group)) continue;
                int handle = HandleOf == null ? 0 : HandleOf(group);
                if (handle == 0) continue;
                var intent = new Intent { Kind = ReturnHome, Handle = handle };
                if (IsGuest())
                {
                    if (SendIntent == null) __result = false; else SendIntent(intent);
                }
                else
                {
                    string keep = NetCoop.CurrentOwner;
                    try
                    {
                        NetCoop.Enter(NetCoop.OwnerOfSquad(handle));
                        if (ExecuteIntent(intent) != null) __result = false;
                    }
                    finally { NetCoop.Enter(keep); }
                }
            }
            return false;
        }

        public static string ExecuteIntent(Intent intent)
        {
            if (intent == null || intent.Kind < Enter || intent.Kind > AttackOnGround)
                return "无效的小队指令";
            string mine = NetCoop.CurrentOwner;
            if (NetCoop.OwnerOfSquad(intent.Handle) != mine) return "那是别人的小队";
            object group = NetHost.GroupByHandle(intent.Handle);
            if (group == null) return "这支小队已经不存在";
            object target = null;
            if (intent.Kind == AttackGroup || intent.Kind == Follow)
                target = NetHost.GroupByHandle(intent.TargetHandle);
            else if (intent.Kind == Enter || intent.Kind == AreaEnter || intent.Kind == MoveToStructure
                || intent.Kind == AttackBuilding)
            {
                target = NetBasesPatches.FindBuilding(intent.StructureKey);
                if (!GameBridge.Alive(target) && intent.Kind != AttackBuilding)
                    target = FindConvoy(intent.StructureKey);
            }
            else if (intent.Kind == BoardVehicle)
                target = NetVehicleRepairs.FindForOrder(intent.StructureKey);
            else if (intent.Kind == AttackSwarm)
                target = FindSwarm(intent.StructureKey);
            else if (intent.Kind == AttackVirtualGroup)
                target = FindVirtualGroup(intent.StructureKey);
            if (intent.Kind == ReturnHome)
            {
                NetBases.Base home = NetBases.Of(mine);
                target = home == null ? null : home.Structure;
            }
            bool targetless = intent.Kind == Disband || intent.Kind == Replenish
                || intent.Kind == AttackOnGround;
            if (!targetless && target == null) return "目标已经不存在";
            if (intent.Kind == AttackBuilding || intent.Kind == AttackGroup)
            {
                string other = intent.Kind == AttackGroup ? NetCoop.OwnerOfGroup(target) : NetCoop.OwnerOfStructure(target);
                if (other != null && (other == mine || !NetPact.CanFight(mine, other)))
                    return "不能攻击自己的单位或停战玩家";
            }
            string typeName;
            if (intent.Kind == Enter || intent.Kind == AreaEnter || intent.Kind == MoveToStructure
                || intent.Kind == ReturnHome)
                typeName = target.GetType().Name.IndexOf("Convoy", StringComparison.Ordinal) >= 0
                    ? "MoveToConvoyStructureOrder" : "MoveToBuildingOrder";
            else if (intent.Kind == AttackBuilding) typeName = "AttackBuildingOrder";
            else if (intent.Kind == AttackGroup) typeName = "AttackGroupOrder";
            else if (intent.Kind == Follow) typeName = "FollowOrder";
            else if (intent.Kind == Disband) typeName = "DisbandOrder";
            else if (intent.Kind == Replenish) typeName = "ReplenishOrder";
            else if (intent.Kind == BoardVehicle) typeName = "BoardVehicleOrder";
            else if (intent.Kind == AttackSwarm) typeName = "AttackSwarmOrder";
            else if (intent.Kind == AttackVirtualGroup) typeName = "AttackVirtualGroupOrder";
            else typeName = "AttackOnGroundOrder";
            Type orderType = ReflectionUtil.FindType("Gameplay.Units.Orders." + typeName);
            if (orderType == null) return "原生指令类型不可用";
            try
            {
                object order = null;
                object constructorTarget = target;
                if (intent.Kind == AttackOnGround)
                {
                    if (string.IsNullOrEmpty(intent.Weapon) || intent.Weapon.Length > 128
                        || float.IsNaN(intent.Y) || float.IsInfinity(intent.Y)
                        || float.IsNaN(intent.Radius) || float.IsInfinity(intent.Radius)
                        || intent.Radius < 0f || intent.Radius > 10000f)
                        return "地面攻击参数无效";
                    Type infoType = ReflectionUtil.FindType("Gameplay.Units.Orders.AttackOnGroundInfo");
                    if (infoType == null) return "地面攻击参数类型不可用";
                    object info = null;
                    foreach (ConstructorInfo ctor in infoType.GetConstructors())
                    {
                        ParameterInfo[] ip = ctor.GetParameters();
                        if (ip.Length != 3 || !ip[1].ParameterType.IsEnum) continue;
                        if (!Enum.IsDefined(ip[1].ParameterType, intent.Weapon)) return "攻击武器类型无效";
                        info = ctor.Invoke(new[]
                        {
                            (object)new UnityEngine.Vector3(intent.X, intent.Y, intent.Z),
                            Enum.Parse(ip[1].ParameterType, intent.Weapon), intent.Radius
                        });
                        break;
                    }
                    if (info == null) return "地面攻击参数不可用";
                    constructorTarget = info;
                }
                bool noArguments = intent.Kind == Disband || intent.Kind == Replenish;
                foreach (ConstructorInfo constructor in orderType.GetConstructors())
                {
                    ParameterInfo[] ps = constructor.GetParameters();
                    if (noArguments ? ps.Length != 0
                        : ps.Length == 0 || !ps[0].ParameterType.IsInstanceOfType(constructorTarget)) continue;
                    object[] args = new object[ps.Length];
                    for (int i = 0; i < ps.Length; i++)
                        args[i] = i == 0 ? constructorTarget : ps[i].DefaultValue;
                    order = constructor.Invoke(args); break;
                }
                if (order == null) return "原生指令参数不可用";
                if (intent.Kind == Enter)
                {
                    FieldInfo point = orderType.GetField(typeName == "MoveToConvoyStructureOrder"
                        ? "ClickPosition" : "MoveToPosition");
                    if (point != null) point.SetValue(order, new UnityEngine.Vector3(intent.X, intent.Y, intent.Z));
                }
                // Only a direct click has a MoveToPosition. For an area search the
                // native order must choose the entrance at execution time.
                return GiveNativeOrder(group, order, intent.Queued, intent.Kind == Enter);
            }
            catch (Exception e) { return "小队操作失败：" + (e.InnerException ?? e).Message; }
        }

        private static object FindSwarm(string key)
        {
            if (string.IsNullOrEmpty(key)) return null;
            object spawner = GameBridge.Resolve("Gameplay.Units.Spawning.SwarmSpawner");
            if (!GameBridge.Alive(spawner)) return null;
            MethodInfo get = spawner.GetType().GetMethod("Get", new[] { typeof(string) });
            if (get != null)
            {
                object found = get.Invoke(spawner, new object[] { key });
                if (GameBridge.Alive(found)) return found;
            }
            IEnumerable swarms = GameBridge.Member(spawner, "Swarms") as IEnumerable;
            if (swarms != null)
                foreach (object swarm in swarms)
                    if (GameBridge.Alive(swarm)
                        && string.Equals(Convert.ToString(GameBridge.Member(swarm, "Id")), key,
                            StringComparison.Ordinal)) return swarm;
            return null;
        }

        private static object FindVirtualGroup(string key)
        {
            if (string.IsNullOrEmpty(key)) return null;
            object controller = GameBridge.Resolve("Gameplay.Units.Enemy.VirtualGroupsController");
            if (!GameBridge.Alive(controller)) return null;
            MethodInfo get = controller.GetType().GetMethod("Get", new[] { typeof(string) });
            if (get != null)
            {
                object found = get.Invoke(controller, new object[] { key });
                if (GameBridge.Alive(found)) return found;
            }
            IEnumerable groups = GameBridge.Member(controller, "Groups") as IEnumerable;
            if (groups != null)
                foreach (object group in groups)
                    if (GameBridge.Alive(group)
                        && string.Equals(Convert.ToString(GameBridge.Member(group, "ID")), key,
                            StringComparison.Ordinal)) return group;
            return null;
        }

        internal static string GiveNativeOrder(object group, object order, bool queued, bool checkLoop)
        {
            object handler = GameBridge.Member(group, "OrdersHandlers");
            MethodInfo give = handler == null ? null : handler.GetType().GetMethod("GiveOrder");
            if (give == null) return "小队指令控制器不可用";
            ParameterInfo[] parameters = give.GetParameters();
            object[] values = new object[parameters.Length]; values[0] = order;
            for (int i = 1; i < values.Length; i++)
                values[i] = parameters[i].Name == "clearOrders" ? (object)!queued
                    : parameters[i].Name == "overrideClearByShifting" ? false
                    : parameters[i].Name == "checkLoop" ? checkLoop
                    : parameters[i].HasDefaultValue ? parameters[i].DefaultValue : (object)false;
            BeginMirror();
            try { give.Invoke(handler, values); }
            finally { EndMirror(); }
            if (!OrderAccepted(handler, order)) return "小队当前无法接收指令，或指令队列已满";
            NotifyOrderGiven(group);
            return null;
        }

        private static bool OrderAccepted(object handler, object order)
        {
            // GiveOrder returns void and may silently dispose an order when blocked or full.
            // Inspect after dispatch: the native callbacks can change the queue during the call.
            object queue = GameBridge.Member(handler, "OrdersQueue");
            return queue == null || ContainsOrder(queue, order);
        }

        private static void NotifyOrderGiven(object group)
        {
            if (group == null) return;
            Action<object> changed = PlayerOrderGiven;
            if (changed == null) return;
            try { changed(group); }
            catch (Exception e) { ModPackLog.VerboseInfo("player order observer: " + e.Message); }
        }

        internal static bool ContainsOrder(object queue, object order)
        {
            if (order == null || queue == null) return false;
            if (ReferenceEquals(GameBridge.Member(queue, "CurrentOrder"), order)) return true;
            if (GameBridge.Member(queue, "Orders") is IEnumerable orders)
                foreach (object item in orders) if (ReferenceEquals(item, order)) return true;
            return false;
        }

        internal static bool WithdrawGroundOrder(object group, object order)
        {
            if (order == null || !GameBridge.Alive(group)) return false;
            object queue = GameBridge.Member(GameBridge.Member(group, "OrdersHandlers"), "OrdersQueue");
            // RemoveFromQueue disposes even an unknown order. A later click may
            // already have replaced it, or the order may have finished naturally.
            if (!ContainsOrder(queue, order)) return false;
            BeginMirror();
            try
            {
                queue.GetType().GetMethod("RemoveFromQueue", BindingFlags.Public | BindingFlags.Instance)
                    .Invoke(queue, new[] { order });
                return true;
            }
            catch (Exception e)
            { ModPackLog.Warn("withdraw refused movement: " + (e.InnerException ?? e).Message); return false; }
            finally { EndMirror(); }
        }

        internal static string ClearNativeOrders(object group)
        {
            object handler = GameBridge.Member(group, "OrdersHandlers");
            MethodInfo clear = handler == null ? null : handler.GetType().GetMethod(
                "ClearOrders", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
            if (clear == null) return "小队指令控制器缺少停止接口";
            BeginMirror();
            try { clear.Invoke(handler, null); }
            catch (Exception e) { return "小队停止失败：" + (e.InnerException ?? e).Message; }
            finally { EndMirror(); }
            return null;
        }

        private static object FindConvoy(string key)
        {
            if (string.IsNullOrEmpty(key)) return null;
            object controller = GameBridge.Resolve("Gameplay.Rebuilding.Towers.ConvoyStructureController");
            if (!GameBridge.Alive(controller)) return null;
            try
            {
                MethodInfo get = controller.GetType().GetMethod("GetById", new[] { typeof(string) });
                object convoy = get == null ? null : get.Invoke(controller, new object[] { key });
                return GameBridge.Alive(convoy) ? convoy : null;
            }
            catch (Exception e)
            {
                ModPackLog.Warn("convoy order target: " + (e.InnerException ?? e).Message);
                return null;
            }
        }

        public static bool GuardSelectionPrefix(object __instance)
        {
            if (_mirror > 0 || CanControl == null) return true;
            if (__instance == null || _selectedSquads == null) return false;
            IList selected = _selectedSquads.GetValue(__instance) as IList;
            if (selected == null) return false;
            for (int i = selected.Count - 1; i >= 0; i--)
                if (!CanControl(selected[i])) selected.RemoveAt(i);
            return selected.Count > 0;
        }

        private static bool Ready()
        {
            if (!IsGuest() || CanSend == null || CanSend()) return true;
            Notify("联机世界尚未就绪，命令没有发出，请等待同步或重连。");
            return false;
        }

        /// <summary>
        /// Forward every selected squad we have a handle for. Pure: the prefix is a shell,
        /// so the rule "skip groups the host does not know, skip nothing else" is asserted
        /// offline instead of hoped for.
        /// </summary>
        public static int Forward(IEnumerable selected, Func<object, int> handleOf,
                                  Action<int, float, float> send, float x, float z)
        {
            if (selected == null || handleOf == null || send == null) return 0;
            int sent = 0;
            foreach (object group in selected)
            {
                if (group == null) continue;
                int handle = handleOf(group);
                if (handle == 0) continue;
                send(handle, x, z);
                sent++;
            }
            return sent;
        }

    }
}
