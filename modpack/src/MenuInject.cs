using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using HarmonyLib;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace IFZ.ModPack
{
    /// <summary>
    /// Adds a "联机模式" button to the game's main menu (UI.EscMenu.MenuCanvas) and opens a
    /// self-contained uGUI panel that configures the multiplayer section of modpack.json.
    ///
    /// Everything is reflection-based - no static uGUI/TMP/Unity object references - so the
    /// offline host still compiles. Every step degrades silently: if a type or field is
    /// missing the vanilla menu is untouched. Commit Multiplayer settings atomically
    /// before changing the live connection settings.
    /// </summary>
    public static partial class MenuInject
    {
        private const string HarmonyId = "ifz.modpack.menu";
        private static readonly Harmony Harmony = new Harmony(HarmonyId);
        private static bool _applied;
        private static float _menuAwakeAt;
        // Remember what we overwrote so disabling co-op restores the game's own button.
        private static object _takenButton;     // bugReportBtn MenuButton component
        private static object _takenGo;         // its GameObject
        private static string _originalText;    // prefab text before we wrote "联机模式"
        private static Delegate _originalListener, _replacementListener;
        private static object _titleMenu;

        private static Type _menuType, _menuButtonType, _goType, _canvasType;
        private static Type _imageType, _textType, _inputType, _buttonType, _transformType;
        private static FieldInfo _sourceButton, _menuPanel, _buttonText;
        private static FieldInfo _exitButton;   // the last row of the button column
        private static FieldInfo _bugReportBtn; // hidden by ShowPanel(); reused as our entry
        private static FieldInfo _onClickAction; // MenuButton._onClickListener
        private static MethodInfo _showPanel;
        private static MethodInfo _addListener, _addComponent, _instantiate, _setParent;
        private static PropertyInfo _sizeDelta, _goTransformProp;
        private static PropertyInfo _anchoredPos, _pivot, _anchorMin, _anchorMax;

        private static object _pendingClone, _pendingPanel, _pendingAnchor, _placedClone;
        private static int _pendingFrames;

        public static bool Applied { get { return _applied; } }

        /// <summary>
        /// 最近一次原生主菜单 Awake 的时刻（unscaledTime），0 表示这次运行还没见过菜单。
        /// 启动期的计时必须以它为起点：从进程起来算的话，慢启动时「6 秒」落在 loading
        /// 屏上，弹窗要么看不见，要么被随后的场景重建吞掉（2026-11-28 实测：
        /// bootstrap 16:32:52、提示 16:33:36、菜单真正建好 16:34:37）。
        /// </summary>
        public static float MenuAwakeAt { get { return _menuAwakeAt; } }

        private static bool Bind()
        {
            try
            {
                _menuType = ReflectionUtil.FindType("UI.EscMenu.MenuCanvas");
                _menuButtonType = ReflectionUtil.FindType("UI.EscMenu.MenuButton");
                _goType = ReflectionUtil.FindType("UnityEngine.GameObject");
                _transformType = ReflectionUtil.FindType("UnityEngine.Transform");
                if (_menuType == null || _menuButtonType == null || _goType == null)
                {
                    ModPackLog.Warn("menu inject skipped: MenuCanvas/MenuButton/GameObject not found");
                    return false;
                }
                _sourceButton = _menuType.GetField("settingsBtn",
                    BindingFlags.NonPublic | BindingFlags.Instance);
                _menuPanel = _menuType.GetField("menuPanel",
                    BindingFlags.NonPublic | BindingFlags.Instance);
                _buttonText = _menuButtonType.GetField("buttonText",
                    BindingFlags.NonPublic | BindingFlags.Instance);
                // The last row of the column. Scanning for "lowest MenuButton" picks up the
                // 发送反馈 button at the bottom of the screen instead, which is why the new
                // entry kept landing near the bottom edge.
                _exitButton = _menuType.GetField("exitBtn",
                    BindingFlags.NonPublic | BindingFlags.Instance);
                // ShowPanel() does bugReportBtn.gameObject.SetActive(false): the Steam
                // build hides an otherwise fully-wired menu button. Taking it over needs
                // no clone and no coordinate math - the prefab already placed it.
                _bugReportBtn = _menuType.GetField("bugReportBtn",
                    BindingFlags.NonPublic | BindingFlags.Instance);
                _showPanel = _menuType.GetMethod("ShowPanel",
                    BindingFlags.Public | BindingFlags.Instance);
                _onClickAction = _menuButtonType.GetField("_onClickListener",
                    BindingFlags.NonPublic | BindingFlags.Instance);
                foreach (MethodInfo m in _menuButtonType.GetMethods(BindingFlags.Public | BindingFlags.Instance))
                {
                    ParameterInfo[] ps = m.GetParameters();
                    if (m.Name == "AddClickListener" && ps.Length == 1)
                    { _addListener = m; break; }
                }
                if (_sourceButton == null || _menuPanel == null
                    || _buttonText == null || _addListener == null)
                {
                    ModPackLog.Warn("menu inject skipped: button spine incomplete");
                    return false;
                }

                _canvasType = ReflectionUtil.FindType("UnityEngine.Canvas");
                _imageType = ReflectionUtil.FindType("UnityEngine.UI.Image");
                _textType = ReflectionUtil.FindType("TMPro.TextMeshProUGUI");
                _inputType = ReflectionUtil.FindType("TMPro.TMP_InputField");
                _buttonType = ReflectionUtil.FindType("UnityEngine.UI.Button");
                _addComponent = _goType.GetMethod("AddComponent", new Type[] { typeof(Type) });
                _goTransformProp = _goType.GetProperty("transform",
                    BindingFlags.Public | BindingFlags.Instance);
                if (_addComponent == null || _goTransformProp == null) return false;

                Type objType = ReflectionUtil.FindType("UnityEngine.Object");
                foreach (MethodInfo m in objType.GetMethods(BindingFlags.Public | BindingFlags.Static))
                    if (m.Name == "Instantiate" && m.IsGenericMethodDefinition
                        && m.GetGenericArguments().Length == 1 && m.GetParameters().Length == 1)
                    { _instantiate = m; break; }
                if (_transformType != null)
                {
                    _setParent = _transformType.GetMethod("SetParent",
                        new[] { _transformType, typeof(bool) });
                    Type rectT = ReflectionUtil.FindType("UnityEngine.RectTransform");
                    if (rectT != null)
                    {
                        _sizeDelta = rectT.GetProperty("sizeDelta",
                            BindingFlags.Public | BindingFlags.Instance);
                        _anchoredPos = rectT.GetProperty("anchoredPosition",
                            BindingFlags.Public | BindingFlags.Instance);
                        _pivot = rectT.GetProperty("pivot",
                            BindingFlags.Public | BindingFlags.Instance);
                        _anchorMin = rectT.GetProperty("anchorMin",
                            BindingFlags.Public | BindingFlags.Instance);
                        _anchorMax = rectT.GetProperty("anchorMax",
                            BindingFlags.Public | BindingFlags.Instance);
                    }
                }
                return _instantiate != null;
            }
            catch (Exception e)
            {
                ModPackLog.Warn("menu bind failed: " + e.Message);
                return false;
            }
        }

        public static int Apply()
        {
            return Apply(true);
        }

        /// <summary>
        /// When co-op is disabled we do not patch the menu at all: the game's own
        /// ShowPanel() hides bugReportBtn, so the entry vanishes completely. Apply always
        /// starts with RemoveAll, which restores a previously borrowed button first.
        /// </summary>
        public static int Apply(bool enabled)
        {
            RemoveAll();
            if (!enabled) { ModPackLog.Info("menu inject skipped: multiplayer disabled"); return 0; }
            if (!Bind()) return 0;
            int applied = 0;
            try
            {
                // Take over the hidden bugReportBtn right after ShowPanel() hides it.
                // The button is a real prefab child with the correct position - no cloning,
                // no RectTransform math, no layout fights.
                if (_bugReportBtn != null && _showPanel != null)
                {
                    Harmony.Patch(_showPanel, null,
                        new HarmonyMethod(typeof(MenuInject)
                            .GetMethod("ShowPanelPostfix", BindingFlags.Public | BindingFlags.Static)));
                    applied++;
                }
                else
                {
                    // Fallback only if the hidden button is gone in a future game version.
                    MethodInfo awake = _menuType.GetMethod("Awake",
                        BindingFlags.Public | BindingFlags.Instance);
                    if (awake != null)
                    {
                        Harmony.Patch(awake, null,
                            new HarmonyMethod(typeof(MenuInject)
                                .GetMethod("AwakePostfix", BindingFlags.Public | BindingFlags.Static)));
                        applied++;
                    }
                }
                ApplyTitleInputAndLoadHooks();
            }
            catch (Exception e) { ModPackLog.Warn("menu patch failed: " + e.Message); }
            _applied = applied > 0;
            ModPackLog.Info("menu inject armed | hooks=" + applied);
            return applied;
        }

        public static void RemoveAll()
        {
            try { Harmony.UnpatchAll(HarmonyId); }
            catch (Exception) { }
            Hide();
            // Hand the native button back: restore its prefab text and hide it, which is
            // exactly what the game's own ShowPanel() does on the Steam build. Without
            // this, disabling co-op left a live "联机模式" button on the main menu.
            RestoreNativeButton();
            DropOwnedEntry();
            _coopBtnLabel = null;
            _coopTextProp = null;
            _coopLabelClock = 0f;
            _titleMenu = null;
            RefreshTitlePopup();
            ClearTitleHostFlow();
            _applied = false;
        }

        /// <summary>The live main-menu instance, or null when we are in a run.</summary>
        private static object FindLiveMainMenu()
        {
            if (_menuType == null) return null;
            try
            {
                Type objType = ReflectionUtil.FindType("UnityEngine.Object");
                MethodInfo find = objType == null ? null : objType.GetMethod(
                    "FindObjectsOfType", BindingFlags.Public | BindingFlags.Static,
                    null, new[] { typeof(Type) }, null);
                Array found = find == null ? null : find.Invoke(null, new object[] { _menuType }) as Array;
                if (found == null || found.Length == 0) return null;
                return found.GetValue(0);
            }
            catch (Exception) { return null; }
        }

        /// <summary>Return the borrowed bugReportBtn to its original, hidden state.</summary>
        private static void RestoreNativeButton()
        {
            try
            {
                if (NativeMount.Alive(_takenButton) && _onClickAction != null
                    && ReferenceEquals(_onClickAction.GetValue(_takenButton), _replacementListener))
                {
                    _onClickAction.SetValue(_takenButton, _originalListener);
                    SetText(_buttonText?.GetValue(_takenButton), _originalText ?? "");
                    SetActive(_takenGo, false);
                }
            }
            catch (Exception e) { ModPackLog.Warn("menu button restore failed: " + e.Message); }
            _takenButton = null;
            _takenGo = null;
            _originalText = null;
            _originalListener = _replacementListener = null;
        }

        /// <summary>
        /// 游戏内暂停菜单的「联机」入口是否已经由原生按钮接管。
        ///
        /// NetMenus 以前在同一个菜单里再克隆一个按钮，于是同一个面板有两个名字
        /// （「联机模式」「联机」）、两个位置，其中一个还是靠算坐标摆上去的。
        /// 原生按钮的位置由 prefab 决定，不需要任何计算，所以只要接管还活着，
        /// 就不再克隆——少一个会错的东西。
        /// </summary>
        public static bool EntryTaken
        {
            get
            {
                if (!NativeMount.Alive(_takenGo) || _takenButton == null
                    || _onClickAction == null || _replacementListener == null) return false;
                try { return ReferenceEquals(_onClickAction.GetValue(_takenButton), _replacementListener); }
                catch (Exception) { return false; }
            }
        }

        /// <summary>按钮文字跟着场合走：主菜单是入口，进了图就是这个房间的操作台。</summary>
        private static string EntryLabel()
        {
            return ModPackRunner.GameStarted() ? "联机" : "联机模式";
        }

        // --------------------------------------------------------------- hook

        /// <summary>Find a main menu that already woke before our hook and inject now.</summary>
        public static int InjectExisting()
        {
            if (!_applied || _menuType == null) return 0;
            try
            {
                Type objType = ReflectionUtil.FindType("UnityEngine.Object");
                MethodInfo find = objType.GetMethod("FindObjectsOfType",
                    BindingFlags.Public | BindingFlags.Static, null,
                    new[] { typeof(Type) }, null);
                if (find == null) return 0;
                Array found = find.Invoke(null, new object[] { _menuType }) as Array;
                if (found == null) return 0;
                int n = 0;
                foreach (object menu in found)
                {
                    if (menu == null) continue;
                    // The menu woke before our patch: take over its hidden button now.
                    if (_bugReportBtn != null) ShowPanelPostfix(menu);
                    else AddButton(menu);
                    n++;
                }
                return n;
            }
            catch (Exception e)
            {
                ModPackLog.Warn("menu inject existing failed: " + e.Message);
                return 0;
            }
        }

        private static bool HasInjectedButton(object panelT)
        {
            if (panelT == null) return false;
            try
            {
                MethodInfo getChild = panelT.GetType().GetMethod("Find",
                    new[] { typeof(string) });
                if (getChild != null)
                    return getChild.Invoke(panelT, new object[] { "IFZ.ModPack.MultiplayerButton" }) != null;
                MethodInfo children = panelT.GetType().GetProperty("childCount",
                    BindingFlags.Public | BindingFlags.Instance) == null ? null
                    : panelT.GetType().GetProperty("childCount",
                        BindingFlags.Public | BindingFlags.Instance).GetGetMethod();
                if (children == null) return false;
                int count = (int)children.Invoke(panelT, null);
                MethodInfo getAt = panelT.GetType().GetMethod("GetChild", new[] { typeof(int) });
                for (int i = 0; i < count; i++)
                {
                    object child = getAt.Invoke(panelT, new object[] { i });
                    PropertyInfo n = child.GetType().GetProperty("name",
                        BindingFlags.Public | BindingFlags.Instance);
                    if (n != null && (n.GetValue(child, null) as string) == "IFZ.ModPack.MultiplayerButton")
                        return true;
                }
            }
            catch (Exception) { }
            return false;
        }

        /// <summary>
        /// ShowPanel() just hid bugReportBtn. Re-show it as 联机模式 with our listener.
        /// The button keeps its prefab RectTransform, so it lands in the right slot
        /// without a single coordinate being computed.
        /// </summary>
        public static void ShowPanelPostfix(object __instance)
        {
            try
            {
                if (!ReferenceEquals(_titleMenu, __instance) || _menuAwakeAt <= 0f)
                    _menuAwakeAt = UnityEngine.Time.unscaledTime;
                _titleMenu = __instance;
                RefreshTitlePopup();
                NativeMount.Remember(__instance);
                NativeSkin.Ensure(__instance);
                CancelTitleNewGame();
                object btn = _bugReportBtn.GetValue(__instance);
                if (btn == null || _onClickAction == null) { AddButton(__instance); return; }
                object go = GoOf(btn);
                if (go == null) return;
                object label = _buttonText.GetValue(btn);
                if (!ReferenceEquals(_takenButton, btn))
                {
                    RestoreNativeButton();
                    _originalText = GetText(label);
                    _originalListener = _onClickAction.GetValue(btn) as Delegate;
                    MethodInfo handler = typeof(MenuInject).GetMethod(nameof(OnCoopClick));
                    _replacementListener = Delegate.CreateDelegate(_onClickAction.FieldType, null, handler);
                    _onClickAction.SetValue(btn, _replacementListener);
                    _takenButton = btn;
                    _takenGo = go;
                    ModPackLog.Info("menu button taken over: 联机模式 (hidden bugReportBtn)");
                }
                else if (!ReferenceEquals(_onClickAction.GetValue(btn), _replacementListener)) return;
                DropOwnedEntry();
                _coopBtnLabel = label;
                _coopTextProp = label == null ? null : label.GetType().GetProperty("text",
                    BindingFlags.Public | BindingFlags.Instance);
                _coopLabelClock = 0f;
                SetText(label, EntryLabel());
                BorrowFont(label);
                SetActive(go, true);
            }
            catch (Exception e)
            {
                ModPackLog.Warn("menu take-over failed: " + ModPackLog.Detail(e));
            }
        }

        public static void OnCoopClick(object unused)
        {
            // 同一个原生按钮在两种场合出现。进图后玩家点它是想管这一局（状态、自检、
            // 基地、贸易、离开）；主菜单上点它才是「开房 / 加入」。以前进图后仍然打开
            // 主菜单那套面板，已经在局里的人被要求「填房间名，然后开始联机」——
            // 读起来就是没有入口，这也是「Esc 菜单里没有联机」的来源之一。
            if (ModPackRunner.GameStarted()) { NetMenus.Open(); return; }
            if (NetPatches.ConnectionPending) { NetMenus.Open(); return; }
            Show();
        }

        public static void AwakePostfix(object __instance)
        {
            // 主菜单真正建好的那一刻，启动期计时（隐私提示、更新检查）从这里起算。
            _menuAwakeAt = UnityEngine.Time.unscaledTime;
            // Refresh borrowed material on every native menu wake (including scene reloads),
            // independent of the one-shot button injection below.
            try { NativeSkin.Ensure(__instance); }
            catch (Exception) { }
            try { NativeMount.Remember(__instance); }
            catch (Exception) { }
            try { AddButton(__instance); }
            catch (Exception e) { ModPackLog.Warn("menu button add failed: " + ModPackLog.Detail(e)); }
        }

        private static void AddButton(object menu)
        {
            if (menu == null) return;
            string step = "template";
            object clone = null;
            try
            {
                object template = _sourceButton.GetValue(menu);
                if (template == null) { ModPackLog.Warn("menu inject: settingsBtn is null"); return; }
                BorrowFont(_buttonText.GetValue(template));
                // Borrow the game's own font/sprites/tints while the live menu is here.
                NativeSkin.Capture(menu);
                // settingsBtn is a MenuButton *component*; Instantiate<GameObject> needs the
                // GameObject that carries it. Passing the component threw
                // "cannot be converted to type UnityEngine.GameObject".
                step = "gameObject";
                object templateGo = GoOf(template);
                if (templateGo == null)
                {
                    ModPackLog.Warn("menu inject: settingsBtn has no gameObject");
                    return;
                }
                // Idempotent: never add twice even if Awake hook and InjectExisting both fire.
                step = "idempotent";
                object panel = _menuPanel.GetValue(menu);
                if (panel == null) { ModPackLog.Warn("menu inject: menuPanel is null"); return; }
                object panelT = AsTransform(panel);
                object templateT = AsTransform(templateGo);
                object listT = GetParent(templateT) ?? panelT;
                if (HasInjectedButton(listT)) return;

                step = "instantiate";
                clone = CloneGo(templateGo);
                if (clone == null) throw new InvalidOperationException("Instantiate returned null");
                SetActive(clone, false);

                step = "parent";
                // menuPanel is a RectTransform (already a Transform), not a GameObject.
                // Feeding it to GameObject.transform threw InvalidCastException.
                object cloneT = AsTransform(clone);
                if (panelT == null || cloneT == null)
                {
                    ModPackLog.Warn("menu inject: transform missing (panel="
                                    + (panelT != null) + " clone=" + (cloneT != null) + ")");
                    throw new InvalidOperationException("menu clone transform missing");
                }
                // Stay in the SAME parent as the native buttons. Moving it elsewhere kept
                // the clone's inherited anchors but changed their reference frame, which
                // parked the button in the bottom-left corner of the screen.
                // Leave the clone in the game's own button list. The seven buttons all
                // report anchoredPosition (0,0), which proves a layout component places
                // them - fighting it with manual coordinates can never work.
                object hostT = listT;
                if (_setParent != null) _setParent.Invoke(cloneT, new object[] { hostT, false });

                // Defer the placement: at Awake the rect is still 0x0, so any coordinate
                // computed there lands at the canvas origin. The anchor is exitBtn - the
                // real last row - not "the lowest MenuButton", which is 发送反馈.
                step = "layout";
                _pendingClone = cloneT;
                _pendingPanel = listT;
                _pendingAnchor = LowestButton(listT) ?? templateT;
                _pendingFrames = 0;

                step = "name";
                SetName(clone, "IFZ.ModPack.MultiplayerButton");

                step = "component";
                object menuBtn = FindComponent(cloneT, _menuButtonType);
                if (menuBtn == null) throw new InvalidOperationException("clone has no MenuButton");
                object label = _buttonText.GetValue(menuBtn);
                step = "text";
                SetText(label, "联机模式");

                // Bind through MenuButton.button.onClick (UnityAction, no args) - the same
                // path our own panel buttons use. Avoids the PointerEventData signature that
                // AddClickListener needs but the offline harness has no type for.
                step = "click";
                PropertyInfo btnProp = _menuButtonType.GetProperty("Button",
                    BindingFlags.Public | BindingFlags.Instance);
                object unityBtn = btnProp == null ? null : btnProp.GetValue(menuBtn, null);
                if (!BindClick(unityBtn, delegate
                {
                    if (ActiveGo(clone)) OnMultiplayerClicked(null);
                }))
                    throw new InvalidOperationException("menu button click binding unavailable");
                else ModPackLog.Info("menu button added: 联机模式");
            }
            catch (Exception e)
            {
                ModPackLog.Warn("menu button add failed at [" + step + "]: " + ModPackLog.Detail(e));
                if (clone != null) RetireEntry(AsTransform(clone));
                _pendingClone = _pendingPanel = _pendingAnchor = null;
                // Never leave the player without an entry: draw our own button instead of
                // the cloned one. It looks plainer but it works, and the log already says
                // why the clone failed.
                try
                {
                    // Fall back to the button list itself, not the whole menu column.
                    object anyTemplate = _sourceButton.GetValue(menu);
                    object anyListT = null;
                    if (anyTemplate != null)
                        anyListT = GetParent(AsTransform(GoOf(anyTemplate)));
                    if (anyListT == null) anyListT = AsTransform(_menuPanel.GetValue(menu));
                    if (anyListT != null) AddFallback(anyListT);
                }
                catch (Exception) { }
            }
        }

        /// <summary>
        /// Clone a GameObject, trying both Instantiate shapes. The generic
        /// Instantiate&lt;T&gt;(T) is the obvious one; the plain Instantiate(Object) is the
        /// fallback when a generic method definition cannot be resolved at runtime.
        /// </summary>
        private static object CloneGo(object go)
        {
            try
            {
                object clone = _instantiate.MakeGenericMethod(_goType)
                    .Invoke(null, new object[] { go });
                if (clone != null) return clone;
            }
            catch (Exception e)
            {
                ModPackLog.Warn("menu inject: generic Instantiate failed: " + ModPackLog.Detail(e));
            }
            try
            {
                Type objType = ReflectionUtil.FindType("UnityEngine.Object");
                MethodInfo plain = objType == null ? null : objType.GetMethod("Instantiate",
                    BindingFlags.Public | BindingFlags.Static, null, new[] { objType }, null);
                if (plain == null) return null;
                return plain.Invoke(null, new object[] { go });
            }
            catch (Exception e)
            {
                ModPackLog.Warn("menu inject: plain Instantiate failed: " + ModPackLog.Detail(e));
                return null;
            }
        }

        /// <summary>
        /// Place the clone directly under the button list, in the list's own parent space.
        /// Anchors are pinned to the top-left corner so anchoredPosition is a plain offset
        /// and no layout group can move it afterwards.
        /// </summary>
        /// <summary>1 = placed, 0 = wait (layout not ready), -1 = anchor unusable.</summary>
        private static int PlaceUnderList(object cloneT, object panelT)
        {
            try
            {
                if (cloneT == null || panelT == null) return 0;
                if (_anchoredPos == null || _sizeDelta == null) return -1;

                // panelT is either exitBtn's GameObject (preferred) or the column itself.
                // Use its world rect: xMin/yMin are relative to its own pivot, so the real
                // bottom-left corner comes out right whatever the anchoring is.
                object anchorT = AsTransform(panelT);
                if (anchorT == null) return 0;
                object rect = Get(anchorT, "rect");
                float w = Comp(rect, "width");
                float h = Comp(rect, "height");
                if (w < 20f || h < 10f) return 0;               // layout not ready
                // transform.position on this overlay canvas is NOT screen space - it
                // reported (-150,-51) for the real ExitBtn. anchoredPosition is the local
                // coordinate the buttons themselves use, and both live in the same parent.
                object ap = Get(anchorT, "anchoredPosition");
                if (ap == null) return 0;
                float ax = Comp(ap, "x");
                float ay = Comp(ap, "y");
                float ny = ay - h - h * 0.2f;
                Set(cloneT, "anchorMin", Get(anchorT, "anchorMin"));
                Set(cloneT, "anchorMax", Get(anchorT, "anchorMax"));
                Set(cloneT, "pivot", Get(anchorT, "pivot"));
                _anchoredPos.SetValue(cloneT, Vector2(ax, ny), null);
                _sizeDelta.SetValue(cloneT, Get(anchorT, "sizeDelta") ?? Vector2(w, h), null);
                object go = Get(cloneT, "gameObject");
                if (go != null) SetActive(go, true);
                SetSiblingLast(cloneT);
                ModPackLog.Info("menu inject: anchored under "
                                + (Get(anchorT, "name") as string ?? "?")
                                + " at local (" + ax.ToString("0") + "," + ny.ToString("0")
                                + ") size " + w.ToString("0") + "x" + h.ToString("0")
                                + " active=" + (Get(go, "activeSelf") ?? "?"));
                return 1;
            }
            catch (Exception e)
            {
                ModPackLog.Warn("menu inject: place failed: " + ModPackLog.Detail(e));
                return -1;
            }
        }

        /// <summary>
        /// The bottom-most MenuButton inside a column, ignoring our own clone. This is the
        /// only reliable anchor in a hand-placed menu: the container spans the screen, the
        /// buttons are absolute.
        /// </summary>
        private static object LowestButton(object columnT)
        {
            try
            {
                object countObj = Get(columnT, "childCount");
                int count = countObj == null ? 0 : Convert.ToInt32(countObj);
                object best = null;
                float bestY = float.MaxValue;
                for (int i = 0; i < count; i++)
                {
                    object child = Call(columnT, "GetChild", i);
                    if (child == null) continue;
                    if (FindComponent(child, _menuButtonType) == null) continue;
                    string nm = Get(child, "name") as string;
                    if (nm != null && nm.StartsWith("IFZ.ModPack.")) continue;
                    float y = Comp(Get(child, "position"), "y");
                    if (y < bestY) { bestY = y; best = child; }
                }
                return best;
            }
            catch (Exception) { return null; }
        }

        private static object Call(object target, string name, int arg)
        {
            try
            {
                MethodInfo m = target.GetType().GetMethod(name, new[] { typeof(int) });
                return m == null ? null : m.Invoke(target, new object[] { arg });
            }
            catch (Exception) { return null; }
        }

        private static void SetSiblingLast(object transform)
        {
            try
            {
                MethodInfo m = transform.GetType().GetMethod("SetAsLastSibling");
                if (m != null) m.Invoke(transform, null);
            }
            catch (Exception) { }
        }

        private static void SetPosition(object transform, float x, float y, float z)
        {
            try
            {
                PropertyInfo p = transform.GetType().GetProperty("position",
                    BindingFlags.Public | BindingFlags.Instance);
                Type v3 = ReflectionUtil.FindType("UnityEngine.Vector3");
                if (p == null || v3 == null) return;
                p.SetValue(transform, Activator.CreateInstance(v3, new object[] { x, y, z }), null);
            }
            catch (Exception e)
            {
                ModPackLog.Warn("menu inject: setPosition failed: " + ModPackLog.Detail(e));
            }
        }

        private static object GetParent(object transform)
        {
            if (transform == null) return null;
            try
            {
                PropertyInfo p = transform.GetType().GetProperty("parent",
                    BindingFlags.Public | BindingFlags.Instance);
                return p == null ? null : p.GetValue(transform, null);
            }
            catch (Exception) { return null; }
        }

        /// <summary>Read x/y off a Vector2 without naming the type.</summary>
        private static float Comp(object vec, string member)
        {
            if (vec == null) return 0f;
            try
            {
                FieldInfo f = vec.GetType().GetField(member,
                    BindingFlags.Public | BindingFlags.Instance);
                if (f != null) return Convert.ToSingle(f.GetValue(vec));
                PropertyInfo p = vec.GetType().GetProperty(member,
                    BindingFlags.Public | BindingFlags.Instance);
                return p == null ? 0f : Convert.ToSingle(p.GetValue(vec, null));
            }
            catch (Exception) { return 0f; }
        }

        /// <summary>Plain button, used when cloning the game's own MenuButton fails.</summary>
        private static bool AddFallback(object panelT)
        {
            object go = null;
            try
            {
                if (panelT == null || _goType == null || _textType == null || _buttonType == null)
                    return false;
                if (HasInjectedButton(panelT)) return true;
                go = NewRectGo("IFZ.ModPack.MultiplayerButton", panelT);
                SetActive(go, false);
                object t = GetTransform(go);
                if (t == null || _setParent == null) throw new InvalidOperationException("fallback transform unavailable");
                object img = null;
                if (_imageType != null)
                {
                    img = Add(go, _imageType);
                    if (!NativeSkin.SkinButtonImage(img))
                        SetColor(img, "color", 0.12f, 0.12f, 0.12f, 0.85f);
                    Set(img, "raycastTarget", true);
                }
                Rect(go, 0f, 0f, 300f, 60f);
                object label = Text(go, "联机模式", 18, 0, 0, 280, 56, "Center");
                object btn = Add(go, _buttonType);
                if (btn == null) throw new InvalidOperationException("fallback button unavailable");
                Set(btn, "targetGraphic", img);
                if (!BindClick(btn, delegate { if (ActiveGo(go)) OnMultiplayerClicked(null); }))
                    throw new InvalidOperationException("fallback click binding unavailable");
                NativeButtonState.Attach(btn, img, label);
                _pendingClone = t;
                _pendingPanel = panelT;
                _pendingAnchor = LowestButton(panelT);
                _pendingFrames = 0;
                MethodInfo last = t.GetType().GetMethod("SetAsLastSibling");
                if (last != null) last.Invoke(t, null);
                ModPackLog.Info("menu button added: 联机模式 (fallback)");
                return true;
            }
            catch (Exception e)
            {
                if (go != null) RetireEntry(AsTransform(go));
                ModPackLog.Warn("menu fallback failed: " + ModPackLog.Detail(e));
                return false;
            }
        }

        public static void OnMultiplayerClicked(object unused)
        {
            try { OnCoopClick(unused); }
            catch (Exception e) { ModPackLog.Warn("menu panel open failed: " + e.Message); }
        }

        // --------------------------------------------------------------- panel

        /// <summary>
        /// Restore the saved choices into the panel. Reopening used to show a fresh 开房
        /// draft and then overwrite the join settings the player had saved last time.
        /// </summary>
        private static void LoadDraft()
        {
            int hostPort = DefaultTitlePort, joinPort = DefaultTitlePort;
            try
            {
                string path = NetMenuConfig.ConfigPath(EmbeddedResources.GameRoot());
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
                JObject root = JObject.Parse(File.ReadAllText(path));
                JObject mp = root["Multiplayer"] as JObject;
                if (mp == null) return;
                string role = (string)mp["Role"];
                if (role == NetMenuConfig.RoleHost || role == NetMenuConfig.RoleJoin
                    || role == NetMenuConfig.RoleOff)
                    _draft.Role = role;
                else if (mp["Enabled"] != null)
                    _draft.Role = (bool)mp["Enabled"]
                        ? NetMenuConfig.RoleHost : NetMenuConfig.RoleOff;
                string ip = (string)mp["HostIp"];
                if (!string.IsNullOrEmpty(ip)) _draft.HostIp = ip;
                if (mp["Port"] != null) _draft.Port = (int)mp["Port"];
                // Port belongs to the current role. A guest's forward may still be listening when they host.
                hostPort = (role == NetMenuConfig.RoleHost || string.IsNullOrEmpty(role))
                    ? _draft.Port : (int?)mp["LastHostPort"] ?? DefaultTitlePort;
                joinPort = role == NetMenuConfig.RoleJoin ? _draft.Port : (int?)mp["LastJoinPort"] ?? DefaultTitlePort;
                _draft.LobbyEnabled = (bool?)mp["LobbyEnabled"] ?? true;
                string player = (string)mp["PlayerName"];
                if (!string.IsNullOrEmpty(player)) _draft.PlayerName = player;
                string room = (string)mp["RoomName"];
                if (!string.IsNullOrEmpty(room)) _draft.RoomName = room;
            }
            catch (Exception e) { ModPackLog.Warn("net menu draft load: " + e.Message); }
            finally
            {
                SetInputText(_portField, hostPort.ToString());
                SetInputText(_ipField, DirectDraftAddress(joinPort));
            }
        }

        public static void Show()
        {
            if (_root != null && !NativeMount.Alive(_root)) _root = null;
            if (_root != null) { RevealTitleLobby(); return; }
            if (_canvasType == null || _textType == null) return;
            _scalerTried = _raycasterTried = false;
            try
            {
                _root = _addComponent == null ? null : NewRectGo("IFZ.ModPack.NetMenu", null);
                _titleTextScale = 1f;
                if (_root == null) return;
                if (NativeMount.Alive(_titleMenu)) NativeMount.Remember(_titleMenu);
                bool native = NativeMount.Mount(GetTransform(_root), _setParent);
                object canvas = Add(_root, _canvasType);
                if (!native)
                {
                    SetEnum(canvas, "renderMode", "ScreenSpaceOverlay");
                    Set(canvas, "sortingOrder", 3000);
                    EnsureScaler();
                }
                else
                {
                    Set(canvas, "overrideSorting", true);
                    Set(canvas, "sortingOrder", 3000);
                }
                RectStretch(_root);
                EnsureRaycaster();
                BuildTitleLobby();
                LoadDraft();
                SelectHostNetwork(_draft.LobbyEnabled);
                SetInputText(_roomField, _draft.RoomName);
                SetInputText(_playerNameField, _draft.PlayerName);
                RevealTitleLobby();
                ModPackLog.Info("net menu panel opened");
            }
            catch (Exception e)
            {
                Hide();
                object broken = _root;
                _root = null;
                DestroyTitleRoot(broken);
                ModPackLog.Warn("net panel build failed: " + ModPackLog.Detail(e));
            }
        }

        private static bool _scalerTried, _raycasterTried;

        /// <summary>
        /// A Screen Space canvas without a CanvasScaler renders the 560x420 panel as
        /// literally 560 pixels - tiny on a 4K screen, clipped on a laptop.
        /// </summary>
        private static void EnsureScaler()
        {
            if (_scalerTried) return;
            _scalerTried = true;
            try
            {
                Type t = ReflectionUtil.FindType("UnityEngine.UI.CanvasScaler");
                if (t == null) return;
                object s = Add(_root, t);
                if (s == null) return;
                SetEnum(s, "uiScaleMode", "ScaleWithScreenSize");
                SetEnum(s, "screenMatchMode", "Expand");
                Set(s, "referenceResolution", Vector2(1600f, 900f));
                Set(s, "matchWidthOrHeight", 0.5f);
            }
            catch (Exception e) { ModPackLog.Warn("panel scaler: " + e.Message); }
        }

        /// <summary>
        /// A Canvas with no GraphicRaycaster receives no pointer events - every button is
        /// dead. This was missing, which made the whole config panel unclickable.
        /// </summary>
        private static void EnsureRaycaster()
        {
            if (_raycasterTried) return;
            _raycasterTried = true;
            try
            {
                Type t = ReflectionUtil.FindType("UnityEngine.UI.GraphicRaycaster");
                if (t == null) { ModPackLog.Warn("panel raycaster type missing"); return; }
                Add(_root, t);
            }
            catch (Exception e) { ModPackLog.Warn("panel raycaster: " + e.Message); }
        }

        /// <summary>Esc closes the panel, like every other window in the game.</summary>
        public static void TickInput()
        {
            if (!PanelOpen) return;
            _fitClock += UnityEngine.Time.unscaledDeltaTime;
            if (_fitClock >= .25f) { _fitClock = 0f; FitTitleLobby(); }
            bool popup = TitleNativePopup();
            UpdateTitleInputState(popup);
            if (popup) return;
            TickTitleLobbyRefresh();
            _openClock += UnityEngine.Time.unscaledDeltaTime;
            if (_openClock < 0.2f) return;   // ignore the keypress that opened it
            try
            {
                if (UnityEngine.Input.GetKeyDown(UnityEngine.KeyCode.Escape) && !TitleInputFocused()) Hide();
            }
            catch (Exception) { }
        }

        /// <summary>True while the config panel is on screen - keystrokes belong to it.</summary>
        public static bool PanelOpen
        {
            get { return NativeMount.Alive(_root) && IsActive(); }
        }

        private static bool IsActive()
        {
            try
            {
                return ActiveGo(_root);
            }
            catch (Exception) { return false; }
        }

        public static void Hide()
        {
            ReleaseTitleErrorFocus();
            CancelTitleSearch();
            if (_root != null) SetActive(_root, false);
            SyncTitleScan(false);
            ReleaseBorrowedEntry();
        }

        private static void ReleaseBorrowedEntry()
        {
            if (!NativeMount.Alive(_takenButton) || _onClickAction == null
                || _replacementListener == null) return;
            try
            {
                if (!ReferenceEquals(_onClickAction.GetValue(_takenButton), _replacementListener)) return;
                MethodInfo release = _takenButton.GetType().GetMethod("ForceUnhighlight",
                    BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
                if (release != null) release.Invoke(_takenButton, null);
            }
            catch (Exception e) { ModPackLog.Warn("native entry release: " + ModPackLog.Detail(e)); }
        }

        /// <summary>
        /// 联机大厅地址列表：玩家自己填的（如果有）排前面，后面接远端下发的节点列表。
        ///
        /// 为什么不再「配置里有就用配置」：出厂 modpack.json 里就写着 LobbyUrl，而安装器
        /// 遇到已有配置是「保留你的设置」。于是老玩家永远钉在装机那天的地址上——发表 1.3.4
        /// 改默认值，他们已经装过的那份配置一个字都不会变，改等于没改。
        ///
        /// 现在配置只在**确实改过**（填了不属于我们自己域名的地址）时才算数，其余情况交给
        /// 远端列表：加一台服务器＝改服务端的一份 JSON，不用发版，也不用管玩家的配置。
        /// 远端取不到就回退本地缓存，再回退内置常量，永远有得用、永远不阻塞主线程。
        /// </summary>
        public static List<string> LobbyUrls()
        {
            List<string> list = new List<string>();
            List<string> mine = CustomLobbyUrls();
            for (int i = 0; i < mine.Count; i++)
                if (!list.Contains(mine[i])) list.Add(mine[i]);

            string configPath = NetMenuConfig.ConfigPath(EmbeddedResources.GameRoot());
            List<string> shared = NetServers.Resolve(NetServers.CachePath(configPath));
            for (int i = 0; i < shared.Count; i++)
                if (!list.Contains(shared[i])) list.Add(shared[i]);
            return list;
        }

        /// <summary>
        /// 配置里 LobbyUrl 填的地址，**只有确实改过才返回非空**。
        /// 判据是域名：指向我们自己的域名 = 出厂值（不管哪一版发的、几台），指向别处
        /// = 自己搭的大厅，必须尊重。这样自建服的人不会被远端列表顶掉，而默认值变了
        /// 又能对所有人立刻生效。
        /// </summary>
        public static List<string> CustomLobbyUrls()
        {
            List<string> list = new List<string>();
            try
            {
                string raw = null;
                string path = NetMenuConfig.ConfigPath(EmbeddedResources.GameRoot());
                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                {
                    JObject root = JObject.Parse(File.ReadAllText(path));
                    JObject mp = root["Multiplayer"] as JObject;
                    raw = mp == null ? null : (string)mp["LobbyUrl"];
                }
                if (!string.IsNullOrEmpty(raw))
                {
                    string[] parts = raw.Split(new char[] { ',', ';' });
                    for (int i = 0; i < parts.Length; i++)
                    {
                        string one = parts[i].Trim().TrimEnd('/');
                        if (one.Length == 0) continue;
                        if (NetServers.OwnDomain(one)) continue;   // 出厂值，交给远端列表
                        if (NetServers.IsApprovedEndpoint(one)) continue;
                        if (!list.Contains(one)) list.Add(one);
                    }
                }
            }
            catch (Exception) { }
            return list;
        }

        /// <summary>兼容旧调用：配置里的第一台。新代码应当用 LobbyUrls()。</summary>
        public static string LobbyUrl()
        {
            List<string> all = LobbyUrls();
            return all.Count == 0 ? NetLobby.DefaultUrl : all[0];
        }

        /// <summary>按房间名或房间号搜索大厅，把结果填进列表行。</summary>
        private static int _lobbySearchGeneration;
        private static readonly object LobbySearchGate = new object();
        private static TitleLobbySearch _lobbySearch;
        private static int _lobbySearchWorkers;
        private static string _titleSearchQuery = "", _titleSearchSummary = "搜索公开房间";
        private static float _lastTitleRefreshAttemptAt = -TitleSearchFreshSeconds, _titleFreshnessClock;

        private sealed class TitleLobbySearch
        {
            public int Generation, Next, Completed, Workers;
            public readonly HashSet<string> Responded = new HashSet<string>();
            public int Answered { get { return Responded.Count; } }
            public bool Retired, Disposed;
            public readonly System.Threading.CancellationTokenSource Cancellation = new System.Threading.CancellationTokenSource();
            public string Query;
            public bool Preserve;
            public NetLobby.Room Anchor;
            public List<string> Urls;
            public readonly List<NetLobby.Room> Found = new List<NetLobby.Room>();
        }

        private static void RetireTitleSearchLocked(TitleLobbySearch search)
        {
            if (search == null) return;
            search.Retired = true;
            try { search.Cancellation.Cancel(); }
            catch (ObjectDisposedException) { search.Disposed = true; }
            if (search.Workers == 0 && !search.Disposed)
            {
                search.Cancellation.Dispose();
                search.Disposed = true;
            }
        }

        private static void StartAvailableTitleSearchWorkersLocked()
        {
            TitleLobbySearch search = _lobbySearch;
            while (search != null && search.Workers < 3 && search.Next < search.Urls.Count
                   && _lobbySearchWorkers < 3)
            {
                search.Workers++;
                _lobbySearchWorkers++;
                TitleLobbySearch assigned = search;
                System.Threading.CancellationToken cancellation = search.Cancellation.Token;
                var worker = new System.Threading.Thread(new System.Threading.ThreadStart(delegate
                { SearchTitleLobbyNodes(assigned, cancellation); }));
                worker.IsBackground = true;
                worker.Name = "ifz-lobby-search";
                worker.Start();
            }
        }

        public static string SearchLobby()
        {
            string q = _searchField == null ? "" : GetInput(_searchField, "").Trim();
            if (_searchPending && q == _titleSearchQuery) return null;
            _pendingTitleRoom = null;
            SetLobbyStatus("");
            BeginTitleSearch(q, _hasTitleSearch && q == _titleSearchQuery);
            return null;
        }

        private static void BeginTitleSearch(string query, bool preserve)
        {
            var search = new TitleLobbySearch { Query = query, Urls = LobbyUrls(), Preserve = preserve,
                Anchor = preserve && _page * RoomsPerPage < _lobbyRooms.Count ? _lobbyRooms[_page * RoomsPerPage] : null };
            NetLobby.PreferResponsive(search.Urls);
            if (!preserve) { _lobbyRooms.Clear(); _page = 0; _selectedTitleRoom = null; }
            _titleSearchQuery = query;
            _lastTitleRefreshAttemptAt = UnityEngine.Time.unscaledTime;
            _hasTitleSearch = true;
            _searchPending = true;
            lock (LobbySearchGate)
            {
                RetireTitleSearchLocked(_lobbySearch);
                search.Generation = ++_lobbySearchGeneration;
                _lobbySearch = search;
                StartAvailableTitleSearchWorkersLocked();
            }
            if (search.Urls.Count == 0)
            {
                ShowLobbyResults(search.Found, 0, 0, query);
            }
            else RefreshTitleSearchStatus();
            SetLobbyButton(_searchButton, true);
            RenderRoomPage();
        }

        private static void SearchTitleLobbyNodes(TitleLobbySearch assigned, System.Threading.CancellationToken cancellation)
        {
            try
            {
                while (true)
                {
                    string url;
                    lock (LobbySearchGate)
                    {
                        if (cancellation.IsCancellationRequested || !ReferenceEquals(_lobbySearch, assigned)
                            || assigned.Generation != _lobbySearchGeneration || assigned.Next >= assigned.Urls.Count)
                            return;
                        url = assigned.Urls[assigned.Next++];
                    }
                    List<NetLobby.Room> rooms;
                    bool answered;
                    try
                    {
                        bool fallback = assigned.Urls.Count > 1 && url != assigned.Urls[0] && NetLobby.Deprioritized(url);
                        NetLobby.SearchResult result = NetLobby.SearchDetailed(url, assigned.Query, cancellation,
                            fallback ? 1500 : 4000);
                        rooms = result.Rooms;
                        answered = result.Answered;
                    }
                    catch (Exception error)
                    {
                        rooms = new List<NetLobby.Room>(); answered = false;
                        if (!cancellation.IsCancellationRequested)
                            ModPackLog.Warn("lobby search node: " + ModPackLog.Detail(error));
                    }
                    if (cancellation.IsCancellationRequested) return;
                    NetPatches.Post(delegate { ApplyTitleLobbyNode(assigned, url, rooms, answered); });
                }
            }
            finally
            {
                lock (LobbySearchGate)
                {
                    assigned.Workers--; _lobbySearchWorkers--;
                    if (assigned.Retired && assigned.Workers == 0 && !assigned.Disposed)
                    {
                        assigned.Cancellation.Dispose();
                        assigned.Disposed = true;
                    }
                    StartAvailableTitleSearchWorkersLocked();
                }
            }
        }

        private static void ApplyTitleLobbyNode(TitleLobbySearch search, string url, List<NetLobby.Room> rooms, bool answered)
        {
            if (_lobbySearchGeneration != search.Generation || !ReferenceEquals(_lobbySearch, search)) return;
            search.Completed++;
            if (answered) search.Responded.Add(url);
            for (int i = 0; i < rooms.Count; i++)
            {
                rooms[i].ObservedAt = UnityEngine.Time.unscaledTime;
                MergeRoom(search.Found, rooms[i]);
            }
            for (int i = 0; i < search.Found.Count; i++)
            {
                NetLobby.Room fresh = search.Found[i];
                int old = _lobbyRooms.FindIndex(room => SameTitleRoom(room, fresh));
                if (old >= 0) _lobbyRooms[old] = fresh;
                else MergeRoom(_lobbyRooms, fresh);
            }
            bool finished = search.Completed == search.Urls.Count;
            if (finished)
            {
                var visible = new List<NetLobby.Room>();
                for (int i = 0; i < _lobbyRooms.Count; i++)
                {
                    NetLobby.Room old = _lobbyRooms[i];
                    NetLobby.Room fresh = search.Found.Find(room => SameTitleRoom(room, old));
                    if (fresh != null) MergeRoom(visible, fresh);
                    // An unrelated outage must not keep a closed room in the list.
                    else if (search.Preserve && search.Answered < search.Urls.Count
                        && old.Directories != null && old.Directories.Overlaps(search.Urls)
                        && !old.Directories.Overlaps(search.Responded)
                        && UnityEngine.Time.unscaledTime - old.ObservedAt < 3 * TitleSearchFreshSeconds)
                    {
                        old.NeedsRecheck = true;
                        MergeRoom(visible, old);
                    }
                }
                for (int i = 0; i < search.Found.Count; i++) MergeRoom(visible, search.Found[i]);
                if (search.Anchor != null)
                {
                    int anchor = visible.FindIndex(room => SameTitleRoom(room, search.Anchor));
                    if (anchor >= 0) _page = anchor / RoomsPerPage;
                }
                ShowLobbyResults(visible, search.Answered, search.Urls.Count, search.Query);
            }
            else { RefreshTitleSearchStatus(); RenderRoomPage(); }
            ContinueTitleRoomJoin(search, finished);
        }

        private static void TickTitleLobbyRefresh()
        {
            if (_selectedTitleTab != TitleTab.Browse) return;
            if (_lobbySearch != null && _pendingTitleRoom != null)
                ContinueTitleRoomJoin(_lobbySearch, !_searchPending);
            if (!PanelOpen) return;
            float now = UnityEngine.Time.unscaledTime;
            if (!_searchPending && _hasTitleSearch && now - _lastTitleSearchAt >= TitleSearchFreshSeconds
                && now - _lastTitleRefreshAttemptAt >= TitleSearchFreshSeconds)
                BeginTitleSearch(_titleSearchQuery, true);
            _titleFreshnessClock += UnityEngine.Time.unscaledDeltaTime;
            if (_titleFreshnessClock >= 1f) { _titleFreshnessClock = 0f; RefreshTitleSearchStatus(); }
        }

        private static void RefreshTitleSearchStatus()
        {
            if (_searchPending && _lobbySearch != null)
            {
                SetText(_searchStatus, (_lobbySearch.Preserve ? "正在更新房间" : "正在搜索房间")
                    + "  ·  " + _lobbySearch.Completed + "/" + _lobbySearch.Urls.Count + " 台大厅"
                    + (_lobbyRooms.Count == 0 ? "" : "  ·  " + _lobbyRooms.Count + " 间房间"));
                return;
            }
            int age = Math.Max(0, (int)(UnityEngine.Time.unscaledTime - _lastTitleSearchAt));
            SetText(_searchStatus, _titleSearchSummary + (_hasTitleSearch && _lastTitleSearchAt >= 0f
                ? "  ·  " + (age == 0 ? "刚刚更新" : age + " 秒前更新") : ""));
        }

        private static void ShowLobbyResults(List<NetLobby.Room> found, int answered, int searched, string query)
        {
            _searchPending = false;
            if (_statusSearchGeneration != 0 && _statusSearchGeneration == _lobbySearchGeneration)
                SetLobbyStatus("");
            _lastTitleSearchAt = answered > 0 ? UnityEngine.Time.unscaledTime : -TitleSearchFreshSeconds;
            _hasTitleSearch = true;
            _titleSearchQuery = query;
            for (int i = 0; i < found.Count; i++)
                if (answered > 0 && found[i].ObservedAt < 0f) found[i].ObservedAt = UnityEngine.Time.unscaledTime;
            _lobbyRooms.Clear();
            _lobbyRooms.AddRange(found);
            SetLobbyButton(_searchButton, true);
            _titleSearchSummary = answered == 0 ? "连不上大厅。可重试，也可直接加入。"
                : found.Count == 0 ? (string.IsNullOrWhiteSpace(query) ? "目前没有公开房间。" : "没有找到匹配的房间。")
                    + (answered < searched ? " 部分大厅暂不可用。" : "")
                : found.Count + " 间房间" + (answered < searched ? "  ·  部分大厅暂不可用" : "");
            RefreshTitleSearchStatus();
            RenderRoomPage();
            ModPackLog.Info("lobby search q=" + query + " hits=" + found.Count
                            + " answered=" + answered + "/" + searched);
        }

        /// <summary>
        /// 同一次开房在多个大厅只显示一行；同址重开必须保留独立条目。
        /// </summary>
        private static void MergeRoom(List<NetLobby.Room> into, NetLobby.Room r)
        {
            for (int i = 0; i < into.Count; i++)
            {
                NetLobby.Room o = into[i];
                bool identified = !string.IsNullOrEmpty(o.RoomId) && !string.IsNullOrEmpty(r.RoomId);
                bool same = identified ? o.RoomId == r.RoomId && o.WorldId == r.WorldId
                    : !string.IsNullOrEmpty(o.Relay) && o.Relay == r.Relay;
                if (!same && !identified && string.IsNullOrEmpty(o.Relay) && string.IsNullOrEmpty(r.Relay))
                    same = !string.IsNullOrEmpty(o.Code) && o.Code == r.Code && o.Ip == r.Ip && o.Port == r.Port;
                if (!same) continue;
                bool oldHasRelay = !string.IsNullOrEmpty(o.Relay);
                bool newHasRelay = !string.IsNullOrEmpty(r.Relay);
                if ((!oldHasRelay && newHasRelay) || (oldHasRelay == newHasRelay
                    && ((!string.IsNullOrEmpty(r.RoomId) && string.IsNullOrEmpty(o.RoomId))
                        || r.Age < o.Age || r.Age == o.Age && r.Ping >= 0 && (o.Ping < 0 || r.Ping < o.Ping))))
                {
                    r.MergeSources(o);
                    into[i] = r;
                }
                else o.MergeSources(r);
                return;
            }
            into.Add(r);
        }

        /// <summary>开房成功后由 NetPatches 回填大厅房间号。</summary>
        public static void SetRoomCode(string code)
        {
            if (_roomCodeText == null) return;
            SetText(_roomCodeText, string.IsNullOrEmpty(code)
                ? "" : "房间号  " + code);
        }

        /// <summary>
        /// Called every frame while the panel is open: refresh the room line and tick the
        /// discovery book so a host that quits disappears from the list.
        /// </summary>
        /// <summary>
        /// Placement is deferred because the menu is cloned in Awake, when its RectTransform
        /// still reports a 0x0 rect and a zero position - computing a coordinate there put
        /// the button at the canvas origin, behind everything. Wait for a real size.
        /// </summary>
        private static object _coopBtnLabel;
        private static PropertyInfo _coopTextProp;
        private static float _coopLabelClock;

        public static void TickPlace()
        {
            // Language changes are rare. Checking 2x/second with a cached PropertyInfo is
            // enough and avoids a per-frame reflection lookup (GetProperty walks metadata
            // every call). The write only happens when something actually changed it.
            _coopLabelClock += UnityEngine.Time.unscaledDeltaTime;
            if (_coopBtnLabel != null && _coopLabelClock >= 0.5f)
            {
                _coopLabelClock = 0f;
                try
                {
                    string now = _coopTextProp == null ? null
                        : _coopTextProp.GetValue(_coopBtnLabel, null) as string;
                    string want = EntryLabel();
                    if (now != want) _coopTextProp.SetValue(_coopBtnLabel, want, null);
                }
                catch (Exception) { }
            }

            if (_pendingClone == null) return;
            if (!NativeMount.Alive(GoOf(_pendingClone))) { DropOwnedEntry(); return; }
            _pendingFrames++;
            if (_pendingFrames < 2) return;   // let the game lay its own menu out once

            object panelT = AsTransform(_pendingPanel);
            if (panelT != null && _setParent != null)
                _setParent.Invoke(_pendingClone, new object[] { panelT, false });
            SetSiblingLast(_pendingClone);
            if (panelT != null && !HasLayoutGroup(panelT) && _pendingAnchor != null
                && PlaceUnderList(_pendingClone, _pendingAnchor) != 1)
            {
                if (_pendingFrames >= 120)
                {
                    ModPackLog.Warn("menu entry retired: native layout did not become ready");
                    DropOwnedEntry();
                }
                return;
            }
            object go = Get(_pendingClone, "gameObject");
            if (go != null) SetActive(go, true);
            RebuildLayout(panelT);

            object ap = Get(_pendingClone, "anchoredPosition");
            object rect = Get(_pendingClone, "rect");
            ModPackLog.Info("menu inject: handed to native layout | pos=("
                            + Comp(ap, "x").ToString("0") + ","
                            + Comp(ap, "y").ToString("0") + ") h="
                            + Comp(rect, "height").ToString("0")
                            + " active=" + (Get(go, "activeSelf") ?? "?"));
            _placedClone = _pendingClone;
            _pendingClone = _pendingPanel = _pendingAnchor = null;
            _pendingFrames = 0;
        }

        private static bool HasLayoutGroup(object parent)
        {
            return FindComponent(parent, ReflectionUtil.FindType("UnityEngine.UI.LayoutGroup")) != null;
        }

        private static void RetireEntry(object transform)
        {
            if (transform == null) return;
            object go = Get(transform, "gameObject");
            if (!NativeMount.Alive(go)) return;
            SetActive(go, false);
            if (_setParent != null) _setParent.Invoke(transform, new object[] { null, false });
            DestroyTitleRoot(go);
        }

        private static void DropOwnedEntry()
        {
            RetireEntry(_placedClone);
            if (!ReferenceEquals(_pendingClone, _placedClone)) RetireEntry(_pendingClone);
            _placedClone = _pendingClone = _pendingPanel = _pendingAnchor = null;
            _pendingFrames = 0;
        }

        /// <summary>Make the game's layout component recalculate after our insert.</summary>
        private static void RebuildLayout(object panelT)
        {
            try
            {
                Type rb = ReflectionUtil.FindType("UnityEngine.UI.LayoutRebuilder");
                if (rb == null || panelT == null) return;
                MethodInfo force = rb.GetMethod("ForceRebuildLayoutImmediate",
                    BindingFlags.Public | BindingFlags.Static);
                if (force != null) force.Invoke(null, new object[] { panelT });
            }
            catch (Exception e)
            {
                ModPackLog.Warn("menu inject: layout rebuild: " + ModPackLog.Detail(e));
            }
        }

        /// <summary>
        /// Last resort: a fixed corner anchor. It looks out of place but it is guaranteed to
        /// be on screen, which beats a button that exists at a coordinate nobody can see.
        /// </summary>
        private static void PlaceAtCorner(object cloneT)
        {
            try
            {
                if (cloneT == null) return;
                if (_anchorMin != null) _anchorMin.SetValue(cloneT, Vector2(0f, 0f), null);
                if (_anchorMax != null) _anchorMax.SetValue(cloneT, Vector2(0f, 0f), null);
                if (_pivot != null) _pivot.SetValue(cloneT, Vector2(0f, 0f), null);
                if (_anchoredPos != null) _anchoredPos.SetValue(cloneT, Vector2(56f, 72f), null);
                if (_sizeDelta != null) _sizeDelta.SetValue(cloneT, Vector2(340f, 52f), null);
                object go = Get(cloneT, "gameObject");
                if (go != null) SetActive(go, true);
                SetSiblingLast(cloneT);
                ModPackLog.Info("menu inject: pinned to corner (56,72) size 340x52");
            }
            catch (Exception e)
            {
                ModPackLog.Warn("menu inject: corner place failed: " + ModPackLog.Detail(e));
            }
        }

        public static string StartMode(string role)
        {
            if (role == NetMenuConfig.RoleJoin)
                return JoinFromTitle(DirectTarget(), DefaultTitlePort, null);
            if (role == NetMenuConfig.RoleHost)
                return StartHostFromTitle(false);
            if (role != NetMenuConfig.RoleOff) return TitleError("请选择联机方式。");
            var off = TitleDraft(role);
            string error = WriteConfig(off);
            if (error != null) return TitleError(error);
            _draft.Role = role;
            Hide();
            return null;
        }

        public static string ApplyAndClose()
        {
            try
            {
                var draft = TitleDraft(_draft.Role);
                if (draft.Role == NetMenuConfig.RoleHost) ReadTitleHostFields(draft);
                if (draft.Role == NetMenuConfig.RoleJoin)
                    ReadDirectAddress(draft, DirectTarget(), DefaultTitlePort);
                string refusal = ValidateTitleDraft(draft);
                if (refusal != null) return refusal;
                string error = WriteConfig(draft);
                _draft = draft;
                if (error == null) Hide();
                else TitleError(error);
                return error;
            }
            catch (Exception e) { return TitleError(ConfigWriteFailure(e)); }
        }

        public static string WriteConfig(NetMenuConfig.Draft d)
        {
            try
            {
                string busy = NetPatches.SessionRequestRefusal(d == null ? "" : d.Role);
                if (busy != null) return busy;
                string path = NetMenuConfig.ConfigPath(EmbeddedResources.GameRoot());
                if (string.IsNullOrEmpty(path) || !File.Exists(path))
                    throw new FileNotFoundException("Multiplayer configuration is missing", path);
                string json = File.ReadAllText(path);
                JObject root = JObject.Parse(json);
                JObject mp = root["Multiplayer"] as JObject;
                if (mp == null) { mp = new JObject(); root["Multiplayer"] = mp; }
                Dictionary<string, object> mut = NetMenuConfig.Mutations(d);
                string previousRole = (string)mp["Role"] ?? NetMenuConfig.RoleHost;
                if (previousRole != d.Role && mp["Port"] != null)
                {
                    if (previousRole == NetMenuConfig.RoleHost) mp["LastHostPort"] = mp["Port"];
                    if (previousRole == NetMenuConfig.RoleJoin) mp["LastJoinPort"] = mp["Port"];
                }
                foreach (KeyValuePair<string, object> kv in mut)
                    mp[kv.Key] = JToken.FromObject(kv.Value);
                string tmp = path + ".tmp";
                File.WriteAllText(tmp, root.ToString(Formatting.Indented));
                string bak = path + ".bak";
                if (File.Exists(bak)) File.Delete(bak);
                File.Replace(tmp, path, bak);
                // Changing the destination must not reinstall all gameplay and UI patches on a click.
                if ((bool?)root["Enabled"] == false || !NetPatches.TryApplyMenuSettings(mut))
                    ModPackBootstrap.Reload();
                ModPackLog.Info("net menu config applied: role=" + d.Role
                                + " port=" + d.Port + " enabled=" + (d.Role != NetMenuConfig.RoleOff));
                return null;
            }
            catch (Exception e) { return ConfigWriteFailure(e); }
        }

        private static string ConfigWriteFailure(Exception error)
        {
            ModPackLog.Error("net menu configuration save failed", error);
            Exception cause = error;
            while (cause is TargetInvocationException && cause.InnerException != null) cause = cause.InnerException;
            if (cause is FileNotFoundException || cause is DirectoryNotFoundException)
                return "配置文件缺失，请修复安装后重试。";
            if (cause is UnauthorizedAccessException)
                return "没有配置写入权限，请允许游戏修改配置后重试。";
            if (cause is JsonException)
                return "配置格式有误，请修复或恢复配置后重试。";
            if (cause is IOException)
            {
                int code = cause.HResult & 0xffff;
                if (code == 32 || code == 33)
                    return "配置文件被占用，请关闭正在编辑它的程序后重试。";
                if (code == 112 || code == 39)
                    return "磁盘空间不足，请释放空间后重试。";
                return "配置读写失败，请检查磁盘和文件状态后重试。";
            }
            return "保存配置失败，请查看日志并重试。";
        }

        // --------------------------------------------------------------- reflection helpers

        private static object GetTransform(object go)
        {
            return _goTransformProp == null ? null : _goTransformProp.GetValue(go, null);
        }

        /// <summary>
        /// A Transform for something that may already be one. menuPanel is a RectTransform
        /// (a Transform subclass, not a GameObject); asking it for .transform threw
        /// InvalidCastException and killed the whole button injection.
        /// </summary>
        private static object AsTransform(object maybeGoOrTransform)
        {
            if (maybeGoOrTransform == null) return null;
            try
            {
                Type t = maybeGoOrTransform.GetType();
                if (_transformType != null && _transformType.IsAssignableFrom(t))
                    return maybeGoOrTransform;
                return GetTransform(maybeGoOrTransform);
            }
            catch (Exception) { return null; }
        }

        /// <summary>
        /// The GameObject behind a component. Unity exposes it as a property; test doubles
        /// as a field.
        /// </summary>
        private static object GoOf(object component)
        {
            if (component == null) return null;
            try
            {
                PropertyInfo p = component.GetType().GetProperty("gameObject",
                    BindingFlags.Public | BindingFlags.Instance);
                if (p != null) return p.GetValue(component, null);
                FieldInfo f = component.GetType().GetField("gameObject",
                    BindingFlags.Public | BindingFlags.Instance);
                return f == null ? null : f.GetValue(component);
            }
            catch (Exception) { return null; }
        }

        private static object FindComponent(object transform, Type wanted)
        {
            if (transform == null || wanted == null) return null;
            MethodInfo getComp = transform.GetType().GetMethod("GetComponent",
                new[] { typeof(Type) });
            if (getComp != null) return getComp.Invoke(transform, new object[] { wanted });
            return null;
        }

        private static object NewGo(string name, object parent)
        {
            object go = Activator.CreateInstance(_goType, new object[] { name });
            ParentGo(go, parent);
            return go;
        }

        /// <summary>
        /// UI children need a RectTransform, not a plain Transform. Unity forbids adding
        /// RectTransform to an object that already has Transform, so it must be supplied
        /// to the GameObject constructor. The InputField's text viewport is a
        /// RectTransform slot - a plain Transform is silently rejected and the field
        /// cannot take keystrokes.
        /// </summary>
        private static object NewRectGo(string name, object parent)
        {
            Type rectT = _sizeDelta == null ? ReflectionUtil.FindType("UnityEngine.RectTransform") : _sizeDelta.DeclaringType;
            if (rectT == null) return NewGo(name, parent);
            object go = Activator.CreateInstance(_goType, new object[]
            {
                name, new Type[] { rectT }
            });
            ParentGo(go, parent);
            return go;
        }

        private static void ParentGo(object go, object parent)
        {
            if (parent == null) return;
            object parentT = AsTransform(parent);
            object goT = GetTransform(go);
            if (_setParent != null && parentT != null && goT != null)
                _setParent.Invoke(goT, new object[] { parentT, false });
        }

        private static object Add(object go, Type comp)
        {
            return comp == null || _addComponent == null
                ? null : _addComponent.Invoke(go, new object[] { comp });
        }

        private static object Text(object parent, string content, int size,
                                   float x, float y, float w, float h)
        {
            return Text(parent, content, size, x, y, w, h, null);
        }

        /// <param name="align">
        /// TMP 枚举名："Center" / "Left" / "Right"；传 null 保持 TMP 默认（左上）。
        /// </param>
        private static object Text(object parent, string content, int size,
                                   float x, float y, float w, float h, string align)
        {
            object go = NewRectGo("Label", parent);
            object txt = Add(go, _textType);
            SetText(txt, content);
            SetChecked(txt, "fontSize", (float)size, "label size");
            // TMP's font slot wants a TMP_FontAsset, not a UnityEngine.Font. Assigning the
            // OS font silently failed and every CJK glyph rendered as a box. Borrow the
            // asset the game's own menu already uses - it definitely has Chinese in it.
            object font = NativeSkin.Font ?? (NativeMount.Alive(_fontAsset) ? _fontAsset : MakeTmpFont());
            if (font == null)
                ModPackLog.Warn("ui: no TMP font asset - CJK will render as boxes");
            else
                SetChecked(txt, "font", font, "label font");
            NativeSkin.SkinTextColor(txt);
            NativeSkin.SkinLabel(txt);
            SetEnum(txt, "overflowMode", "Ellipsis");
            Set(txt, "raycastTarget", false);
            if (align != null) Align(txt, align);
            Rect(go, x, y, w, h);
            NativeTypography.Register(txt, size, _titleTextScale);
            return txt;
        }

        /// <summary>
        /// TMP 的默认对齐是 TopLeft，所以每个标签都贴在自身 rect 的左上角：
        /// 按钮标题挤在按钮左边缘，"居中"的说明文字也一起偏左。uGUI Text 用的是
        /// TextAnchor 而不是 TMP 的枚举，所以按类型名映射，不写死数值。
        /// </summary>
        private static void Align(object txt, string name)
        {
            if (txt == null) return;
            PropertyInfo p = txt.GetType().GetProperty("alignment",
                BindingFlags.Public | BindingFlags.Instance);
            if (p == null) return;
            string want = name;
            if (p.PropertyType.Name == "TextAnchor")
                want = name == "Center" ? "MiddleCenter"
                     : name == "Left" ? "MiddleLeft"
                     : name == "Right" ? "MiddleRight" : name;
            object value = null;
            try { value = Enum.Parse(p.PropertyType, want); }
            catch (Exception) { }
            if (value == null)
            {
                // 不同 TMP 版本的枚举名不完全一致，名字对不上就退回位布局值：
                // 水平 1/2/4 与 垂直 0x100/0x200/0x300 组合，514 = 水平居中 + 垂直中线。
                int fallback = name == "Center" ? 514 : name == "Left" ? 513 : 516;
                try { value = Enum.ToObject(p.PropertyType, fallback); }
                catch (Exception) { }
            }
            if (value == null)
            {
                ModPackLog.Warn("ui align: no enum value for " + name);
                return;
            }
            // 反射写 TMP 属性静默失败是本文件最贵的坑，所以写一次读一次。
            SetChecked(txt, "alignment", value, "label align " + name);
        }

        /// <summary>The TMP font asset borrowed from a native label, shared by every panel.</summary>
        private static object _fontAsset;

        private static void BorrowFont(object nativeLabel)
        {
            if (nativeLabel == null) return;
            try
            {
                object f = Get(nativeLabel, "font");
                if (NativeMount.Alive(f)) _fontAsset = f;
            }
            catch (Exception) { }
        }

        /// <summary>Last resort: build a TMP font asset from an installed OS font.</summary>
        private static object MakeTmpFont()
        {
            try
            {
                Type assetType = ReflectionUtil.FindType("TMPro.TMP_FontAsset");
                Type fontType = ReflectionUtil.FindType("UnityEngine.Font");
                if (assetType == null || fontType == null) return null;
                MethodInfo create = assetType.GetMethod("CreateFontAsset",
                    BindingFlags.Public | BindingFlags.Static, null,
                    new[] { fontType }, null);
                if (create == null) return null;
                object osFont = Font();
                if (osFont == null) return null;
                object asset = create.Invoke(null, new object[] { osFont });
                if (asset != null) _fontAsset = asset;
                return asset;
            }
            catch (Exception) { return null; }
        }

        private static object Get(object target, string member)
        {
            if (target == null) return null;
            try
            {
                PropertyInfo p = target.GetType().GetProperty(member,
                    BindingFlags.Public | BindingFlags.Instance);
                if (p != null) return p.GetValue(target, null);
                FieldInfo f = target.GetType().GetField(member,
                    BindingFlags.Public | BindingFlags.Instance);
                return f == null ? null : f.GetValue(target);
            }
            catch (Exception) { return null; }
        }

        /// <summary>
        /// Write a property and read it back. A reflection write that silently does nothing
        /// is the single most expensive failure mode in this file: the TMP font slot took a
        /// UnityEngine.Font, reported success, and rendered every Chinese glyph as a box.
        /// </summary>
        private static bool SetChecked(object target, string member, object value, string what)
        {
            if (target == null) return false;
            Set(target, member, value);
            object back = Get(target, member);
            bool ok = value == null
                ? back == null
                : (back != null && (ReferenceEquals(back, value) || back.Equals(value)));
            if (!ok)
            {
                ModPackLog.Warn("ui: " + what + " did not take | " + member + " <- "
                                + (value == null ? "null" : value.GetType().Name)
                                + ", got " + (back == null ? "null" : back.GetType().Name));
            }
            return ok;
        }

        private static object Font()
        {
            try
            {
                Type fontType = ReflectionUtil.FindType("UnityEngine.Font");
                MethodInfo create = fontType == null ? null : fontType.GetMethod(
                    "CreateDynamicFontFromOSFont", BindingFlags.Public | BindingFlags.Static,
                    null, new Type[] { typeof(string), typeof(int) }, null);
                return create == null ? null : create.Invoke(null, new object[] { "Microsoft YaHei", 18 });
            }
            catch (Exception) { return null; }
        }

        /// <summary>Full-screen dimmer behind the card, stretched to every corner.</summary>
        private static void RectStretch(object go)
        {
            try
            {
                object t = GetTransform(go);
                if (t == null) return;
                PropertyInfo amin = t.GetType().GetProperty("anchorMin",
                    BindingFlags.Public | BindingFlags.Instance);
                PropertyInfo amax = t.GetType().GetProperty("anchorMax",
                    BindingFlags.Public | BindingFlags.Instance);
                if (amin != null) amin.SetValue(t, Vector2(0f, 0f), null);
                if (amax != null) amax.SetValue(t, Vector2(1f, 1f), null);
                if (_sizeDelta != null && _sizeDelta.DeclaringType.IsInstanceOfType(t))
                    _sizeDelta.SetValue(t, Vector2(0f, 0f), null);
                PropertyInfo ap = t.GetType().GetProperty("anchoredPosition",
                    BindingFlags.Public | BindingFlags.Instance);
                if (ap != null) ap.SetValue(t, Vector2(0f, 0f), null);
            }
            catch (Exception e) { ModPackLog.Warn("panel stretch: " + ModPackLog.Detail(e)); }
        }

        private static void Button(object parent, string label, float x, float y, Action onClick)
        {
            LobbyButton("TitleLobby.FallbackEntry", parent, label, x, y, 160, 44, onClick);
        }

        private static object InputBox(object parent, string placeholder,
                                       float x, float y, float w)
        {
            object go = NewRectGo("Input", parent);
            Rect(go, x, y, w, 40);
            object img = null;
            if (_imageType != null)
            {
                img = Add(go, _imageType);
                if (!NativeSkin.SkinInputImage(img))
                {
                    LobbyColor(img, 19, 22, 24);
                    Set(img, "raycastTarget", true);
                }
            }

            object input = Add(go, _inputType);
            if (input == null) return null;
            Set(input, "richText", false);

            // A bare TMP_InputField cannot receive keystrokes: it needs a child TMP text
            // as its textComponent and a viewport to render/caret into. Build both.
            object area = NewRectGo("Text Area", go);
            object areaT = GetTransform(area);
            Rect(area, 0f, 0f, w - 18f, 36f);
            Add(area, ReflectionUtil.FindType("UnityEngine.UI.RectMask2D"));
            if (img != null) Set(input, "targetGraphic", img);
            bool viewportSet = SetChecked(input, "textViewport", areaT, "input viewport");
            if (!viewportSet)
                ModPackLog.Warn("input viewport property name changed - text may not accept clicks");

            object textGo = NewRectGo("Text", area);
            object textComp = Add(textGo, _textType);
            if (textComp != null)
            {
                ApplyFont(textComp, 14);
                Align(textComp, "Left");
                SetEnum(textComp, "overflowMode", "Overflow");
                Set(textComp, "enableWordWrapping", false);
                Set(textComp, "richText", false);
                SetText(textComp, "");
                Set(textComp, "raycastTarget", false);
                Rect(textGo, 0f, 0f, w - 18f, 36f);
                NativeTypography.Register(textComp, 14f, _titleTextScale);
                Set(input, "textComponent", textComp);
            }

            object phGo = NewRectGo("Placeholder", area);
            object phComp = Add(phGo, _textType);
            if (phComp != null)
            {
                ApplyFont(phComp, 14);
                Align(phComp, "Left");
                SetText(phComp, placeholder);
                Set(phComp, "raycastTarget", false);
                LobbyColor(phComp, 155, 164, 162);
                Rect(phGo, 0f, 0f, w - 18f, 36f);
                NativeTypography.Register(phComp, 14f, _titleTextScale);
                Set(input, "placeholder", phComp);
            }
            return input;
        }

        /// <summary>Apply the same CJK-safe font setup to a TMP label.</summary>
        private static void ApplyFont(object txt, int size)
        {
            object font = NativeSkin.Font ?? (NativeMount.Alive(_fontAsset) ? _fontAsset : MakeTmpFont());
            if (font != null) SetChecked(txt, "font", font, "input font");
            SetChecked(txt, "fontSize", (float)size, "input size");
            NativeSkin.SkinTextColor(txt);
            NativeSkin.SkinLabel(txt);
            SetEnum(txt, "overflowMode", "Ellipsis");
        }

        private static void SetInputText(object input, string value)
        {
            if (input == null) return;
            PropertyInfo t = input.GetType().GetProperty("text",
                BindingFlags.Public | BindingFlags.Instance);
            if (t != null) t.SetValue(input, value, null);
        }

        private static string GetInput(object input, string fallback)
        {
            if (input == null) return fallback;
            try
            {
                PropertyInfo t = input.GetType().GetProperty("text",
                    BindingFlags.Public | BindingFlags.Instance);
                string v = t == null ? null : t.GetValue(input, null) as string;
                return v ?? fallback;
            }
            catch (Exception) { return fallback; }
        }

        private static bool BindClick(object btn, Action onClick)
        {
            if (btn == null || onClick == null) return false;
            try
            {
                Type bt = btn.GetType();
                PropertyInfo onClickProp = bt.GetProperty("onClick",
                    BindingFlags.Public | BindingFlags.Instance);
                object clickEvent = onClickProp == null ? null : onClickProp.GetValue(btn, null);
                if (clickEvent == null) return false;
                MethodInfo add = clickEvent.GetType().GetMethod("AddListener");
                if (add == null) return false;
                Type unityAction = add.GetParameters()[0].ParameterType;
                Delegate d = Delegate.CreateDelegate(unityAction, onClick.Target, onClick.Method);
                add.Invoke(clickEvent, new object[] { d });
                return true;
            }
            catch (Exception) { return false; }
        }

        private static void SetText(object target, string value)
        {
            if (target == null || value == null) return;
            PropertyInfo t = target.GetType().GetProperty("text",
                BindingFlags.Public | BindingFlags.Instance);
            if (t != null) t.SetValue(target, value, null);
        }

        private static string GetText(object target)
        {
            if (target == null) return null;
            try
            {
                PropertyInfo t = target.GetType().GetProperty("text",
                    BindingFlags.Public | BindingFlags.Instance);
                return t == null ? null : t.GetValue(target, null) as string;
            }
            catch (Exception) { return null; }
        }

        private static void SetName(object go, string name)
        {
            PropertyInfo n = go.GetType().GetProperty("name",
                BindingFlags.Public | BindingFlags.Instance);
            if (n != null) n.SetValue(go, name, null);
        }

        private static void Set(object target, string prop, object value)
        {
            if (target == null) return;
            try
            {
                PropertyInfo p = target.GetType().GetProperty(prop,
                    BindingFlags.Public | BindingFlags.Instance);
                if (p != null) { p.SetValue(target, value, null); return; }
                FieldInfo f = target.GetType().GetField(prop,
                    BindingFlags.Public | BindingFlags.Instance);
                if (f != null) f.SetValue(target, value);
            }
            catch (Exception) { }
        }

        private static void SetColor(object target, string prop, float r, float g, float b, float a)
        {
            try
            {
                Type colorType = ReflectionUtil.FindType("UnityEngine.Color");
                object c = Activator.CreateInstance(colorType, new object[] { r, g, b, a });
                Set(target, prop, c);
            }
            catch (Exception) { }
        }

        private static void SetEnum(object target, string prop, string name)
        {
            try
            {
                PropertyInfo p = target.GetType().GetProperty(prop,
                    BindingFlags.Public | BindingFlags.Instance);
                if (p == null) return;
                p.SetValue(target, Enum.Parse(p.PropertyType, name), null);
            }
            catch (Exception) { }
        }

        private static void Rect(object go, float x, float y, float w, float h)
        {
            try
            {
                object t = GetTransform(go);
                PropertyInfo anchor = t.GetType().GetProperty("anchoredPosition",
                    BindingFlags.Public | BindingFlags.Instance);
                if (anchor != null) anchor.SetValue(t, Vector2(x, y), null);
                if (_sizeDelta != null &&
                    _sizeDelta.DeclaringType.IsInstanceOfType(t))
                    _sizeDelta.SetValue(t, Vector2(w, h), null);
            }
            catch (Exception) { }
        }

        private static object Vector2(float x, float y)
        {
            Type vt = ReflectionUtil.FindType("UnityEngine.Vector2");
            return Activator.CreateInstance(vt, new object[] { x, y });
        }

        private static void SetActive(object go, bool on)
        {
            try
            {
                MethodInfo m = go.GetType().GetMethod("SetActive",
                    BindingFlags.Public | BindingFlags.Instance);
                if (m != null) m.Invoke(go, new object[] { on });
            }
            catch (Exception) { }
        }

    }
}
