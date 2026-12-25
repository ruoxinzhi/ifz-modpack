using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using UnityEngine;

namespace IFZ.ModPack
{
    /// <summary>One selectable answer in a decision prompt.</summary>
    public sealed class DecisionOption
    {
        public string Label;
        public string Detail;
        public Action Resolve;
        /// <summary>Runs after a successful selection is cleared and before the next decision opens.</summary>
        public Action OnResolved;
        public bool Enabled = true;
    }

    /// <summary>
    /// A prompt owned by a gameplay layer. The panel never pauses the game; if the player
    /// ignores it past ExpiresOnDay the owner's OnExpire runs (faction demands default to
    /// "refused"), so an unanswered question still has a consequence.
    /// </summary>
    public sealed class Decision
    {
        public string Id;
        public string Title;
        public string Body;
        public List<DecisionOption> Options = new List<DecisionOption>();
        public int ExpiresOnDay = -1;
        /// <summary>Optional plain-language footer. Null keeps the default hint.</summary>
        public string Hint;
        public Action OnExpire;
        /// <summary>Release pending owner state when an unavailable window is dismissed.</summary>
        public Action OnCancel;
    }

    /// <summary>
    /// Queued decisions rendered by the game's own popup and buttons. An unanswered
    /// decision keeps its owner's expiry rule; a failed native window exposes recovery
    /// without interpreting the failure as a player's answer.
    /// </summary>
    public static class DecisionPanel
    {
        // Only explicitly player-facing rejection messages may be displayed verbatim.
        internal sealed class Rejected : InvalidOperationException
        {
            internal Rejected(string message) : base(message) { }
        }

        private static readonly List<Decision> Queue = new List<Decision>();
        private static Decision _current;
        private static string _text = "";
        private static string _failure = "";
        private static bool _resolving, _refresh, _retiringViews;
        private static bool _waitingForNative;
        private static int _decisionPage;
        private static int _failedExpiryDay = int.MinValue;
        private static bool _nativeUnavailable, _recoveryShowing;
        private static float _nativeRetryAt;
        private static int _nativeTries;
        private static object _recoveryCanvas;
        private sealed class NativeView
        {
            public object Controller;
            public string Label;
            public bool Decision;
            public MethodInfo Busy;
            public System.Collections.IList Buttons;
            public object FirstButton, CancelButton;
            public NoticeCompletion Notice;
            public LiveActionView Live;
        }
        private sealed class LiveActionView
        {
            public Func<string> Body;
            public Func<List<KeyValuePair<string, Action>>> Actions;
            public Action Back;
            public string Title, Signature;
            public ChoiceContent Content;
            public int Page;
            public float RefreshAt;
        }
        private sealed class ChoiceContent
        {
            public List<string> Details, Labels;
            public int Size;
        }
        private sealed class DeferredView
        {
            public Func<bool> Show;
            public int Attempts;
            public float RetryAt;
            public NoticeCompletion Notice;
            public LiveActionView Live;
        }
        private sealed class NoticeCompletion
        {
            public Action OnOk, OnDiscard, OnDisplayFailure, OnDisplayed;
            public Func<bool> IsCurrent;
            private bool _finished, _displayed;
            public bool Current { get { return !_finished && (IsCurrent == null || IsCurrent()); } }

            public void Displayed()
            {
                if (_displayed || !Current) return;
                _displayed = true;
                RunCleanup(OnDisplayed, "displayed");
            }

            public void Acknowledge()
            {
                if (_finished) return;
                if (!Current) { Discard(); return; }
                _finished = true;
                if (OnOk != null) OnOk();
            }

            public void Discard(bool displayFailed = false)
            {
                if (_finished) return;
                _finished = true;
                if (displayFailed) RunCleanup(OnDisplayFailure, "display failure");
                RunCleanup(OnDiscard, "discard");
            }

            private static void RunCleanup(Action callback, string context)
            {
                try { if (callback != null) callback(); }
                catch (Exception e) { ModPackLog.Warn("native popup " + context + ": " + ModPackLog.Detail(e)); }
            }
        }
        private enum KeyRole { None, Confirm, Cancel }
        private sealed class PopupAction
        {
            public string Label;
            public Action Run;
            public KeyRole Role;
        }
        private static NativeView _view;
        private static LiveActionView _liveActions;
        private static readonly List<DeferredView> Deferred = new List<DeferredView>();
        private const int BodyLines = 10, BodyFontSize = 16;
        private const float BodyWidth = 716f, HeadingWidth = 36f, ActionWidth = 22f;
        private const string RetryAction = "decision-retry", CloseAction = "decision-close";

        public static bool Active
        { get { return _current != null && (!_nativeUnavailable || _recoveryShowing); } }
        internal static bool InputBlocked
        { get { return Active || BindPopup() && NativeBusy(); } }
        internal static bool PresentationReady
        { get { return !_retiringViews && NativeMount.SceneReady(); } }
        public static Decision Current { get { return _current; } }
        public static string Text { get { return _text; } }
        public static int Pending { get { return Queue.Count + (_current != null ? 1 : 0); } }

        public static void Reset()
        {
            NativeView visible = _view;
            DeferredView[] waiting = Deferred.ToArray();
            Deferred.Clear();
            Queue.Clear();
            _current = null;
            _liveActions = null;
            _text = "";
            _failure = "";
            _resolving = _refresh = false;
            _failedExpiryDay = int.MinValue;
            _decisionPage = 0;
            ClearRecovery();
            CloseNative(false);
            _waitingForNative = false;
            if (visible != null && visible.Notice != null) visible.Notice.Discard();
            foreach (DeferredView item in waiting)
                if (item.Notice != null) item.Notice.Discard();
        }

        /// <summary>Retire scene-bound views without answering or deleting gameplay decisions.</summary>
        internal static void OnSceneChanging()
        {
            if (_retiringViews || _view == null && _liveActions == null && Deferred.Count == 0
                && !_nativeUnavailable && !_recoveryShowing && _recoveryCanvas == null) return;
            _retiringViews = true;
            try
            {
                NativeView visible = _view;
                DeferredView[] waiting = Deferred.ToArray();
                Deferred.Clear();
                _liveActions = null;
                CloseNative(false);
                ClearRecovery();
                if (_current != null) _refresh = true;
                if (visible != null)
                {
                    if (visible.Notice != null) visible.Notice.Discard();
                }
                foreach (DeferredView item in waiting)
                    if (item.Notice != null) item.Notice.Discard();
            }
            finally { _retiringViews = false; }
        }

        private static bool StillOwned(NativeView view)
        {
            if (!ReferenceEquals(view.Controller, _popup) || !NativeMount.Alive(view.Controller)) return false;
            if (view.Buttons != null && view.Buttons.Count > 0 && view.FirstButton != null
                && !ReferenceEquals(view.Buttons[0], view.FirstButton)) return false;
            string label = GameBridge.Member(view.Controller, "CurrentContainerLabel") as string;
            return label == null || label == view.Label;
        }

