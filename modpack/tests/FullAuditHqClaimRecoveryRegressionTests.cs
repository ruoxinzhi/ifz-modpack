using System;
using System.Collections.Generic;
using System.Reflection;
using IFZ.ModPack;
using UnityEngine;

internal static class FullAuditHqClaimRecoveryRegressionTests
{
    private sealed class PopupButtonSettings
    {
        public string Text;
        public Action Click;
        public void SetText(string value) { Text = value; }
        public void SetAction(Action value) { Click = value; }
    }
    private sealed class GameKeysController { }
    private sealed class SelectionKeysController { }
    private static class CursorsManager
    {
        public static int DefaultSelections;
        public static void SelectDefaultCursor() { DefaultSelections++; }
    }
    private const BindingFlags Hidden = BindingFlags.Static | BindingFlags.NonPublic;

    private abstract class PauseController
    {
        public int PopupUnpauses, GameplayUnpauses;
        public void UnpausePopup() { PopupUnpauses++; }
    }
    private sealed class PreviousPause : PauseController
    {
        public void UnpauseGameplay() { GameplayUnpauses++; }
    }
    private sealed class CurrentPause : PauseController
    {
        public void UnpauseGameplay(bool playPauseSound = true) { GameplayUnpauses++; }
    }
    private sealed class FogVolume
    {
        private bool _hidden;
        public bool Hidden => _hidden;
        public void SetHidden(bool hidden) { _hidden = hidden; }
    }

    private sealed class TimeSpeedSetter
    {
        public PauseController PauseController = new CurrentPause();
        public int TimeUnlocks;
        public void UnblockTimeChanging() { TimeUnlocks++; }
    }

    private sealed class BuildingEntry
    {
        public int Unblocks;
        public void UnblockSelecting() { Unblocks++; }
    }

    private sealed class BuildingsController
    {
        public List<BuildingEntry> Buildings { get; } = new List<BuildingEntry>
            { new BuildingEntry(), new BuildingEntry() };
    }

    private sealed class GameplayUiManager
    {
        public int Unblocks, Shows;
        public void UnblockElements() { Unblocks++; }
        public void TryToShowElements() { Shows++; }
    }

    private sealed class KeyboardControllersManager
    {
        public Type Current;
        public void SetKeyboardController<T>() { Current = typeof(T); }
    }

    private sealed class SelectionCanvas : UnityEngine.Object
    {
        public string Text;
        public PopupButtonSettings Retry, Close;
        public int Clears;
        public void Setup(string text, PopupButtonSettings retry, PopupButtonSettings close)
        { Text = text; Retry = retry; Close = close; }
        public void Clear() { Clears++; Text = null; Retry = Close = null; }
    }

    private sealed class ClaimBuilding : UnityEngine.Object
    {
        public string Id;
        public int LocalAdaptations;
        public string GetId() { return Id; }
        public bool IsHq { get { return true; } }
        public void AdaptImmediately()
        { if (NetHeadquarters.AdaptPrefix()) LocalAdaptations++; }
    }

    private sealed class Picker : UnityEngine.Object
    {
        public object _selectedBuilding;
        public float _currPartialValue = .65f;
        public readonly BuildingsController _buildingsController = new BuildingsController();
        public readonly TimeSpeedSetter _timeSpeedSetter = new TimeSpeedSetter();
        public FogVolume _fogOfWarVolume = new FogVolume();
        public readonly GameplayUiManager _gameplayUiManager = new GameplayUiManager();
        public readonly KeyboardControllersManager _keyboardControllersManager = new KeyboardControllersManager();
        public readonly SelectionCanvas _hqSelectionCanvas = new SelectionCanvas();
        private UnityEngine.Object _startAntiFog = new UnityEngine.Object();
        private bool _isStartedFogGenerated = true;
        public bool IsSelecting { get; private set; }
        public bool IsShowPopup { get; private set; }
        public int Prepared, Started, Confirmed, Denied, VisualsCleared;
        public void HandleOnMapGenerated(object unused)
        {
            Prepared++;
            Cameras.GameCamera.Active.VolumetricFogPosT.enabled = false;
            _fogOfWarVolume?.SetHidden(true);
        }
        public void HandleGameStarted(object unused) { Started++; IsSelecting = true; }
        public bool CanBeHorizontallyAdapted(object building) { return false; }
        public void OnSelectionConfirmed() { Confirmed++; IsSelecting = IsShowPopup = false; }
        public void OnSelectionDenied()
        { Denied++; IsShowPopup = false; VisualsCleared++; }
        public bool FogAlive { get { return _startAntiFog != null; } }
        public bool FogGenerated { get { return _isStartedFogGenerated; } }
    }

