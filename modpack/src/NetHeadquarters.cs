using System;
using System.Collections;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace IFZ.ModPack
{
    /// <summary>The native HQ picker submits intent; only the host creates the HQ.</summary>
    public static class NetHeadquarters
    {
        private const string HarmonyId = "ifz.modpack.headquarters";
        private const BindingFlags Instance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        private static readonly Harmony Harmony = new Harmony(HarmonyId);
        public static Func<bool> GuestMode;
        public static Func<string> MySeat;
        public static Func<object, float, bool, ushort> SendClaim;
        private static object _controller;
        private static bool _worldReady, _rosterSeen, _selecting, _pending, _accepted, _completing;
        private static ushort _request;
        private static string _pendingKey = "";
        private static string _homeKey = "";
        private static float _retryAt;
        private static int _mirrorAttempts;   // 基地镜像绑定失败次数
        private static int _selectAttempts;   // 总部选择界面失败次数
        private static bool _basesDirty;
        private static object _fogController;
        private static bool _presentationCaptured, _fogEnabled, _labelsEnabled;

        public static bool Selecting { get { return IsGuest() && _selecting; } }
        public static bool Pending { get { return _pending; } }
        private static bool IsGuest() { return GuestMode != null && GuestMode(); }

        public static int Install()
        {
            Harmony.UnpatchAll(HarmonyId);
            Type setter = ReflectionUtil.FindType("Controllers.HqSetterController");
            Type hq = ReflectionUtil.FindType("Controllers.HqController");
            Type building = ReflectionUtil.FindType("Gameplay.Buildings.Building");
            int hooks = 0;
            hooks += Hook(setter, "OnSelectionConfirmed", "ConfirmPrefix");
            hooks += Hook(setter, "OnSelectionDenied", "DenyPrefix");
            hooks += Hook(hq, "OnGameStarted", "VanillaStartPrefix");
            hooks += Hook(hq, "HandleHqAssignmentOnMapGenerated", "VanillaStartPrefix");
            hooks += Hook(building, "AdaptImmediately", "AdaptPrefix");
            ModPackLog.Info("guest HQ selection hooks=" + hooks);
            return hooks;
        }

        private static int Hook(Type type, string target, string prefix)
        {
            MethodInfo method = type == null ? null : type.GetMethod(target, Instance);
            if (method == null) return 0;
            Harmony.Patch(method, new HarmonyMethod(typeof(NetHeadquarters).GetMethod(prefix)), null);
            return 1;
        }

        public static void RemoveAll()
        {
            Reset();
            Harmony.UnpatchAll(HarmonyId);
            GuestMode = null; MySeat = null; SendClaim = null;
        }

        public static void Reset()
        {
            if ((_selecting || _presentationCaptured) && NativeMount.Alive(_controller)) CancelNative();
            _controller = null;
            _worldReady = _rosterSeen = _selecting = _pending = _accepted = _completing = false;
            _request = 0; _pendingKey = _homeKey = "";
            _retryAt = 0; _mirrorAttempts = 0; _selectAttempts = 0; _basesDirty = false;
        }

        public static void WorldReady() { _worldReady = true; _mirrorAttempts = 0; _selectAttempts = 0; _retryAt = 0; }
        public static void RosterReceived()
        { _rosterSeen = true; _basesDirty = true; _retryAt = 0; _mirrorAttempts = 0; _selectAttempts = 0; }

        // The guest must not enter a separate single-player HQ initialization before
        // its seat and the host's existing headquarters have arrived.
        public static bool VanillaStartPrefix() { return !IsGuest(); }
        public static bool AdaptPrefix() { return !_completing; }
        public static bool DenyPrefix()
        {
            if (!IsGuest() || !_pending) return true;
            NetPatches.PushNotice("正在等待房主确认总部");
            return false;
        }

        public static void Tick()
        {
            if (!IsGuest() || !_worldReady || !_rosterSeen || Time.unscaledTime < _retryAt) return;
            string seat = MySeat == null ? null : MySeat();
            if (string.IsNullOrEmpty(seat)) return;
            if (_basesDirty && _mirrorAttempts < 10)
            {
                bool complete = true;
                foreach (NetBases.Base b in NetBases.All)
                    if (b.Alive && !NetBasesPatches.BindMirror(b)) complete = false;
                _basesDirty = !complete;
                if (!complete) { _mirrorAttempts++; _retryAt = Time.unscaledTime + 1f; }
                if (!complete && _mirrorAttempts == 10)
                    ModPackLog.Warn("guest HQ mirror incomplete; reopen the room after checking game versions");
            }
            NetBases.Base mine = NetBases.Of(seat);
            if (mine == null)
            {
                if (!_selecting && _selectAttempts < 10) BeginSelection();
                return;
            }
            if (mine.Structure == null) return;
            if (_pending && (!_accepted || mine.Key != _pendingKey)) return;
            if (_selecting)
            {
                if (!_pending || !_accepted || mine.Key != _pendingKey) return;
                if (!CompleteNative(mine)) return;
                _selecting = _pending = _accepted = false;
                ModPackLog.Info("guest HQ ready | seat=" + seat);
            }
            if (_homeKey != mine.Key && SetHome(mine.Structure)) _homeKey = mine.Key;
        }

        public static bool BeginSelection()
        {
            if (!IsGuest() || !_worldReady || !_rosterSeen || _pending) return false;
            if (_selecting) return true;
            try
            {
                if (!NativeMount.Alive(_controller))
                    _controller = GameBridge.Resolve("Controllers.HqSetterController");
                if (_controller == null) throw new InvalidOperationException("总部选择界面尚未就绪");
                if (!NativeMount.Alive(Read(_controller, "_startAntiFog")))
                    WriteOptional(_controller, "_isStartedFogGenerated", false);
                CapturePresentation();
                _selecting = true; // allow native HQ cursors through the input guard
                Invoke(_controller, "HandleOnMapGenerated", new object[] { null });
                SetKeyboard(_controller, "Controllers.HqSelectionKeyboardController");
                Invoke(_controller, "HandleGameStarted", new object[] { null });
                ModPackLog.Info("guest native HQ selection started");
                return true;
            }
            catch (Exception e)
            {
                if (_presentationCaptured) CancelNative();
                _selecting = false;
                _selectAttempts++;
                _retryAt = Time.unscaledTime + 1f;
                ModPackLog.Warn("guest HQ selection: " + Detail(e));
                if (_selectAttempts == 10)
                    DecisionPanel.ShowMessage("总部选择界面无法打开，请离开房间后重新加入。", "总部未就绪", "知道了", null);
                return false;
            }
        }

        public static bool ConfirmPrefix(object __instance)
        {
            if (!IsGuest() || _completing) return true;
            if (_pending) return false;
            try
            {
                object building = Read(__instance, "_selectedBuilding");
                if (building == null || SendClaim == null)
                    throw new InvalidOperationException("请先选择自己的总部建筑");
                string key = Key(building);
                if (string.IsNullOrEmpty(key)) throw new InvalidOperationException("这栋楼的编号尚未就绪");
                NetBases.Base existing = NetBases.Find(key);
                string seat = MySeat == null ? null : MySeat();
                if (existing != null && existing.Owner != seat)
                    throw new InvalidOperationException("这是其他玩家的总部，请选择另一栋楼");
                float partial = Convert.ToSingle(Read(__instance, "_currPartialValue"));
                bool horizontal = (bool)Invoke(__instance, "CanBeHorizontallyAdapted", new[] { building });
                _controller = __instance;
                _selecting = true;
                _pendingKey = key;
                _accepted = false;
                _request = SendClaim(building, partial, horizontal);
                _pending = _request != 0;
                if (!_pending) throw new InvalidOperationException("总部请求没有发出，请检查联机连接");
                NetPatches.PushNotice("正在等待房主确认总部");
            }
            catch (Exception e)
            {
                DecisionPanel.ShowMessage(Detail(e), "总部未确认", "重新选择", null);
                ModPackLog.Warn("guest HQ confirm: " + Detail(e));
            }
            return false;
        }

        public static void OnResult(ushort request, bool accepted, string detail)
        {
            if (!_pending || request != _request) return;
            _accepted = accepted;
            if (!accepted)
            {
                _pending = false;
                DecisionPanel.ShowMessage(detail, "总部未确认", "重新选择", null);
            }
        }

        private static bool CompleteNative(NetBases.Base mine)
        {
            try
            {
                if (!NativeMount.Alive(_controller)) return false;
                Write(_controller, "_selectedBuilding", mine.Structure);
                Write(_controller, "_currPartialValue", mine.Partial);
                _completing = true;
                // Keep the native cleanup, camera and keyboard changes. AdaptPrefix
                // suppresses its repeated local conversion: the host already did it.
                Invoke(_controller, "OnSelectionConfirmed", new object[0]);
                _presentationCaptured = false;
                _fogController = null;
                return true;
            }
            catch (Exception e)
            {
                ModPackLog.Warn("guest HQ completion: " + Detail(e));
                return false;
            }
            finally { _completing = false; }
        }

        private static bool SetHome(object structure)
        {
            object hq = GameBridge.Resolve("Controllers.HqController");
            PropertyInfo property = hq == null ? null : hq.GetType().GetProperty("MainHq", Instance);
            if (property == null || !property.CanWrite) return false;
            try { property.SetValue(hq, structure, null); return ReferenceEquals(property.GetValue(hq, null), structure); }
            catch (Exception e) { ModPackLog.Warn("guest home binding: " + Detail(e)); return false; }
        }

        private static void SetKeyboard(object controller, string typeName)
        {
            object keyboard = Read(controller, "_keyboardControllersManager");
            Type target = ReflectionUtil.FindType(typeName);
            if (keyboard == null || target == null) return;
            foreach (MethodInfo method in keyboard.GetType().GetMethods(Instance))
                if (method.Name == "SetKeyboardController" && method.IsGenericMethodDefinition
                    && method.GetParameters().Length == 0)
                { method.MakeGenericMethod(target).Invoke(keyboard, null); return; }
        }

        private static void CancelNative()
        {
            try
            {
                foreach (string name in new[] { "IsSelecting", "IsShowPopup" })
                {
                    PropertyInfo property = _controller.GetType().GetProperty(name, Instance);
                    if (property != null && property.CanWrite) property.SetValue(_controller, false, null);
                }
                object buildings = Read(_controller, "_buildingsController");
                PropertyInfo list = buildings == null ? null : buildings.GetType().GetProperty("Buildings");
                IEnumerable all = list == null ? null : list.GetValue(buildings, null) as IEnumerable;
                if (all != null)
                    foreach (object building in all) TryCall(building, "UnblockSelecting");
                object speed = Read(_controller, "_timeSpeedSetter");
                FieldInfo pauseField = speed == null ? null : speed.GetType().GetField("PauseController");
                object pause = pauseField == null ? null : pauseField.GetValue(speed);
                TryCall(pause, "UnpausePopup");
                TryCall(pause, "UnpauseGameplay");
                TryCall(speed, "UnblockTimeChanging");
                TryCall(Read(_controller, "_hqSelectionCanvas"), "Clear");
                TryCall(Read(_controller, "_gameplayUiManager"), "UnblockElements");
                TryCall(Read(_controller, "_gameplayUiManager"), "TryToShowElements");
                SetKeyboard(_controller, "GameInput.GameKeysController");
                Type cursor = ReflectionUtil.FindType("GameInput.CursorsManager");
                MethodInfo select = cursor == null ? null : cursor.GetMethod("SelectDefaultCursor");
                if (select != null)
                {
                    ParameterInfo[] ps = select.GetParameters();
                    object[] args = new object[ps.Length];
                    for (int i = 0; i < ps.Length; i++) args[i] = ps[i].DefaultValue;
                    select.Invoke(null, args);
                }
                UnityEngine.Object fog = Read(_controller, "_startAntiFog") as UnityEngine.Object;
                MethodInfo destroy = typeof(UnityEngine.Object).GetMethod("Destroy", new[] { typeof(UnityEngine.Object) });
                if (fog != null && destroy != null) destroy.Invoke(null, new object[] { fog });
                WriteOptional(_controller, "_isStartedFogGenerated", false);
            }
            catch (Exception e) { ModPackLog.Warn("guest HQ cleanup: " + Detail(e)); }
            finally { RestorePresentation(); }
        }

        private static void CapturePresentation()
        {
            Type camera = ReflectionUtil.FindType("Cameras.GameCamera");
            PropertyInfo active = camera == null ? null : camera.GetProperty("Active");
            _fogController = GameBridge.Member(active == null ? null : active.GetValue(null, null), "VolumetricFogPosT");
            object enabled = GameBridge.Member(_fogController, "enabled");
            _fogEnabled = enabled == null || Convert.ToBoolean(enabled);
            _labelsEnabled = false;
            object layers = Read(_controller, "_viewLayersController");
            if (layers != null)
            {
                FieldInfo dataField = layers.GetType().GetField("ViewLayersData", BindingFlags.Public | BindingFlags.Static);
                object data = dataField == null ? null : dataField.GetValue(null);
                MethodInfo isActive = data == null ? null : data.GetType().GetMethod("IsLayerGroupActive");
                if (isActive != null)
                    _labelsEnabled = (bool)isActive.Invoke(data,
                        new[] { Enum.Parse(isActive.GetParameters()[0].ParameterType, "LabelsGroup") });
            }
            _presentationCaptured = true;
        }

        private static void RestorePresentation()
        {
            if (!_presentationCaptured) return;
            try
            {
                PropertyInfo enabled = _fogController == null ? null : _fogController.GetType().GetProperty("enabled");
                if (enabled != null) enabled.SetValue(_fogController, _fogEnabled, null);
                else if (_fogController != null)
                {
                    FieldInfo field = _fogController.GetType().GetField("enabled");
                    if (field != null) field.SetValue(_fogController, _fogEnabled);
                }
                object layers = Read(_controller, "_viewLayersController");
                MethodInfo method = layers == null ? null : layers.GetType().GetMethod("SetGroupLayerStatus");
                if (method != null)
                {
                    ParameterInfo[] ps = method.GetParameters();
                    object group = Enum.Parse(ps[0].ParameterType, "LabelsGroup");
                    method.Invoke(layers, ps.Length > 2
                        ? new[] { group, (object)_labelsEnabled, (object)false }
                        : new[] { group, (object)_labelsEnabled });
                }
            }
            catch (Exception e) { ModPackLog.Warn("guest HQ presentation: " + Detail(e)); }
            finally { _presentationCaptured = false; _fogController = null; }
        }

        private static void TryCall(object target, string name)
        {
            MethodInfo method = target == null ? null : target.GetType().GetMethod(name, Instance);
            if (method != null) method.Invoke(target, null);
        }
        private static void WriteOptional(object target, string name, object value)
        {
            FieldInfo field = target.GetType().GetField(name, Instance);
            if (field != null) field.SetValue(target, value);
        }

        internal static string Key(object building)
        {
            return building == null ? null : Invoke(building, "GetId", new object[0]) as string;
        }
        private static object Read(object instance, string field)
        {
            FieldInfo f = instance.GetType().GetField(field, Instance);
            return f == null ? null : f.GetValue(instance);
        }
        private static void Write(object instance, string field, object value)
        {
            FieldInfo f = instance.GetType().GetField(field, Instance);
            if (f == null) throw new MissingFieldException(field);
            f.SetValue(instance, value);
        }
        private static object Invoke(object instance, string method, object[] args)
        {
            MethodInfo m = instance.GetType().GetMethod(method, Instance);
            if (m == null) throw new MissingMethodException(method);
            return m.Invoke(instance, args);
        }
        private static string Detail(Exception e)
        { return (e is TargetInvocationException && e.InnerException != null ? e.InnerException : e).Message; }
    }
}