        // EscMenuKeyboardController skips popup input. Dispatch only our explicit cancel button
        // after the native update, so one Escape cannot also close the restored parent.
        public static void PauseKeyboardPostfix(object __instance)
        {
            NativeView view = _view;
            if (view?.CancelButton == null || __instance == null) return;
            try
            {
                if (!Equals(GameBridge.Method(__instance.GetType(), "IsCancelAction", 0)?.Invoke(__instance, null), true)
                    || !ReferenceEquals(view.Controller, GameBridge.Member(__instance, "_decisionPopupController"))
                    || !PresentationReady || !StillOwned(view) || !view.Buttons.Contains(view.CancelButton)
                    || !Equals(view.Busy?.Invoke(view.Controller, null), true)) return;
                // TryCancel clears keyboard bindings after dispatch, including a popup opened by Back.
                object button = GameBridge.Member(view.CancelButton, "button");
                if (!NativeMount.Alive(button) || Equals(GameBridge.Member(button, "isActiveAndEnabled"), false)
                    || Equals(GameBridge.Member(button, "interactable"), false)) return;
                object click = GameBridge.Member(button, "onClick");
                if (click != null) GameBridge.Method(click.GetType(), "Invoke", 0)?.Invoke(click, null);
            }
            catch (Exception e) { ModPackLog.Warn("pause popup cancel: " + ModPackLog.Detail(e)); }
        }

        private static void CloseNative(bool decisionOnly)
        {
            NativeView view = _view;
            if (view == null || decisionOnly && !view.Decision) return;
            _view = null;
            try
            {
                if (!StillOwned(view) || view.Busy != null && !Equals(view.Busy.Invoke(view.Controller, null), true)) return;
                MethodInfo reset = view.Controller.GetType().GetMethod("ResetPopup", Type.EmptyTypes);
                if (reset != null) reset.Invoke(view.Controller, null);
            }
            catch (Exception e) { ModPackLog.VerboseInfo("native popup close: " + ModPackLog.Detail(e)); }
        }

        private static void ObserveNative()
        {
            NativeView view = _view;
            if (view == null) return;
            try
            {
                if (view.Notice != null && !view.Notice.Current)
                {
                    CloseNative(false);
                    view.Notice.Discard();
                    return;
                }
                if (StillOwned(view) && (view.Busy == null || Equals(view.Busy.Invoke(view.Controller, null), true)))
                {
                    // GameManager.OnDestroy calls ClearReferences: the controller stays
                    // alive/busy, but its buttons and keyboard bindings have been cleared.
                    if (view.Buttons == null || view.Buttons.Count > 0) return;
                    CloseNative(false);
                }
                else _view = null;
                if (view.Decision && _current != null) _refresh = true;
                else if (view.Notice != null) view.Notice.Discard();
            }
            catch (Exception e) { ModPackLog.VerboseInfo("native popup ownership: " + ModPackLog.Detail(e)); }
        }

        public static void Push(Decision decision)
        {
            if (decision == null) return;
            Queue.Add(decision);
        }

        public static int RemoveByIdPrefix(string prefix)
        {
            if (string.IsNullOrEmpty(prefix)) return 0;
            int removed = 0;
            for (int i = Queue.Count - 1; i >= 0; i--)
            {
                Decision queued = Queue[i];
                if (queued == null || queued.Id == null
                    || !queued.Id.StartsWith(prefix, StringComparison.Ordinal)) continue;
                Queue.RemoveAt(i);
                removed++;
            }

            if (_current != null && _current.Id != null
                && _current.Id.StartsWith(prefix, StringComparison.Ordinal) && !_resolving)
            {
                _current = null;
                _text = "";
                _failure = "";
                _refresh = false;
                _failedExpiryDay = int.MinValue;
                ClearRecovery();
                CloseNative(true);
                _waitingForNative = false;
                removed++;
                Advance();
            }
            return removed;
        }

        /// <summary>Called once per frame from ModPackRunner.Update.</summary>
        public static void Tick()
        {
            if (_retiringViews) return;
            if (!NativeMount.SceneReady()) { OnSceneChanging(); return; }
            ObserveNative();
            TickLiveActions();
            TickDeferred();
            if (_current == null && Queue.Count > 0) Advance();
            else if (_current != null && _refresh)
            {
                // 失败操作保留原决定；下一帧恢复按钮，避免在错误提示回调中重入。
                _refresh = false;
                CloseNative(true);
                Show();
            }
            else if (_current != null && _waitingForNative && !NativeBusy()) Show();
            else if (_current != null && _nativeUnavailable && !_recoveryShowing
                && _nativeTries < 3 && Time.unscaledTime >= _nativeRetryAt) Show();
        }

        /// <summary>Called once per game day by the owning layer.</summary>
        public static bool Expire(int day)
        {
            if (GameplayPersistence.NativeSaveInProgress) return false;
            if (_current == null || _current.ExpiresOnDay < 0 || day <= _current.ExpiresOnDay
                || _failedExpiryDay == day) return false;
            bool settled = ResolveCurrent(_current.OnExpire, "decision expire failed: ");
            if (!settled && _current != null) _failedExpiryDay = day;
            return settled;
        }

        public static bool Choose(int index)
        {
            if (_current == null) return false;
            if (index < 0 || index >= _current.Options.Count) return false;
            DecisionOption option = _current.Options[index];
            if (option == null || !option.Enabled) return false;
            return ResolveCurrent(option.Resolve, "decision option failed: ", option.OnResolved);
        }

        private static bool ResolveCurrent(Action resolve, string error, Action onResolved = null)
        {
            if (_current == null || _resolving || GameplayPersistence.NativeSaveInProgress) return false;
            Decision decision = _current;
            _resolving = true;
            try { if (resolve != null) resolve(); }
            catch (Exception e)
            {
                ModPackLog.Warn(error + e.Message);
                if (_current == decision)
                {
                    _failure = e is Rejected ? e.Message
                        : "处理时出了问题，结果可能已部分生效。请先核对，再决定是否重试。";
                    _text = Compose(decision) + "\n" + _failure;
                    _failedExpiryDay = GameBridge.Day;
                    _decisionPage = 0;
                    _refresh = true;
                }
                return false;
            }
            finally { _resolving = false; }

            if (_current != decision) return true;
            _current = null;
            _text = "";
            _failure = "";
            _refresh = false;
            _failedExpiryDay = int.MinValue;
            _decisionPage = 0;
            ClearRecovery();
            CloseNative(true);
            _waitingForNative = false;
            if (onResolved != null)
            {
                try { onResolved(); }
                catch (Exception e) { ModPackLog.Warn("decision success feedback failed: " + ModPackLog.Detail(e)); }
            }
            Advance();
            return true;
        }

        private static void Advance()
        {
            if (Queue.Count == 0) return;
            _current = Queue[0];
            Queue.RemoveAt(0);
            _failure = "";
            _refresh = false;
            _failedExpiryDay = int.MinValue;
            _decisionPage = 0;
            _waitingForNative = false;
            ClearRecovery();
            Show();
        }

        private static void Show()
        {
            if (!PresentationReady) { _refresh = _current != null; return; }
            _text = Compose(_current);
            if (!string.IsNullOrEmpty(_failure)) _text += "\n" + _failure;
            if (ShowNative(_current)) { ClearRecovery(); return; }
            _nativeUnavailable = true;
            _nativeTries++;
            _nativeRetryAt = Time.unscaledTime + 2f;
            Decision failed = _current;
            Action retry = delegate { if (_current == failed) RetryCurrent(); };
            Action close = delegate { if (_current == failed) DismissUnavailable(); };
            RecoveryTaskRegistry.Register(RetryAction, "重试打开决定",
                "重新尝试打开当前决定窗口；成功后可按原生按钮作答。", retry);
            RecoveryTaskRegistry.Register(CloseAction, "关闭未显示的决定",
                "关闭这条未显示的决定，并按决定的取消规则结算。", close);
            const string message = "决定窗口未能打开。可在游戏内消息页重试或关闭提示。";
            ModPackHud.SetStatus(message, 20f);
            NetPatches.PushNotice(message, 8f);
            if (!NetHeadquarters.Selecting)
            {
                object setter = GameBridge.Resolve("Controllers.HqSetterController");
                object canvas = GameBridge.Member(setter, "_hqSelectionCanvas");
                if (ShowRecovery(canvas, Plain(_current) + "\n\n" + message, retry, close))
                { _recoveryCanvas = canvas; _recoveryShowing = true; }
            }
            ModPackLog.Warn("decision popup unavailable; retry and close actions offered: "
                            + (_current.Id ?? "(no id)"));
        }

