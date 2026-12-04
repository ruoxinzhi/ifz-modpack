using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;

namespace IFZ.ModPack
{
    /// <summary>
    /// The multiplayer commands live in the game's own pause menu, not on hotkeys.
    ///
    /// Why: a key is invisible. You have to remember it, it collides with the game's own
    /// bindings, and after a week nobody remembers what Alt+Q did. The pause menu is where
    /// players already look for "do something to the session" - save, settings, quit - so
    /// one "联机" button there replaces nine keys.
    ///
    /// Implementation mirrors MenuInject: clone the game's own MenuButton out of
    /// EscMenuCanvas, rename it, and bind through MenuButton.Button.onClick. Everything is
    /// reflection; if any type is missing the vanilla pause menu is untouched.
    /// </summary>
    public static class NetMenus
    {
        private const string HarmonyId = "ifz.modpack.pausemenu";
        private static readonly Harmony Harmony = new Harmony(HarmonyId);

        // ---- what the buttons do (filled in by NetPatches) ----
        public static Func<bool> SessionActive;
        public static Func<bool> ConnectionPending;
        /// <summary>True on the machine that hosts. Drives the base guidance text.</summary>
        public static Func<bool> Hosting;
        /// <summary>This machine's seat id. "Do I have a base" is a question about me, not about the role.</summary>
        public static Func<string> MySeat;
        public static Func<string> StatusLine;
        public static Action ShowDiag;
        public static Action RunSelfTest;
        public static Func<string> SituationText;
        /// <summary>Esc 菜单里的「Mod 操作」入口，交给官方弹窗呈现动作按钮。</summary>
        public static Action ShowModActions;
        public static Action TideUp;
        public static Action TideDown;
        /// <summary>Flip the relation with the selected war target (default peace).</summary>
        public static Action CycleTruce;
        public static Action<string> OfferAlliance;
        public static Action<string> AcceptAlliance;
        public static Action LeaveAlliance;
        /// <summary>Trade and war targets are chosen separately.</summary>
        public static Action<string> SelectTradeTarget;
        public static Action<string> SelectWarTarget;
        public static Func<string> TradeTarget;
        public static Func<string> WarTarget;
        /// <summary>Order my nearest squad at the nearest enemy squad.</summary>
        public static Action AttackNearest;
        /// <summary>Order my nearest squad to stand next to the nearest enemy base.</summary>
        public static Action RaidNearest;
        /// <summary>One line naming each other seat and its relation.</summary>
        public static Func<string> PvpLine;
        /// <summary>Send the drafted consignment to the selected trade target.</summary>
        public static Action SendConvoy;
        /// <summary>Turn my most recent outbound convoy around.</summary>
        public static Action RecallConvoy;
        public static Action CycleGive, CycleAmount, CycleWant, CycleEscort, CycleTradeTarget;
        // One-way cycling meant that overshooting the value you wanted cost a full lap.
        // Each selector has a back arrow now.
        public static Action CycleGiveBack, CycleAmountBack, CycleWantBack;
        public static Action CycleEscortBack, CycleTradeTargetBack;
        public static Func<string> TradeDraftLine;
        public static Func<string> TradeStatus;
        public static Func<string> NetWarSiegeLine;
        public static Func<string> EndingLine;
        public static Func<string> MilestoneLine;
        public static Action ShowEnding;
        /// <summary>Put ten units into the room's shared order.</summary>
        public static Action ContributeObjective;
        public static Func<string> ObjectiveLine;
        public static Func<string> ScoreLine;
        /// <summary>This room's join code (Steam id or ip:port), for copy/paste invites.</summary>
        public static Func<string> RoomCode;
        public static Action CopyRoomCode;
        /// <summary>Host moderation, addressed by seat id.</summary>
        public static Action<string> Kick;
        public static Action<string> Ban;
        public static Action RestoreLegacyColony;
        /// <summary>Host-only: lift one ban and persist the list.</summary>
        public static Action<string> Unban;
        public static Action GiftFood;
        public static Action GiftAmmo;
        public static Action ClaimBase;
        public static Action Leave;
        public static Func<IReadOnlyList<string>> ChatHistory;
        public static Action<string> SendChat;

        private static Type _menuType, _menuButtonType, _goType, _transformType, _rectType;
        private static Type _canvasType, _imageType, _textType, _buttonType, _inputType;
        private static FieldInfo _template, _menuPanel, _buttonText;
        private static FieldInfo _exitButton;   // the last row of the pause-menu column
        private static MethodInfo _addComponent, _setParent, _instantiate;
        private static PropertyInfo _goTransform, _buttonProp, _anchorMin, _anchorMax,
                                    _pivot, _sizeDelta, _anchoredPos;

        private static bool _bound;
        private static bool _hasButton;
        private static float _injectClock;
        private static object _root, _statusLabel, _draftLabel, _situationLabel, _chatInput, _chatHistoryLabel;
        private static object _tradeStatusLabel, _warStatusLabel, _siegeStatusLabel, _eventsLabel, _objectiveLabel;
        private static bool _chatRefreshWarned;
        private static bool _situationRefreshWarned;
        private static string _chatDraft = "";
        private static string _chatSubmitted = "", _chatPendingLine, _chatSendStatus = "";
        private static float _chatSubmittedAt;
        private static object _chatSendLabel;
        private static int _chatPage, _chatPageCount = 1;
        private static object _chatPageLabel, _chatOlderButton, _chatNewerButton;
        private static string _lastSituationText;
        private static float _openClock;
        private static bool _builtForLive;
        private static bool _builtForConnecting;
        private static object _pendingClone, _pendingPanel;
        // The clone outlives placement; keeping it separately is what stops the 3s
        // re-inject loop that ticked 'pause menu button added' forever in the live log.
        private static object _placedClone;
        private static object _pendingAnchor;
        private static int _pendingFrames;
        // 入口交给原生按钮了，本模块不克隆。原生那边丢了接管就自己退回来。
        private static bool _delegated;

        public static bool Installed { get { return _hasButton; } }

        // ------------------------------------------------------------- injection

        public static int Apply()
        {
            RemoveAll();
            if (!Bind())
            {
                ModPackLog.Warn("pause menu skipped: EscMenuCanvas/MenuButton missing");
                return 0;
            }
            try
            {
                // Awake runs once per scene; the postfix adds the button right after the
                // game wires its own. InjectExisting covers the menu that already exists.
                Type t = _menuType;
                MethodInfo awake = t.GetMethod("Awake", BindingFlags.Public | BindingFlags.Instance);
                if (awake != null)
                {
                    Harmony.Patch(awake, null,
                        new HarmonyMethod(typeof(NetMenus)
                            .GetMethod("AwakePostfix", BindingFlags.Public | BindingFlags.Static)));
                }
                MethodInfo show = t.GetMethod("ShowPanel", BindingFlags.Public | BindingFlags.Instance);
                if (show != null)
                    Harmony.Patch(show, null, new HarmonyMethod(typeof(NetMenus)
                        .GetMethod("AwakePostfix", BindingFlags.Public | BindingFlags.Static)));
                InjectExisting();
                ModPackLog.Info("pause menu hook armed（联机入口在 Esc 菜单里）");
                return 1;
            }
            catch (Exception e)
            {
                ModPackLog.Warn("pause menu patch failed: " + e.Message);
                return 0;
            }
        }

        public static void RemoveAll()
        {
            try { Harmony.UnpatchAll(HarmonyId); }
            catch (Exception) { }
            if (_root != null) Destroy(_root);
            if (_placedClone != null) Destroy(GoOf(_placedClone));
            if (_pendingClone != null && !ReferenceEquals(_pendingClone, _placedClone))
                Destroy(GoOf(_pendingClone));
            _hasButton = false;
            _placedClone = null;
            _pendingClone = null;
            _pendingPanel = null;
            _pendingAnchor = null;
            _pendingFrames = 0;
            _root = _panel = null;
            _statusLabel = _draftLabel = _roomCodeLabel = _situationLabel = null;
            _chatInput = _chatHistoryLabel = _chatSendLabel = null;
            _tradeStatusLabel = _warStatusLabel = _siegeStatusLabel = _eventsLabel = _objectiveLabel = null;
            _chatRefreshWarned = false;
            _lastSituationText = null;
            NetView.SetBoardOpen(false);
            _flashes.Clear();
            _injectClock = _openClock = _refreshClock = 0f;
            _scalerTried = _raycasterTried = false;
            Array.Clear(ListPages, 0, ListPages.Length);
            _tabSig = "";
            _builtForLive = false;
            _delegated = false;
        }

        private static bool Bind()
        {
            try
            {
                _menuType = ReflectionUtil.FindType("UI.EscMenuCanvas");
                _menuButtonType = ReflectionUtil.FindType("UI.EscMenu.MenuButton");
                _goType = ReflectionUtil.FindType("UnityEngine.GameObject");
                _transformType = ReflectionUtil.FindType("UnityEngine.Transform");
                if (_menuType == null || _menuButtonType == null || _goType == null) return false;

                _template = _menuType.GetField("settingsBtn",
                    BindingFlags.NonPublic | BindingFlags.Instance);
                _menuPanel = _menuType.GetField("menuPanel",
                    BindingFlags.NonPublic | BindingFlags.Instance);
                _buttonText = _menuButtonType.GetField("buttonText",
                    BindingFlags.NonPublic | BindingFlags.Instance);
                // Last row of the column. Scanning for the lowest MenuButton picks the
                // 发送反馈 button at the screen bottom instead.
                _exitButton = _menuType.GetField("exitBtn",
                    BindingFlags.NonPublic | BindingFlags.Instance);
                if (_template == null || _menuPanel == null || _buttonText == null) return false;

                _canvasType = ReflectionUtil.FindType("UnityEngine.Canvas");
                _imageType = ReflectionUtil.FindType("UnityEngine.UI.Image");
                _textType = ReflectionUtil.FindType("TMPro.TextMeshProUGUI");
                _inputType = ReflectionUtil.FindType("TMPro.TMP_InputField");
                _buttonType = ReflectionUtil.FindType("UnityEngine.UI.Button");
                _rectType = ReflectionUtil.FindType("UnityEngine.RectTransform");
                _addComponent = _goType.GetMethod("AddComponent", new Type[] { typeof(Type) });
                _goTransform = _goType.GetProperty("transform",
                    BindingFlags.Public | BindingFlags.Instance);
                _setParent = _transformType == null ? null : _transformType.GetMethod("SetParent",
                    new[] { _transformType, typeof(bool) });
                _instantiate = null;
                foreach (MethodInfo m in typeof(UnityEngine.Object).GetMethods(
                             BindingFlags.Public | BindingFlags.Static))
                    if (m.Name == "Instantiate" && m.IsGenericMethodDefinition
                        && m.GetGenericArguments().Length == 1 && m.GetParameters().Length == 1)
                    { _instantiate = m; break; }
                Type btnT = _buttonType;
                if (btnT != null)
                    _buttonProp = _menuButtonType.GetProperty("Button",
                        BindingFlags.Public | BindingFlags.Instance);
                if (_rectType != null)
                {
                    _anchorMin = _rectType.GetProperty("anchorMin");
                    _anchorMax = _rectType.GetProperty("anchorMax");
                    _pivot = _rectType.GetProperty("pivot");
                    _sizeDelta = _rectType.GetProperty("sizeDelta");
                    _anchoredPos = _rectType.GetProperty("anchoredPosition");
                }
                _bound = _addComponent != null && _goTransform != null;
                return _bound;
            }
            catch (Exception e)
            {
                ModPackLog.Warn("pause menu bind: " + e.Message);
                return false;
            }
        }

