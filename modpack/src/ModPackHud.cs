using System;
using System.IO;
using System.Reflection;
using System.Collections.Generic;
using UnityEngine;

namespace IFZ.ModPack
{
    /// <summary>
    /// Runtime HUD overlay. IMPORTANT: this class holds NO compile-time reference to
    /// UnityEngine.UI / TextMeshPro. Every UI object is created through reflection, so the
    /// offline .NET 8 harness (which has no UI assemblies) can still compile and test the pure
    /// text logic, while the real Mono game builds a genuine uGUI Canvas at runtime.
    ///
    /// Why reflection instead of a prefab: the game ships its UI as packed prefabs in
    /// resources.assets, and an external AssetBundle is not loaded by the game at all. A
    /// prefab we ship cannot be deserialised into the game's type universe. Runtime creation
    /// through the engine's own public API is the supported path.
    ///
    /// Sprites: Texture2D.LoadImage + Sprite.Create can turn ANY PNG on disk into a real Sprite
    /// at runtime, so new UI art needs no atlas rebuild and no game file replacement.
    /// </summary>
    public static class ModPackHud
    {
        private static object _root;
        private static object _text;
        private static object _image;
        private static object _decisionRoot;
        private static object _decisionText;
        private static object _decisionImage;
        private static object _decisionAccent;
        private static float _decisionT;
        private static float _decisionTarget;
        private static bool _decisionPanelActive;
        private static bool _decisionAnimated = true;
        private static MethodInfo _decisionSetActive;
        private const float DecisionBaseY = 170f;
        private static string _line1 = "";
        private static string _line2 = "";
        private static float _holdUntil;
        private static string _line3 = "";
        private static string _damageLine = "";
        private static string _moraleLine = "";
        private static string _netLine = "";
        private static string _decision = "";
        private static bool _warned;
        /// <summary>Rows the panel can actually hold. Derived from height and font size in
        /// Apply(); a config with a taller panel gets more rows, a bigger font fewer.</summary>
        private static int _maxLines = 5;
        /// <summary>Last t whose colours/transform were written, so a settled panel stops
        /// rebuilding Color objects and re-resolving types sixty times a second.</summary>
        private static float _visualApplied = -1f;

        public static bool Created { get { return NativeMount.Alive(_root); } }
        public static string Text { get { return Combine(); } }
        public static string DecisionText { get { return _decision; } }

        public static void SetSolarTerm(string line) { _line1 = line ?? ""; Refresh(); }
        public static void SetStatus(string line) { _line2 = line ?? ""; _holdUntil = 0f; Refresh(); }

        /// <summary>The same line, protected from the routine 30-frame refresh for a while.
        /// The update warning used to be overwritten within half a second, before the HUD
        /// was even built.</summary>
        public static void SetStatus(string line, float holdSeconds)
        {
            _line2 = line ?? "";
            _holdUntil = holdSeconds > 0f ? UnityEngine.Time.unscaledTime + holdSeconds : 0f;
            Refresh();
        }

        /// <summary>True while a held line must not be replaced by the routine refresh.</summary>
        public static bool StatusHeld
        {
            get { return _holdUntil > 0f && UnityEngine.Time.unscaledTime < _holdUntil; }
        }
        /// <summary>Third line: transient layer state (decoy countdown). Empty clears it.</summary>
        public static void SetDecoyLine(string line) { _line3 = line ?? ""; Refresh(); }

        /// <summary>Damage line: names the worst broken structure. Empty hides it, so a
        /// healthy base shows nothing at all.</summary>
        public static void SetDamageLine(string line) { _damageLine = line ?? ""; Refresh(); }

        /// <summary>Morale line: only rendered while the colony is in a low mood tier.</summary>
        public static void SetMoraleLine(string line) { _moraleLine = line ?? ""; Refresh(); }

        /// <summary>Fourth line: multiplayer status (peer, latency, pact, chat). Empty clears.</summary>
        public static void SetNetLine(string line) { _netLine = line ?? ""; Refresh(); }
        public static void SetDecision(string text)
        {
            string next = text ?? "";
            if (_decision == next) return;
            _decision = next;
            if (_decisionText == null) return;   // HUD not built yet
            if (next.Length == 0)
            {
                _decisionTarget = 0f;            // animate out; Tick deactivates at the end
                return;
            }
            _decisionTarget = 1f;
            _decisionT = 0f;                     // a new demand pops in again
            SetPanelActive(true);
            _visualApplied = -1f;                // 换了一条诉求，旧的缓存值作废
            ApplyDecisionVisual(0f);
            RefreshDecision();
        }

        public static string Combine()
        {
            // 面板能放几行，取决于 Height 和 FontSize，不能写死。默认 96px / 15pt 正好
            // 五行；把字号调大到 18pt 时还塞五行就会被裁掉最后一行——而那通常是联机状态。
            string[] display = { _line1, _line2, _damageLine, _moraleLine, _line3, _netLine };
            int[] priority = { 6, 1, 3, 5, 4, 2 };   // 数字越大越先被丢
            return Compose(display, priority, _maxLines);
        }