    private sealed class Fixture : IDisposable
    {
        private readonly Func<bool> _oldGuest = NetHeadquarters.GuestMode;
        private readonly Func<bool> _oldHost = NetHeadquarters.HostMode;
        private readonly Func<string> _oldSeat = NetHeadquarters.MySeat;
        private readonly Func<object, float, bool, ushort> _oldClaim = NetHeadquarters.SendClaim;
        private readonly List<NetBases.SaveData> _oldBases = NetBases.Export();
        private readonly float _oldTime = UnityEngine.Time.unscaledTime;
        private readonly bool _oldFog = Cameras.GameCamera.Active.VolumetricFogPosT.enabled;
        private readonly Dictionary<string, Type> _typeCache;
        private readonly Dictionary<string, Type> _oldTypes;
        private readonly object _oldAssemblyCount;
        private readonly Dictionary<FieldInfo, object> _popupBindings = new Dictionary<FieldInfo, object>();
        private int _nextRequest = 400;
        public readonly Picker Picker = new Picker();
        public ClaimBuilding Building;
        public int SentClaims;

        public Fixture(string existingHome = null)
        {
            NetHeadquarters.Reset(); NetBases.Reset();
            _typeCache = (Dictionary<string, Type>)typeof(ReflectionUtil).GetField("Resolved", Hidden).GetValue(null);
            _oldTypes = new Dictionary<string, Type>(_typeCache);
            _oldAssemblyCount = typeof(ReflectionUtil).GetField("_assemblyCount", Hidden).GetValue(null);
            typeof(ReflectionUtil).GetField("_assemblyCount", Hidden).SetValue(null, AppDomain.CurrentDomain.GetAssemblies().Length);
            _typeCache["Controllers.GameKeysController"] = typeof(GameKeysController);
            _typeCache["Cameras.GameCamera"] = typeof(Cameras.GameCamera);
            _typeCache["GameInput.CursorsManager"] = typeof(CursorsManager);
            _typeCache["Controllers.HqSelectionKeyboardController"] = typeof(SelectionKeysController);
            foreach (string name in new[] { "_popup", "_settingsType", "_bindRetryAt", "_bindFailures" })
            { FieldInfo field = typeof(DecisionPanel).GetField(name, Hidden); _popupBindings[field] = field.GetValue(null); }
            typeof(DecisionPanel).GetField("_popup", Hidden).SetValue(null, null);
            typeof(DecisionPanel).GetField("_settingsType", Hidden).SetValue(null, typeof(PopupButtonSettings));
            typeof(DecisionPanel).GetField("_bindFailures", Hidden).SetValue(null, 3);
            typeof(DecisionPanel).GetField("_bindRetryAt", Hidden).SetValue(null, float.MaxValue);
            NetHeadquarters.GuestMode = delegate { return true; };
            NetHeadquarters.HostMode = delegate { return false; };
            NetHeadquarters.MySeat = delegate { return "p1"; };
            typeof(NetHeadquarters).GetField("_controller", Hidden).SetValue(null, Picker);
            NetHeadquarters.WorldReady();
            if (existingHome != null)
                NetBases.Register(existingHome, "p1", 10f, 20f, new ClaimBuilding { Id = existingHome });
            NetHeadquarters.RosterReceived();
            NetHeadquarters.SendClaim = delegate
            { SentClaims++; return (ushort)++_nextRequest; };
            UnityEngine.Time.unscaledTime = 100f;
        }