        public static void AwakePostfix(object __instance)
        {
            // Capture before the _hasButton guard: a new scene rebuilds the native menu,
            // so every Awake is a chance to refresh material destroyed by the old scene.
            try { NativeSkin.Ensure(__instance); }
            catch (Exception) { }
            try { NativeMount.Remember(__instance); }
            catch (Exception) { }
            try { AddButton(__instance); }
            catch (Exception e)
            {
                ModPackLog.Warn("pause button add failed: " + ModPackLog.Detail(e));
            }
        }

        /// <summary>For a menu that was already alive when the mod loaded.</summary>
        public static void InjectExisting()
        {
            if (_hasButton) return;
            try
            {
                object menu = FindLiveMenu();
                if (menu != null) AddButton(menu);
            }
            catch (Exception) { }
        }

        /// <summary>Called from the mod's tick so a late scene still gets the button.</summary>
        public static void Tick(float dt)
        {
            TickPlace();
            TickFlashes();
            // 原生入口和我方克隆打开的是同一个面板。原生那个位置由 prefab 决定、一定
            // 正确，所以只要它还活着就不留克隆——否则同一个菜单里会并排两行「联机」，
            // 而玩家数出两行的时候，通常是因为其中一行位置错了。
            //
            // 这里每帧收敛而不是只在注入时判断：NetPatches.Apply() 比 MenuInject.Apply()
            // 先跑，启动那一刻原生还没接管，只看一次的话永远走不到这个分支。
            if (MenuInject.EntryTaken)
            {
                if (_hasButton) DropClone();
                if (!_delegated) ModPackLog.Info("pause menu entry delegated to the native button");
                _delegated = true;
                TickInput();
                TickRefresh(dt);
                return;
            }
            _delegated = false;
            // A scene change destroys the cloned button together with the old pause menu,
            // but this flag used to survive: the new menu then got no button and the flag
            // blocked every re-inject. Detect the dead clone and re-arm.
            //
            // TickPlace used to clear _pendingClone once it had placed the button, so this
            // check looked at null and re-injected every three seconds forever.
            object live = _placedClone != null ? _placedClone : _pendingClone;
            if (_hasButton && !NativeMount.Alive(live))
            {
                _hasButton = false;
                _pendingClone = null;
                _placedClone = null;
                _pendingPanel = null;
                _pendingFrames = 0;
                _injectClock = 0f;
            }
            if (_hasButton)
            {
                TickInput();
                TickRefresh(dt);
                return;
            }
            _injectClock += dt;
            if (_injectClock < 3f) return;
            _injectClock = 0f;
            InjectExisting();
        }

        /// <summary>
        /// 拆掉我方克隆的按钮，把入口让给原生那一份。
        ///
        /// 和「场景销毁导致所有权丢失」不是一回事：这里是我们主动放弃，所以两处引用
        /// 都要看——已落地的和还在等排版的。
        /// </summary>
        private static void DropClone()
        {
            object live = _placedClone != null ? _placedClone : _pendingClone;
            try { if (live != null) Destroy(GoOf(live)); }
            catch (Exception) { }
            _hasButton = false;
            _placedClone = null;
            _pendingClone = null;
            _pendingPanel = null;
            _pendingAnchor = null;
            _pendingFrames = 0;
            _injectClock = 0f;
        }

        /// <summary>
        /// Place the clone once the pause menu has a real rect. Awake runs before layout,
        /// so a coordinate computed there lands at the canvas origin.
        /// </summary>
        private static void TickPlace()
        {
            if (_pendingClone == null) return;
            _pendingFrames++;
            if (_pendingFrames < 2) return;

            object panelT = AsTransform(_pendingPanel);
            if (panelT != null && _setParent != null)
                _setParent.Invoke(_pendingClone, new object[] { panelT, false });
            MethodInfo last = _pendingClone.GetType().GetMethod("SetAsLastSibling");
            if (last != null) last.Invoke(_pendingClone, null);
            if (panelT != null && !HasLayoutGroup(panelT) && _pendingAnchor != null)
                PlaceUnderList(_pendingClone, _pendingAnchor);
            object go = getMember(_pendingClone, "gameObject");
            if (go != null) SetActive(go, true);
            try
            {
                Type rb = ReflectionUtil.FindType("UnityEngine.UI.LayoutRebuilder");
                if (rb != null)
                {
                    MethodInfo force = rb.GetMethod("ForceRebuildLayoutImmediate",
                        BindingFlags.Public | BindingFlags.Static);
                    if (force != null && panelT != null)
                        force.Invoke(null, new object[] { panelT });
                }
            }
            catch (Exception e)
            {
                ModPackLog.Warn("pause inject: layout rebuild: " + ModPackLog.Detail(e));
            }
            ModPackLog.Info("pause inject: handed to native layout");
            LogPlacement(_pendingClone, panelT);
            _placedClone = _pendingClone;
            _pendingClone = null;
            _pendingPanel = null;
            _pendingAnchor = null;
        }

        /// <summary>
        /// 按钮落位后量一次几何，并确认它真的在面板里。
        ///
        /// 这个入口只有两种坏法：没挂上（有失败日志），或者挂上了但落在可视区之外。
        /// 后者以前完全没有日志——玩家看到「暂停菜单里没有联机」，我们这边却是一片
        /// 成功，只能靠猜。落位之后自己量一下，把这种失效变成可诊断的。
        /// </summary>
        private static void LogPlacement(object cloneT, object panelT)
        {
            try
            {
                if (cloneT == null || panelT == null) return;
                object rect = getMember(panelT, "rect");
                float w = Comp(rect, "width"), h = Comp(rect, "height");
                object ap = getMember(cloneT, "anchoredPosition");
                float x = Comp(ap, "x"), y = Comp(ap, "y");
                string spot = "x=" + x.ToString("0") + " y=" + y.ToString("0")
                            + " panel=" + w.ToString("0") + "x" + h.ToString("0");
                // 锚点是面板自身的 pivot，正常落点是 ±半高。整块面板之外才算跑丢，
                // 压在边缘上属于原版排版自己的事，不报。
                if (w > 20f && h > 10f && (Math.Abs(x) > w || Math.Abs(y) > h))
                    ModPackLog.Warn("pause inject: button lands outside the panel | " + spot);
                else
                    ModPackLog.Info("pause inject: placement " + spot);
            }
            catch (Exception e)
            {
                ModPackLog.Warn("pause inject: placement check: " + e.Message);
            }
        }

        private static object FindLiveMenu()
        {
            Type t = _menuType;
            if (t == null) return null;
            try
            {
                MethodInfo find = typeof(UnityEngine.Object).GetMethod("FindObjectOfType",
                    BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(Type) }, null);
                if (find != null) return find.Invoke(null, new object[] { t });
            }
            catch (Exception) { }
            return null;
        }

        private static void AddButton(object menu)
        {
            if (menu == null || _hasButton) return;
            // 原生「发送反馈」按钮已经被接管成入口，位置由 prefab 决定、点击由同一套
            // 回调分发。再克隆一个同功能的按钮只会在同一个列表里多出一行同名的项，
            // 而克隆体的位置是我们自己算的——「挂上了却看不见」就是这么来的。
            if (MenuInject.EntryTaken)
            {
                _delegated = true;
                ModPackLog.Info("pause menu entry delegated to the native button");
                return;
            }
            string step = "template";
            try
            {
                object template = _template.GetValue(menu);
                object panel = _menuPanel.GetValue(menu);
                if (template == null) { ModPackLog.Warn("pause inject: settingsBtn is null"); return; }
                if (panel == null) { ModPackLog.Warn("pause inject: menuPanel is null"); return; }
                BorrowFont(_buttonText.GetValue(template));
                // Capture the whole native look (font, button/panel sprites, tints) while
                // the live menu is here. Our own panels then borrow these instead of
                // drawing flat rectangles that never match the game.
                NativeSkin.Capture(menu);
                // settingsBtn is a MenuButton component; Instantiate needs its GameObject.
                step = "gameObject";
                object templateGo = GoOf(template);
                if (templateGo == null) { ModPackLog.Warn("pause inject: no gameObject"); return; }
                object panelT = AsTransform(panel);
                if (panelT == null) { ModPackLog.Warn("pause inject: no panel transform"); return; }

                step = "instantiate";
                object clone = Clone(templateGo);
                if (clone == null) { ModPackLog.Warn("pause inject: Instantiate returned null"); return; }
                object cloneT = GetTransform(clone);
                if (cloneT == null) { ModPackLog.Warn("pause inject: clone has no transform"); return; }
                step = "parent";
                // menuPanel is the whole left column (full screen height); settingsBtn's
                // parent is the actual button list, which is what we want to sit under.
                object templateT = AsTransform(templateGo);
                object listT = ButtonParent(templateT, panelT);
                // Leave the clone in the game's own list: the native layout component
                // places the seven buttons, so manual coordinates can never match.
                object hostT = listT;
                if (_setParent != null) _setParent.Invoke(cloneT, new object[] { hostT, false });
                SetName(clone, "IFZ.ModPack.CoopButton");

                step = "component";
                object menuBtn = FindComponent(cloneT, _menuButtonType);
                if (menuBtn == null) { Destroy(clone); ModPackLog.Warn("pause inject: clone has no MenuButton"); return; }
                object label = _buttonText.GetValue(menuBtn);
                step = "text";
                SetText(label, "联机");

                step = "click";
                object unityBtn = _buttonProp == null ? null : _buttonProp.GetValue(menuBtn, null);
                if (!BindNativeMenuClick(menuBtn)
                    && !BindClick(unityBtn, delegate { Open(); }))
                {
                    ModPackLog.Warn("pause button click binding unavailable");
                    Destroy(clone);
                    return;
                }
                // Same rule as the main menu: a layout group inside the list overrides any
                // position we set on a child, so sit outside the list and use world space.
                // Deferred, because Awake runs before the menu has a real rect.
                step = "layout";
                _pendingClone = cloneT;
                _pendingPanel = hostT;
                _pendingAnchor = AsTransform(GoOf(_exitButton == null
                    ? template : (_exitButton.GetValue(menu) ?? template)));
                _pendingFrames = 0;
                _hasButton = true;
                ModPackLog.Info("pause menu button added: 联机");
            }
            catch (Exception e)
            {
                ModPackLog.Warn("pause button add failed at [" + step + "]: "
                                + ModPackLog.Detail(e));
                try
                {
                    object anyTemplate = _template.GetValue(menu);
                    object anyListT = null;
                    if (anyTemplate != null)
                        anyListT = GetParent(AsTransform(GoOf(anyTemplate)));
                    if (anyListT == null) anyListT = AsTransform(_menuPanel.GetValue(menu));
                    if (anyListT != null && AddFallback(anyListT)) _hasButton = true;
                }
                catch (Exception) { }
            }
        }

