using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using IFZ.ModPack;
using UnityEngine;
using static UiArtAuditRegressionTests;

internal static class NativeEntryPlacementRegressionTests
{
    private const BindingFlags Hidden = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static;
    private sealed class NativeButton : Part
    {
        public Label buttonText;
        public Button Button { get; set; }
        public int NativeBindings;
        private Action<object> _listener;
        public void AddClickListener(Action<object> listener) { NativeBindings++; _listener = listener; }
        public void Press() { _listener?.Invoke(null); Button?.onClick.Invoke(); }
    }
    private sealed class NativeLayout : Part { }
    private sealed class NativeMenu : UnityEngine.Object { public NativeButton settingsBtn, exitBtn; public UiRect menuPanel; }
    private static object Call(Type type, string name, params object[] args)
    { return type.GetMethod(name, Hidden).Invoke(null, args); }
    private static void Set(Type type, string name, object value)
    { type.GetField(name, Hidden)?.SetValue(null, value); }

    public static void Run(Action<string, bool, string> check)
    {
        Type[] owners = { typeof(MenuInject), typeof(NetMenus), typeof(NativeMount), typeof(NetView) };
        var saved = owners.SelectMany(type => type.GetFields(Hidden)).Where(f => !f.IsLiteral && !f.IsInitOnly)
            .ToDictionary(f => f, f => f.GetValue(null));
        foreach (string field in new[] { "_hosting", "_guestRecovery", "_pendingSession" })
        { var info = typeof(NetPatches).GetField(field, Hidden); saved[info] = info.GetValue(null); }
        var startedField = typeof(ModPackRunner).GetField("_gameStartedField", Hidden);
        saved[startedField] = startedField.GetValue(null);
        bool wasStarted = ZenjectExtensions.Installers.GameInitializer.IsGameStarted;
        var lists = new Dictionary<IList, object[]>();
        foreach (var field in owners.SelectMany(type => type.GetFields(Hidden)).Where(f => f.IsInitOnly))
            if (field.GetValue(null) is IList list) lists[list] = list.Cast<object>().ToArray();
        var types = (Dictionary<string, Type>)typeof(ReflectionUtil).GetField("Resolved", Hidden).GetValue(null);
        var oldTypes = new Dictionary<string, Type>(types);
        try
        {
            types["UnityEngine.UI.LayoutGroup"] = typeof(NativeLayout);
            Set(typeof(NetPatches), "_hosting", true); Set(typeof(NetPatches), "_guestRecovery", false);
            Set(typeof(NetPatches), "_pendingSession", null);
            startedField.SetValue(null, typeof(ZenjectExtensions.Installers.GameInitializer).GetField("IsGameStarted"));
            foreach (Type owner in new[] { typeof(MenuInject), typeof(NetMenus) })
            {
                foreach (bool layout in new[] { false, true })
                    CheckPlacement(owner, layout, check);
                CheckNativeEntry(owner, check);
                CheckLateLayout(owner, check);
            }
            CheckPauseLifetime(types, check);
        }
        finally
        {
            MenuInject.Hide(); NetMenus.Close();
            ZenjectExtensions.Installers.GameInitializer.IsGameStarted = wasStarted;
            foreach (var pair in saved) pair.Key.SetValue(null, pair.Value);
            foreach (var pair in lists)
            {
                if (pair.Key.IsFixedSize)
                    for (int i = 0; i < pair.Value.Length; i++) pair.Key[i] = pair.Value[i];
                else { pair.Key.Clear(); foreach (object value in pair.Value) pair.Key.Add(value); }
            }
            types.Clear(); foreach (var pair in oldTypes) types[pair.Key] = pair.Value;
            UiGo.All.Clear();
        }
    }

