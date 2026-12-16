using System;
using System.Reflection;
using UnityEngine;

namespace IFZ.ModPack
{
    /// <summary>Persistent message access beside the game's radio controls.</summary>
    public static class NativeMessageEntry
    {
        private static NativeGameplayUi.Flow _flow;
        private static object _transmission, _radio, _messages, _chat, _summary, _noticeRow;
        private static bool _applied, _showingChat;
        private static float _refreshAt, _noticeUntil;
        private static string _noticeTitle, _noticeBody;
        private static int _failures;

        public static Func<int> Unread;
        public static Action OpenMessages, OpenChat;
        internal static Action OpenMessagesInGame, OpenChatInGame;
        internal static Action OpenColony;
        internal static Func<bool> InRoom;

        internal static object ManagementMountOwner
        { get { return NativeMount.Alive(_transmission) ? _transmission : null; } }

        internal static bool ManagementMountReady
        { get { return _applied && ManagementMountParent != null; } }

        internal static object ManagementMountParent
        {
            get
            {
                if (!NativeMount.Alive(_radio) || !NativeMount.Alive(_flow == null ? null : _flow.Root)) return null;
                try
                {
                    Type canvasType = ReflectionUtil.FindType("UnityEngine.Canvas");
                    object radioTransform = GameBridge.Member(_radio, "transform");
                    MethodInfo getParent = canvasType == null || radioTransform == null ? null : radioTransform.GetType().GetMethod(
                        "GetComponentInParent", new[] { typeof(Type) });
                    object canvas = getParent == null ? null : getParent.Invoke(radioTransform, new object[] { canvasType });
                    object root = GameBridge.Member(canvas, "rootCanvas") ?? canvas;
                    object transform = GameBridge.Member(root, "transform")
                        ?? GameBridge.Member(GameBridge.Member(root, "gameObject"), "transform");
                    return NativeMount.Alive(transform) ? transform : null;
                }
                catch (Exception e)
                {
                    ModPackLog.VerboseInfo("native message canvas: " + ModPackLog.Detail(e));
                    return null;
                }
            }
        }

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
            if (!_applied || !ModPackRunner.GameStarted() || !NativeMount.Alive(_transmission)
                || !NativeMount.Alive(_radio) || _flow == null || _flow.Retired || !NativeMount.Alive(_flow.Root)
                || !ReferenceEquals(_radio, GameBridge.Member(_transmission, "radioButton"))) return false;
            object parent = GameBridge.Member(GameBridge.Member(_radio, "transform"), "parent");
            return NativeMount.Alive(parent) && ReferenceEquals(parent, GameBridge.Member(GameBridge.Member(_flow.Root, "transform"), "parent"));
        }

        private static bool Interactable()
        {
            if (!Live() || !NativeMount.SceneReady() || DecisionPanel.InputBlocked) return false;
            object go = GameBridge.Member(_transmission, "gameObject");
            if (Equals(GameBridge.Member(go, "activeInHierarchy"), false)
                || Equals(GameBridge.Member(_radio, "activeInHierarchy"), false)) return false;
            if (Equals(GameBridge.Member(GameBridge.Member(_transmission, "graphicRaycaster"), "enabled"), false)) return false;
            if (Equals(GameBridge.Member(_transmission, "_isDialogueCloudShowing"), true)) return false;
            object animation = GameBridge.Member(_transmission, "TransmissionPanelAnimator")
                ?? GameBridge.Member(_transmission, "transmissionPanelAnimator");
            return !Equals(GameBridge.Member(animation, "PanelState"), true);
        }

        private static void Open(bool secondary)
        {
            if (!Interactable()) return;
            Action action = OpenMessagesInGame ?? OpenMessages;
            if (secondary)
            {
                object pressed = NativeButtonState.TakePointerTarget(_chat);
                if (_showingChat != (InRoom == null || InRoom()) || pressed != null && !Equals(pressed, _showingChat)) return;
                action = _showingChat ? (OpenChatInGame ?? OpenChat) : OpenColony;
            }
            if (action == null) return;
            if (!secondary) _noticeUntil = 0f;
            action();
            _refreshAt = 0f;
        }