        public ushort BeginClaim(string key)
        {
            Building = new ClaimBuilding { Id = key }; Picker._selectedBuilding = Building;
            if (!NetHeadquarters.BeginSelection()) throw new InvalidOperationException("HQ selection did not open");
            if (NetHeadquarters.ConfirmPrefix(Picker)) throw new InvalidOperationException("HQ claim escaped the host request path");
            if (!NetHeadquarters.Pending) throw new InvalidOperationException("HQ request did not remain pending");
            return (ushort)typeof(NetHeadquarters).GetField("_request", Hidden).GetValue(null);
        }

        public void Roster(string key, string owner, object structure)
        {
            NetBases.Reset();
            if (key != null) NetBases.Register(key, owner, 30f, 40f, structure);
            NetHeadquarters.RosterReceived();
        }

        public void Tick()
        { UnityEngine.Time.unscaledTime += 1f; NetHeadquarters.Tick(); }

        public void Dispose()
        {
            NetHeadquarters.Reset(); NetBases.Import(_oldBases);
            Cameras.GameCamera.Active.VolumetricFogPosT.enabled = _oldFog;
            NetHeadquarters.GuestMode = _oldGuest; NetHeadquarters.HostMode = _oldHost;
            NetHeadquarters.MySeat = _oldSeat; NetHeadquarters.SendClaim = _oldClaim;
            UnityEngine.Time.unscaledTime = _oldTime;
            CursorsManager.DefaultSelections = 0;
            foreach (var saved in _popupBindings) saved.Key.SetValue(null, saved.Value);
            _typeCache.Clear(); foreach (var saved in _oldTypes) _typeCache[saved.Key] = saved.Value;
            typeof(ReflectionUtil).GetField("_assemblyCount", Hidden).SetValue(null, _oldAssemblyCount);
        }
    }

    public static void Run(Action<string, bool, string> check)
    {
        SuccessfulRosterBeforeAck(check);
        AckBeforeLateRoster(check);
        MissingMirrorWaits(check);
        DestroyedMirrorWaits(check);
        PreRequestRosterWaits(check);
        PreRequestRetiredTargetWaits(check);
        InvalidatedBeforeAck(check);
        InvalidatedSelectionStaysClosed(check);
        HostLocalInvalidationRetry(check);
        InvalidatedTarget(check, "fallen", null, false);
        InvalidatedTarget(check, "owner changed", "p2", false);
        InvalidatedTarget(check, "another HQ replaced it", "p1", true);
        RejectionDuplicateAndRetry(check);
        StaleAckCannotTouchNewRequest(check);
        SceneResetRejectsLateAck(check);
        CancelPresentation(check);
    }

    private static void SuccessfulRosterBeforeAck(Action<string, bool, string> check)
    {
        using (var f = new Fixture())
        {
            ushort request = f.BeginClaim("hq-roster-before-ack");
            f.Roster("hq-roster-before-ack", "p1", f.Building);
            NetHeadquarters.OnResult(request, true, "claimed"); f.Tick(); f.Tick();
            check("HQ claim: an authoritative roster that arrives before its success ACK completes the native selection once",
                f.Picker.Confirmed == 1 && f.Building.LocalAdaptations == 0
                    && !NetHeadquarters.Pending && !NetHeadquarters.Selecting, State(f, request));
        }
    }

    private static void AckBeforeLateRoster(Action<string, bool, string> check)
    {
        using (var f = new Fixture())
        {
            ushort request = f.BeginClaim("hq-ack-before-roster");
            NetHeadquarters.OnResult(request, true, "claimed"); f.Tick(); f.Tick();
            bool waited = NetHeadquarters.Pending && NetHeadquarters.Selecting
                && f.Picker.Denied == 0 && f.Picker.Confirmed == 0;
            f.Roster("hq-ack-before-roster", "p1", f.Building); f.Tick();
            check("HQ claim: a success ACK arriving before the matching roster waits for that roster, then completes",
                waited && f.Picker.Confirmed == 1 && !NetHeadquarters.Pending
                    && !NetHeadquarters.Selecting, State(f, request));
        }
    }