        /// <summary>How many rows fit in the panel. Kept as a thin alias so callers and
        /// tests read the same numbers as the other labels.</summary>
        internal static int MaxLines(float height, int fontSize)
        {
            return UiText.MaxLines(height, fontSize);
        }

        /// <summary>按 display 顺序拼接，超过 max 行时丢弃 priority 最大（最不重要）的行。</summary>
        internal static string Compose(string[] display, int[] priority, int max)
        {
            int n = Math.Min(display.Length, priority.Length);
            var keep = new bool[n];
            int count = 0;
            for (int i = 0; i < n; i++)
            {
                keep[i] = !string.IsNullOrEmpty(display[i]);
                if (keep[i]) count++;
            }
            while (count > max)
            {
                int victim = -1, worst = int.MinValue;
                for (int i = 0; i < n; i++)
                {
                    if (!keep[i]) continue;
                    if (priority[i] > worst) { worst = priority[i]; victim = i; }
                }
                if (victim < 0) break;
                keep[victim] = false;
                count--;
            }
            var lines = new List<string>();
            for (int i = 0; i < n; i++)
                if (keep[i]) lines.Add(display[i]);
            return string.Join("\n", lines.ToArray());
        }

        public static string StatusLine(bool weather, bool logistics, float security, int budgetScale)
        {
            // The old line exposed layer switches and frame-budget internals. Players get
            // a chore first; otherwise a plain-language reading of the day.
            // audit F-005: "Armed" means the layer is enabled, not that a chore
            // exists. Gate on the live chore so the daily reading still renders.
            if (ContractBoard.Armed && ContractBoard.Active != null)
                return ContractBoard.StatusLine();
            // 只留玩家能行动的那一条：今晚安不安全。天气和库房都是自动跑的层，
            // 「天气有人盯着 / 库房还没清点」读起来像在等玩家去做点什么。
            string night = security > 0.66f ? "夜里安稳"
                          : (security > 0.33f ? "夜里有点动静" : "今夜难熬");
            string screen = budgetScale > 1 ? " · 画面略紧" : "";
            return "今日 | " + night + screen;
        }

        public static void Apply(HudSection section)
        {
            RemoveView();
            _warned = false;
            _decisionAnimated = section == null || section.DecisionAnimations;
            if (section == null || !section.Enabled) return;
            try
            {
                Type goType = ReflectionUtil.FindType("UnityEngine.GameObject");
                Type canvasType = ReflectionUtil.FindType("UnityEngine.Canvas");
                Type textType = ReflectionUtil.FindType("UnityEngine.UI.Text");
                if (goType == null || canvasType == null || textType == null)
                {
                    WarnOnce("uGUI types unavailable; HUD skipped (expected in the offline harness)");
                    return;
                }

                MethodInfo add = goType.GetMethod("AddComponent", new Type[] { typeof(Type) });
                if (add == null) { WarnOnce("GameObject.AddComponent(Type) unavailable"); return; }
                _uiGoType = goType;
                _uiTextType = textType;
                _uiImageType = ReflectionUtil.FindType("UnityEngine.UI.Image");
                _uiAdd = add;
                _uiButtonType = ReflectionUtil.FindType("UnityEngine.UI.Button");
                _fontName = section.FontName;
                _fontSize = section.FontSize;
                _visualApplied = -1f;
                // Several one-line rows stack here (sky, chores, link, alerts). A 56px
                // panel clipped the lower rows, so enforce a floor tall enough for five.
                float hudH = section.Height < 96f ? 96f : section.Height;
                _maxLines = MaxLines(hudH, _fontSize);

                _root = Activator.CreateInstance(goType, new object[] { "IFZ.ModPack.HUD" });
                object canvas = add.Invoke(_root, new object[] { canvasType });
                SetEnum(canvas, "renderMode", "ScreenSpaceOverlay");
                Set(canvas, "sortingOrder", 1000);
                DontDestroy(_root);

                Type scalerType = ReflectionUtil.FindType("UnityEngine.UI.CanvasScaler");
                if (scalerType != null) add.Invoke(_root, new object[] { scalerType });
                Type raycasterType = ReflectionUtil.FindType("UnityEngine.UI.GraphicRaycaster");
                if (raycasterType != null) add.Invoke(_root, new object[] { raycasterType });

                object panel = Activator.CreateInstance(goType, new object[] { "Panel" });
                Parent(panel, _root);
                Type imageType = ReflectionUtil.FindType("UnityEngine.UI.Image");
                if (imageType != null)
                {
                    _image = add.Invoke(panel, new object[] { imageType });
                    Set(_image, "raycastTarget", false);
                    // Bottom-left: the game owns the top-left with its resource and time
                    // panels, so a HUD there sat on top of vanilla UI. Bottom is clear.
                    Rect(panel, 0f, 0f, 0f, 0f, 0f, 0f,
                         section.ScreenX, section.ScreenY, section.Width, hudH);
                    object sprite = string.IsNullOrEmpty(section.IconPng)
                        ? null : LoadSpriteFromPng(AssetPath(section.IconPng));
                    if (sprite != null)
                    {
                        Set(_image, "sprite", sprite);
                        SetColor(_image, "color", 1f, 1f, 1f, 1f);
                    }
                    else SetColor(_image, "color", 0.04f, 0.06f, 0.09f, 0.72f);
                }

                object label = Activator.CreateInstance(goType, new object[] { "Label" });
                Parent(label, panel);
                _text = add.Invoke(label, new object[] { textType });
                SetFont(_text, section.FontName, section.FontSize);
                SetColor(_text, "color", 0.93f, 0.95f, 0.88f, 1f);
                Set(_text, "raycastTarget", false);
                // 58 是左侧图标留白。（58+360=418 是相对面板的，加 12 的屏边正好顶到
                // 面板右沿，右边一点余量都没有。）宽度跟着面板走，减 82 给右侧留 12。
                Rect(label, 0f, 0f, 0f, 1f, 0f, 0.5f, 58f, 0f,
                     Math.Max(80f, section.Width - 82f), 0f);
                CreateDecisionPanel(goType, textType, imageType, add, section);
                Refresh();
                ModPackLog.Info("HUD overlay created | uGUI runtime, sprites loadable from PNG");
            }
            catch (Exception)
            {
                RemoveView();
                throw;
            }
        }

