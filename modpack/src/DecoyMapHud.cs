using System;
using UnityEngine;

namespace IFZ.ModPack
{
    // There is one active decoy per world. Guests receive its state intermittently,
    // but must project that same fixed site through their own camera every frame.
    internal static class DecoyMapHud
    {
        private const float Width = 132f, Height = 26f, Stem = 16f;
        private static GameplayPresentation.WorldMarker _site;
        private static NativeGameplayUi.Flow _flow;
        private static object _radio, _canvas, _pin, _stem, _badge, _label;
        private static int _minutes = -1;
        private static float _retryAt, _canvasCheckedAt;

        internal static void Sync(GameplayPresentation.WorldMarker site)
        {
            _site = site;
            if (site != null) return;
            _retryAt = 0f;
            if (_flow != null) Retire();
        }

        internal static void Tick()
        {
            if (_site == null || Time.unscaledTime < _retryAt) return;
            try
            {
                object owner = GameBridge.Resolve("TransmissionSystem.UI.TransmissionCanvas");
                object radio = GameBridge.Member(owner, "radioButton");
                if (_flow != null && (!ReferenceEquals(_radio, radio) || !NativeMount.Alive(_flow.Root)
                    || !NativeMount.Alive(_canvas))) Retire();
                Vector3 point;
                if (!NativeMount.Alive(radio) || NetMenus.PanelOpen || DecisionPanel.Active || !Project(out point))
                { Show(false); return; }
                float now = Time.unscaledTime;
                // Unity can reparent a live radio when switching HUDs. Avoid an ancestor lookup every frame.
                if (_flow == null || now < _canvasCheckedAt || now - _canvasCheckedAt >= .1f)
                {
                    object parent = NativeMessageEntry.HudParent(radio);
                    if (_flow != null && !ReferenceEquals(_canvas, parent)) Retire();
                    if (parent == null) { _retryAt = Time.unscaledTime + .25f; return; }
                    _canvasCheckedAt = now;
                    _radio = radio;
                    if (_flow == null) Mount(owner, parent);
                }
                object bounds = GameBridge.Member(_canvas, "rect");
                float width = NativeTypography.Number(GameBridge.Member(bounds, "width"));
                float height = NativeTypography.Number(GameBridge.Member(bounds, "height"));
                if (width < Width || height < 2f * (Height + Stem)) { Show(false); return; }

                float x = point.x * width, y = point.y * height;
                float side = y + Height + Stem <= height ? 1f : -1f;
                float badgeX = Math.Max(Width / 2f, Math.Min(x, width - Width / 2f));
                NativeSkin.Set(_pin, "anchoredPosition", new Vector2(x, y));
                NativeSkin.Set(_stem, "anchoredPosition", new Vector2(0f, side * Stem / 2f));
                NativeSkin.Set(_badge, "anchoredPosition", new Vector2(badgeX - x, side * (Stem + Height / 2f)));
                int minutes = (int)Math.Ceiling(_site.Remaining / GameBridge.HourSeconds * 60f);
                if (minutes != _minutes)
                {
                    _minutes = minutes;
                    NativeSkin.Set(_label, "text", "诱饵 · 余 " + (minutes / 60) + "时" + (minutes % 60).ToString("00") + "分");
                }
                Show(true);
            }
            catch (Exception e)
            {
                _retryAt = Time.unscaledTime + 2f;
                Retire();
                ModPackLog.Warn("decoy HUD: " + ModPackLog.Detail(e));
            }
        }

        private static bool Project(out Vector3 point)
        {
            point = Vector3.zero;
            Type type = ReflectionUtil.FindType("Cameras.GameCamera");
            object active = RefCache.Field(type, "Active", false)?.GetValue(null);
            object camera = GameBridge.Member(active, "UnityCamera");
            if (!GameBridge.Alive(camera) || !Equals(GameBridge.Member(camera, "isActiveAndEnabled"), true)) return false;
            var project = GameBridge.Method(camera.GetType(), "WorldToViewportPoint", 1);
            if (project == null) return false;
            point = (Vector3)project.Invoke(camera, new object[] { _site.Position });
            return point.z > 0f && point.x >= 0f && point.x <= 1f && point.y >= 0f && point.y <= 1f;
        }

        private static void Mount(object owner, object parent)
        {
            _canvas = parent;
            _flow = new NativeGameplayUi.Flow { Source = GameBridge.Member(owner, "dialogueCloudText") };
            _flow.Root = NativeGameplayUi.New("IFZ.ModPack.DecoyPin", parent);
            _pin = Rect(_flow.Root, 0f, 0f, 0f);
            GameBridge.Method(_pin.GetType(), "SetAsFirstSibling", 0)?.Invoke(_pin, null);
            NativeSkin.Set(NativeGameplayUi.Add(_flow.Root, "UnityEngine.UI.LayoutElement"), "ignoreLayout", true);
            _stem = Rect(Image("Stem", new Color(.08f, .78f, .91f)), .5f, 3f, Stem);
            object badge = Image("Badge", new Color(.055f, .105f, .12f, .96f));
            _badge = Rect(badge, .5f, Width, Height);
            _label = _flow.Label("", 15, Height, badge);
            Rect(GameBridge.Member(_label, "gameObject"), .5f, Width - 6f, Height);
            NativeSkin.Set(_label, "enableWordWrapping", false);
            NativeSkin.Set(_label, "color", new Color(.8f, 1f, 1f));
            NativeSkin.SetEnum(_label, "alignment", "Center");
        }

        private static object Image(string name, Color color)
        {
            object go = NativeGameplayUi.New(name, _flow.Root);
            object image = NativeGameplayUi.Add(go, "UnityEngine.UI.Image");
            NativeSkin.Set(image, "raycastTarget", false);
            NativeSkin.Set(image, "color", color);
            return go;
        }

        private static object Rect(object go, float anchor, float width, float height)
        {
            object rect = GameBridge.Member(go, "transform");
            NativeSkin.Set(rect, "anchorMin", new Vector2(anchor, anchor));
            NativeSkin.Set(rect, "anchorMax", new Vector2(anchor, anchor));
            NativeSkin.Set(rect, "pivot", new Vector2(.5f, .5f));
            NativeSkin.Set(rect, "sizeDelta", new Vector2(width, height));
            NativeSkin.Set(rect, "anchoredPosition", new Vector2(0f, 0f));
            return rect;
        }

        private static void Show(bool visible)
        {
            object root = _flow?.Root;
            if (root != null && !Equals(GameBridge.Member(root, "activeSelf"), visible))
                GameBridge.Method(root.GetType(), "SetActive", 1).Invoke(root, new object[] { visible });
        }

        private static void Retire()
        {
            _flow?.Dispose();
            _flow = null; _radio = _canvas = _pin = _stem = _badge = _label = null;
            _minutes = -1;
        }
    }
}
