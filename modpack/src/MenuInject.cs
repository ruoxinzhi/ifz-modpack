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
    /// Uses the title menu's hidden row for multiplayer. Builds a separate entry only
    /// when the game has no available slot.
    /// </summary>
    public static partial class MenuInject
    {
        private const string HarmonyId = "ifz.modpack.menu";
        private static readonly Harmony Harmony = new Harmony(HarmonyId);
        private static bool _applied;
        private static float _menuAwakeAt;
        private static object _titleMenu;
        private static TitleEntry _titleEntry;

        private static Type _menuType, _menuButtonType, _goType;
        private static Type _imageType, _textType, _inputType, _buttonType, _transformType;
        private static FieldInfo _sourceButton, _menuPanel, _buttonText;
        private static FieldInfo _exitButton;   // the last row of the button column
        private static MethodInfo _showPanel;
        private static MethodInfo _addComponent, _setParent;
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
                _showPanel = _menuType.GetMethod("ShowPanel",
                    BindingFlags.Public | BindingFlags.Instance);
                if (_sourceButton == null || _menuPanel == null || _buttonText == null)
                {
                    ModPackLog.Warn("menu inject skipped: button spine incomplete");
                    return false;
                }

                _imageType = ReflectionUtil.FindType("UnityEngine.UI.Image");
                _textType = ReflectionUtil.FindType("TMPro.TextMeshProUGUI");
                _inputType = ReflectionUtil.FindType("TMPro.TMP_InputField");
                _buttonType = ReflectionUtil.FindType("UnityEngine.UI.Button");
                _addComponent = _goType.GetMethod("AddComponent", new Type[] { typeof(Type) });
                _goTransformProp = _goType.GetProperty("transform",
                    BindingFlags.Public | BindingFlags.Instance);
                if (_addComponent == null || _goTransformProp == null) return false;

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
                return _setParent != null && _sizeDelta != null && _imageType != null
                    && _textType != null && _buttonType != null && _inputType != null;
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

        public static int Apply(bool enabled)
        {
            // A network toggle can reload the mod in the middle of a lobby click.
            // The active menu and its hooks do not depend on the network settings.
            if (enabled && _applied && NativeMount.Alive(_titleMenu) && PanelOpen) return 1;
            RemoveAll();
            if (!enabled) { ModPackLog.Info("menu inject skipped: multiplayer disabled"); return 0; }
            if (!Bind()) return 0;
            int applied = 0;
            try
            {
                if (_showPanel != null)
                {
                    Harmony.Patch(_showPanel, null,
                        new HarmonyMethod(typeof(MenuInject)
                            .GetMethod("ShowPanelPostfix", BindingFlags.Public | BindingFlags.Static)));
                    applied++;
                }
                else
                {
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
            RetireTitleLobby();
            ReleaseTitleEntry();
            DropOwnedEntry();
            _fontAsset = null;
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
                    ShowPanelPostfix(menu);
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

        public static void ShowPanelPostfix(object __instance)
        {
            try
            {
                if (!ReferenceEquals(_titleMenu, __instance))
                {
                    RetireTitleLobby();
                    ReleaseTitleEntry();
                    DropOwnedEntry();
                    _titleMenu = __instance;
                    _menuAwakeAt = UnityEngine.Time.unscaledTime;
                }
                else if (_menuAwakeAt <= 0f) _menuAwakeAt = UnityEngine.Time.unscaledTime;
                RefreshTitlePopup();
                NativeMount.Remember(__instance);
                NativeSkin.Ensure(__instance);
                CancelTitleNewGame();
                if (UseHiddenTitleEntry(__instance)) DropOwnedEntry();
                else AddButton(__instance);
            }
            catch (Exception e)
            {
                ModPackLog.Warn("menu entry failed: " + ModPackLog.Detail(e));
            }
        }

        // MenuCanvas.ShowPanel hides this row on every return from city selection.
        // Appending another row to the bottom of MenuButtonsList can put it off screen.
        private static bool UseHiddenTitleEntry(object menu)
        {
            try
            {
                object button = GameBridge.Member(menu, "bugReportBtn");
                if (_titleEntry != null)
                {
                    if (ReferenceEquals(_titleEntry.Button, button))
                    {
                        if (!_titleEntry.OwnsClick()) return false;
                        _titleEntry.Reveal();
                        return true;
                    }
                    ReleaseTitleEntry();
                }
                if (!NativeMount.Alive(button) || ReferenceEquals(button, _sourceButton.GetValue(menu))
                    || ReferenceEquals(button, _exitButton?.GetValue(menu))
                    || ReferenceEquals(button, GameBridge.Member(menu, "newGameBtn"))) return false;
                object go = GoOf(button);
                if (!NativeMount.Alive(go) || !Equals(Get(go, "activeSelf"), false)) return false;
                object label = _buttonText.GetValue(button);
                FieldInfo click = GameBridge.Field(button.GetType(), "_onClickListener");
                if (!NativeMount.Alive(label) || !(click?.GetValue(button) is Delegate original)) return false;
                _titleEntry = new TitleEntry(button, go, label, click, original);
                _titleEntry.Bind();
                ModPackLog.Info("menu button taken over: 联机模式 (hidden bugReportBtn)");
                return true;
            }
            catch (Exception e)
            {
                ReleaseTitleEntry();
                ModPackLog.Warn("native title entry unavailable: " + ModPackLog.Detail(e));
                return false;
            }
        }

        private static void ReleaseTitleEntry()
        {
            var entry = _titleEntry;
            _titleEntry = null;
            if (entry == null) return;
            try { entry.Restore(); }
            catch (Exception e) { ModPackLog.Warn("menu button restore failed: " + ModPackLog.Detail(e)); }
        }

        private sealed class TitleEntry
        {
            internal readonly object Button;
            private readonly object _go, _label;
            private readonly FieldInfo _click;
            private readonly Delegate _original, _handler;
            private string _caption;
            private EventInfo _language;
            private Delegate _refresh;

            internal TitleEntry(object button, object go, object label, FieldInfo click, Delegate original)
            {
                Button = button;
                _go = go;
                _label = label;
                _click = click;
                _original = original;
                _handler = Delegate.CreateDelegate(click.FieldType, this,
                    typeof(TitleEntry).GetMethod(nameof(Press), BindingFlags.Instance | BindingFlags.NonPublic));
                _caption = Get(label, "text") as string;
            }

            internal bool OwnsClick()
            {
                return NativeMount.Alive(Button) && ReferenceEquals(_click.GetValue(Button), _handler);
            }

            internal void Bind()
            {
                // AddClickListener would register OnButtonClicked a second time.
                _click.SetValue(Button, _handler);
                Reveal();
                BorrowFont(_label);
                _language = ReflectionUtil.FindType("Language.LEManager")?.GetEvent("OnLanguageChanged");
                if (_language == null) return;
                _refresh = Delegate.CreateDelegate(_language.EventHandlerType, this, nameof(Translate));
                _language.AddEventHandler(null, _refresh);
            }

            internal void Reveal()
            {
                SetActive(_go, true);
                // Activating the prefab can run StaticTranslateText.Awake synchronously.
                Translate();
                if (!Equals(Get(_go, "activeSelf"), true) || !Equals(Get(_label, "text"), "联机模式"))
                    throw new InvalidOperationException("title row did not activate");
            }

            private void Translate()
            {
                if (!OwnsClick() || !NativeMount.Alive(_label)) return;
                string caption = Get(_label, "text") as string;
                if (caption == "联机模式") return;
                _caption = caption;
                SetText(_label, "联机模式");
            }

            private void Press(object pointer)
            {
                if (!ReferenceEquals(_titleEntry, this) || !OwnsClick() || !ActiveGo(_go)) return;
                GameBridge.Method(Button.GetType(), "ForceUnhighlight", 0)?.Invoke(Button, null);
                if (!TitleNativePopup() && !PanelOpen) OnMultiplayerClicked(pointer);
            }

            internal void Restore()
            {
                if (_refresh != null) _language.RemoveEventHandler(null, _refresh);
                if (!OwnsClick()) return;
                _click.SetValue(Button, _original);
                SetActive(_go, false);
                if (NativeMount.Alive(_label)) SetText(_label, _caption ?? "");
            }
        }

        public static void OnCoopClick(object unused)
        {
            // A game or pending session owns the room controls until the player returns.
            if (ModPackRunner.GameStarted()) { NetMenus.Open(); return; }
            if (NetPatches.ConnectionPending) { NetMenus.Open(); return; }
            Show();
        }

        public static void AwakePostfix(object __instance)
        {
            ShowPanelPostfix(__instance);
        }

        private static void AddButton(object menu)
        {
            if (menu == null) return;
            object template = _sourceButton.GetValue(menu) ?? _exitButton?.GetValue(menu);
            object templateT = AsTransform(GoOf(template));
            object panel = _menuPanel.GetValue(menu);
            object listT = GetParent(templateT) ?? AsTransform(panel);
            if (listT == null || HasInjectedButton(listT)) return;
            DropOwnedEntry();
            if (templateT == null) { AddFallback(listT); return; }
            object label = template == null ? null : _buttonText.GetValue(template);
            BorrowFont(label);
            NativeSkin.Capture(menu);
            object exitT = AsTransform(GoOf(_exitButton?.GetValue(menu)));
            object anchor = ReferenceEquals(GetParent(exitT), listT) ? exitT : LowestButton(listT) ?? templateT;
            CreateEntry(listT, templateT, label, anchor);
        }

        /// <summary>1 = placed, 0 = wait (layout not ready), -1 = anchor unusable.</summary>
        private static int PlaceUnderList(object cloneT, object panelT)
        {
            try
            {
                if (cloneT == null || panelT == null) return 0;
                if (_anchoredPos == null || _sizeDelta == null) return -1;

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

        private static bool AddFallback(object panelT)
        {
            object anchor = LowestButton(panelT);
            return CreateEntry(panelT, anchor, null, anchor);
        }

        // MenuPanelsHandler keeps references to every MenuButton found at Awake. A visual
        // copy with its own Button is safe to remove even if that handler outlives the mod.
        private static bool CreateEntry(object panelT, object templateT, object templateLabel, object anchor)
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
                if (t == null || _setParent == null) throw new InvalidOperationException("entry transform unavailable");
                NativeMenuEntry.Size(go, templateT, out float width, out float height);
                Rect(go, 0f, 0f, width, height);
                object img = Add(go, _imageType);
                if (!NativeSkin.SkinButtonImage(img)) SetColor(img, "color", 0.12f, 0.12f, 0.12f, 0.85f);
                Set(img, "raycastTarget", true);
                int size = (int)Math.Min((width - 20f) / 4f, Math.Min(height * .6f, NativeTypography.FontSize(templateLabel, 18)));
                object label = Text(go, "联机模式", size, 0, 0, width - 20f, height - 4f, "Center");
                object btn = Add(go, _buttonType);
                if (btn == null || img == null || label == null) throw new InvalidOperationException("entry button unavailable");
                Set(btn, "targetGraphic", img);
                if (!BindClick(btn, delegate
                {
                    if (ReferenceEquals(_placedClone, t) && ActiveGo(go) && !TitleNativePopup() && !PanelOpen)
                        OnMultiplayerClicked(null);
                }))
                    throw new InvalidOperationException("entry click binding unavailable");
                NativeButtonState.AttachMenu(btn, img, label);
                _pendingClone = t;
                _pendingPanel = panelT;
                _pendingAnchor = anchor;
                _pendingFrames = 0;
                return true;
            }
            catch (Exception e)
            {
                if (go != null) RetireEntry(AsTransform(go));
                ModPackLog.Warn("menu entry failed: " + ModPackLog.Detail(e));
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
            if (_root != null && !NativeMount.Alive(_root)) RetireTitleLobby();
            if (_root != null) { RevealTitleLobby(); return; }
            if (_textType == null) return;
            try
            {
                _root = _addComponent == null ? null : NewRectGo("IFZ.ModPack.NetMenu", null);
                _titleTextScale = 1f;
                if (_root == null) return;
                if (NativeMount.Alive(_titleMenu))
                {
                    NativeMount.Remember(_titleMenu);
                    NativeSkin.Ensure(_titleMenu);
                }
                if (!NativeMount.Mount(GetTransform(_root), _setParent, out object owner))
                {
                    RetireTitleLobby();
                    ModPackLog.Warn("title lobby: native menu unavailable");
                    DecisionPanel.ShowMessage("主菜单尚未就绪，请稍后重新打开联机大厅。", "联机大厅", "返回", null);
                    return;
                }
                if (NativeMount.Alive(NativeSkin.FindMember(owner, "settingsBtn"))) NativeSkin.Ensure(owner);
                RectStretch(_root);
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
                RetireTitleLobby();
                ModPackLog.Warn("net panel build failed: " + ModPackLog.Detail(e));
            }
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
            if (NativeMount.Alive(_root)) SetActive(_root, false);
            SyncTitleScan(false);
        }

        private static void RetireTitleLobby()
        {
            object root = _root;
            _root = _titleGroup = _titlePanel = null;
            _sections = _titleTabButtons = null;
            _roomRows = null;
            _ipField = _portField = _roomField = _playerNameField = _roomCodeText = null;
            _searchField = _searchStatus = _searchButton = _status = _roomPageText = _previousRooms = _nextRooms = null;
            _lanPanel = _lanState = _lanName = _lanDetails = _lanCount = _lanJoin = _lanJoinText = _previousLan = _nextLan = null;
            _portRow = _portLabel = _portError = _hostAdvancedText = _titleErrorFocus = null;
            CancelTitleSearch();
            SyncTitleScan(false);
            if (!NativeMount.Alive(root)) return;
            SetActive(root, false);
            DestroyTitleRoot(root);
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
        // Regression seam: tests that need to prove a whole lobby journey must pin
        // the complete directory list. Production never writes this field.
        private static List<string> _lobbyUrlOverride = null;

        public static List<string> LobbyUrls()
        {
            if (_lobbyUrlOverride != null)
                return new List<string>(_lobbyUrlOverride);
            List<string> list = new List<string>();
            List<string> mine = CustomLobbyUrls();
            for (int i = 0; i < mine.Count; i++)
                if (!list.Contains(mine[i])) list.Add(mine[i]);
            List<string> cloudflare = NetLobby.CloudflareUrls();
            for (int i = 0; i < cloudflare.Count; i++)
                if (!list.Contains(cloudflare[i])) list.Add(cloudflare[i]);

            string configPath = NetMenuConfig.ConfigPath(EmbeddedResources.GameRoot());
            List<string> shared = NetServers.Resolve(NetServers.CachePath(configPath));
            for (int i = 0; i < shared.Count; i++)
                if (!list.Contains(shared[i])) list.Add(shared[i]);
            return list;
        }

        public static List<string> TelemetryUrls()
        {
            List<string> list = LobbyUrls();
            list.RemoveAll(NetLobby.IsCloudflareUrl);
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

        private static bool StartAvailableTitleSearchWorkersLocked()
        {
            TitleLobbySearch search = _lobbySearch;
            bool startFailed = false;
            while (search != null && search.Workers < 3 && search.Next < search.Urls.Count
                   && _lobbySearchWorkers < 3)
            {
                search.Workers++;
                _lobbySearchWorkers++;
                TitleLobbySearch assigned = search;
                System.Threading.CancellationToken cancellation = search.Cancellation.Token;
                try
                {
                    var worker = new System.Threading.Thread(new System.Threading.ThreadStart(delegate
                    { SearchTitleLobbyNodes(assigned, cancellation); }));
                    worker.IsBackground = true;
                    worker.Name = "ifz-lobby-search";
                    worker.Start();
                }
                catch (Exception e)
                {
                    search.Workers--;
                    _lobbySearchWorkers--;
                    startFailed = true;
                    ModPackLog.Warn("lobby search worker could not start: " + e.Message);
                    break;
                }
            }
            return startFailed;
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
            // Repeated recent timeouts skip this search burst, but a successful response
            // clears the mark and the 60s window restores the node without operator action.
            List<string> responsive = search.Urls.FindAll(url => !NetLobby.Deprioritized(url));
            if (responsive.Count > 0) search.Urls = responsive;
            if (!preserve) { _lobbyRooms.Clear(); _page = 0; _selectedTitleRoom = null; }
            _titleSearchQuery = query;
            _lastTitleRefreshAttemptAt = UnityEngine.Time.unscaledTime;
            _hasTitleSearch = true;
            _searchPending = true;
            bool finishWithoutWorkers;
            bool startFailed;
            lock (LobbySearchGate)
            {
                RetireTitleSearchLocked(_lobbySearch);
                search.Generation = ++_lobbySearchGeneration;
                _lobbySearch = search;
                startFailed = StartAvailableTitleSearchWorkersLocked();
                // A full global worker cap is temporary: retiring workers restart this
                // generation from their finally blocks. Finish immediately only when
                // this generation could not obtain a worker because thread creation failed.
                finishWithoutWorkers = search.Urls.Count == 0
                    || startFailed && search.Workers == 0;
                if (finishWithoutWorkers)
                {
                    RetireTitleSearchLocked(search);
                    _lobbySearch = null;
                }
            }
            if (finishWithoutWorkers)
            {
                ShowLobbyResults(search.Found, 0, search.Urls.Count, query);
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
                if (r.IsCloudflare != o.IsCloudflare)
                {
                    NetLobby.Room cloudflare = r.IsCloudflare ? r : o;
                    NetLobby.Room legacy = r.IsCloudflare ? o : r;
                    if (string.IsNullOrEmpty(cloudflare.Relay)) cloudflare.Relay = legacy.Relay;
                    if (string.IsNullOrEmpty(cloudflare.SteamId)) cloudflare.SteamId = legacy.SteamId;
                    if (cloudflare.Port == 0) cloudflare.Port = legacy.Port;
                    if (string.IsNullOrEmpty(cloudflare.Ip)) cloudflare.Ip = legacy.Ip;
                    cloudflare.MergeSources(legacy);
                    into[i] = cloudflare;
                    return;
                }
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

        /// <summary>Wait for the native list to finish its first layout pass.</summary>
        public static void TickPlace()
        {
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
                {
                    if (ModPackBootstrap.ReloadActive() && d.Role != NetMenuConfig.RoleOff && !NetPatches.MenuReady)
                        return "联机模块未能启动，请检查游戏与 Mod 版本后重试。";
                }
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
            object font = NativeSkin.Font ?? (NativeMount.Alive(_fontAsset) ? _fontAsset : NativeMenuEntry.DefaultFont());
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
                Rect(phGo, 0f, 0f, w - 18f, 36f);
                NativeTypography.Register(phComp, 14f, _titleTextScale);
                Set(input, "placeholder", phComp);
            }
            NativeSkin.StyleInput(input);
            return input;
        }

        /// <summary>Apply the same CJK-safe font setup to a TMP label.</summary>
        private static void ApplyFont(object txt, int size)
        {
            object font = NativeSkin.Font ?? (NativeMount.Alive(_fontAsset) ? _fontAsset : NativeMenuEntry.DefaultFont());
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
                object center = Vector2(.5f, .5f);
                _anchorMin?.SetValue(t, center, null);
                _anchorMax?.SetValue(t, center, null);
                _pivot?.SetValue(t, center, null);
                _anchoredPos?.SetValue(t, Vector2(x, y), null);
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