        private static object ButtonParent(object templateTransform, object fallback)
        {
            return GetParent(templateTransform) ?? fallback;
        }

        private static bool BindNativeMenuClick(object menuButton)
        {
            if (menuButton == null) return false;
            try
            {
                MethodInfo add = menuButton.GetType().GetMethod("AddClickListener");
                if (add == null || add.GetParameters().Length != 1) return false;
                MethodInfo handler = typeof(NetMenus).GetMethod("OnNativeCoopClick",
                    BindingFlags.Public | BindingFlags.Static);
                Delegate action = Delegate.CreateDelegate(add.GetParameters()[0].ParameterType, handler);
                add.Invoke(menuButton, new object[] { action });
                return true;
            }
            catch (Exception e)
            {
                ModPackLog.Warn("pause native click binding failed: " + ModPackLog.Detail(e));
                return false;
            }
        }

        public static void OnNativeCoopClick(object unused) { Open(); }

        /// <summary>Plain button for when the game's own MenuButton cannot be cloned.</summary>
        private static bool AddFallback(object panelT)
        {
            try
            {
                if (panelT == null || _setParent == null || _buttonType == null) return false;
                object go = NewGo("IFZ.ModPack.CoopButton", null);
                object t = GetTransform(go);
                if (t == null) return false;
                _setParent.Invoke(t, new object[] { GetParent(panelT) ?? panelT, false });
                if (_imageType != null)
                {
                    object img = Add(go, _imageType);
                    SetColor(img, "color", 0.12f, 0.12f, 0.12f, 0.85f);
                    Set(img, "raycastTarget", true);
                }
                Text(go, "联机", 18, 0, 0, 300, 44);
                object btn = Add(go, _buttonType);
                if (btn == null || !BindClick(btn, delegate { Open(); })) return false;
                _pendingClone = t;
                _pendingPanel = panelT;
                _pendingFrames = 0;
                MethodInfo last = t.GetType().GetMethod("SetAsLastSibling");
                if (last != null) last.Invoke(t, null);
                ModPackLog.Info("pause menu button added: 联机 (fallback)");
                return true;
            }
            catch (Exception e)
            {
                ModPackLog.Warn("pause fallback failed: " + ModPackLog.Detail(e));
                return false;
            }
        }

        /// <summary>
        /// Put the clone directly under the button list, in world space. rect is relative to
        /// the list's own pivot, so xMin/yMin are the real edges regardless of anchoring.
        /// </summary>
        private static bool PlaceUnderList(object cloneT, object panelT)
        {
            try
            {
                if (cloneT == null || panelT == null) return false;
                if (_sizeDelta == null) return false;

                // panelT is exitBtn's GameObject (preferred) or the column itself. Its own
                // rect gives the real bottom-left corner, whatever the anchoring is.
                object anchorT = AsTransform(panelT);
                if (anchorT == null) return false;
                object rect = getMember(anchorT, "rect");
                float w = Comp(rect, "width");
                float h = Comp(rect, "height");
                if (w < 20f || h < 10f) return false;
                // The overlay canvas reports nonsense world coordinates (-150,-51 for a
                // visible ExitBtn). Use anchoredPosition: local to the shared parent.
                object ap = getMember(anchorT, "anchoredPosition");
                if (ap == null) return false;
                float ax = Comp(ap, "x");
                float ay = Comp(ap, "y");
                float ny = ay - h - h * 0.2f;
                _anchoredPos.SetValue(cloneT, Vec2(ax, ny), null);
                _sizeDelta.SetValue(cloneT, Vec2(w, h), null);
                object go = getMember(cloneT, "gameObject");
                if (go != null) SetActive(go, true);
                MethodInfo last = cloneT.GetType().GetMethod("SetAsLastSibling");
                if (last != null) last.Invoke(cloneT, null);
                ModPackLog.Info("pause inject: anchored under "
                                + (getMember(anchorT, "name") as string ?? "?")
                                + " at local (" + ax.ToString("0") + ","
                                + ny.ToString("0") + ")");
                return true;
            }
            catch (Exception e)
            {
                ModPackLog.Warn("pause inject: place failed: " + ModPackLog.Detail(e));
                return true;
            }
        }

        /// <summary>The bottom-most native MenuButton, ignoring our own clone.</summary>
        private static object LowestButton(object columnT)
        {
            try
            {
                object countObj = getMember(columnT, "childCount");
                int count = countObj == null ? 0 : Convert.ToInt32(countObj);
                object best = null;
                float bestY = float.MaxValue;
                for (int i = 0; i < count; i++)
                {
                    object child = Call(columnT, "GetChild", i);
                    if (child == null) continue;
                    if (FindComponent(child, _menuButtonType) == null) continue;
                    string nm = getMember(child, "name") as string;
                    if (nm != null && nm.StartsWith("IFZ.ModPack.")) continue;
                    float y = Comp(getMember(child, "position"), "y");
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
                ModPackLog.Warn("pause inject: setPosition failed: " + ModPackLog.Detail(e));
            }
        }

        private static void MoveUnder(object cloneT, object template)
        {
            try
            {
                SetSiblingLast(cloneT);
                object parent = GetParent(cloneT);
                if (parent != null && HasLayoutGroup(parent)) return;
                object templateT = GetTransform(template);
                if (templateT == null) return;
                float h = HeightOf(templateT);
                object pos = _anchoredPos == null ? null : _anchoredPos.GetValue(templateT, null);
                if (pos == null || _anchoredPos == null) return;
                _anchoredPos.SetValue(cloneT, Vec2(Comp(pos, "x"), Comp(pos, "y") - h - 8f), null);
            }
            catch (Exception) { }
        }

        private static float HeightOf(object rectT)
        {
            try
            {
                if (_sizeDelta == null) return 52f;
                object v = _sizeDelta.GetValue(rectT, null);
                if (v == null) return 52f;
                float y = Comp(v, "y");
                return y > 1f ? y : 52f;
            }
            catch (Exception) { return 52f; }
        }

        private static bool HasLayoutGroup(object parent)
        {
            try
            {
                Type t = ReflectionUtil.FindType("UnityEngine.UI.LayoutGroup");
                if (t == null) return false;
                MethodInfo get = parent.GetType().GetMethod("GetComponent",
                    new[] { typeof(Type) });
                return get != null && get.Invoke(parent, new object[] { t }) != null;
            }
            catch (Exception) { return false; }
        }

        // ---------------------------------------------------------------- panel

        public static bool PanelOpen
        {
            get { return _root != null && IsActive(_root); }
        }

        private static bool IsSessionLive()
        {
            // A host with no guest is still a room: the beacon and the lobby lease are
            // live and the player needs the room code and the close button. Only the
            // connection object is null until somebody joins.
            try
            {
                if (SessionActive != null && SessionActive()) return true;
                return Hosting != null && Hosting();
            }
            catch (Exception) { return false; }
        }