        private static void RetryCurrent()
        {
            if (_current == null || !_nativeUnavailable) return;
            ClearRecovery();
            _bindFailures = 0;
            Show();
        }

        private static void DismissUnavailable()
        {
            if (_current == null || !_nativeUnavailable) return;
            ResolveCurrent(_current.OnCancel, "decision cancel failed: ");
        }

        private static void ClearRecovery()
        {
            if (NativeMount.Alive(_recoveryCanvas))
            {
                try
                {
                    MethodInfo clear = _recoveryCanvas.GetType().GetMethod("Clear");
                    if (clear != null) clear.Invoke(_recoveryCanvas, null);
                }
                catch (Exception e) { ModPackLog.VerboseInfo("decision recovery close: " + e.Message); }
            }
            _recoveryCanvas = null;
            _nativeUnavailable = _recoveryShowing = false;
            _nativeRetryAt = 0f; _nativeTries = 0;
            RecoveryTaskRegistry.Remove(RetryAction);
            RecoveryTaskRegistry.Remove(CloseAction);
        }

        /// <summary>Use the separate native HQ window when the shared popup is unavailable.</summary>
        internal static bool ShowRecovery(object canvas, string text, Action retry, Action close)
        {
            if (!NativeMount.Alive(canvas)) return false;
            try
            {
                Type settingsType = _settingsType
                    ?? ReflectionUtil.FindType("DecisionPopup.PopupButtonSettings");
                MethodInfo setup = settingsType == null ? null : canvas.GetType().GetMethod("Setup",
                    new[] { typeof(string), settingsType, settingsType });
                if (setup == null) return false;
                MethodInfo setText = settingsType.GetMethod("SetText", new[] { typeof(string) });
                MethodInfo setAction = settingsType.GetMethod("SetAction", new[] { typeof(Action) });
                if (setText == null || setAction == null) return false;
                object retryButton = Activator.CreateInstance(settingsType);
                setText.Invoke(retryButton, new object[] { "重试打开" });
                setAction.Invoke(retryButton, new object[] { retry });
                object closeButton = Activator.CreateInstance(settingsType);
                setText.Invoke(closeButton, new object[] { "关闭提示" });
                setAction.Invoke(closeButton, new object[] { close });
                setup.Invoke(canvas, new object[] { UiText.Cap(text, 12, 16, 716f), retryButton, closeButton });
                return true;
            }
            catch (Exception e)
            {
                ModPackLog.Warn("native recovery popup failed: " + ModPackLog.Detail(e));
                return false;
            }
        }

        /// <summary>Answer with the decision's own expiry rule, right now.</summary>
        public static bool ExpireNow()
        {
            if (_current == null) return false;
            return ResolveCurrent(_current.OnExpire, "decision default failed: ");
        }

        // ------------------------------------------------- native answer buttons

        private static object _popup;
        private static Type _settingsType;
        private static MethodInfo _popupShow, _settingsText, _settingsAction;
        private static int _bindFailures;
        private static float _bindRetryAt;

        /// <summary>True once the game's own popup answered a prompt.</summary>
        public static bool UsesNativePopup { get { return NativeMount.Alive(_popup); } }

        /// <summary>
        /// 主菜单里没有 HUD 画布，问题只能靠游戏自己的弹窗显示。调用方（启动期的
        /// 提示、自动更新）先问这一句，弹不出来的话就别假装问过了——玩家看不到的
        /// 问题会一直挂在队列里，把后面真正的诉求堵住。
        /// </summary>
        public static bool NativeReady { get { return BindPopup(); } }

        private static bool BindPopup()
        {
            // 换场景会把 DecisionPopupController 一起销毁，但 _popup 声明成 object：
            // 对已销毁的 UnityEngine.Object 做 != null 仍是 true。于是整局后续的诉求
            // 都往废墟上调 Show，每次抛 MissingReferenceException 被吞掉，玩家只看到
            // HUD 上一段点不动的文字。必须用 op_Implicit 判活并重新绑定。
            if (_popup != null && !NativeMount.Alive(_popup))
            {
                ModPackLog.VerboseInfo("decision popup died with its scene; rebinding");
                _popup = null;
                _bindFailures = 0;
            }
            if (_popup != null) return true;
            if (_bindFailures >= 3)
            {
                if (Time.unscaledTime < _bindRetryAt) return false;
                _bindFailures = 0;
            }
            try
            {
                Type popupType = ReflectionUtil.FindType("DecisionPopup.DecisionPopupController");
                _settingsType = ReflectionUtil.FindType("DecisionPopup.PopupButtonSettings");
                if (popupType == null || _settingsType == null)
                {
                    _bindFailures = 3;
                    _bindRetryAt = Time.unscaledTime + 5f;
                    ModPackLog.Warn("decision popup types missing; recovery remains available");
                    return false;
                }
                _popupShow = popupType.GetMethod("Show",
                    new[] { typeof(string), _settingsType.MakeArrayType(), typeof(string) });
                _settingsText = _settingsType.GetMethod("SetText", new[] { typeof(string) });
                _settingsAction = _settingsType.GetMethod("SetAction", new[] { typeof(Action) });
                if (_popupShow == null || _settingsText == null || _settingsAction == null)
                {
                    _bindFailures = 3;
                    _bindRetryAt = Time.unscaledTime + 5f;
                    ModPackLog.Warn("decision popup shape changed; recovery remains available");
                    return false;
                }
                object controller = GameBridge.ResolveType(popupType);
                if (controller == null)
                {
                    // The controller is bound NonLazy by DecisionPopupInstaller, so it is
                    // already in the scene even when the container does not expose it.
                    MethodInfo find = typeof(UnityEngine.Object).GetMethod(
                        "FindObjectOfType", new[] { typeof(Type) });
                    if (find != null) controller = find.Invoke(null, new object[] { popupType });
                }
                if (controller == null)
                {
                    _bindFailures++;
                    _bindRetryAt = Time.unscaledTime + 5f;
                    return false;
                }
                _popup = controller;
                _bindFailures = 0;
                _bindRetryAt = 0f;
                ModPackLog.Info("decisions answered with the game's own popup");
                return true;
            }
            catch (Exception e)
            {
                _bindFailures++;
                _bindRetryAt = Time.unscaledTime + 5f;
                ModPackLog.Warn("decision popup bind failed: " + e.Message);
                return false;
            }
        }

        /// <summary>
        /// 用游戏原生弹窗显示一条只有「知道了」的提示。返回 false 表示弹窗不可用，
        /// 调用方自行降级。复用已经验证过的绑定，不再重复探测类型。
        /// </summary>
        public static bool ShowMessage(string text, string title, string okLabel, Action onOk)
        {
            return ShowMessage(text, title, okLabel, onOk, null);
        }

        /// <summary>Discard releases UI state. An accepted notice also reports terminal rendering failures.</summary>
        internal static bool ShowMessage(string text, string title, string okLabel, Action onOk, Action onDiscard,
                                         Action onDisplayFailure = null, Func<bool> isCurrent = null, Action onDisplayed = null)
        {
            if (!PresentationReady || !BindPopup()) return false;
            title = CleanLabel(title, "Mod 通知", HeadingWidth);
            List<string> pages = BodyPages(text, title);
            if (pages == null) return false;
            var notice = new NoticeCompletion { OnOk = onOk, OnDiscard = onDiscard,
                OnDisplayFailure = onDisplayFailure, IsCurrent = isCurrent, OnDisplayed = onDisplayed };
            Func<bool> show = delegate { return ShowMessagePage(pages, title, okLabel, notice, 0); };
            return NativeBusy() ? Defer(show, false, 0, notice) : show();
        }

