using System;
using System.Reflection;

namespace IFZ.ModPack
{
    /// <summary>
    /// Borrows the game's own UI look at runtime and applies it to the panels we build
    /// ourselves. The game ships its UI in Addressables bundles, and this mod has no way
    /// to load an external prefab, so the only reliable source of "original material" is a
    /// live native object already in the scene: a MenuButton and its parent panel.
    ///
    /// Everything here is reflection-only. The offline host has no UnityEngine.UI,
    /// TextMeshPro, Color or Sprite types, so none of those may appear in a signature.
    /// A failed capture is harmless: every Skin* call reports false and the caller keeps
    /// its previous hard-coded colour, which is how single-player and old builds behave.
    ///
    /// This is deliberately additive. It never touches a native object's state; it only
    /// reads values off it and writes copies onto our own controls.
    /// </summary>
    public static class NativeSkin
    {
        // ---- captured material, all plain object references -----------------------
        private static object _font;          // TMPro.TMP_FontAsset with CJK glyphs
        private static object _buttonSprite;  // Sprite used by the native MenuButton
        private static object _panelSprite;   // Sprite used by the native menu panel
        private static object _inputSprite;   // Sprite used by a native input/field
        private static object _buttonColor;   // UnityEngine.Color, native button tint
        private static object _panelColor;    // UnityEngine.Color, native panel tint
        private static object _textColor;     // UnityEngine.Color, native label tint
        private static object _highlight;     // UnityEngine.Color, native hover tint
        private static bool _captured;
        private static bool _tried;
        private static bool _sliceButtons;  // true only when the captured sprite has a border
        private static bool _slicePanel;

        public static bool Captured { get { return _captured; } }
        public static bool HasFont { get { return _font != null; } }
        public static bool HasButtonSprite { get { return _buttonSprite != null; } }
        public static bool HasPanelSprite { get { return _panelSprite != null; } }

        public static void Reset()
        {
            _font = _buttonSprite = _panelSprite = _inputSprite = null;
            _buttonColor = _panelColor = _textColor = _highlight = null;
            _captured = false;
            _tried = false;
            _sliceButtons = false;
            _slicePanel = false;
        }

        /// <summary>
        /// Capture the look from a live native menu. Accepts EscMenuCanvas / MenuCanvas
        /// (they expose settingsBtn) or a MenuButton / Image directly. Call once, early,
        /// from the native Awake/ShowPanel hook so a template exists before our panel opens.
        /// </summary>
        public static bool Capture(object nativeMenu)
        {
            if (_captured || nativeMenu == null) return _captured;
            _tried = true;
            try
            {
                object menuButton = FindMember(nativeMenu, "settingsBtn");
                if (menuButton == null) menuButton = FindMember(nativeMenu, "continueBtn");
                if (menuButton == null) menuButton = nativeMenu;

                // A MenuButton component carries buttonText (TMP) and Button (uGUI).
                object text = FindMember(menuButton, "buttonText");
                if (text != null)
                {
                    object f = FindMember(text, "font");
                    if (f != null) _font = f;
                    object c = FindMember(text, "color");
                    if (c != null) _textColor = c;
                }
                object button = FindMember(menuButton, "button");
                if (button == null) button = FindMember(menuButton, "Button");
                object graphic = button == null ? null : FindMember(button, "targetGraphic");
                if (graphic == null) graphic = FindMember(menuButton, "buttonImage");
                if (graphic != null)
                {
                    object s = FindMember(graphic, "sprite");
                    if (s != null) _buttonSprite = s;
                    object c = FindMember(graphic, "color");
                    if (c != null) _buttonColor = c;
                }
                object hi = FindMember(menuButton, "highlightColor");
                if (hi != null) _highlight = hi;

                // Panel background: walk up from the button to a parent with an Image that
                // has a sprite. The menu column itself is plain, its container is skinned.
                object go = GoOf(menuButton);
                object t = go == null ? null : FindMember(go, "transform");
                for (int i = 0; i < 6 && t != null; i++)
                {
                    // Transform has no "image" property. Go through Component.GetComponent
                    // with the Image Type resolved by name, exactly like the other panels.
                    object image = ComponentOf(t, "UnityEngine.UI.Image");
                    if (image != null)
                    {
                        object s = FindMember(image, "sprite");
                        // Prefer a sprite with a nine-slice border: a plain fill sprite
                        // stretched across a 620px card looks wrong, and slicing a borderless
                        // sprite is worse. Only bordered sprites are safe as panel skins.
                        if (s != null && _panelSprite == null && HasBorder(s))
                        {
                            _panelSprite = s;
                            object c = FindMember(image, "color");
                            if (c != null) _panelColor = c;
                        }
                    }
                    t = FindMember(t, "parent");
                }
                // A bordered panel sprite is also a safe input background. Kept separate so
                // a dedicated native field sprite can replace it later without touching panel.
                if (_inputSprite == null) _inputSprite = _panelSprite;

                // Only slice sprites that actually declare a border.
                _sliceButtons = HasBorder(_buttonSprite);
                _slicePanel = HasBorder(_panelSprite);

                _captured = _font != null || _buttonSprite != null || _panelSprite != null;
                if (_captured)
                    ModPackLog.Info("native skin captured | font=" + (_font != null)
                        + " buttonSprite=" + (_buttonSprite != null)
                        + " panelSprite=" + (_panelSprite != null));
                else
                    ModPackLog.VerboseInfo("native skin: nothing to capture, keeping flat colours");
            }
            catch (Exception e)
            {
                ModPackLog.Warn("native skin capture failed: " + e.Message);
            }
            return _captured;
        }