        public static void Open()
        {
            bool live = IsSessionLive();
            bool connecting = ConnectionPending != null && ConnectionPending();
            if (!live || connecting)
            {
                _tab = 0;
                NetView.SetBoardOpen(false);
            }
            // A scene change destroys the root while its C# reference stays non-null.
            // Without this check Open() would "reuse" a dead object and show nothing.
            if (_root != null && !NativeMount.Alive(_root)) _root = null;
            if (_root != null)
            {
                // The panel's contents depend on whether a session is running; a panel
                // built for one state must not be reused for the other.
                if (_builtForLive == live && _builtForConnecting == connecting && (!live || _tabSig == TabSignature()))
                {
                    SetActive(_root, true);
                    _openClock = 0f;
                    NetView.SetBoardOpen(_tab == SituationTab);
                    Refresh();
                    return;
                }
                RememberChatDraft();
                Destroy(_root);
                _root = null;
                _statusLabel = null;
                _chatHistoryLabel = _chatInput = null;
            }
            if (!_bound || _canvasType == null || _textType == null) return;
            _draftLabel = _roomCodeLabel = _situationLabel = _chatHistoryLabel = _chatInput = null;
            _tradeStatusLabel = _warStatusLabel = _siegeStatusLabel = _eventsLabel = _objectiveLabel = null;
            _lastSituationText = null;
            _scalerTried = _raycasterTried = false;
            _flashes.Clear();
            _builtForLive = live;
            _builtForConnecting = connecting;
            try
            {
                _root = NewGo("IFZ.ModPack.CoopPanel", null);
                // Prefer growing the game's own UI tree: parent under the live menu's
                // panelsParent, so native canvas order/scaler/raycaster apply. Only fall
                // back to a private overlay canvas when no native menu is available.
                bool native = NativeMount.Mount(GetTransform(_root), _setParent);
                if (!native)
                {
                    object canvas = Add(_root, _canvasType);
                    SetEnum(canvas, "renderMode", "ScreenSpaceOverlay");
                    Set(canvas, "sortingOrder", 2500);
                    EnsureScaler();
                    EnsureRaycaster();
                }

                RectStretch(_root);
                object dim = NewGo("Dim", _root);
                if (_imageType != null)
                {
                    object shade = Add(dim, _imageType);
                    SetColor(shade, "color", 0.01f, 0.02f, 0.03f, 0.70f);
                    Set(shade, "raycastTarget", true);
                }
                RectStretch(dim);
                object panel = NewGo("Panel", _root);
                Rect(panel, 0f, 0f, 620f, 780f);
                if (_imageType != null)
                {
                    object img = Add(panel, _imageType);
                    if (!NativeSkin.SkinPanelImage(img))
                    {
                        SetColor(img, "color", 0.04f, 0.06f, 0.09f, 0.97f);
                        Set(img, "raycastTarget", true);
                    }
                }

                Text(panel, "联  机", 30, 0, 344, 560, 44, "Center");
                _statusLabel = Text(panel, "", 14, 0, 286, 560, 58, "Center");  // 三行：状态 + PvP + 基地提示

                if (connecting)
                {
                    BuildConnecting(panel);
                    Refresh(); _tabSig = TabSignature(); _openClock = 0f;
                    return;
                }
                // Single player sees a short explanation, not eight dead buttons.
                if (!live)
                {
                    Text(panel, "现在没有联机。\n\n"
                               + "开房：回主菜单的「联机模式」选择开房，再正常开局或读档。\n"
                               + "加入：在「联机模式」选择朋友的房间，连接后自动加载房主城市，无需自己选图。",
                         15, 0, 52, 520, 200, "Left");   // 多行说明垂直居中，顶部对齐会整体偏上
                    // "返回" and not a second "关闭": the live panel has its own close
                    // button further down, and two identically named buttons also made
                    // the offline layout oracle report a phantom overlap.
                    Button(panel, "返回", 0, -240, 180, 48, delegate { Close(); });
                    Refresh();
                    _tabSig = TabSignature();
                    _openClock = 0f;
                    return;
                }

                // Five tabs instead of one long column: a room with eight players has
                // more to say than fits on one screen, and the old dump made the player
                // read everything to find the one button they wanted.
                BuildTabs(panel);
                BuildFooter(panel);
                BuildBody(panel);
                Refresh();
                _tabSig = TabSignature();
                _openClock = 0f;
            }
            catch (Exception e) { ModPackLog.Warn("coop panel build failed: " + e.Message); }
        }

        private static int _tab;
        private static void BuildConnecting(object panel)
        {
            Text(panel, "世界同步完成后才能操作自己的基地、居民和资源。\n\n掉线后原联机世界会暂停；若重连未成功，请回主菜单重新加入。",
                15, 0, 52, 520, 200, "Left");
            Button(panel, "取消加入", -130, -240, 220, 48, delegate { Run(Leave); Close(); });
            Button(panel, "返回", 130, -240, 180, 48, delegate { Close(); });
        }
        private const int ListPageSize = 6;
        private static readonly int[] ListPages = new int[5];
        private static string _tabSig = "";
        private static object _panel;

        private const int SituationTab = 5;
        private static readonly string[] TabNames = { "房间", "玩家", "贸易", "管理", "关系", "态势", "聊天" };

        /// <summary>
        /// 只挂当前真有内容的页签。管理页对客人是一屏「只有房主能…」的拒绝，
        /// 关系页在两个人时没有第三方可谈——挂着它们只会让玩家先学一遍用不上的概念。
        /// 返回的是页 id，不是下标，这样隐藏页签不会让 _tab 指错页面。
        /// </summary>
        private static int[] VisibleTabs(out string[] labels)
        {
            List<int> ids = new List<int>();
            List<string> names = new List<string>();
            // 房间 / 玩家 / 贸易：所有人都有内容可看
            for (int i = 0; i < 3; i++) { ids.Add(i); names.Add(TabNames[i]); }
            bool hosting = Hosting != null && Hosting();
            if (hosting) { ids.Add(3); names.Add(TabNames[3]); }
            // 三方以上才谈得上「关系」：自己 + 两个其他座位
            if (NetPeerRegistry.ActiveCount >= 2) { ids.Add(4); names.Add(TabNames[4]); }
            if (!hosting) { ids.Add(SituationTab); names.Add(TabNames[SituationTab]); }
            if (NetPeerRegistry.ActiveCount >= 2) { ids.Add(6); names.Add(TabNames[6]); }
            labels = names.ToArray();
            return ids.ToArray();
        }

        private static void BuildTabs(object panel)
        {
            _panel = panel;
            string[] labels;
            int[] ids = VisibleTabs(out labels);
            bool current = false;
            for (int i = 0; i < ids.Length; i++) if (ids[i] == _tab) current = true;
            if (!current) _tab = 0;      // 页签被收走时回到房间页，别停在一个不存在的页
            NetView.SetBoardOpen(_tab == SituationTab);
            _tabSig = TabSignature();
            float step = 560f / Math.Max(1, ids.Length);
            for (int i = 0; i < ids.Length; i++)
            {
                int page = ids[i];
                float x = -280f + step * 0.5f + i * step;
                object btn = SmallButton(panel, (_tab == page ? "▸ " : "") + labels[i],
                                         x, 236f, step - 8f, 34f,
                                         delegate { SwitchTab(page); });
                if (btn == null) continue;
            }
        }

        private static void BuildFooter(object panel)
        {
            // 「Mod 操作」用官方 DecisionPopup 的按钮承载诱饵/地雷/维修；
            // 自建 HUD 撤掉后，这是这三个动作唯一的可达入口。
            Button(panel, "Mod 操作", -190, -350, 180, 48, delegate
            {
                Close();   // 官方弹窗是模态的，先收起自建面板，免得两层叠在一起
                try { if (ShowModActions != null) ShowModActions(); }
                catch (Exception e) { ModPackLog.Warn("mod actions entry failed: " + e.Message); }
            });
            Button(panel, "关闭", 0, -350, 180, 48, delegate { Close(); });
        }

        /// <summary>Switch tabs by rebuilding the frame; the panel is cheap and this keeps
        /// one code path for layout instead of a hide/show matrix.</summary>
        private static void SwitchTab(int index)
        {
            RememberChatDraft();
            _tab = index;
            NetView.SetBoardOpen(index == SituationTab);
            _lastSituationText = null;
            _chatHistoryLabel = _chatInput = null;
            if (_root != null) Destroy(_root);
            _root = null;
            _statusLabel = null;
            Open();
        }

        private static void BuildBody(object panel)
        {
            _chatHistoryLabel = _chatInput = null;
            _chatSendLabel = null;
            _chatPageLabel = _chatOlderButton = _chatNewerButton = null;
            switch (_tab)
            {
                case 1: BuildPlayers(panel); break;
                case 2: BuildTrade(panel); break;
                case 3: BuildAdmin(panel); break;
                case 4: BuildRelations(panel); break;
                case SituationTab: BuildSituation(panel); break;
                case 6: BuildChat(panel); break;
                default: BuildRoom(panel); break;
            }
        }

        private static void BuildChat(object panel)
        {
            _chatPageLabel = Text(panel, "聊天", 14, 0, 196, 260, 30);
            _chatOlderButton = SmallButton(panel, "较早消息", -210, 196, 100, 30, delegate { StepChatPage(1); });
            _chatNewerButton = SmallButton(panel, "较新消息", 210, 196, 100, 30, delegate { StepChatPage(-1); });
            _chatHistoryLabel = Text(panel, "暂无消息", 12, 0, 60, 540, 220, "Left");
            RefreshChat();
            _chatInput = ChatInputBox(panel, "输入消息", -70f, -100f, 360f);
            SetInput(_chatInput, _chatDraft);
            object submit = getMember(_chatInput, "onSubmit");
            if (submit != null)
            {
                MethodInfo add = submit.GetType().GetMethod("AddListener");
                if (add != null)
                {
                    Action<string> handler = delegate { SendChatDraft(); };
                    add.Invoke(submit, new object[] { Delegate.CreateDelegate(add.GetParameters()[0].ParameterType, handler.Target, handler.Method) });
                }
            }
            Button(panel, "发送", 190, -100, 130, 42, SendChatDraft);
            Text(panel, "房间记录保留最近 40 条消息。", 11, 0, -160, 520, 28);
            _chatSendLabel = Text(panel, _chatSendStatus, 12, 0, -204, 520, 32);
        }

        private static object ChatInputBox(object parent, string placeholder, float x, float y, float w)
        {
            if (_inputType == null) return null;
            object go = NewGo("ChatInput", parent);
            Rect(go, x, y, w, 42f);
            object image = _imageType == null ? null : Add(go, _imageType);
            if (image != null && !NativeSkin.SkinInputImage(image))
            {
                SetColor(image, "color", 0.04f, 0.06f, 0.09f, 1f);
                Set(image, "raycastTarget", true);
            }
            object input = Add(go, _inputType);
            if (input == null) return null;
            Set(input, "characterLimit", NetChat.MaxTextLength);
            Set(input, "richText", false);
            object area = NewGo("Text Area", go);
            Rect(area, 0f, 0f, w - 18f, 38f);
            Add(area, ReflectionUtil.FindType("UnityEngine.UI.RectMask2D"));
            if (image != null) Set(input, "targetGraphic", image);
            Set(input, "textViewport", GetTransform(area));
            object textGo = NewGo("Text", area);
            object text = Add(textGo, _textType);
            if (text != null)
            {
                SetChecked(text, "fontSize", 14f, "chat input size");
                object font = NativeSkin.Font ?? (NativeMount.Alive(_fontAsset) ? _fontAsset : MakeTmpFont());
                if (font != null) SetChecked(text, "font", font, "chat input font");
                NativeSkin.SkinTextColor(text);
                Set(text, "richText", false);
                Set(text, "enableWordWrapping", false);
                SetEnum(text, "overflowMode", "Overflow");
                Set(text, "raycastTarget", false);
                Rect(textGo, 0f, 0f, w - 18f, 38f);
                Set(input, "textComponent", text);
            }
            object phGo = NewGo("Placeholder", area);
            object ph = Add(phGo, _textType);
            if (ph != null)
            {
                SetChecked(ph, "fontSize", 14f, "chat placeholder size");
                object font = NativeSkin.Font ?? (NativeMount.Alive(_fontAsset) ? _fontAsset : MakeTmpFont());
                if (font != null) SetChecked(ph, "font", font, "chat placeholder font");
                SetText(ph, placeholder);
                Set(ph, "raycastTarget", false);
                SetColor(ph, "color", 0.45f, 0.50f, 0.55f, 1f);
                Rect(phGo, 0f, 0f, w - 18f, 38f);
                Set(input, "placeholder", ph);
            }
            SetInput(input, "");
            return input;
        }