    private static void MissingMirrorWaits(Action<string, bool, string> check)
    {
        using (var f = new Fixture())
        {
            ushort request = f.BeginClaim("hq-delayed-mirror");
            NetHeadquarters.OnResult(request, true, "claimed");
            f.Roster("hq-delayed-mirror", "p1", null); f.Tick();
            bool waited = NetHeadquarters.Pending && NetHeadquarters.Selecting
                && f.Picker.Denied == 0 && f.Picker.Confirmed == 0;
            f.Roster("hq-delayed-mirror", "p1", f.Building); f.Tick();
            check("HQ claim: a matching authoritative base with a temporarily missing native mirror stays pending until the mirror binds",
                waited && f.Picker.Confirmed == 1 && !NetHeadquarters.Pending, State(f, request));
        }
    }

    private static void PreRequestRosterWaits(Action<string, bool, string> check)
    {
        using (var f = new Fixture("hq-old-before-request"))
        {
            ushort request = f.BeginClaim("hq-new-after-request");
            f.Roster("hq-old-before-request", "p1", new ClaimBuilding { Id = "hq-old-before-request" });
            NetHeadquarters.OnResult(request, true, "claimed"); f.Tick();
            bool waited = NetHeadquarters.Pending && NetHeadquarters.Selecting && f.Picker.Denied == 0;
            f.Roster("hq-new-after-request", "p1", f.Building); f.Tick();
            check("HQ claim: a stale in-flight roster cannot invalidate the acknowledged claim before its own roster arrives",
                waited && f.Picker.Confirmed == 1 && !NetHeadquarters.Pending, State(f, request));
        }
    }

    private static void DestroyedMirrorWaits(Action<string, bool, string> check)
    {
        using (var f = new Fixture())
        {
            ushort request = f.BeginClaim("hq-dead-native-mirror");
            f.Roster("hq-dead-native-mirror", "p1", f.Building);
            UnityEngine.Object.Destroy(f.Building); NetHeadquarters.OnResult(request, true, "claimed"); f.Tick();
            bool waited = NetHeadquarters.Pending && f.Picker.Confirmed == 0;
            f.Building = new ClaimBuilding { Id = "hq-dead-native-mirror" };
            f.Roster("hq-dead-native-mirror", "p1", f.Building); f.Tick();
            check("HQ claim: a destroyed Unity mirror cannot finish selection and a replacement mirror can",
                waited && f.Picker.Confirmed == 1 && !NetHeadquarters.Pending, State(f, request));
        }
    }

    private static void PreRequestRetiredTargetWaits(Action<string, bool, string> check)
    {
        using (var f = new Fixture())
        {
            string key = "hq-reclaim-retired-site";
            NetBases.Register(key, "p1", 10, 20, new ClaimBuilding { Id = key }); NetBases.Fallen(key, 1);
            NetHeadquarters.RosterReceived();
            ushort request = f.BeginClaim(key);
            NetHeadquarters.RosterReceived(); NetHeadquarters.OnResult(request, true, "claimed"); f.Tick();
            bool waited = NetHeadquarters.Pending && NetHeadquarters.Selecting && f.Picker.Denied == 0;
            f.Roster(key, "p1", f.Building); f.Tick();
            check("HQ claim: an unchanged retired target in a stale roster does not reject its successful reclaim",
                waited && f.Picker.Confirmed == 1 && !NetHeadquarters.Pending, State(f, request));
        }
    }

