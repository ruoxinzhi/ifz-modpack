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
    }

    /// <summary>
    /// Non-blocking in-game decision prompt. The faction layer pushes a question with 2-4
    /// options; the player answers with the number keys. Nothing pauses: the prompt is an
    /// overlay, and the world keeps running behind it. Esc deliberately does nothing - an
    /// ignored prompt keeps waiting until its expiry day, so the player can finish a fight
    /// first and answer afterwards.
    /// </summary>
    public static class DecisionPanel
    {
        private static readonly List<Decision> Queue = new List<Decision>();
        private static Decision _current;
        private static string _text = "";
        private static string _failure = "";
        private static bool _resolving, _refresh;
        private static int _failedExpiryDay = int.MinValue;

        public static bool Active { get { return _current != null; } }
        public static Decision Current { get { return _current; } }
        public static string Text { get { return _text; } }
        public static int Pending { get { return Queue.Count + (_current != null ? 1 : 0); } }

        public static void Reset()
        {
            Queue.Clear();
            _current = null;
            _text = "";
            _failure = "";
            _resolving = _refresh = false;
            _failedExpiryDay = int.MinValue;
            CloseNative();
        }

        /// <summary>Tear the native window down when the room or the run ends.</summary>
        private static void CloseNative()
        {
            if (!NativeMount.Alive(_popup)) { _popup = null; return; }
            try
            {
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
                CloseNative();
                removed++;
                Advance();
            }
            return removed;
        }

        /// <summary>Called once per frame from ModPackRunner.Update.</summary>
        public static void Tick()
        {
            if (_current == null && Queue.Count > 0) Advance();
            else if (_current != null && _refresh)
            {
                // 原生按钮可能在回调返回后关闭弹窗，下一帧再恢复重试入口。
                _refresh = false;
                CloseNative();
                Show();
            }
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
            if (closeNative) CloseNative();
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
            Show();
        }

        private static void Show()
        {
            _text = Compose(_current);
            if (!string.IsNullOrEmpty(_failure)) _text += "\n" + _failure;
            // 官方弹窗是唯一的显示路径。弹不出来就只记日志、让诉求留在队列里等过期，
            // 不再往屏幕上塞一串按不动的编号——那既不是官方界面，也骗玩家去按键。
            if (ShowNative(_current)) return;
            ModPackLog.Warn("decision popup unavailable; prompt queued until its expiry day: "
                            + (_current.Id ?? "(no id)"));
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
            if (_bindFailures >= 3) return false;
            try
            {
                Type popupType = ReflectionUtil.FindType("DecisionPopup.DecisionPopupController");
                _settingsType = ReflectionUtil.FindType("DecisionPopup.PopupButtonSettings");
                if (popupType == null || _settingsType == null)
                {
                    _bindFailures = 3;
                    ModPackLog.Warn("decision popup types missing; prompts stay text-only");
                    return false;
                }
                _popupShow = popupType.GetMethod("Show",
                    new[] { typeof(string), _settingsType.MakeArrayType(), typeof(string) });
                _settingsText = _settingsType.GetMethod("SetText", new[] { typeof(string) });
                _settingsAction = _settingsType.GetMethod("SetAction", new[] { typeof(Action) });
                if (_popupShow == null || _settingsText == null || _settingsAction == null)
                {
                    _bindFailures = 3;
                    ModPackLog.Warn("decision popup shape changed; prompts stay text-only");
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
                    return false;
                }
                _popup = controller;
                ModPackLog.Info("decisions answered with the game's own popup");
                return true;
            }
            catch (Exception e)
            {
                _bindFailures++;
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
            if (!BindPopup() || _popup == null) return false;
            try
            {
                object settings = Activator.CreateInstance(_settingsType);
                _settingsText.Invoke(settings, new object[] { okLabel });
                _settingsAction.Invoke(settings, new object[]
                {
                    (Action)delegate { if (onOk != null) onOk(); }
                });
                Array buttons = Array.CreateInstance(_settingsType, 1);
                buttons.SetValue(settings, 0);
                _popupShow.Invoke(_popup, new object[] { text, buttons, title });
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
        /// 没有自建菜单、没有键盘抢占。超过 6 个只显示前 6 个，避免把原生弹窗撑破。
        /// 返回 false 表示弹窗不可用或没有动作，调用方可以降级。
        /// </summary>
        public static bool ShowActions(string text, string title,
                                       List<KeyValuePair<string, Action>> actions,
                                       Action onClose)
        {
            if (actions == null || actions.Count == 0) return false;
            if (!BindPopup() || _popup == null) return false;
            try
            {
                // 与官方弹窗正文同一套行宽模型：716px / 16px ≈ 44.8em 一行。
                string body = UiText.Cap(text ?? "", 12, 16, 716f);
                var made = new List<object>();
                int limit = Math.Min(actions.Count, 6);
                for (int i = 0; i < limit; i++)
                {
                    KeyValuePair<string, Action> item = actions[i];
                    if (string.IsNullOrEmpty(item.Key) || item.Value == null) continue;
                    object settings = Activator.CreateInstance(_settingsType);
                    _settingsText.Invoke(settings, new object[] { UiText.Clip(item.Key, 20f) });
                    Action handler = item.Value;
                    _settingsAction.Invoke(settings, new object[] { (Action)delegate
                    {
                        try { handler(); }
                        catch (Exception e) { ModPackLog.Warn("mod action failed: " + e.Message); }
                        if (onClose != null) onClose();
                        CloseNative();
                    } });
                    made.Add(settings);
                }
                object close = Activator.CreateInstance(_settingsType);
                _settingsText.Invoke(close, new object[] { "关闭" });
                _settingsAction.Invoke(close, new object[] { (Action)delegate
                {
                    if (onClose != null) onClose();
                    CloseNative();
                } });
                made.Add(close);

                Array buttons = Array.CreateInstance(_settingsType, made.Count);
                for (int i = 0; i < made.Count; i++) buttons.SetValue(made[i], i);
                _popupShow.Invoke(_popup, new object[] { body, buttons, title ?? "操作" });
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
            if (d == null || !BindPopup()) return false;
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
                        (Action)delegate { if (_current == d) Choose(index); }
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
                return true;
            }
            catch (Exception e)
            {
                ModPackLog.Warn("decision popup failed: " + e.Message);
                return false;
            }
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
