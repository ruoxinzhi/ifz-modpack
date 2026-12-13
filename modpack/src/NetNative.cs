using System;
using System.Collections.Generic;
using System.Reflection;

namespace IFZ.ModPack
{
    /// <summary>
    /// The guest uses the game's own build menu, cursors and ghost previews.
    ///
    /// Why this is possible at all: the guest runs the real game client, so the whole
    /// interface is already there - BuildingMenuCanvas, every placement cursor, the
    /// yellow/red validity colouring, the rotation preview. What was wrong on a guest
    /// was only the *commit*: the cursor ended by creating a structure in the guest's
    /// own copy of the world, which the host never heard about.
    ///
    /// So instead of blocking the interface (previous approach) or rebuilding it as a
    /// text list, we let it run and catch the one moment a player commits:
    ///
    ///   PlaceObjectsCursor.OnReleasedPrimary -> ..OnCursorReleased(true)
    ///     -> Structure.Place() -> InvokeOnPlaced() -> 建好一座楼
    ///
    /// Every placeable type overrides OnCursorReleased (verified in the corpus:
    /// Tower:197, Gate:174, AreaStructure:91, PlaceableProductionObject:204,
    /// ConvoyStructure:199) and every one of them is reached only by a real placement -
    /// loading a save goes through PlaceBeforeLoad, which never calls it. So a postfix
    /// on those five methods sees exactly "the player just put a building down".
    ///
    /// On the guest that postfix:
    ///   1. turns the local structure into a replica (no local workers, no local cost),
    ///   2. remembers it so the host's confirmation is adopted onto the same object,
    ///   3. sends the order to the host, which builds it for real.
    ///
    /// The result is the single-player experience on the guest's screen: the real menu,
    /// the real preview, the real scaffolding - while the authoritative building, its
    /// cost and its progress live on the host (R1/R3).
    /// </summary>
    public static class NetNative
    {
        private const string HarmonyId = "ifz.modpack.net.native";

        private static HarmonyLib.Harmony _harmony;
        private static readonly List<MethodInfo> PlacementHooks = new List<MethodInfo>();

        private static Type _placeableType;
        private static PropertyInfo _structureDraft;   // Structure.Draft
        private static PropertyInfo _draftId;          // PlaceableObjectDraft.Id
        private static PropertyInfo _draftKind;        // PlaceableObjectDraft.PlaceableObjectType
        private static PropertyInfo _transform;        // Component.transform
        private static PropertyInfo _position;         // Transform.position
        private static MethodInfo _startFullAdapt;     // AdaptController.StartFullAdapt
        private static MethodInfo _getId;              // Structure.GetId()
        private static MethodInfo _partialHook;        // PartialAdaptCursor.OnReleasedPrimary
        private static PropertyInfo _adaptValue;       // PartialAdaptCursor.AdaptValue
        private static PropertyInfo _cursorBuilding;   // PartialAdaptCursor.Building
        private static PropertyInfo _extraAdapt;       // PartialAdaptCursor.IsExtraAdapt
        private static PropertyInfo _currentDraft;     // AdaptController.CurrentDraft
        private static MethodInfo _wallBuild;          // Wall.StartBuilding(draft, onBuilt)

        private static bool _bound;
        private static string _why = "not bound";
        private static readonly Dictionary<ushort, NetAdopt.NativeMutation> PendingAdoptions =
            new Dictionary<ushort, NetAdopt.NativeMutation>();

        /// <summary>True while this machine is the guest of a live session.</summary>
        public static Func<bool> ShouldRoute;

        /// <summary>Send a placement order (draftId, kind, x, z).</summary>
        public static Action<string, string, float, float> OrderBuild;
        public static Action<string, string, float, float, float, float> OrderBuildGeometry;
        public static Action<string, string, float, float, float, float, int> OrderBuildRequest;

        /// <summary>Send an adoption order (draftId, x, z).</summary>
        public static Action<string, float, float> OrderAdopt;
        public static Func<string, float, float, ushort> OrderAdoptRequest;

        /// <summary>Send a partial claim (draftId, buildingId, horizontal, share, extra).</summary>
        public static Action<string, string, bool, float, bool> OrderPartial;
        public static Action<string, string, bool, float, bool, float, float> OrderPartialGeometry;
        public static Func<string, string, bool, float, bool, float, float, ushort> OrderPartialRequest;

