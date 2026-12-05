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
        private static object _fontMaterial;  // the native TMP material preset, when present
        private static object _buttonSprite;  // Sprite used by the native MenuButton
        private static object _panelSprite;   // Sprite used by the native menu panel
        private static object _inputSprite;   // Sprite used by a native input/field
        private static object _buttonColor;   // UnityEngine.Color, native button tint
        private static object _panelColor;    // UnityEngine.Color, native panel tint
        private static object _textColor;     // UnityEngine.Color, native label tint
        private static object _highlight;     // UnityEngine.Color, native hover tint
        private static object _highlightText, _disabledText, _pressedTint;
        private static object _hoverSprite, _pressedSprite;
        private static bool _captured;
        private static object _source;
        private static bool _sliceButtons;  // true only when the captured sprite has a border
        private static bool _slicePanel;
        private static float _buttonBorderV; // vertical border sum (top+bottom) in pixels
        private static float _panelBorderV;

        public static bool Captured { get { return _captured; } }
        public static bool HasFont { get { return Alive(_font); } }
        public static bool HasButtonSprite { get { return Alive(_buttonSprite); } }
        public static bool HasPanelSprite { get { return Alive(_panelSprite); } }

        /// <summary>
        /// One line for the self-check page: what was captured and whether any reference
        /// has since been destroyed. Without this a player cannot tell whether the skin
        /// is active, and neither can we from a bug report.
        /// </summary>
        public static string Diagnostics()
        {
            return "skin=" + (_captured ? "on" : "off")
                   + " font=" + Alive(_font)
                   + " btn=" + Alive(_buttonSprite)
                   + " panel=" + Alive(_panelSprite)
                   + " sliceBtn=" + _sliceButtons + "/" + _slicePanel;
        }

        /// <summary>
        /// UnityEngine.Object overloads == so a destroyed object still has a non-null C#
        /// reference ("fake null"). A plain `x != null` therefore lies across a scene
        /// change. Check through the engine's own implicit bool conversion via reflection;
        /// on the offline host (no such type) every captured reference is a plain object.
        /// </summary>
        private static bool Alive(object o)
        {
            if (o == null) return false;
            try
            {
                Type objType = ReflectionUtil.FindType("UnityEngine.Object");
                if (objType == null || !objType.IsInstanceOfType(o)) return true;
                // Object.op_Implicit(Object) -> bool is the engine's truth test.
                MethodInfo op = objType.GetMethod("op_Implicit",
                    BindingFlags.Public | BindingFlags.Static, null,
                    new[] { objType }, null);
                if (op == null || op.ReturnType != typeof(bool)) return true;
                return (bool)op.Invoke(null, new object[] { o });
            }
            catch (Exception) { return false; }
        }

        public static void Reset()
        {
            _font = _fontMaterial = _buttonSprite = _panelSprite = _inputSprite = null;
            _buttonColor = _panelColor = _textColor = _highlight = null;
            _highlightText = _disabledText = _pressedTint = _hoverSprite = _pressedSprite = null;
            _captured = false;
            _source = null;
            _sliceButtons = false;
            _slicePanel = false;
            _buttonBorderV = 0f;
            _panelBorderV = 0f;
        }

        /// <summary>
        /// Capture the look from a live native menu. Accepts EscMenuCanvas / MenuCanvas
        /// (they expose settingsBtn) or a MenuButton / Image directly. Call once, early,
        /// from the native Awake/ShowPanel hook so a template exists before our panel opens.
        /// </summary>
        /// <summary>
        /// Re-capture when a scene change destroyed the borrowed objects. Called from the
        /// panel-open path so a fresh native menu is available. Partial captures are retried.
        /// </summary>
        public static bool Ensure(object nativeMenu)
        {
            if (nativeMenu == null) return _captured;
            if (_captured && ReferenceEquals(_source, nativeMenu)
                && Alive(_font) && Alive(_buttonSprite) && Alive(_panelSprite)
                && (_fontMaterial == null || Alive(_fontMaterial)))
                return true;
            return Capture(nativeMenu);
        }

        /// <summary>
        /// Drop references the engine has destroyed. Called by the session teardown and by
        /// any Skin call that finds a destroyed object, so the next Ensure() re-captures.
        /// </summary>
        public static void Invalidate()
        {
            Reset();
        }

        public static bool Capture(object nativeMenu)
        {
            if (nativeMenu == null) return _captured;
            if (_source != null && !ReferenceEquals(_source, nativeMenu)) Reset();
            // A partial capture must remain fillable, and scene-owned references can die.
            if (!Alive(_font)) _font = null;
            if (!Alive(_fontMaterial)) _fontMaterial = null;
            if (!Alive(_buttonSprite)) _buttonSprite = null;
            if (!Alive(_panelSprite)) _panelSprite = null;
            if (!Alive(_inputSprite)) _inputSprite = null;
            _source = nativeMenu;
            try
            {
                object menuButton = FindMember(nativeMenu, "settingsBtn");
                if (menuButton == null) menuButton = FindMember(nativeMenu, "continueBtn");
                if (menuButton == null) menuButton = nativeMenu;
                bool initialized = Equals(FindMember(menuButton, "Active"), true);

                // A MenuButton component carries buttonText (TMP) and Button (uGUI).
                object text = FindMember(menuButton, "buttonText");
                if (text != null)
                {
                    object f = FindMember(text, "font");
                    if (f != null) _font = f;
                    object material = FindMember(text, "fontSharedMaterial");
                    if (Alive(material)) _fontMaterial = material;
                    object c = initialized ? FindMember(menuButton, "_initTextColor") : null;
                    if (c == null) c = FindMember(text, "color");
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
                    object c = initialized ? FindMember(menuButton, "_initColor") : null;
                    if (c == null) c = FindMember(graphic, "color");
                    if (c != null) _buttonColor = c;
                }
                object hi = FindMember(menuButton, "highlightColor");
                if (hi != null) _highlight = hi;
                _highlightText = FindMember(menuButton, "highlightTextColor") ?? _highlightText;
                if (initialized) _disabledText = FindMember(menuButton, "deactiveColor") ?? _disabledText;
                _pressedTint = FindMember(FindMember(button, "colors"), "pressedColor") ?? _pressedTint;

                // Panel background: walk up from the button to a parent with an Image that
                // has a sprite. The menu column itself is plain, its container is skinned.
                object go = GoOf(menuButton);
                object changer = ComponentOf(go, "UI.MenuButtonSpriteChanger");
                object sprites = FindMember(changer, "spriteChangeData");
                object normalSprite = FindMember(sprites, "Normal");
                if (Alive(normalSprite)) _buttonSprite = normalSprite;
                _hoverSprite = FindMember(sprites, "PointerEnter");
                _pressedSprite = FindMember(sprites, "Clicked");
                object transform = go == null ? null : FindMember(go, "transform");
                object t = FindMember(transform, "parent");
                for (int i = 0; i < 6 && t != null; i++)
                {
                    // Transform has no "image" property. Go through Component.GetComponent
                    // with the Image Type resolved by name, exactly like the other panels.
                    object image = ComponentOf(t, "UnityEngine.UI.Image");
                    if (image != null && !ReferenceEquals(image, graphic))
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

                // Only slice sprites that actually declare a border. Record the vertical
                // border too: a sprite whose top+bottom exceeds a small control's height
                // would have its corners swallow the whole button and squeeze the label.
                _buttonBorderV = BorderVertical(_buttonSprite);
                _panelBorderV = BorderVertical(_panelSprite);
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
            if (text == null || !Alive(_font)) return false;
            bool applied = Set(text, "font", _font);
            if (applied && Alive(_fontMaterial)) Set(text, "fontSharedMaterial", _fontMaterial);
            return applied;
        }

        /// <summary>Apply the captured native label tint.</summary>
        public static bool SkinTextColor(object text)
        {
            if (text == null || !Alive(_textColor)) return false;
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
            if (image == null || !Alive(_buttonSprite))
            {
                if (_buttonSprite != null) Reset();   // destroyed by a scene change
                return false;
            }
            Set(image, "sprite", _buttonSprite);
            if (Alive(_buttonColor)) Set(image, "color", _buttonColor);
            bool sliced = _sliceButtons && SlicingSafe(image, _buttonBorderV);
            SetEnum(image, "type", sliced ? "Sliced" : "Simple");
            Set(image, "raycastTarget", true);
            return true;
        }

        /// <summary>Skin the card/panel background with the native sprite and tint.</summary>
        public static bool SkinPanelImage(object image)
        {
            if (image == null || !Alive(_panelSprite))
            {
                if (_panelSprite != null) Reset();
                return false;
            }
            Set(image, "sprite", _panelSprite);
            if (Alive(_panelColor)) Set(image, "color", _panelColor);
            bool sliced = _slicePanel && SlicingSafe(image, _panelBorderV);
            SetEnum(image, "type", sliced ? "Sliced" : "Simple");
            Set(image, "raycastTarget", true);
            return true;
        }

        /// <summary>Skin an input field background; falls back to the panel sprite.</summary>
        public static bool SkinInputImage(object image)
        {
            if (image == null || !Alive(_inputSprite))
            {
                if (_inputSprite != null) Reset();
                return false;
            }
            Set(image, "sprite", _inputSprite);
            if (Alive(_panelColor)) Set(image, "color", _panelColor);
            bool sliced = _slicePanel && SlicingSafe(image, _panelBorderV);
            SetEnum(image, "type", sliced ? "Sliced" : "Simple");
            Set(image, "raycastTarget", true);
            return true;
        }

        /// <summary>Expose the captured font so existing BorrowFont paths can share it.</summary>
        public static object Font { get { return Alive(_font) ? _font : null; } }

        internal static void ApplyButtonState(object image, object label, object normalImage, object normalText,
                                              bool enabled, bool hover, bool pressed, bool selected, bool primary)
        {
            object background = Alive(_buttonColor) ? _buttonColor : normalImage;
            object text = Alive(_textColor) ? _textColor : normalText;
            object sprite = _buttonSprite;
            if (!enabled)
            {
                background = Multiply(background, .65f, .65f, .65f, 1f);
                text = Alive(_disabledText) ? _disabledText : ColorLike(text, 75f / 255f, 75f / 255f, 75f / 255f, 1f);
            }
            else
            {
                if (hover || selected)
                {
                    background = Alive(_highlight) ? _highlight : Multiply(background, 1.35f, 1.35f, 1.35f, 1f);
                    text = Alive(_highlightText) ? _highlightText : ColorLike(text, 1f, 1f, 1f, 1f);
                    if (hover && Alive(_hoverSprite)) sprite = _hoverSprite;
                }
                if (selected || primary && !hover)
                    text = ColorLike(text, .97f, .82f, .58f, 1f);
                if (pressed)
                {
                    background = Multiply(background, FieldOr(_pressedTint, "r", .78f),
                        FieldOr(_pressedTint, "g", .78f), FieldOr(_pressedTint, "b", .78f), FieldOr(_pressedTint, "a", 1f));
                    if (Alive(_pressedSprite)) sprite = _pressedSprite;
                }
            }
            if (image != null)
            {
                if (Alive(sprite))
                {
                    Set(image, "sprite", sprite);
                    SetEnum(image, "type", SlicingSafe(image, BorderVertical(sprite)) ? "Sliced" : "Simple");
                }
                Set(image, "color", background);
            }
            Set(label, "color", text);
        }

        private static float FieldOr(object value, string name, float fallback)
        {
            object field = FindMember(value, name);
            return field == null ? fallback : Convert.ToSingle(field);
        }

        private static object Multiply(object color, float r, float g, float b, float a)
        {
            return ColorLike(color, FieldOr(color, "r", 1f) * r, FieldOr(color, "g", 1f) * g,
                FieldOr(color, "b", 1f) * b, FieldOr(color, "a", 1f) * a);
        }

        private static object ColorLike(object sample, float r, float g, float b, float a)
        {
            if (sample == null) return null;
            try
            {
                Type type = sample.GetType();
                ConstructorInfo create = type.GetConstructor(new[] { typeof(float), typeof(float), typeof(float), typeof(float) });
                if (create != null) return create.Invoke(new object[] { r, g, b, a });
                object value = Activator.CreateInstance(type);
                Set(value, "r", r); Set(value, "g", g); Set(value, "b", b); Set(value, "a", a);
                return value;
            }
            catch (Exception) { return sample; }
        }

        // ---- reflection helpers, no uGUI types in signatures ----------------------

        private static object GoOf(object componentOrGo)
        {
            if (componentOrGo == null) return null;
            object go = FindMember(componentOrGo, "gameObject");
            return go ?? componentOrGo;
        }

        /// <summary>Component.GetComponent(Type) via reflection, Type resolved by name.</summary>
        internal static object ComponentOf(object component, string typeName)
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
            return BorderVertical(sprite) > 0.01f || BorderHorizontal(sprite) > 0.01f;
        }

        /// <summary>top + bottom border of a Sprite (Vector4.y + Vector4.w), in pixels.</summary>
        private static float BorderVertical(object sprite)
        {
            object border = BorderOf(sprite);
            if (border == null) return 0f;
            return Field(border, "y") + Field(border, "w");
        }

        private static float BorderHorizontal(object sprite)
        {
            object border = BorderOf(sprite);
            if (border == null) return 0f;
            return Field(border, "x") + Field(border, "z");
        }

        private static object BorderOf(object sprite)
        {
            if (sprite == null) return null;
            try { return FindMember(sprite, "border"); }
            catch (Exception) { return null; }
        }

        private static float Field(object target, string name)
        {
            object v = FindMember(target, name);
            return v == null ? 0f : Convert.ToSingle(v);
        }

        /// <summary>
        /// Nine-slicing needs room: if the sprite's vertical border does not fit inside
        /// the control with margin for a label, the corners would eat the text. Read the
        /// Image's RectTransform height; when unknown (offline host) keep the safe Simple.
        /// </summary>
        private static bool SlicingSafe(object image, float borderV)
        {
            if (!HasBorder(FindMember(image, "sprite"))) return false;
            try
            {
                object t = ComponentOf(image, "UnityEngine.RectTransform");
                if (t == null) t = FindMember(image, "rectTransform");
                object size = FindMember(t, "rect");
                float h = Field(size, "height");
                if (h <= 0f) h = Field(FindMember(t, "sizeDelta"), "y");
                float w = Field(size, "width");
                if (w <= 0f) w = Field(FindMember(t, "sizeDelta"), "x");
                if (w < BorderHorizontal(FindMember(image, "sprite")) + 8f) return false;
                if (h <= 0f) return false;
                // Leave at least 8 px of unsliced middle for legible text.
                return h >= borderV + 8f;
            }
            catch (Exception) { return false; }
        }

        /// <summary>
        /// Read a field/property by name, with a small alias table for the handful of
        /// members whose names differ between MenuButton, Button and Image.
        /// </summary>
        internal static object FindMember(object target, string name)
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

        internal static bool Set(object target, string member, object value)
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

        internal static bool SetEnum(object target, string member, string name)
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