        private static string ReadInput(object input)
        {
            if (input == null) return "";
            try
            {
                PropertyInfo p = input.GetType().GetProperty("text", BindingFlags.Public | BindingFlags.Instance);
                return p == null ? "" : ((p.GetValue(input, null) as string) ?? "").Trim();
            }
            catch (Exception) { return ""; }
        }

        private static bool SubmitChat(string line)
        {
            return Run(delegate
            {
                if (SendChat == null)
                {
                    ActionFailed = true;
                    return;
                }
                SendChat(line);
            });
        }

        private static void RememberChatDraft()
        {
            if (NativeMount.Alive(_chatInput)) _chatDraft = ReadInput(_chatInput);
        }

        public static void ClearChatDraft()
        {
            _chatDraft = "";
            _chatPendingLine = null;
            _chatSubmitted = _chatSendStatus = "";
            _chatPage = 0;
            SetInput(_chatInput, "");
            SetText(_chatSendLabel, "");
        }

        private static void SendChatDraft()
        {
            ExpireChatReceipt();
            if (_chatPendingLine != null) return;
            string line = ReadInput(_chatInput);
            if (line.Length == 0) return;
            _chatDraft = line;
            _chatSubmitted = line;
            _chatSubmittedAt = UnityEngine.Time.unscaledTime;
            _chatPendingLine = NetChat.FormatLine(MySeat == null ? null : MySeat(), line);
            _chatSendStatus = "消息已提交，正在等待房主确认。";
            if (!SubmitChat(line))
            {
                _chatPendingLine = null;
                _chatSendStatus = "消息未发送，草稿已保留。";
            }
            RefreshChat();
        }

        public static void AcknowledgeChat(string line)
        {
            if (_chatPendingLine == null || line == null) return;
            bool rejected = line != _chatPendingLine && line.StartsWith("聊天未发送：", StringComparison.Ordinal);
            if (!rejected && line != _chatPendingLine) return;
            _chatPendingLine = null;
            if (!rejected && ReadInput(_chatInput) == _chatSubmitted) SetInput(_chatInput, "");
            if (!rejected && _chatDraft == _chatSubmitted) _chatDraft = "";
            _chatSendStatus = rejected ? line + "，草稿已保留。" : "消息已发送。";
            RefreshChat();
        }

        private static void ExpireChatReceipt()
        {
            if (_chatPendingLine == null || UnityEngine.Time.unscaledTime - _chatSubmittedAt < 10f) return;
            _chatPendingLine = null;
            _chatSendStatus = "消息尚未确认，草稿已保留。请核对聊天记录后重试。";
        }

        private static void SetInput(object input, string value)
        {
            if (input == null) return;
            try
            {
                PropertyInfo p = input.GetType().GetProperty("text", BindingFlags.Public | BindingFlags.Instance);
                if (p != null && p.CanWrite) p.SetValue(input, value ?? "", null);
            }
            catch (Exception) { }
        }

        private static void BuildSituation(object panel)
        {
            _situationLabel = Text(panel, "", 12, 0, -24, 540, 430, "Left");
            RefreshSituation(true);
        }

        private static void RefreshSituation(bool force)
        {
            if (_situationLabel == null || SituationText == null) return;
            string text;
            try { text = SituationText() ?? ""; _situationRefreshWarned = false; }
            catch (Exception e)
            {
                text = "态势暂时无法刷新，请稍后重试；若持续出现，请打开联机自检。";
                if (!_situationRefreshWarned) ModPackLog.Warn("tactical view refresh failed: " + ModPackLog.Detail(e));
                _situationRefreshWarned = true;
            }
            if (text.Length == 0) text = "还没有收到战场态势。";
            if (!force && string.Equals(text, _lastSituationText, System.StringComparison.Ordinal)) return;
            _lastSituationText = text;
            SetText(_situationLabel, text);
        }

        private static void BuildRoom(object panel)
        {
            Func<string> seatOf = MySeat;
            string mine = seatOf == null ? null : seatOf();
            bool hosting = false;
            try { if (Hosting != null) hosting = Hosting(); } catch (Exception) { }
            // 「座位」是内部词，玩家只需要知道「我是谁」。
            Func<string> mark = MilestoneLine;
            string markText = mark == null ? "" : mark();
            // 名字是玩家自填的：不截断会把「· 里程碑 7天」挤出 520px 的框。
            string who = mine == null ? "" : NetPeerRegistry.NameOf(mine);
            who = UiText.Clip(who, 6f);
            Text(panel, (mine == null ? "你是谁：还没就座" : "你是：" + who)
                        + (string.IsNullOrEmpty(markText) ? "" : "　·　" + markText),
                 14, 0, 196, 520, 32);

            // Only the host hands out a room code. The guest used to see their OWN seat
            // name here, which they copied and sent to a friend who could never join.
            Func<string> code = RoomCode;
            string join = code == null ? "" : code();
            if (hosting)
            {
                _roomCodeLabel = Text(panel, join.Length == 0 ? "房间号：还没开好，稍等"
                                            : "房间号 " + join + "（复制后发给朋友）",
                     13, -95, 168, 350, 28);
                Button(panel, "复制房间号", 190, 168, 150, 36, delegate { Run(CopyRoomCode); });
            }
            else
            {
                _roomCodeLabel = null;
                Text(panel, "你是加入者：房间号向房主要，不用复制", 13, -95, 168, 350, 28);
            }

            Text(panel, "基地 " + NetBases.Line(), 13, 0, 140, 540, 28);
            Text(panel, mine == null ? "辖区：未定" : NetRegions.Line(mine), 13, 0, 112, 540, 28);

            Button(panel, "自检（哪一环断了）", -85, 70, 270, 46, delegate
            { Close(); Run(ShowDiag); });
            if (hosting)
                Button(panel, "模拟客机自检", 148, 70, 150, 46, delegate
                { Close(); Run(RunSelfTest); });

            Button(panel, "尸潮压力 +", -85, 14, 270, 46, delegate { Run(TideUp); Refresh(); });
            Button(panel, "尸潮压力 −", 148, 14, 150, 46, delegate { Run(TideDown); Refresh(); });

            // Claiming a base is a guest action. Hiding it for the host beats refusing
            // the click with a paragraph of explanation.
            if (!hosting)
                Button(panel, "选择或更换我的总部", 0, -40, 480, 46,
                       delegate { Run(ClaimBase); Refresh(); });
            Button(panel, "离开联机", 0, -300, 480, 40, delegate { Run(Leave); Close(); });

            Func<string> order = ObjectiveLine;
            _objectiveLabel = Text(panel, order == null ? "全房任务：等开局" : order(), 13, 0, -146, 540, 28);
            Button(panel, "捐 10 份", 0, -194, 480, 44,
                   delegate { Run(ContributeObjective); Refresh(); });
            Func<string> over = EndingLine;
            Text(panel, over == null ? "" : over(), 12, -90, -248, 420, 40);
            if (ShowEnding != null)
                SmallButton(panel, "战报", 230, -248, 80, 26, delegate { Run(ShowEnding); });
        }

        private static List<NetPeer> ListedPeers(bool othersOnly)
        {
            IReadOnlyList<NetPeer> peers = NetPeerRegistry.Peers;
            string mine = MySeat == null ? null : MySeat();
            List<NetPeer> listed = new List<NetPeer>();
            for (int i = 0; i < peers.Count; i++)
                if (peers[i] != null && (!othersOnly || peers[i].Owner != mine))
                    listed.Add(peers[i]);
            return listed;
        }

        private static int BuildListPager(object panel, string title, int count)
        {
            int pages = Math.Max(1, (count + ListPageSize - 1) / ListPageSize);
            int tab = _tab;
            int page = Math.Max(0, Math.Min(ListPages[tab], pages - 1));
            ListPages[tab] = page;
            Text(panel, title, 14, pages > 1 ? -100 : 0, 196, pages > 1 ? 320 : 520, 30);
            if (pages > 1)
            {
                SmallButton(panel, "上一页", 104, 196, 72, 28, delegate
                {
                    ListPages[tab] = Math.Max(0, ListPages[tab] - 1);
                    RebuildPanel();
                });
                Text(panel, (page + 1) + "/" + pages, 12, 174, 196, 56, 28);
                SmallButton(panel, "下一页", 244, 196, 72, 28, delegate
                {
                    ListPages[tab] = Math.Min(pages - 1, ListPages[tab] + 1);
                    RebuildPanel();
                });
            }
            return page * ListPageSize;
        }

        private static void BuildPlayers(object panel)
        {
            List<NetPeer> peers = ListedPeers(false);
            int start = BuildListPager(panel, "房间里的人", peers.Count);
            float y = 156f;
            int shown = 0;
            Func<string> seatOf = MySeat;
            string mine = seatOf == null ? null : seatOf();
            bool hosting = false;
            try { if (Hosting != null) hosting = Hosting(); } catch (Exception) { }
            for (int i = start; i < peers.Count && shown < ListPageSize; i++)
            {
                NetPeer p = peers[i];
                string who = p.Owner == mine ? "你" : p.Name;
                string rel = p.Owner == mine ? "" : " · " + NetPact.RelationLine(mine, p.Owner);
                Text(panel, PlayerRowText(who, p.Active, rel), 13, -90, y, 380, 30);
                if (hosting && p.Owner != mine)
                {
                    string owner = p.Owner;
                    SmallButton(panel, "踢", 190, y, 56, 28,
                                delegate { Run(delegate { Kick(owner); }); Refresh(); });
                    SmallButton(panel, "封", 250, y, 56, 28,
                                delegate { Run(delegate { Ban(owner); }); Refresh(); });
                }
                y -= 40f;
                shown++;
            }
            if (shown == 0) Text(panel, "只有你一个人。", 13, 0, 120, 520, 28);
            Text(panel, hosting ? "你是房主：踢和封都会立即生效。"
                                : "只有房主能踢人。", 12, 0, -150, 540, 28);
        }

