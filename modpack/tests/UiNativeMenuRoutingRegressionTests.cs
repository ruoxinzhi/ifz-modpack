using System;
using System.Linq;
using System.Reflection;
using IFZ.ModPack;
using static UiArtAuditRegressionTests;

internal static class UiNativeMenuRoutingRegressionTests
{
    private const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
    private sealed class Menu
    {
        private UiRect panelsParent;
        public UiGo panelToShow;
        public Switcher _escMenuSwitcher;
        internal Menu()
        {
            panelToShow = new UiGo("Native menu visibility", new[] { typeof(UiRect) });
            ((UiRect)panelToShow.transform).sizeDelta = new UnityEngine.Vector2(1920,1080);
            panelsParent = (UiRect)panelToShow.transform;
            panelToShow.SetActive(false); _escMenuSwitcher = new Switcher(this);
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
        var saved = new[] { typeof(NetMenus), typeof(NativeMount), typeof(NativeMessageEntry) }
            .SelectMany(type => type.GetFields(Flags))
            .Where(f => !f.IsInitOnly && !f.IsLiteral).ToDictionary(f => f, f => f.GetValue(null));
        UiGo[] objects = UiGo.All.ToArray();
        try
        {
            NetMenus.ResetRoom(); NativeMount.Reset();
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
            bool escContinuesNativePause = NetMenus.GameplayEscapePrefix();
            check("UI native routing: Escape closes the in-game chat without opening the pause menu",
                !escContinuesNativePause && !NetMenus.PanelOpen && native._escMenuSwitcher.Calls == 0,
                "native Esc switch calls=" + native._escMenuSwitcher.Calls + " panel=" + NetMenus.PanelOpen);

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
            NetMenus.ResetRoom(); NativeMessageEntry.RemoveAll();
            foreach (var pair in saved) pair.Key.SetValue(null, pair.Value);
            UiGo.All.Clear(); UiGo.All.AddRange(objects);
        }
    }
}
