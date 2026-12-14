using System;
using System.Reflection;

namespace IFZ.ModPack
{
    /// <summary>
    /// Samples visual properties from the current menu, load window, popup and edit field.
    /// Never instantiate the source: native components carry gameplay and localization listeners.
    /// Keep uGUI/TMP types out of signatures so the offline host can load this assembly.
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
        private static object _input, _inputColor, _backdropColor, _dividerColor;
        private static object _buttonMaterial, _panelMaterial, _inputMaterial;
        private static ButtonLook _dialog;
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
                   + " menuTint=" + (_buttonColor != null)
                   + " dialog=" + (_dialog != null) + " input=" + Alive(_input)
                   + " sliceBtn=" + _sliceButtons + "/" + _slicePanel;
        }

        /// <summary>
        /// UnityEngine.Object overloads == so a destroyed object still has a non-null C#
        /// reference ("fake null"). A plain `x != null` therefore lies across a scene
        /// change. Use Unity's own comparison for engine objects and normal null checks for values.
        /// </summary>
        private static bool Alive(object o) { return NativeMount.Alive(o); }

        public static void Reset()
        {
            _font = _fontMaterial = _buttonSprite = _panelSprite = _inputSprite = null;
            _buttonColor = _panelColor = _textColor = _highlight = null;
            _highlightText = _disabledText = _pressedTint = _hoverSprite = _pressedSprite = null;
            _input = _inputColor = _backdropColor = _dividerColor = null;
            _buttonMaterial = _panelMaterial = _inputMaterial = null;
            _dialog = null;
            _captured = false;
            _source = null;
            _sliceButtons = false;
            _slicePanel = false;
            _buttonBorderV = 0f;
            _panelBorderV = 0f;
        }

        /// <summary>
        /// Re-capture when a scene change destroyed the borrowed objects. Called from the
        /// panel-open path so a fresh native menu is available. Partial captures are retried.
        /// </summary>
        public static bool Ensure(object nativeMenu)
        {
            if (!Alive(nativeMenu))
            {
                if (!Alive(_source)) Reset();
                return _captured;
            }
            if (_captured && ReferenceEquals(_source, nativeMenu)
                && Alive(_font) && (_buttonSprite == null ? _buttonColor != null : Alive(_buttonSprite))
                && Alive(_panelSprite) && Alive(_input) && Alive(_inputSprite)
                && _dialog != null && _dialog.Valid && (_fontMaterial == null || Alive(_fontMaterial)))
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
            if (!Alive(nativeMenu)) return Ensure(null);
            bool newOwner = !ReferenceEquals(_source, nativeMenu);
            Reset();
            _source = nativeMenu;
            try
            {
                object menuButton = FindMember(nativeMenu, "settingsBtn");
                if (!Alive(menuButton)) menuButton = FindMember(nativeMenu, "continueBtn") ?? FindMember(nativeMenu, "continueGameBtn");
                if (!Alive(menuButton)) menuButton = nativeMenu;
                bool initialized = Equals(FindMember(menuButton, "Active"), true);

                // A MenuButton component carries buttonText (TMP) and Button (uGUI).
                object text = FindMember(menuButton, "buttonText");
                if (text != null)
                {
                    object f = FindMember(text, "font");
                    if (Alive(f)) _font = f;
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
                    if (Alive(s)) _buttonSprite = s;
                    _buttonMaterial = ImageMaterial(graphic);
                    object c = initialized ? FindMember(menuButton, "_initColor") : null;
                    if (c == null) c = FindMember(graphic, "color");
                    if (c != null) _buttonColor = c;
                }
                object hi = FindMember(menuButton, "highlightColor");
                if (hi != null) _highlight = hi;
                _highlightText = FindMember(menuButton, "highlightTextColor") ?? _highlightText;
                if (initialized) _disabledText = FindMember(menuButton, "deactiveColor") ?? _disabledText;
                _pressedTint = FindMember(FindMember(button, "colors"), "pressedColor") ?? _pressedTint;

                // Both shipped menu columns are flat tinted Images. The resizable panel
                // lives on the load window, a sibling rather than an ancestor of the column.
                object go = GoOf(menuButton);
                object changer = ComponentOf(go, "UI.MenuButtonSpriteChanger");
                object sprites = FindMember(changer, "spriteChangeData");
                object normalSprite = FindMember(sprites, "Normal");
                if (Alive(normalSprite)) _buttonSprite = normalSprite;
                _hoverSprite = FindMember(sprites, "PointerEnter");
                _pressedSprite = FindMember(sprites, "Clicked");
                object parent = FindMember(FindMember(go, "transform"), "parent");
                _backdropColor = FindMember(ComponentOf(FindMember(nativeMenu, "menuPanel"), "UnityEngine.UI.Image"), "color");
                object window = FindMember(FindMember(nativeMenu, "_decisionPopupController"), "decisionPopupWindow");
                object prefab = FindMember(window, "buttonPrefab");
                _dialog = ButtonLook.Read(FindMember(prefab, "button"), FindMember(prefab, "label"), true);
                _dividerColor = FindMember(ChildImage(window, "Line"), "color");
                object panel = ChildImage(FindMember(nativeMenu, "_loadWindow"), "BackgroundMenuPanel");
                if (!Alive(FindMember(panel, "sprite"))) panel = ParentPanel(parent);
                if (panel == null) panel = ChildImage(window, "Panel");
                if (panel != null)
                {
                    _panelSprite = FindMember(panel, "sprite");
                    _panelColor = FindMember(panel, "color");
                    _panelMaterial = ImageMaterial(panel);
                }
                CaptureInput(nativeMenu);

                // Only slice sprites that actually declare a border. Record the vertical
                // border too: a sprite whose top+bottom exceeds a small control's height
                // would have its corners swallow the whole button and squeeze the label.
                _buttonBorderV = BorderVertical(_buttonSprite);
                _panelBorderV = BorderVertical(_panelSprite);
                _sliceButtons = HasBorder(_buttonSprite);
                _slicePanel = HasBorder(_panelSprite);

                _captured = _font != null || _buttonSprite != null || _buttonColor != null || _panelSprite != null;
                if (newOwner) ModPackLog.Info("native skin | " + Diagnostics());
            }
            catch (Exception e)
            {
                ModPackLog.Warn("native skin capture failed: " + e.Message);
            }
            return _captured;
        }

        internal static object ChildImage(object owner, string child)
        {
            object parent = FindMember(owner, "transform");
            if (!Alive(parent)) return null;
            try
            {
                MethodInfo find = parent.GetType().GetMethod("Find", new[] { typeof(string) });
                return ComponentOf(find?.Invoke(parent, new object[] { child }), "UnityEngine.UI.Image");
            }
            catch (Exception) { return null; }
        }

        private static object ParentPanel(object t)
        {
            for (int i = 0; i < 6 && Alive(t); i++, t = FindMember(t, "parent"))
            {
                object image = ComponentOf(t, "UnityEngine.UI.Image");
                object sprite = FindMember(image, "sprite");
                if (Alive(sprite) && HasBorder(sprite)) return image;
            }
            return null;
        }

        // Never read materialForRendering: stencil/mask variants belong to the source hierarchy.
        private static object ImageMaterial(object image)
        {
            object material = FindMember(image, "material");
            return Alive(material) && !ReferenceEquals(material, FindMember(image, "defaultMaterial")) ? material : null;
        }

        private static void CaptureInput(object menu)
        {
            object customize = FindMember(menu, "customizeWindow");
            Type namesType = ReflectionUtil.FindType("GameCustomization.NamesSettings");
            if (Alive(customize) && namesType != null)
            {
                try
                {
                    MethodInfo get = customize.GetType().GetMethod("GetComponentInChildren", new[] { typeof(Type), typeof(bool) });
                    object names = get?.Invoke(customize, new object[] { namesType, true });
                    _input = FindMember(names, "zoneInputField");
                }
                catch (Exception e) { ModPackLog.VerboseInfo("native field sample: " + ModPackLog.Detail(e)); }
            }
            if (!Alive(_input)) _input = FindMember(FindMember(menu, "_bugReportWindow"), "titleInputField");
            object image = FindMember(_input, "targetGraphic");
            if (!Alive(FindMember(image, "sprite"))) image = ComponentOf(_input, "UnityEngine.UI.Image");
            _inputSprite = FindMember(image, "sprite");
            if (Alive(_inputSprite))
            {
                _inputColor = FindMember(image, "color");
                _inputMaterial = ImageMaterial(image);
            }
            else
            {
                _inputSprite = _panelSprite;
                _inputMaterial = _panelMaterial;
            }
        }

        internal static void StyleInput(object input)
        {
            if (!Alive(input) || !Alive(_input) || _inputColor == null) return;
            // A first-party field also has a validator, listeners, edit history and text.
            // Copy only its visual properties. The destination owns the viewport and limits.
            foreach (string key in new[] { "colors", "caretWidth", "caretBlinkRate", "selectionColor", "customCaretColor" })
                Set(input, key, FindMember(_input, key));
            if (Equals(FindMember(_input, "customCaretColor"), true)) Set(input, "caretColor", FindMember(_input, "caretColor"));
            object text = FindMember(input, "textComponent");
            object placeholder = FindMember(input, "placeholder");
            CopyTextStyle(FindMember(_input, "textComponent"), text);
            object source = FindMember(_input, "placeholder");
            if (Alive(FindMember(source, "font"))) CopyTextStyle(source, placeholder);
            else Set(placeholder, "color", Multiply(FindMember(text, "color"), 1f, 1f, 1f, .72f));
        }

        private static void CopyTextStyle(object from, object to)
        {
            if (!Alive(from) || !Alive(to)) return;
            object font = FindMember(from, "font"), material = FindMember(from, "fontSharedMaterial");
            if (Alive(font) && Set(to, "font", font) && Alive(material)) Set(to, "fontSharedMaterial", material);
            Set(to, "color", FindMember(from, "color"));
        }

        internal static bool SkinLocalPanel(object image, object owner)
        {
            if (!Alive(image) || !Alive(owner)) return false;
            object source = ComponentOf(owner, "UnityEngine.UI.Image");
            object sprite = FindMember(source, "sprite");
            object color = FindMember(source, "color");
            if (source == null || (sprite != null && !HasBorder(sprite)) || FieldOr(color, "a", 1f) < .5f)
            {
                source = ParentPanel(FindMember(FindMember(owner, "transform"), "parent"));
                sprite = FindMember(source, "sprite");
                color = FindMember(source, "color");
            }
            if (source == null || ReferenceEquals(source, image)) return false;
            if (Alive(sprite))
            {
                Set(image, "sprite", sprite);
                SetEnum(image, "type", SlicingSafe(image, BorderVertical(sprite)) ? "Sliced" : "Simple");
            }
            Set(image, "material", ImageMaterial(source));
            Set(image, "raycastTarget", false);
            return Set(image, "color", color) || Alive(sprite);
        }

        internal static bool SkinAccent(object graphic)
        {
            return Set(graphic, "color", _highlightText ?? _dialog?.Text ?? _textColor);
        }

        internal static bool SkinDivider(object graphic)
        {
            Set(graphic, "raycastTarget", false);
            return Set(graphic, "color", _dividerColor ?? _dialog?.Highlight ?? _highlight);
        }

        internal static bool SkinSection(object image, bool selected)
        {
            Set(image, "raycastTarget", false);
            object color = selected ? _dialog?.Highlight ?? _highlight : _dialog?.Normal ?? _buttonColor;
            return Set(image, "color", selected ? color : Multiply(color, 1f, 1f, 1f, .58f));
        }

        internal static bool SkinBackdrop(object image)
        {
            Set(image, "raycastTarget", true);
            return Set(image, "color", _backdropColor ?? Multiply(_panelColor, 1f, 1f, 1f, .75f));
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
        /// Normal menu buttons on both canvases are tinted Images with no sprite.
        /// </summary>
        public static bool SkinButtonImage(object image)
        {
            if (!Alive(image)) return false;
            Set(image, "raycastTarget", true);
            if (Alive(_buttonMaterial)) Set(image, "material", _buttonMaterial);
            if (!Alive(_buttonSprite)) return Set(image, "color", _buttonColor);
            Set(image, "sprite", _buttonSprite);
            if (Alive(_buttonColor)) Set(image, "color", _buttonColor);
            bool sliced = _sliceButtons && SlicingSafe(image, _buttonBorderV);
            SetEnum(image, "type", sliced ? "Sliced" : "Simple");
            return true;
        }

        /// <summary>Skin the card/panel background with the native sprite and tint.</summary>
        public static bool SkinPanelImage(object image)
        {
            if (!Alive(image)) return false;
            Set(image, "raycastTarget", true);
            if (Alive(_panelMaterial)) Set(image, "material", _panelMaterial);
            if (!Alive(_panelSprite)) return Set(image, "color", _panelColor);
            Set(image, "sprite", _panelSprite);
            if (Alive(_panelColor)) Set(image, "color", _panelColor);
            bool sliced = _slicePanel && SlicingSafe(image, _panelBorderV);
            SetEnum(image, "type", sliced ? "Sliced" : "Simple");
            return true;
        }

        /// <summary>Skin an input field background; falls back to the panel sprite.</summary>
        public static bool SkinInputImage(object image)
        {
            if (!Alive(image)) return false;
            if (!Alive(_inputSprite)) return SkinPanelImage(image);
            Set(image, "sprite", _inputSprite);
            if (Alive(_inputMaterial)) Set(image, "material", _inputMaterial);
            Set(image, "color", _inputColor ?? _panelColor);
            bool sliced = SlicingSafe(image, BorderVertical(_inputSprite));
            SetEnum(image, "type", sliced ? "Sliced" : "Simple");
            Set(image, "raycastTarget", true);
            return true;
        }

        /// <summary>Expose the captured font so existing BorrowFont paths can share it.</summary>
        public static object Font { get { return Alive(_font) ? _font : null; } }

        // Keep a value snapshot per binding. An open module must not change style when
        // another menu wakes, nor retain a reference to a source button's gameplay code.
        internal sealed class ButtonLook
        {
            internal object Normal, Highlight, Pressed, Disabled, Text, Sprite, HoverSprite, DownSprite;
            private object _material, _textFont, _textMaterial;
            internal bool Valid { get { return (Sprite == null || Alive(Sprite)) && (_material == null || Alive(_material))
                && (_textFont == null || Alive(_textFont)) && (_textMaterial == null || Alive(_textMaterial)); } }

            internal static ButtonLook Read(object source, object label, bool dialog)
            {
                if (!Alive(source)) return null;
                object graphic = FindMember(source, "targetGraphic");
                object sprite = FindMember(graphic, "sprite");
                object color = FindMember(graphic, "color");
                if (color == null || !Alive(graphic) || FieldOr(color, "a", 1f) <= .05f) return null;
                object colors = FindMember(source, "colors");
                string transition = Convert.ToString(FindMember(source, "transition"));
                bool tint = transition == "ColorTint";
                // Local answer buttons are flat ColorTint images. A square icon is never a button background.
                if (!dialog && (Alive(sprite) ? !HasBorder(sprite) : !tint || FindMember(colors, "normalColor") == null)) return null;
                object normal = tint ? Tint(color, colors, "normalColor") : color;
                if (normal == null || FieldOr(normal, "a", 1f) <= .05f) return null;
                object swap = transition == "SpriteSwap" ? FindMember(source, "spriteState") : null;
                return new ButtonLook
                {
                    Normal = normal,
                    Highlight = tint ? Tint(color, colors, "highlightedColor") : null,
                    Pressed = tint ? Tint(color, colors, "pressedColor") : null,
                    Disabled = tint ? Tint(color, colors, "disabledColor") : null,
                    _material = ImageMaterial(graphic), Text = FindMember(label, "color"),
                    _textFont = FindMember(label, "font"), _textMaterial = FindMember(label, "fontSharedMaterial"),
                    Sprite = sprite, HoverSprite = FindMember(swap, "highlightedSprite"), DownSprite = FindMember(swap, "pressedSprite")
                };
            }

            private static object Tint(object color, object colors, string key)
            {
                object tint = FindMember(colors, key);
                if (tint == null) return null;
                float m = FieldOr(colors, "colorMultiplier", 1f);
                return Multiply(color, FieldOr(tint, "r", 1f) * m, FieldOr(tint, "g", 1f) * m,
                    FieldOr(tint, "b", 1f) * m, FieldOr(tint, "a", 1f) * m);
            }

            internal void Bind(object image, object label)
            {
                if (Alive(_material)) Set(image, "material", _material);
                if (Sprite == null && Alive(FindMember(image, "sprite"))) Clear(image, "sprite");
                if (Alive(_textFont) && Set(label, "font", _textFont) && Alive(_textMaterial)) Set(label, "fontSharedMaterial", _textMaterial);
                Set(label, "color", Text);
            }
        }

        internal static ButtonLook ContentButton(object local)
        {
            ButtonLook look = ButtonLook.Read(local, null, false);
            if (look != null && look.Valid) return look;
            return _dialog != null && _dialog.Valid ? _dialog : null;
        }

        internal static void ApplyButtonState(object image, object label, object normalImage, object normalText,
                                              bool enabled, bool hover, bool pressed, bool selected, bool primary, ButtonLook look)
        {
            object background = look == null ? _buttonColor ?? normalImage : look.Normal ?? normalImage;
            object text = look == null ? _textColor ?? normalText : look.Text ?? normalText;
            object sprite = look == null ? _buttonSprite : look.Sprite;
            if (!enabled)
            {
                background = look?.Disabled ?? Multiply(background, .65f, .65f, .65f, 1f);
                text = look == null && _disabledText != null ? _disabledText : Multiply(text, 1f, 1f, 1f, .55f);
            }
            else
            {
                if (hover || selected || primary)
                {
                    if (hover || selected) background = look?.Highlight ?? _highlight ?? Multiply(background, 1.35f, 1.35f, 1.35f, 1f);
                    else if (look?.Highlight != null) background = Multiply(look.Highlight, .8f, .8f, .8f, 1f);
                    text = look?.Text ?? _highlightText ?? ColorLike(text, 1f, 1f, 1f, 1f);
                    object over = look == null ? _hoverSprite : look.HoverSprite;
                    if (hover && Alive(over)) sprite = over;
                }
                if (pressed)
                {
                    background = look?.Pressed ?? Multiply(background, FieldOr(_pressedTint, "r", .78f),
                        FieldOr(_pressedTint, "g", .78f), FieldOr(_pressedTint, "b", .78f), FieldOr(_pressedTint, "a", 1f));
                    object down = look == null ? _pressedSprite : look.DownSprite;
                    if (Alive(down)) sprite = down;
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

        private static void Clear(object target, string member)
        {
            try
            {
                PropertyInfo property = target.GetType().GetProperty(member);
                if (property != null) property.SetValue(target, null, null);
                else target.GetType().GetField(member)?.SetValue(target, null);
            }
            catch (Exception e) { ModPackLog.VerboseInfo("native image reset: " + ModPackLog.Detail(e)); }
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