        private static string PlayerRowText(string name, bool active, string relation)
        {
            return PlayerRowTextForWidth(name, active, relation, 380f);
        }

        private static string PlayerRowTextForWidth(string name, bool active, string relation, float width)
        {
            string safeName = EscapeRichText(string.IsNullOrEmpty(name) ? "玩家" : name);
            string safeRelation = EscapeRichText(relation ?? "");
            string shortName = UiText.Clip(safeName, 13f);
            string suffix = (active ? "" : "（离线）") + safeRelation;
            return UiText.Clip(shortName + suffix, Math.Max(1f, width / 13f - 1f));
        }

        private static string EscapeRichText(string text)
        {
            return text == null ? "" : text.Replace("<", "＜").Replace(">", "＞");
        }

        private static void BuildTrade(object panel)
        {
            Text(panel, "车队贸易", 14, 0, 200, 520, 30);
            bool hosting = false;
            try { if (Hosting != null) hosting = Hosting(); } catch (Exception) { }
            Func<string> draft = TradeDraftLine;
            _draftLabel = Text(panel, draft == null ? "" : draft(), 13, 0, 170, 540, 30);

            // Each row: one wide selector plus a back and a forward arrow. Cycling used
            // to be one-way, so passing the value you wanted cost a full lap.
            SelectorRow(panel, "货物", 132, CycleGiveBack, CycleGive);
            SelectorRow(panel, "数量", 84, CycleAmountBack, CycleAmount);
            SelectorRow(panel, "回程", 36, CycleWantBack, CycleWant);
            SelectorRow(panel, "护送", -12, CycleEscortBack, CycleEscort);
            SelectorRow(panel, "收货人", -60, CycleTradeTargetBack, CycleTradeTarget);

            Button(panel, "派车队", -85, -118, 270, 44, delegate { Run(SendConvoy); Refresh(); });
            // Recall is a host action; offering it to a guest only produced a refusal.
            if (hosting)
                Button(panel, "召回车队", 148, -118, 150, 44, delegate { Run(RecallConvoy); Refresh(); });

            _tradeStatusLabel = Text(panel, TradeStatus == null ? "等待房主同步车队状态" : TradeStatus(),
                 12, 0, -160, 540, 26);
            Text(panel, "房里刚发生的事：", 12, 0, -190, 540, 24);
            _eventsLabel = Text(panel, NetEvents.Lines(4), 12, 0, -262, 540, 104);
        }

        /// <summary>One trade selector: label on the left, ◀ value ▶ on the right.</summary>
        private static void SelectorRow(object panel, string label, float y,
                                        Action back, Action forward)
        {
            Button(panel, label, -180, y, 210, 40, forward);
            SmallButton(panel, "◀", 90, y, 56, 40, delegate { if (back != null) back(); });
            SmallButton(panel, "▶", 152, y, 56, 40, delegate { if (forward != null) forward(); });
        }

        private static void BuildAdmin(object panel)
        {
            // Banning is a host power. A guest used to get the page, press 解封 and watch
            // the button flash success while editing only their own local file.
            bool hosting = false;
            try { if (Hosting != null) hosting = Hosting(); } catch (Exception) { }
            if (!hosting)
            {
                Text(panel, "封禁名单由房主管理。", 13, 0, 120, 520, 28);
                return;
            }
            Text(panel, NetAdmin.Line(), 13, 0, 160, 540, 28);
            List<string> keys = NetAdmin.Keys();
            int start = BuildListPager(panel, "房间管理", keys.Count);
            float y = 118f;
            for (int i = start; i < keys.Count && i < start + ListPageSize; i++)
            {
                string key = keys[i];
                Text(panel, key, 12, -80, y, 400, 26);
                SmallButton(panel, "解封", 230, y, 80, 26,
                            delegate { Run(delegate { if (Unban != null) Unban(key); }); Refresh(); });
                y -= 34f;
            }
            if (keys.Count == 0) Text(panel, "封禁名单是空的。", 12, 0, 80, 520, 26);
            Text(panel, "封禁按 Steam 号记录；没有 Steam 号时按名字。",
                 12, 0, -150, 540, 28);
            if (NetPeerRegistry.UnlinkedColonies().Count > 0 && RestoreLegacyColony != null)
                Button(panel, "交还旧存档殖民地", 0, -210, 480, 44,
                    delegate { Close(); Run(RestoreLegacyColony); });
        }

        private static void BuildRelations(object panel)
        {
            Func<string> seatOf = MySeat;
            string mine = seatOf == null ? null : seatOf();
            List<NetPeer> peers = ListedPeers(true);
            int start = BuildListPager(panel, "和战关系", peers.Count);
            float y = 150f;
            int shown = 0;
            for (int i = start; i < peers.Count && shown < ListPageSize; i++)
            {
                NetPeer p = peers[i];
                string who = p.Owner;
                Text(panel, PlayerRowTextForWidth(NetPeerRegistry.NameOf(who), p.Active,
                                                  " · " + NetPact.RelationLine(mine, who), 264f),
                     13, -175, y, 264, 28);
                if (NetPact.HasAllianceOffer(who, mine) && AcceptAlliance != null)
                    SmallButton(panel, "接受", -10, y, 54, 26,
                        delegate { Run(delegate { AcceptAlliance(who); }); Refresh(); });
                else if (NetPact.AreAllied(mine, who) && LeaveAlliance != null)
                    SmallButton(panel, "退出", -10, y, 54, 26,
                        delegate { Run(delegate { LeaveAlliance(); }); Refresh(); });
                else if (!NetPact.CanFight(mine, who) && OfferAlliance != null)
                    SmallButton(panel, "邀请", -10, y, 54, 26,
                        delegate { Run(delegate { OfferAlliance(who); }); Refresh(); });
                SmallButton(panel, "选对手", 61, y, 70, 26,
                            delegate { Run(delegate { SelectWarTarget(who); }); });
                SmallButton(panel, "贸易", 135, y, 56, 26,
                            delegate { Run(delegate { SelectTradeTarget(who); }); });
                // Gifts go to the host by protocol - the command carries no target, the
                // host credits the sender's purse. Hanging the button on every row sent
                // supplies to the host no matter which row was clicked; it now appears
                // only on the host's row and says what it does.
                if (p.Owner == "p0")
                {
                    SmallButton(panel, "送粮", 197, y, 52, 26, delegate { Run(GiftFood); });
                    SmallButton(panel, "送弹", 251, y, 48, 26, delegate { Run(GiftAmmo); });
                }
                y -= 34f;
                shown++;
            }
            if (shown == 0) Text(panel, "房间里还没有别人。", 13, 0, 120, 520, 28);
            Button(panel, "打最近的小队", -85, -68, 270, 46, delegate { Run(AttackNearest); });
            Button(panel, "抢最近的基地", 148, -68, 150, 46, delegate { Run(RaidNearest); });
            Func<string> siege = NetWarSiegeLine;
            _siegeStatusLabel = Text(panel, siege == null ? "" : siege(), 13, 0, -130, 540, 26);
            Func<string> score = ScoreLine;
            _warStatusLabel = Text(panel, score == null ? "战功：还没有人动手" : score(), 13, 0, -172, 540, 26);
            Text(panel, "先点一行的「选对手」，再用下面的按钮宣战或停战；"
                        + "点行不会立刻开战。",
                 12, 0, -214, 540, 28);
            Button(panel, "向选中者宣战 / 停战", 0, -272, 480, 44,
                   delegate { Run(CycleTruce); Refresh(); });
        }

        /// <summary>
        /// Set by a delegate that refused the command (no target, not host, nothing to
        /// recall). Run() must not report success just because nothing threw.
        /// </summary>
        public static bool ActionFailed;

        private static bool Run(Action action)
        {
            ActionFailed = false;
            if (action == null) { ActionFailed = true; return false; }
            try { if (action != null) action(); return !ActionFailed; }
            catch (Exception e) { ModPackLog.Warn("coop action: " + ModPackLog.Detail(e)); return false; }
        }

        /// <summary>Cycle buttons live in NetPatches; give them a way to redraw the draft row.</summary>
        public static void Redraw() { Refresh(); }

        private static void Refresh()
        {
            string line = "未连接";
            try
            {
                Func<string> s = StatusLine;
                if (s != null && !string.IsNullOrEmpty(s())) line = s();
            }
            catch (Exception) { }
            // Second line: what the player's base situation is and what to do next. The
            // claim button is host-irrelevant, so the hint has to say which side you are.
            string hint = BaseHint();
            try
            {
                Func<string> pvp = PvpLine;
                string extra = pvp == null ? "" : pvp();
                if (!string.IsNullOrEmpty(extra)) hint = extra + (hint.Length > 0 ? "\n" + hint : "");
            }
            catch (Exception) { }
            SetText(_statusLabel, UiText.Cap(
                hint.Length > 0 ? line + "\n" + hint : line,
                // 与上面 Text(panel, "", 14, 0, 286, 560, 58) 同一个框：560x58、14pt 只放
                // 得下三行。房主的引导语本身就有两行，再加 PvP 行就会压到页签上。
                UiText.MaxLines(58f, 14), 14, 560f));
            try
            {
                Func<string> draft = TradeDraftLine;
                if (_draftLabel != null && draft != null)
                    // 540x30 / 13pt 只有一行。收货人名字长一点就会把整行顶出卡片。
                    SetText(_draftLabel, UiText.Cap(draft(), UiText.MaxLines(30f, 13), 13, 540f));
            }
            catch (Exception) { }
            // The room code arrives asynchronously from the lobby; the row is built before
            // it exists, so it has to be refreshed here or it stays on "稍等" forever.
            if (_roomCodeLabel != null && RoomCode != null)
            {
                try
                {
                    string code = RoomCode() ?? "";
                    SetText(_roomCodeLabel, code.Length == 0
                        ? "房间号：还没开好，稍等"
                        : "房间号 " + code + "（复制后发给朋友）");
                }
                catch (Exception) { }
            }
            RefreshChat();
            RefreshLine(_tradeStatusLabel, TradeStatus, 12, 26f);
            RefreshLine(_warStatusLabel, ScoreLine, 13, 26f);
            RefreshLine(_siegeStatusLabel, NetWarSiegeLine, 13, 26f);
            RefreshLine(_objectiveLabel, ObjectiveLine, 13, 28f);
            RefreshLine(_eventsLabel, delegate { return NetEvents.Lines(4); }, 12, 104f);
        }