        private static string CleanLabel(string label, string fallback, float width)
        {
            if (string.IsNullOrWhiteSpace(label)) return fallback;
            string plain = label.Replace('\r', ' ').Replace('\n', ' ').Replace('<', '＜').Replace('>', '＞').Trim();
            if (UiText.WidthEm(plain) > width) return UiText.Clip(plain, width - 1f);
            return plain;
        }

        private static List<string> BodyPages(string text, string title, int extraChoicePages = 0, bool reservePageCounter = false)
        {
            string body = (text ?? "").Trim('\r', '\n');
            int newline = body.IndexOf('\n');
            string first = newline < 0 ? body : body.Substring(0, newline);
            if (UiText.StripTags(first).Trim() == title)
                body = newline < 0 ? "" : body.Substring(newline + 1).TrimStart('\r', '\n');
            PopupTextLayout layout = PopupTextLayout.Read(_popup);
            if (layout == null) return UiText.Pages(body, BodyLines, BodyFontSize, BodyWidth);
            try
            {
                int counter = 9;
                while ((long)extraChoicePages + 1 > counter)
                    counter = counter > int.MaxValue / 10 ? int.MaxValue : counter * 10 + 9;
                if (layout.Fits(PopupText(body, title, reservePageCounter ? counter - 1 : 0, reservePageCounter ? counter : 1)))
                    return new List<string> { body };
                string plain = UiText.StripTags(body);
                if (plain.Length == 0) return null;
                for (int attempt = 0; attempt < 10; attempt++)
                {
                    List<string> pages = MeasuredBodyPages(plain, title, layout, counter);
                    if (pages == null || (long)pages.Count + extraChoicePages <= counter) return pages;
                    counter = counter > int.MaxValue / 10 ? int.MaxValue : counter * 10 + 9;
                }
                return null;
            }
            catch (Exception e)
            {
                ModPackLog.Warn("native popup measurement failed: " + ModPackLog.Detail(e));
                return null;
            }
        }

        private static List<string> MeasuredBodyPages(string plain, string title, PopupTextLayout layout, int counter)
        {
            int[] offsets = StringInfo.ParseCombiningCharacters(plain);
            var pages = new List<string>();
            int start = 0;
            while (start < offsets.Length)
            {
                while (start < offsets.Length && (plain[offsets[start]] == '\n' || plain[offsets[start]] == '\r')) start++;
                if (start == offsets.Length) break;
                // Bound each search window independently of total report length.
                int low = 1, high = Math.Min(4096, offsets.Length - start), fit = 0;
                while (low <= high)
                {
                    int count = low + (high - low) / 2;
                    int end = start + count < offsets.Length ? offsets[start + count] : plain.Length;
                    string candidate = plain.Substring(offsets[start], end - offsets[start]);
                    if (layout.Fits(PopupText(candidate, title, counter - 1, counter))) { fit = count; low = count + 1; }
                    else high = count - 1;
                }
                if (fit == 0) return null;
                int endOffset = start + fit < offsets.Length ? offsets[start + fit] : plain.Length;
                bool rowBoundary = endOffset == plain.Length || plain[endOffset] == '\n' || plain[endOffset - 1] == '\n';
                int rowEnd = plain.LastIndexOf('\n', endOffset - 1, endOffset - offsets[start]);
                // Do not split an authored row when a reasonably full page can retain it.
                if (!rowBoundary && rowEnd >= offsets[start] + (endOffset - offsets[start]) / 2)
                {
                    endOffset = rowEnd + 1;
                    fit = Array.BinarySearch(offsets, endOffset);
                    fit = (fit >= 0 ? fit : ~fit) - start;
                }
                pages.Add(plain.Substring(offsets[start], endOffset - offsets[start]).Trim('\r', '\n'));
                start += fit;
            }
            return pages.Count == 0 ? new List<string> { "" } : pages;
        }

        private sealed class PopupTextLayout
        {
            private object _label;
            private MethodInfo _measure;
            private float _width, _height;

            internal static PopupTextLayout Read(object popup)
            {
                object window = GameBridge.Member(popup, "decisionPopupWindow");
                object label = GameBridge.Member(window, "messageContainer");
                object transform = GameBridge.Member(label, "rectTransform");
                object rect = GameBridge.Member(transform, "rect");
                float width = Number(GameBridge.Member(rect, "width"));
                float height = Number(GameBridge.Member(rect, "height"));
                float size = Number(GameBridge.Member(label, "fontSize"));
                if (label == null || size <= 0f) return null;
                if (width <= 8f) width = DrivenWidth(transform);
                if (width <= 8f) return null;
                MethodInfo measure = label.GetType().GetMethod("GetPreferredValues", BindingFlags.Public | BindingFlags.Instance,
                    null, new[] { typeof(string), typeof(float), typeof(float) }, null);
                if (measure == null) return null;
                if (HeightIsDriven(transform))
                {
                    height = GrowingBodyHeight(window, label, transform, size);
                    if (height <= 0f) return null; // No live canvas yet: retain bounded legacy pages.
                }
                else if (height <= 8f) return null;
                return new PopupTextLayout { _label = label, _measure = measure, _width = width - 4f, _height = height - 4f };
            }

            private static float DrivenWidth(object transform, int depth = 0)
            {
                if (transform == null || depth >= 16) return 0f;
                float width = Number(GameBridge.Member(GameBridge.Member(transform, "rect"), "width"));
                if (width > 8f) return width;
                object element = Component(transform, "UnityEngine.UI.LayoutElement");
                if (Equals(GameBridge.Member(element, "ignoreLayout"), true)) return 0f;
                object parent = GameBridge.Member(transform, "parent");
                object group = Component(parent, "UnityEngine.UI.VerticalLayoutGroup");
                if (!Enabled(group) || !Equals(GameBridge.Member(group, "childControlWidth"), true)) return 0f;
                object padding = GameBridge.Member(group, "padding");
                return DrivenWidth(parent, depth + 1) - Number(GameBridge.Member(padding, "left"))
                    - Number(GameBridge.Member(padding, "right"));
            }

            private static bool HeightIsDriven(object transform)
            {
                object fitter = Component(transform, "UnityEngine.UI.ContentSizeFitter");
                if (Enabled(fitter) && Convert.ToString(GameBridge.Member(fitter, "verticalFit"), CultureInfo.InvariantCulture) == "PreferredSize")
                    return true;
                object element = Component(transform, "UnityEngine.UI.LayoutElement");
                if (Equals(GameBridge.Member(element, "ignoreLayout"), true)) return false;
                object parent = GameBridge.Member(transform, "parent");
                object group = Component(parent, "UnityEngine.UI.VerticalLayoutGroup")
                    ?? Component(parent, "UnityEngine.UI.HorizontalLayoutGroup");
                return Enabled(group) && Equals(GameBridge.Member(group, "childControlHeight"), true);
            }

