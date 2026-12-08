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
        var saved = new[] { typeof(NetMenus), typeof(NativeMount) }.SelectMany(type => type.GetFields(Flags))
            .Where(f => !f.IsInitOnly && !f.IsLiteral).ToDictionary(f => f, f => f.GetValue(null));
        UiGo[] objects = UiGo.All.ToArray();
        try
        {
            NetMenus.ResetRoom(); NativeMount.Reset();
            typeof(UiArtAuditRegressionTests).GetMethod("Bind", Flags).Invoke(null, new object[] { typeof(NetMenus) });
            typeof(NetMenus).GetField("_bound", Flags).SetValue(null, true);
            typeof(NetMenus).GetField("_canvasType", Flags).SetValue(null, typeof(Canvas));
            typeof(NetMenus).GetField("_menuType", Flags).SetValue(null, typeof(Menu));
            NetMenus.SessionActive = () => false; NetMenus.Hosting = () => false; NetMenus.ConnectionPending = () => false;
            var native = new Menu(); NativeMount.Remember(native); NetMenus.OpenColony();
            check("UI native routing: opening colony from two object panels reaches the visible native menu",
                NetMenus.PanelOpen && native.panelToShow.activeInHierarchy && native._escMenuSwitcher.Calls == 3,
                "native calls=" + native._escMenuSwitcher.Calls + " visible=" + NetMenus.PanelOpen);
            check("UI native routing: the gameplay entry inherits its native parent instead of hiding under a closed menu",
                NetMenus.PanelOpen && (bool)typeof(NetMenus).GetField("_mountedInNative", Flags).GetValue(null), "native mount");
            NetMenus.ResetRoom(); NativeMount.Reset(); native = new Menu(); native._escMenuSwitcher.Refuse = true;
            NativeMount.Remember(native); NetMenus.OpenColony();
            check("UI native routing: a blocked native menu never leaves an invisible active management page",
                !NetMenus.PanelOpen && native._escMenuSwitcher.Calls > 0 && native._escMenuSwitcher.Calls <= 8,
                "calls=" + native._escMenuSwitcher.Calls);
        }
        finally
        {
            NetMenus.ResetRoom(); foreach (var pair in saved) pair.Key.SetValue(null, pair.Value);
            UiGo.All.Clear(); UiGo.All.AddRange(objects);
        }
    }
}
