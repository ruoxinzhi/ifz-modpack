using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using IFZ.ModPack;
using static UiArtAuditRegressionTests;

internal static class UiNativeMenuRoutingRegressionTests
{
    private const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
    private sealed class Menu
    {
        // These fields are bound by name by NetMenus.Apply.
        internal readonly MenuButton settingsBtn = new MenuButton();
        internal readonly UiRect menuPanel;
        private UiRect panelsParent;
        public UiGo panelToShow;
        public Switcher _escMenuSwitcher;
        internal Menu()
        {
            panelToShow = new UiGo("Native menu visibility", new[] { typeof(UiRect) });
            ((UiRect)panelToShow.transform).sizeDelta = new UnityEngine.Vector2(1920,1080);
            menuPanel = panelsParent = (UiRect)panelToShow.transform;
            panelToShow.SetActive(false); _escMenuSwitcher = new Switcher(this);
        }
    }
    private sealed class MenuButton { internal readonly Label buttonText = new Label(); }
    private sealed class GameplayKeys
    {
        internal bool Cancel;
        private bool IsCancelAction() { return Cancel; }
        public void KeyboardUpdate() { }
    }
    private sealed class CameraKeys
    {
        public UnityEngine.Vector2 GetMovementDirection() { return new UnityEngine.Vector2(1, 1); }
        public float GetRotationDelta() { return 1; }
        public float GetZoomDelta() { return 1; }
    }