        /// <summary>
        /// Second overlay, bottom-centre: the decision prompt. It reads like a dispatch slip
        /// (flat slate panel with an amber left rule), enters with an ease-out-expo slide and
        /// never blocks input. Only transform and opacity animate - no layout, no bounce.
        /// </summary>
        private static void CreateDecisionPanel(Type goType, Type textType, Type imageType,
                                                MethodInfo add, HudSection section)
        {
            try
            {
                _decisionRoot = Activator.CreateInstance(goType, new object[] { "IFZ.ModPack.Decision" });
                Parent(_decisionRoot, _root);
                if (imageType != null)
                {
                    _decisionImage = add.Invoke(_decisionRoot, new object[] { imageType });
                    Set(_decisionImage, "raycastTarget", false);
                    Rect(_decisionRoot, 0.5f, 0f, 0.5f, 0f, 0.5f, 0f, 0f, DecisionBaseY, 760f, 170f);
                    SetColor(_decisionImage, "color", 0.04f, 0.06f, 0.09f, 0f);

                    // Amber left rule: the one intentional accent, like a stamped dispatch slip.
                    object accent = Activator.CreateInstance(goType, new object[] { "DecisionAccent" });
                    Parent(accent, _decisionRoot);
                    _decisionAccent = add.Invoke(accent, new object[] { imageType });
                    Set(_decisionAccent, "raycastTarget", false);
                    Rect(accent, 0f, 0f, 0f, 1f, 0f, 0.5f, 0f, 0f, 3f, 0f);
                    SetColor(_decisionAccent, "color", 0.93f, 0.70f, 0.36f, 0f);
                }

                object label = Activator.CreateInstance(goType, new object[] { "DecisionLabel" });
                Parent(label, _decisionRoot);
                _decisionText = add.Invoke(label, new object[] { textType });
                SetFont(_decisionText, section.FontName, section.FontSize + 1);
                SetColor(_decisionText, "color", 0.94f, 0.92f, 0.84f, 0f);
                Set(_decisionText, "raycastTarget", false);
                Set(_decisionText, "supportRichText", true);
                SetEnum(_decisionText, "alignment", "UpperLeft");
                SetEnum(_decisionText, "horizontalOverflow", "Wrap");
                SetEnum(_decisionText, "verticalOverflow", "Overflow");
                Rect(label, 0f, 0f, 1f, 1f, 0.5f, 0.5f, 0f, 0f, -44f, -28f);

                _decisionPanelActive = false;
                SetActiveRaw(false);
                RefreshDecision();
                if (_decision.Length > 0)
                {
                    _decisionTarget = 1f;
                    _decisionT = 1f;
                    SetPanelActive(true);
                    ApplyDecisionVisual(1f);
                }
                else
                {
                    _decisionTarget = 0f;
                    _decisionT = 0f;
                }
            }
            catch (Exception e)
            {
                throw new InvalidOperationException("决策面板创建失败", e);
            }
        }

