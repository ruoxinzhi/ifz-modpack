using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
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
        public static Func<string> IdentityCode;
        public static Action ShowDiag;
        public static Action RunSelfTest;
        internal static Func<NetView.TacticalBoard> Situation;
        /// <summary>Esc 菜单里的「Mod 操作」入口，交给官方弹窗呈现动作按钮。</summary>
        public static Action ShowModActions;
        public static Action TideUp;
        public static Action TideDown;
        /// <summary>Set the chosen player's relation to peace (true) or war (false).</summary>
        public static Action<string, bool> SetTruceWith;
        public static Action<string> OfferAlliance;
        public static Action<string> AcceptAlliance;
        public static Action LeaveAlliance;
        /// <summary>Select the recipient in the trade draft.</summary>
        public static Action<string> SelectTradeTarget;
        public static Func<string> TradeTarget;
        /// <summary>Order my nearest squad at the nearest enemy squad.</summary>
        public static Action AttackNearest;
        /// <summary>Order my nearest squad to stand next to the nearest enemy base.</summary>
        public static Action RaidNearest;
        /// <summary>Send the drafted consignment to the selected trade target.</summary>
        public static Action SendConvoy;
        /// <summary>Turn my most recent outbound convoy around.</summary>
        public static Action RecallConvoy;
        public static Action CycleGive, CycleAmount, CycleWant, CycleEscort, CycleTradeTarget;
        // One-way cycling meant that overshooting the value you wanted cost a full lap.
        // Each selector has a back arrow now.
        public static Action CycleGiveBack, CycleAmountBack, CycleWantBack;
        public static Action CycleEscortBack, CycleTradeTargetBack;
        internal static Func<TradeFields> TradeSelection;
        internal sealed class TradeFields
        {
            public string Recipient, Cargo, Amount, ReturnCargo, Escort;
        }
        public static Func<string> TradeStatus;
        public static Func<List<NetTradeConsent.OfferSnapshot>> TradeOffers;
        public static Action<string, NetTradeConsent.Decision> AnswerTrade;
        private static int _tradeDialogGeneration;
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
        public static Action<string, int> SendChat;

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
        private static object _root, _statusLabel, _roleLabel, _situationLabel, _chatInput, _chatHistoryLabel;
        private static object _tradeStatusLabel, _warStatusLabel, _siegeStatusLabel, _eventsLabel, _objectiveLabel;
        private static object _body, _tabs, _noticeLabel, _identityLabel, _territoryLabel, _copyButton;
        private static object _situationHeading, _situationLegend, _situationSummary, _situationFooter;
        private static object _sendChatButton;
        private static readonly object[] _tradeValues = new object[5];
        private static readonly object[] _tabLabels = new object[7];
        private static readonly object[] _tabButtons = new object[7];
        private static float _panelTextScale = 1f;
        private static string _roomFeedback = "";
        private static float _roomFeedbackUntil;
        private static int _feedbackRevision;
        private const float PanelWidth = 840f, PanelHeight = 744f;
        private static bool _chatRefreshWarned;
        private static bool _situationRefreshWarned;
        private static string _chatDraft = "";
        private static string _chatSubmitted = "", _chatSendStatus = "";
        private static int _chatSubmission, _chatPendingId;
        private static float _chatSubmittedAt;
        private static object _chatSendLabel;
        private static int _chatPage, _chatPageCount = 1;
        private static List<string> _chatReadingSnapshot;
        private static int _chatReadingAnchor = -1;
        private static int _chatReadingOffset;
        private sealed class ChatPage
        {
            internal string Body;
            internal int Message, Offset;
        }
        private sealed class ChatEditState
        {
            internal object Input;
            internal int Caret, Anchor, Focus;
            internal float Expires;
        }
        private static ChatEditState _chatEdit;
        private const int ChatFontSize = 15;
        private const float ChatWidth = 744f, ChatHeight = 272f;
        private static object _chatPageLabel, _chatOlderButton, _chatNewerButton;
        private static string _lastSituationText;
        private static float _openClock;
        private static bool _builtForLive;
        private static bool _builtForConnecting;
        private static bool _mountedInNative;
        private static object _roomGroup;
        private static bool _roomInputSuppressed;
        private static object _pauseMount;
        private static bool _nativeEscapeHook, _titleEscapeHook;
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
                MethodInfo hide = t.GetMethod("Hide", BindingFlags.Public | BindingFlags.Instance);
                if (hide != null)
                    Harmony.Patch(hide, null, new HarmonyMethod(typeof(NetMenus)
                        .GetMethod("NativeHidePostfix", BindingFlags.Public | BindingFlags.Static)));
                Type switcher = ReflectionUtil.FindType("Controllers.EscMenuSwitcher");
                MethodInfo escape = switcher == null ? null : switcher.GetMethod("SwitchToGameplay");
                if (escape != null)
                {
                    Harmony.Patch(escape, new HarmonyMethod(typeof(NetMenus)
                        .GetMethod("NativeEscapePrefix", BindingFlags.Public | BindingFlags.Static)), null);
                    _nativeEscapeHook = true;
                }
                Type titleMenu = ReflectionUtil.FindType("UI.EscMenu.MenuCanvas");
                MethodInfo titleEscape = titleMenu == null ? null : titleMenu.GetMethod("ChangeWindowState");
                if (titleEscape != null)
                {
                    Harmony.Patch(titleEscape, new HarmonyMethod(typeof(NetMenus)
                        .GetMethod("TitleEscapePrefix", BindingFlags.Public | BindingFlags.Static)), null);
                    _titleEscapeHook = true;
                }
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
            ResetRoom();
            if (_placedClone != null) RetireEntry(_placedClone);
            if (_pendingClone != null && !ReferenceEquals(_pendingClone, _placedClone))
                RetireEntry(_pendingClone);
            _hasButton = false;
            _placedClone = null;
            _pendingClone = null;
            _pendingPanel = null;
            _pendingAnchor = null;
            _pendingFrames = 0;
            _nativeEscapeHook = _titleEscapeHook = false;
            _chatRefreshWarned = false;
            _lastSituationText = null;
            NetView.SetBoardOpen(false);
            _injectClock = _openClock = _refreshClock = 0f;
            _scalerTried = _raycasterTried = false;
            _builtForLive = false;
            _delegated = false;
        }

        internal static void ResetRoom()
        {
            _tradeDialogGeneration++;
            ClearChatDraft();
            NetView.SetBoardOpen(false);
            Retire(_root);
            _root = _panel = _body = _tabs = _noticeLabel = _statusLabel = _roleLabel = null;
            _mountedInNative = false;
            _roomGroup = null;
            _roomInputSuppressed = false;
            _pauseMount = null;
            _tab = 0;
            _tabSig = "";
            Array.Clear(_tabLabels, 0, _tabLabels.Length);
            _diplomacyOwner = null;
            _roomFeedback = "";
            _roomFeedbackUntil = 0f;
            Array.Clear(ListPages, 0, ListPages.Length);
            ClearBodyBindings();
        }

        public static void NativeHidePostfix(object __instance)
        { if (ReferenceEquals(_pauseMount, __instance)) Close(); }

        public static bool NativeEscapePrefix()
        {
            if (_pauseMount == null || !PanelOpen) return true;
            Close();
            return false;
        }

        public static bool TitleEscapePrefix()
        {
            if (!_mountedInNative || _pauseMount != null || !PanelOpen) return true;
            Close();
            return false;
        }

        internal static void ReturnToWorld()
        {
            Close();
            if (!NativeMount.Alive(_pauseMount)) return;
            try
            {
                FieldInfo owner = _menuType.GetField("_escMenuSwitcher", BindingFlags.NonPublic | BindingFlags.Instance);
                object switcher = owner == null ? null : owner.GetValue(_pauseMount);
                if (switcher != null) switcher.GetType().GetMethod("SwitchToGameplay")?.Invoke(switcher, null);
            }
            catch (Exception e) { ModPackLog.Warn("return from room menu: " + ModPackLog.Detail(e)); }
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
            TickInput();
            TickRefresh(dt);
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
            try
            {
                RetireEntry(_placedClone);
                if (!ReferenceEquals(_pendingClone, _placedClone)) RetireEntry(_pendingClone);
            }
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
            if (!NativeMount.Alive(GoOf(_pendingClone))) { DropClone(); return; }
            _pendingFrames++;
            if (_pendingFrames < 2) return;

            object panelT = AsTransform(_pendingPanel);
            if (panelT != null && _setParent != null)
                _setParent.Invoke(_pendingClone, new object[] { panelT, false });
            MethodInfo last = _pendingClone.GetType().GetMethod("SetAsLastSibling");
            if (last != null) last.Invoke(_pendingClone, null);
            if (panelT != null && !HasLayoutGroup(panelT) && _pendingAnchor != null
                && !PlaceUnderList(_pendingClone, _pendingAnchor))
            {
                if (_pendingFrames >= 120)
                {
                    ModPackLog.Warn("pause entry retired: native layout did not become ready");
                    DropClone();
                }
                return;
            }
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
            object clone = null;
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
                clone = Clone(templateGo);
                if (clone == null) throw new InvalidOperationException("Instantiate returned null");
                SetActive(clone, false);
                object cloneT = GetTransform(clone);
                if (cloneT == null) throw new InvalidOperationException("clone has no transform");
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
                if (menuBtn == null) throw new InvalidOperationException("clone has no MenuButton");
                object label = _buttonText.GetValue(menuBtn);
                step = "text";
                SetText(label, "联机");

                step = "click";
                object unityBtn = _buttonProp == null ? null : _buttonProp.GetValue(menuBtn, null);
                if (!BindNativeMenuClick(menuBtn)
                    && !BindClick(unityBtn, delegate { Open(); }))
                {
                    throw new InvalidOperationException("pause button click binding unavailable");
                }
                // Defer until the list is ready; layout groups own their children, while
                // hand-placed menus use a native anchor in the same parent space.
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
                if (clone != null) RetireEntry(AsTransform(clone));
                _pendingClone = _pendingPanel = _pendingAnchor = null;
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
            object go = null;
            try
            {
                if (panelT == null || _setParent == null || _buttonType == null) return false;
                go = NewGo("IFZ.ModPack.CoopButton", panelT);
                SetActive(go, false);
                object t = GetTransform(go);
                if (t == null) throw new InvalidOperationException("fallback transform unavailable");
                object img = null;
                if (_imageType != null)
                {
                    img = Add(go, _imageType);
                    if (!NativeSkin.SkinButtonImage(img))
                        SetColor(img, "color", 0.12f, 0.12f, 0.12f, 0.85f);
                    Set(img, "raycastTarget", true);
                }
                Rect(go, 0, 0, 300, 60);
                object label = Text(go, "联机", 18, 0, 0, 280, 56, "Center");
                object btn = Add(go, _buttonType);
                if (btn == null) throw new InvalidOperationException("fallback button unavailable");
                Set(btn, "targetGraphic", img);
                if (!BindClick(btn, delegate
                {
                    if (NativeMount.Alive(go) && getMember(go, "activeInHierarchy") is bool active && active) Open();
                })) throw new InvalidOperationException("fallback click binding unavailable");
                NativeButtonState.Attach(btn, img, label);
                _pendingClone = t;
                _pendingPanel = panelT;
                _pendingAnchor = LowestButton(panelT);
                _pendingFrames = 0;
                MethodInfo last = t.GetType().GetMethod("SetAsLastSibling");
                if (last != null) last.Invoke(t, null);
                ModPackLog.Info("pause menu button added: 联机 (fallback)");
                return true;
            }
            catch (Exception e)
            {
                if (go != null) RetireEntry(AsTransform(go));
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
                Set(cloneT, "anchorMin", getMember(anchorT, "anchorMin"));
                Set(cloneT, "anchorMax", getMember(anchorT, "anchorMax"));
                Set(cloneT, "pivot", getMember(anchorT, "pivot"));
                _anchoredPos.SetValue(cloneT, Vec2(ax, ny), null);
                _sizeDelta.SetValue(cloneT, getMember(anchorT, "sizeDelta") ?? Vec2(w, h), null);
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
                return false;
            }
        }

        private static void RetireEntry(object transform)
        {
            if (transform == null) return;
            object go = getMember(transform, "gameObject");
            if (!NativeMount.Alive(go)) return;
            SetActive(go, false);
            if (_setParent != null) _setParent.Invoke(transform, new object[] { null, false });
            Destroy(go);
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
            get
            {
                if (!NativeMount.Alive(_root) || !IsActive(_root)) return false;
                object active = getMember(_root, "activeInHierarchy");
                return !(active is bool) || (bool)active;
            }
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
                if (_builtForLive == live && _builtForConnecting == connecting)
                {
                    SetActive(_root, true);
                    RefreshPopupOcclusion();
                    _openClock = 0f;
                    SetSiblingLast(GetTransform(_root));
                    if (live && !connecting && _tabSig != TabSignature())
                        RebuildBody(_tabs == null || _builtTabsForHost != IsHost());
                    NetView.SetBoardOpen(_tab == SituationTab);
                    FitPanel();
                    Refresh();
                    return;
                }
                RememberChatDraft();
                Retire(_root);
                _root = null;
                _statusLabel = null;
                _chatHistoryLabel = _chatInput = null;
            }
            if (!_bound || _canvasType == null || _textType == null) return;
            ClearBodyBindings();
            _body = _tabs = _noticeLabel = null;
            _scalerTried = _raycasterTried = false;
            _builtForLive = live;
            _builtForConnecting = connecting;
            try
            {
                _root = NewGo("IFZ.ModPack.CoopPanel", null);
                _roomGroup = null;
                _roomInputSuppressed = false;
                _panelTextScale = 1f;
                // Prefer growing the game's own UI tree: parent under the live menu's
                // panelsParent, so native canvas order/scaler/raycaster apply. Only fall
                // back to a private overlay canvas when no native menu is available.
                _mountedInNative = NativeMount.Mount(GetTransform(_root), _setParent, out object mountedMenu);
                _pauseMount = mountedMenu != null && _menuType != null && _menuType.IsInstanceOfType(mountedMenu) ? mountedMenu : null;
                if (!_mountedInNative)
                {
                    object canvas = Add(_root, _canvasType);
                    SetEnum(canvas, "renderMode", "ScreenSpaceOverlay");
                    Set(canvas, "sortingOrder", 2500);
                    _roomGroup = Add(_root, ReflectionUtil.FindType("UnityEngine.CanvasGroup"));
                    EnsureScaler();
                    EnsureRaycaster();
                }
                RefreshPopupOcclusion();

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
                _panel = panel;
                Rect(panel, 0f, 0f, PanelWidth, PanelHeight);
                if (_imageType != null)
                {
                    object img = Add(panel, _imageType);
                    if (!NativeSkin.SkinPanelImage(img))
                    {
                        SetColor(img, "color", 0.106f, 0.118f, 0.129f, 0.99f);
                        Set(img, "raycastTarget", true);
                    }
                }

                Text(panel, "联机", 28, -270, 321, 224, 46, "Left");
                _roleLabel = Text(panel, "", 14, 275, 321, 214, 32, "Right");
                _statusLabel = Text(panel, "", 15, 0, 272, 764, 44, "Left");
                Rule(panel, 0f, 246f, 764f);
                Rule(panel, 0f, -280f, 764f);
                _noticeLabel = Text(panel, "", 13, -62, -300, 638, 28, "Left");
                FitPanel();

                if (connecting)
                {
                    BuildConnecting(panel);
                    Refresh(); _tabSig = TabSignature(); _openClock = 0f;
                    return;
                }
                // Single player sees a short explanation, not eight dead buttons.
                if (!live)
                {
                    Text(panel, "当前是单人游戏", 22, 0, 120, 764, 42, "Left");
                    Text(panel, "开房：在主菜单的「联机模式」创建房间，然后开新档或读取存档。",
                         16, 0, 56, 764, 48, "Left");
                    Text(panel, "加入：选择朋友的房间，游戏将自动加载房主的城市。",
                         16, 0, 4, 764, 48, "Left");
                    BuildFooter(panel);
                    Refresh();
                    _tabSig = TabSignature();
                    _openClock = 0f;
                    return;
                }

                BuildFooter(panel);
                RebuildBody(true);
                Refresh();
                _tabSig = TabSignature();
                _openClock = 0f;
            }
            catch (Exception e)
            {
                ModPackLog.Warn("coop panel build failed: " + ModPackLog.Detail(e));
                Close(); Destroy(_root); _root = null;
                NetPatches.PushNotice("联机面板暂时无法打开，请重试。", 6f);
            }
        }

        private static int _tab;
        private static bool IsHost() { return Hosting != null && Hosting(); }

        private static void BuildConnecting(object panel)
        {
            Text(panel, "正在进入房主的城市", 22, 0, 120, 764, 42, "Left");
            Text(panel, "连接房主  →  同步城市  →  确认总部", 17, 0, 62, 764, 38, "Left");
            Text(panel, "世界同步完成后即可确认自己的总部。断线重连时，客机世界会暂停，直到恢复连接。",
                15, 0, 2, 764, 60, "Left");
            Button(panel, "退出连接", -292, -336, 180, 44, delegate { ConfirmLeave(); });
            Button(panel, "返回", 318, -336, 128, 44, Close);
        }
        private const int ListPageSize = 8;
        private static readonly int[] ListPages = new int[5];
        private static string _tabSig = "";
        private static object _panel;

        private const int SituationTab = 5;
        private static readonly string[] TabNames = { "概览", "玩家", "贸易", "管理", "外交", "态势", "聊天" };
        private static readonly int[] HostTabs = { 0, 1, 4, 2, 6, 3 };
        private static readonly int[] GuestTabs = { 0, 1, 4, 2, 6, SituationTab };
        private static bool _builtTabsForHost;

        private static void BuildTabs(object panel)
        {
            _builtTabsForHost = IsHost();
            int[] ids = _builtTabsForHost ? HostTabs : GuestTabs;
            if (Array.IndexOf(ids, _tab) < 0) _tab = 0;
            Array.Clear(_tabLabels, 0, _tabLabels.Length);
            Array.Clear(_tabButtons, 0, _tabButtons.Length);
            float step = 772f / ids.Length;
            for (int i = 0; i < ids.Length; i++)
            {
                int page = ids[i];
                float x = -386f + step * (i + 0.5f);
                object label;
                _tabButtons[page] = Control(panel, TabNames[page], x, 218f, step - 8f, 36f, 15,
                    delegate { SwitchTab(page); }, false, out label);
                _tabLabels[page] = label;
            }
        }

        private static void RefreshTabs()
        {
            for (int i = 0; i < _tabLabels.Length; i++)
            {
                object label = _tabLabels[i];
                if (label == null) continue;
                SetText(label, i == _tab ? "• " + TabNames[i] : TabNames[i]);
                NativeButtonState.SetSelected(_tabButtons[i], i == _tab);
            }
        }

        private static void BuildFooter(object panel)
        {
            // 「Mod 操作」用官方 DecisionPopup 的按钮承载诱饵/地雷/维修；
            // 自建 HUD 撤掉后，这是这三个动作唯一的可达入口。
            Button(panel, "Mod 操作", -306, -336, 152, 44, WithClosedPanel(ShowModActions));
            Button(panel, "返回", 318, -336, 128, 44, Close);
        }

        private static void SwitchTab(int index)
        {
            if (_tab == index || _panel == null || Array.IndexOf(IsHost() ? HostTabs : GuestTabs, index) < 0) return;
            _tab = index;
            RebuildBody(false);
            Refresh();
        }

        private static void ClearBodyBindings()
        {
            CancelChatEdit();
            _chatHistoryLabel = _chatInput = _chatSendLabel = _sendChatButton = null;
            _chatPageLabel = _chatOlderButton = _chatNewerButton = null;
            _identityLabel = _territoryLabel = _copyButton = _roomCodeLabel = null;
            _situationLabel = _situationHeading = _situationLegend = _situationSummary = _situationFooter = null;
            _tradeStatusLabel = _warStatusLabel = _siegeStatusLabel = _eventsLabel = _objectiveLabel = null;
            _contributeButton = _sendConvoyButton = _tradeOffersLabel = null;
            _lastSituationText = null;
            Array.Clear(_tradeValues, 0, _tradeValues.Length);
        }

        private static void RebuildBody(bool navigation)
        {
            RememberChatDraft();
            ChatEditState edit = CaptureChatEdit();
            ClearBodyBindings();
            if (navigation)
            {
                Retire(_tabs);
                _tabs = NewGo("Room navigation", _panel);
                RectStretch(_tabs);
                BuildTabs(_tabs);
            }
            RefreshTabs();
            NetView.SetBoardOpen(_tab == SituationTab);
            Retire(_body);
            _body = NewGo("Room content", _panel);
            RectStretch(_body);
            BuildBody(_body);
            RestoreChatEdit(edit);
            _tabSig = TabSignature();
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
            Text(panel, "房间聊天", 18, -247, 166, 270, 32, "Left");
            _chatPageLabel = Text(panel, "", 13, 220, 166, 108, 32, "Center");
            _chatOlderButton = SmallButton(panel, "较早", 118, 166, 88, 34, delegate { StepChatPage(1); });
            _chatNewerButton = SmallButton(panel, "较新", 326, 166, 96, 34, delegate { StepChatPage(-1); });
            Rule(panel, 0, 143, 764);
            _chatHistoryLabel = Text(panel, "暂无消息", ChatFontSize, 0, -4, ChatWidth, ChatHeight, "TopLeft");
            _chatInput = ChatInputBox(panel, "输入消息", -66f, -178f, 632f);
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
            _sendChatButton = Button(panel, "发送", 326, -178, 112, 42, SendChatDraft);
            _chatSendLabel = Text(panel, _chatSendStatus, 14, 0, -225, 764, 42, "Left");
            RefreshChat();
        }

        private static object ChatInputBox(object parent, string placeholder, float x, float y, float w)
        {
            if (_inputType == null) return null;
            object go = NewGo("ChatInput", parent);
            Rect(go, x, y, w, 42f);
            object image = _imageType == null ? null : Add(go, _imageType);
            if (image != null && !NativeSkin.SkinInputImage(image))
            {
                SetColor(image, "color", 0.078f, 0.09f, 0.098f, 1f);
                Set(image, "raycastTarget", true);
            }
            object input = Add(go, _inputType);
            if (input == null) return null;
            Set(input, "characterLimit", NetChat.MaxTextLength);
            Set(input, "richText", false);
            Set(input, "restoreOriginalTextOnEscape", false);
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
                NativeSkin.SkinLabel(text);
                Set(text, "richText", false);
                Set(text, "enableWordWrapping", false);
                Align(text, "Left");
                SetEnum(text, "overflowMode", "Overflow");
                Set(text, "raycastTarget", false);
                Rect(textGo, 0f, 0f, w - 18f, 38f);
                NativeTypography.Register(text, 14f, _panelTextScale);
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
                Align(ph, "Left");
                Set(ph, "raycastTarget", false);
                SetColor(ph, "color", 0.69f, 0.71f, 0.68f, 1f);
                NativeSkin.SkinLabel(ph);
                Rect(phGo, 0f, 0f, w - 18f, 38f);
                NativeTypography.Register(ph, 14f, _panelTextScale);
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
                return p == null ? "" : ((p.GetValue(input, null) as string) ?? "");
            }
            catch (Exception) { return ""; }
        }

        private static bool SubmitChat(string line, int submission)
        {
            return Run(delegate
            {
                if (SendChat == null)
                {
                    ActionFailed = true;
                    return;
                }
                SendChat(line, submission);
            });
        }

        private static void RememberChatDraft()
        {
            if (NativeMount.Alive(_chatInput)) _chatDraft = ReadInput(_chatInput);
        }

        private static ChatEditState CaptureChatEdit()
        {
            if (_tab != 6 || !PanelOpen || DecisionPanel.InputBlocked || !NativeMount.Alive(_chatInput)) return null;
            if (_chatEdit != null && ReferenceEquals(_chatEdit.Input, _chatInput)
                && UnityEngine.Time.unscaledTime < _chatEdit.Expires) return _chatEdit;
            if (!Equals(getMember(_chatInput, "isFocused"), true)) return null;
            return new ChatEditState { Caret = Convert.ToInt32(getMember(_chatInput, "caretPosition")),
                Anchor = Convert.ToInt32(getMember(_chatInput, "selectionAnchorPosition")),
                Focus = Convert.ToInt32(getMember(_chatInput, "selectionFocusPosition")),
                Expires = UnityEngine.Time.unscaledTime + .5f };
        }

        private static void RestoreChatEdit(ChatEditState edit)
        {
            if (edit == null || _tab != 6 || !NativeMount.Alive(_chatInput)) return;
            edit.Input = _chatInput;
            _chatEdit = edit;
            _chatInput.GetType().GetMethod("ActivateInputField", Type.EmptyTypes)?.Invoke(_chatInput, null);
            TickChatEdit();
        }

        private static void TickChatEdit()
        {
            ChatEditState edit = _chatEdit;
            if (edit == null) return;
            if (_tab != 6 || !PanelOpen || DecisionPanel.InputBlocked || !ReferenceEquals(edit.Input, _chatInput)
                || !NativeMount.Alive(edit.Input) || UnityEngine.Time.unscaledTime >= edit.Expires)
            { CancelChatEdit(); return; }
            // TMP activates in LateUpdate and moves the caret; restore only after that activation.
            if (!Equals(getMember(edit.Input, "isFocused"), true)) return;
            int length = ReadInput(edit.Input).Length;
            Set(edit.Input, "caretPosition", Math.Max(0, Math.Min(length, edit.Caret)));
            Set(edit.Input, "selectionAnchorPosition", Math.Max(0, Math.Min(length, edit.Anchor)));
            Set(edit.Input, "selectionFocusPosition", Math.Max(0, Math.Min(length, edit.Focus)));
            _chatEdit = null;
        }

        private static void CancelChatEdit()
        {
            ChatEditState edit = _chatEdit;
            _chatEdit = null;
            if (edit != null) DeactivateChatInput(edit.Input);
        }

        private static void DeactivateChatInput(object input)
        {
            if (!NativeMount.Alive(input)) return;
            MethodInfo deactivate = input.GetType().GetMethod("DeactivateInputField", new[] { typeof(bool) });
            if (deactivate != null) deactivate.Invoke(input, new object[] { false });
            else input.GetType().GetMethod("DeactivateInputField", Type.EmptyTypes)?.Invoke(input, null);
        }

        public static void ClearChatDraft()
        {
            CancelChatEdit();
            _chatDraft = "";
            _chatPendingId = 0;
            _chatSubmitted = _chatSendStatus = "";
            _chatPage = 0;
            _chatReadingSnapshot = null;
            _chatReadingAnchor = -1;
            _chatReadingOffset = 0;
            SetInput(_chatInput, "");
            SetText(_chatSendLabel, "");
        }

        private static void SendChatDraft()
        {
            if (DecisionPanel.InputBlocked) return;
            ExpireChatReceipt();
            if (_chatPendingId != 0) return;
            string draft = ReadInput(_chatInput);
            string line = draft.Trim();
            if (line.Length == 0) return;
            _chatDraft = draft;
            _chatSubmitted = draft;
            _chatSubmittedAt = UnityEngine.Time.unscaledTime;
            _chatSubmission = _chatSubmission == int.MaxValue ? 1 : _chatSubmission + 1;
            _chatPendingId = _chatSubmission;
            _chatSendStatus = "消息已提交，正在等待房主确认。";
            if (!SubmitChat(line, _chatPendingId))
            {
                _chatPendingId = 0;
                _chatSendStatus = "消息未发送，草稿已保留。";
            }
            RefreshChat();
        }

        internal static void AcknowledgeChat(int submission, bool accepted, string reason)
        {
            if (submission == 0 || _chatPendingId != submission) return;
            _chatPendingId = 0;
            if (accepted && ReadInput(_chatInput) == _chatSubmitted) SetInput(_chatInput, "");
            if (accepted && _chatDraft == _chatSubmitted) _chatDraft = "";
            if (accepted) { _chatPage = 0; _chatReadingSnapshot = null; _chatReadingAnchor = -1; _chatReadingOffset = 0; }
            _chatSendStatus = accepted ? "消息已发送。" : string.IsNullOrEmpty(reason) ? "消息未发送，草稿已保留。"
                : "消息未发送：" + UiText.Clip(EscapeRichText(reason), 27f) + "。草稿已保留。";
            RefreshChat();
        }

        private static void ExpireChatReceipt()
        {
            if (_chatPendingId == 0 || UnityEngine.Time.unscaledTime - _chatSubmittedAt < 10f) return;
            _chatPendingId = 0;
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
            _situationHeading = Text(panel, "", 18, -70, 166, 624, 32, "Left");
            SmallButton(panel, "详细态势", 326, 166, 112, 34, WithClosedPanel(delegate
            {
                NetView.TacticalBoard details = Situation == null ? null : Situation();
                if (details == null || !BoardPanel.Show(details.ToString(), "战场态势详情")) ActionFailed = true;
            }));
            Rule(panel, 0, 143, 764);
            _situationLabel = Text(panel, "", 14, -240, -5, 284, 276, "Center");
            // The fixed-width grid must retain all 29 columns and 15 rows at every panel scale.
            NativeTypography.Register(_situationLabel, 14f, _panelTextScale, 12f, 14f);
            _situationLegend = Text(panel, "", 14, 159, 63, 446, 140, "TopLeft");
            _situationSummary = Text(panel, "", 14, 159, -81, 446, 124, "TopLeft");
            _situationFooter = Text(panel, "", 14, 0, -193, 764, 94, "TopLeft");
            RefreshSituation(true);
        }

        private static void RefreshSituation(bool force)
        {
            if (_situationLabel == null) return;
            NetView.TacticalBoard board = null;
            string text;
            try
            {
                board = Situation == null ? null : Situation();
                text = board == null ? "" : board.ToString();
                _situationRefreshWarned = false;
            }
            catch (Exception e)
            {
                text = "态势暂时无法刷新。请稍候，或打开联机自检。";
                if (!_situationRefreshWarned) ModPackLog.Warn("tactical view refresh failed: " + ModPackLog.Detail(e));
                _situationRefreshWarned = true;
            }
            if (text.Length == 0) text = "还没有收到战场态势。";
            if (!force && string.Equals(text, _lastSituationText, System.StringComparison.Ordinal)) return;
            _lastSituationText = text;
            SetText(_situationHeading, NativeTypography.Cap(_situationHeading,
                board == null ? "战术态势" : board.Header, 624, 32, 18));
            SetText(_situationLabel, board == null ? text : board.Map);
            SetText(_situationLegend, board == null ? "" : NativeTypography.Cap(_situationLegend, board.Legend, 446, 140, 14));
            SetText(_situationSummary, board == null ? "" : NativeTypography.Cap(_situationSummary, board.Summary, 446, 124, 14));
            SetText(_situationFooter, board == null ? "" : NativeTypography.Cap(_situationFooter, board.Footer, 764, 94, 14));
        }

        private static void BuildRoom(object panel)
        {
            bool hosting = IsHost();
            bool hasHq = HasLocalHeadquarters();
            Text(panel, "你的殖民地", 18, -174, 166, 416, 32, "Left");
            Text(panel, hosting ? "邀请好友" : "本局信息", 18, 235, 166, 294, 32, "Left");
            Rule(panel, -174, 143, 416);
            Rule(panel, 235, 143, 294);
            _identityLabel = Text(panel, "", 16, -174, 110, 416, 48, "Left");
            _territoryLabel = Text(panel, "", 14, -174, 55, 416, 54, "Left");
            if (!hosting || !hasHq)
                Button(panel, hosting ? "重建总部" : hasHq ? "迁移总部" : "选择总部", -289, 3, 186, 40, ClaimBase);
            else
                Text(panel, "本局存档由你保存。", 14, -174, 3, 416, 40, "Left");

            Text(panel, "全房任务", 17, -174, -61, 416, 32, "Left");
            Rule(panel, -174, -82, 416);
            _objectiveLabel = Text(panel, "", 15, -174, -118, 416, 52, "Left");
            _contributeButton = Button(panel, "捐赠最多 10 份", -289, -174, 186, 40, ContributeObjective);
            if (hosting)
            {
                _roomCodeLabel = Text(panel, "", 20, 235, 111, 294, 38, "Left");
                _copyButton = Button(panel, "复制邀请", 235, 61, 294, 40, CopyRoomCode);
            }
            else
            {
                string identityCode = CallText(IdentityCode, "");
                Text(panel, (identityCode.Length > 0 ? "身份核对码：" + identityCode + "\n" : "")
                    + "房主保存地图与联机进度", 14, 235, 108, 294, 42, "Left");
            }
            Button(panel, "联机自检", 235, 2, 294, 40, WithClosedPanel(ShowDiag));
            Button(panel, "查看战报", 235, -48, 294, 40, WithClosedPanel(ShowEnding));
            _eventsLabel = Text(panel, "", 14, 235, -123, 294, 94, "TopLeft");
            Button(panel, hosting ? "关闭房间" : "离开房间", 235, -222, 294, 40,
                Leave == null ? null : (Action)ConfirmLeave);
            RefreshRoom();
        }

        private static object _contributeButton;

        private static void RefreshRoom()
        {
            if (_identityLabel == null) return;
            string mine = MySeat == null ? null : MySeat();
            int count = NetPeerRegistry.ActiveCount;
            string name = mine == null ? "正在分配" : UiText.Clip(EscapeRichText(NetPeerRegistry.NameOf(mine)), 9);
            string milestone = CallText(MilestoneLine, "");
            SetText(_identityLabel, NativeTypography.Cap(_identityLabel, "你是：" + name
                + (milestone.Length > 0 ? " · " + milestone : "")
                + "\n在线 " + count + " / " + NetPeerRegistry.MaxPeers, 416, 48, 16));
            SetText(_territoryLabel, NativeTypography.Cap(_territoryLabel,
                (mine != null && NetBases.Of(mine) != null ? "总部已建立" : "尚未确认总部")
                + (mine == null ? "" : "\n" + NetRegions.Line(mine)), 416, 54, 14));
            if (_roomCodeLabel != null)
            {
                string code = CallText(RoomCode, "");
                SetText(_roomCodeLabel, code.Length == 0 ? "邀请准备中" : UiText.Clip(EscapeRichText(code), 14));
                SetControlEnabled(_copyButton, code.Length > 0 && CopyRoomCode != null);
            }
            SetText(_objectiveLabel, NativeTypography.Cap(_objectiveLabel, CallText(ObjectiveLine, "暂无全房任务"), 416, 52, 15));
            SetControlEnabled(_contributeButton, ContributeObjective != null && NetObjective.Current != null
                && NetObjective.Current.Pool < NetObjective.Current.Goal);
            SetText(_eventsLabel, NativeTypography.Cap(_eventsLabel, CallText(EndingLine, ""), 294, 94, 14));
        }

        private static Action WithClosedPanel(Action action)
        {
            return action == null ? null : (Action)delegate { if (Run(action)) Close(); };
        }

        private static void ConfirmLeave()
        {
            bool host = IsHost(), connecting = _builtForConnecting;
            string action = connecting ? "退出连接" : host ? "关闭房间" : "离开房间";
            string detail = connecting ? "当前连接将取消。"
                : host ? "关闭后，其他玩家将断开连接。请先使用游戏的保存功能保存当前进度。"
                : "将断开与房主的连接。房间中的进度由房主保存。";
            Confirm(action, detail, Leave, false);
        }

        private static void Confirm(string action, string detail, Action execute, bool backAfterAction)
        {
            if (execute == null) return;
            object room = _root;
            bool chosen = false;
            var actions = new List<KeyValuePair<string, Action>>
            {
                new KeyValuePair<string, Action>(action, delegate
                {
                    if (!ReferenceEquals(room, _root) || !NativeMount.Alive(room)) return;
                    chosen = Run(execute);
                })
            };
            if (DecisionPanel.ShowActions(detail, action, actions, delegate
            {
                if ((!chosen || backAfterAction) && ReferenceEquals(room, _root) && NativeMount.Alive(room)) Open();
            }))
                Close();
            else ShowRoomFeedback("有其他窗口正在使用，请稍后重试。");
        }

        private static List<NetPeer> ListedPeers(bool othersOnly)
        {
            IReadOnlyList<NetPeer> peers = NetPeerRegistry.Peers;
            string mine = MySeat == null ? null : MySeat();
            List<NetPeer> listed = new List<NetPeer>();
            for (int i = 0; i < peers.Count; i++)
                if (peers[i] != null && (!othersOnly || peers[i].Owner != mine))
                    listed.Add(peers[i]);
            listed.Sort(delegate(NetPeer a, NetPeer b)
            {
                if (a.Owner == b.Owner) return 0;
                if (a.Owner == mine) return -1;
                if (b.Owner == mine) return 1;
                if (a.Active != b.Active) return a.Active ? -1 : 1;
                return string.CompareOrdinal(a.Owner, b.Owner);
            });
            return listed;
        }

        private static int BuildListPager(object panel, string title, int count)
        {
            int pages = Math.Max(1, (count + ListPageSize - 1) / ListPageSize);
            int tab = _tab;
            int page = Math.Max(0, Math.Min(ListPages[tab], pages - 1));
            ListPages[tab] = page;
            Text(panel, title, 18, -172, 166, 420, 32, "Left");
            Rule(panel, 0, 143, 764);
            if (pages > 1)
            {
                SmallButton(panel, "上一页", 141, 166, 92, 34, page > 0 ? (Action)delegate
                {
                    ListPages[tab] = Math.Max(0, ListPages[tab] - 1);
                    if (tab == 4) _diplomacyOwner = null;
                    RebuildPanel();
                } : null);
                Text(panel, (page + 1) + " / " + pages, 13, 233, 166, 82, 32, "Center");
                SmallButton(panel, "下一页", 336, 166, 92, 34, page + 1 < pages ? (Action)delegate
                {
                    ListPages[tab] = Math.Min(pages - 1, ListPages[tab] + 1);
                    if (tab == 4) _diplomacyOwner = null;
                    RebuildPanel();
                } : null);
            }
            return page * ListPageSize;
        }

        private static void BuildPlayers(object panel)
        {
            List<NetPeer> peers = ListedPeers(false);
            int start = BuildListPager(panel, "玩家 · 在线 " + NetPeerRegistry.ActiveCount + " / " + NetPeerRegistry.MaxPeers, peers.Count);
            float y = 80f;
            int shown = 0;
            Func<string> seatOf = MySeat;
            string mine = seatOf == null ? null : seatOf();
            bool hosting = IsHost();
            Text(panel, "玩家", 13, -254, 118, 240, 24, "Left");
            Text(panel, "连接", 13, -67, 118, 108, 24, "Left");
            Text(panel, "关系", 13, 67, 118, 108, 24, "Left");
            for (int i = start; i < peers.Count && shown < ListPageSize; i++)
            {
                NetPeer p = peers[i];
                string who = EscapeRichText(string.IsNullOrEmpty(p.Name) ? "玩家" : p.Name);
                string role = p.Owner == mine ? "（你）" : p.Owner == "p0" ? "（房主）" : "";
                Rule(panel, 0, y - 21, 764);
                float nameBudget = 224f / Math.Max(14f, 14f / _panelTextScale) - UiText.WidthEm(role);
                string identityOwner = p.Owner;
                object identityText;
                object identityControl = Control(panel, UiText.ClipMiddle(who, nameBudget) + role, -254, y, 240, 34, 14,
                    WithClosedPanel(delegate { ShowPeerDetails(identityOwner); }), false, out identityText);
                SetName(identityControl, "Player identity");
                Align(identityText, "Left");
                Text(panel, p.Active ? "在线" : "离线", 14, -67, y, 108, 34, "Left");
                Text(panel, p.Owner == mine ? "自己" : NetPact.RelationLine(mine, p.Owner),
                    14, 67, y, 108, 34, "Left");
                if (hosting && p.Owner != mine)
                {
                    string owner = p.Owner;
                    SmallButton(panel, "移出", 232, y, 104, 34,
                        p.Active && Kick != null ? (Action)delegate
                        { Confirm("移出房间", "将 " + who + " 移出房间？", delegate { Kick(owner); }, true); } : null);
                    SmallButton(panel, "封禁", 328, y, 72, 34,
                        Ban == null ? null : (Action)delegate
                        { Confirm("封禁玩家", "禁止 " + who + " 再加入你的房间？", delegate { Ban(owner); }, true); });
                }
                y -= 42f;
                shown++;
            }
            if (shown == 0) Text(panel, "正在等待玩家名单。", 15, 0, 72, 764, 40, "Left");
        }

        private static string EscapeRichText(string text)
        {
            return text == null ? "" : text.Replace("<", "＜").Replace(">", "＞");
        }

        private static void ShowPeerDetails(string owner)
        {
            NetPeer peer = NetPeerRegistry.Of(owner);
            if (peer == null) { ActionFailed = true; ShowRoomFeedback("该玩家已不在本局名单中，请重新选择。"); return; }
            string mine = MySeat == null ? null : MySeat();
            string body = "玩家：" + peer.Name + "\n身份：" + (owner == mine ? "你" : owner == "p0" ? "房主" : "玩家")
                + "\n连接：" + (peer.Active ? "在线" : "离线")
                + "\n关系：" + (owner == mine ? "自己" : NetPact.RelationLine(mine, owner))
                + "\n" + NetRegions.Line(owner);
            if (!BoardPanel.Show(EscapeRichText(body), "玩家资料")) ActionFailed = true;
        }

        private static void BuildTrade(object panel)
        {
            Text(panel, "车队货单", 18, -169, 166, 426, 32, "Left");
            Text(panel, "在途与动态", 18, 225, 166, 314, 32, "Left");
            Rule(panel, -169, 143, 426);
            Rule(panel, 225, 143, 314);
            SelectorRow(panel, 0, "收货玩家", 112, CycleTradeTargetBack, CycleTradeTarget);
            SelectorRow(panel, 1, "运出货物", 61, CycleGiveBack, CycleGive);
            SelectorRow(panel, 2, "运出数量", 10, CycleAmountBack, CycleAmount);
            SelectorRow(panel, 3, "带回货物", -41, CycleWantBack, CycleWant);
            SelectorRow(panel, 4, "承运小队", -92, CycleEscortBack, CycleEscort);
            _sendConvoyButton = Button(panel, "提出贸易", -277, -161, 210, 44, SendConvoy);
            Button(panel, "召回车队", -56, -161, 200, 44, RecallConvoy);
            Button(panel, "查看完整货单", -169, -220, 426, 38, WithClosedPanel(ShowTradeDetails));
            Button(panel, "待确认贸易", 225, -220, 314, 38, WithClosedPanel(ShowTradeOffers));
            _tradeOffersLabel = Text(panel, "", 13, 225, -184, 314, 28, "Left");
            _tradeStatusLabel = Text(panel, "", 15, 225, 104, 314, 64, "TopLeft");
            Rule(panel, 225, 63, 314);
            _eventsLabel = Text(panel, "", 14, 225, -52, 314, 209, "TopLeft");
            RefreshTradeSelection();
        }

        private static object _sendConvoyButton, _tradeOffersLabel;

        private static void SelectorRow(object panel, int index, string label, float y,
                                        Action back, Action forward)
        {
            Text(panel, label, 14, -330, y, 104, 38, "Left");
            SmallButton(panel, "◀", -244, y, 48, 38, back);
            _tradeValues[index] = Text(panel, "—", 16, -123, y, 178, 38, "Center");
            SmallButton(panel, "▶", 1, y, 48, 38, forward);
            Rule(panel, -169, y - 24, 426);
        }

        private static void RefreshTradeSelection()
        {
            if (_tradeValues[0] == null) return;
            TradeFields values = TradeSelection == null ? null : TradeSelection();
            if (values == null) return;
            string[] text = { values.Recipient, values.Cargo, values.Amount, values.ReturnCargo, values.Escort };
            for (int i = 0; i < text.Length; i++)
            {
                float budget = Math.Min(10f, 174f / NativeTypography.FontSize(_tradeValues[i], 16f));
                SetText(_tradeValues[i], UiText.ClipMiddle(EscapeRichText(text[i]), budget));
            }
            string target = TradeTarget == null ? null : TradeTarget();
            NetPeer recipient = NetPeerRegistry.Of(target);
            SetControlEnabled(_sendConvoyButton, SendConvoy != null && recipient != null && recipient.Active);
            var offers = TradeOffers == null ? null : TradeOffers();
            int received = 0, sent = 0; string mine = MySeat == null ? null : MySeat();
            if (offers != null) foreach (var offer in offers)
                if (offer.ExpiresAt > UnityEngine.Time.unscaledTime)
                { if (offer.Target == mine) received++; else if (offer.Owner == mine) sent++; }
            SetText(_tradeOffersLabel, "待答复 " + received + " · 等待对方 " + sent);
        }

        private static void ShowTradeDetails()
        {
            TradeFields values = TradeSelection == null ? null : TradeSelection();
            if (values == null) { ActionFailed = true; ShowRoomFeedback("货单尚未准备好，请稍后重试。"); return; }
            string body = "收货玩家：" + values.Recipient + "\n运出货物：" + values.Cargo
                + "\n运出数量：" + values.Amount + "\n带回货物：" + values.ReturnCargo + "\n承运小队：" + values.Escort;
            if (!BoardPanel.Show(EscapeRichText(body), "完整贸易货单")) ActionFailed = true;
        }

        private static bool TradeDialogCurrent(int generation, string owner)
        { return generation == _tradeDialogGeneration && MySeat != null && MySeat() == owner; }

        private static void ReturnToTrade(int generation, string owner)
        {
            if (!TradeDialogCurrent(generation, owner) || !NativeMount.Alive(_root)) return;
            Open(); SwitchTab(2);
        }

        private static NetTradeConsent.OfferSnapshot FindTradeOffer(string id)
        {
            string mine = MySeat == null ? null : MySeat();
            var offers = TradeOffers == null ? null : TradeOffers();
            if (offers != null) foreach (var offer in offers)
                if (offer.Id == id && (offer.Owner == mine || offer.Target == mine)
                    && offer.ExpiresAt > UnityEngine.Time.unscaledTime) return offer;
            return null;
        }

        private static void ShowTradeOffers()
        {
            int generation = _tradeDialogGeneration; string mine = MySeat == null ? null : MySeat();
            var offers = TradeOffers == null ? null : TradeOffers();
            var actions = new List<KeyValuePair<string, Action>>(); bool chosen = false;
            if (offers != null) foreach (var offer in offers)
            {
                if (FindTradeOffer(offer.Id) == null) continue;
                string id = offer.Id; bool incoming = offer.Target == mine;
                string other = NetPeerRegistry.NameOf(incoming ? offer.Owner : offer.Target);
                actions.Add(new KeyValuePair<string, Action>((incoming ? "收到：" : "发给：") + other, delegate
                {
                    if (!TradeDialogCurrent(generation, mine)) return;
                    chosen = true; ShowTradeProposal(id);
                }));
            }
            Action back = delegate { if (!chosen) ReturnToTrade(generation, mine); };
            bool shown = actions.Count == 0
                ? DecisionPanel.ShowMessage("暂无等待答复的贸易提案。", "待确认贸易", "返回", back)
                : DecisionPanel.ShowActions("选择一份贸易提案查看货物与数量。", "待确认贸易", actions, back);
            if (!shown) { ActionFailed = true; ShowRoomFeedback("贸易提案暂时无法显示，请稍后重试。"); }
        }

        private static void ShowTradeProposal(string id)
        {
            NetTradeConsent.OfferSnapshot offer = FindTradeOffer(id);
            if (offer == null)
            {
                ReturnToTrade(_tradeDialogGeneration, MySeat == null ? null : MySeat());
                ActionFailed = true; ShowRoomFeedback("贸易提案已失效，请重新查看。"); return;
            }
            int generation = _tradeDialogGeneration; string mine = MySeat(); bool incoming = offer.Target == mine;
            string give = NetRegions.Friendly(offer.GiveResource) + " × " + offer.GiveAmount.ToString("G9", System.Globalization.CultureInfo.InvariantCulture);
            string want = offer.WantAmount == 0f ? "无需支付物资" : NetRegions.Friendly(offer.WantResource) + " × "
                + offer.WantAmount.ToString("G9", System.Globalization.CultureInfo.InvariantCulture);
            string body = "发起人：" + NetPeerRegistry.NameOf(offer.Owner) + "\n收件人：" + NetPeerRegistry.NameOf(offer.Target)
                + (incoming ? "\n你将收到：" : "\n你将送出：") + give
                + (incoming ? "\n你将支付：" : "\n对方支付：") + want
                + "\n\n接受后发件人装货出发，货物抵达时结算。任一方离线或交易条件失效，未完成交易的货物将返程。"
                + "\n剩余答复时间：" + Math.Max(0, (int)Math.Ceiling(offer.ExpiresAt - UnityEngine.Time.unscaledTime)) + " 秒";
            var actions = new List<KeyValuePair<string, Action>>();
            Action<NetTradeConsent.Decision> answer = delegate(NetTradeConsent.Decision decision)
            {
                if (!TradeDialogCurrent(generation, mine)) return;
                if (FindTradeOffer(id) == null || AnswerTrade == null)
                { ShowRoomFeedback("贸易提案已失效，未执行操作。"); return; }
                Run(delegate { AnswerTrade(id, decision); });
            };
            if (incoming)
            {
                actions.Add(new KeyValuePair<string, Action>("接受贸易", () => answer(NetTradeConsent.Decision.Accept)));
                actions.Add(new KeyValuePair<string, Action>("拒绝贸易", () => answer(NetTradeConsent.Decision.Reject)));
            }
            else actions.Add(new KeyValuePair<string, Action>("撤回提案", () => answer(NetTradeConsent.Decision.Cancel)));
            if (!DecisionPanel.ShowActions(EscapeRichText(body), "确认贸易货单", actions, () => ReturnToTrade(generation, mine)))
            {
                ReturnToTrade(generation, mine);
                ActionFailed = true; ShowRoomFeedback("贸易确认窗口暂时无法显示，请稍后重试。");
            }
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
            List<string> keys = NetAdmin.Keys();
            int start = BuildListPager(panel, "房主管理", keys.Count);
            Text(panel, "封禁名单", 15, -235, 117, 294, 30, "Left");
            float y = 79f;
            for (int i = start; i < keys.Count && i < start + ListPageSize; i++)
            {
                string key = keys[i];
                Text(panel, UiText.Clip(EscapeRichText(key), 23), 14, -216, y, 332, 30, "Left");
                SmallButton(panel, "解封", 7, y, 92, 32,
                    Unban == null ? null : (Action)delegate { if (Run(delegate { Unban(key); })) RebuildPanel(); });
                y -= 42f;
            }
            if (keys.Count == 0) Text(panel, "暂无已封禁玩家。", 14, -216, 76, 332, 36, "Left");
            Text(panel, "房间控制", 15, 227, 117, 310, 30, "Left");
            Button(panel, "模拟客机自检", 227, 73, 310, 40, WithClosedPanel(RunSelfTest));
            Text(panel, "尸潮压力 · " + NetPact.Tide.ToString("0.##") + "×",
                14, 227, 18, 310, 30, "Left");
            SmallButton(panel, "降低", 145, -23, 146, 36, TideDown == null ? null : (Action)delegate
                { if (Run(TideDown)) RebuildPanel(); });
            SmallButton(panel, "提高", 307, -23, 150, 36, TideUp == null ? null : (Action)delegate
                { if (Run(TideUp)) RebuildPanel(); });
            if (NetPeerRegistry.UnlinkedColonies().Count > 0 && RestoreLegacyColony != null)
                Button(panel, "交还离线殖民地", 227, -89, 310, 40, WithClosedPanel(RestoreLegacyColony));
            Button(panel, "查看最近自检结果", 227, -141, 310, 40,
                NetSelfTest.LastResult != null && !NetSelfTest.Running
                    ? WithClosedPanel(NetPatches.ShowSelfTestResult) : null);
        }

        private static string _diplomacyOwner;

        private static void BuildRelations(object panel)
        {
            string mine = MySeat == null ? null : MySeat();
            List<NetPeer> peers = ListedPeers(true);
            int selectedIndex = peers.FindIndex(peer => peer.Owner == _diplomacyOwner);
            if (selectedIndex >= 0) ListPages[4] = selectedIndex / ListPageSize;
            int start = BuildListPager(panel, "外交", peers.Count);
            float y = 112f;
            int end = Math.Min(start + ListPageSize, peers.Count);
            NetPeer selected = null;
            for (int i = start; i < end; i++)
                if (peers[i].Owner == _diplomacyOwner) { selected = peers[i]; break; }
            if (selected == null && start < end) selected = peers[start];
            _diplomacyOwner = selected == null ? null : selected.Owner;
            for (int i = start; i < peers.Count && i < start + ListPageSize; i++)
            {
                NetPeer peer = peers[i];
                bool picked = peer == selected;
                string prefix = picked ? "• " : "", suffix = peer.Active ? "" : "（离线）";
                float nameBudget = 264f / Math.Max(14f, 14f / _panelTextScale) - UiText.WidthEm(prefix + suffix);
                string label = prefix + UiText.ClipMiddle(EscapeRichText(peer.Name), Math.Min(12f, nameBudget)) + suffix;
                Control(panel, label, -240, y, 280, 36, 14,
                    delegate { if (!picked) { _diplomacyOwner = peer.Owner; RebuildPanel(); } }, picked);
                y -= 42;
            }
            if (selected == null)
            {
                Text(panel, "有其他玩家加入后，即可从这里发出结盟邀请或交易。", 15, 0, 77, 764, 50, "Left");
                return;
            }
            string target = selected.Owner, fullName = EscapeRichText(selected.Name), name = UiText.ClipMiddle(fullName, 15);
            bool allied = NetPact.AreAllied(mine, target), fighting = NetPact.CanFight(mine, target);
            bool incoming = NetPact.HasAllianceOffer(target, mine), outgoing = NetPact.HasAllianceOffer(mine, target);
            Text(panel, name, 20, 83, 114, 318, 40, "Left");
            SmallButton(panel, "玩家资料", 318, 114, 128, 36,
                WithClosedPanel(delegate { ShowPeerDetails(target); }));
            Text(panel, NetPact.RelationLine(mine, target) + (incoming ? " · 收到同盟邀请" : outgoing ? " · 等待同盟确认" : "")
                + (selected.Active ? "" : " · 对方离线"), 14, 151, 76, 454, 30, "Left");
            Action alliance = null;
            string allianceLabel = allied ? "退出同盟" : incoming ? "接受同盟" : outgoing ? "已发出邀请" : "邀请结盟";
            if (allied) alliance = LeaveAlliance == null ? null : (Action)delegate
                { Confirm("退出同盟", "你将退出当前同盟，结束共同防御关系。", LeaveAlliance, true); };
            else if (selected.Active && !fighting && incoming && AcceptAlliance != null)
                alliance = delegate { AcceptAlliance(target); };
            else if (selected.Active && !fighting && !outgoing && OfferAlliance != null)
                alliance = delegate { OfferAlliance(target); };
            Button(panel, allianceLabel, 35, 25, 220, 42, alliance);
            Button(panel, "打开贸易货单", 268, 25, 220, 42,
                selected.Active && SelectTradeTarget != null ? (Action)delegate
                { if (Run(delegate { SelectTradeTarget(target); })) SwitchTab(2); } : null);
            bool makePeace = fighting;
            string war = makePeace ? "停战" : "宣战";
            Button(panel, war, 35, -26, 220, 40, !allied && (selected.Active || makePeace) && SetTruceWith != null
                ? (Action)delegate
                {
                    Confirm(war, (makePeace ? "确认与 " : "确认向 ") + fullName + " " + war + "？",
                        delegate { SetTruceWith(target, makePeace); }, true);
                } : null);
            if (target == "p0" && selected.Active)
            {
                SmallButton(panel, "赠粮 ×10", 217, -26, 100, 36, GiftFood);
                SmallButton(panel, "赠弹 ×10", 327, -26, 100, 36, GiftAmmo);
            }
            Rule(panel, 151, -60, 454);
            _siegeStatusLabel = Text(panel, "", 14, 151, -100, 454, 62, "TopLeft");
            _warStatusLabel = Text(panel, "", 14, 151, -163, 454, 58, "TopLeft");
            bool anyWar = peers.Exists(delegate(NetPeer p) { return NetPact.CanFight(mine, p.Owner); });
            if (anyWar)
            {
                SmallButton(panel, "攻击最近敌队", 35, -224, 220, 40, AttackNearest);
                SmallButton(panel, "掠夺最近敌方基地", 268, -224, 220, 40, RaidNearest);
            }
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
            SetText(_roleLabel, _builtForConnecting ? "连接房间" : !_builtForLive ? "单人游戏" : IsHost() ? "房主" : "客机");
            RefreshLine(_statusLabel, StatusLine, 15, 44f, 764f, "未连接");
            RefreshFeedback();
            if (!_builtForLive || _builtForConnecting) return;
            if (_tab == 0) RefreshRoom();
            else if (_tab == 2)
            {
                RefreshTradeSelection();
                RefreshLine(_tradeStatusLabel, TradeStatus, 15, 64f, 314f, "暂无车队");
                RefreshLine(_eventsLabel, () => NetEvents.Lines(5), 14, 209f, 314f);
            }
            else if (_tab == 4)
            {
                RefreshLine(_warStatusLabel, ScoreLine, 14, 58f, 454f);
                RefreshLine(_siegeStatusLabel, NetWarSiegeLine, 14, 62f, 454f);
            }
            else if (_tab == 6) RefreshChat();
        }

        private static string CallText(Func<string> source, string fallback)
        {
            try { string value = source == null ? null : source(); return string.IsNullOrEmpty(value) ? fallback : value; }
            catch (Exception) { return fallback; }
        }

        private static void RefreshLine(object label, Func<string> source, int size, float height, float width, string fallback = "")
        {
            if (label != null) SetText(label, NativeTypography.Cap(label, CallText(source, fallback), width, height, size));
        }

        internal static void ShowRoomFeedback(string message, float seconds = 6f)
        {
            _feedbackRevision++;
            _roomFeedback = message ?? "";
            _roomFeedbackUntil = UnityEngine.Time.unscaledTime + Math.Max(1f, seconds);
            RefreshFeedback();
        }

        private static void RefreshFeedback()
        {
            SetText(_noticeLabel, UnityEngine.Time.unscaledTime < _roomFeedbackUntil
                ? UiText.Clip(EscapeRichText(_roomFeedback), 46f) : "");
        }

        private static void RefreshChat()
        {
            ExpireChatReceipt();
            SetText(_chatSendLabel, _chatSendStatus);
            SetControlEnabled(_sendChatButton, SendChat != null && _chatPendingId == 0 && _chatInput != null);
            if (_chatHistoryLabel == null) return;
            try
            {
                Func<IReadOnlyList<string>> history = ChatHistory;
                IReadOnlyList<string> lines = history == null ? null : history();
                if (_chatReadingSnapshot != null || _chatPage > 0)
                {
                    if (_chatReadingSnapshot == null && lines != null) _chatReadingSnapshot = new List<string>(lines);
                    if (_chatReadingSnapshot != null) lines = _chatReadingSnapshot;
                }
                else _chatReadingSnapshot = null;
                float font = NativeTypography.FontSize(_chatHistoryLabel, ChatFontSize);
                List<ChatPage> pages = MeasureChatPages(lines, font);
                _chatPageCount = Math.Max(1, pages.Count);
                if (_chatReadingSnapshot != null && _chatReadingAnchor >= 0)
                    for (int i = 0; i < pages.Count; i++)
                        if (pages[i].Message < _chatReadingAnchor || (pages[i].Message == _chatReadingAnchor
                            && pages[i].Offset <= _chatReadingOffset)) { _chatPage = i; break; }
                _chatPage = Math.Max(0, Math.Min(_chatPage, _chatPageCount - 1));
                if (_chatReadingSnapshot != null && _chatReadingAnchor < 0 && pages.Count > 0)
                {
                    _chatReadingAnchor = pages[_chatPage].Message;
                    _chatReadingOffset = pages[_chatPage].Offset;
                }
                string body = pages.Count == 0 ? "" : pages[_chatPage].Body;
                SetText(_chatHistoryLabel, body.Length == 0 ? "暂无消息" : body);
                SetText(_chatPageLabel, (_chatPage + 1) + "/" + _chatPageCount + (_chatReadingSnapshot != null ? " · 历史" : " · 最新"));
                SetControlEnabled(_chatOlderButton, _chatPage + 1 < _chatPageCount);
                SetControlEnabled(_chatNewerButton, _chatReadingSnapshot != null);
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

        private static List<ChatPage> MeasureChatPages(IReadOnlyList<string> lines, float font)
        {
            var fragments = new List<ChatPage>();
            if (lines != null)
                for (int i = 0; i < lines.Count; i++)
                {
                    string text = lines[i] ?? "";
                    if (NativeTypography.Fits(_chatHistoryLabel, text, ChatWidth, ChatHeight, font))
                    {
                        fragments.Add(new ChatPage { Body = text, Message = i });
                        continue;
                    }
                    // Only a single oversized message is split, at complete text
                    // elements. Its offsets keep the same passage visible on resize.
                    int[] elements = System.Globalization.StringInfo.ParseCombiningCharacters(text);
                    for (int start = 0; start < elements.Length;)
                    {
                        int low = start + 1, high = elements.Length, end = start + 1;
                        while (low <= high)
                        {
                            int mid = low + (high - low) / 2;
                            int limit = mid == elements.Length ? text.Length : elements[mid];
                            string part = text.Substring(elements[start], limit - elements[start]);
                            if (NativeTypography.Fits(_chatHistoryLabel, part, ChatWidth, ChatHeight, font))
                            { end = mid; low = mid + 1; }
                            else high = mid - 1;
                        }
                        int until = end == elements.Length ? text.Length : elements[end];
                        fragments.Add(new ChatPage { Body = text.Substring(elements[start], until - elements[start]),
                            Message = i, Offset = elements[start] });
                        start = end;
                    }
                }

            var pages = new List<ChatPage>();
            ChatPage current = null;
            for (int i = fragments.Count - 1; i >= 0; i--)
            {
                ChatPage next = fragments[i];
                string combined = next.Body + (current == null ? ""
                    : (next.Message == current.Message ? "" : "\n") + current.Body);
                if (current != null && !NativeTypography.Fits(_chatHistoryLabel, combined, ChatWidth, ChatHeight, font))
                { pages.Add(current); current = null; }
                current = new ChatPage { Body = current == null ? next.Body : combined, Message = next.Message, Offset = next.Offset };
            }
            if (current != null) pages.Add(current);
            return pages;
        }

        private static void StepChatPage(int direction)
        {
            _chatPage = Math.Max(0, Math.Min(_chatPage + direction, _chatPageCount - 1));
            _chatReadingAnchor = -1;
            _chatReadingOffset = 0;
            if (_chatPage == 0 && direction < 0) _chatReadingSnapshot = null;
            RefreshChat();
        }

        private static void SetControlEnabled(object go, bool enabled)
        {
            if (!NativeMount.Alive(go) || _buttonType == null) return;
            MethodInfo get = go.GetType().GetMethod("GetComponent", new[] { typeof(Type) });
            if (get != null) NativeButtonState.SetEnabled(get.Invoke(go, new object[] { _buttonType }), enabled);
        }

        private static bool HasLocalHeadquarters()
        {
            string mine = MySeat == null ? null : MySeat();
            return mine != null && NetBases.Of(mine) != null;
        }

        public static void Close()
        {
            RememberChatDraft();
            CancelChatEdit();
            NetView.SetBoardOpen(false);
            if (_root == null) return;
            SetActive(_root, false);
        }

        private static void TickInput()
        {
            RefreshPopupOcclusion();
            TickChatEdit();
            if (DecisionPanel.InputBlocked)
            {
                if (PanelOpen && Equals(getMember(_chatInput, "isFocused"), true))
                {
                    RememberChatDraft();
                    DeactivateChatInput(_chatInput);
                }
                return;
            }
            if (!PanelOpen
                || (_mountedInNative && (_pauseMount != null ? _nativeEscapeHook : _titleEscapeHook))) return;
            _openClock += UnityEngine.Time.unscaledDeltaTime;
            if (_openClock < 0.2f) return;
            try
            {
                if (UnityEngine.Input.GetKeyDown(UnityEngine.KeyCode.Escape)) Close();
            }
            catch (Exception) { }
        }

        private static void RefreshPopupOcclusion()
        {
            if (_mountedInNative || _roomGroup == null) return;
            bool blocked = DecisionPanel.InputBlocked;
            if (blocked == _roomInputSuppressed) return;
            _roomInputSuppressed = blocked;
            Set(_roomGroup, "alpha", blocked ? 0f : 1f);
            Set(_roomGroup, "interactable", !blocked);
            Set(_roomGroup, "blocksRaycasts", !blocked);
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
            NativeSkin.SkinLabel(txt);
            SetEnum(txt, "overflowMode", "Ellipsis");
            Set(txt, "raycastTarget", false);
            if (align != null) Align(txt, align);
            Rect(go, x, y, w, h);
            NativeTypography.Register(txt, size, _panelTextScale);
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

        private static void Rule(object parent, float x, float y, float width)
        {
            if (_imageType == null) return;
            object go = NewGo("Divider", parent);
            Rect(go, x, y, width, 1f);
            object image = Add(go, _imageType);
            SetColor(image, "color", 0.58f, 0.58f, 0.53f, 0.28f);
            Set(image, "raycastTarget", false);
        }

        private static void Retire(object go)
        {
            if (!NativeMount.Alive(go)) return;
            SetActive(go, false);
            Destroy(go);
        }

        private static void FitPanel()
        {
            if (!NativeMount.Alive(_root) || !NativeMount.Alive(_panel)) return;
            object rect = getMember(GetTransform(_root), "rect");
            float width = Comp(rect, "width"), height = Comp(rect, "height");
            if (width <= 0f || height <= 0f) return; // Canvas may not have laid out this frame.
            float scale = Math.Min(1f, Math.Min(width / (PanelWidth + 32f), height / (PanelHeight + 32f)));
            object transform = GetTransform(_panel);
            object current = getMember(transform, "localScale");
            if (current == null || Math.Abs(Comp(current, "x") - scale) > 0.0001f)
                Set(transform, "localScale", new UnityEngine.Vector3(scale, scale, 1f));
            if (Math.Abs(_panelTextScale - scale) > .0001f)
            {
                _panelTextScale = scale;
                NativeTypography.Apply(_root, _textType, scale, _buttonType);
                if (NativeMount.Alive(_body) && _builtForLive && !_builtForConnecting) RebuildBody(false);
                Refresh();
            }
        }

        private static object SmallButton(object parent, string label, float x, float y,
                                          float w, float h, Action onClick)
        {
            return Control(parent, label, x, y, w, h, 13, onClick);
        }

        private static object Button(object parent, string label, float x, float y,
                                     float w, float h, Action onClick)
        {
            return Control(parent, label, x, y, w, h, 15, onClick);
        }

        private static object Control(object parent, string label, float x, float y,
                                      float w, float h, int size, Action onClick, bool selected = false)
        {
            object text;
            return Control(parent, label, x, y, w, h, size, onClick, selected, out text);
        }

        private static object Control(object parent, string label, float x, float y,
                                      float w, float h, int size, Action onClick, bool selected, out object text)
        {
            object go = NewGo("Button", parent);
            Rect(go, x, y, w, h);
            object image = null;
            if (_imageType != null)
            {
                image = Add(go, _imageType);
                if (!NativeSkin.SkinButtonImage(image))
                {
                    SetColor(image, "color", 0.24f, 0.26f, 0.25f, 1f);
                    Set(image, "raycastTarget", true);
                }
            }
            object txt = text = Text(go, label, size, 0, 0, w - 12f, h - 4f, "Center");
            object btn = Add(go, _buttonType);
            if (btn != null)
            {
                Set(btn, "targetGraphic", image);
                bool wired = onClick != null && BindClick(btn, delegate
                {
                    if (!NativeMount.Alive(go) || getMember(go, "activeInHierarchy") is bool active && !active) return;
                    int revision = _feedbackRevision;
                    if (!Run(onClick) && revision == _feedbackRevision) ShowRoomFeedback("操作未提交，请重试。");
                });
                Set(btn, "interactable", wired);
                // Dense rows are 42 units apart; leave a gap instead of expanding hit areas into a neighbour.
                NativeTypography.RegisterControl(btn, h, _panelTextScale, Math.Max(h, 40f));
                NativeButtonState.Attach(btn, image, txt, selected);
            }
            return go;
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
            bool connecting = ConnectionPending != null && ConnectionPending();
            if (_builtForLive != IsSessionLive() || _builtForConnecting != connecting)
            {
                Open();
                return;
            }
            if (NetView.BoardRefreshDue(dt)) RefreshSituation(false);
            _refreshClock += dt;
            if (_refreshClock < 1f) return;
            _refreshClock = 0f;
            FitPanel();
            if (_builtForLive && !_builtForConnecting && TabSignature() != _tabSig)
            {
                RebuildPanel();
                return;
            }
            Refresh();
        }

        private static string TabSignature()
        {
            var s = new StringBuilder();
            s.Append(IsHost()).Append('|').Append(_tab);
            string mine = MySeat == null ? null : MySeat();
            SignaturePart(s, mine);
            if (_tab == 0) s.Append('|').Append(HasLocalHeadquarters());
            if (_tab == 1 || _tab == 4)
            {
                IReadOnlyList<NetPeer> peers = NetPeerRegistry.Peers;
                for (int i = 0; i < peers.Count; i++)
                {
                    NetPeer peer = peers[i];
                    if (peer == null) continue;
                    SignaturePart(s, peer.Owner);
                    SignaturePart(s, peer.Name);
                    s.Append('|').Append(peer.Active);
                    SignaturePart(s, NetPact.RelationLine(mine, peer.Owner));
                    if (_tab == 4)
                        s.Append('|').Append(NetPact.HasAllianceOffer(mine, peer.Owner))
                            .Append('|').Append(NetPact.HasAllianceOffer(peer.Owner, mine));
                }
            }
            if (_tab == 3)
            {
                List<string> keys = NetAdmin.Keys();
                for (int i = 0; i < keys.Count; i++) SignaturePart(s, keys[i]);
                SignaturePart(s, NetAdmin.Line());
                s.Append('|').Append(NetPeerRegistry.UnlinkedColonies().Count);
                s.Append('|').Append(NetSelfTest.LastResult != null && !NetSelfTest.Running);
            }
            return s.ToString();
        }

        private static void SignaturePart(StringBuilder signature, string value)
        {
            if (value == null) signature.Append("|-1:");
            else signature.Append('|').Append(value.Length).Append(':').Append(value);
        }

        private static void RebuildPanel()
        {
            if (!PanelOpen || !_builtForLive || _builtForConnecting) return;
            RebuildBody(_tabs == null || _builtTabsForHost != IsHost());
            Refresh();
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