        /// <summary>Turn the placed object into a replica and remember it. Returns a handle.</summary>
        public static Func<object, string, string, float, float, int> RegisterLocal;

        public static int Routed { get; private set; }
        public static int Skipped { get; private set; }
        public static int Failed { get; private set; }

        public static bool Bound { get { return _bound; } }
        public static bool Installed { get { return _harmony != null; } }
        public static string Unavailable
        {
            get { return string.IsNullOrEmpty(_why) ? "not installed" : _why; }
        }
        public static int HookCount { get { return PlacementHooks.Count; } }

        /// <summary>True when the drag-a-floor flow is forwarded too.</summary>
        public static bool PartialLive { get { return _partialHook != null; } }

        /// <summary>True when player-placed walls are forwarded too.</summary>
        public static bool WallLive { get { return _wallBuild != null; } }

        // ------------------------------------------------------------- binding

        public static bool Bind()
        {
            _why = "";
            try
            {
                _placeableType = ReflectionUtil.FindType("Gameplay.Rebuilding.PlaceableObject");
                Type structure = ReflectionUtil.FindType("Gameplay.Rebuilding.Structure");
                if (_placeableType == null || structure == null)
                {
                    _why = "placeable types missing";
                    return false;
                }

                _structureDraft = structure.GetProperty("Draft",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (_structureDraft == null)
                {
                    _why = "Structure.Draft missing";
                    return false;
                }

                Type draftType = _structureDraft.PropertyType;
                _draftId = draftType.GetProperty("Id",
                    BindingFlags.Public | BindingFlags.Instance);
                _draftKind = draftType.GetProperty("PlaceableObjectType",
                    BindingFlags.Public | BindingFlags.Instance);
                if (_draftId == null || _draftKind == null)
                {
                    _why = "draft identity missing";
                    return false;
                }

                Type component = ReflectionUtil.FindType("UnityEngine.Component");
                if (component != null)
                {
                    _transform = component.GetProperty("transform",
                        BindingFlags.Public | BindingFlags.Instance);
                    if (_transform != null)
                        _position = _transform.PropertyType.GetProperty("position",
                            BindingFlags.Public | BindingFlags.Instance);
                }

                _startFullAdapt = FindAdaptMethod(draftType);
                _getId = _placeableType.GetMethod("GetId",
                    BindingFlags.Public | BindingFlags.Instance);
                BindPartialCursor();
                CollectPlacementHooks();

                _bound = _transform != null && _position != null && PlacementHooks.Count > 0;
                if (!_bound)
                {
                    _why = PlacementHooks.Count == 0
                        ? "no placeable overrides found"
                        : "transform missing";
                }
                return _bound;
            }
            catch (Exception e)
            {
                _why = e.Message;
                return false;
            }
        }

        /// <summary>
        /// Every concrete placeable type declares its own OnCursorReleased; that is the
        /// only place the player's commit passes through.
        /// </summary>
        private static void CollectPlacementHooks()
        {
            PlacementHooks.Clear();
            Type[] all;
            try { all = _placeableType.Assembly.GetTypes(); }
            catch (ReflectionTypeLoadException e) { all = e.Types; }
            catch (Exception) { return; }

            for (int i = 0; i < all.Length; i++)
            {
                Type t = all[i];
                if (t == null || t.IsInterface) continue;
                // abstract classes may still declare the override (AreaStructure for every
                // farm/mine, PlaceableProductionObject for every factory) and their body is
                // what subclasses run - skipping them here silently dropped two families
                if (!_placeableType.IsAssignableFrom(t)) continue;
                MethodInfo m;
                try
                {
                    m = t.GetMethod("OnCursorReleased",
                        BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
                }
                catch (Exception) { continue; }
                if (m == null) continue;
                ParameterInfo[] ps = m.GetParameters();
                if (ps.Length != 1 || ps[0].ParameterType != typeof(bool)) continue;
                if (m.IsAbstract) continue;      // no body to patch
                PlacementHooks.Add(m);
            }
        }

        /// <summary>The drag-a-floor claim: cursor value, target building and blueprint.</summary>
        private static void BindPartialCursor()
        {
            _wallBuild = null;
            try
            {
                Type cursor = ReflectionUtil.FindType("UI.PartialAdaptCursor");
                Type adapt = ReflectionUtil.FindType("Controllers.AdaptController");
                if (cursor != null)
                {
                    _partialHook = cursor.GetMethod("OnReleasedPrimary",
                        BindingFlags.Public | BindingFlags.Instance);
                    _adaptValue = cursor.GetProperty("AdaptValue",
                        BindingFlags.Public | BindingFlags.Instance);
                    _cursorBuilding = cursor.GetProperty("Building",
                        BindingFlags.Public | BindingFlags.Instance);
                    _extraAdapt = cursor.GetProperty("IsExtraAdapt",
                        BindingFlags.Public | BindingFlags.Instance);
                }
                if (adapt != null)
                    _currentDraft = adapt.GetProperty("CurrentDraft",
                        BindingFlags.Public | BindingFlags.Instance);
                Type walls = ReflectionUtil.FindType("Gameplay.Rebuilding.Walls.Wall");
                if (walls != null)
                {
                    foreach (MethodInfo m in walls.GetMethods(BindingFlags.Public | BindingFlags.Instance))
                    {
                        ParameterInfo[] ps = m.GetParameters();
                        if (m.Name != "StartBuilding" || ps.Length != 2) continue;
                        _wallBuild = m;
                        break;
                    }
                }
            }
            catch (Exception) { }
        }

        private static MethodInfo FindAdaptMethod(Type draftType)
        {
            try
            {
                Type adapt = ReflectionUtil.FindType("Controllers.AdaptController");
                if (adapt == null) return null;
                foreach (MethodInfo m in adapt.GetMethods(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (m.Name != "StartFullAdapt") continue;
                    ParameterInfo[] ps = m.GetParameters();
                    if (ps.Length == 2 && ps[1].ParameterType == draftType) return m;
                }
            }
            catch (Exception) { }
            return null;
        }

        // ---------------------------------------------------------- installing

        public static bool Install()
        {
            if (_harmony != null) return true;
            if (!_bound) return false;

            MethodInfo placed = typeof(NetNative).GetMethod("PlacedPost",
                BindingFlags.NonPublic | BindingFlags.Static);
            MethodInfo adapted = typeof(NetNative).GetMethod("AdaptedPost",
                BindingFlags.NonPublic | BindingFlags.Static);
            if (placed == null) { _why = "postfix missing"; return false; }

            HarmonyLib.Harmony harmony = new HarmonyLib.Harmony(HarmonyId);
            int ok = 0;
            for (int i = 0; i < PlacementHooks.Count; i++)
            {
                MethodInfo target = PlacementHooks[i];
                try
                {
                    harmony.Patch(target, null, new HarmonyLib.HarmonyMethod(placed));
                    ok++;
                }
                catch (Exception e)
                {
                    ModPackLog.Warn("native hook " + target.DeclaringType.Name + ": " + e.Message);
                }
            }
            if (_wallBuild != null)
            {
                MethodInfo wallPost = typeof(NetNative).GetMethod("WallPost",
                    BindingFlags.NonPublic | BindingFlags.Static);
                try
                {
                    harmony.Patch(_wallBuild, null, new HarmonyLib.HarmonyMethod(wallPost));
                    ok++;
                }
                catch (Exception e) { ModPackLog.Warn("native hook wall: " + e.Message); }
            }
            if (_partialHook != null)
            {
                MethodInfo partialPrefix = typeof(NetNative).GetMethod("PartialPrefix",
                    BindingFlags.NonPublic | BindingFlags.Static);
                MethodInfo partialPost = typeof(NetNative).GetMethod("PartialPost",
                    BindingFlags.NonPublic | BindingFlags.Static);
                try
                {
                    harmony.Patch(_partialHook, new HarmonyLib.HarmonyMethod(partialPrefix),
                        new HarmonyLib.HarmonyMethod(partialPost));
                    ok++;
                }
                catch (Exception e) { ModPackLog.Warn("native hook partial: " + e.Message); }
            }
            if (_startFullAdapt != null && adapted != null)
            {
                try
                {
                    MethodInfo adaptPrefix = typeof(NetNative).GetMethod("AdaptPrefix",
                        BindingFlags.NonPublic | BindingFlags.Static);
                    harmony.Patch(_startFullAdapt,
                        adaptPrefix == null ? null : new HarmonyLib.HarmonyMethod(adaptPrefix),
                        new HarmonyLib.HarmonyMethod(adapted));
                    ok++;
                }
                catch (Exception e) { ModPackLog.Warn("native hook adapt: " + e.Message); }
            }

            if (ok == 0)
            {
                try { harmony.UnpatchAll(HarmonyId); } catch (Exception) { }
                _why = "nothing could be hooked";
                return false;
            }

            _harmony = harmony;
            _why = "";
            ModPackLog.Info("native build menu live: " + ok + " hook(s)");
            return true;
        }

        public static void Uninstall()
        {
            if (_harmony == null) return;
            try { _harmony.UnpatchAll(HarmonyId); }
            catch (Exception) { }
            _harmony = null;
        }

        public static void Unbind()
        {
            Reset();
            Uninstall();
            PlacementHooks.Clear();
            _wallBuild = null;
            ShouldRoute = null;
            OrderBuild = null;
            OrderBuildGeometry = null;
            OrderBuildRequest = null;
            OrderAdopt = null;
            OrderAdoptRequest = null;
            OrderPartial = null;
            OrderPartialGeometry = null;
            OrderPartialRequest = null;
            RegisterLocal = null;
            _bound = false;
            _why = "unbound";
        }

        public static void Reset()
        {
            if (PendingAdoptions.Count != 0)
                foreach (ushort request in new List<ushort>(PendingAdoptions.Keys))
                    OnAdoptResult(request, false);
            Routed = Skipped = Failed = 0;
            _why = _bound ? "" : _why;
        }

        public static void OnAdoptResult(ushort request, bool accepted)
        {
            if (request == 0) return;
            NetAdopt.NativeMutation before;
            if (!PendingAdoptions.TryGetValue(request, out before)) return;
            PendingAdoptions.Remove(request);
            if (accepted || before == null) return;
            try { before.Restore(); }
            catch (Exception e) { ModPackLog.Warn("guest adoption rollback failed: " + e.Message); }
        }

        private static NetAdopt.NativeMutation TryCaptureMutation(object building)
        {
            if (building == null) return null;
            try { return new NetAdopt.NativeMutation(building, NetPatches.CurrentSeat ?? "p1"); }
            catch (Exception) { return null; }
        }

        private static void IsolateLocalAdaptWorks(object building)
        {
            if (building == null) return;
            try
            {
                NetBuild.IsolateFromHost(GameBridge.Member(building, "BuildWork"));
                NetBuild.IsolateFromHost(GameBridge.Member(building, "ExtraAdaptationWork"));
            }
            catch (Exception) { }
        }

        private static void TrackOrRollbackAdoption(ushort request, NetAdopt.NativeMutation before)
        {
            if (before == null) return;
            if (request != 0)
            {
                PendingAdoptions[request] = before;
                return;
            }
            try { before.Restore(); }
            catch (Exception e) { ModPackLog.Warn("guest adoption immediate rollback failed: " + e.Message); }
        }

        // -------------------------------------------------------------- hooks

        /// <summary>Harmony postfix on every PlaceableObject.OnCursorReleased(bool).</summary>
        private static void PlacedPost(object __instance, object[] __args)
        {
            bool placed = __args != null && __args.Length > 0 && __args[0] is bool
                          && (bool)__args[0];
            OnPlaced(__instance, placed);
        }

        private sealed class PartialOrder
        {
            public string BuildingId, DraftId;
            public bool Horizontal, Extra;
            public float Length, Rotation;
            public object Building;
            public NetAdopt.NativeMutation Before;
        }

        // Native Reset deselects the cursor and clears Building before the postfix.
        private static void PartialPrefix(object __instance, out PartialOrder __state)
        {
            __state = CapturePartial(__instance);
        }

        private static void PartialPost(object __instance, PartialOrder __state)
        {
            ForwardPartial(__instance, __state);
        }

        /// <summary>Wall creation is a preview; StartBuilding commits its draft and geometry.</summary>
        private static void WallPost(object __instance)
        {
            bool generated = object.Equals(GameBridge.Member(__instance, "IsGenerated"), true);
            OnWallPlaced(__instance, !generated);
        }

        /// <summary>
        /// A wall the player just put down. Map-generated walls come through the same
        /// factory with isGenerated = true and are left alone.
        /// </summary>
        public static void OnWallPlaced(object wall, bool playerPlaced)
        {
            if (!playerPlaced || wall == null || NetBuild.Materializing || !NetBuild.NativeWorldReady())
            {
                Skipped++;
                return;
            }
            if (ShouldRoute == null || !ShouldRoute())
            {
                Skipped++;
                return;
            }
            Route(wall, null);
        }

        /// <summary>Harmony postfix on AdaptController.StartFullAdapt.</summary>
        private static void AdaptPrefix(object[] __args, out NetAdopt.NativeMutation __state)
        {
            __state = null;
            if (__args == null || __args.Length < 1 || __args[0] == null || NetBuild.Materializing) return;
            if (ShouldRoute == null || !ShouldRoute()) return;
            __state = TryCaptureMutation(__args[0]);
        }

        private static void AdaptedPost(object __instance, object[] __args, NetAdopt.NativeMutation __state)
        {
            if (__args == null || __args.Length < 2 || NetBuild.Materializing) return;
            OnAdapted(__args[0], __args[1], __state);
        }

        /// <summary>
        /// A placement happened on this machine. On a guest it becomes an order; on a
        /// host (or single player) it is left alone.
        /// </summary>
        public static void OnPlaced(object structure, bool placeObject)
        {
            if (!placeObject || structure == null || NetBuild.Materializing)
            {
                Skipped++;
                return;
            }
            if (ShouldRoute == null || !ShouldRoute())
            {
                Skipped++;
                return;
            }
            Route(structure, null);
        }

        /// <summary>An adaptation was started on this machine (same story as a placement).</summary>
        public static void OnAdapted(object building, object draft)
        {
            OnAdapted(building, draft, null);
        }

        private static void OnAdapted(object building, object draft, NetAdopt.NativeMutation before)
        {
            if (building == null)
            {
                Skipped++;
                return;
            }
            if (ShouldRoute == null || !ShouldRoute())
            {
                Skipped++;
                return;
            }
            IsolateLocalAdaptWorks(building);
            Route(building, draft, before);
        }

        /// <summary>
        /// The release owns both dragged shares and full clicks on large buildings.
        /// </summary>
        public static void OnPartialReleased(object cursor)
        {
            ForwardPartial(cursor, CapturePartial(cursor));
        }

        private static PartialOrder CapturePartial(object cursor)
        {
            if (cursor == null || ShouldRoute == null || !ShouldRoute()) return null;
            try
            {
                object building = _cursorBuilding == null ? null : _cursorBuilding.GetValue(cursor, null);
                if (building == null) { Fail("没有目标建筑"); return null; }
                string buildingId = _getId == null ? null : _getId.Invoke(building, null) as string;
                if (string.IsNullOrEmpty(buildingId)) { Fail("建筑没有编号"); return null; }
                object controller = GameBridge.Resolve("Controllers.AdaptController");
                object draft = controller == null || _currentDraft == null
                    ? null : _currentDraft.GetValue(controller, null);
                string draftId = draft == null || _draftId == null
                    ? null : _draftId.GetValue(draft, null) as string;
                if (string.IsNullOrEmpty(draftId)) { Fail("不知道要改成什么"); return null; }
                float current, length, rotation; bool currentStyle;
                NetBasesPatches.ReadGeometry(building, out current, out currentStyle, out length, out rotation);
                return new PartialOrder { BuildingId = buildingId, DraftId = draftId,
                    Horizontal = cursor.GetType().Name.IndexOf("Horizontal", StringComparison.OrdinalIgnoreCase) >= 0,
                    Extra = _extraAdapt != null && (bool)_extraAdapt.GetValue(cursor, null),
                    Length = length, Rotation = rotation,
                    Building = building,
                    Before = NetBuild.Materializing ? null : TryCaptureMutation(building) };
            }
            catch (Exception e) { Fail(e.Message); return null; }
        }

        private static void ForwardPartial(object cursor, PartialOrder order)
        {
            if (order == null || ShouldRoute == null || !ShouldRoute()
                || object.Equals(GameBridge.Member(cursor, "IsAdaptationCanceled"), true))
            {
                Skipped++;
                return;
            }
            try
            {
                IsolateLocalAdaptWorks(order.Building);
                float value = _adaptValue == null ? 1f
                    : Convert.ToSingle(_adaptValue.GetValue(cursor, null));
                if (OrderPartialRequest == null && OrderPartial == null && OrderPartialGeometry == null)
                {
                    TrackOrRollbackAdoption(0, order.Before);
                    Fail("没有局部改造通道");
                    return;
                }
                if (OrderPartialRequest != null)
                {
                    ushort req = OrderPartialRequest(order.DraftId, order.BuildingId, order.Horizontal, value, order.Extra, order.Length, order.Rotation);
                    TrackOrRollbackAdoption(req, order.Before);
                }
                else if (OrderPartialGeometry != null)
                    OrderPartialGeometry(order.DraftId, order.BuildingId, order.Horizontal, value, order.Extra, order.Length, order.Rotation);
                else OrderPartial(order.DraftId, order.BuildingId, order.Horizontal, value, order.Extra);
                Routed++;
                ModPackLog.Info("native partial: " + order.DraftId + " " + value.ToString("0.00")
                                + (order.Horizontal ? " horizontal" : " vertical")
                                + (order.Extra ? " extra" : ""));
            }
            catch (Exception e) { TrackOrRollbackAdoption(0, order.Before); Fail(e.Message); }
        }

        private static void Route(object structure, object draft)
        {
            Route(structure, draft, null);
        }

        private static void Route(object structure, object draft, NetAdopt.NativeMutation before)
        {
            try
            {
                if (draft == null && _structureDraft != null)
                    draft = _structureDraft.GetValue(structure, null);
                if (draft == null) { Fail("结构没有蓝图", before); return; }

                string id = _draftId.GetValue(draft, null) as string;
                if (string.IsNullOrEmpty(id)) { Fail("蓝图没有编号", before); return; }

                object kindValue = _draftKind.GetValue(draft, null);
                string kind = NetKinds.Of(kindValue == null ? "" : kindValue.ToString());

                float x, z;
                if (!PositionOf(structure, out x, out z)) { Fail("没有位置", before); return; }

                if (NetKinds.IsAdopt(kind))
                {
                    if (OrderAdoptRequest == null && OrderAdopt == null)
                    {
                        Fail("没有接管通道", before);
                        return;
                    }
                    if (OrderAdoptRequest != null)
                    {
                        ushort req = OrderAdoptRequest(id, x, z);
                        TrackOrRollbackAdoption(req, before);
                    }
                    else OrderAdopt(id, x, z);
                    Routed++;
                    return;
                }

                if (!NetKinds.Placeable(kind))
                {
                    Fail("这类建筑客机不能下单：" + (kind ?? "未知"), before);
                    return;
                }

                if (OrderBuildRequest == null && OrderBuildGeometry == null && OrderBuild == null)
                { Fail("没有下单通道", before); return; }
                float rotation, scaleX;
                if (!NetSync.ReadPlacement(structure, out rotation, out scaleX))
                { Fail("建筑朝向或长度无效", before); return; }
                // the local structure becomes the drawing of the host's building; the
                // host's confirmation is adopted onto this same object (no duplicate).
                int localHandle = RegisterLocal == null ? 0 : RegisterLocal(structure, id, kind, x, z);
                if (OrderBuildRequest != null) OrderBuildRequest(id, kind, x, z, rotation, scaleX, localHandle);
                else if (OrderBuildGeometry != null) OrderBuildGeometry(id, kind, x, z, rotation, scaleX);
                else OrderBuild(id, kind, x, z);
                Routed++;
                ModPackLog.Info("native order: " + id + " at "
                                + x.ToString("0") + "," + z.ToString("0"));
            }
            catch (Exception e) { Fail(e.Message, before); }
        }

        private static void Fail(string reason, NetAdopt.NativeMutation before = null)
        {
            TrackOrRollbackAdoption(0, before);
            Failed++;
            _why = reason;
            ModPackLog.Warn("native order refused: " + reason);
        }

        private static bool PositionOf(object structure, out float x, out float z)
        {
            x = z = 0f;
            if (structure == null || _transform == null || _position == null) return false;
            try
            {
                object tr = _transform.GetValue(structure, null);
                object pos = tr == null ? null : _position.GetValue(tr, null);
                if (pos == null) return false;
                UnityEngine.Vector3 v = (UnityEngine.Vector3)pos;
                x = v.x;
                z = v.z;
                return true;
            }
            catch (Exception) { return false; }
        }

        // --------------------------------------------------------- presentation

        /// <summary>One short token for the status bar; empty when nothing to say.</summary>
        public static string Line()
        {
            if (!Installed) return "";
            string line = "原生建造 已接";
            if (Routed > 0) line += " " + Routed + " 单";
            if (Failed > 0) line += "（失败 " + Failed + "）";
            return line;
        }
    }
}
