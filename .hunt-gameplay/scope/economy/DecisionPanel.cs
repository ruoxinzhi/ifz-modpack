using System;
using System.Collections.Generic;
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
            if (_current == null) return;

            // Plain 1-9 is bound to GetGroup1-9 / SaveGroup1-9 in the game's Rewired map.
            // Requiring Alt keeps the answer from also selecting (or saving) a squad group.
            bool alt = UnityEngine.Input.GetKey(KeyCode.LeftAlt)
                       || UnityEngine.Input.GetKey(KeyCode.RightAlt);
            if (!alt) return;
            if (UnityEngine.Input.GetKeyDown(KeyCode.Alpha1)) Choose(0);
            else if (UnityEngine.Input.GetKeyDown(KeyCode.Alpha2)) Choose(1);
            else if (UnityEngine.Input.GetKeyDown(KeyCode.Alpha3)) Choose(2);
            else if (UnityEngine.Input.GetKeyDown(KeyCode.Alpha4)) Choose(3);
        }

        /// <summary>Called once per game day by the owning layer.</summary>
        public static bool Expire(int day)
        {
            if (_current == null || _current.ExpiresOnDay < 0 || day <= _current.ExpiresOnDay) return false;
            Decision expired = _current;
            _current = null;
            _text = "";
            ModPackHud.SetDecision("");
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
            ModPackHud.SetDecision(_text);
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
                    ? "按住 Alt 按数字选；放着不管，到日子就按最麻烦的那种算。"
                    : d.Hint;
                text += "\n<color=#8FA3B0>" + hint + "</color>";
            }
            return text;
        }
    }
}