    private static void InvalidatedBeforeAck(Action<string, bool, string> check)
    {
        foreach (string reason in new[] { "fallen", "transferred", "replaced" })
            using (var f = new Fixture())
            {
                string key = "hq-invalid-before-ack-" + reason; ushort request = f.BeginClaim(key);
                f.Roster(key, "p1", f.Building);
                if (reason == "fallen") NetBases.Fallen(key, 2);
                else if (reason == "transferred") NetBases.Find(key).Owner = "p2";
                else NetBases.Register("hq-replacement", "p1", 50, 60, new ClaimBuilding { Id = "hq-replacement" });
                NetHeadquarters.RosterReceived();
                NetHeadquarters.OnResult(request, true, "claimed"); f.Tick();
                check("HQ claim: " + reason + " roster received before the success ACK releases the obsolete request",
                    !NetHeadquarters.Pending && !NetHeadquarters.Selecting && f.Picker.Denied == 1
                        && f.Picker.Confirmed == 0 && f.Picker._hqSelectionCanvas.Retry != null, State(f, request));
            }
    }

    private static void InvalidatedSelectionStaysClosed(Action<string, bool, string> check)
    {
        using (var f = new Fixture())
        {
            ushort request = f.BeginClaim("hq-stays-closed"); NetHeadquarters.OnResult(request, true, "claimed");
            f.Roster("hq-stays-closed", "p1", f.Building); NetBases.Fallen("hq-stays-closed", 2); NetHeadquarters.RosterReceived();
            f.Tick(); int opened = f.Picker.Started;
            Action retry = f.Picker._hqSelectionCanvas.Retry == null ? null : f.Picker._hqSelectionCanvas.Retry.Click;
            Action close = f.Picker._hqSelectionCanvas.Close == null ? null : f.Picker._hqSelectionCanvas.Close.Click;
            f.Tick(); f.Tick();
            check("HQ claim: invalidation recovery does not immediately reopen the native picker on the next frame",
                !NetHeadquarters.Selecting && !f.Picker.IsSelecting && f.Picker.Started == opened, State(f, request));
            if (close != null) close(); f.Tick(); f.Tick();
            bool remainedClosed = !NetHeadquarters.Selecting && f.Picker.Started == opened;
            if (retry != null) retry();
            check("HQ claim: closing the recovery keeps gameplay unlocked and the explicit retry opens one fresh picker",
                remainedClosed && NetHeadquarters.Selecting && f.Picker.Started == opened + 1 && !NetHeadquarters.Pending, State(f, request));
        }
    }

    private static void HostLocalInvalidationRetry(Action<string, bool, string> check)
    {
        using (var f = new Fixture())
        {
            NetHeadquarters.GuestMode = () => false; NetHeadquarters.HostMode = () => true;
            typeof(NetHeadquarters).GetField("_homeTracked", Hidden).SetValue(null, true);
            NetHeadquarters.SendClaim = delegate(object building, float partial, bool horizontal)
            { NetBases.Register(NetHeadquarters.Key(building), "p1", 10, 20, building); return 701; };
            ushort request = f.BeginClaim("hq-host-rebuild-lost"); NetBases.Fallen("hq-host-rebuild-lost", 4); f.Tick();
            bool released = !NetHeadquarters.Pending && !NetHeadquarters.Selecting && f.Picker.Denied == 1;
            Action retry = f.Picker._hqSelectionCanvas.Retry == null ? null : f.Picker._hqSelectionCanvas.Retry.Click;
            if (retry != null) retry();
            check("HQ claim: host local rebuild invalidation needs no remote roster and its retry reopens selection",
                released && retry != null && NetHeadquarters.Selecting && f.Picker.Started == 2 && !NetHeadquarters.Pending, State(f, request));
        }
    }