        /// <summary>Per-frame popup tween. Cheap when no prompt is on screen.</summary>
        public static void Tick(float dt)
        {
            if (_decisionRoot == null) return;
            if (Math.Abs(_decisionT - _decisionTarget) < 0.0005f)
            {
                _decisionT = _decisionTarget;
                ApplyDecisionVisual(_decisionT);
                if (_decisionTarget <= 0f) SetPanelActive(false);
                return;
            }

            float duration = _decisionTarget > 0.5f
                ? HudMotion.EnterSeconds : HudMotion.ExitSeconds;
            if (duration <= 0.001f) duration = 0.001f;
            float step = (dt <= 0f ? 0.016f : dt) / duration;
            if (_decisionT < _decisionTarget) _decisionT = Mathf.Min(_decisionTarget, _decisionT + step);
            else _decisionT = Mathf.Max(_decisionTarget, _decisionT - step);
            ApplyDecisionVisual(_decisionT);
            if (_decisionTarget <= 0f && _decisionT <= 0.0005f) SetPanelActive(false);
        }

        private static void ApplyDecisionVisual(float t)
        {
            // Tick 在动画停住以后每帧仍会走到这里。以前每次都重建三个 Color 并重新
            // FindType，等于弹窗挂着就一直产生 GC。同一个 t 画过一遍就不用再画。
            // 缓存判断放在存活检查之前：静止时连反射都不用做。
            if (Math.Abs(_visualApplied - t) < 0.0005f) return;
            _visualApplied = t;
            if (!NativeMount.Alive(_decisionRoot)) return;
            float alpha = HudMotion.Alpha(t);
            SetColor(_decisionImage, "color", 0.04f, 0.06f, 0.09f, 0.92f * alpha);
            SetColor(_decisionAccent, "color", 0.93f, 0.70f, 0.36f, alpha);
            SetColor(_decisionText, "color", 0.94f, 0.92f, 0.84f, alpha);
            if (_decisionAnimated)
            {
                SetAnchoredPosition(_decisionRoot, 0f, DecisionBaseY + HudMotion.Slide(t));
                SetLocalScale(_decisionRoot, HudMotion.Scale(t));
            }
            else
            {
                // Reduced motion: crossfade only, no spatial movement.
                SetAnchoredPosition(_decisionRoot, 0f, DecisionBaseY);
                SetLocalScale(_decisionRoot, 1f);
            }
        }

        // ------------------------------------------------------------ action button
        // Verbs that used to live on a hotkey (the decoy was Alt+D) belong on a button.
        // This is a real uGUI Button parented to the HUD canvas: the mouse always reaches
        // it while no menu is open, and it costs no keyboard binding at all.
        private static Type _uiGoType, _uiImageType, _uiTextType, _uiButtonType;
        private static MethodInfo _uiAdd;
        private static string _fontName = "Microsoft YaHei";
        private static int _fontSize = 15;
        private static object _actionRoot, _actionLabel;
        private static string _actionText;

        private sealed class ActionRelay
        {
            public Action Handler;
            public void Fire() { Action h = Handler; if (h != null) h(); }
        }

        private static readonly ActionRelay Relay = new ActionRelay();

        /// <summary>True while a verb button is on screen.</summary>
        public static bool HasAction { get { return Created && NativeMount.Alive(_actionRoot) && _actionText != null; } }

        /// <summary>Show (or relabel) the verb button. Null label hides it.</summary>
        public static void SetAction(string label, Action onClick)
        {
            if (string.IsNullOrEmpty(label) || onClick == null) { HideAction(); return; }
            if (!EnsureAction()) return;
            Relay.Handler = onClick;
            if (!string.Equals(_actionText, label, StringComparison.Ordinal))
            {
                _actionText = label;
                Set(_actionLabel, "text", label);
            }
            SetObjectActive(_actionRoot, true);
        }

        public static void HideAction()
        {
            if (_actionRoot == null) return;
            _actionText = null;
            Relay.Handler = null;
            SetObjectActive(_actionRoot, false);
        }

        private static bool EnsureAction()
        {
            if (!Created) return false;
            if (NativeMount.Alive(_actionRoot)) return true;
            _actionRoot = _actionLabel = null;
            _actionText = null;
            if (_uiGoType == null || _uiAdd == null || _uiImageType == null
                || _uiTextType == null || _uiButtonType == null) return false;
            try
            {
                _actionRoot = Activator.CreateInstance(_uiGoType, new object[] { "IFZ.ModPack.Action" });
                Parent(_actionRoot, _root);
                // Just above the text panel (12 px from the left edge, 116 px up), so it
                // never covers a HUD row or the vanilla bottom bar.
                Rect(_actionRoot, 0f, 0f, 0f, 0f, 0f, 0f, 12f, 116f, 150f, 30f);

                object image = _uiAdd.Invoke(_actionRoot, new object[] { _uiImageType });
                Set(image, "raycastTarget", true);
                SetColor(image, "color", 0.16f, 0.28f, 0.42f, 0.95f);

                object label = Activator.CreateInstance(_uiGoType, new object[] { "Label" });
                Parent(label, _actionRoot);
                _actionLabel = _uiAdd.Invoke(label, new object[] { _uiTextType });
                SetFont(_actionLabel, _fontName, _fontSize);
                SetColor(_actionLabel, "color", 0.93f, 0.95f, 0.88f, 1f);
                Set(_actionLabel, "raycastTarget", false);
                Set(_actionLabel, "supportRichText", false);
                SetEnum(_actionLabel, "alignment", "MiddleCenter");
                SetEnum(_actionLabel, "horizontalOverflow", "Overflow");
                SetEnum(_actionLabel, "verticalOverflow", "Truncate");
                Rect(label, 0f, 0f, 1f, 1f, 0.5f, 0.5f, 0f, 0f, -10f, -6f);

                object button = _uiAdd.Invoke(_actionRoot, new object[] { _uiButtonType });
                BindClick(button, new Action(Relay.Fire));
                SetObjectActive(_actionRoot, false);
                return true;
            }
            catch (Exception e)
            {
                ModPackLog.VerboseInfo("hud action button: " + e.Message);
                _actionRoot = null;
                return false;
            }
        }