            private static float GrowingBodyHeight(object window, object label, object transform, float fontSize)
            {
                object canvas = GameBridge.Member(label, "canvas");
                float clippingHeight = float.PositiveInfinity, padding = 0f;
                object current = transform;
                for (int depth = 0; current != null && depth < 16; depth++)
                {
                    if (canvas == null) canvas = Component(current, "UnityEngine.Canvas");
                    object mask = Component(current, "UnityEngine.UI.RectMask2D") ?? Component(current, "UnityEngine.UI.Mask");
                    if (Enabled(mask))
                    {
                        float height = Number(GameBridge.Member(GameBridge.Member(current, "rect"), "height"));
                        if (height > 0f) clippingHeight = Math.Min(clippingHeight, height);
                    }
                    object group = Component(current, "UnityEngine.UI.VerticalLayoutGroup")
                        ?? Component(current, "UnityEngine.UI.HorizontalLayoutGroup");
                    if (Enabled(group))
                    {
                        object inset = GameBridge.Member(group, "padding");
                        padding += Number(GameBridge.Member(inset, "top")) + Number(GameBridge.Member(inset, "bottom"));
                        padding += Math.Max(0f, Number(GameBridge.Member(group, "spacing")));
                    }
                    current = GameBridge.Member(current, "parent");
                }
                object canvasTransform = GameBridge.Member(canvas, "transform");
                float canvasHeight = Number(GameBridge.Member(GameBridge.Member(canvasTransform, "rect"), "height"));
                if (canvasHeight <= 0f)
                {
                    float pixels = Number(GameBridge.Member(GameBridge.Member(canvas, "pixelRect"), "height"));
                    float scale = Number(GameBridge.Member(canvas, "scaleFactor"));
                    if (pixels > 0f && scale > 0f) canvasHeight = pixels / scale;
                }
                if (canvasHeight <= 0f) return float.IsPositiveInfinity(clippingHeight) ? 0f : clippingHeight;

                object buttons = GameBridge.Member(window, "buttonsContainer");
                float buttonsHeight = Number(GameBridge.Member(GameBridge.Member(buttons, "rect"), "height"));
                object prefab = GameBridge.Member(window, "buttonPrefab");
                object buttonTransform = GameBridge.Member(prefab, "transform");
                float buttonHeight = Number(GameBridge.Member(GameBridge.Member(buttonTransform, "rect"), "height"));
                // Pages expose at most six native controls; reserve a full row per control
                // even if the native wrapping layout can fit several in the same row.
                buttonHeight = Math.Max(buttonHeight, fontSize * 2f);
                float chrome = padding + Math.Max(buttonsHeight, buttonHeight * 6f);
                float available = canvasHeight - Math.Max(64f, fontSize * 3f) - chrome;
                return Math.Max(1f, Math.Min(available, clippingHeight));
            }

            internal static bool Enabled(object component)
            {
                return component != null && !Equals(GameBridge.Member(component, "enabled"), false);
            }

            internal static object Component(object transform, string name)
            {
                if (transform == null) return null;
                Type type = ReflectionUtil.FindType(name);
                if (type == null) return null;
                MethodInfo get = transform.GetType().GetMethod("GetComponent", new[] { typeof(Type) });
                return get == null ? null : get.Invoke(transform, new object[] { type });
            }

            internal bool Fits(string text)
            {
                object preferred = _measure.Invoke(_label, new object[] { text, _width, float.PositiveInfinity });
                float width = Number(GameBridge.Member(preferred, "x"));
                float height = Number(GameBridge.Member(preferred, "y"));
                return width >= 0f && height > 0f && width <= _width + .5f && height <= _height + .5f;
            }

            internal static float Number(object value)
            {
                if (value == null) return 0f;
                float number;
                try { number = Convert.ToSingle(value, CultureInfo.InvariantCulture); }
                catch (Exception) { return 0f; }
                return float.IsNaN(number) || float.IsInfinity(number) ? 0f : number;
            }
        }

        private sealed class PopupButtonLayout
        {
            private object _label;
            private MethodInfo _measure;
            private float _width, _height, _fontSize;

            internal static PopupButtonLayout Read(object popup, int count)
            {
                try
                {
                    object window = GameBridge.Member(popup, "decisionPopupWindow");
                    object container = GameBridge.Member(window, "buttonsContainer");
                    object group = PopupTextLayout.Component(container, "UnityEngine.UI.HorizontalLayoutGroup");
                    if (count <= 0 || !PopupTextLayout.Enabled(group)
                        || !Equals(GameBridge.Member(group, "childControlWidth"), true)) return null;
                    float width = PopupTextLayout.Number(GameBridge.Member(GameBridge.Member(container, "rect"), "width"));
                    object padding = GameBridge.Member(group, "padding");
                    width -= PopupTextLayout.Number(GameBridge.Member(padding, "left"))
                        + PopupTextLayout.Number(GameBridge.Member(padding, "right"))
                        + Math.Max(0f, PopupTextLayout.Number(GameBridge.Member(group, "spacing"))) * (count - 1);
                    object prefab = GameBridge.Member(window, "buttonPrefab");
                    object label = GameBridge.Member(prefab, "label");
                    object transform = GameBridge.Member(prefab, "transform");
                    float height = PopupTextLayout.Number(GameBridge.Member(GameBridge.Member(transform, "rect"), "height"));
                    float size = PopupTextLayout.Number(GameBridge.Member(label, "fontSize"));
                    object margin = GameBridge.Member(label, "margin");
                    width = width / count - PopupTextLayout.Number(GameBridge.Member(margin, "x"))
                        - PopupTextLayout.Number(GameBridge.Member(margin, "z")) - 4f;
                    height -= PopupTextLayout.Number(GameBridge.Member(margin, "y"))
                        + PopupTextLayout.Number(GameBridge.Member(margin, "w")) + 2f;
                    if (label == null || width <= 4f || height <= 4f || size <= 0f) return null;
                    MethodInfo measure = label.GetType().GetMethod("GetPreferredValues",
                        BindingFlags.Public | BindingFlags.Instance, null,
                        new[] { typeof(string), typeof(float), typeof(float) }, null);
                    return new PopupButtonLayout { _label = label, _measure = measure,
                        _width = width, _height = height, _fontSize = size };
                }
                catch (Exception e)
                {
                    ModPackLog.VerboseInfo("native button layout: " + ModPackLog.Detail(e));
                    return null;
                }
            }

            internal bool Fits(string text)
            {
                if (_measure != null)
                {
                    try
                    {
                        object preferred = _measure.Invoke(_label, new object[] { text, float.PositiveInfinity, float.PositiveInfinity });
                        float width = PopupTextLayout.Number(GameBridge.Member(preferred, "x"));
                        float height = PopupTextLayout.Number(GameBridge.Member(preferred, "y"));
                        return width <= _width && height > 0f && height <= _height;
                    }
                    catch (Exception e) { ModPackLog.VerboseInfo("native button measure: " + ModPackLog.Detail(e)); }
                }
                return UiText.WidthEm(text) * _fontSize <= _width && _fontSize * 1.5f <= _height;
            }

            internal string Caption(string text)
            {
                if (Fits(text)) return text;
                int[] offsets = StringInfo.ParseCombiningCharacters(text);
                int low = 0, high = offsets.Length;
                while (low < high)
                {
                    int count = (low + high + 1) / 2;
                    int end = count < offsets.Length ? offsets[count] : text.Length;
                    if (Fits(text.Substring(0, end).TrimEnd() + "…")) low = count;
                    else high = count - 1;
                }
                int length = low < offsets.Length ? offsets[low] : text.Length;
                return text.Substring(0, length).TrimEnd() + "…";
            }
        }

        private static string PopupText(string body, string title, int page, int total)
        {
            string heading = "<b>" + title + "</b>";
            if (total > 1) heading += "　" + (page + 1) + " / " + total;
            return string.IsNullOrEmpty(body) ? heading : heading + "\n\n" + body;
        }

        private static PopupAction Button(string label, Action run, KeyRole role = KeyRole.None)
        {
            return new PopupAction { Label = label, Run = run, Role = role };
        }