    private static void InvalidatedTarget(Action<string, bool, string> check,
        string name, string newOwner, bool replacement)
    {
        using (var f = new Fixture(replacement ? "hq-old-home" : null))
        {
            string key = "hq-invalidated-" + name.Replace(' ', '-');
            ushort request = f.BeginClaim(key); NetHeadquarters.OnResult(request, true, "claimed");
            if (name == "fallen")
            {
                f.Roster(key, "p1", f.Building); NetBases.Fallen(key, 3);
                NetHeadquarters.RosterReceived();
            }
            else if (replacement)
            {
                f.Roster(key, "p1", f.Building);
                NetBases.Register("hq-other-authoritative-home", "p1", 50, 60, new ClaimBuilding { Id = "hq-other-authoritative-home" });
                NetHeadquarters.RosterReceived();
            }
            else f.Roster(key, newOwner, f.Building);
            f.Tick();
            bool released = !NetHeadquarters.Pending && !NetHeadquarters.Selecting
                && !f.Picker.IsSelecting && !f.Picker.IsShowPopup;
            bool nativeRestored = f.Picker.Denied == 1 && f.Picker.VisualsCleared == 1
                && f.Picker._timeSpeedSetter.PauseController.PopupUnpauses > 0
                && f.Picker._timeSpeedSetter.PauseController.GameplayUnpauses > 0
                && f.Picker._timeSpeedSetter.TimeUnlocks > 0
                && f.Picker._gameplayUiManager.Unblocks > 0 && f.Picker._gameplayUiManager.Shows > 0
                && f.Picker._buildingsController.Buildings.TrueForAll(x => x.Unblocks > 0)
                && f.Picker._keyboardControllersManager.Current == typeof(GameKeysController)
                && CursorsManager.DefaultSelections > 0
                && !f.Picker.FogAlive && !f.Picker.FogGenerated;
            bool retryAvailable = f.Picker._hqSelectionCanvas.Retry != null
                && f.Picker._hqSelectionCanvas.Retry.Click != null
                && f.Picker._hqSelectionCanvas.Close != null
                && f.Picker._hqSelectionCanvas.Close.Click != null;
            check("HQ claim: " + name + " invalidates the accepted request, restores native picker state, and offers recovery",
                released && nativeRestored && retryAvailable, State(f, request)
                    + " denied=" + f.Picker.Denied + " gameplay-unpauses="
                    + f.Picker._timeSpeedSetter.PauseController.GameplayUnpauses
                    + " keyboard=" + f.Picker._keyboardControllersManager.Current + " retry=" + retryAvailable);
        }
    }

    private static void RejectionDuplicateAndRetry(Action<string, bool, string> check)
    {
        using (var f = new Fixture())
        {
            ushort first = f.BeginClaim("hq-rejected-claim");
            NetHeadquarters.OnResult(first, false, "occupied");
            NetHeadquarters.OnResult(first, true, "late duplicate success");
            bool rejected = !NetHeadquarters.Pending && NetHeadquarters.Selecting && f.Picker.Confirmed == 0;
            PopupButtonSettings retry = f.Picker._hqSelectionCanvas.Retry;
            if (retry != null && retry.Click != null) retry.Click();
            f.Picker._selectedBuilding = new ClaimBuilding { Id = "hq-retry-after-rejection" };
            bool newRequest = !NetHeadquarters.ConfirmPrefix(f.Picker) && NetHeadquarters.Pending;
            ushort second = (ushort)typeof(NetHeadquarters).GetField("_request", Hidden).GetValue(null);
            check("HQ claim: rejection and duplicate ACK cannot complete the old target, while retry creates a distinct request",
                rejected && newRequest && first != second && f.Picker.Confirmed == 0,
                "first=" + first + " second=" + second + " pending=" + NetHeadquarters.Pending);
        }
    }