        // ------------------------------------------------------- second verb slot
        // 诱饵和「一键维修」可能同时可用。单槽时后画的会把前一个顶掉，所以给维修
        // 单独一条，位置在原按钮上方 36px，互不遮挡。
        private static object _actionRoot2, _actionLabel2;
        private static string _actionText2;

        private sealed class ActionRelay2
        {
            public Action Handler;
            public void Fire() { Action h = Handler; if (h != null) h(); }
        }

        private static readonly ActionRelay2 Relay2 = new ActionRelay2();

        public static bool HasAction2
        {
            get { return Created && NativeMount.Alive(_actionRoot2) && _actionText2 != null; }
        }

        public static void SetAction2(string label, Action onClick)
        {
            if (string.IsNullOrEmpty(label) || onClick == null) { HideAction2(); return; }
            if (!EnsureAction2()) return;
            Relay2.Handler = onClick;
            if (!string.Equals(_actionText2, label, StringComparison.Ordinal))
            {
                _actionText2 = label;
                Set(_actionLabel2, "text", label);
            }
            SetObjectActive(_actionRoot2, true);
        }

        public static void HideAction2()
        {
            if (_actionRoot2 == null) return;
            _actionText2 = null;
            Relay2.Handler = null;
            SetObjectActive(_actionRoot2, false);
        }

        private static bool EnsureAction2()
        {
            if (!Created) return false;
            if (NativeMount.Alive(_actionRoot2)) return true;
            _actionRoot2 = _actionLabel2 = null;
            _actionText2 = null;
            if (_uiGoType == null || _uiAdd == null || _uiImageType == null
                || _uiTextType == null || _uiButtonType == null) return false;
            try
            {
                _actionRoot2 = Activator.CreateInstance(_uiGoType, new object[] { "IFZ.ModPack.Action2" });
                Parent(_actionRoot2, _root);
                Rect(_actionRoot2, 0f, 0f, 0f, 0f, 0f, 0f, 12f, 152f, 150f, 30f);

                object image = _uiAdd.Invoke(_actionRoot2, new object[] { _uiImageType });
                Set(image, "raycastTarget", true);
                SetColor(image, "color", 0.30f, 0.22f, 0.16f, 0.95f);

                object label = Activator.CreateInstance(_uiGoType, new object[] { "Label" });
                Parent(label, _actionRoot2);
                _actionLabel2 = _uiAdd.Invoke(label, new object[] { _uiTextType });
                SetFont(_actionLabel2, _fontName, _fontSize);
                SetColor(_actionLabel2, "color", 0.95f, 0.92f, 0.85f, 1f);
                Set(_actionLabel2, "raycastTarget", false);
                Set(_actionLabel2, "supportRichText", false);
                SetEnum(_actionLabel2, "alignment", "MiddleCenter");
                SetEnum(_actionLabel2, "horizontalOverflow", "Overflow");
                SetEnum(_actionLabel2, "verticalOverflow", "Truncate");
                Rect(label, 0f, 0f, 1f, 1f, 0.5f, 0.5f, 0f, 0f, -10f, -6f);

                object button = _uiAdd.Invoke(_actionRoot2, new object[] { _uiButtonType });
                BindClick(button, new Action(Relay2.Fire));
                SetObjectActive(_actionRoot2, false);
                return true;
            }
            catch (Exception e)
            {
                ModPackLog.VerboseInfo("hud action2 button: " + e.Message);
                _actionRoot2 = null;
                return false;
            }
        }

        private static void SetObjectActive(object go, bool active)        {
            try
            {
                MethodInfo set = go.GetType().GetMethod("SetActive", new Type[] { typeof(bool) });
                if (set != null) set.Invoke(go, new object[] { active });
            }
            catch (Exception) { }
        }