        private static void AddNavigation(List<PopupAction> buttons, int page, int total, Action<int> change)
        {
            if (page > 0) buttons.Add(Button("上一页", delegate { change(page - 1); }));
            if (page + 1 < total) buttons.Add(Button("下一页", delegate { change(page + 1); }));
        }

        private static void SetKeyRole(object settings, KeyRole role)
        {
            if (role == KeyRole.None) return;
            try
            {
                PropertyInfo input = _settingsType.GetProperty("InputType");
                if (input == null || !input.PropertyType.IsEnum) return;
                MethodInfo set = input.GetSetMethod(true);
                string name = role.ToString();
                if (set != null && Enum.IsDefined(input.PropertyType, name))
                    set.Invoke(settings, new[] { Enum.Parse(input.PropertyType, name) });
            }
            catch (Exception e) { ModPackLog.VerboseInfo("native popup keyboard role: " + ModPackLog.Detail(e)); }
        }

        private static bool ShowView(string text, string label, List<PopupAction> actions, bool decision,
                                     NoticeCompletion notice = null, LiveActionView live = null)
        {
            if (!PresentationReady || !BindPopup() || NativeBusy()) return false;
            ObserveNative();
            var view = new NativeView { Controller = _popup, Label = label, Decision = decision,
                Busy = _popup.GetType().GetMethod("IsLockedOrHasActivePopup", Type.EmptyTypes), Notice = notice, Live = live };
            try
            {
                PopupTextLayout layout = PopupTextLayout.Read(view.Controller);
                if (layout != null && !layout.Fits(text)) return false;
                Array buttons = Array.CreateInstance(_settingsType, actions.Count);
                PopupButtonLayout captions = PopupButtonLayout.Read(view.Controller, actions.Count);
                for (int i = 0; i < actions.Count; i++)
                {
                    PopupAction action = actions[i];
                    object settings = Activator.CreateInstance(_settingsType);
                    _settingsText.Invoke(settings, new object[] { captions == null
                        ? CleanLabel(action.Label, "", ActionWidth) : captions.Caption(action.Label) });
                    SetKeyRole(settings, action.Role);
                    _settingsAction.Invoke(settings, new object[] { (Action)delegate
                    {
                        // The game resets the window first but leaves its container label.
                        // Invalidate this exact view before a callback can open its successor.
                        if (!ReferenceEquals(_view, view) || !StillOwned(view)) return;
                        _view = null;
                        if (notice != null && !notice.Current) { notice.Discard(); return; }
                        try { if (action.Run != null) action.Run(); }
                        catch (Exception e)
                        {
                            ModPackLog.Warn("native popup action failed: " + ModPackLog.Detail(e));
                            const string message = "操作未能完成。请先检查当前结果，再从原入口重试。";
                            if (!ShowMessage(message, "操作出错", "知道了", null))
                                NetPatches.PushNotice(message, 8f);
                        }
                    } });
                    buttons.SetValue(settings, i);
                }
                if (live == null) _liveActions = null;
                _view = view;
                _popupShow.Invoke(view.Controller, new object[] { text, buttons, label });
                view.Buttons = GameBridge.Member(GameBridge.Member(view.Controller, "decisionPopupWindow"), "_buttons")
                    as System.Collections.IList;
                if (view.Buttons != null && view.Buttons.Count > 0) view.FirstButton = view.Buttons[0];
                if (view.Buttons != null && view.Buttons.Count == actions.Count)
                    for (int i = 0; i < actions.Count; i++)
                        if (actions[i].Role == KeyRole.Cancel) view.CancelButton = view.Buttons[i];
                if (notice != null) notice.Displayed();
                return true;
            }
            catch (Exception e)
            {
                if (ReferenceEquals(_view, view)) CloseNative(false);
                ModPackLog.Warn("native popup failed: " + ModPackLog.Detail(e));
                return false;
            }
        }

        private static bool Defer(Func<bool> show, bool continuation, int attempts, NoticeCompletion notice,
                                  LiveActionView live = null)
        {
            // A single reserved slot keeps an open page navigable even when notices fill the queue.
            if (Deferred.Count >= (continuation ? 17 : 16)) return false;
            var item = new DeferredView { Show = show, Attempts = attempts, Notice = notice, Live = live,
                RetryAt = attempts == 0 ? 0f : Time.unscaledTime + 2f };
            if (continuation) Deferred.Insert(0, item);
            else Deferred.Add(item);
            return true;
        }

        private static void FollowPage(Func<bool> show, NoticeCompletion notice = null, LiveActionView live = null)
        {
            bool busy = NativeBusy();
            if ((busy || !show()) && !Defer(show, true, busy ? 0 : 1, notice, live))
                FailDeferred(notice, live);
        }

        private static void TickDeferred()
        {
            while (Deferred.Count > 0
                && (Deferred[0].Notice != null && !Deferred[0].Notice.Current
                    || Deferred[0].Live != null && !ReferenceEquals(_liveActions, Deferred[0].Live)))
            {
                NoticeCompletion obsolete = Deferred[0].Notice;
                Deferred.RemoveAt(0);
                if (obsolete != null) obsolete.Discard();
            }
            if (Deferred.Count == 0) return;
            DeferredView item = Deferred[0];
            bool ownLive = item.Live != null && _view != null
                && ReferenceEquals(_view.Live, item.Live) && StillOwned(_view);
            if (Time.unscaledTime < item.RetryAt || NativeBusy() && !ownLive) return;
            if (item.Show())
            {
                Deferred.Remove(item);
                return;
            }
            if (++item.Attempts >= 3)
            {
                Deferred.Remove(item);
                FailDeferred(item.Notice, item.Live);
            }
            else item.RetryAt = Time.unscaledTime + 2f;
        }

        private static void FailDeferred(NoticeCompletion notice, LiveActionView live)
        {
            if (live == null) { ReportDeferredFailure(notice); return; }
            if (!ReferenceEquals(_liveActions, live)) return;
            _liveActions = null;
            if (_view != null && ReferenceEquals(_view.Live, live)) CloseNative(false);
            ReportDeferredFailure(null);
            if (live.Back != null) live.Back();
        }

        private static bool LiveContinuationPending(LiveActionView live)
        {
            foreach (DeferredView item in Deferred)
                if (ReferenceEquals(item.Live, live)) return true;
            return false;
        }

        private static void ReportDeferredFailure(NoticeCompletion notice)
        {
            const string message = "原生弹窗未能打开。需要查看时，请从原入口重试。";
            ModPackHud.SetStatus(message, 15f);
            NetPatches.PushNotice(message, 8f);
            if (notice != null) notice.Discard(displayFailed: true);
        }

        private static bool ShowMessagePage(List<string> pages, string title, string okLabel,
                                            NoticeCompletion notice, int page)
        {
            if (!notice.Current) { notice.Discard(); return true; }
            var buttons = new List<PopupAction>();
            AddNavigation(buttons, page, pages.Count, next =>
                FollowPage(() => ShowMessagePage(pages, title, okLabel, notice, next), notice));
            KeyRole role = notice.OnOk == null && page == pages.Count - 1 ? KeyRole.Confirm : KeyRole.None;
            buttons.Add(Button(CleanLabel(okLabel, "知道了", float.PositiveInfinity), notice.Acknowledge, role));
            return ShowView(PopupText(pages[page], title, page, pages.Count), title, buttons, false, notice);
        }