        /// <summary>Apply the captured TMP font to one of our labels. False = caller fallback.</summary>
        public static bool SkinLabel(object text)
        {
            if (text == null || _font == null) return false;
            return Set(text, "font", _font);
        }

        /// <summary>Apply the captured native label tint.</summary>
        public static bool SkinTextColor(object text)
        {
            if (text == null || _textColor == null) return false;
            return Set(text, "color", _textColor);
        }

        /// <summary>
        /// Skin an Image we just added to a button: native sprite, native tint, sliced only
        /// when the sprite has a border (otherwise Simple), and raycast enabled. Returns
        /// false when no sprite was captured so the caller keeps its flat-colour fallback —
        /// an Image with no sprite and no colour would be invisible.
        /// </summary>
        public static bool SkinButtonImage(object image)
        {
            if (image == null || _buttonSprite == null) return false;
            Set(image, "sprite", _buttonSprite);
            if (_buttonColor != null) Set(image, "color", _buttonColor);
            SetEnum(image, "type", _sliceButtons ? "Sliced" : "Simple");
            Set(image, "raycastTarget", true);
            return true;
        }

        /// <summary>Skin the card/panel background with the native sprite and tint.</summary>
        public static bool SkinPanelImage(object image)
        {
            if (image == null || _panelSprite == null) return false;
            Set(image, "sprite", _panelSprite);
            if (_panelColor != null) Set(image, "color", _panelColor);
            SetEnum(image, "type", _slicePanel ? "Sliced" : "Simple");
            Set(image, "raycastTarget", true);
            return true;
        }

        /// <summary>Skin an input field background; falls back to the panel sprite.</summary>
        public static bool SkinInputImage(object image)
        {
            if (image == null || _inputSprite == null) return false;
            Set(image, "sprite", _inputSprite);
            SetEnum(image, "type", _slicePanel ? "Sliced" : "Simple");
            Set(image, "raycastTarget", true);
            return true;
        }

        /// <summary>Expose the captured font so existing BorrowFont paths can share it.</summary>
        public static object Font { get { return _font; } }

        // ---- reflection helpers, no uGUI types in signatures ----------------------

        private static object GoOf(object componentOrGo)
        {
            if (componentOrGo == null) return null;
            object go = FindMember(componentOrGo, "gameObject");
            return go ?? componentOrGo;
        }

        /// <summary>Component.GetComponent(Type) via reflection, Type resolved by name.</summary>
        private static object ComponentOf(object component, string typeName)
        {
            if (component == null) return null;
            try
            {
                Type t = ReflectionUtil.FindType(typeName);
                if (t == null) return null;
                MethodInfo gc = component.GetType().GetMethod("GetComponent",
                    BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(Type) }, null);
                return gc == null ? null : gc.Invoke(component, new object[] { t });
            }
            catch (Exception) { return null; }
        }

        /// <summary>True when a Sprite declares a nine-slice border (any component > 0).</summary>
        private static bool HasBorder(object sprite)
        {
            if (sprite == null) return false;
            try
            {
                object border = FindMember(sprite, "border");
                if (border == null) return false;
                string[] parts = { "x", "y", "z", "w" };
                for (int i = 0; i < parts.Length; i++)
                {
                    object v = FindMember(border, parts[i]);
                    if (v != null && Convert.ToSingle(v) > 0.01f) return true;
                }
            }
            catch (Exception) { }
            return false;
        }

        /// <summary>
        /// Read a field/property by name, with a small alias table for the handful of
        /// members whose names differ between MenuButton, Button and Image.
        /// </summary>
        private static object FindMember(object target, string name)
        {
            if (target == null) return null;
            if (name == "GetComponent<Image>")
            {
                try
                {
                    MethodInfo gc = target.GetType().GetMethod("GetComponent",
                        BindingFlags.Public | BindingFlags.Instance,
                        null, Type.EmptyTypes, null);
                    // A generic GetComponent needs a closed type we cannot name offline;
                    // the "image" property below covers the common case.
                    if (gc != null && !gc.IsGenericMethodDefinition)
                        return gc.Invoke(target, null);
                }
                catch (Exception) { }
                return null;
            }
            try
            {
                PropertyInfo p = target.GetType().GetProperty(name,
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (p != null && p.CanRead) return p.GetValue(target, null);
                FieldInfo f = target.GetType().GetField(name,
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                return f == null ? null : f.GetValue(target);
            }
            catch (Exception) { return null; }
        }

        private static bool Set(object target, string member, object value)
        {
            if (target == null || value == null) return false;
            try
            {
                PropertyInfo p = target.GetType().GetProperty(member,
                    BindingFlags.Public | BindingFlags.Instance);
                if (p != null && p.CanWrite)
                {
                    p.SetValue(target, value, null);
                    return true;
                }
                FieldInfo f = target.GetType().GetField(member,
                    BindingFlags.Public | BindingFlags.Instance);
                if (f != null)
                {
                    f.SetValue(target, value);
                    return true;
                }
            }
            catch (Exception) { }
            return false;
        }

        private static bool SetEnum(object target, string member, string name)
        {
            if (target == null) return false;
            try
            {
                PropertyInfo p = target.GetType().GetProperty(member,
                    BindingFlags.Public | BindingFlags.Instance);
                if (p == null || !p.CanWrite) return false;
                object value = Enum.Parse(p.PropertyType, name);
                p.SetValue(target, value, null);
                return true;
            }
            catch (Exception) { return false; }
        }
    }
}