    private static void StaleAckCannotTouchNewRequest(Action<string, bool, string> check)
    {
        using (var f = new Fixture())
        {
            ushort oldRequest = f.BeginClaim("hq-request-before-invalidation");
            NetHeadquarters.OnResult(oldRequest, true, "claimed");
            f.Roster("hq-request-before-invalidation", "p1", f.Building);
            NetBases.Register("hq-replaced-before-completion", "p1", 50, 60, new ClaimBuilding { Id = "hq-replaced-before-completion" });
            NetHeadquarters.RosterReceived();
            f.Tick();
            Action staleRetry = f.Picker._hqSelectionCanvas.Retry == null
                ? null : f.Picker._hqSelectionCanvas.Retry.Click;
            PopupButtonSettings staleClose = f.Picker._hqSelectionCanvas.Close;
            if (staleRetry == null || staleClose == null)
            {
                check("HQ claim: invalidation exposes retry and close callbacks that can be tested", false,
                    "retry=" + (staleRetry != null) + " close=" + (staleClose != null));
                return;
            }
            staleRetry();
            f.Picker._selectedBuilding = new ClaimBuilding { Id = "hq-new-request" };
            NetHeadquarters.ConfirmPrefix(f.Picker);
            ushort newRequest = (ushort)typeof(NetHeadquarters).GetField("_request", Hidden).GetValue(null);
            NetHeadquarters.OnResult(oldRequest, true, "late old ACK");
            bool isolated = NetHeadquarters.Pending && newRequest != oldRequest
                && (ushort)typeof(NetHeadquarters).GetField("_request", Hidden).GetValue(null) == newRequest
                && f.Picker.Confirmed == 0;
            staleClose.Click();
            check("HQ claim: late ACK and stale failure callbacks from an invalidated request cannot alter the replacement request",
                isolated && NetHeadquarters.Pending && f.Picker.IsSelecting,
                "old=" + oldRequest + " new=" + newRequest + " pending=" + NetHeadquarters.Pending);
        }
    }

    private static void SceneResetRejectsLateAck(Action<string, bool, string> check)
    {
        using (var f = new Fixture())
        {
            ushort request = f.BeginClaim("hq-scene-reset"); NetHeadquarters.Reset();
            NetHeadquarters.OnResult(request, true, "late ACK after scene reset");
            check("HQ claim: scene reset releases the native selection and ignores the old room ACK",
                !NetHeadquarters.Pending && !NetHeadquarters.Selecting
                    && !f.Picker.IsSelecting && !f.Picker.IsShowPopup
                    && f.Picker._timeSpeedSetter.PauseController.GameplayUnpauses > 0
                    && f.Picker._keyboardControllersManager.Current == typeof(GameKeysController)
                    && f.Picker.Confirmed == 0, State(f, request));
        }
    }

    private static void CancelPresentation(Action<string, bool, string> check)
    {
        foreach (string build in new[] { "legacy", "current", "current with fog already hidden" })
        using (var f = new Fixture())
        {
            bool hidden = build.EndsWith("already hidden", StringComparison.Ordinal);
            var picker = f.Picker;
            if (build == "legacy")
            {
                picker._timeSpeedSetter.PauseController = new PreviousPause();
                picker._fogOfWarVolume = null;
            }
            else picker._fogOfWarVolume.SetHidden(hidden);
            Cameras.GameCamera.Active.VolumetricFogPosT.enabled = !hidden;
            ushort request = f.BeginClaim("hq-cancel-presentation");
            bool selecting = picker._keyboardControllersManager.Current == typeof(SelectionKeysController)
                && !Cameras.GameCamera.Active.VolumetricFogPosT.enabled;
            NetHeadquarters.Reset();
            check("HQ claim: cancelling restores keyboard and both fog states on " + build,
                selecting && picker._keyboardControllersManager.Current == typeof(GameKeysController)
                && picker._timeSpeedSetter.PauseController.GameplayUnpauses == 1
                && picker._gameplayUiManager.Shows == 1 && !picker.FogAlive
                && Cameras.GameCamera.Active.VolumetricFogPosT.enabled == !hidden
                && (picker._fogOfWarVolume == null || picker._fogOfWarVolume.Hidden == hidden),
                State(f, request) + " unpause=" + picker._timeSpeedSetter.PauseController.GameplayUnpauses
                + " keyboard=" + picker._keyboardControllersManager.Current
                + " fog=" + Cameras.GameCamera.Active.VolumetricFogPosT.enabled + " volumeHidden=" + picker._fogOfWarVolume?.Hidden);
        }
    }

    private static string State(Fixture f, ushort request)
    {
        return "request=" + request + " accepted="
            + typeof(NetHeadquarters).GetField("_accepted", Hidden).GetValue(null)
            + " pending=" + NetHeadquarters.Pending + " selecting=" + NetHeadquarters.Selecting
            + " pickerSelecting=" + f.Picker.IsSelecting + " completed=" + f.Picker.Confirmed;
    }
}