        /// <summary>
        /// 用官方弹窗展示一组当前可执行的动作：每个动作就是一个原生按钮，
        /// 没有自建菜单、没有键盘抢占。超过 6 个时分页，保留所有有效动作。
        /// 返回 false 表示弹窗不可用或没有动作，调用方可以降级。
        /// </summary>
        public static bool ShowActions(string text, string title,
                                       List<KeyValuePair<string, Action>> actions,
                                       Action onClose)
        {
            return ShowActions(text, title, actions, onClose, null);
        }

        internal static bool ShowActions(string text, string title,
                                         List<KeyValuePair<string, Action>> actions,
                                         Action onClose, Func<bool> isCurrent)
        {
            if (actions == null || actions.Count == 0) return false;
            var valid = new List<KeyValuePair<string, Action>>();
            foreach (var action in actions)
                if (!string.IsNullOrWhiteSpace(action.Key) && action.Value != null) valid.Add(action);
            if (valid.Count == 0) return false;
            if (!PresentationReady || !BindPopup()) return false;
            title = CleanLabel(title, "操作", HeadingWidth);
            var labels = new List<string>();
            for (int i = 0; i < valid.Count; i++)
            {
                string label = CleanLabel(valid[i].Key, "", float.PositiveInfinity);
                labels.Add(label);
                valid[i] = new KeyValuePair<string, Action>(label, valid[i].Value);
            }
            ChoiceContent content = ChoicePages(text, title, labels, true);
            var notice = new NoticeCompletion { OnDiscard = onClose, IsCurrent = isCurrent };
            return content != null && ShowActionPage(content, title, valid, () => notice.Discard(), 0, null, notice);
        }

        /// <summary>Retain a native detail view whose facts and available actions can change.</summary>
        public static bool ShowLiveActions(Func<string> body, string title,
            Func<List<KeyValuePair<string, Action>>> actions, Action back)
        {
            if (!PresentationReady || body == null || actions == null || !BindPopup() || NativeBusy()) return false;
            var live = new LiveActionView { Body = body, Actions = actions, Back = back,
                Title = CleanLabel(title, "操作", HeadingWidth) };
            _liveActions = live;
            if (ShowLivePage(live)) return true;
            if (ReferenceEquals(_liveActions, live)) _liveActions = null;
            return false;
        }

        private static List<KeyValuePair<string, Action>> CurrentLiveActions(LiveActionView live)
        {
            var valid = new List<KeyValuePair<string, Action>>();
            foreach (var action in live.Actions() ?? new List<KeyValuePair<string, Action>>())
                if (!string.IsNullOrWhiteSpace(action.Key) && action.Value != null)
                    valid.Add(new KeyValuePair<string, Action>(CleanLabel(action.Key, "", float.PositiveInfinity), action.Value));
            return valid;
        }

        private static string LiveSignature(string body, List<KeyValuePair<string, Action>> actions)
        {
            var signature = new System.Text.StringBuilder();
            signature.Append((body ?? "").Length).Append(':').Append(body).Append('|').Append(actions.Count);
            foreach (var action in actions) signature.Append('|').Append(action.Key.Length).Append(':').Append(action.Key);
            return signature.ToString();
        }

        private static bool ShowLivePage(LiveActionView live)
        {
            if (!PresentationReady || !ReferenceEquals(_liveActions, live)) return false;
            try
            {
                string body = live.Body() ?? "";
                List<KeyValuePair<string, Action>> current = CurrentLiveActions(live);
                var labels = new List<string>();
                var guarded = new List<KeyValuePair<string, Action>>();
                for (int i = 0; i < current.Count; i++)
                {
                    int index = i; string key = current[i].Key;
                    labels.Add(key);
                    guarded.Add(new KeyValuePair<string, Action>(key, delegate
                    {
                        if (!ReferenceEquals(_liveActions, live)) return;
                        List<KeyValuePair<string, Action>> fresh = CurrentLiveActions(live);
                        if (index >= fresh.Count || fresh[index].Key != key)
                        { FollowPage(() => ShowLivePage(live), null, live); return; }
                        _liveActions = null;
                        fresh[index].Value();
                    }));
                }
                ChoiceContent content = ChoicePages(body, live.Title, labels, true);
                if (content == null) return false;
                live.RefreshAt = Time.unscaledTime + .5f;
                int page = Math.Min(live.Page, TotalPages(content.Details.Count, guarded.Count, content.Size) - 1);
                bool samePlan = live.Content != null && live.Content.Size == content.Size
                    && live.Content.Details.Count == content.Details.Count && live.Content.Labels.Count == content.Labels.Count;
                if (samePlan)
                    for (int i = 0; i < content.Labels.Count; i++)
                        if (content.Labels[i] != live.Content.Labels[i]) { samePlan = false; break; }
                if (_view != null && ReferenceEquals(_view.Live, live) && StillOwned(_view))
                {
                    MethodInfo update = _view.Controller.GetType().GetMethod("UpdateCurrentPopupText", new[] { typeof(string) });
                    if (samePlan && update != null)
                    {
                        string text = PopupText(PageBody(content.Details, page), live.Title, page,
                            TotalPages(content.Details.Count, guarded.Count, content.Size));
                        PopupTextLayout layout = PopupTextLayout.Read(_view.Controller);
                        if (layout != null && !layout.Fits(text)) return false;
                        update.Invoke(_view.Controller, new object[] { text });
                        live.Content = content;
                        live.Signature = LiveSignature(body, current);
                        return true;
                    }
                    CloseNative(false);
                }
                if (!ShowActionPage(content, live.Title, guarded, delegate
                {
                    if (!ReferenceEquals(_liveActions, live)) return;
                    _liveActions = null;
                    if (live.Back != null) live.Back();
                }, live.Page, live)) return false;
                live.Content = content;
                live.Signature = LiveSignature(body, current);
                return true;
            }
            catch (Exception e)
            {
                ModPackLog.Warn("native live actions refresh: " + ModPackLog.Detail(e));
                return false;
            }
        }

        private static void TickLiveActions()
        {
            LiveActionView live = _liveActions;
            if (live == null || Time.unscaledTime < live.RefreshAt) return;
            live.RefreshAt = Time.unscaledTime + .5f;
            if (LiveContinuationPending(live)) return;
            if (_view == null || !ReferenceEquals(_view.Live, live) || !StillOwned(_view))
            { _liveActions = null; return; }
            try
            {
                string body = live.Body() ?? "";
                if (live.Signature == LiveSignature(body, CurrentLiveActions(live))) return;
                if (!ShowLivePage(live) && !Defer(() => ShowLivePage(live), true, 1, null, live))
                    FailDeferred(null, live);
            }
            catch (Exception e) { ModPackLog.Warn("native live actions update: " + ModPackLog.Detail(e)); }
        }

        private static int ChoiceSize(int count, int detailPages, bool footer)
        {
            return detailPages == 1 && count + (footer ? 1 : 0) <= 6 ? 6 : footer ? 3 : 4;
        }

