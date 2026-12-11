using System;
using System.Reflection;
using UnityEngine;

namespace IFZ.ModPack
{
    /// <summary>Persistent message access beside the game's radio controls.</summary>
    public static class NativeMessageEntry
    {
        private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private static NativeGameplayUi.Flow _flow;
        private static object _transmission, _radio, _messages, _chat, _summary;
        private static bool _applied;
        private static float _refreshAt, _noticeUntil;
        private static string _noticeTitle, _noticeBody;
        private static int _failures;

        public static Func<int> Unread;
        public static Action OpenMessages, OpenChat;

        public static int Apply()
        {
            Retire();
            _applied = true; _refreshAt = 0f; _failures = 0;
            return ReflectionUtil.FindType("TransmissionSystem.UI.TransmissionCanvas") == null ? 0 : 1;
        }

        public static void ShowNotice(string title, string body)
        {
            _noticeTitle = UiText.StripTags(title ?? "消息").Replace('\r', ' ').Replace('\n', ' ').Trim();
            _noticeBody = UiText.StripTags(body ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
            _noticeUntil = Time.unscaledTime + 15f;
            _refreshAt = 0f;
        }

        internal static void ResetSession()
        {
            _noticeTitle = _noticeBody = null;
            _noticeUntil = _refreshAt = 0f;
        }

        private static bool Live()
        {
            return _applied && ModPackRunner.GameStarted() && NativeMount.Alive(_transmission)
                && NativeMount.Alive(_radio) && _flow != null && !_flow.Retired && NativeMount.Alive(_flow.Root);
        }

        private static bool Interactable()
        {
            if (!Live() || !NativeMount.SceneReady() || DecisionPanel.InputBlocked) return false;
            object go = GameBridge.Member(_transmission, "gameObject");
            if (Equals(GameBridge.Member(go, "activeInHierarchy"), false)
                || Equals(GameBridge.Member(_radio, "activeInHierarchy"), false)) return false;
            if (Equals(GameBridge.Member(GameBridge.Member(_transmission, "graphicRaycaster"), "enabled"), false)) return false;
            object animation = GameBridge.Member(_transmission, "TransmissionPanelAnimator")
                ?? GameBridge.Member(_transmission, "transmissionPanelAnimator");
            return !Equals(GameBridge.Member(animation, "PanelState"), true);
        }

        private static void Open(bool chat)
        {
            if (!Interactable()) return;
            Action action = chat ? OpenChat : OpenMessages;
            if (action == null) return;
            _noticeUntil = 0f;
            action();
            _refreshAt = 0f;
        }

        private static bool Bind()
        {
            object transmission = GameBridge.Resolve("TransmissionSystem.UI.TransmissionCanvas");
            object radio = GameBridge.Member(transmission, "radioButton");
            object parent = GameBridge.Member(GameBridge.Member(radio, "transform"), "parent");
            if (!NativeMount.Alive(transmission) || !NativeMount.Alive(radio) || !NativeMount.Alive(parent)) return false;
            Retire();
            _transmission = transmission; _radio = radio;
            _flow = NativeGameplayUi.Floating(parent, GameBridge.Member(transmission, "dialogueCloudText"),
                "IFZ.ModPack.Messages", 220f, 68f);
            if (_flow == null) return false;
            object row = _flow.Row(32f);
            _messages = _flow.Button(row, "消息 0", () => Open(false));
            _chat = _flow.Button(row, "聊天", () => Open(true));
            row = _flow.Row(32f);
            _summary = _flow.Button(row, "查看消息", () => Open(false));
            return true;
        }

        public static void Tick()
        {
            if (!_applied || Time.unscaledTime < _refreshAt) return;
            _refreshAt = Time.unscaledTime + .25f;
            if (!ModPackRunner.GameStarted())
            { Retire(); _noticeTitle = _noticeBody = null; _noticeUntil = 0f; _failures = 0; return; }
            try
            {
                if (!Live())
                {
                    if (_failures >= 3) { _refreshAt = Time.unscaledTime + 5f; _failures = 0; return; }
                    if (!Bind()) { _failures++; _refreshAt = Time.unscaledTime + 1f; return; }
                    _failures = 0;
                }
                bool enabled = Interactable();
                bool placed = Place();
                SetActive(_flow.Root, enabled && placed);
                if (!enabled || !placed) return;
                int count = Math.Max(0, Unread == null ? 0 : Unread());
                _flow.Caption(_messages, "消息 " + (count > 9999 ? "9999+" : count.ToString()));
                bool notice = Time.unscaledTime < _noticeUntil && !string.IsNullOrEmpty(_noticeTitle);
                _flow.Caption(_summary, notice ? _noticeTitle + (string.IsNullOrEmpty(_noticeBody) ? "" : "：" + _noticeBody) : "查看消息");
                NativeButtonState.SetEnabled(_messages, OpenMessages != null);
                NativeButtonState.SetEnabled(_chat, OpenChat != null);
                NativeButtonState.SetEnabled(_summary, OpenMessages != null);
                NativeButtonState.SetSelected(_messages, count > 0 || notice);
                NativeButtonState.SetSelected(_summary, notice);
            }
            catch (Exception e)
            {
                Retire(); _failures++; _refreshAt = Time.unscaledTime + 2f;
                ModPackLog.Warn("native messages refresh: " + ModPackLog.Detail(e));
            }
        }

        private static bool Place()
        {
            object radio = GameBridge.Member(_radio, "transform"), root = GameBridge.Member(_flow.Root, "transform");
            object parent = GameBridge.Member(radio, "parent");
            if (!ReferenceEquals(parent, GameBridge.Member(root, "parent"))) return false;
            object rect = GameBridge.Member(radio, "rect");
            float width = NativeTypography.Number(GameBridge.Member(rect, "width"));
            object position = GameBridge.Member(radio, "anchoredPosition"), pivot = GameBridge.Member(radio, "pivot");
            object min = GameBridge.Member(radio, "anchorMin"), max = GameBridge.Member(radio, "anchorMax");
            if (width <= 0f || min == null || max == null || pivot == null) return false;
            float pivotX = NativeTypography.Number(GameBridge.Member(pivot, "x")), pivotY = NativeTypography.Number(GameBridge.Member(pivot, "y"));
            float anchorX = NativeTypography.Number(GameBridge.Member(min, "x"))
                + (NativeTypography.Number(GameBridge.Member(max, "x")) - NativeTypography.Number(GameBridge.Member(min, "x"))) * pivotX;
            float anchorY = NativeTypography.Number(GameBridge.Member(min, "y"))
                + (NativeTypography.Number(GameBridge.Member(max, "y")) - NativeTypography.Number(GameBridge.Member(min, "y"))) * pivotY;
            float x = NativeTypography.Number(GameBridge.Member(position, "x")) - width * pivotX - 8f;
            float y = NativeTypography.Number(GameBridge.Member(position, "y"));
            float parentWidth = NativeTypography.Number(GameBridge.Member(GameBridge.Member(parent, "rect"), "width"));
            float available = parentWidth * anchorX + x - 12f;
            if (parentWidth > 0f && available < 180f) return false;
            float ownWidth = parentWidth > 0f ? Math.Min(220f, available) : 220f;
            NativeSkin.Set(root, "anchorMin", Vec2(anchorX, anchorY)); NativeSkin.Set(root, "anchorMax", Vec2(anchorX, anchorY));
            NativeSkin.Set(root, "pivot", Vec2(1f, pivotY));
            NativeSkin.Set(root, "sizeDelta", Vec2(ownWidth, 68f));
            NativeSkin.Set(root, "anchoredPosition", Vec2(x, y));
            return true;
        }

        private static object Vec2(float x, float y)
        {
            Type type = ReflectionUtil.FindType("UnityEngine.Vector2");
            return type == null ? null : Activator.CreateInstance(type, new object[] { x, y });
        }

        private static void SetActive(object go, bool active)
        {
            if (!active) NativeGameplayUi.ReleaseFocus(go);
            MethodInfo set = go == null ? null : go.GetType().GetMethod("SetActive", new[] { typeof(bool) });
            if (set != null && !Equals(GameBridge.Member(go, "activeSelf"), active)) set.Invoke(go, new object[] { active });
        }

        private static void Retire()
        {
            if (_flow != null) _flow.Dispose();
            _flow = null; _transmission = _radio = _messages = _chat = _summary = null;
        }

        public static void RemoveAll()
        {
            _applied = false; Retire();
            Unread = null; OpenMessages = OpenChat = null;
            _noticeTitle = _noticeBody = null; _noticeUntil = _refreshAt = 0f; _failures = 0;
        }
    }
}
