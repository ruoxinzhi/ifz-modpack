using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace IFZ.ModPack
{
    /// <summary>One selectable answer in a decision prompt.</summary>
    public sealed class DecisionOption
    {
        public string Label;
        public Action Resolve;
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
        private static readonly List<Decision> Queue = new List<Decision>();
        private static Decision _current;
        private static string _text = "";
        private static string _failure = "";
        private static bool _resolving, _refresh;
        private static bool _waitingForNative, _nativeDecisionShown;
        private static int _failedExpiryDay = int.MinValue;
        private static bool _nativeUnavailable, _recoveryShowing;
        private static float _nativeRetryAt;
        private static int _nativeTries;
        private static object _recoveryCanvas;
        private sealed class Notice
        {
            public List<string> Pages;
            public string Title, OkLabel;
            public Action OnOk;
            public int Page;
        }
        private static readonly List<Notice> WaitingNotices = new List<Notice>();
        private static string _noticePopupLabel;
        private static int _popupEpoch;
        private const string RetryAction = "decision-retry", CloseAction = "decision-close";

        public static bool Active
        { get { return _current != null && (!_nativeUnavailable || _recoveryShowing); } }
        public static Decision Current { get { return _current; } }
        public static string Text { get { return _text; } }
        public static int Pending { get { return Queue.Count + (_current != null ? 1 : 0); } }

        public static void Reset()
        {
            unchecked { _popupEpoch++; }
            WaitingNotices.Clear();
            Queue.Clear();
            _current = null;
            _text = "";
            _failure = "";
            _resolving = _refresh = false;
            _failedExpiryDay = int.MinValue;
            ClearRecovery();
            CloseNative();
            CloseNotice();
            _waitingForNative = false;
        }

        /// <summary>Tear the native window down when the room or the run ends.</summary>
        private static void CloseNative()
        {
            if (!_nativeDecisionShown) return;
            _nativeDecisionShown = false;
            if (!NativeMount.Alive(_popup)) { _popup = null; return; }
            try
            {
                string label = GameBridge.Member(_popup, "CurrentContainerLabel") as string;
                if (label != null && label != "你的决定") return;
                MethodInfo reset = _popup.GetType().GetMethod("ResetPopup",
                    BindingFlags.Public | BindingFlags.Instance);
                if (reset != null) reset.Invoke(_popup, null);
            }
            catch (Exception e) { ModPackLog.VerboseInfo("decision popup close: " + e.Message); }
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
                CloseNative();
                _waitingForNative = false;
                removed++;
                Advance();
            }
            return removed;
        }

        /// <summary>Called once per frame from ModPackRunner.Update.</summary>
        public static void Tick()
        {
            if (WaitingNotices.Count > 0 && BindPopup() && !NativeBusy())
            {
                Notice notice = WaitingNotices[0];
                WaitingNotices.RemoveAt(0);
                ShowMessagePage(notice.Pages, notice.Title, notice.OkLabel, notice.OnOk, notice.Page);
            }
            if (_current == null && Queue.Count > 0) Advance();
            else if (_current != null && _refresh)
            {
                // 失败操作保留原决定；下一帧恢复按钮，避免在错误提示回调中重入。
                _refresh = false;
                CloseNative();
                Show();
            }
            else if (_current != null && _waitingForNative && !NativeBusy()) Show();
            else if (_current != null && _nativeUnavailable && !_recoveryShowing
                && _nativeTries < 3 && Time.unscaledTime >= _nativeRetryAt) Show();
            // No key handling here on purpose. Answers come from the game's own decision
            // popup (DecisionPopup.DecisionPopupController): real buttons, mouse or the
            // game's own number handler, and nothing else on the keyboard gets stolen.
        }

        /// <summary>Called once per game day by the owning layer.</summary>
        public static bool Expire(int day)
        {
            if (_current == null || _current.ExpiresOnDay < 0 || day <= _current.ExpiresOnDay
                || _failedExpiryDay == day) return false;
            bool settled = ResolveCurrent(_current.OnExpire, "decision expire failed: ", true);
            if (!settled && _current != null) _failedExpiryDay = day;
            return settled;
        }

        public static bool Choose(int index)
        {
            if (_current == null) return false;
            if (index < 0 || index >= _current.Options.Count) return false;
            DecisionOption option = _current.Options[index];
            if (option == null || !option.Enabled) return false;
            return ResolveCurrent(option.Resolve, "decision option failed: ", false);
        }

        private static bool ResolveCurrent(Action resolve, string error, bool closeNative)
        {
            if (_current == null || _resolving) return false;
            Decision decision = _current;
            _resolving = true;
            try { if (resolve != null) resolve(); }
            catch (Exception e)
            {
                ModPackLog.Warn(error + e.Message);
                if (_current == decision)
                {
                    _failure = "处理时出了问题，结果可能已部分生效。请先核对，再决定是否重试。";
                    _text = Compose(decision) + "\n" + _failure;
                    ShowMessage(_failure, "处理出错", "知道了", null);
                    _failedExpiryDay = GameBridge.Day;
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
            ClearRecovery();
            if (closeNative) CloseNative();
            else _nativeDecisionShown = false;
            _waitingForNative = false;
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
            _waitingForNative = false;
            ClearRecovery();
            Show();
        }

        private static void Show()
        {
            _text = Compose(_current);
            if (!string.IsNullOrEmpty(_failure)) _text += "\n" + _failure;
            if (ShowNative(_current)) { ClearRecovery(); return; }
            _nativeUnavailable = true;
            _nativeTries++;
            _nativeRetryAt = Time.unscaledTime + 2f;
            Decision failed = _current;
            Action retry = delegate { if (_current == failed) RetryCurrent(); };
            Action close = delegate { if (_current == failed) DismissUnavailable(); };
            ModPackHud.SetAction2(RetryAction, "重试打开决定", retry);
            ModPackHud.SetAction2(CloseAction, "关闭未显示的决定", close);
            const string message = "决定窗口未能打开。可在 Esc 的 Mod 操作中重试或关闭这条提示。";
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
            if (_current == null) return;
            ClearRecovery();
            _bindFailures = 0;
            Show();
        }

        private static void DismissUnavailable()
        {
            if (_current == null || !_nativeUnavailable) return;
            ResolveCurrent(_current.OnCancel, "decision cancel failed: ", false);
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
            ModPackHud.HideAction2(RetryAction);
            ModPackHud.HideAction2(CloseAction);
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
            return ResolveCurrent(_current.OnExpire, "decision default failed: ", false);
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
            return ShowMessagePage(UiText.Pages(text ?? "", 12, 16, 716f), title, okLabel, onOk, 0);
        }

        private static string PopupText(string text, string title)
        {
            string heading = UiText.StripTags(title ?? "").Trim();
            string body = text ?? "";
            string plain = UiText.StripTags(body).TrimStart();
            if (heading.Length == 0 || plain == heading || plain.StartsWith(heading + "\n", StringComparison.Ordinal)) return body;
            return "<b>" + heading + "</b>\n\n" + body;
        }

        private static object NativeButton(string label, Action action)
        {
            object settings = Activator.CreateInstance(_settingsType);
            _settingsText.Invoke(settings, new object[] { label });
            int epoch = _popupEpoch;
            _settingsAction.Invoke(settings, new object[] { (Action)delegate
            {
                if (epoch != _popupEpoch) return;
                _noticePopupLabel = null;
                if (action != null) action();
            } });
            return settings;
        }

        private static void CloseNotice()
        {
            string owned = _noticePopupLabel;
            _noticePopupLabel = null;
            if (owned == null || !NativeMount.Alive(_popup)) return;
            try
            {
                string label = GameBridge.Member(_popup, "CurrentContainerLabel") as string;
                if (label != null && label != owned) return;
                MethodInfo reset = _popup.GetType().GetMethod("ResetPopup", Type.EmptyTypes);
                if (reset != null) reset.Invoke(_popup, null);
            }
            catch (Exception e) { ModPackLog.VerboseInfo("notice close: " + ModPackLog.Detail(e)); }
        }

        private static bool ShowMessagePage(List<string> pages, string title, string okLabel, Action onOk, int page)
        {
            if (!BindPopup() || _popup == null) return false;
            if (NativeBusy())
            {
                // The native queue cannot cancel one owner's entry. Keep waiting notices
                // here so Reset can discard them without touching original story popups.
                if (WaitingNotices.Count >= 16) return false;
                WaitingNotices.Add(new Notice { Pages = pages, Title = title, OkLabel = okLabel, OnOk = onOk, Page = page });
                return true;
            }
            try
            {
                var made = new List<object>();
                if (page > 0) made.Add(NativeButton("上一页", delegate { ShowMessagePage(pages, title, okLabel, onOk, page - 1); }));
                if (page + 1 < pages.Count) made.Add(NativeButton("下一页", delegate { ShowMessagePage(pages, title, okLabel, onOk, page + 1); }));
                made.Add(NativeButton(okLabel, delegate { if (onOk != null) onOk(); }));
                Array buttons = Array.CreateInstance(_settingsType, made.Count);
                for (int i = 0; i < made.Count; i++) buttons.SetValue(made[i], i);
                string heading = pages.Count == 1 ? title : title + "（" + (page + 1) + "/" + pages.Count + "）";
                string label = string.IsNullOrEmpty(title) ? "Mod 通知" : title;
                _popupShow.Invoke(_popup, new object[] { PopupText(pages[page], heading), buttons, label });
                _noticePopupLabel = label;
                return true;
            }
            catch (Exception e)
            {
                ModPackLog.Warn("native notice failed: " + ModPackLog.Detail(e));
                return false;
            }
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
            if (actions == null || actions.Count == 0) return false;
            var valid = new List<KeyValuePair<string, Action>>();
            foreach (var action in actions)
                if (!string.IsNullOrEmpty(action.Key) && action.Value != null) valid.Add(action);
            if (valid.Count == 0) return false;
            return ShowActionPage(text, title, valid, onClose, 0);
        }

        private static bool ShowActionPage(string text, string title, List<KeyValuePair<string, Action>> actions, Action onClose, int page)
        {
            if (!BindPopup() || _popup == null || NativeBusy()) return false;
            try
            {
                // 与官方弹窗正文同一套行宽模型：716px / 16px ≈ 44.8em 一行。
                string body = UiText.Cap(text ?? "", 12, 16, 716f);
                var made = new List<object>();
                int pageSize = actions.Count <= 6 ? 6 : 4;
                int pages = (actions.Count + pageSize - 1) / pageSize;
                for (int i = page * pageSize; i < Math.Min(actions.Count, (page + 1) * pageSize); i++)
                {
                    KeyValuePair<string, Action> item = actions[i];
                    if (string.IsNullOrEmpty(item.Key) || item.Value == null) continue;
                    Action handler = item.Value;
                    made.Add(NativeButton(UiText.Clip(item.Key, 20f), delegate
                    {
                        try { handler(); }
                        catch (Exception e) { ModPackLog.Warn("mod action failed: " + e.Message); }
                        if (onClose != null) onClose();
                    }));
                }
                if (page > 0) made.Add(NativeButton("上一页", delegate { ShowActionPage(text, title, actions, onClose, page - 1); }));
                if (page + 1 < pages) made.Add(NativeButton("下一页", delegate { ShowActionPage(text, title, actions, onClose, page + 1); }));
                object close = NativeButton("关闭", delegate
                {
                    if (onClose != null) onClose();
                });
                made.Add(close);

                Array buttons = Array.CreateInstance(_settingsType, made.Count);
                for (int i = 0; i < made.Count; i++) buttons.SetValue(made[i], i);
                string heading = pages == 1 ? title : title + "（" + (page + 1) + "/" + pages + "）";
                string label = title ?? "操作";
                _popupShow.Invoke(_popup, new object[] { PopupText(body, heading), buttons, label });
                _noticePopupLabel = label;
                return true;
            }
            catch (Exception e)
            {
                ModPackLog.Warn("native action popup failed: " + ModPackLog.Detail(e));
                return false;
            }
        }

        private static bool ShowNative(Decision d)
        {
            _waitingForNative = false;
            if (d == null || !BindPopup()) return false;
            if (NativeBusy()) { _waitingForNative = true; return true; }
            try
            {
                List<object> made = new List<object>();
                for (int i = 0; i < d.Options.Count; i++)
                {
                    DecisionOption option = d.Options[i];
                    if (option == null) continue;
                    object settings = Activator.CreateInstance(_settingsType);
                    _settingsText.Invoke(settings, new object[]
                    {
                        option.Label + (option.Enabled ? "" : "（现在不行）")
                    });
                    int index = i;
                    _settingsAction.Invoke(settings, new object[]
                    {
                        (Action)delegate
                        {
                            if (_current != d) return;
                            if (!Choose(index)) _refresh = true;
                        }
                    });
                    made.Add(settings);
                }
                if (d.OnExpire != null)
                {
                    // The old prompt could be ignored until it expired. Say so on a button
                    // instead of in a threat, and let the player take that path knowingly.
                    object skip = Activator.CreateInstance(_settingsType);
                    _settingsText.Invoke(skip, new object[] { "按默认处理" });
                    _settingsAction.Invoke(skip, new object[]
                    {
                        (Action)delegate { if (_current == d) ExpireNow(); }
                    });
                    made.Add(skip);
                }
                if (made.Count == 0) return false;
                Array buttons = Array.CreateInstance(_settingsType, made.Count);
                for (int i = 0; i < made.Count; i++) buttons.SetValue(made[i], i);
                string text = Plain(d);
                if (!string.IsNullOrEmpty(_failure)) text += "\n" + _failure;
                _popupShow.Invoke(_popup, new object[] { text, buttons, "你的决定" });
                _nativeDecisionShown = true;
                return true;
            }
            catch (Exception e)
            {
                ModPackLog.Warn("decision popup failed: " + e.Message);
                return false;
            }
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
            string text = d.Title;
            if (!string.IsNullOrEmpty(d.Body)) text += "\n" + d.Body;
            if (d.ExpiresOnDay >= 0)
                text += "\n第 " + d.ExpiresOnDay + " 天还没定，就按默认处理。";
            return text;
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