    private static Dictionary<string, MethodInfo> RadioHooks()
    {
        var types = (Dictionary<string, Type>)typeof(ReflectionUtil).GetField("Resolved", Flags).GetValue(null);
        var original = new Dictionary<string, Type>(types);
        var installed = new HashSet<string>(HarmonyLib.Harmony.Active);
        var observer = HarmonyLib.Harmony.PrefixInstalled;
        var hooks = new Dictionary<string, MethodInfo>();
        try
        {
            types["UI.EscMenuCanvas"] = typeof(Menu);
            types["UI.EscMenu.MenuButton"] = typeof(MenuButton);
            types["UnityEngine.GameObject"] = typeof(UiGo);
            types["Controllers.GameKeysController"] = typeof(GameplayKeys);
            types["Cameras.GameCameraInput"] = typeof(CameraKeys);
            HarmonyLib.Harmony.PrefixInstalled = (target, hook) =>
            {
                if (target.DeclaringType == typeof(GameplayKeys) || target.DeclaringType == typeof(CameraKeys))
                    hooks.Add(target.Name, hook);
            };
            NetMenus.Apply();
            return hooks;
        }
        finally
        {
            HarmonyLib.Harmony.PrefixInstalled = observer;
            HarmonyLib.Harmony.Active.Clear(); HarmonyLib.Harmony.Active.UnionWith(installed);
            types.Clear(); foreach (var pair in original) types[pair.Key] = pair.Value;
        }
    }
    private sealed class Switcher
    {
        private readonly Menu _menu;
        internal int Closures = 2, Calls;
        internal bool Refuse;
        internal Switcher(Menu menu) { _menu = menu; }
        public void SwitchToEscMenu()
        { Calls++; if (Closures > 0) { Closures--; return; } if (!Refuse) _menu.panelToShow.SetActive(true); }
    }
    internal static void Run(Action<string, bool, string> check)
    {
        var saved = new[] { typeof(NetMenus), typeof(NativeMount), typeof(NativeMessageEntry), typeof(DecisionPanel) }
            .SelectMany(type => type.GetFields(Flags))
            .Where(f => !f.IsInitOnly && !f.IsLiteral).ToDictionary(f => f, f => f.GetValue(null));
        UiGo[] objects = UiGo.All.ToArray();
        string ime = UnityEngine.Input.compositionString;
        int originalFrame = UnityEngine.Time.frameCount;
        var originalDown = new Dictionary<UnityEngine.KeyCode, bool>(UnityEngine.Input.Down);
        var originalRelease = UnityEngine.Input.Released;
        try
        {
            NetMenus.ResetRoom(); NativeMount.Reset();
            var hooks = RadioHooks();
            var keys = new GameplayKeys();
            bool Permit(string name) => !hooks.TryGetValue(name, out var hook)
                || (bool)hook.Invoke(null, name == "KeyboardUpdate" ? new object[] { keys } : null);
            bool GameplayAllowed(bool expected) => Permit("KeyboardUpdate") == expected
                && Permit("GetMovementDirection") == expected && Permit("GetRotationDelta") == expected && Permit("GetZoomDelta");
            typeof(UiArtAuditRegressionTests).GetMethod("Bind", Flags).Invoke(null, new object[] { typeof(NetMenus) });
            typeof(NetMenus).GetField("_bound", Flags).SetValue(null, true);
            typeof(NetMenus).GetField("_menuType", Flags).SetValue(null, typeof(Menu));
            NetMenus.SessionActive = () => false; NetMenus.Hosting = () => false; NetMenus.ConnectionPending = () => false;
            var native = new Menu(); NativeMount.Remember(native); NetMenus.OpenColony();
            check("UI native routing: opening colony from two object panels reaches the visible native menu",
                NetMenus.PanelOpen && native.panelToShow.activeInHierarchy && native._escMenuSwitcher.Calls == 3,
                "native calls=" + native._escMenuSwitcher.Calls + " visible=" + NetMenus.PanelOpen);
            check("UI native routing: the gameplay entry inherits its native parent instead of hiding under a closed menu",
                NetMenus.PanelOpen && (bool)typeof(NetMenus).GetField("_mountedInNative", Flags).GetValue(null), "native mount");
            NetMenus.ResetRoom(); NativeMount.Reset(); UiGo.All.Clear();
            var radioCanvas = new UiGo("Native transmission canvas", new[] { typeof(UiRect) });
            radioCanvas.AddComponent(typeof(Canvas));
            var radio = new UiGo("Native radio", new[] { typeof(UiRect) });
            radio.transform.parent = radioCanvas.transform;
            object transmission = new object();
            Type flowType = typeof(NativeGameplayModule).Assembly.GetType("IFZ.ModPack.NativeGameplayUi+Flow");
            object flow = Activator.CreateInstance(flowType, true);
            flowType.GetField("Root", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .SetValue(flow, new UiGo("Native radio actions"));
            typeof(NativeMessageEntry).GetField("_transmission", Flags).SetValue(null, transmission);
            typeof(NativeMessageEntry).GetField("_radio", Flags).SetValue(null, radio);
            typeof(NativeMessageEntry).GetField("_flow", Flags).SetValue(null, flow);
            typeof(NativeMessageEntry).GetField("_applied", Flags).SetValue(null, true);
            var resolved = (System.Collections.Generic.Dictionary<string, Type>)typeof(ReflectionUtil)
                .GetField("Resolved", Flags).GetValue(null);
            resolved["UnityEngine.Canvas"] = typeof(Canvas);
            NetMenus.SessionActive = () => true; NetMenus.ConnectionPending = () => false;
            native = new Menu(); NativeMount.Remember(native);
            NetMenus.OpenMessagesInGame();
            object root = typeof(NetMenus).GetField("_root", Flags).GetValue(null);
            object parent = ((UiRect)((UiGo)root).transform).parent;
            check("UI native routing: messages mount beside the native radio without opening or pausing Esc",
                NetMenus.PanelOpen && native._escMenuSwitcher.Calls == 0
                    && !native.panelToShow.activeSelf && ReferenceEquals(parent, radioCanvas.transform),
                "pause-switch calls=" + native._escMenuSwitcher.Calls + " native parent="
                    + ReferenceEquals(parent, radioCanvas.transform));
            NetMenus.OpenChatInGame();
            check("UI native routing: room chat reuses the native radio canvas",
                NetMenus.PanelOpen && native._escMenuSwitcher.Calls == 0
                    && ReferenceEquals(((UiRect)((UiGo)root).transform).parent, radioCanvas.transform),
                "pause-switch calls=" + native._escMenuSwitcher.Calls);
            var chat = (Input)typeof(NetMenus).GetField("_chatInput", Flags).GetValue(null);
            bool idle = GameplayAllowed(true);
            chat.ActivateInputField();
            check("UI native routing: editing a radio draft suppresses gameplay hotkeys and camera axes only while focused",
                idle && chat.isFocused && GameplayAllowed(false), "installed=" + string.Join(",", hooks.Keys));
            var popup = (Popup)typeof(UiArtAuditRegressionTests).GetMethod("BindPopup", Flags).Invoke(null, null);
            popup.Open = true;
            bool popupHasKeys = GameplayAllowed(true);
            popup.Open = false;
            chat.DeactivateInputField();
            check("UI native routing: native popup and focus loss immediately release gameplay input",
                popupHasKeys && GameplayAllowed(true), "popup=" + popupHasKeys);
            int sent = 0;
            NetMenus.SendChat = (text, id) => { if (text == "电台测试") sent++; };
            bool SubmitReleased(Input field, UnityEngine.KeyCode key)
            {
                field.ActivateInputField();
                UnityEngine.Input.Down[key] = true;
                field.onSubmit.Invoke(field.text);
                field.DeactivateInputField();
                UnityEngine.Input.Down[key] = false;
                UnityEngine.Input.Released = key;
                bool consumed = !Permit("KeyboardUpdate");
                UnityEngine.Input.Released = UnityEngine.KeyCode.None;
                return consumed && GameplayAllowed(true);
            }
            chat.text = "电台测试";
            check("UI native routing: submitting a chat line consumes the matching Enter release after TMP loses focus",
                SubmitReleased(chat, UnityEngine.KeyCode.Return) && sent == 1, "sent=" + sent);
            chat.ActivateInputField(); keys.Cancel = true;
            UnityEngine.Input.compositionString = "ni";
            UnityEngine.Input.Down[UnityEngine.KeyCode.Escape] = true;
            typeof(NetMenus).GetField("_openClock", Flags).SetValue(null, 1f);
            typeof(NetMenus).GetMethod("TickInput", Flags).Invoke(null, null);
            bool composing = !Permit("KeyboardUpdate") && NetMenus.PanelOpen && chat.isFocused;
            UnityEngine.Input.Down[UnityEngine.KeyCode.Escape] = false;
            UnityEngine.Time.frameCount++;
            UnityEngine.Input.compositionString = "";
            check("UI native routing: cancel belongs to IME during composition, then the radio closes and releases keys",
                composing && !Permit("KeyboardUpdate") && !NetMenus.PanelOpen && !chat.isFocused && GameplayAllowed(true),
                "composing=" + composing + " panel=" + NetMenus.PanelOpen);
            keys.Cancel = false;
            NetMenus.OpenChatInGame();
            UnityEngine.Time.frameCount++;
            bool escContinuesNativePause = NetMenus.GameplayEscapePrefix();
            check("UI native routing: Escape closes the in-game chat without opening the pause menu",
                !escContinuesNativePause && !NetMenus.PanelOpen && native._escMenuSwitcher.Calls == 0,
                "native Esc switch calls=" + native._escMenuSwitcher.Calls + " panel=" + NetMenus.PanelOpen);

            bool OnRadio(string caption)
            {
                var current = (UiGo)typeof(NetMenus).GetField("_root", Flags).GetValue(null);
                return NetMenus.PanelOpen && ReferenceEquals(current.transform.parent, radioCanvas.transform)
                    && !native.panelToShow.activeSelf && native._escMenuSwitcher.Calls == 0
                    && current.GetComponentsInChildren(typeof(Label), false).OfType<Label>()
                        .Any(l => l.gameObject.activeInHierarchy && l.text == caption);
            }
            void Click(string text)
            {
                var control = UiGo.All.Where(go => go.activeInHierarchy)
                    .Select(go => go.GetComponent(typeof(Label)) as Label).First(l => l?.text == text);
                ((Button)control.gameObject.transform.parent.gameObject.GetComponent(typeof(Button))).onClick.Invoke();
            }
            void Back(string label = "返回") { popup.Click(popup.Buttons.Single(button => button.Text == label)); }
            NetMenus.ResetRoom();
            NetMenus.MySeat = () => "p0";
            NetMenus.ReceiveMessage("电台通知", "新居民已抵达。", "notice", "");
            NetMenus.OpenMessagesInGame(); Click("查看");
            bool opened = popup.Open && popup.Body.Contains("新居民已抵达");
            Back();
            check("UI native routing: returning from an in-game radio notice restores the visible message list",
                opened && OnRadio("消息与待办"), "detail=" + opened + " visible=" + NetMenus.PanelOpen);

            NetMenus.ResetRoom();
            NetMenus.TradeOffers = () => new System.Collections.Generic.List<NetTradeConsent.OfferSnapshot> {
                new NetTradeConsent.OfferSnapshot { Id = "radio-offer", Owner = "p1", Target = "p0",
                    GiveResource = "res_wood", GiveAmount = 20, WantResource = "", WantAmount = 0,
                    ExpiresAt = UnityEngine.Time.unscaledTime + 100 }
            };
            NetMenus.OpenMessagesInGame(); Click("查看");
            opened = popup.Open && popup.Body.Contains("确认贸易货单");
            Back();
            check("UI native routing: returning from an in-game trade detail opens a visible trade form",
                opened && OnRadio("车队货单"), "detail=" + opened + " visible=" + NetMenus.PanelOpen);
            var quantity = (Input)typeof(NetMenus).GetField("_tradeWantInput", Flags).GetValue(null);
            quantity.ActivateInputField();
            check("UI native routing: typing a trade amount cannot also change room speed",
                GameplayAllowed(false), "focused=" + quantity.isFocused);
            check("UI native routing: completing a quantity with keypad Enter cannot confirm another action or send chat",
                SubmitReleased(quantity, UnityEngine.KeyCode.KeypadEnter) && sent == 1, "sent=" + sent);

            NetMenus.ResetRoom(); NetMenus.TradeOffers = null;
            int leaves = 0; NetMenus.Leave = () => leaves++;
            NetMenus.OpenMessagesInGame(); Click("返回"); Click("离开房间");
            opened = popup.Open && popup.Body.Contains("离开房间");
            Back("关闭");
            check("UI native routing: cancelling a leave confirmation restores the radio's room view",
                opened && leaves == 0 && OnRadio("离开房间"), "detail=" + opened + " visible=" + NetMenus.PanelOpen);

            NetMenus.ResetRoom(); NetMenus.OpenMessagesInGame(); Click("返回"); Click("贸易"); Click("选择收件人");
            UnityEngine.Time.frameCount++;
            bool consumed = !NetMenus.GameplayEscapePrefix();
            UnityEngine.Input.Down[UnityEngine.KeyCode.Escape] = true;
            typeof(NetMenus).GetField("_openClock", Flags).SetValue(null, 1f);
            typeof(NetMenus).GetMethod("TickInput", Flags).Invoke(null, null);
            check("UI native routing: Escape from a radio picker returns to the trading form once",
                consumed && OnRadio("车队货单") && !NetMenus.GameplayEscapePrefix() && OnRadio("车队货单"),
                "consumed=" + consumed + " visible=" + NetMenus.PanelOpen);
            UnityEngine.Time.frameCount++;
            typeof(NetMenus).GetMethod("TickInput", Flags).Invoke(null, null);
            check("UI native routing: the next Escape closes that form without opening pause",
                !NetMenus.PanelOpen && !NetMenus.GameplayEscapePrefix() && native._escMenuSwitcher.Calls == 0,
                "visible=" + NetMenus.PanelOpen);

            NetMenus.ResetRoom(); NativeMessageEntry.RemoveAll(); NativeMount.Reset(); native = new Menu();
            NativeMount.Remember(native); NetMenus.SessionActive = () => true; NetMenus.OpenMessagesInGame();
            check("UI native routing: a missing in-game mount never falls back to a hidden pause menu",
                !NetMenus.PanelOpen && native._escMenuSwitcher.Calls == 0,
                "missing radio canvas must not open Esc or claim a visible message page");
            NetMenus.ResetRoom(); NativeMount.Reset(); native = new Menu(); native._escMenuSwitcher.Refuse = true;
            NativeMount.Remember(native); NetMenus.OpenColony();
            check("UI native routing: a blocked native menu never leaves an invisible active management page",
                !NetMenus.PanelOpen && native._escMenuSwitcher.Calls > 0 && native._escMenuSwitcher.Calls <= 8,
                "calls=" + native._escMenuSwitcher.Calls);
        }
        finally
        {
            UnityEngine.Input.compositionString = ime;
            UnityEngine.Time.frameCount = originalFrame;
            UnityEngine.Input.Down.Clear(); foreach (var pair in originalDown) UnityEngine.Input.Down[pair.Key] = pair.Value;
            UnityEngine.Input.Released = originalRelease;
            NetMenus.ResetRoom(); NativeMessageEntry.RemoveAll(); DecisionPanel.Reset();
            foreach (var pair in saved) pair.Key.SetValue(null, pair.Value);
            UiGo.All.Clear(); UiGo.All.AddRange(objects);
        }
    }
}
