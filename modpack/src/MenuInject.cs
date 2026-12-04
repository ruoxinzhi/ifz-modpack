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
    /// missing the vanilla menu is untouched. On apply we mutate only the four documented
    /// keys of Multiplayer, write atomically, and call ModPackBootstrap.Reload() so the
    /// change is live without a restart.
    /// </summary>
    public static class MenuInject
    {
        private const string HarmonyId = "ifz.modpack.menu";
        private static readonly Harmony Harmony = new Harmony(HarmonyId);
        private static bool _applied;
        private static float _menuAwakeAt;
        // Remember what we overwrote so disabling co-op restores the game's own button.
        private static object _takenButton;     // bugReportBtn MenuButton component
        private static object _takenGo;         // its GameObject
        private static string _originalText;    // prefab text before we wrote "联机模式"
        // 原文本可能本来就是空串，用 null 判断会重复抓取，抓到的是我们自己写进去的字。
        private static bool _originalCaptured;
        // The click handler is appended by AddClickListener; re-binding on every
        // ShowPanel piled up one extra listener per menu open.
        private static object _listenerTarget;

        private static Type _menuType, _menuButtonType, _goType, _canvasType;
        private static Type _imageType, _textType, _inputType, _buttonType, _transformType;
        private static FieldInfo _sourceButton, _menuPanel, _buttonText;
        private static FieldInfo _exitButton;   // the last row of the button column
        private static FieldInfo _bugReportBtn; // hidden by ShowPanel(); reused as our entry
        private static FieldInfo _onClickAction; // MenuButton._onClickListener
        private static MethodInfo _showPanel;
        private static MethodInfo _addListener, _addComponent, _instantiate, _setParent;
        private static PropertyInfo _transformProp, _sizeDelta, _goTransformProp;
        private static PropertyInfo _anchoredPos, _pivot, _anchorMin, _anchorMax;

        private static object _root, _ipField, _portField, _status, _roomLabel;
        private static object _ipRow, _portRow, _findRow;  // role-visible containers
        /// <summary>
        /// 端口默认折叠。绝大多数人一辈子不用动它，摊在面上只会让人以为自己漏填了
        /// 什么；需要改的人（端口被占、要指定固定端口）点一下「高级」就能看到。
        /// </summary>
        private static bool _advanced;
        // 联机大厅：房主填房间名，客人搜房间名/房间号，列表点选后自动填地址。
        private static object _roomRow, _roomField, _roomCodeText, _roomCodeGo;
        private static object _searchRow, _searchField, _lobbyList;
        private static readonly object[] _lobbyButtons = new object[4];   // 默认大厅结果不多，4 行够；第 5 行会压住摘要行
        private static readonly object[] _lobbyLabels = new object[4];
        private static readonly List<NetLobby.Room> _lobbyRooms = new List<NetLobby.Room>();
        private static object _hostCard, _joinCard, _offCard;   // mode-card Image objects
        private static float _roomClock;
        private static float _openClock;
        private static object _pendingClone, _pendingPanel;
        private static int _pendingFrames;
        private static NetMenuConfig.Draft _draft = new NetMenuConfig.Draft();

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
                    _transformProp = null;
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
            _coopBtnLabel = null;
            _coopTextProp = null;
            _listenerTarget = null;
            _coopLabelClock = 0f;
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

        /// <summary>
        /// Hand the player to the game's own city picker - the exact entry the native
        /// 新游戏 button uses (MenuCanvas.ShowCitySearch: earth view, map canvases, the
        /// city-select keyboard controller). Returns false when no main menu is alive.
        /// Our panel lives under panelsParent, which ShowCitySearch does not know about,
        /// so it is hidden here first.
        /// </summary>
        private static bool OpenCityPicker()
        {
            try
            {
                object menu = FindLiveMainMenu();
                if (menu == null) return false;
                MethodInfo pick = menu.GetType().GetMethod("ShowCitySearch",
                    BindingFlags.Public | BindingFlags.Instance);
                if (pick == null) return false;
                Hide();
                pick.Invoke(menu, null);
                return true;
            }
            catch (Exception e)
            {
                ModPackLog.Warn("city picker failed: " + e.Message);
                return false;
            }
        }

        /// <summary>Return the borrowed bugReportBtn to its original, hidden state.</summary>
        private static void RestoreNativeButton()
        {
            try
            {
                if (_takenButton != null && _originalText != null)
                    SetText(_buttonText == null ? null : _buttonText.GetValue(_takenButton),
                            _originalText);
                if (_takenGo != null) SetActive(_takenGo, false);
            }
            catch (Exception e) { ModPackLog.Warn("menu button restore failed: " + e.Message); }
            _takenButton = null;
            _takenGo = null;
            _originalText = null;
            _originalCaptured = false;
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
            get { return NativeMount.Alive(_takenGo); }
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
                object btn = _bugReportBtn.GetValue(__instance);
                if (btn == null) return;
                object go = GoOf(btn);
                if (go == null) return;
                object label = _buttonText.GetValue(btn);
                _coopBtnLabel = label;
                _coopTextProp = label == null ? null : label.GetType().GetProperty("text",
                    BindingFlags.Public | BindingFlags.Instance);
                _coopLabelClock = 0f;
                // Save the prefab's own text once, before our first overwrite, so RemoveAll
                // can hand the button back exactly as the game shipped it.
                if (!ReferenceEquals(_takenButton, btn))
                {
                    // 场景重建会换一个按钮对象。只记住第一个的话，EntryTaken 会一直指着
                    // 已销毁的对象——NetMenus 那边就以为入口还在，于是谁都不再注入。
                    _takenButton = btn;
                    _takenGo = go;
                    _listenerTarget = null;
                    _originalCaptured = false;
                }
                if (!_originalCaptured)
                {
                    _originalText = _coopTextProp == null ? null
                        : _coopTextProp.GetValue(label, null) as string;
                    _originalCaptured = true;
                }
                SetText(label, EntryLabel());
                BorrowFont(label);

                // MenuButton routes clicks through its private listener. Replace it with
                // ours so the original "ShowBugReporter" never fires.
                MethodInfo add = null;
                foreach (MethodInfo m in _menuButtonType.GetMethods(
                             BindingFlags.Public | BindingFlags.Instance))
                {
                    if (m.Name == "AddClickListener" && m.GetParameters().Length == 1)
                    { add = m; break; }
                }
                if (add != null && !ReferenceEquals(_listenerTarget, btn))
                {
                    // Only a button we have not bound yet gets another listener; the
                    // native table survives until the scene rebuilds it.
                    Type listenerType = add.GetParameters()[0].ParameterType;
                    MethodInfo handler = typeof(MenuInject).GetMethod("OnCoopClick",
                        BindingFlags.Public | BindingFlags.Static);
                    Delegate d = Delegate.CreateDelegate(listenerType, null, handler);
                    add.Invoke(btn, new object[] { d });
                    _listenerTarget = btn;
                }
                else if (_onClickAction != null)
                {
                    // Fallback: bind the Unity Button directly.
                    PropertyInfo bp = _menuButtonType.GetProperty("Button",
                        BindingFlags.Public | BindingFlags.Instance);
                    object unityBtn = bp == null ? null : bp.GetValue(btn, null);
                    BindClick(unityBtn, delegate { Show(); });
                }
                SetActive(go, true);
                // button reused
                ModPackLog.Info("menu button taken over: 联机模式 (hidden bugReportBtn)");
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
                if (HasInjectedButton(panel)) return;

                step = "instantiate";
                object clone = CloneGo(templateGo);
                if (clone == null) { ModPackLog.Warn("menu inject: Instantiate returned null"); return; }

                step = "parent";
                // menuPanel is a RectTransform (already a Transform), not a GameObject.
                // Feeding it to GameObject.transform threw InvalidCastException.
                object panelT = AsTransform(panel);
                object cloneT = AsTransform(clone);
                if (panelT == null || cloneT == null)
                {
                    ModPackLog.Warn("menu inject: transform missing (panel="
                                    + (panelT != null) + " clone=" + (cloneT != null) + ")");
                    return;
                }
                // menuPanel is the whole left column (it reports 1080 tall - the full
                // screen), not the button list. settingsBtn's parent is the list itself,
                // so that is the box to sit under.
                object templateT = AsTransform(templateGo);
                object listT = GetParent(templateT);
                if (listT == null || Comp(Get(listT, "rect"), "height") > Comp(Get(panelT, "rect"), "height") - 1f)
                    listT = panelT;
                // Stay in the SAME parent as the native buttons. Moving it elsewhere kept
                // the clone's inherited anchors but changed their reference frame, which
                // parked the button in the bottom-left corner of the screen.
                // Leave the clone in the game's own button list. The seven buttons all
                // report anchoredPosition (0,0), which proves a layout component places
                // them - fighting it with manual coordinates can never work.
                object hostT = panelT;
                if (_setParent != null) _setParent.Invoke(cloneT, new object[] { hostT, false });

                // Defer the placement: at Awake the rect is still 0x0, so any coordinate
                // computed there lands at the canvas origin. The anchor is exitBtn - the
                // real last row - not "the lowest MenuButton", which is 发送反馈.
                step = "layout";
                _pendingClone = cloneT;
                _pendingPanel = panelT;
                _pendingFrames = 0;

                step = "name";
                SetName(clone, "IFZ.ModPack.MultiplayerButton");

                step = "component";
                object menuBtn = FindComponent(cloneT, _menuButtonType);
                if (menuBtn == null) { ModPackLog.Warn("menu inject: clone has no MenuButton"); return; }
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
                if (!BindClick(unityBtn, delegate { OnMultiplayerClicked(null); }))
                    ModPackLog.Warn("menu button click binding unavailable");
                else ModPackLog.Info("menu button added: 联机模式");
            }
            catch (Exception e)
            {
                ModPackLog.Warn("menu button add failed at [" + step + "]: " + ModPackLog.Detail(e));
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
                _anchoredPos.SetValue(cloneT, Vector2(ax, ny), null);
                _sizeDelta.SetValue(cloneT, Vector2(w, h), null);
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
            try
            {
                if (panelT == null || _goType == null || _textType == null || _buttonType == null)
                    return false;
                object go = NewGo("IFZ.ModPack.MultiplayerButton", null);
                object t = GetTransform(go);
                if (t == null || _setParent == null) return false;
                object hostT = GetParent(panelT) ?? panelT;
                _setParent.Invoke(t, new object[] { hostT, false });
                if (_imageType != null)
                {
                    object img = Add(go, _imageType);
                    SetColor(img, "color", 0.12f, 0.12f, 0.12f, 0.85f);
                    Set(img, "raycastTarget", true);
                }
                Rect(go, 0f, 0f, 320f, 48f);
                Text(go, "联机模式", 18, 0, 0, 300, 44);
                object btn = Add(go, _buttonType);
                if (btn == null) return false;
                if (!BindClick(btn, delegate { OnMultiplayerClicked(null); })) return false;
                _pendingClone = t;
                _pendingPanel = panelT;
                _pendingFrames = 0;
                MethodInfo last = t.GetType().GetMethod("SetAsLastSibling");
                if (last != null) last.Invoke(t, null);
                ModPackLog.Info("menu button added: 联机模式 (fallback)");
                return true;
            }
            catch (Exception e)
            {
                ModPackLog.Warn("menu fallback failed: " + ModPackLog.Detail(e));
                return false;
            }
        }

        public static void OnMultiplayerClicked(object unused)
        {
            try { Show(); }
            catch (Exception e) { ModPackLog.Warn("menu panel open failed: " + e.Message); }
        }

        // --------------------------------------------------------------- panel

        /// <summary>
        /// Restore the saved choices into the panel. Reopening used to show a fresh 开房
        /// draft and then overwrite the join settings the player had saved last time.
        /// </summary>
        private static void LoadDraft()
        {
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
                string player = (string)mp["PlayerName"];
                if (!string.IsNullOrEmpty(player)) _draft.PlayerName = player;
                string room = (string)mp["RoomName"];
                if (!string.IsNullOrEmpty(room)) _draft.RoomName = room;
            }
            catch (Exception e) { ModPackLog.Warn("net menu draft load: " + e.Message); }
        }

        public static void Show()
        {
            if (_root != null && !NativeMount.Alive(_root)) _root = null;
            if (_root != null) { SetActive(_root, true); Refresh(); return; }
            if (_canvasType == null || _textType == null) return;
            _scalerTried = _raycasterTried = false;
            try
            {
                _root = _addComponent == null ? null : NewRectGo("IFZ.ModPack.NetMenu", null);
                // Grow the main menu's own tree when possible; a private overlay canvas is
                // only the fallback for a scene without a resolvable native menu.
                bool native = NativeMount.Mount(GetTransform(_root), _setParent);
                if (!native)
                {
                    object canvas = Add(_root, _canvasType);
                    SetEnum(canvas, "renderMode", "ScreenSpaceOverlay");
                    Set(canvas, "sortingOrder", 2000);
                }
                else
                {
                    // 挂进原版菜单树只保证「在同一个父节点里排最后」，管不了另一个
                    // Canvas 上的元素：原版按钮的 sortingOrder 更高时会压在半透明
                    // 遮罩上，露出一个无字按钮块。给 root 套一层 overrideSorting 的
                    // 嵌套 Canvas，把整块面板顶到所有原版 UI 之上。
                    // 嵌套 Canvas 不能改 renderMode（继承父级），只覆盖排序。
                    object canvas = Add(_root, _canvasType);
                    if (canvas != null)
                    {
                        Set(canvas, "overrideSorting", true);
                        Set(canvas, "sortingOrder", 3000);
                        EnsureRaycaster();   // 嵌套 Canvas 要自己的 raycaster 才吃点击
                    }
                }
                RectStretch(_root);
                if (!native) DontDestroy(_root);
                EnsureScaler();
                EnsureRaycaster();

                // Full-screen dimmer: the menu is readable even over the bright city view.
                object dim = NewGo("Dim", _root);
                if (_imageType != null)
                {
                    object dimg = Add(dim, _imageType);
                    SetColor(dimg, "color", 0.01f, 0.02f, 0.03f, 0.70f);
                    Set(dimg, "raycastTarget", true);
                }
                RectStretch(dim);

                // Card. Generous padding so nothing is crammed against an edge.
                object panel = NewRectGo("Panel", _root);
                Rect(panel, 0f, 0f, 680f, 720f);
                if (_imageType != null)
                {
                    object img = Add(panel, _imageType);
                    if (!NativeSkin.SkinPanelImage(img))
                    {
                        SetColor(img, "color", 0.07f, 0.09f, 0.12f, 0.985f);
                        Set(img, "raycastTarget", true);
                    }
                }

                // ---- header ----
                // 面板 680 宽 => 内容区 [-308, 308]，所有左边界从这里起算。
                Text(panel, "联机", 34, -248f, 262f, 120f, 46, "Left");
                Text(panel, "和朋友一起守同一座城", 16, -26f, 262f, 300f, 24, "Left");
                Text(panel, "开房后正常开局或读档；加入会自动加载房主的城市",
                     14, -8f, 224f, 600f, 30, "Left");
                Rule(panel, 0f, 202f, 616f);

                // ---- step 1: mode cards ----
                // Panel is 680 wide => x in [-340,340]. Left-aligned text is placed by its
                // CENTER (Rect uses anchoredPosition), so center = -340 + width/2.
                Text(panel, "1  选玩法", 17, -208f, 176f, 200f, 30, "Left");
                _hostCard = CardButton(panel, "开房", "我来建房间，朋友连我", -210f, 110f, 200f, 92f,
                    delegate { _draft.Role = NetMenuConfig.RoleHost; Refresh(); });
                _joinCard = CardButton(panel, "加入", "连朋友开的房间", 0f, 110f, 200f, 92f,
                    delegate { _draft.Role = NetMenuConfig.RoleJoin; Refresh(); });
                _offCard = CardButton(panel, "单机", "先不开联机", 210f, 110f, 200f, 92f,
                    delegate { _draft.Role = NetMenuConfig.RoleOff; Refresh(); });

                // ---- step 2: connection details ----
                // The section title stays (contract). Only a guest needs an address; the
                // hint says so instead of leaving a host staring at four dead boxes.
                Text(panel, "2  连接设置", 17, -238f, 44f, 140f, 30, "Left");
                Text(panel, "开房填房间名，加入填地址或搜房间", 12, 26f, 46f, 360f, 24, "Left");
                SmallButton(panel, "高级", 276f, 46f, 64f, 30f,
                            delegate { _advanced = !_advanced; Refresh(); });
                _portRow = InputRow(panel, "端口", "7777", 190f, -14f, 150f,
                                    out _portField);
                // 一个框收下三种入口：玩家只需要知道「填朋友的房间信息」，
                // 不必先分清 IP / Steam 号 / 房间号有什么区别。
                _ipRow = InputRow(panel, "朋友的房间", "房间号 / Steam 号 / IP 都行",
                                  -150f, -14f, 300f, out _ipField);
                _roomRow = InputRow(panel, "房间名（朋友在联机大厅搜这个）", "我的守城房",
                                    -150f, -14f, 300f, out _roomField);

                // 房主专属：大厅分配到的房间号，开房成功后回填
                _roomCodeText = Text(panel, "", 14, -93f, -70f, 430f, 28f, "Left");
                // SetActive lives on the GameObject, not on the Text component; the old
                // call silently did nothing and the code row stayed visible for guests.
                _roomCodeGo = _roomCodeText == null ? null : Get(_roomCodeText, "gameObject");

                // 大厅搜索：房间名或房间号都能搜
                _searchRow = NewRectGo("SearchRow", panel);
                Rect(_searchRow, 0f, 0f, 680f, 720f);
                Text(_searchRow, "搜房间名或房间号", 13, -233f, -60f, 150f, 24f, "Left");
                _searchField = InputBox(_searchRow, "例如 灰堡 或 QTDYF2", -150f, -98f, 300f);
                SmallButton(_searchRow, "搜索房间", 190f, -98f, 150f, 38f,
                            delegate { SearchLobby(); });

                // 房间列表：点「选」自动把 IP 和端口填进上面的输入框
                _lobbyList = NewRectGo("LobbyList", panel);
                Rect(_lobbyList, 0f, 0f, 680f, 720f);
                for (int i = 0; i < _lobbyButtons.Length; i++)
                {
                    int idx = i;
                    // 文字与按钮原本重叠 90px（文字右边界 280、按钮左边界 190），
                    // 加延迟信息后文字更宽，直接盖住「选」。文字收到 [-160, 270]，按钮让到 280。
                    _lobbyLabels[i] = Text(_lobbyList, "", 13, -135f, -118f - i * 34f, 380f, 30f, "Left");
                    _lobbyButtons[i] = SmallButton(_lobbyList, "选", 280f, -118f - i * 34f, 60f, 30f,
                                delegate { PickLobbyRoom(idx); });
                    // A row with no room behind it must not look clickable: the button used
                    // to exist from the start and silently did nothing until a search filled it.
                    if (_lobbyButtons[i] != null) SetActive(_lobbyButtons[i], false);
                }

                // 同一 WiFi 的局域网发现作为兜底
                _findRow = NewRectGo("FindRow", panel);
                Rect(_findRow, 0f, 0f, 680f, 720f);
                _roomLabel = Text(_findRow, "正在找同一WiFi里的房间…", 13, -108f, -252f, 440f, 44, "Left");
                SmallButton(_findRow, "用找到的房间", 190f, -254f, 150f, 34f,
                            delegate { UseFoundRoom(); });
                NetDiscovery.StartScan();

                // 状态行挪到卡片下方：底部要放结果列表、摘要行、动作按钮和 Esc 提示，四层放不下。
                _status = Text(panel, "", 14, 120f, 176f, 380f, 38, "Center");
                Rule(panel, 0f, -284f, 616f);

                // ---- actions ----
                // 280+20+160=460，居中后占 [-230, 230]；两个按钮同高同基线。
                BigButton(panel, "开始联机", -90f, -314f, 280f, 56f,
                    delegate { StartMode(_draft.Role); });
                SmallButton(panel, "取消", 150f, -314f, 160f, 56f, delegate { Hide(); });
                Text(panel, "Esc 也可以关闭", 11, 284f, -314f, 106f, 22, "Center");

                LoadDraft();
                SetInputText(_ipField, _draft.HostIp);
                SetInputText(_portField, _draft.Port.ToString());
                SetInputText(_roomField, _draft.RoomName);
                Refresh();
                _openClock = 0f;
                ModPackLog.Info("net menu panel opened");
            }
            catch (Exception e) { ModPackLog.Warn("net panel build failed: " + ModPackLog.Detail(e)); }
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
                Set(s, "referenceResolution", Vector2(1920f, 1080f));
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
            if (_root == null) return;
            if (!IsActive()) return;
            _openClock += UnityEngine.Time.unscaledDeltaTime;
            if (_openClock < 0.2f) return;   // ignore the keypress that opened it
            try
            {
                if (UnityEngine.Input.GetKeyDown(UnityEngine.KeyCode.Escape)) Hide();
            }
            catch (Exception) { }
        }

        /// <summary>True while the config panel is on screen - keystrokes belong to it.</summary>
        public static bool PanelOpen
        {
            get { return _root != null && IsActive(); }
        }

        private static bool IsActive()
        {
            try
            {
                PropertyInfo p = _root.GetType().GetProperty("activeSelf",
                    BindingFlags.Public | BindingFlags.Instance);
                return p == null || (bool)p.GetValue(_root, null);
            }
            catch (Exception) { return false; }
        }

        public static void Hide()
        {
            _lobbySearchGeneration++;
            if (float.IsPositiveInfinity(_roomFeedbackUntil))
            {
                _roomFeedbackUntil = 0f;
                SetText(_roomLabel, "搜索已取消，可重新搜索。选择房间后点击开始联机即可加入。");
            }
            if (_root != null) SetActive(_root, false);
            NetDiscovery.StopScan();
        }

        /// <summary>Fill the IP field with the first discovered room (or cycle).</summary>
        public static string UseFoundRoom()
        {
            List<NetDiscovery.Peer> peers = NetDiscovery.Peers();
            if (peers.Count == 0) { SetText(_roomLabel, "没找到房间，请手动填地址"); return "no room"; }
            NetDiscovery.Peer p = peers[0];
            // Fill both halves of the room code: ip:port is what the host shares.
            NetMenuConfig.RememberRoom(p.Ip, p.Port, new NetLobby.Room { WorldId = p.WorldId, RoomId = p.RoomId });
            SetInputText(_ipField, p.Ip);
            SetInputText(_portField, p.Port.ToString());
            SetText(_roomLabel, "已填入 " + p.Room + "（" + p.Ip + ":" + p.Port + "）"
                              + (string.IsNullOrEmpty(p.City) ? "" : " 城市 " + p.City));
            ModPackLog.Info("room picked: " + p.Room + " " + p.Ip + ":" + p.Port);
            return null;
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
        public static string SearchLobby()
        {
            string q = _searchField == null ? "" : GetInput(_searchField, "").Trim();
            List<string> urls = LobbyUrls();
            int generation = ++_lobbySearchGeneration;
            _lobbyRooms.Clear();
            for (int i = 0; i < _lobbyLabels.Length; i++)
            {
                if (_lobbyLabels[i] != null) SetText(_lobbyLabels[i], "");
                if (_lobbyButtons[i] != null) SetActive(_lobbyButtons[i], false);
            }
            SetText(_roomLabel, "正在搜索房间，请稍等…");
            _roomFeedbackUntil = float.PositiveInfinity;
            System.Threading.ThreadPool.QueueUserWorkItem(delegate
            {
                var found = new List<NetLobby.Room>();
                int answered = 0;
                for (int u = 0; u < urls.Count; u++)
                {
                    if (System.Threading.Volatile.Read(ref _lobbySearchGeneration) != generation) return;
                    List<NetLobby.Room> one = NetLobby.Search(urls[u], q);
                    if (string.IsNullOrEmpty(NetLobby.LastError)) answered++;
                    for (int i = 0; i < one.Count; i++) MergeRoom(found, one[i]);
                }
                NetPatches.Post(delegate
                {
                    if (_lobbySearchGeneration != generation) return;
                    ShowLobbyResults(found, answered, urls.Count, q);
                });
            });
            return null;
        }

        private static void ShowLobbyResults(List<NetLobby.Room> found, int answered, int searched, string query)
        {
            bool offline = answered == 0;
            _lobbyRooms.Clear();
            _lobbyRooms.AddRange(found);
            for (int i = 0; i < _lobbyLabels.Length; i++)
            {
                bool live = i < _lobbyRooms.Count;
                if (_lobbyLabels[i] != null)
                    SetText(_lobbyLabels[i], live ? _lobbyRooms[i].Line : "");
                if (_lobbyButtons[i] != null) SetActive(_lobbyButtons[i], live);
            }
            if (_roomLabel != null)
                SetText(_roomLabel, offline
                    ? "大厅连不上：检查网络，或直接手动填房主地址"
                    : found.Count == 0
                        ? "没搜到房间：可以手动填地址，或用同一 WiFi 里的房间"
                        : "在 " + searched + " 台大厅里搜到 " + found.Count
                          + " 个房间（" + answered + " 台在线）"
                          + (found.Count > _lobbyButtons.Length
                              ? "，只列前 " + _lobbyButtons.Length + " 个" : "")
                          + "，点「选」自动填地址");
            // The discovery line rewrites this label once a second; hold the result long
            // enough for a human to read it.
            _roomFeedbackUntil = UnityEngine.Time.unscaledTime + 4f;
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
                    into[i] = r;
                return;
            }
            into.Add(r);
        }

        /// <summary>点房间列表的一行：把该房间的 IP 和端口填进输入框。</summary>
        private static void PickLobbyRoom(int idx)
        {
            if (idx < 0 || idx >= _lobbyRooms.Count) return;
            NetLobby.Room r = _lobbyRooms[idx];
            // Fastest zero-config route first: Steam P2P, then the server relay, then ip:port.
            bool steam = r.HasSteam && SteamBridge.Available;
            bool relay = !steam && r.HasRelay;
            string target = steam ? r.SteamId : (relay ? r.Relay : r.Ip);
            NetMenuConfig.RememberRoom(target, r.Port, r);
            SetInputText(_ipField, steam ? r.SteamId : (relay ? r.Relay : r.Ip));
            SetInputText(_portField, r.Port.ToString());
            if (_roomLabel != null)
                SetText(_roomLabel, "已选 " + r.Code + " " + r.Name + "（"
                    + (steam ? "Steam 直连，不用开端口"
                        : relay ? "走服务器中转，最多 8 人" : r.Address) + "）");
            _roomFeedbackUntil = UnityEngine.Time.unscaledTime + 4f;
            ModPackLog.Info("lobby room picked: " + r.Code
                            + (steam ? " steam=" + r.SteamId : " " + r.Address));
        }

        /// <summary>开房成功后由 NetPatches 回填大厅房间号。</summary>
        public static void SetRoomCode(string code)
        {
            if (_roomCodeText == null) return;
            SetText(_roomCodeText, string.IsNullOrEmpty(code)
                ? "" : "大厅房间号 " + code + "（朋友搜这个号或房间名）");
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
            _pendingFrames++;
            if (_pendingFrames < 2) return;   // let the game lay its own menu out once

            object panelT = AsTransform(_pendingPanel);
            if (panelT != null && _setParent != null)
                _setParent.Invoke(_pendingClone, new object[] { panelT, false });
            SetSiblingLast(_pendingClone);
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
            _pendingClone = null;
            _pendingPanel = null;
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

        private static float _roomFeedbackUntil;

        public static void TickRooms(float dt)
        {
            if (_root == null || _roomLabel == null) return;
            // A search result or a picked room must stay readable; the discovery line used
            // to overwrite it within one second.
            if (UnityEngine.Time.unscaledTime < _roomFeedbackUntil) return;
            _roomClock += dt;
            if (_roomClock < 1f) return;
            _roomClock = 0f;
            List<NetDiscovery.Peer> peers = NetDiscovery.Peers();
            if (peers.Count == 0)
            {
                SetText(_roomLabel, "还没找到房间，可以手动填 IP");
                return;
            }
            NetDiscovery.Peer p = peers[0];
            string line = peers.Count == 1
                ? "找到 1 个房间：" + p.Room + "（" + p.Ip + "）"
                : "找到 " + peers.Count + " 个房间，最近：" + p.Room + "（" + p.Ip + "）";
            SetText(_roomLabel, line);
        }

        /// <summary>
        /// Save the chosen role, queue the session, then close the panel. The player still
        /// enters a city through the game's own New Game / Load flow; once the map is live
        /// the queued session opens automatically (no Alt+O / Alt+I needed).
        /// </summary>
        public static string StartMode(string role)
        {
            string busy = NetPatches.SessionRequestRefusal(role);
            if (busy != null) { SetText(_status, busy); NetPatches.PushNotice(busy, 10f); return busy; }
            _draft.HostIp = GetInput(_ipField, _draft.HostIp);
            _draft.RoomName = GetInput(_roomField, _draft.RoomName);
            string portText = GetInput(_portField, _draft.Port.ToString());
            int port;
            if (!int.TryParse(portText, out port)) port = -1;
            _draft.Port = port;
            _draft.Role = role;
            string refusal = NetMenuConfig.Refusal(_draft);
            if (refusal != null) { SetText(_status, refusal); return refusal; }
            string error = WriteConfig(_draft);
            if (error != null) { SetText(_status, error); return error; }
            Type np = ReflectionUtil.FindType("IFZ.ModPack.NetPatches");
            MethodInfo req = np == null ? null
                : np.GetMethod("RequestSession", BindingFlags.Public | BindingFlags.Static);
            if (req != null) req.Invoke(null, new object[] { role });

            if (role == NetMenuConfig.RoleJoin)
            {
                Hide();
                bool manual = NetMenuConfig.SelectedRoomFor(_draft.HostIp, _draft.Port) == null
                    && !NetMenuConfig.IsRelayCode(_draft.HostIp);
                string joining = manual
                    ? "正在连接房主。请在连接后确认房主和存档，再自动加载对方的城市，无需自己选图。"
                    : "正在连接房主，连接成功后自动加载房主的城市，无需自己选图。";
                NetPatches.PushNotice(joining, 20f);
                if (!DecisionPanel.Active)
                    DecisionPanel.ShowMessage(joining,
                        "加入房间", "知道了", null);
                ModPackLog.Info("menu start mode=join -> connect before loading a city");
                return null;
            }
            if (role == NetMenuConfig.RoleOff) { Hide(); return null; }

            string next = "开房已就绪。新游戏会建立独立进度，读档会继续该存档的殖民地；\n进图后房间自动开好，改房名不会重置进度。";

            // Pressing 开始联机 means "start a game", so hand the player to the game's
            // own city picker. The old path closed the panel (WriteConfig -> Reload ->
            // RemoveAll -> Hide) and then wrote the next-step text into the hidden panel,
            // so the button looked dead.
            if (OpenCityPicker())
            {
                ModPackLog.Info("menu start mode=" + role + " -> city picker");
                return null;
            }

            // No live main menu (already in a run) or the method moved: keep the panel
            // open and say what to click rather than failing silently.
            if (_root != null) SetActive(_root, true);
            if (_status != null) SetStatus(next);
            ModPackLog.Info("menu start mode=" + role + " (session queued, waiting for city)");
            return null;
        }

        public static string ApplyAndClose()
        {
            try
            {
                _draft.HostIp = GetInput(_ipField, _draft.HostIp);
                _draft.RoomName = GetInput(_roomField, _draft.RoomName);
                string portText = GetInput(_portField, _draft.Port.ToString());
                int port;
                if (!int.TryParse(portText, out port)) port = -1;
                _draft.Port = port;
                string refusal = NetMenuConfig.Refusal(_draft);
                if (refusal != null) { SetText(_status, refusal); return refusal; }
                string error = WriteConfig(_draft);
                if (error == null) Hide();
                else SetText(_status, error);
                return error;
            }
            catch (Exception e) { return "保存失败：" + e.Message; }
        }

        public static string WriteConfig(NetMenuConfig.Draft d)
        {
            try
            {
                string busy = NetPatches.SessionRequestRefusal(d == null ? "" : d.Role);
                if (busy != null) return busy;
                string path = NetMenuConfig.ConfigPath(EmbeddedResources.GameRoot());
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return "找不到配置文件";
                string json = File.ReadAllText(path);
                JObject root = JObject.Parse(json);
                JObject mp = root["Multiplayer"] as JObject;
                if (mp == null) { mp = new JObject(); root["Multiplayer"] = mp; }
                Dictionary<string, object> mut = NetMenuConfig.Mutations(d);
                foreach (KeyValuePair<string, object> kv in mut)
                    mp[kv.Key] = JToken.FromObject(kv.Value);
                string tmp = path + ".tmp";
                File.WriteAllText(tmp, root.ToString(Formatting.Indented));
                string bak = path + ".bak";
                if (File.Exists(bak)) File.Delete(bak);
                File.Replace(tmp, path, bak);
                Type boot = ReflectionUtil.FindType("IFZ.ModPack.ModPackBootstrap");
                MethodInfo reload = boot == null ? null
                    : boot.GetMethod("Reload", BindingFlags.Public | BindingFlags.Static);
                if (reload != null) reload.Invoke(null, null);
                ModPackLog.Info("net menu config applied: role=" + d.Role
                                + " port=" + d.Port + " enabled=" + (d.Role != NetMenuConfig.RoleOff));
                return null;
            }
            catch (Exception e) { return "写入失败：" + e.Message; }
        }

        private static void Refresh()
        {
            string role = _draft.Role;
            // Selected mode card glows, the other two stay dim. Immediate visual feedback
            // is what the flat list was missing.
            SetCard(_hostCard, role == NetMenuConfig.RoleHost);
            SetCard(_joinCard, role == NetMenuConfig.RoleJoin);
            SetCard(_offCard, role == NetMenuConfig.RoleOff);

            // Show only what this role actually uses. A host staring at an IP box, a
            // password box and a Steam-id box could not tell which one mattered.
            bool join = role == NetMenuConfig.RoleJoin;
            bool host = role == NetMenuConfig.RoleHost;
            SetActive(_ipRow, join);
            SetActive(_roomRow, host);
            SetActive(_roomCodeGo, host);
            SetActive(_searchRow, join);
            SetActive(_lobbyList, join);
            SetActive(_findRow, join);
            SetActive(_portRow, (join || host) && _advanced);

            string status = NetMenuConfig.Summary(_draft);
            SetStatus(status);
        }

        /// <summary>Show a short message on the status line, larger when it is a next step.</summary>
        private static void SetStatus(string text)
        {
            if (_status == null) return;
            SetText(_status, text);
        }

        private static void SetCard(object image, bool selected)
        {
            if (image == null) return;
            SetColor(image, "color",
                selected ? 0.16f : 0.10f,
                selected ? 0.42f : 0.13f,
                selected ? 0.62f : 0.17f,
                selected ? 1f : 0.9f);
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
            object go = NewGo("Label", parent);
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
            SetEnum(txt, "overflowMode", "Ellipsis");
            Set(txt, "raycastTarget", false);
            if (align != null) Align(txt, align);
            Rect(go, x, y, w, h);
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

        /// <summary>Hairline separator between sections.</summary>
        private static void Rule(object parent, float x, float y, float w)
        {
            object go = NewGo("Rule", parent);
            if (_imageType != null)
            {
                object img = Add(go, _imageType);
                SetColor(img, "color", 0.28f, 0.40f, 0.50f, 0.8f);
                Set(img, "raycastTarget", false);
            }
            Rect(go, x, y, w, 1.5f);
        }

        /// <summary>Primary call to action - wide and bright.</summary>
        private static void BigButton(object parent, string label, float x, float y,
                                      float w, float h, Action onClick)
        {
            object go = NewRectGo("BigButton", parent);
            Rect(go, x, y, w, h);
            object btnImg = null;
            if (_imageType != null)
            {
                btnImg = Add(go, _imageType);
                if (!NativeSkin.SkinButtonImage(btnImg))
                { SetColor(btnImg, "color", 0.12f, 0.52f, 0.72f, 1f); Set(btnImg, "raycastTarget", true); }
            }
            Text(go, label, 20, 0, 0, w - 12f, h - 6f, "Center");
            object btn = Add(go, _buttonType);
            if (btn != null) { if (btnImg != null) Set(btn, "targetGraphic", btnImg); BindClick(btn, onClick); }
        }

        /// <summary>Compact secondary button.</summary>
        private static object SmallButton(object parent, string label, float x, float y,
                                        float w, float h, Action onClick)
        {
            object go = NewRectGo("SmallButton", parent);
            Rect(go, x, y, w, h);
            object btnImg = null;
            if (_imageType != null)
            {
                btnImg = Add(go, _imageType);
                if (!NativeSkin.SkinButtonImage(btnImg))
                { SetColor(btnImg, "color", 0.18f, 0.24f, 0.30f, 1f); Set(btnImg, "raycastTarget", true); }
            }
            Text(go, label, 14, 0, 0, w - 8f, h - 4f, "Center");
            object btn = Add(go, _buttonType);
            if (btn != null) { if (btnImg != null) Set(btn, "targetGraphic", btnImg); BindClick(btn, onClick); }
            return go;
        }

        /// <summary>
        /// A selectable mode card. Returns its Image so Refresh() can highlight the chosen
        /// one. Two lines (title + hint) make the choice obvious without a tooltip.
        /// </summary>
        private static object CardButton(object parent, string title, string hint,
                                         float x, float y, float w, float h, Action onClick)
        {
            object go = NewRectGo("Card", parent);
            Rect(go, x, y, w, h);
            object img = null;
            if (_imageType != null)
            {
                img = Add(go, _imageType);
                if (!NativeSkin.SkinButtonImage(img))
                {
                    SetColor(img, "color", 0.10f, 0.13f, 0.17f, 0.9f);
                    Set(img, "raycastTarget", true);
                }
            }
            Text(go, title, 20, 0f, 16f, w - 10f, 30, "Center");
            Text(go, hint, 12, 0f, -20f, w - 10f, 26, "Center");
            object btn = Add(go, _buttonType);
            if (btn != null) { if (img != null) Set(btn, "targetGraphic", img); BindClick(btn, onClick); }
            return img;
        }

        private static void Button(object parent, string label, float x, float y, Action onClick)
        {
            object go = NewRectGo("Button", parent);
            Rect(go, x, y, 160, 44);
            if (_imageType != null)
            {
                object img = Add(go, _imageType);
                if (!NativeSkin.SkinButtonImage(img))
                {
                    SetColor(img, "color", 0.16f, 0.28f, 0.42f, 1f);
                    Set(img, "raycastTarget", true);
                }
            }
            Text(go, label, 15, 0, 0, 156, 42, "Center");
            object btn = Add(go, _buttonType);
            if (btn != null) BindClick(btn, onClick);
        }

        /// <summary>
        /// One labelled field inside a container, so Refresh() can hide it by role.
        /// The row sits at (x,y) with the label above the box; children use row-local
        /// coordinates, which keeps the old panel positions exactly.
        /// </summary>
        private static object InputRow(object parent, string label, string placeholder,
                                       float x, float y, float w, out object input)
        {
            object row = NewRectGo("FieldRow", parent);
            Rect(row, x, y, w, 76f);                       // 76 = 标签 22 + 间隙 7 + 输入框 40 + 上下 7
            Text(row, label, 13, 0f, 30f, w, 22f, "Left");  // 局部 [19,41]
            input = InputBox(row, placeholder, 0f, -8f, w); // 局部 [-28,12]，与标签间距 7
            return row;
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
                    SetColor(img, "color", 0.04f, 0.06f, 0.09f, 1f);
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
                SetEnum(textComp, "overflowMode", "Overflow");
                Set(textComp, "enableWordWrapping", false);
                Set(textComp, "richText", false);
                SetText(textComp, "");
                Set(textComp, "raycastTarget", false);
                Rect(textGo, 0f, 0f, w - 18f, 36f);
                Set(input, "textComponent", textComp);
            }

            object phGo = NewRectGo("Placeholder", area);
            object phComp = Add(phGo, _textType);
            if (phComp != null)
            {
                ApplyFont(phComp, 14);
                SetText(phComp, placeholder);
                Set(phComp, "raycastTarget", false);
                SetColor(phComp, "color", 0.45f, 0.50f, 0.55f, 1f);
                Rect(phGo, 0f, 0f, w - 18f, 36f);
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
                return string.IsNullOrEmpty(v) ? fallback : v;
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

        private static void DontDestroy(object go)
        {
            try
            {
                MethodInfo m = ReflectionUtil.FindType("UnityEngine.Object")
                    .GetMethod("DontDestroyOnLoad", BindingFlags.Public | BindingFlags.Static);
                if (m != null) m.Invoke(null, new object[] { go });
            }
            catch (Exception) { }
        }
    }
}