    private static NativeMenu Setup(Type type, bool layout, out UiGo list)
    {
        MenuInject.Hide(); NetMenus.Close(); NativeMount.Reset();
        foreach (Type owner in new[] { typeof(MenuInject), typeof(NetMenus) })
        {
            Call(typeof(UiArtAuditRegressionTests), "Bind", owner);
            Set(owner, "_root", null);
        }
        Set(typeof(MenuInject), "_titleMenu", null);
        Set(typeof(MenuInject), "_draft", new NetMenuConfig.Draft());
        var selectedTab = typeof(MenuInject).GetField("_selectedTitleTab", Hidden);
        selectedTab.SetValue(null, Enum.Parse(selectedTab.FieldType, "Browse"));
        Set(typeof(NetMenus), "_bound", true); Set(typeof(NetMenus), "_tab", 0);
        NetMenus.SessionActive = () => false; NetMenus.Hosting = () => false; NetMenus.ConnectionPending = () => false;
        NetMenus.StatusLine = () => "入口回归"; NetMenus.MySeat = () => "p0";
        Call(typeof(UiArtAuditRegressionTests), "Bind", type);
        Set(type, "_menuButtonType", typeof(NativeButton));
        Set(type, "_buttonText", typeof(NativeButton).GetField("buttonText"));
        Set(type, type == typeof(MenuInject) ? "_sourceButton" : "_template", typeof(NativeMenu).GetField("settingsBtn"));
        Set(type, "_exitButton", typeof(NativeMenu).GetField("exitBtn"));
        Set(type, "_menuPanel", typeof(NativeMenu).GetField("menuPanel"));
        Set(type, "_hasButton", false);
        Set(type, "_pendingClone", null);
        Set(type, "_placedClone", null);
        var panel = new UiGo("Native menu panel", new[] { typeof(UiRect) });
        panel.transform.parent = NativeSurface();
        list = new UiGo("MenuButtonsList", new[] { typeof(UiRect) });
        list.transform.parent = panel.transform;
        if (layout) list.AddComponent(typeof(NativeLayout));
        var original = new UiGo("Native exit", new[] { typeof(UiRect) });
        var rect = (UiRect)original.transform; rect.parent = list.transform;
        rect.sizeDelta = new Vector2(300, 60); rect.anchoredPosition = new Vector2(20, -100);
        rect.anchorMin = rect.anchorMax = new Vector2(.25f, .75f); rect.pivot = new Vector2(0, .75f);
        var button = (NativeButton)original.AddComponent(typeof(NativeButton));
        button.buttonText = new Label();
        return new NativeMenu { settingsBtn = button, exitBtn = button, menuPanel = (UiRect)panel.transform };
    }

    private static void CheckPauseLifetime(Dictionary<string, Type> types, Action<string, bool, string> check)
    {
        var menu = Setup(typeof(NetMenus), true, out UiGo list);
        types["UI.EscMenuCanvas"] = typeof(NativeMenu);
        types["UnityEngine.Object"] = typeof(UnityEngine.Object);
        Set(typeof(NetMenus), "_menuType", typeof(NativeMenu));
        UnityEngine.Object.Registry[typeof(NativeMenu)] = new UnityEngine.Object[] { menu };
        int scans = UnityEngine.Object.FindObjectsOfTypeCalls;
        try
        {
            NetMenus.Tick(3.1f); NetMenus.Tick(.1f); NetMenus.Tick(.1f);
            var entry = list.transform.Children.SingleOrDefault(child => child.name.StartsWith("IFZ.ModPack."));
            var button = entry?.gameObject.GetComponent(typeof(Button)) as Button;
            CheckActiveClick(typeof(NetMenus), "Native entry: a late pause menu still opens solo management",
                () => button?.onClick.Invoke(), check);
            NetMenus.RemoveAll();
            int after = UnityEngine.Object.FindObjectsOfTypeCalls;
            NetMenus.Tick(3.1f); NetMenus.InjectExisting(); NetMenus.AwakePostfix(menu);
            check("Native entry: a disabled mod cannot restore its pause entry by polling or a stale hook",
                !NetMenus.Installed && !list.transform.Children.Any(child => child.name.StartsWith("IFZ.ModPack."))
                    && after == UnityEngine.Object.FindObjectsOfTypeCalls,
                "the same live native menu remains discoverable after unload");
        }
        finally
        {
            UnityEngine.Object.Registry.Remove(typeof(NativeMenu));
            UnityEngine.Object.FindObjectsOfTypeCalls = scans;
        }
    }

