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

        public static bool Active { get { return _current != null; } }
        public static Decision Current { get { return _current; } }
        public static string Text { get { return _text; } }
        public static int Pending { get { return Queue.Count + (_current != null ? 1 : 0); } }

        public static void Reset()
        {
            Queue.Clear();
            _current = null;
            _text = "";
            ModPackHud.SetDecision("");
            CloseNative();
        }

        /// <summary>Tear the native window down when the room or the run ends.</summary>
        private static void CloseNative()
        {
            if (_popup == null) return;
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

        /// <summary>Called once per frame from ModPackRunner.Update.</summary>
        public static void Tick()
        {
            if (_current == null && Queue.Count > 0)
            {
                _current = Queue[0];
                Queue.RemoveAt(0);
                Show();
            }
            // No key handling here on purpose. Answers come from the game's own decision
            // popup (DecisionPopup.DecisionPopupController): real buttons, mouse or the
            // game's own number handler, and nothing else on the keyboard gets stolen.
        }

        /// <summary>Called once per game day by the owning layer.</summary>
        public static bool Expire(int day)
        {
            if (_current == null || _current.ExpiresOnDay < 0 || day <= _current.ExpiresOnDay) return false;
            Decision expired = _current;
            _current = null;
            _text = "";
            ModPackHud.SetDecision("");
            // The window may still be open (or queued inside the game's controller);
            // leaving it up would let the player answer a question that no longer exists.
            CloseNative();
            try { if (expired.OnExpire != null) expired.OnExpire(); }
            catch (Exception e) { ModPackLog.Warn("decision expire failed: " + e.Message); }
            Advance();
            return true;
        }

        public static bool Choose(int index)
        {
            if (_current == null) return false;
            if (index < 0 || index >= _current.Options.Count) return false;
            DecisionOption option = _current.Options[index];
            if (option == null || !option.Enabled) return false;
            _current = null;
            _text = "";
            ModPackHud.SetDecision("");
            try { if (option.Resolve != null) option.Resolve(); }
            catch (Exception e) { ModPackLog.Warn("decision option failed: " + e.Message); }
            Advance();
            return true;
        }

        private static void Advance()
        {
            if (Queue.Count == 0) return;
            _current = Queue[0];
            Queue.RemoveAt(0);
            Show();
        }

        private static void Show()
        {
            _text = Compose(_current);
            if (ShowNative(_current))
            {
                // The native window carries the question and the buttons; the HUD copy
                // would only repeat it behind the blur.
                ModPackHud.SetDecision("");
                return;
            }
            ModPackHud.SetDecision(_text);
        }

        /// <summary>Answer with the decision's own expiry rule, right now.</summary>
        public static bool ExpireNow()
        {
            if (_current == null) return false;
            Decision expired = _current;
            _current = null;
            _text = "";
            ModPackHud.SetDecision("");
            try { if (expired.OnExpire != null) expired.OnExpire(); }
            catch (Exception e) { ModPackLog.Warn("decision default failed: " + e.Message); }
            Advance();
            return true;
        }

        // ------------------------------------------------- native answer buttons

        private static object _popup;
        private static Type _settingsType;
        private static MethodInfo _popupShow, _settingsText, _settingsAction;
        private static int _bindFailures;

        /// <summary>True once the game's own popup answered a prompt.</summary>
        public static bool UsesNativePopup { get { return _popup != null; } }

        private static bool BindPopup()
        {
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
                        (Action)delegate { Choose(index); }
                    });
                    made.Add(settings);
                }
                if (d.OnExpire != null)
                {
                    // The old prompt could be ignored until it expired. Say so on a button
                    // instead of in a threat, and let the player take that path knowingly.
                    object skip = Activator.CreateInstance(_settingsType);
                    _settingsText.Invoke(skip, new object[] { "按默认处理" });
                    _settingsAction.Invoke(skip, new object[] { (Action)delegate { ExpireNow(); } });
                    made.Add(skip);
                }
                if (made.Count == 0) return false;
                Array buttons = Array.CreateInstance(_settingsType, made.Count);
                for (int i = 0; i < made.Count; i++) buttons.SetValue(made[i], i);
                _popupShow.Invoke(_popup, new object[] { Plain(d), buttons, "你的决定" });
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