        private static void RefreshLine(object label, Func<string> source, int size, float height)
        {
            if (label == null || source == null) return;
            try { SetText(label, UiText.Cap(source() ?? "", UiText.MaxLines(height, size), size, 540f)); }
            catch (Exception) { }
        }

        private static void RefreshChat()
        {
            ExpireChatReceipt();
            SetText(_chatSendLabel, _chatSendStatus);
            if (_chatHistoryLabel == null) return;
            try
            {
                Func<IReadOnlyList<string>> history = ChatHistory;
                IReadOnlyList<string> lines = history == null ? null : history();
                var pages = new List<string>();
                List<string> visible = new List<string>();
                int usedLines = 0;
                if (lines != null)
                {
                    for (int i = lines.Count - 1; i >= 0; i--)
                    {
                        string next = lines[i] ?? "";
                        int needed = (int)Math.Ceiling(UiText.WidthEm(UiText.StripTags(next))
                                                       / (520f / 12f));
                        if (needed < 1) needed = 1;
                        if (usedLines + needed > 12 && visible.Count > 0)
                        {
                            visible.Reverse(); pages.Add(string.Join("\n", visible.ToArray()));
                            visible.Clear(); usedLines = 0;
                        }
                        visible.Add(next);
                        usedLines += needed;
                    }
                }
                visible.Reverse();
                if (visible.Count > 0) pages.Add(string.Join("\n", visible.ToArray()));
                _chatPageCount = Math.Max(1, pages.Count);
                _chatPage = Math.Max(0, Math.Min(_chatPage, _chatPageCount - 1));
                string body = pages.Count == 0 ? "" : pages[_chatPage];
                SetText(_chatHistoryLabel, body.Length == 0
                    ? "暂无消息" : UiText.Cap(body, 12, 12, 520f));
                SetText(_chatPageLabel, "聊天 · " + (_chatPage + 1) + "/" + _chatPageCount + " 页");
                SetChatPageButton(_chatOlderButton, _chatPage + 1 < _chatPageCount);
                SetChatPageButton(_chatNewerButton, _chatPage > 0);
                _chatRefreshWarned = false;
            }
            catch (Exception e)
            {
                if (!_chatRefreshWarned)
                {
                    ModPackLog.Warn("chat history refresh failed: " + ModPackLog.Detail(e));
                    _chatRefreshWarned = true;
                }
            }
        }

        private static void StepChatPage(int direction)
        {
            _chatPage = Math.Max(0, Math.Min(_chatPage + direction, _chatPageCount - 1));
            RefreshChat();
        }

        private static void SetChatPageButton(object go, bool enabled)
        {
            if (!NativeMount.Alive(go) || _buttonType == null) return;
            MethodInfo get = go.GetType().GetMethod("GetComponent", new[] { typeof(Type) });
            if (get != null) Set(get.Invoke(go, new object[] { _buttonType }), "interactable", enabled);
        }

        /// <summary>
        /// The one thing a player needs to know about bases, in their own side's terms.
        /// Host: the map HQ is already yours. Guest: claim a building, or move to another.
        /// </summary>
        private static string BaseHint()
        {
            try
            {
                Func<bool> h = Hosting;
                if (h == null) return "";
                bool hosting = h();
                if (hosting)
                    // The empty-state guide vanishes the moment a room is live, which is
                    // exactly when a first-time host needs the next step.
                    return "你是房主：复制房间号发给朋友，他们在主菜单「联机模式」里加入。"
                         + "地图上的总部就是你的基地，不用认领。";
                Func<string> seatOf = MySeat;
                string mine = seatOf == null ? null : seatOf();
                if (mine != null && NetBases.Of(mine) != null)
                    return NetRegions.Line(mine) + " · 可在这里重新选择总部";
                return "你还没有基地：加载完成后选择并确认自己的总部。";
            }
            catch (Exception) { return ""; }
        }

        public static void Close()
        {
            RememberChatDraft();
            NetView.SetBoardOpen(false);
            if (_root == null) return;
            SetActive(_root, false);
        }

        private static void TickInput()
        {
            if (_root == null || !IsActive(_root)) return;
            _openClock += UnityEngine.Time.unscaledDeltaTime;
            if (_openClock < 0.2f) return;
            try
            {
                if (UnityEngine.Input.GetKeyDown(UnityEngine.KeyCode.Escape)) Close();
            }
            catch (Exception) { }
        }

        private static bool _scalerTried, _raycasterTried;

        private static void EnsureScaler()
        {
            if (_scalerTried) return;
            _scalerTried = true;
            try
            {
                Type t = ReflectionUtil.FindType("UnityEngine.UI.CanvasScaler");
                object s = Add(_root, t);
                if (s == null) return;
                SetEnum(s, "uiScaleMode", "ScaleWithScreenSize");
                SetEnum(s, "screenMatchMode", "Expand");
                Set(s, "referenceResolution", Vec2(1920f, 1080f));
                Set(s, "matchWidthOrHeight", 0.5f);
            }
            catch (Exception) { }
        }

        private static void EnsureRaycaster()
        {
            if (_raycasterTried) return;
            _raycasterTried = true;
            try { Add(_root, ReflectionUtil.FindType("UnityEngine.UI.GraphicRaycaster")); }
            catch (Exception) { }
        }

        private static void RectStretch(object go)
        {
            object transform = GetTransform(go);
            if (transform == null) return;
            Set(transform, "anchorMin", Vec2(0f, 0f));
            Set(transform, "anchorMax", Vec2(1f, 1f));
            Set(transform, "sizeDelta", Vec2(0f, 0f));
            Set(transform, "anchoredPosition", Vec2(0f, 0f));
        }

        // -------------------------------------------------------------- primitives

        private static object Clone(object go)
        {
            try
            {
                if (_instantiate != null && go != null)
                {
                    object clone = _instantiate.IsGenericMethodDefinition
                        ? _instantiate.MakeGenericMethod(_goType).Invoke(null, new object[] { go })
                        : _instantiate.Invoke(null, new object[] { go });
                    if (clone != null) return clone;
                }
            }
            catch (Exception e)
            {
                ModPackLog.Warn("pause inject: Instantiate failed: " + ModPackLog.Detail(e));
            }
            try
            {
                Type objType = ReflectionUtil.FindType("UnityEngine.Object");
                MethodInfo plain = objType == null ? null : objType.GetMethod("Instantiate",
                    BindingFlags.Public | BindingFlags.Static, null, new[] { objType }, null);
                return plain == null || go == null ? null : plain.Invoke(null, new object[] { go });
            }
            catch (Exception) { return null; }
        }

        /// <summary>The GameObject behind a component (property in Unity, field in stubs).</summary>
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

        private static object GetTransform(object go)
        {
            return _goTransform == null ? null : _goTransform.GetValue(go, null);
        }

        /// <summary>
        /// A Transform for something that may already be one. EscMenuCanvas.menuPanel is a
        /// RectTransform, not a GameObject.
        /// </summary>
        private static object AsTransform(object maybeGoOrTransform)
        {
            if (maybeGoOrTransform == null) return null;
            try
            {
                if (_transformType != null
                    && _transformType.IsAssignableFrom(maybeGoOrTransform.GetType()))
                    return maybeGoOrTransform;
                return GetTransform(maybeGoOrTransform);
            }
            catch (Exception) { return null; }
        }