    private static void CheckPlacement(Type owner, bool layout, Action<string, bool, string> check)
    {
        NativeMenu menu = Setup(owner, layout, out UiGo list);
        NativeMount.Remember(menu);
        string prefix = "Native entry " + owner.Name + (layout ? " layout" : " manual");
        bool added = (bool)Call(owner, "AddFallback", list.transform);
        var pending = owner.GetField("_pendingClone", Hidden).GetValue(null) as UiTransform;
        UiGo entry = pending?.gameObject;
        var rect = entry?.transform as UiRect;
        var button = entry?.GetComponent(typeof(Button)) as Button;
        Label label = UiGo.All.Where(go => ReferenceEquals(go.transform.parent, entry?.transform))
            .Select(go => go.GetComponent(typeof(Label))).OfType<Label>().SingleOrDefault();
        check(prefix + ": fallback is born in the native list with its actual RectTransform",
            added && entry != null && ReferenceEquals(pending, rect) && ReferenceEquals(rect.parent, list.transform),
            "no intermediate fullscreen parent or replaced Transform");
        check(prefix + ": caption fits the native-sized click surface",
            rect != null && rect.sizeDelta.x == 300 && rect.sizeDelta.y == 60
            && label != null && ((UiRect)label.gameObject.transform).sizeDelta.x <= 300
            && ((UiRect)label.gameObject.transform).sizeDelta.y <= 60
            && label.alignment == Align.Center && !label.raycastTarget
            && button?.targetGraphic is Image, "native buttons are 300 by 60");
        Call(owner, "TickPlace"); Call(owner, "TickPlace");
        check(prefix + ": deferred placement stays in its owning list",
            entry != null && ReferenceEquals(entry.transform.parent, list.transform)
            && ReferenceEquals(list.transform.Children.LastOrDefault(), entry.transform), "one final coordinate space");
        if (!layout)
            check(prefix + ": manual placement preserves native anchor and pivot semantics",
                rect != null && rect.anchoredPosition.x == 20 && rect.anchoredPosition.y == -172
                && rect.anchorMin.x == .25f && rect.anchorMax.y == .75f && rect.pivot.x == 0 && rect.pivot.y == .75f,
                "same-parent exit is at (20,-100), height 60 with a 12-unit gap");
        CheckActiveClick(owner, prefix + ": active fallback click opens the correct production page",
            () => button?.onClick.Invoke(), check);
        Call(owner, "RemoveAll");
        check(prefix + ": unloading retires the placed owned entry immediately",
            !ReferenceEquals(entry, null) && !entry.activeSelf && entry.transform.parent == null,
            "deferred Unity destruction must not leave a visible or discoverable entry");
        button?.onClick.Invoke();
        check(prefix + ": a retired callback cannot reopen the panel",
            !MenuInject.PanelOpen && !NetMenus.PanelOpen, "old callbacks have lost ownership");
        bool again = (bool)Call(owner, "AddFallback", list.transform);
        var replacement = owner.GetField("_pendingClone", Hidden).GetValue(null) as UiTransform;
        Call(owner, "RemoveAll");
        check(prefix + ": same-frame reload creates one replacement and can unload before placement",
            again && replacement != null && !ReferenceEquals(replacement, pending)
                && !replacement.gameObject.activeSelf && replacement.parent == null
                && list.transform.Children.Count(child => child.name.StartsWith("IFZ.ModPack.")) == 0,
            "retired entries cannot block reinjection or survive pending cleanup");
    }

    private static void CheckLateLayout(Type owner, Action<string, bool, string> check)
    {
        NativeMenu menu = Setup(owner, false, out UiGo list);
        var anchor = (UiRect)menu.exitBtn.gameObject.transform; anchor.sizeDelta = new Vector2(0, 0);
        Call(owner, "AddFallback", list.transform);
        var pending = (UiTransform)owner.GetField("_pendingClone", Hidden).GetValue(null);
        Call(owner, "TickPlace"); Call(owner, "TickPlace");
        check("Native entry " + owner.Name + ": zero-size native layout stays pending and invisible",
            ReferenceEquals(owner.GetField("_pendingClone", Hidden).GetValue(null), pending)
                && !pending.gameObject.activeSelf, "two ticks cannot prove that native layout is ready");
        anchor.sizeDelta = new Vector2(300, 60); Call(owner, "TickPlace");
        check("Native entry " + owner.Name + ": late native geometry completes the original pending entry",
            owner.GetField("_pendingClone", Hidden).GetValue(null) == null
                && pending.gameObject.activeSelf && ((UiRect)pending).anchoredPosition.y == -172,
            "wait for valid dimensions instead of publishing a misplaced button");
        Call(owner, "RemoveAll");
        Call(owner, "AddFallback", list.transform);
        var dying = (UiTransform)owner.GetField("_pendingClone", Hidden).GetValue(null);
        UnityEngine.Object.Destroy(dying.gameObject);
        Call(owner, "TickPlace");
        check("Native entry " + owner.Name + ": scene destruction clears pending placement before reflection",
            owner.GetField("_pendingClone", Hidden).GetValue(null) == null,
            "a destroyed entry must not reach reflection placement or block reinjection");
        Call(owner, "RemoveAll");
    }