        private static bool Bind()
        {
            object transmission = GameBridge.Resolve("TransmissionSystem.UI.TransmissionCanvas");
            object radio = GameBridge.Member(transmission, "radioButton");
            object parent = GameBridge.Member(GameBridge.Member(radio, "transform"), "parent");
            if (!NativeMount.Alive(transmission) || !NativeMount.Alive(radio) || !NativeMount.Alive(parent)) return false;
            _transmission = transmission; _radio = radio;
            _flow = NativeGameplayUi.Floating(parent, GameBridge.Member(transmission, "dialogueCloudText"),
                "IFZ.ModPack.Messages", 220f, 68f);
            if (_flow == null) return false;
            _flow.ButtonSource = GameBridge.Member(transmission, "pushToTalkButton")
                ?? NativeSkin.ComponentOf(radio, "UnityEngine.UI.Button");
            // Grow upwards from the bottom radio so incoming text never moves the command row.
            _noticeRow = _flow.Row(32f);
            _summary = _flow.Button(_noticeRow, "", () => Open(false));
            object row = _flow.Row(32f);
            _messages = _flow.Button(row, "消息 0", () => Open(false));
            _chat = _flow.Button(row, "聊天", () => Open(true));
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
                    Retire();
                    if (_failures >= 3) { _refreshAt = Time.unscaledTime + 5f; _failures = 0; return; }
                    if (!Bind()) { _failures++; _refreshAt = Time.unscaledTime + 1f; return; }
                    _failures = 0;
                }
                bool notice = Time.unscaledTime < _noticeUntil && !string.IsNullOrEmpty(_noticeTitle);
                bool visible = Interactable() && Place(notice ? 68f : 32f);
                SetActive(_flow.Root, visible);
                if (!visible) return;
                int count = Math.Max(0, Unread == null ? 0 : Unread());
                _flow.Caption(_messages, "消息 " + (count > 9999 ? "9999+" : count.ToString()));
                _showingChat = InRoom == null || InRoom();
                NativeButtonState.SetPointerTarget(_chat, _showingChat);
                _flow.Caption(_chat, _showingChat ? "聊天" : "殖民地");
                _flow.Caption(_summary, notice ? _noticeTitle + (string.IsNullOrEmpty(_noticeBody) ? "" : "：" + _noticeBody) : "");
                SetActive(_noticeRow, notice);
                NativeButtonState.SetEnabled(_messages, OpenMessages != null);
                NativeButtonState.SetEnabled(_chat, (_showingChat ? OpenChat : OpenColony) != null);
                NativeButtonState.SetEnabled(_summary, notice && OpenMessages != null);
                NativeButtonState.SetSelected(_messages, count > 0 || notice);
                NativeButtonState.SetSelected(_summary, notice);
            }
            catch (Exception e)
            {
                Retire(); _failures++; _refreshAt = Time.unscaledTime + 2f;
                ModPackLog.Warn("native messages refresh: " + ModPackLog.Detail(e));
            }
        }

        private static bool Place(float height)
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
            object bounds = GameBridge.Member(parent, "rect");
            float parentWidth = NativeTypography.Number(GameBridge.Member(bounds, "width"));
            float parentHeight = NativeTypography.Number(GameBridge.Member(bounds, "height"));
            if (parentHeight > 0f)
            {
                if (parentHeight < height) return false;
                y = Math.Max(height * pivotY, Math.Min(parentHeight - height * (1f - pivotY), parentHeight * anchorY + y))
                    - parentHeight * anchorY;
            }
            float available = parentWidth * anchorX + x - 12f;
            bool right = parentWidth > 0f && available < 180f;
            if (right)
            {
                x += width + 16f;
                available = parentWidth * (1f - anchorX) - x - 12f;
                if (available < 180f) return false;
            }
            float ownWidth = parentWidth > 0f ? Math.Min(220f, available) : 220f;
            NativeSkin.Set(root, "anchorMin", Vec2(anchorX, anchorY)); NativeSkin.Set(root, "anchorMax", Vec2(anchorX, anchorY));
            NativeSkin.Set(root, "pivot", Vec2(right ? 0f : 1f, pivotY));
            NativeSkin.Set(root, "sizeDelta", Vec2(ownWidth, height));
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
            if (Equals(GameBridge.Member(go, "activeSelf"), active)) return;
            if (!active) NativeGameplayUi.ReleaseFocus(go);
            MethodInfo set = go == null ? null : go.GetType().GetMethod("SetActive", new[] { typeof(bool) });
            if (set != null) set.Invoke(go, new object[] { active });
        }

        private static void Retire()
        {
            if (_flow != null) _flow.Dispose();
            _flow = null; _transmission = _radio = _messages = _chat = _summary = _noticeRow = null;
        }

        public static void RemoveAll()
        {
            _applied = false; Retire();
            Unread = null; OpenMessages = OpenChat = OpenMessagesInGame = OpenChatInGame = OpenColony = null; InRoom = null;
            _noticeTitle = _noticeBody = null; _noticeUntil = _refreshAt = 0f; _failures = 0;
        }
    }
}