        private static object GetParent(object transform)
        {
            try
            {
                PropertyInfo p = transform.GetType().GetProperty("parent");
                return p == null ? null : p.GetValue(transform, null);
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

        private static object FindComponent(object transform, Type wanted)
        {
            if (transform == null || wanted == null) return null;
            try
            {
                MethodInfo get = transform.GetType().GetMethod("GetComponent", new[] { typeof(Type) });
                return get == null ? null : get.Invoke(transform, new object[] { wanted });
            }
            catch (Exception) { return null; }
        }

        private static void Destroy(object go)
        {
            try
            {
                MethodInfo d = typeof(UnityEngine.Object).GetMethod("Destroy",
                    BindingFlags.Public | BindingFlags.Static, null,
                    new[] { typeof(UnityEngine.Object) }, null);
                if (d != null) d.Invoke(null, new object[] { go });
            }
            catch (Exception) { }
        }

        private static object NewGo(string name, object parent)
        {
            object go = _rectType == null ? Activator.CreateInstance(_goType, new object[] { name })
                : Activator.CreateInstance(_goType, new object[] { name, new Type[] { _rectType } });
            if (parent != null)
            {
                object parentT = AsTransform(parent);
                object goT = GetTransform(go);
                if (_setParent != null && parentT != null && goT != null)
                    _setParent.Invoke(goT, new object[] { parentT, false });
            }
            return go;
        }

        private static object Add(object go, Type comp)
        {
            return comp == null || _addComponent == null
                ? null : _addComponent.Invoke(go, new object[] { comp });
        }

        private static void SetName(object go, string name)
        {
            try
            {
                PropertyInfo p = go.GetType().GetProperty("name");
                if (p != null) p.SetValue(go, name, null);
            }
            catch (Exception) { }
        }

        private static object Text(object parent, string content, int size,
                                   float x, float y, float w, float h)
        {
            return Text(parent, content, size, x, y, w, h, null);
        }

        /// <param name="align">
        /// TMP 枚举名："Center" / "Left" / "Right"；null 保持 TMP 默认（左上）。
        /// </param>
        private static object Text(object parent, string content, int size,
                                   float x, float y, float w, float h, string align)
        {
            object go = NewGo("Label", parent);
            object txt = Add(go, _textType);
            SetText(txt, content);
            // TMP fontSize is a float. MenuInject already cast here; this panel did not,
            // so every label kept the default size and the log said "did not take".
            SetChecked(txt, "fontSize", (float)size, "label size");
            // TMP needs a TMP_FontAsset; a raw UnityEngine.Font silently does nothing and
            // every Chinese glyph comes out as a box. Prefer the game's own font asset,
            // borrowed off a native MenuButton at bind time, over an OS-font rebuild.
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
        /// TMP 默认 TopLeft，所以按钮标题都贴在按钮左边缘。uGUI Text 用 TextAnchor，
        /// 按类型名映射，不写死枚举数值。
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

        /// <summary>Font asset borrowed from a native label - guaranteed to have CJK.</summary>
        private static object _fontAsset;

        private static void BorrowFont(object nativeLabel)
        {
            if (nativeLabel == null) return;
            try
            {
                object f = getMember(nativeLabel, "font");
                if (NativeMount.Alive(f)) _fontAsset = f;
            }
            catch (Exception) { }
        }

        private static object MakeTmpFont()
        {
            try
            {
                Type assetType = ReflectionUtil.FindType("TMPro.TMP_FontAsset");
                Type fontType = ReflectionUtil.FindType("UnityEngine.Font");
                if (assetType == null || fontType == null) return null;
                MethodInfo create = assetType.GetMethod("CreateFontAsset",
                    BindingFlags.Public | BindingFlags.Static, null, new[] { fontType }, null);
                if (create == null) return null;
                object osFont = Font();
                if (osFont == null) return null;
                object asset = create.Invoke(null, new object[] { osFont });
                if (asset != null) _fontAsset = asset;
                return asset;
            }
            catch (Exception) { return null; }
        }

        private static object getMember(object target, string member)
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

        /// <summary>Write and read back, so a silently ignored assignment becomes visible.</summary>
        private static bool SetChecked(object target, string member, object value, string what)
        {
            if (target == null) return false;
            Set(target, member, value);
            object back = getMember(target, member);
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

        /// <summary>A pressed button says so, then goes back to its own label.</summary>
        private sealed class FlashEntry
        {
            public object Label;
            public string Text;
            public float Until;
        }

        private static readonly List<FlashEntry> _flashes = new List<FlashEntry>();

        /// <summary>Compact button for tab strips and roster rows: same wiring, smaller type.</summary>
        private static object SmallButton(object parent, string label, float x, float y,
                                          float w, float h, Action onClick)
        {
            object go = NewGo("Button", parent);
            Rect(go, x, y, w, h);
            if (_imageType != null)
            {
                object img = Add(go, _imageType);
                if (!NativeSkin.SkinButtonImage(img))
                {
                    SetColor(img, "color", 0.14f, 0.20f, 0.28f, 1f);
                    Set(img, "raycastTarget", true);
                }
            }
            object txt = Text(go, label, 12, 0, 0, w - 8f, h - 4f, "Center");
            object btn = Add(go, _buttonType);
            if (btn == null) return go;
            BindClick(btn, delegate
            {
                bool ok = Run(onClick);
                SetText(txt, ok ? "✓" : "✕");
                _flashes.Add(new FlashEntry
                {
                    Label = txt,
                    Text = label,
                    Until = UnityEngine.Time.unscaledTime + 1.0f
                });
            });
            return go;
        }

        private static void Button(object parent, string label, float x, float y,
                                   float w, float h, Action onClick)
        {
            object go = NewGo("Button", parent);
            Rect(go, x, y, w, h);
            if (_imageType != null)
            {
                object img = Add(go, _imageType);
                if (!NativeSkin.SkinButtonImage(img))
                {
                    SetColor(img, "color", 0.16f, 0.28f, 0.42f, 1f);
                    Set(img, "raycastTarget", true);
                }
            }
            object txt = Text(go, label, 15, 0, 0, w - 12f, h - 4f, "Center");
            object btn = Add(go, _buttonType);
            if (btn == null) return;
            BindClick(btn, delegate
            {
                // Feedback must follow the action, not precede it: a refused command used
                // to flash "✓ 已发送" anyway, so players pressed again and re-spent supplies.
                // The word is generic because the same helper also drives copy/close/diag,
                // where "sent" was simply wrong.
                bool ok = Run(onClick);
                SetText(txt, ok ? "已提交" : "未提交");
                _flashes.Add(new FlashEntry
                {
                    Label = txt,
                    Text = label,
                    Until = UnityEngine.Time.unscaledTime + 1.2f
                });
            });
        }

        private static void TickFlashes()
        {
            if (_flashes.Count == 0) return;
            float now = UnityEngine.Time.unscaledTime;
            for (int i = _flashes.Count - 1; i >= 0; i--)
            {
                if (now < _flashes[i].Until) continue;
                SetText(_flashes[i].Label, _flashes[i].Text);
                _flashes.RemoveAt(i);
            }
        }

        private static float _refreshClock;
        private static object _roomCodeLabel;

        /// <summary>
        /// An open panel is a live view of the room, not a snapshot. Without this the room
        /// code stayed on "稍等" forever and the status line froze until the tab was reopened.
        /// Full text rebuilds stay on open; this refreshes the rows that change by themselves.
        /// </summary>
        private static void TickRefresh(float dt)
        {
            if (!PanelOpen)
            {
                _refreshClock = 0f;
                if (NetView.BoardOpen) NetView.SetBoardOpen(false);
                return;
            }
            if (NetView.BoardRefreshDue(dt)) RefreshSituation(false);
            _refreshClock += dt;
            if (_refreshClock < 1f) return;
            _refreshClock = 0f;
            // 人数或角色变了，该出现的页签可能刚出现、该收起的可能刚收起。
            // 只刷文字不够——页签集合本身变了就得重搭一次，否则玩家要关掉面板再开。
            if (TabSignature() != _tabSig)
            {
                RebuildPanel();
                return;
            }
            Refresh();
        }

        private static string TabSignature()
        {
            string[] labels;
            int[] ids = VisibleTabs(out labels);
            string s = "";
            for (int i = 0; i < ids.Length; i++) s += ids[i] + ",";
            s += "|" + _tab + "|" + IsSessionLive() + "|" + (ConnectionPending != null && ConnectionPending());
            string mine = MySeat == null ? null : MySeat();
            s += SignaturePart(mine);
            if (_tab == 1 || _tab == 4)
            {
                IReadOnlyList<NetPeer> peers = NetPeerRegistry.Peers;
                for (int i = 0; i < peers.Count; i++)
                {
                    NetPeer peer = peers[i];
                    if (peer == null) continue;
                    s += SignaturePart(peer.Owner) + SignaturePart(peer.Name)
                       + "|" + peer.Active
                       + SignaturePart(NetPact.RelationLine(mine, peer.Owner));
                }
            }
            if (_tab == 3)
            {
                List<string> keys = NetAdmin.Keys();
                for (int i = 0; i < keys.Count; i++) s += SignaturePart(keys[i]);
                s += SignaturePart(NetAdmin.Line());
            }
            return s;
        }

        private static string SignaturePart(string value)
        {
            return value == null ? "|-1:" : "|" + value.Length + ":" + value;
        }

        private static void RebuildPanel()
        {
            RememberChatDraft();
            if (_root != null) { Destroy(_root); _root = null; }
            _statusLabel = null;
            _chatHistoryLabel = _chatInput = null;
            Open();
        }

        private static void Rect(object go, float x, float y, float w, float h)
        {
            try
            {
                object t = GetTransform(go);
                if (t == null) return;
                if (_anchorMin != null) _anchorMin.SetValue(t, Vec2(0.5f, 0.5f), null);
                if (_anchorMax != null) _anchorMax.SetValue(t, Vec2(0.5f, 0.5f), null);
                if (_pivot != null) _pivot.SetValue(t, Vec2(0.5f, 0.5f), null);
                if (_sizeDelta != null) _sizeDelta.SetValue(t, Vec2(w, h), null);
                if (_anchoredPos != null) _anchoredPos.SetValue(t, Vec2(x, y), null);
            }
            catch (Exception) { }
        }

        private static void Set(object target, string member, object value)
        {
            if (target == null) return;
            try
            {
                PropertyInfo p = target.GetType().GetProperty(member,
                    BindingFlags.Public | BindingFlags.Instance);
                if (p != null && p.CanWrite) { p.SetValue(target, value, null); return; }
                FieldInfo f = target.GetType().GetField(member,
                    BindingFlags.Public | BindingFlags.Instance);
                if (f != null) f.SetValue(target, value);
            }
            catch (Exception) { }
        }

        private static void SetEnum(object target, string member, string name)
        {
            if (target == null) return;
            try
            {
                PropertyInfo p = target.GetType().GetProperty(member,
                    BindingFlags.Public | BindingFlags.Instance);
                if (p == null) return;
                object v = Enum.Parse(p.PropertyType, name);
                p.SetValue(target, v, null);
            }
            catch (Exception) { }
        }

        private static void SetColor(object img, string member, float r, float g, float b, float a)
        {
            try
            {
                Type colorType = ReflectionUtil.FindType("UnityEngine.Color");
                Set(img, member, Activator.CreateInstance(colorType, new object[] { r, g, b, a }));
            }
            catch (Exception) { }
        }

        /// <summary>UnityEngine.Vector2 built by reflection: the offline host has no such type.</summary>
        private static object Vec2(float x, float y)
        {
            Type vt = ReflectionUtil.FindType("UnityEngine.Vector2");
            return vt == null ? null : Activator.CreateInstance(vt, new object[] { x, y });
        }

        /// <summary>Read x or y off a Vector2 without naming the type.</summary>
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

        private static void SetText(object target, string value)
        {
            if (target == null || value == null) return;
            try
            {
                PropertyInfo p = target.GetType().GetProperty("text",
                    BindingFlags.Public | BindingFlags.Instance);
                if (p != null) p.SetValue(target, value, null);
            }
            catch (Exception) { }
        }

        private static bool BindClick(object btn, Action onClick)
        {
            if (btn == null || onClick == null) return false;
            try
            {
                PropertyInfo p = btn.GetType().GetProperty("onClick",
                    BindingFlags.Public | BindingFlags.Instance);
                object clickEvent = p == null ? null : p.GetValue(btn, null);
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

        private static bool IsActive(object go)
        {
            try
            {
                PropertyInfo p = go.GetType().GetProperty("activeSelf",
                    BindingFlags.Public | BindingFlags.Instance);
                return p != null && (bool)p.GetValue(go, null);
            }
            catch (Exception) { return false; }
        }

        private static void SetActive(object go, bool value)
        {
            try
            {
                MethodInfo m = go.GetType().GetMethod("SetActive",
                    BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(bool) }, null);
                if (m != null) m.Invoke(go, new object[] { value });
            }
            catch (Exception) { }
        }
    }
}