    private static void CheckNativeEntry(Type owner, Action<string, bool, string> check)
    {
        NativeMenu menu = Setup(owner, true, out UiGo list);
        NativeMount.Remember(menu);
        var template = menu.settingsBtn;
        var rect = (UiRect)template.gameObject.transform;
        rect.sizeDelta = new Vector2(320, 58);
        var sprite = new Sprite();
        var font = new object();
        template.buttonText = new Label { text = "设置", font = font, fontSize = 22 };
        template.Button = (Button)template.gameObject.AddComponent(typeof(Button));
        template.Button.targetGraphic = new Image { sprite = sprite };
        int settingsOpened = 0;
        template.AddClickListener(unused => settingsOpened++);
        Call(owner, "AddButton", menu); Call(owner, "AddButton", menu);
        var entries = list.transform.Children.Where(child => child.name.StartsWith("IFZ.ModPack.")).ToList();
        var entry = entries.Count == 1 ? entries[0] as UiRect : null;
        var button = entry?.gameObject.GetComponent(typeof(Button)) as Button;
        check("Native entry " + owner.Name + ": repeated template injection keeps exactly one wired entry in the actual list",
            button != null && entry.gameObject.GetComponent(typeof(NativeButton)) == null
            && template.NativeBindings == 1, "no extra MenuButton or duplicate listener may enter the native menu handler");
        Call(owner, "TickPlace"); Call(owner, "TickPlace");
        var label = entry?.gameObject.GetComponentsInChildren(typeof(Label), true).OfType<Label>().SingleOrDefault();
        check("Native entry " + owner.Name + ": native list dimensions and assets follow the settings button",
            entry != null && entry.sizeDelta.x == 320 && entry.sizeDelta.y == 58 && label?.fontSize == 22
                && ReferenceEquals(label.font, font) && ReferenceEquals((button?.targetGraphic as Image)?.sprite, sprite),
            "use the live template, not the default 300x60 fallback");
        CheckActiveClick(owner, "Native entry " + owner.Name + ": active template entry opens the correct production page",
            () => button?.onClick.Invoke(), check);
        Call(owner, "RemoveAll");
        template.Press();
        check("Native entry " + owner.Name + ": original settings action remains independent after unload",
            settingsOpened == 1 && template.buttonText.text == "设置" && !MenuInject.PanelOpen && !NetMenus.PanelOpen,
            "opening the mod entry must never trigger settings or change its click route");
    }

    private static void CheckActiveClick(Type owner, string name, Action click, Action<string, bool, string> check)
    {
        MenuInject.Hide(); NetMenus.Close();
        bool title = owner == typeof(MenuInject);
        ZenjectExtensions.Installers.GameInitializer.IsGameStarted = !title;
        click();
        check(name, title
                ? MenuInject.PanelOpen && !NetMenus.PanelOpen
                    && UiGo.All.Any(go => go.activeInHierarchy && go.name == "TitleLobby.Title"
                        && (go.GetComponent(typeof(Label)) as Label)?.text == "联机大厅")
                : NetMenus.PanelOpen && !MenuInject.PanelOpen
                    && UiGo.All.Any(go => go.activeInHierarchy
                        && (go.GetComponent(typeof(Label)) as Label)?.text == "单人游戏")
                    && UiGo.All.Any(go => go.activeInHierarchy && (go.GetComponent(typeof(Label)) as Label)?.text == "食品"),
            title ? "the title entry must reach the real lobby builder" : "the pause entry must reach the real in-game panel builder");
        MenuInject.Hide(); NetMenus.Close();
    }
}
