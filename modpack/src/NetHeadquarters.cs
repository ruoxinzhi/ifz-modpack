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
        public static Func<bool> HostMode;
        public static Func<string> MySeat;
        public static Func<object, float, bool, ushort> SendClaim;
        private static object _controller;
        private static bool _worldReady, _rosterSeen, _selecting, _pending, _accepted, _completing;
        private static bool _selectionRequested;
        private static string _selectionHomeKey = "";
        private static ushort _request;
        private static string _pendingKey = "";
        private static long _rosterGeneration, _requestRosterGeneration = -1;
        private static NetBases.SaveData _claimBaseline;
        private static bool _claimRosterSeen, _awaitingSelectionRetry;
        private static string _homeKey = "";
        private static bool _homeTracked;
        private static int _homeRevision = -1;
        private static float _retryAt;
        private static int _mirrorAttempts;   // 基地镜像绑定失败次数
        private static int _selectAttempts;   // 总部选择界面失败次数
        private static int _completionAttempts, _homeAttempts;
        private static object _failureCanvas;
        private static object _failureNotice;
        private enum FailureStage { None, Mirror, Selection, Confirmation, Completion, Home }
        private static FailureStage _failureStage;
        private const string MirrorFailure = "基地还没同步完整，暂时不能确认总部。请点击重试；连接恢复后会继续同步。";
        private static int _generation;
        private const string RetryAction = "headquarters-retry";
        private static bool _basesDirty;
        private static object _fogController;
        private static bool? _fogVolumeHidden;
        private static bool _presentationCaptured, _fogEnabled, _labelsEnabled;

        public static bool Selecting { get { return (IsGuest() || IsHost()) && _selecting; } }
        public static bool Pending { get { return _pending; } }
        private static bool IsGuest() { return GuestMode != null && GuestMode(); }
        private static bool IsHost() { return HostMode != null && HostMode(); }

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
            GuestMode = HostMode = null; MySeat = null; SendClaim = null;
        }

        public static void Reset()
        {
            _generation++;
            ClearFailure();
            if ((_selecting || _presentationCaptured) && NativeMount.Alive(_controller)) CancelNative();
            _controller = null;
            _worldReady = _rosterSeen = _selecting = _pending = _accepted = _completing = false;
            _selectionRequested = false;
            _selectionHomeKey = "";
            _request = 0; _pendingKey = _homeKey = "";
            _rosterGeneration = 0; _requestRosterGeneration = -1;
            _claimBaseline = null; _claimRosterSeen = _awaitingSelectionRetry = false;
            _homeTracked = false; _homeRevision = -1;
            _retryAt = 0; _mirrorAttempts = 0; _selectAttempts = 0; _basesDirty = false;
            _completionAttempts = _homeAttempts = 0;
        }

        public static void WorldReady() { _worldReady = true; _mirrorAttempts = 0; _selectAttempts = 0; _retryAt = 0; }
        public static void RosterReceived()
        {
            _rosterSeen = true; _basesDirty = true; _retryAt = 0; _mirrorAttempts = 0; _selectAttempts = 0;
            _rosterGeneration++;
            if (_pending)
            {
                NetBases.Base claimed = NetBases.Find(_pendingKey);
                if (claimed != null && claimed.Alive && MySeat != null && claimed.Owner == MySeat())
                    _claimRosterSeen = true;
            }
        }

        // The guest must not enter a separate single-player HQ initialization before
        // its seat and the host's existing headquarters have arrived.
        public static bool VanillaStartPrefix() { return !IsGuest(); }
        public static bool AdaptPrefix() { return !_completing; }
        public static bool DenyPrefix()
        {
            if (!(IsGuest() || IsHost() && _selectionRequested) || !_pending) return true;
            NetPatches.PushNotice(IsGuest() ? "正在等待房主确认总部" : "正在完成总部重建");
            return false;
        }

        public static void Tick()
        {
            bool guest = IsGuest();
            if (!guest && !IsHost()) return;
            if (guest && (!_worldReady || !_rosterSeen)) return;
            string seat = MySeat == null ? null : MySeat();
            if (string.IsNullOrEmpty(seat)) return;
            if (!guest && !_selectionRequested) { SyncLocalHome(); return; }
            NetBases.Base mine = NetBases.Of(seat);
            if (_pending && _accepted && ClaimInvalidated(guest, seat, mine))
            {
                InvalidateAcceptedClaim();
                return;
            }
            if (_selectionRequested && !_pending && mine != null && mine.Key != _selectionHomeKey)
            {
                // Authority may restore an HQ by capture while its native picker is open.
                // The HQ present when relocation began is not a new confirmation.
                if (_selecting || _presentationCaptured) CancelNative();
                _selecting = _selectionRequested = _accepted = false;
                _selectionHomeKey = _pendingKey = "";
                _request = 0;
                ClearFailureFor(FailureStage.Selection);
                ClearFailureFor(FailureStage.Confirmation);
                SyncLocalHome();
                return;
            }
            if (Time.unscaledTime < _retryAt) return;
            if (guest && _basesDirty && _mirrorAttempts < 10)
            {
                bool complete = true;
                foreach (NetBases.Base b in NetBases.All)
                    if (b.Alive && !NetBasesPatches.BindMirror(b)) complete = false;
                _basesDirty = !complete;
                if (complete) ClearFailureFor(FailureStage.Mirror);
                if (!complete) { _mirrorAttempts++; _retryAt = Time.unscaledTime + 1f; }
                if (!complete && _mirrorAttempts == 10)
                    ShowFailure(MirrorFailure, FailureStage.Mirror);
            }
            if (mine == null)
            {
                SyncLocalHome();
                if (!_selecting && !_awaitingSelectionRetry && _selectAttempts < 10) BeginSelection();
                return;
            }
            if (!GameBridge.Alive(mine.Structure) || _selecting && !_pending) return;
            if (_pending && (!_accepted || mine.Key != _pendingKey)) return;
            if (_selecting)
            {
                if (!_pending || !_accepted || mine.Key != _pendingKey) return;
                if (_completionAttempts >= 10) return;
                if (!CompleteNative(mine)) return;
                _selecting = _pending = _accepted = false;
                _selectionRequested = false;
                _selectionHomeKey = "";
                _requestRosterGeneration = -1; _claimBaseline = null; _claimRosterSeen = false;
                ClearFailureFor(FailureStage.Completion);
                ClearFailureFor(FailureStage.Confirmation);
                ModPackLog.Info("local HQ ready | seat=" + seat);
            }
            SyncLocalHome();
        }

        /// <summary>Keep native return-home and HQ UI targets aligned on every local seat.</summary>
        public static void SyncLocalHome()
        {
            if (_selecting || _pending || IsGuest() && (!_worldReady || !_rosterSeen)) return;
            string seat = MySeat == null ? null : MySeat();
            if (string.IsNullOrEmpty(seat)) return;
            if (_homeRevision != NetBases.Revision)
            {
                _homeRevision = NetBases.Revision;
                _homeAttempts = 0;
                _retryAt = 0f;
            }
            if (_homeAttempts >= 10 || Time.unscaledTime < _retryAt) return;
            // The native opening population starts before the host base is registered.
            if (NetBases.Of(seat) == null && !_homeTracked && NetBases.Count == 0) return;
            object hq = GameBridge.Resolve("Controllers.HqController");
            if (NetBases.Of(seat) == null && !_homeTracked && !HasWorldHomeHistory(hq)) return;
            if (SyncLocalHome(hq, seat)) { _homeAttempts = 0; ClearFailureFor(FailureStage.Home); return; }
            _homeAttempts++;
            _retryAt = Time.unscaledTime + 1f;
            if (_homeAttempts == 10)
                ShowFailure("本机总部尚未绑定自己的基地。点击重试恢复总部操作。", FailureStage.Home);
        }

        internal static bool SyncLocalHome(object hq, string seat)
        {
            if (hq == null || string.IsNullOrEmpty(seat)) return false;
            NetBases.Base mine = NetBases.Of(seat);
            if (mine == null)
            {
                if (!_homeTracked)
                {
                    if (!HasWorldHomeHistory(hq)) return true;
                    _homeTracked = true;
                }
                if (!ClearHome(hq)) return false;
                _homeKey = "";
                return true;
            }
            // A guest's authoritative base record can precede its native mirror.
            if (!GameBridge.Alive(mine.Structure)) return true;
            if (!SetHome(hq, mine.Structure)) return false;
            _homeTracked = true;
            _homeKey = mine.Key;
            return true;
        }

        private static bool HasWorldHomeHistory(object hq)
        {
            if (!IsHost() || hq == null || NetBases.Count == 0
                || !Equals(Read(hq, "_hqWasSet"), true)
                || !Equals(Read(hq, "_firstHqWasSet"), true)) return false;
            object home = GameBridge.Member(hq, "MainHq");
            if (home == null) return true;
            foreach (NetBases.Base record in NetBases.All)
                if (ReferenceEquals(record.Structure, home)) return true;
            string key;
            try { key = Key(home); }
            catch (Exception) { return false; }
            // An unregistered native HQ can still be creating the opening residents.
            return !string.IsNullOrEmpty(key) && NetBases.Find(key) != null;
        }

        public static bool BeginSelection()
        {
            bool guest = IsGuest();
            string seat = MySeat == null ? null : MySeat();
            if (string.IsNullOrEmpty(seat) || _pending) return false;
            if (!guest && !_homeTracked) SyncLocalHome();
            if (guest ? !_worldReady || !_rosterSeen
                : !IsHost() || !_homeTracked || NetBases.Of(seat) != null) return false;
            if (_selecting) return true;
            _awaitingSelectionRetry = false;
            _selectionRequested = true;
            NetBases.Base previous = NetBases.Of(seat);
            _selectionHomeKey = previous == null ? "" : previous.Key;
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
                ClearFailureFor(FailureStage.Selection);
                ClearFailureFor(FailureStage.Confirmation);
                _selectAttempts = 0;
                ModPackLog.Info("local native HQ selection started");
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
                ShowFailure("总部选择界面未能打开。点击重试可重新选择总部；失败记录会保留在消息页。", FailureStage.Selection);
                return false;
            }
        }

        public static bool ConfirmPrefix(object __instance)
        {
            bool guest = IsGuest();
            if (_completing || !guest && !(IsHost() && _selectionRequested && _selecting)) return true;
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
                NetBases.Base mine = NetBases.Of(seat);
                if (!guest && mine != null && mine.Key != key)
                    throw new InvalidOperationException("你已经有总部，不需要重新认领");
                if (existing != null && existing.Owner != seat)
                    throw new InvalidOperationException("这是其他玩家的总部，请选择另一栋楼");
                float partial = Convert.ToSingle(Read(__instance, "_currPartialValue"));
                bool horizontal = (bool)Invoke(__instance, "CanBeHorizontallyAdapted", new[] { building });
                _controller = __instance;
                _selecting = true;
                _pendingKey = key;
                _accepted = false;
                _requestRosterGeneration = _rosterGeneration;
                _claimRosterSeen = false;
                _claimBaseline = existing == null ? null : new NetBases.SaveData
                    { Owner = existing.Owner, Alive = existing.Alive, FallenDay = existing.FallenDay };
                _request = SendClaim(building, partial, horizontal);
                _pending = _request != 0;
                if (!_pending) throw new InvalidOperationException("总部请求没有发出，请检查联机连接");
                if (!guest)
                {
                    mine = NetBases.Of(seat);
                    _accepted = mine != null && mine.Key == _pendingKey;
                }
                NetPatches.PushNotice(guest ? "正在等待房主确认总部" : "正在完成总部重建");
            }
            catch (Exception e)
            {
                _pending = _accepted = false;
                ReportFailure(Detail(e));
                ModPackLog.Warn("guest HQ confirm: " + Detail(e));
            }
            return false;
        }

        public static void OnResult(ushort request, bool accepted, string detail)
        {
            if (!_pending || request != _request) return;
            if (_accepted) return;
            _accepted = accepted;
            if (accepted)
            {
                ClearFailureFor(FailureStage.Confirmation);
            }
            if (!accepted)
            {
                _pending = false;
                _requestRosterGeneration = -1; _claimBaseline = null; _claimRosterSeen = false;
                ReportFailure(detail);
            }
        }

        private static bool ClaimInvalidated(bool guest, string seat, NetBases.Base mine)
        {
            if (mine != null && mine.Key == _pendingKey) return false;
            if (!guest) return true;
            if (_rosterGeneration <= _requestRosterGeneration) return false;
            if (_claimRosterSeen) return true;
            NetBases.Base record = NetBases.Find(_pendingKey);
            if (record == null || record.Alive && record.Owner == seat) return false;
            // A queued pre-claim roster can overtake the control ACK. Only a changed
            // terminal record proves loss before this claim's live roster is observed.
            return _claimBaseline == null || record.Owner != _claimBaseline.Owner
                || record.Alive != _claimBaseline.Alive || record.FallenDay != _claimBaseline.FallenDay;
        }

        private static void InvalidateAcceptedClaim()
        {
            bool hadSelection = _selecting;
            bool restoreNative = hadSelection || _presentationCaptured;
            ++_generation;
            ClearFailure();
            _selectionRequested = _pending = _accepted = _selecting = false;
            _request = 0;
            _pendingKey = _selectionHomeKey = "";
            _requestRosterGeneration = -1; _claimBaseline = null; _claimRosterSeen = false;
            _awaitingSelectionRetry = true;
            _retryAt = 0f;
            _basesDirty = true;

            if (restoreNative && NativeMount.Alive(_controller))
            {
                if (hadSelection)
                {
                    try { Invoke(_controller, "OnSelectionDenied", new object[0]); }
                    catch (Exception e) { ModPackLog.Warn("guest HQ invalidation: " + Detail(e)); }
                }
                CancelNative();
            }
            else if (_presentationCaptured) RestorePresentation();

            ShowFailure("房主确认总部时，这处总部已失效或归属已经改变。请重新选择总部。",
                FailureStage.Confirmation);
            ModPackLog.Info("HQ claim invalidated by authoritative roster update");
        }

        private static bool CompleteNative(NetBases.Base mine)
        {
            try
            {
                if (!NativeMount.Alive(_controller))
                    _controller = GameBridge.Resolve("Controllers.HqSetterController");
                if (!NativeMount.Alive(_controller))
                    throw new InvalidOperationException("总部选择界面尚未就绪");
                Write(_controller, "_selectedBuilding", mine.Structure);
                Write(_controller, "_currPartialValue", mine.Partial);
                _completing = true;
                // Keep the native cleanup, camera and keyboard changes. AdaptPrefix
                // suppresses its repeated local conversion: the host already did it.
                Invoke(_controller, "OnSelectionConfirmed", new object[0]);
                _presentationCaptured = false;
                _fogController = null;
                _completionAttempts = 0;
                return true;
            }
            catch (Exception e)
            {
                ModPackLog.Warn("guest HQ completion: " + Detail(e));
                _completionAttempts++;
                _retryAt = Time.unscaledTime + 1f;
                if (_completionAttempts == 10)
                    ShowFailure("房主已确认总部，但本机界面尚未切回游戏。点击重试继续完成，不会再次创建总部。", FailureStage.Completion);
                return false;
            }
            finally { _completing = false; }
        }

        private static void ReportFailure(string detail)
        {
            ShowFailure(detail, FailureStage.Confirmation);
        }

        private static void ShowFailure(string detail, FailureStage stage)
        {
            string message = string.IsNullOrEmpty(detail) ? "总部暂时没有准备好，请重试。" : detail;
            int generation = _generation;
            object notice = _failureNotice = new object();
            _failureStage = stage;
            Func<bool> current = delegate
                { return _generation == generation && ReferenceEquals(_failureNotice, notice); };
            Action retry = delegate { if (current()) RetrySetup(); };
            Action close = delegate { if (current()) CloseFailure(); };
            bool choosing = IsGuest() || _selectionRequested || _awaitingSelectionRetry;
            RecoveryTaskRegistry.Register(RetryAction, choosing ? "重新打开总部选择" : "重试绑定总部",
                choosing ? "重新同步当前房间状态并打开总部选择。" : "重试把当前已确认的总部绑定到本机。", retry);
            ModPackHud.SetStatus(message, 20f);
            NetPatches.PushNotice(message, 8f);
            if (DecisionPanel.ShowMessage(message, "总部未就绪", choosing ? "重新选择" : "重试绑定",
                retry, null, null, current)) return;
            object canvas = NativeMount.Alive(_controller) ? Read(_controller, "_hqSelectionCanvas") : null;
            if (DecisionPanel.ShowRecovery(canvas, message, retry, close))
                _failureCanvas = canvas;
        }

        private static void RetrySetup()
        {
            ClearFailure();
            if (!IsGuest() && !_selectionRequested && !_awaitingSelectionRetry)
            {
                _homeAttempts = 0; _retryAt = 0f;
                SyncLocalHome();
                return;
            }
            if (IsGuest() && (!_worldReady || !_rosterSeen)) return;
            _selectAttempts = _mirrorAttempts = _completionAttempts = _homeAttempts = 0;
            _retryAt = 0f;
            _basesDirty = true;
            if (_pending && _accepted) { Tick(); return; }
            if ((_selecting || _presentationCaptured) && NativeMount.Alive(_controller)) CancelNative();
            _selecting = _pending = _accepted = false;
            _request = 0; _pendingKey = "";
            BeginSelection();
            Tick();
        }

        private static void CloseFailure()
        {
            if (NativeMount.Alive(_failureCanvas))
            {
                try { TryCall(_failureCanvas, "Clear"); }
                catch (Exception e) { ModPackLog.VerboseInfo("guest HQ recovery close: " + Detail(e)); }
            }
            _failureCanvas = null;
            // A rejected confirmation must release the native popup pause and selection lock.
            if (_selecting && !_pending && NativeMount.Alive(_controller))
            {
                try { Invoke(_controller, "OnSelectionDenied", new object[0]); }
                catch (Exception e) { ModPackLog.Warn("guest HQ selection resume: " + Detail(e)); }
            }
        }

        private static void ClearFailureFor(FailureStage stage)
        {
            if (_failureStage != stage) return;
            ClearFailure();
            // Other HQ stages can recover while a remote mirror is still exhausted.
            if (stage != FailureStage.Mirror && _basesDirty && _mirrorAttempts >= 10)
                ShowFailure(MirrorFailure, FailureStage.Mirror);
        }

        private static void ClearFailure()
        {
            _failureNotice = null;
            _failureStage = FailureStage.None;
            if (NativeMount.Alive(_failureCanvas))
            {
                try { TryCall(_failureCanvas, "Clear"); }
                catch (Exception e) { ModPackLog.VerboseInfo("guest HQ recovery close: " + Detail(e)); }
            }
            _failureCanvas = null;
            RecoveryTaskRegistry.Remove(RetryAction);
        }

        private static bool SetHome(object hq, object structure)
        {
            PropertyInfo property = hq == null ? null : hq.GetType().GetProperty("MainHq", Instance);
            if (property == null || !property.CanWrite) return false;
            try
            {
                if (ReferenceEquals(property.GetValue(hq, null), structure)) return true;
                // The authoritative world already created residents and starting supplies.
                FieldInfo first = hq.GetType().GetField("_firstHqWasSet", Instance);
                if (first == null || first.FieldType != typeof(bool)) return false;
                first.SetValue(hq, true);
                property.SetValue(hq, structure, null);
                return ReferenceEquals(property.GetValue(hq, null), structure);
            }
            catch (Exception e) { ModPackLog.Warn("native home binding: " + Detail(e)); return false; }
        }

        private static bool ClearHome(object hq)
        {
            try
            {
                Type type = hq.GetType();
                PropertyInfo local = type.GetProperty("MainHq", Instance);
                PropertyInfo shared = type.GetProperty("MainHeadquarter",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                FieldInfo field = type.GetField("_mainHq", Instance);
                MethodInfo clearShared = shared == null ? null : shared.GetSetMethod(true);
                if (local == null || field == null || clearShared == null) return false;
                if (_homeKey.Length == 0 && local.GetValue(hq, null) == null
                    && shared.GetValue(null, null) == null) return true;

                Type variables = ReflectionUtil.FindType("BehaviorDesigner.Runtime.GlobalVariables");
                PropertyInfo instance = variables == null ? null : variables.GetProperty("Instance",
                    BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy);
                object globals = instance == null ? null : instance.GetValue(null, null);
                MethodInfo set = variables == null ? null : variables.GetMethod("SetVariableValue",
                    Instance, null, new[] { typeof(string), typeof(object) }, null);
                if (globals == null || set == null) return false;

                // MainHq's setter rejects null and TryResetHq can choose another player's HQ.
                field.SetValue(hq, null);
                clearShared.Invoke(null, new object[] { null });
                set.Invoke(globals, new object[] { "Hq", null });
                set.Invoke(globals, new object[] { "HqEntrancePosition", new Vector3() });
                return local.GetValue(hq, null) == null && shared.GetValue(null, null) == null;
            }
            catch (Exception e) { ModPackLog.Warn("native home clear: " + Detail(e)); return false; }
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
                SetKeyboard(_controller, "Controllers.GameKeysController");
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
            object active = RefCache.Field(camera, "Active", false)?.GetValue(null);
            _fogController = GameBridge.Member(active, "VolumetricFogPosT");
            object enabled = GameBridge.Member(_fogController, "enabled");
            _fogEnabled = enabled == null || Convert.ToBoolean(enabled);
            // Newer builds also hide a separate fog volume during HQ selection.
            _fogVolumeHidden = GameBridge.Member(Read(_controller, "_fogOfWarVolume"), "_hidden") as bool?;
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
                if (_fogVolumeHidden.HasValue)
                    TryCall(Read(_controller, "_fogOfWarVolume"), "SetHidden", _fogVolumeHidden.Value);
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

        private static void TryCall(object target, string name, params object[] args)
        {
            MethodInfo method = target == null ? null : target.GetType().GetMethod(name, Instance);
            if (method == null) return;
            // UnpauseGameplay gained an optional playPauseSound argument in 0.26.12.15.
            ParameterInfo[] parameters = method.GetParameters();
            if (args.Length == 0 && parameters.Length == 1 && parameters[0].HasDefaultValue)
                args = new[] { parameters[0].DefaultValue };
            method.Invoke(target, args);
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