        private static ChoiceContent ChoicePages(string body, string title, List<string> labels, bool footer)
        {
            int choiceSize = footer ? 3 : 4;
            List<string> details = BodyPages(body, title, Math.Max(0, (labels.Count + choiceSize - 1) / choiceSize - 1),
                labels.Count + (footer ? 1 : 0) > 6);
            if (details == null) return null;
            int size = ChoiceSize(labels.Count, details.Count, footer);
            string previousContext = null;
            for (int attempt = 0; attempt < 5; attempt++)
            {
                int total = TotalPages(details.Count, labels.Count, size);
                var shown = new List<string>(labels);
                var context = new List<string>();
                for (int i = 0; i < labels.Count; i++)
                {
                    int page = details.Count - 1 + i / size;
                    int count = Math.Min(size, labels.Count - i / size * size) + (footer ? 1 : 0)
                        + (page > 0 ? 1 : 0) + (page + 1 < total ? 1 : 0);
                    PopupButtonLayout captions = PopupButtonLayout.Read(_popup, count);
                    if (captions == null ? UiText.WidthEm(labels[i]) <= ActionWidth : captions.Fits(labels[i])) continue;
                    shown[i] = (i + 1) + " · " + labels[i];
                    context.Add(shown[i]);
                }
                string currentContext = string.Join("\n", context.ToArray());
                if (currentContext == previousContext)
                    return new ChoiceContent { Details = details, Labels = shown, Size = size };
                previousContext = currentContext;
                details = BodyPages(JoinSection(body, currentContext), title,
                    Math.Max(0, (labels.Count + size - 1) / size - 1), total > 1);
                if (details == null) return null;
                // Once details need separate pages, keep that choice-page capacity. This
                // avoids a narrow-caption/context loop as full mappings add body pages.
                if (details.Count > 1) size = Math.Min(size, choiceSize);
            }
            return null;
        }

        private static int TotalPages(int detailPages, int count, int size)
        {
            return detailPages - 1 + Math.Max(1, (count + size - 1) / size);
        }

        private static string PageBody(List<string> details, int page)
        {
            // Later choice pages retain the introduction instead of becoming empty.
            return details[page < details.Count ? page : 0];
        }

        private static bool ShowActionPage(ChoiceContent content, string title, List<KeyValuePair<string, Action>> actions,
            Action onClose, int page, LiveActionView live = null, NoticeCompletion notice = null)
        {
            if (notice != null && !notice.Current) { notice.Discard(); return true; }
            List<string> details = content.Details;
            int size = content.Size;
            int total = TotalPages(details.Count, actions.Count, size);
            page = Math.Min(page, total - 1);
            if (live != null) live.Page = page;
            int first = (page - details.Count + 1) * size;
            var buttons = new List<PopupAction>();
            if (first >= 0)
            {
                for (int i = first; i < Math.Min(actions.Count, first + size); i++)
                {
                    var item = actions[i];
                    buttons.Add(Button(content.Labels[i], delegate
                    {
                        if (live != null) { item.Value(); return; }
                        try { item.Value(); }
                        finally { notice.Discard(); }
                    }));
                }
            }
            AddNavigation(buttons, page, total, next =>
            {
                if (live != null) { live.Page = next; FollowPage(() => ShowLivePage(live), null, live); }
                else FollowPage(() => ShowActionPage(content, title, actions, onClose, next, null, notice), notice);
            });
            buttons.Add(Button(live == null ? "关闭" : "返回", onClose, KeyRole.Cancel));
            return ShowView(PopupText(PageBody(details, page), title, page, total), title, buttons, false, notice, live);
        }

        private static bool ShowNative(Decision d)
        {
            _waitingForNative = false;
            if (d == null || !BindPopup()) return false;
            if (NativeBusy()) { _waitingForNative = true; return true; }
            var options = new List<KeyValuePair<string, int>>();
            var context = new List<string>();
            for (int i = 0; i < d.Options.Count; i++)
            {
                DecisionOption option = d.Options[i];
                if (option == null || string.IsNullOrWhiteSpace(option.Label)) continue;
                string label = CleanLabel(option.Label, "", float.PositiveInfinity);
                if (!option.Enabled)
                {
                    context.Add("暂不可选：" + label);
                    continue;
                }
                if (!string.IsNullOrWhiteSpace(option.Detail))
                    context.Add(label + "：" + option.Detail);
                options.Add(new KeyValuePair<string, int>(label, i));
            }

            string title = CleanLabel(d.Title, "你的决定", HeadingWidth);
            string body = JoinSection(_failure, d.Body);
            body = JoinSection(body, string.Join("\n", context.ToArray()));
            body = JoinSection(body, Deadline(d));
            bool footer = d.OnExpire != null || options.Count == 0;
            var labels = new List<string>();
            foreach (var option in options) labels.Add(option.Key);
            ChoiceContent content = ChoicePages(body, title, labels, footer);
            if (content == null) return false;
            List<string> details = content.Details;
            int size = content.Size;
            int total = TotalPages(details.Count, options.Count, size);
            int page = Math.Min(_decisionPage, total - 1);
            _decisionPage = page;
            int first = (page - details.Count + 1) * size;
            var buttons = new List<PopupAction>();
            if (first >= 0)
            {
                for (int i = first; i < Math.Min(options.Count, first + size); i++)
                {
                    var option = options[i];
                    buttons.Add(Button(content.Labels[i], delegate
                    {
                        if (_current == d && !Choose(option.Value)) _refresh = true;
                    }));
                }
                if (d.OnExpire != null)
                    buttons.Add(Button("按默认处理", delegate { if (_current == d && !ExpireNow()) _refresh = true; }));
                else if (options.Count == 0)
                    buttons.Add(Button("关闭", delegate
                    {
                        if (_current == d && !ResolveCurrent(d.OnCancel, "decision cancel failed: ")) _refresh = true;
                    }));
            }
            AddNavigation(buttons, page, total, next =>
            {
                if (_current != d) return;
                _decisionPage = next;
                Show();
            });
            return ShowView(PopupText(PageBody(details, page), title, page, total), "你的决定", buttons, true);
        }

        private static bool NativeBusy()
        {
            if (!NativeMount.Alive(_popup)) return false;
            try
            {
                MethodInfo busy = _popup.GetType().GetMethod("IsLockedOrHasActivePopup", Type.EmptyTypes);
                if (busy != null && Equals(busy.Invoke(_popup, null), true)) return true;
                object queued = GameBridge.Member(_popup, "QueueCount");
                return queued is int && (int)queued > 0;
            }
            catch (Exception e) { ModPackLog.VerboseInfo("native popup availability: " + ModPackLog.Detail(e)); return false; }
        }

        /// <summary>Question text for the native popup: no numbers, the buttons carry those.</summary>
        public static string Plain(Decision d)
        {
            if (d == null) return "";
            return JoinSection(JoinSection(d.Title, d.Body), Deadline(d));
        }

        private static string JoinSection(string first, string second)
        {
            if (string.IsNullOrWhiteSpace(first)) return second ?? "";
            return string.IsNullOrWhiteSpace(second) ? first : first + "\n\n" + second;
        }

        private static string Deadline(Decision d)
        {
            string hint = d.Hint ?? "";
            if (d.ExpiresOnDay < 0) return hint;
            if (d.OnExpire == null) return JoinSection(hint, "提示保留至第 " + d.ExpiresOnDay + " 天。");
            string until = "第 " + d.ExpiresOnDay + " 天结束后按默认处理。";
            return hint.Length == 0 ? until : hint + "\n" + until;
        }

        public static string Compose(Decision d)
        {
            if (d == null) return "";
            // Three levels of hierarchy: bold title, plain body, amber option numbers and a
            // muted footer. Legacy uGUI Text supports these rich-text tags natively.
            string text = "<b>" + d.Title + "</b>";
            if (!string.IsNullOrEmpty(d.Body)) text += "\n" + d.Body;
            for (int i = 0; i < d.Options.Count; i++)
            {
                DecisionOption o = d.Options[i];
                if (o == null) continue;
                text += "\n<color=#E8C47A>" + (i + 1) + "</color> " + o.Label
                        + (o.Enabled ? "" : "（不可用）");
            }
            if (d.ExpiresOnDay >= 0)
            {
                string hint = string.IsNullOrEmpty(d.Hint)
                    ? "第 " + d.ExpiresOnDay + " 天还没定就按默认处理。"
                    : d.Hint;
                text += "\n<color=#8FA3B0>" + hint + "</color>";
            }
            return text;
        }
    }
}