        private static void BindClick(object button, Action onClick)
        {
            try
            {
                PropertyInfo onClickProp = button.GetType().GetProperty("onClick",
                    BindingFlags.Public | BindingFlags.Instance);
                object evt = onClickProp == null ? null : onClickProp.GetValue(button, null);
                if (evt == null) return;
                MethodInfo add = evt.GetType().GetMethod("AddListener");
                if (add == null) return;
                Delegate d = Delegate.CreateDelegate(add.GetParameters()[0].ParameterType,
                                                     onClick.Target, onClick.Method);
                add.Invoke(evt, new object[] { d });
            }
            catch (Exception e) { ModPackLog.VerboseInfo("hud button bind: " + e.Message); }
        }

        private static void SetAnchoredPosition(object go, float x, float y)
        {
            object rt = Get(go, "transform");
            Type vec2 = ReflectionUtil.FindType("UnityEngine.Vector2");
            if (rt == null || vec2 == null) return;
            try { Set(rt, "anchoredPosition", Activator.CreateInstance(vec2, x, y)); }
            catch (Exception) { }
        }

        private static void SetLocalScale(object go, float scale)
        {
            object rt = Get(go, "transform");
            Type vec3 = ReflectionUtil.FindType("UnityEngine.Vector3");
            if (rt == null || vec3 == null) return;
            try { Set(rt, "localScale", Activator.CreateInstance(vec3, scale, scale, 1f)); }
            catch (Exception) { }
        }

        private static void SetPanelActive(bool active)
        {
            if (_decisionRoot == null || _decisionPanelActive == active) return;
            _decisionPanelActive = active;
            SetActiveRaw(active);
        }

        private static void SetActiveRaw(bool active)
        {
            try
            {
                if (_decisionSetActive == null)
                    _decisionSetActive = _decisionRoot.GetType().GetMethod(
                        "SetActive", new Type[] { typeof(bool) });
                if (_decisionSetActive != null)
                    _decisionSetActive.Invoke(_decisionRoot, new object[] { active });
            }
            catch (Exception) { }
        }

        private static void RefreshDecision()
        {
            if (_decisionText == null) return;
            try
            {
                Set(_decisionText, "text", _decision);
                // 固定 170px 装不下折行后的诉求（标题+正文+三个选项+脚注就到了 8 行），
                // 多出来的字会跑到深色底板外面。高度跟着行数长，上限 300 不挡画面中心。
                SetSize(_decisionRoot, 760f, DecisionHeight(_decision));
                _visualApplied = -1f;
            }
            catch (Exception) { }
        }

        internal const float DecisionMinHeight = 170f;
        internal const float DecisionMaxHeight = 300f;
        private const float DecisionLineHeight = 20f;
        private const float DecisionTextWidth = 716f;    // 760 宽减左右各 22 的留白
        private const float DecisionFontSize = 16f;

        /// <summary>Panel height a prompt needs. Pure, so the 8-row case is asserted offline.</summary>
        internal static float DecisionHeight(string text)
        {
            if (string.IsNullOrEmpty(text)) return DecisionMinHeight;
            string[] rows = UiText.StripTags(text).Replace("\r", "").Split('\n');
            float perLine = DecisionTextWidth / DecisionFontSize;   // 以「一个中文字」为单位
            int lines = 0;
            for (int i = 0; i < rows.Length; i++)
            {
                int need = (int)Math.Ceiling(UiText.WidthEm(rows[i]) / perLine);
                lines += need < 1 ? 1 : need;
            }
            float want = 28f + lines * DecisionLineHeight;
            if (want < DecisionMinHeight) return DecisionMinHeight;
            return want > DecisionMaxHeight ? DecisionMaxHeight : want;
        }

        private static void SetSize(object go, float w, float h)
        {
            object rt = Get(go, "transform");
            Type vec2 = ReflectionUtil.FindType("UnityEngine.Vector2");
            if (rt == null || vec2 == null) return;
            try { Set(rt, "sizeDelta", Activator.CreateInstance(vec2, w, h)); }
            catch (Exception) { }
        }

        public static void RemoveAll()
        {
            RemoveView();
            _line1 = _line2 = _line3 = _netLine = _decision = "";
            _holdUntil = 0f;
        }

        internal static void RemoveView()
        {
            if (Created)
            {
                try
                {
                    Type t = _root.GetType();
                    MethodInfo destroy = typeof(UnityEngine.Object).GetMethod(
                        "Destroy", BindingFlags.Public | BindingFlags.Static,
                        null, new Type[] { typeof(UnityEngine.Object) }, null);
                    if (destroy != null) destroy.Invoke(null, new object[] { _root });
                }
                catch (Exception) { }
            }
            _root = _text = _image = null;
            _decisionRoot = _decisionText = _decisionImage = _decisionAccent = null;
            _decisionT = _decisionTarget = 0f;
            _decisionPanelActive = false;
            _decisionSetActive = null;
            _actionRoot = _actionLabel = null;
            _actionText = null;
            Relay.Handler = null;
            // 第二个动作槽位原来没清：点「一键维修」后如果 HUD 被重建，旧 label 引用还
            // 挂着，HasAction2 会对着已成废墟的对象返回 true。
            _actionRoot2 = _actionLabel2 = null;
            _actionText2 = null;
            Relay2.Handler = null;
            _visualApplied = -1f;
            _maxLines = 5;
        }

        private static void Refresh()
        {
            if (_text == null) return;
            try { Set(_text, "text", Combine()); }
            catch (Exception) { }
        }

        /// <summary>Materialises an arbitrary PNG on disk into a real Sprite. This is the "add UI art" path.</summary>
        public static object LoadSpriteFromPng(string path)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
                Type texType = ReflectionUtil.FindType("UnityEngine.Texture2D");
                Type spriteType = ReflectionUtil.FindType("UnityEngine.Sprite");
                if (texType == null || spriteType == null) return null;
                object tex = Activator.CreateInstance(texType, new object[] { 2, 2 });
                MethodInfo load = texType.GetMethod("LoadImage", new Type[] { typeof(byte[]) });
                if (load == null) return null;
                load.Invoke(tex, new object[] { File.ReadAllBytes(path) });
                int w = Convert.ToInt32(Get(tex, "width"));
                int h = Convert.ToInt32(Get(tex, "height"));
                Type rectType = ReflectionUtil.FindType("UnityEngine.Rect");
                Type vec2Type = ReflectionUtil.FindType("UnityEngine.Vector2");
                if (rectType == null || vec2Type == null) return null;
                object rect = Activator.CreateInstance(rectType, 0f, 0f, (float)w, (float)h);
                object pivot = Activator.CreateInstance(vec2Type, 0.5f, 0.5f);
                foreach (MethodInfo m in spriteType.GetMethods(BindingFlags.Public | BindingFlags.Static))
                {
                    if (m.Name != "Create") continue;
                    ParameterInfo[] ps = m.GetParameters();
                    if (ps.Length == 3)
                        return m.Invoke(null, new object[] { tex, rect, pivot });
                    if (ps.Length == 4)
                        return m.Invoke(null, new object[] { tex, rect, pivot, 100f });
                }
                return null;
            }
            catch (Exception e)
            {
                WarnOnce("PNG sprite load failed: " + e.Message);
                return null;
            }
        }

        /// <summary>Proof that existing UI art can also be REPLACED, not just added.</summary>
        public static bool TryReplaceSprite(object target, string member, string pngPath)
        {
            if (target == null || string.IsNullOrEmpty(member)) return false;
            object sprite = LoadSpriteFromPng(pngPath);
            if (sprite == null) return false;
            try { Set(target, member, sprite); return true; }
            catch (Exception) { return false; }
        }

        public static string AssetPath(string fileName)
        {
            // The installer copies modpack/assets into <game>/IFZ.ModPack/assets.
            try
            {
                return Path.Combine(Application.dataPath, "..", "IFZ.ModPack", "assets", fileName);
            }
            catch (Exception) { return fileName; }
        }

        // -------------------------------------------------------------- reflection helpers

        private static object Get(object target, string name)
        {
            if (target == null) return null;
            Type t = target.GetType();
            PropertyInfo p = t.GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
            if (p != null && p.CanRead) return p.GetValue(target, null);
            FieldInfo f = t.GetField(name, BindingFlags.Public | BindingFlags.Instance);
            return f == null ? null : f.GetValue(target);
        }

        private static void Set(object target, string name, object value)
        {
            if (target == null || value == null) return;
            Type t = target.GetType();
            PropertyInfo p = t.GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
            if (p != null && p.CanWrite) { p.SetValue(target, value, null); return; }
            FieldInfo f = t.GetField(name, BindingFlags.Public | BindingFlags.Instance);
            if (f != null) f.SetValue(target, value);
        }

        private static void SetEnum(object target, string name, string value)
        {
            if (target == null) return;
            PropertyInfo p = target.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
            if (p == null || !p.CanWrite) return;
            // HUD 用的是 UnityEngine.UI.Text（TextAnchor），所以 "UpperLeft" /
            // "MiddleCenter" 本来就有效。这里做名字映射只是为了将来换成 TMP 时
            // 不至于静默退回左上：TMP 的 TextAlignmentOptions 里没有这两个名字，
            // Enum.Parse 会抛异常并被 catch 吞掉。
            bool tmp = p.PropertyType.Name == "TextAlignmentOptions";
            string want = value;
            if (tmp)
                want = value == "UpperLeft" ? "TopLeft"
                     : value == "MiddleCenter" ? "Center"
                     : value == "MiddleLeft" ? "Left"
                     : value == "MiddleRight" ? "Right"
                     : value == "LowerCenter" ? "Bottom" : value;
            try { p.SetValue(target, Enum.Parse(p.PropertyType, want), null); }
            catch (Exception e)
            {
                ModPackLog.Warn("ui enum " + name + "=" + value + " -> " + want + ": " + e.Message);
            }
        }

        private static void SetColor(object target, string name, float r, float g, float b, float a)
        {
            Type colorType = ReflectionUtil.FindType("UnityEngine.Color");
            if (colorType == null) return;
            try { Set(target, name, Activator.CreateInstance(colorType, r, g, b, a)); }
            catch (Exception) { }
        }

        private static void SetFont(object target, string osFont, int size)
        {
            try
            {
                Type fontType = ReflectionUtil.FindType("UnityEngine.Font");
                MethodInfo create = fontType == null ? null : fontType.GetMethod(
                    "CreateDynamicFontFromOSFont", BindingFlags.Public | BindingFlags.Static,
                    null, new Type[] { typeof(string), typeof(int) }, null);
                // One font name is a bet; a laptop without YaHei fell back to Arial and
                // every Chinese glyph became a box. Try the panel's own list in order.
                if (create != null)
                {
                    string[] names = { osFont, "Microsoft YaHei", "微软雅黑", "SimHei",
                                       "SimSun", "Noto Sans CJK SC", "Arial Unicode MS" };
                    for (int i = 0; i < names.Length; i++)
                    {
                        if (string.IsNullOrEmpty(names[i])) continue;
                        object font = null;
                        try { font = create.Invoke(null, new object[] { names[i], size }); }
                        catch (Exception) { }
                        if (font == null) continue;
                        Set(target, "font", font);
                        break;
                    }
                }
                Set(target, "fontSize", size);
            }
            catch (Exception) { }
        }

        private static void DontDestroy(object go)
        {
            try
            {
                MethodInfo m = typeof(UnityEngine.Object).GetMethod("DontDestroyOnLoad",
                    BindingFlags.Public | BindingFlags.Static, null,
                    new Type[] { typeof(UnityEngine.Object) }, null);
                if (m != null) m.Invoke(null, new object[] { go });
            }
            catch (Exception) { }
        }

        private static void Parent(object child, object parent)
        {
            object ct = Get(child, "transform");
            object pt = Get(parent, "transform");
            if (ct == null || pt == null) return;
            MethodInfo m = ct.GetType().GetMethod("SetParent",
                new Type[] { pt.GetType(), typeof(bool) });
            if (m != null) m.Invoke(ct, new object[] { pt, false });
            else
            {
                MethodInfo m2 = ct.GetType().GetMethod("SetParent", new Type[] { pt.GetType() });
                if (m2 != null) m2.Invoke(ct, new object[] { pt });
            }
        }

        private static void Rect(object go, float aminX, float aminY, float amaxX, float amaxY,
                                 float pivotX, float pivotY, float posX, float posY,
                                 float sizeX, float sizeY)
        {
            object rt = Get(go, "transform");
            Type vec2 = ReflectionUtil.FindType("UnityEngine.Vector2");
            if (rt == null || vec2 == null) return;
            try
            {
                Set(rt, "anchorMin", Activator.CreateInstance(vec2, aminX, aminY));
                Set(rt, "anchorMax", Activator.CreateInstance(vec2, amaxX, amaxY));
                Set(rt, "pivot", Activator.CreateInstance(vec2, pivotX, pivotY));
                Set(rt, "anchoredPosition", Activator.CreateInstance(vec2, posX, posY));
                Set(rt, "sizeDelta", Activator.CreateInstance(vec2, sizeX, sizeY));
            }
            catch (Exception) { }
        }

        private static void WarnOnce(string message)
        {
            if (_warned) return;
            _warned = true;
            ModPackLog.Warn("HUD: " + message);
        }
    }

    /// <summary>
    /// Pure motion math for the decision popup, kept out of the uGUI reflection path so the
    /// easing, slide and scale are testable without a canvas. The curve is ease-out-expo
    /// (no bounce, no elastic): fast commitment, smooth deceleration. Exits are ~75% of the
    /// entrance, per the motion-design rule.
    /// </summary>
    public static class HudMotion
    {
        public const float EnterSeconds = 0.24f;
        public const float ExitSeconds = 0.18f;
        public const float SlidePixels = 26f;
        public const float ScaleFrom = 0.96f;

        public static float Clamp01(float v)
        {
            if (v < 0f) return 0f;
            return v > 1f ? 1f : v;
        }

        public static float EaseOutExpo(float t)
        {
            t = Clamp01(t);
            if (t >= 1f) return 1f;
            return 1f - (float)Math.Pow(2, -10 * t);
        }

        public static float Slide(float t)
        {
            return -SlidePixels * (1f - EaseOutExpo(t));
        }

        public static float Scale(float t)
        {
            return ScaleFrom + (1f - ScaleFrom) * EaseOutExpo(t);
        }

        public static float Alpha(float t)
        {
            return Clamp01(t);
        }
    }
}
