using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using IFZ.ModPack;
using UnityEngine;

internal static class UiArtAuditRegressionTests
{
    private const BindingFlags Static = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
    private static void Set(Type type, string name, object value)
    { type.GetField(name, Static).SetValue(null, value); }
    private static object Call(Type type, string name, params object[] args)
    { return type.GetMethods(Static).Single(m => m.Name == name && m.GetParameters().Length == args.Length).Invoke(null, args); }

    // UI types stay local so the global harness still discovers only supported game stubs.
    // Typed RectTransform slots reproduce the native InputField assignment boundary.
    internal class UiTransform
    {
        public UiGo gameObject;
        private UiTransform _parent;
        internal readonly List<UiTransform> Children = new List<UiTransform>();
        public UiTransform parent
        {
            get { return _parent; }
            set
            {
                if (ReferenceEquals(_parent, value)) return;
                _parent?.Children.Remove(this);
                _parent = value;
                _parent?.Children.Add(this);
            }
        }
        public Vector3 localScale { get; set; } = new Vector3(1, 1, 1);
        public Vector3 lossyScale
        {
            get
            {
                Vector3 parentScale = parent == null ? new Vector3(1, 1, 1) : parent.lossyScale;
                return new Vector3(parentScale.x * localScale.x, parentScale.y * localScale.y, parentScale.z * localScale.z);
            }
        }
        public string name { get { return gameObject.name; } }
        public int childCount { get { return Children.Count; } }
        public UiTransform GetChild(int index) { return Children[index]; }
        public UiTransform Find(string value) { return Children.FirstOrDefault(child => child.name == value); }
        public object GetComponent(Type type) { return gameObject.GetComponent(type); }
        public object GetComponentInParent(Type type)
        {
            for (UiTransform node = this; node != null; node = node.parent)
            {
                object component = node.GetComponent(type);
                if (component != null) return component;
            }
            return null;
        }
        public Vector3 position
        {
            get
            {
                if (parent is UiRect parentRect && this is UiRect rect)
                {
                    Vector3 origin = parent.position; Vector3 scale = parent.lossyScale;
                    Vector2 size = parentRect.rect == null ? new Vector2() : new Vector2(parentRect.rect.width, parentRect.rect.height);
                    return new Vector3(origin.x + (size.x * (rect.anchorMin.x - parentRect.pivot.x) + rect.anchoredPosition.x) * scale.x,
                        origin.y + (size.y * (rect.anchorMin.y - parentRect.pivot.y) + rect.anchoredPosition.y) * scale.y, origin.z);
                }
                return this is UiRect root ? root.WorldPosition : new Vector3();
            }
            set { if (this is UiRect rect) rect.WorldPosition = value; }
        }
        public void SetParent(UiTransform value, bool keepWorld) { parent = value; }
        public void SetAsLastSibling()
        {
            if (_parent == null) return;
            _parent.Children.Remove(this);
            _parent.Children.Add(this);
        }
    }
    internal sealed class UiRect : UiTransform
    {
        internal Vector3 WorldPosition;
        public Vector2 anchorMin { get; set; }
        public Vector2 anchorMax { get; set; }
        public Vector2 pivot { get; set; }
        public Vector2 anchoredPosition { get; set; }
        public Vector2 sizeDelta { get; set; } = new Vector2(100, 100);
        public Bounds rect
        {
            get
            {
                Bounds parentBounds = (parent as UiRect)?.rect;
                return new Bounds {
                    width = sizeDelta.x + (parentBounds?.width ?? 0) * (anchorMax.x - anchorMin.x),
                    height = sizeDelta.y + (parentBounds?.height ?? 0) * (anchorMax.y - anchorMin.y)
                };
            }
        }

        public void GetWorldCorners(Vector3[] corners)
        {
            if (corners == null || corners.Length < 4) throw new ArgumentException("four corners required", "corners");
            Vector3 p = position, scale = lossyScale;
            float left = -pivot.x * rect.width * scale.x, bottom = -pivot.y * rect.height * scale.y;
            float right = left + rect.width * scale.x, top = bottom + rect.height * scale.y;
            corners[0] = new Vector3(p.x + left, p.y + bottom, p.z);
            corners[1] = new Vector3(p.x + left, p.y + top, p.z);
            corners[2] = new Vector3(p.x + right, p.y + top, p.z);
            corners[3] = new Vector3(p.x + right, p.y + bottom, p.z);
        }
    }
    internal sealed class Bounds { public float width, height; }
    internal sealed class Border { public float x, y, z, w; }
    internal sealed class Sprite { public Border border { get; set; } = new Border(); }
    internal sealed class Tint { public float r, g, b, a = 1; }
    internal class Part { public UiGo gameObject; }
    internal enum ImageKind { Simple, Sliced }
    internal enum Align { Left, Center, Right, TopLeft }
    internal enum Overflow { Overflow, Truncate, Ellipsis }
    internal sealed class Mask : Part { }
    internal sealed class Raycaster : Part { }
    internal sealed class Group : Part
    {
        public float alpha { get; set; } = 1f;
        public bool interactable { get; set; } = true;
        public bool blocksRaycasts { get; set; } = true;
    }
    internal enum ScaleMode { ConstantPixelSize, ScaleWithScreenSize }
    internal enum MatchMode { MatchWidthOrHeight, Expand, Shrink }
    internal enum RenderMode { ScreenSpaceOverlay }
    internal sealed class Canvas : Part
    {
        public RenderMode renderMode { get; set; }
        public int sortingOrder { get; set; }
        public bool overrideSorting { get; set; }
    }
    internal sealed class Scaler : Part
    {
        public ScaleMode uiScaleMode { get; set; }
        public MatchMode screenMatchMode { get; set; }
        public Vector2 referenceResolution { get; set; }
        public float matchWidthOrHeight { get; set; } = 0.5f;
    }
    internal sealed class Image : Part
    {
        public object sprite { get; set; }
        public object color { get; set; } = new Tint { r = 1, g = 1, b = 1 };
        public bool raycastTarget { get; set; }
        public ImageKind type { get; set; }
        public UiRect rectTransform { get { return gameObject?.transform as UiRect; } }
    }
    internal sealed class Label : Part
    {
        public string text { get; set; } = "";
        public object font { get; set; }
        public object color { get; set; } = new Tint { r = 1, g = 1, b = 1 };
        public float fontSize { get; set; } = 36f;
        public bool richText { get; set; } = true;
        public bool raycastTarget { get; set; } = true;
        public Align alignment { get; set; } = Align.TopLeft;
        public Overflow overflowMode { get; set; }
    }
    internal sealed class ClickEvent
    {
        private Action _handler;
        public void AddListener(Action action) { _handler += action; }
        public void Invoke() { _handler?.Invoke(); }
    }
    internal sealed class SubmitEvent
    {
        private Action<string> _handler;
        public void AddListener(Action<string> action) { _handler += action; }
        public void Invoke(string value) { _handler?.Invoke(value); }
    }
    internal sealed class Button : Part
    {
        public ClickEvent onClick { get; } = new ClickEvent();
        public object targetGraphic { get; set; }
        public bool interactable { get; set; } = true;
    }
    internal sealed class Input : Part
    {
        internal static bool DeferActivation;
        internal bool ActivationPending;
        public string text { get; set; } = "";
        public UiRect textViewport { get; set; }
        public Label textComponent { get; set; }
        public Label placeholder { get; set; }
        public object targetGraphic { get; set; }
        public int characterLimit { get; set; }
        public bool richText { get; set; } = true;
        public bool isFocused { get; set; }
        public int caretPosition { get; set; }
        public int selectionAnchorPosition { get; set; }
        public int selectionFocusPosition { get; set; }
        public void ActivateInputField() { ActivationPending = true; if (!DeferActivation) CompleteActivation(); }
        internal void CompleteActivation()
        {
            if (!ActivationPending) return;
            ActivationPending = false;
            isFocused = true;
            caretPosition = selectionAnchorPosition = selectionFocusPosition = text.Length;
        }
        public void DeactivateInputField(bool clearSelection = false) { ActivationPending = isFocused = false; }
        public SubmitEvent onSubmit { get; } = new SubmitEvent();
    }
    internal sealed class UiGo : UnityEngine.Object
    {
        public static readonly List<UiGo> All = new List<UiGo>();
        private readonly Dictionary<Type, object> _parts = new Dictionary<Type, object>();
        public string name { get; set; }
        public bool activeSelf { get; private set; } = true;
        public bool activeInHierarchy { get { return activeSelf && (transform.parent?.gameObject.activeInHierarchy ?? true); } }
        public UiTransform transform { get; private set; }
        public UiGo(string value) { name = value; transform = new UiTransform { gameObject = this }; All.Add(this); }
        public UiGo(string value, Type[] types) : this(value)
        { foreach (Type type in types) if (type == typeof(UiRect)) transform = new UiRect { gameObject = this }; }
        public object AddComponent(Type type)
        {
            if (type == typeof(Image) || type == typeof(Label))
                if (!(transform is UiRect))
                {
                    UiTransform oldParent = transform.parent;
                    transform.parent = null;
                    transform = new UiRect { gameObject = this, parent = oldParent };
                }
            object item = Activator.CreateInstance(type);
            if (item is Part part) part.gameObject = this; _parts[type] = item; return item;
        }
        public object GetComponent(Type type) { return _parts.TryGetValue(type, out object part) ? part : null; }
        public object[] GetComponentsInChildren(Type type, bool includeInactive)
        {
            return All.Where(go => includeInactive || go.activeInHierarchy).Where(go =>
            {
                for (UiTransform node = go.transform; node != null; node = node.parent)
                    if (ReferenceEquals(node, transform)) return true;
                return false;
            }).Select(go => go.GetComponent(type)).Where(part => part != null).ToArray();
        }
        public void SetActive(bool value) { activeSelf = value; }
    }
    private sealed class Menu { public MenuButton settingsBtn; }
    private sealed class MenuButton { public Label buttonText; public Button Button; }
    private sealed class PausedMenu
    {
        private readonly PauseSwitcher _escMenuSwitcher = new PauseSwitcher();
        private readonly UiRect panelsParent;
        public PausedMenu(UiRect surface) { panelsParent = surface; }
        public UiRect Surface { get { return panelsParent; } }
        public int Resumes { get { return _escMenuSwitcher.Resumes; } }
    }
    private sealed class PauseSwitcher
    {
        public int Resumes;
        public void SwitchToGameplay() { Resumes++; }
    }
    private sealed class TitleColumn { public UiRect menuPanel; }

    internal static UiRect NativeSurface(float width = 1280, float height = 900)
    {
        var native = new UiGo("Native panels parent", new[] { typeof(UiRect) });
        native.AddComponent(typeof(Canvas));
        native.AddComponent(typeof(Scaler));
        native.AddComponent(typeof(Raycaster));
        var surface = (UiRect)native.transform;
        surface.sizeDelta = new Vector2(width, height);
        return surface;
    }

    internal static UiRect RememberPauseMenu(float width = 1280, float height = 900)
    {
        UiRect surface = NativeSurface(width, height);
        Set(typeof(NetMenus), "_menuType", typeof(PausedMenu));
        NativeMount.Remember(new PausedMenu(surface));
        return surface;
    }

    public static void Run(Action<string, bool, string> check)
    {
        var saved = new Dictionary<FieldInfo, object>();
        var lists = new Dictionary<System.Collections.IList, object[]>();
        foreach (Type type in new[] { typeof(MenuInject), typeof(NetMenus), typeof(NativeSkin), typeof(NativeMount), typeof(DecisionPanel), typeof(NetView), typeof(NetBases) })
            foreach (FieldInfo field in type.GetFields(Static))
                if (!field.IsLiteral && !field.IsInitOnly) saved[field] = field.GetValue(null);
                else if (field.IsInitOnly && field.GetValue(null) is System.Collections.IList list)
                { var copy = new object[list.Count]; list.CopyTo(copy, 0); lists[list] = copy; }
        try
        {
            Bind(typeof(MenuInject)); Bind(typeof(NetMenus));
            NativeEntryPlacementRegressionTests.Run(check);
            RoomPopupOcclusionRegressionTests.Run(check);
            SkinLifecycle(check);
            RoomNavigation(check);
            HostHeadquartersRecovery(check);
            SelfTestResultRecovery(check);
            InviteWording(check);
            LabelsAndInputs(check);
            FeedbackAndHistory(check);
            ChatReceiptRegressionTests.Run(check);
            GuestTradeActions(check);
            PopupVisibility(check);
            PopupOwnership(check);
            ChatBoundaries(check);
            ChatMeasuredPaginationRegressionTests.Run(check);
            ViewportAndScale(check);
            UiPresentationPolishRegressionTests.Run(check);
            TextBoundaries(check);
            UiConsolidationRegressionTests.Run(check);
        }
        finally
        {
            foreach (var field in saved) field.Key.SetValue(null, field.Value);
            foreach (var entry in lists)
            {
                if (entry.Key.IsFixedSize)
                { for (int i = 0; i < entry.Value.Length; i++) entry.Key[i] = entry.Value[i]; }
                else { entry.Key.Clear(); foreach (object value in entry.Value) entry.Key.Add(value); }
            }
            UiGo.All.Clear();
        }
    }

    private static void RoomNavigation(Action<string, bool, string> check)
    {
        var oldPeers = NetPeerRegistry.Snapshot();
        try
        {
            NetPeerRegistry.Reset();
            var host = NetPeerRegistry.Join("房主", "ui-nav-host");
            NetMenus.MySeat = () => host.Owner;
            NetMenus.Hosting = () => true;
            NetMenus.SessionActive = () => true;
            NetMenus.ConnectionPending = () => false;
            Set(typeof(NetMenus), "_bound", true);
            Set(typeof(NetMenus), "_root", null);
            Set(typeof(NetMenus), "_tab", 0);
            UiGo.All.Clear();
            var pausedMenu = new PausedMenu(NativeSurface(720, 640));
            Set(typeof(NetMenus), "_menuType", typeof(PausedMenu));
            NativeMount.Remember(pausedMenu);
            NetMenus.Open();
            var root = (UiGo)typeof(NetMenus).GetField("_root", Static).GetValue(null);
            object tabs = typeof(NetMenus).GetField("_tabs", Static).GetValue(null);
            check("Room UI: the panel mounts on the native pause canvas and fits its logical viewport",
                ReferenceEquals(root.transform.parent, pausedMenu.Surface) && root.GetComponent(typeof(Canvas)) == null
                && UiGo.All.Any(go => go.name == "Panel" && go.transform.localScale.x < 1f
                    && ((UiRect)go.transform).sizeDelta.y * go.transform.localScale.y < pausedMenu.Surface.rect.height),
                "a compact native parent scales the whole panel instead of creating an extra canvas or clipping the footer");
            check("UI placement: mounting raises the room above existing native menu siblings",
                ReferenceEquals(pausedMenu.Surface.Children.LastOrDefault(), root.transform),
                "native controls must not paint or receive raycasts over the room");
            NetMenus.Close();
            var laterNative = new UiGo("later native child");
            laterNative.transform.parent = pausedMenu.Surface;
            NetMenus.Open();
            check("UI placement: reopening raises the retained room above later native siblings",
                ReferenceEquals(pausedMenu.Surface.Children.LastOrDefault(), root.transform)
                    && root.activeInHierarchy && ReferenceEquals(root.transform.parent, pausedMenu.Surface),
                "reusing the panel must restore both its visibility and drawing order");
            NetMenus.ShowDiag = () => {
                NetMenus.ActionFailed = true;
                NetMenus.ShowRoomFeedback("自检暂时无法显示。");
            };
            Call(typeof(NetMenus), "RebuildPanel");
            var diag = ActiveRoomLabels().Single(label => label.text == "联机自检");
            var pacing = ActiveRoomLabels().Single(label => label.text == "开启低延迟");
            var diagRect = (UiRect)diag.gameObject.transform.parent;
            var pacingRect = (UiRect)pacing.gameObject.transform.parent;
            int fpsBefore = Application.targetFrameRate;
            ((Button)pacingRect.gameObject.GetComponent(typeof(Button))).onClick.Invoke();
            check("Room UI: low latency is separate from diagnostics and cannot start before synchronization",
                diagRect.anchoredPosition.x + diagRect.sizeDelta.x / 2 < pacingRect.anchoredPosition.x - pacingRect.sizeDelta.x / 2
                && NetMenus.PanelOpen && !NetFramePacing.Enabled && Application.targetFrameRate == fpsBefore
                && ActiveRoomLabels().Any(label => label.text.Contains("完成同步")), "waiting for a guest");
            ((Button)diag.gameObject.transform.parent.gameObject.GetComponent(typeof(Button))).onClick.Invoke();
            check("Room UI: a native dialog failure keeps its originating page and reason visible",
                NetMenus.PanelOpen && ActiveRoomLabels().Any(label => label.text == "自检暂时无法显示。"),
                "the UI must not vanish when the original popup could not open");
            var names = UiGo.All.Select(go => go.GetComponent(typeof(Label)) as Label)
                .Where(label => label != null).ToList();
            check("Room UI: chat is reachable in a room waiting for its first guest",
                names.Any(label => label.text.Contains("聊天")
                    && label.gameObject.transform.parent?.gameObject.GetComponent(typeof(Button)) is Button),
                "the navigation remains predictable while a room fills");
            Call(typeof(NetMenus), "SwitchTab", 2);
            check("Room UI: navigation changes the body without recreating the room shell",
                ReferenceEquals(root, typeof(NetMenus).GetField("_root", Static).GetValue(null))
                && ReferenceEquals(tabs, typeof(NetMenus).GetField("_tabs", Static).GetValue(null)),
                "switching pages must retain the mounted canvas, header and focusable tabs");
            NetPeer firstGuest = NetPeerRegistry.Join("第一位客机", "ui-nav-1");
            NetMenus.MySeat = () => firstGuest.Owner;
            NetMenus.Hosting = () => false;
            Call(typeof(NetMenus), "TickRefresh", 1f);
            check("两人房：关系和聊天入口均可见",
                ActiveRoomLabels().Any(label => label.text == "玩家") && ActiveRoomLabels().Any(label => label.text == "聊天"),
                "two-player guest has both functions without host administration");
            check("Native player map: guest navigation relies on the native world map without a duplicate tactical page",
                !ActiveRoomLabels().Any(label => label.text == "态势" || label.text == "• 态势"),
                "the multiplayer menu must not add a second character-grid world view");
            Call(typeof(NetMenus), "SwitchTab", 1);
            check("Room UI: food and ammunition gifts are available on the host's diplomacy card",
                ActiveRoomLabels().Any(label => label.text == "赠粮 ×10")
                && ActiveRoomLabels().Any(label => label.text == "赠弹 ×10"),
                "the guest can find both existing gifts next to their actual recipient");
            NetMenus.MySeat = () => host.Owner;
            NetMenus.Hosting = () => true;
            Call(typeof(NetMenus), "TickRefresh", 1f);
            for (int i = 2; i < 8; i++)
                NetPeerRegistry.Join("很长的玩家昵称 <color=red> 长昵称 " + i, "ui-nav-" + i);
            Call(typeof(NetMenus), "SwitchTab", 1);
            Call(typeof(NetMenus), "TickRefresh", 1f);
            check("Room UI: the host can scan all eight online seats in one page",
                ActiveRoomLabels().Count(label => label.text == "在线" && ((UiRect)label.gameObject.transform).anchoredPosition.x == -132) == 8
                    && ActiveRoomLabels().Any(label => label.text.Contains("在线 8 / 8"))
                    && ActiveRoomLabels().All(label => !label.text.Contains("<color=red>"))
                    && ActiveRoomLabels().Where(label => label.text.StartsWith("很长"))
                        .All(label => NativeTypography.Fits(label, label.text,
                            ((UiRect)label.gameObject.transform).sizeDelta.x,
                            ((UiRect)label.gameObject.transform).sizeDelta.y, label.fontSize)),
                "the full roster is present and player text is not interpreted as TMP markup");
            VerifyRoomGeometry(check, "eight-seat host roster");
            foreach (int tab in new[] { 1, 2, 4, 3, 0 })
            {
                Call(typeof(NetMenus), "SwitchTab", tab);
                VerifyRoomGeometry(check, "host tab " + tab);
            }
            bool hostHasNoBoard = !ActiveRoomLabels().Any(label => label.text == "态势");
            NetMenus.Hosting = () => false;
            Call(typeof(NetMenus), "TickRefresh", 1f);
            Call(typeof(NetMenus), "SwitchTab", 4);
            VerifyRoomGeometry(check, "guest overview");
            check("Room UI: guests keep chat and diplomacy without host management or a duplicate map",
                hostHasNoBoard && ActiveRoomLabels().Any(label => label.text == "• 聊天")
                && !ActiveRoomLabels().Any(label => label.text == "态势")
                && !ActiveRoomLabels().Any(label => label.text == "管理"),
                "role changes replace only the navigation and body");
            foreach (Vector2 viewport in new[] { new Vector2(1280, 900), new Vector2(720, 640),
                new Vector2(640, 480), new Vector2(2560, 1080) })
            {
                pausedMenu.Surface.sizeDelta = viewport;
                foreach (bool isHost in new[] { true, false })
                {
                    NetMenus.Hosting = () => isHost; NetMenus.Open();
                    foreach (int tab in isHost ? new[] { 0, 1, 2, 3, 4 } : new[] { 0, 1, 2, 4 })
                    {
                        Call(typeof(NetMenus), "SwitchTab", tab);
                        VerifyRoomGeometry(check, (isHost ? "host" : "guest") + " tab " + tab
                            + " at " + viewport.x + "x" + viewport.y);
                    }
                }
            }
            pausedMenu.Surface.sizeDelta = new Vector2(720, 640);
            Call(typeof(NetMenus), "FitPanel"); Call(typeof(NetMenus), "SwitchTab", 4);
            bool escapeConsumed = !NetMenus.NativeEscapePrefix();
            check("Room UI: Esc first closes the room page and leaves the native pause menu in control",
                escapeConsumed && !NetMenus.PanelOpen && NetMenus.NativeEscapePrefix() && pausedMenu.Resumes == 0,
                "one cancel action cannot close both layers");
            // EscMenuKeyboardController calls HideChildPanel while the native settings window is open.
            var settings = new UiGo("SettingsWindow", new[] { typeof(UiRect) });
            settings.transform.parent = pausedMenu.Surface;
            NetMenus.Open();
            bool otherMenuAllowed = NetMenus.NativeChildEscapePrefix(new PausedMenu(NativeSurface()));
            check("Room UI: a different pause menu cannot dismiss the current room over settings",
                otherMenuAllowed && NetMenus.PanelOpen && settings.activeInHierarchy,
                "only the menu hosting the room may consume its child-panel Escape");
            bool firstHideAllowed = NetMenus.NativeChildEscapePrefix(pausedMenu);
            check("Room UI: the first Escape above native settings dismisses only the room",
                !firstHideAllowed && !NetMenus.PanelOpen && settings.activeInHierarchy && pausedMenu.Resumes == 0,
                "HideChildPanel must be suppressed until the overlay closes");
            bool secondHideAllowed = NetMenus.NativeChildEscapePrefix(pausedMenu);
            check("Room UI: the second Escape passes through to native settings",
                secondHideAllowed && !NetMenus.PanelOpen && pausedMenu.Resumes == 0,
                "the game can now close its own child without resuming the world");
            settings.SetActive(false);
            NetMenus.Open(); NetMenus.ReturnToWorld();
            check("Room UI: entering native HQ selection can clear both modal and pause layers",
                !NetMenus.PanelOpen && pausedMenu.Resumes == 1,
                "the native world selector must not sit behind the original pause canvas");
            NetMenus.ResetRoom();
            check("Room UI: ending a session retires its interactive view immediately",
                !root.activeSelf && !NetMenus.PanelOpen,
                "destroy is deferred in Unity, so retire before stale clicks can be routed");

            NetMenus.ConnectionPending = () => true;
            NetMenus.Open();
            VerifyRoomGeometry(check, "guest connection progress");
            bool pending = ActiveRoomLabels().Any(label => label.text == "退出连接");
            NetMenus.ConnectionPending = () => false;
            Call(typeof(NetMenus), "TickRefresh", 0.1f);
            check("Room UI: finishing a join retires the progress view and exposes the guest pages",
                pending && !ActiveRoomLabels().Any(label => label.text == "退出连接")
                && ActiveRoomLabels().Any(label => label.text == "玩家")
                && ActiveRoomLabels().Any(label => label.text == "聊天"),
                "connection stage transitions are not stuck behind a build-time role");
        }
        finally
        {
            NetMenus.ResetRoom();
            NativeMount.Reset();
            NetPeerRegistry.Reset();
            NetPeerRegistry.ApplyRoster(oldPeers);
            UiGo.All.Clear();
        }
    }

    private static List<Label> ActiveRoomLabels()
    {
        return UiGo.All.Where(go => go.activeInHierarchy)
            .Select(go => go.GetComponent(typeof(Label)) as Label).Where(label => label != null).ToList();
    }

    private static void HostHeadquartersRecovery(Action<string, bool, string> check)
    {
        NetBases.Reset();
        NetMenus.Hosting = () => true; NetMenus.MySeat = () => "ui-rebuild-host";
        NetMenus.SessionActive = () => true; NetMenus.ConnectionPending = () => false;
        Set(typeof(NetMenus), "_root", null); Set(typeof(NetMenus), "_tab", 0);
        var menu = new PausedMenu(NativeSurface());
        Set(typeof(NetMenus), "_menuType", typeof(PausedMenu)); NativeMount.Remember(menu);
        int claims = 0;
        NetMenus.ClaimBase = () => { claims++; NetMenus.ReturnToWorld(); };
        NetBases.Register("ui-rebuild-hq", "ui-rebuild-host", 0, 0, null);
        NetMenus.Open();
        check("Room UI: a host with a live headquarters is not offered another founding action",
            !ActiveRoomLabels().Any(label => label.text == "重建总部" || label.text == "迁移总部"),
            "the existing authoritative headquarters and starting resources remain untouched");
        NetBases.Fallen("ui-rebuild-hq", 4);
        Call(typeof(NetMenus), "TickRefresh", 1f);
        Label rebuild = ActiveRoomLabels().FirstOrDefault(label => label.text == "重建总部");
        var button = rebuild?.gameObject.transform.parent.gameObject.GetComponent(typeof(Button)) as Button;
        check("Room UI: losing the host headquarters exposes rebuilding in an already open overview",
            button != null && button.interactable, "the host must recover without reconnecting or reopening the page");
        if (button != null && button.interactable) button.onClick.Invoke();
        check("Room UI: the host rebuild control invokes the claim route and leaves the native pause layer once",
            claims == 1 && !NetMenus.PanelOpen && menu.Resumes == 1,
            "claims=" + claims + " resumes=" + menu.Resumes);
        NetMenus.Hosting = () => false; NetMenus.MySeat = () => "ui-rebuild-guest";
        NetMenus.Open();
        bool canChoose = ActiveRoomLabels().Any(label => label.text == "选择总部")
            && !ActiveRoomLabels().Any(label => label.text == "重建总部");
        NetBases.Register("ui-guest-home", "ui-rebuild-guest", 10, 10, null);
        Call(typeof(NetMenus), "TickRefresh", 1f);
        check("Room UI: headquarters actions follow each local role and authoritative home",
            canChoose && ActiveRoomLabels().Any(label => label.text == "迁移总部")
                && !ActiveRoomLabels().Any(label => label.text == "选择总部" || label.text == "重建总部"),
            "a guest chooses before its first HQ and relocates only after an authoritative record arrives");
        NetMenus.Close(); NetBases.Reset(); NativeMount.Reset();
    }

    private static void SelfTestResultRecovery(Action<string, bool, string> check)
    {
        PropertyInfo last = typeof(NetSelfTest).GetProperty("LastResult");
        object previous = last.GetValue(null);
        PropertyInfo running = typeof(NetSelfTest).GetProperty("Running");
        object previousRunning = running.GetValue(null);
        float previousTime = UnityEngine.Time.unscaledTime;
        object oldNotice = typeof(NetPatches).GetField("_notice", Static).GetValue(null);
        object oldUntil = typeof(NetPatches).GetField("_noticeUntil", Static).GetValue(null);
        object oldRevision = typeof(NetPatches).GetField("_noticeRevision", Static).GetValue(null);
        object oldGeneration = typeof(NetPatches).GetField("_roomGeneration", Static).GetValue(null);
        var popup = new NativeDialogOverhaulRegressionTests.Popup();
        try
        {
            DecisionPanel.Reset();
            Set(typeof(DecisionPanel), "_popup", popup);
            Set(typeof(DecisionPanel), "_settingsType", typeof(NativeDialogOverhaulRegressionTests.Button));
            Set(typeof(DecisionPanel), "_popupShow", popup.GetType().GetMethod("Show"));
            Set(typeof(DecisionPanel), "_settingsText", typeof(NativeDialogOverhaulRegressionTests.Button).GetMethod("SetText"));
            Set(typeof(DecisionPanel), "_settingsAction", typeof(NativeDialogOverhaulRegressionTests.Button).GetMethod("SetAction"));
            var report = new NetSelfTest.Result { Passed = false, Summary = "模拟客机未通过：协议握手。详细结果保留。" };
            last.GetSetMethod(true).Invoke(null, new object[] { report });
            running.GetSetMethod(true).Invoke(null, new object[] { false });
            NetMenus.Hosting = () => true; NetMenus.SessionActive = () => true; NetMenus.ConnectionPending = () => false;
            Set(typeof(NetMenus), "_root", null); Set(typeof(NetMenus), "_tab", 3);
            RememberPauseMenu();
            NetMenus.Open();
            Label entry = ActiveRoomLabels().FirstOrDefault(label => label.text == "查看最近自检结果");
            var button = entry?.gameObject.transform.parent.gameObject.GetComponent(typeof(Button)) as Button;
            check("Room UI: a completed simulated guest result has a visible review entry",
                button != null && button.interactable, "reviewing a result must not require running the test again");
            popup.FailNext = true;
            if (button != null && button.interactable) button.onClick.Invoke();
            check("Room UI: an immediately unavailable self-test result preserves its report and explains the outcome",
                BoardPanel.LastFallback == report.Summary && NetPatches.NoticeLine().Contains("未通过")
                    && ReferenceEquals(last.GetValue(null), report) && !(bool)running.GetValue(null) && NetMenus.PanelOpen,
                "the failure cannot discard the result or silently start another simulated connection");
            NetMenus.Open();
            entry = ActiveRoomLabels().FirstOrDefault(label => label.text == "查看最近自检结果");
            button = entry?.gameObject.transform.parent.gameObject.GetComponent(typeof(Button)) as Button;
            popup.FailNext = false;
            popup.Show("Original story", new NativeDialogOverhaulRegressionTests.Button[0], "story");
            if (button != null && button.interactable) button.onClick.Invoke();
            check("Room UI: the native story blocks a click on the review entry underneath",
                button != null && button.interactable && NetMenus.PanelOpen && popup.Open && popup.Body == "Original story"
                    && BoardPanel.LastFallback == report.Summary,
                "a covered review control must not queue a second report");
            // A background simulation can finish while a story owns the popup.
            NetPatches.ShowSelfTestResult();
            bool queued = popup.Open && popup.Body == "Original story" && BoardPanel.LastFallback == "";
            int attempts = popup.Attempts;
            popup.ResetPopup();
            for (int i = 0; i < 3; i++)
            { UnityEngine.Time.unscaledTime += 3f; popup.FailNext = true; DecisionPanel.Tick(); }
            check("Room UI: deferred self-test rendering failure retains the full outcome for review",
                queued && popup.Attempts - attempts == 3 && BoardPanel.LastFallback == report.Summary
                    && NetPatches.NoticeLine().Contains("未通过") && ReferenceEquals(NetSelfTest.LastResult, report),
                "queued=" + queued + " attempts=" + (popup.Attempts - attempts) + " notice=" + NetPatches.NoticeLine());
            popup.FailNext = false; NetMenus.Open();
            entry = ActiveRoomLabels().FirstOrDefault(label => label.text == "查看最近自检结果");
            button = entry?.gameObject.transform.parent.gameObject.GetComponent(typeof(Button)) as Button;
            if (button != null && button.interactable) button.onClick.Invoke();
            check("Room UI: reviewing a retained self-test result opens the same result after native recovery",
                popup.Open && popup.Body.Contains(report.Summary) && !NetSelfTest.Running,
                "review uses the retained result instead of rerunning or replacing it");
            popup.Press("知道了"); NetMenus.Open();
            running.GetSetMethod(true).Invoke(null, new object[] { true });
            Call(typeof(NetMenus), "TickRefresh", 1f);
            entry = ActiveRoomLabels().FirstOrDefault(label => label.text == "查看最近自检结果");
            button = entry?.gameObject.transform.parent.gameObject.GetComponent(typeof(Button)) as Button;
            bool disabledWhileRunning = button != null && !button.interactable;
            running.GetSetMethod(true).Invoke(null, new object[] { false });
            Call(typeof(NetMenus), "TickRefresh", 1f);
            entry = ActiveRoomLabels().FirstOrDefault(label => label.text == "查看最近自检结果");
            button = entry?.gameObject.transform.parent.gameObject.GetComponent(typeof(Button)) as Button;
            check("Room UI: an open admin page updates result availability when a simulation starts and ends",
                disabledWhileRunning && button != null && button.interactable,
                "review is unavailable during a new test and returns without reopening the page");
            NetMenus.Close();
            popup.Show("Unrelated native story", new NativeDialogOverhaulRegressionTests.Button[0], "story");
            NetPatches.ShowSelfTestResult();
            var replacement = new NetSelfTest.Result { Passed = true, Summary = "更新的模拟结果" };
            last.GetSetMethod(true).Invoke(null, new object[] { replacement });
            DecisionPanel.Tick();
            bool storyPreserved = popup.Open && popup.Body == "Unrelated native story";
            popup.ResetPopup(); DecisionPanel.Tick();
            check("Room UI: a superseded simulated result is removed while its native host is busy",
                storyPreserved && !popup.Open && ReferenceEquals(last.GetValue(null), replacement),
                "the previous test cannot appear after the next result has replaced it");
            NetPatches.ShowSelfTestResult();
            bool visibleBeforeRoomChange = popup.Open && popup.Body.Contains(replacement.Summary);
            Set(typeof(NetPatches), "_roomGeneration", (int)oldGeneration + 1);
            DecisionPanel.Tick();
            check("Room UI: ending a room retires its visible simulated-result window",
                visibleBeforeRoomChange && !popup.Open, "room-scoped reports cannot remain over a successor room");
        }
        finally
        {
            DecisionPanel.Reset(); NetMenus.Close(); NativeMount.Reset();
            last.GetSetMethod(true).Invoke(null, new[] { previous });
            running.GetSetMethod(true).Invoke(null, new[] { previousRunning });
            UnityEngine.Time.unscaledTime = previousTime;
            Set(typeof(NetPatches), "_notice", oldNotice);
            Set(typeof(NetPatches), "_noticeUntil", oldUntil);
            Set(typeof(NetPatches), "_noticeRevision", oldRevision);
            Set(typeof(NetPatches), "_roomGeneration", oldGeneration);
        }
    }

    private static void InviteWording(Action<string, bool, string> check)
    {
        string sample = "ABC234";
        string directory = NetPatches.CopiedInviteHint(sample, true);
        string relay = NetPatches.CopiedInviteHint(sample, false);
        string lan = NetPatches.CopiedInviteHint("192.168.1.2:7777", false);
        check("Room UI: lookalike directory and relay codes point to their actual join routes",
            directory.Contains("房间号") && directory.Contains("查找房间") && directory.Contains(sample)
            && relay.Contains("中转码") && relay.Contains("直接加入") && relay.Contains(sample)
            && lan.Contains("直接加入") && lan.Contains("192.168.1.2:7777"),
            "two different six-character codes cannot be classified by shape");
    }

    private static void VerifyRoomGeometry(Action<string, bool, string> check, string page)
    {
        var items = UiGo.All.Where(go => go.activeInHierarchy)
            .Select(go => new { Go = go, Button = go.GetComponent(typeof(Button)) as Button,
                Label = go.GetComponent(typeof(Label)) as Label, Input = go.GetComponent(typeof(Input)) as Input })
            .Where(item => item.Button != null || item.Input != null
                || item.Label != null && item.Go.transform.parent?.gameObject.GetComponent(typeof(Button)) == null
                    && item.Go.transform.parent?.gameObject.name != "Text Area").ToList();
        var bounds = items.Select(item => (UiRect)item.Go.transform).ToList();
        bool fit = bounds.All(rect => Math.Abs(rect.anchoredPosition.x) + rect.sizeDelta.x / 2 <= 420.01
            && Math.Abs(rect.anchoredPosition.y) + rect.sizeDelta.y / 2 <= 372.01);
        bool overlap = false;
        string collision = "";
        for (int i = 0; i < bounds.Count && !overlap; i++)
        for (int j = i + 1; j < bounds.Count && !overlap; j++)
        {
            UiRect a = bounds[i], b = bounds[j];
            overlap = Math.Abs(a.anchoredPosition.x - b.anchoredPosition.x) + 0.1
                    < (a.sizeDelta.x + b.sizeDelta.x) / 2
                && Math.Abs(a.anchoredPosition.y - b.anchoredPosition.y) + 0.1
                    < (a.sizeDelta.y + b.sizeDelta.y) / 2;
            if (overlap) collision = " @ " + a.anchoredPosition.x + "," + a.anchoredPosition.y
                + " vs. " + b.anchoredPosition.x + "," + b.anchoredPosition.y;
        }
        check("Room UI: generated layout and click targets fit " + page,
            fit && !overlap && items.Where(item => item.Button != null)
                .All(item => item.Button.targetGraphic is Image image && image.raycastTarget
                    && UiGo.All.Any(child => child.transform.parent?.gameObject == item.Go
                        && child.GetComponent(typeof(Label)) is Label caption
                        && caption.alignment == (item.Go.name == "Player identity" ? Align.Left : Align.Center) && !caption.raycastTarget)),
            "all labels, fields and buttons have independent space and a native click surface" + collision);
    }
    private static void Bind(Type type)
    {
        Set(type, "_goType", typeof(UiGo)); Set(type, "_textType", typeof(Label));
        Set(type, "_imageType", typeof(Image)); Set(type, "_buttonType", typeof(Button)); Set(type, "_inputType", typeof(Input));
        Set(type, "_transformType", typeof(UiTransform));
        if (type.GetField("_rectType", Static) != null) Set(type, "_rectType", typeof(UiRect));
        Set(type, type == typeof(MenuInject) ? "_goTransformProp" : "_goTransform", typeof(UiGo).GetProperty("transform"));
        Set(type, "_setParent", typeof(UiTransform).GetMethod("SetParent"));
        Set(type, "_addComponent", typeof(UiGo).GetMethod("AddComponent"));
        foreach (string property in new[] { "sizeDelta", "anchorMin", "anchorMax", "pivot", "anchoredPosition" })
        {
            string field = property == "anchoredPosition" ? "_anchoredPos" : "_" + property;
            Set(type, field, typeof(UiRect).GetProperty(property));
        }
    }

    private static void GuestTradeActions(Action<string, bool, string> check)
    {
        Func<bool> hosting = NetMenus.Hosting;
        try
        {
            UiGo.All.Clear(); NetMenus.Hosting = () => false;
            Call(typeof(NetMenus), "BuildTrade", new UiGo("GuestTradePanel"));
            Label label = UiGo.All.Select(go => go.GetComponent(typeof(Label)) as Label)
                .FirstOrDefault(text => text != null && text.text == "召回车队");
            check("UI art: guests have a reachable native-style convoy recall button",
                label?.gameObject.transform.parent?.gameObject.GetComponent(typeof(Button)) is Button,
                "guest trade must expose the same authoritative recall action");
        }
        finally { NetMenus.Hosting = hosting; UiGo.All.Clear(); }
    }
    private static void SkinLifecycle(Action<string, bool, string> check)
    {
        NativeSkin.Reset();
        var firstFont = new UnityEngine.Object(); var nextFont = new UnityEngine.Object();
        var first = new Menu { settingsBtn = new MenuButton { buttonText = new Label { font = firstFont } } };
        NativeSkin.Capture(first);
        var next = new Menu { settingsBtn = new MenuButton { buttonText = new Label { font = nextFont },
            Button = new Button { targetGraphic = new Image { sprite = new Sprite() } } } };
        NativeSkin.Ensure(next);
        check("UI art: a partial native skin capture can acquire missing button material later",
            NativeSkin.HasButtonSprite, "partial capture must not permanently lock the fallback skin");
        UnityEngine.Object.Destroy(firstFont);
        Set(typeof(NativeSkin), "_font", firstFont); Set(typeof(NativeSkin), "_panelSprite", new Sprite());
        NativeSkin.Ensure(next);
        check("UI art: a destroyed scene font is recaptured from the current native menu",
            ReferenceEquals(NativeSkin.Font, nextFont), "next-scene font must replace the destroyed reference");
        var tint = new Tint { r = 0.1f, g = 0.12f, b = 0.15f };
        Set(typeof(NativeSkin), "_inputSprite", new Sprite()); Set(typeof(NativeSkin), "_panelColor", tint);
        var inputImage = new Image(); NativeSkin.SkinInputImage(inputImage);
        check("UI art: native input backgrounds carry their source tint instead of default white",
            ReferenceEquals(inputImage.color, tint), "copied sprites and their tint form one visual material");
    }
    private static void LabelsAndInputs(Action<string, bool, string> check)
    {
        var currentFont = new UnityEngine.Object(); var deadFont = new UnityEngine.Object(); UnityEngine.Object.Destroy(deadFont);
        var tint = new Tint { r = 0.75f, g = 0.8f, b = 0.85f };
        Set(typeof(NativeSkin), "_font", currentFont); Set(typeof(NativeSkin), "_textColor", tint);
        foreach (Type type in new[] { typeof(MenuInject), typeof(NetMenus) })
        {
            Set(type, "_fontAsset", deadFont);
            var label = (Label)Call(type, "Text", null, "中文标题", 14, 0f, 0f, 100f, 24f, "Left");
            check("UI art: " + type.Name + " labels use a live native font after a scene change",
                ReferenceEquals(label.font, currentFont), "dead cache cannot outrank the current skin");
            check("UI art: " + type.Name + " labels retain the native text tint",
                ReferenceEquals(label.color, tint), "text and panel stay in the same native palette");
            check("UI art: " + type.Name + " fixed labels contain overflow inside their own rectangle",
                label.overflowMode != Overflow.Overflow, "long dynamic content cannot paint over neighboring controls");
        }
        var input = (Input)Call(typeof(NetMenus), "ChatInputBox", null, "输入消息", 0f, 0f, 360f);
        check("UI art: chat assigns a real RectTransform viewport for caret and text clipping",
            input.textViewport != null, "a plain Transform is rejected by the native typed slot");
        check("UI art: chat placeholders match the live CJK font and input type size",
            input.placeholder != null && ReferenceEquals(input.placeholder.font, currentFont) && input.placeholder.fontSize == 14f,
            "placeholder must not keep the default 36-point TMP font");
        check("UI art: chat editing is plain text with the supported message length",
            input.characterLimit == NetChat.MaxTextLength && !input.richText && !input.textComponent.richText,
            "literal text must not disappear into formatting tags");
        var selected = new Sprite { border = new Border { y = 20, w = 20 } };
        Set(typeof(NativeSkin), "_buttonSprite", selected); Set(typeof(NativeSkin), "_sliceButtons", true);
        Set(typeof(NativeSkin), "_buttonBorderV", 40f);
        var buttonGo = (UiGo)Call(typeof(NetMenus), "SmallButton", null, "短按钮", 0f, 0f, 56f, 26f, (Action)(() => { }));
        check("UI art: small native button skins evaluate slicing against their final height",
            ((Image)buttonGo.GetComponent(typeof(Image))).type == ImageKind.Simple, "40-pixel borders do not fit a 26-pixel control");
    }
    private static void FeedbackAndHistory(Action<string, bool, string> check)
    {
        bool emptySucceeded = (bool)Call(typeof(NetMenus), "Run", new object[] { null });
        check("UI art: an unavailable button action cannot report success", !emptySucceeded, "missing callback is not a completed action");
        UiGo.All.Clear();
        Call(typeof(NetMenus), "Button", null, "派车队", 0f, 0f, 180f, 44f, (Action)(() => { }));
        var button = (Button)UiGo.All.First(g => g.name == "Button").GetComponent(typeof(Button));
        button.onClick.Invoke();
        var feedback = (Label)UiGo.All.First(g => g.name == "Label").GetComponent(typeof(Label));
        check("UI art: generic button feedback never claims a remote operation already executed",
            !feedback.text.Contains("已执行") && !feedback.text.Contains("已发送"), "feedback=" + feedback.text);
        Call(typeof(NetMenus), "Button", null, "拒绝的请求", 0f, 0f, 180f, 44f, (Action)(() => NetMenus.ActionFailed = true));
        var refused = (Button)UiGo.All.Last(g => g.name == "Button").GetComponent(typeof(Button));
        var receipt = new Label();
        Set(typeof(NetMenus), "_noticeLabel", receipt);
        refused.onClick.Invoke();
        var refusal = (Label)UiGo.All.Last(g => g.name == "Label").GetComponent(typeof(Label));
        check("UI art: a refused button action displays failure rather than submitted success",
            receipt.text.Contains("未提交") && refusal.text == "拒绝的请求", "feedback=" + receipt.text);
        UiGo.All.Clear(); Call(typeof(NetMenus), "BuildChat", new UiGo("chat panel"));
        var chat = (Input)typeof(NetMenus).GetField("_chatInput", Static).GetValue(null);
        int sent = 0, submission = 0;
        NetMenus.SendChat = (value, id) => { submission = id; if (value == "hello") sent++; };
        chat.text = "hello"; chat.onSubmit.Invoke(chat.text);
        check("UI art: the chat field submits once through its native Enter event",
            sent == 1, "sent=" + sent);
        check("UI art: a submitted chat draft remains until its host echo arrives",
            chat.text == "hello", "a local send is not a host acceptance");
        var sendButton = (UiGo)typeof(NetMenus).GetField("_sendChatButton", Static).GetValue(null);
        check("Room UI: pending chat disables the send button while keeping the field editable",
            !((Button)sendButton.GetComponent(typeof(Button))).interactable && chat.text == "hello",
            "the same command cannot be resubmitted until a receipt or timeout");
        ChatBroadcastDoesNotAcknowledge(check, chat);
        int rejected = submission;
        NetMenus.AcknowledgeChat(rejected, false, "发送太快");
        check("UI art: rejected chat keeps its complete editable draft", chat.text == "hello", "rejection cannot erase typed text");
        chat.onSubmit.Invoke(chat.text);
        NetMenus.AcknowledgeChat(rejected, true, null);
        check("Room UI: a late receipt cannot acknowledge a later submission with identical text",
            submission != rejected && chat.text == "hello" && !((Button)sendButton.GetComponent(typeof(Button))).interactable,
            "only the new submission id can release the draft");
        NetMenus.AcknowledgeChat(submission, true, null);
        check("UI art: a matching host echo clears the submitted draft", chat.text == "", "clear only after the authoritative line");
        chat.text = "first"; chat.onSubmit.Invoke(chat.text); chat.text = "newer draft";
        NetMenus.AcknowledgeChat(submission, true, null);
        check("UI art: a delayed chat echo cannot erase text entered afterwards", chat.text == "newer draft", "retain the newer composition");
        chat.text = "unsubmitted draft"; NetMenus.Close();
        Call(typeof(NetMenus), "BuildChat", new UiGo("reopened chat panel"));
        var reopened = (Input)typeof(NetMenus).GetField("_chatInput", Static).GetValue(null);
        check("UI art: closing and rebuilding the chat page preserves an unsent draft",
            reopened.text == "unsubmitted draft", "draft=" + reopened.text);
        var history = Enumerable.Range(0, 40).Select(i => "message " + i.ToString("00")).ToList();
        NetMenus.ChatHistory = () => history;
        UiGo.All.Clear(); Call(typeof(NetMenus), "BuildChat", new UiGo("history panel"));
        var olderLabel = UiGo.All.Select(g => g.GetComponent(typeof(Label)) as Label)
            .FirstOrDefault(label => label != null && label.text.Contains("较早"));
        var older = olderLabel?.gameObject.transform.parent?.gameObject.GetComponent(typeof(Button)) as Button;
        var seen = new HashSet<string>();
        for (int page = 0; page < 10; page++)
        {
            var visible = (Label)typeof(NetMenus).GetField("_chatHistoryLabel", Static).GetValue(null);
            foreach (string message in history) if (visible.text.Contains(message)) seen.Add(message);
            if (older == null || !older.interactable) break; older.onClick.Invoke();
        }
        check("UI art: every retained chat message is reachable through the visible history controls",
            seen.Count == 40, "reachable messages=" + seen.Count + "/40");
    }

    private static void ChatBroadcastDoesNotAcknowledge(Action<string, bool, string> check, Input chat)
    {
        var oldSession = typeof(NetPatches).GetField("_session", Static).GetValue(null);
        var oldHosting = typeof(NetPatches).GetField("_hosting", Static).GetValue(null);
        using (var session = new NetSession(NetRole.Client, ModPackInfo.Version))
        {
            try
            {
                Set(typeof(NetPatches), "_session", session);
                Set(typeof(NetPatches), "_hosting", false);
                Call(typeof(NetPatches), "Wire", session);
                string owner = NetMenus.MySeat == null ? null : NetMenus.MySeat();
                string broadcast = NetPeerRegistry.NameOf(owner) + "：hello";
                typeof(NetSession).GetMethod("Dispatch", BindingFlags.Instance | BindingFlags.NonPublic)
                    .Invoke(session, new object[] { new NetMessage(NetMsg.Chat, new NetWriter().Text(broadcast).Build()) });
                check("Room UI: a matching broadcast cannot acknowledge a local chat draft",
                    chat.text == "hello" && NetChat.History.Contains(broadcast), "draft=" + chat.text);
            }
            finally
            {
                Set(typeof(NetPatches), "_session", oldSession);
                Set(typeof(NetPatches), "_hosting", oldHosting);
                NetChat.Reset();
            }
        }
    }

    internal sealed class Popup
    {
        public bool Open;
        public string Body { get; private set; }
        public string CurrentContainerLabel { get; private set; }
        public DecisionRecoveryRegressionTests.Button[] Buttons;
        public int QueueCount { get; private set; }
        public bool IsLockedOrHasActivePopup() { return Open; }
        public void Show(string text, DecisionRecoveryRegressionTests.Button[] buttons, string title)
        {
            if (Open) { QueueCount++; return; }
            Open = true; Body = text; Buttons = buttons; CurrentContainerLabel = title;
        }
        public void ResetPopup() { Open = false; }
        public void Click(DecisionRecoveryRegressionTests.Button button) { ResetPopup(); button.Click(); }
    }
    private static Popup BindPopup()
    {
        var popup = new Popup();
        Set(typeof(DecisionPanel), "_popup", popup);
        Set(typeof(DecisionPanel), "_settingsType", typeof(DecisionRecoveryRegressionTests.Button));
        Set(typeof(DecisionPanel), "_popupShow", typeof(Popup).GetMethod("Show"));
        Set(typeof(DecisionPanel), "_settingsText", typeof(DecisionRecoveryRegressionTests.Button).GetMethod("SetText"));
        Set(typeof(DecisionPanel), "_settingsAction", typeof(DecisionRecoveryRegressionTests.Button).GetMethod("SetAction"));
        return popup;
    }

    internal static void DiplomacyConfirmations(Action<string, bool, string> check)
    {
        Set(typeof(NetMenus), "_tab", 1);
        Set(typeof(NetMenus), "_diplomacyOwner", "p2");
        Bind(typeof(NetMenus));
        var popup = BindPopup();
        Button BuildDiplomacyButton(string label)
        {
            UiGo.All.Clear();
            var room = new UiGo("Diplomacy panel");
            Set(typeof(NetMenus), "_root", room);
            Call(typeof(NetMenus), "BuildPlayers", room);
            return (Button)ActiveRoomLabels().Single(text => text.text == label)
                .gameObject.transform.parent.gameObject.GetComponent(typeof(Button));
        }
        bool OpenAndConfirm(string label, Action beforeConfirmation)
        {
            var button = BuildDiplomacyButton(label);
            if (!button.interactable) return false;
            button.onClick.Invoke();
            var confirm = popup.Open ? popup.Buttons.Single(b => b.Text == label) : null;
            if (confirm == null) return false;
            beforeConfirmation?.Invoke();
            popup.Click(confirm);
            return true;
        }
        try
        {
            NetPact.SetTruce("p0", "p2", false);
            NetEvents.Reset();
            bool confirmedPeace = OpenAndConfirm("停战", () => NetPact.SetTruce("p2", "p0", true));
            check("Room audit: a ceasefire confirmation never declares war after the other player makes peace",
                confirmedPeace && !NetPact.CanFight("p0", "p2") && NetEvents.Count == 0,
                "confirmed=" + confirmedPeace + " relation=" + NetPact.RelationLine("p0", "p2"));

            NetPact.SetTruce("p0", "p2", true);
            NetEvents.Reset();
            bool confirmedWar = OpenAndConfirm("宣战", () => NetPact.SetTruce("p2", "p0", false));
            check("Room audit: a declaration confirmation never makes peace after the other player starts a war",
                confirmedWar && NetPact.CanFight("p0", "p2") && NetEvents.Count == 0,
                "confirmed=" + confirmedWar + " relation=" + NetPact.RelationLine("p0", "p2"));

            NetPact.SetTruce("p0", "p2", false);
            NetPeerRegistry.Leave("p2");
            NetEvents.Reset();
            bool offlineCeasefire = OpenAndConfirm("停战", null);
            check("Room audit: a player can cease hostilities with an offline colony but cannot declare war anew",
                offlineCeasefire && !NetPact.CanFight("p0", "p2") && NetEvents.Count == 1
                    && NetEvents.All[0].Kind == NetEvents.Peace && !BuildDiplomacyButton("宣战").interactable,
                "confirmed=" + offlineCeasefire + " relation=" + NetPact.RelationLine("p0", "p2"));

            NetPeerRegistry.Join("other", "room-audit-other");
            NetPact.SetTruce("p0", "p2", true);
            NetEvents.Reset();
            bool offlineDeclaration = OpenAndConfirm("宣战", () => NetPeerRegistry.Leave("p2"));
            check("Room audit: a war confirmation cannot start hostilities if the target has since left",
                offlineDeclaration && !NetPact.CanFight("p0", "p2") && NetEvents.Count == 0
                    && NetPatches.NoticeLine().Contains("离线"),
                "confirmed=" + offlineDeclaration + " notice=" + NetPatches.NoticeLine());
        }
        finally
        {
            DecisionPanel.Reset();
            UiGo.All.Clear();
        }
    }

    private static void PopupVisibility(Action<string, bool, string> check)
    {
        DecisionPanel.Reset(); var popup = BindPopup(); int closed = 0;
        DecisionPanel.ShowMessage("正文", "玩家可见的标题", "知道了", () => closed++);
        check("UI art: native informational popups put their title in the rendered message body",
            popup.Body.Contains("玩家可见的标题") && popup.Body.Contains("正文"), "container labels alone are not drawn by DecisionPopupWindow");
        popup.ResetPopup();
        string longText = string.Join("\n", Enumerable.Range(0, 70).Select(i => "记录 " + i.ToString("00")));
        DecisionPanel.ShowMessage(longText, "长自检报告", "知道了", () => closed++);
        var seen = new HashSet<int>(); bool bounded = true;
        for (int i = 0; i < 15; i++)
        {
            bounded &= popup.Body.Split('\n').Length <= 16;
            for (int row = 0; row < 70; row++) if (popup.Body.Contains("记录 " + row.ToString("00"))) seen.Add(row);
            var next = popup.Buttons.FirstOrDefault(b => b.Text.Contains("下一页"));
            if (next == null) break; popup.Click(next);
        }
        check("UI art: long native reports paginate without losing rows or overflowing the screen",
            bounded && seen.Count == 70 && closed == 0, "seen=" + seen.Count + " bounded=" + bounded + " closes=" + closed);
        popup.Click(popup.Buttons.First(b => b.Text == "知道了"));
        check("UI art: navigating a report never invokes its close callback before dismissal", closed == 1, "closes=" + closed);
        popup.ResetPopup(); int chosen = -1, finished = 0;
        var actions = Enumerable.Range(0, 9).Select(i => new KeyValuePair<string, Action>("动作 " + i, () => chosen = i)).ToList();
        DecisionPanel.ShowActions("可执行操作", "操作菜单", actions, () => finished++);
        var nextActions = popup.Buttons.FirstOrDefault(b => b.Text.Contains("下一页"));
        for (int i = 0; i < 3 && nextActions != null; i++)
        {
            popup.Click(nextActions);
            var last = popup.Buttons.FirstOrDefault(b => b.Text == "动作 8");
            if (last != null) { popup.Click(last); break; }
            nextActions = popup.Buttons.FirstOrDefault(b => b.Text.Contains("下一页"));
        }
        check("UI art: actions beyond the sixth entry remain reachable and run the correct callback once",
            chosen == 8 && finished == 1, "chosen=" + chosen + " closes=" + finished);
        DecisionPanel.Reset(); popup = BindPopup();
        popup.Show("原版剧情", new DecisionRecoveryRegressionTests.Button[0], "vanilla story");
        DecisionPanel.Push(new Decision { Id = "ui-native-busy", Title = "稍后显示的决定",
            Options = new List<DecisionOption> { new DecisionOption { Label = "处理", Resolve = () => { } } } });
        DecisionPanel.Tick();
        check("UI art: a busy native popup defers a mod decision without queuing a stale copy",
            popup.QueueCount == 0 && popup.CurrentContainerLabel == "vanilla story", "queued=" + popup.QueueCount);
        DecisionPanel.Reset();
        check("UI art: clearing a waiting mod decision never dismisses a native game story popup",
            popup.Open && popup.CurrentContainerLabel == "vanilla story", "native popup remains visible");
    }
    private static void PopupOwnership(Action<string, bool, string> check)
    {
        DecisionPanel.Reset(); var popup = BindPopup(); int invoked = 0;
        DecisionPanel.ShowMessage("旧通知", "旧世界", "知道了", () => invoked++);
        var oldButton = popup.Buttons[0];
        DecisionPanel.Reset(); oldButton.Click();
        check("UI art: reset closes owned informational popups and invalidates their callbacks",
            !popup.Open && invoked == 0, "a discarded notice must not survive a lifecycle reset");
        DecisionPanel.ShowActions("旧操作", "旧操作菜单", new List<KeyValuePair<string, Action>> {
            new KeyValuePair<string, Action>("执行", () => invoked++) }, null);
        oldButton = popup.Buttons[0]; DecisionPanel.Reset(); oldButton.Click();
        check("UI art: reset closes owned action menus and invalidates stale actions",
            !popup.Open && invoked == 0, "discarded actions cannot mutate another run");
        popup.Show("原版剧情", new DecisionRecoveryRegressionTests.Button[0], "native story");
        bool accepted = DecisionPanel.ShowMessage("稍后通知", "Mod 通知", "知道了", null);
        check("UI art: a busy native popup keeps deferred notices out of the native queue",
            accepted && popup.QueueCount == 0 && popup.CurrentContainerLabel == "native story", "the mod must own its cancellable waiting notices");
        DecisionPanel.Reset(); popup.ResetPopup(); DecisionPanel.Tick();
        check("UI art: reset discards deferred notices before another run can show them", !popup.Open, "no stale mod notice after native dismissal");
        popup.Show("原版剧情", new DecisionRecoveryRegressionTests.Button[0], "native story");
        DecisionPanel.ShowMessage("等剧情结束", "顺序通知", "知道了", null);
        popup.ResetPopup(); DecisionPanel.Tick();
        check("UI art: deferred notices appear after the native story is dismissed",
            popup.Open && popup.Body.Contains("等剧情结束"), "the visible native story retains priority");
        DecisionPanel.Reset();
    }
    private static void ChatBoundaries(Action<string, bool, string> check)
    {
        var peers = NetPeerRegistry.Snapshot();
        try
        {
            NetPeerRegistry.Reset(); NetChat.Reset();
            var peer = NetPeerRegistry.Join("玩家名字", "ui-chat-owner");
            string body = new string('文', 180), formatted, reason;
            bool accepted = NetChat.TryAccept(peer.Owner, peer.Name, body, 10f, out formatted, out reason);
            check("UI art: the complete maximum-length chat body survives host history and guest delivery",
                accepted && NetChat.History.Last() == "玩家名字：" + body, "nickname cannot consume the message budget");
            NetChat.Receive(formatted);
            check("UI art: guest chat history preserves the same complete approved line",
                NetChat.History.Last() == "玩家名字：" + body, "host and guest render identical text");
            NetChat.TryAccept(peer.Owner, peer.Name, new string('a', 179) + "\U0001F642", 11f, out formatted, out reason);
            check("UI art: chat truncation never emits half a surrogate pair",
                !char.IsHighSurrogate(formatted[formatted.Length - 1]), "a long emoji message must stay valid UTF-16");
            NetChat.TryAccept(peer.Owner, peer.Name, "1 < 2 > 0", 12f, out formatted, out reason);
            check("UI art: literal angle brackets in plain chat do not erase the message",
                formatted.Contains("1 ＜ 2 ＞ 0"), "literal content remains readable without TMP markup");
            peer.Name = new string('长', 60);
            NetMenus.MySeat = () => peer.Owner; NetMenus.Hosting = () => true;
            NetMenus.MilestoneLine = () => "里程碑 7天"; NetMenus.ObjectiveLine = null; NetMenus.EndingLine = null;
            NetMenus.RoomCode = () => "";
            UiGo.All.Clear(); Call(typeof(NetMenus), "BuildRoom", new UiGo("room panel"));
            string row = UiGo.All.Select(g => (g.GetComponent(typeof(Label)) as Label)?.text)
                .FirstOrDefault(t => t != null && t.StartsWith("你是：", StringComparison.Ordinal)) ?? "";
            check("UI art: the room identity row fits a long player name and its milestone",
                row.Contains("里程碑 7天") && UiText.WidthEm(row) * 14f <= 520f, "row=" + row);
        }
        finally { NetChat.Reset(); NetPeerRegistry.ApplyRoster(peers); }
    }
    private static void ViewportAndScale(Action<string, bool, string> check)
    {
        var resolved = (Dictionary<string, Type>)typeof(ReflectionUtil).GetField("Resolved", Static).GetValue(null);
        var saved = new Dictionary<string, Type>(resolved);
        var aliases = new Dictionary<string, Type> { { "UnityEngine.RectTransform", typeof(UiRect) },
            { "UnityEngine.UI.RectMask2D", typeof(Mask) }, { "UnityEngine.UI.CanvasScaler", typeof(Scaler) },
            { "UnityEngine.UI.GraphicRaycaster", typeof(Raycaster) } };
        try
        {
            foreach (var item in aliases) resolved[item.Key] = item.Value;
            Set(typeof(ReflectionUtil), "_assemblyCount", AppDomain.CurrentDomain.GetAssemblies().Length);
            var sprite = new Sprite { border = new Border { y = 20, w = 20 } };
            Set(typeof(NativeSkin), "_inputSprite", sprite); Set(typeof(NativeSkin), "_slicePanel", true); Set(typeof(NativeSkin), "_panelBorderV", 40f);
            var input = (Input)Call(typeof(MenuInject), "InputBox", null, "房间地址", 0f, 0f, 300f);
            check("UI art: main-menu input skins use the final control height before nine-slicing",
                ((Image)input.gameObject.GetComponent(typeof(Image))).type == ImageKind.Simple, "40-pixel borders leave no middle in a 40-pixel field");
            foreach (Input field in new[] { input, (Input)Call(typeof(NetMenus), "ChatInputBox", null, "消息", 0f, 0f, 360f) })
                check("UI art: input scrolling is clipped by its viewport while text itself remains scrollable",
                    field.textViewport?.gameObject.GetComponent(typeof(Mask)) != null
                    && field.textComponent.overflowMode == Overflow.Overflow, "viewport mask and editable overflow must work together");
            var large = new Sprite { border = new Border { y = 90, w = 90 } };
            Set(typeof(NativeSkin), "_panelSprite", large); Set(typeof(NativeSkin), "_panelBorderV", 180f);
            Set(typeof(NetMenus), "_bound", true); Set(typeof(NetMenus), "_root", null);
            NetMenus.SessionActive = () => false; NetMenus.Hosting = () => false; NetMenus.ConnectionPending = () => false;
            UiGo.All.Clear();
            // The game's 2x UI scale leaves 1920x540 logical units on a 3840x1080 display.
            var pauseSurface = RememberPauseMenu(1920, 540);
            pauseSurface.localScale = new Vector3(2, 2, 1);
            NetMenus.Open();
            var panel = UiGo.All.First(g => g.name == "Panel");
            check("UI art: large native panel skins slice using the final panel geometry",
                ((Image)panel.GetComponent(typeof(Image))).type == ImageKind.Sliced, "180-pixel borders fit the panel");
            check("UI art: the co-op modal blocks clicks on the menu behind it",
                UiGo.All.Any(g => g.name == "Dim" && g.GetComponent(typeof(Image)) is Image image && image.raycastTarget), "the modal needs a full-parent input blocker");
            var corners = new Vector3[4];
            ((UiRect)panel.transform).GetWorldCorners(corners);
            check("UI art: a 32-by-9 screen keeps the entire co-op panel inside the viewport",
                panel.activeInHierarchy && ReferenceEquals(panel.transform.parent.parent, pauseSurface)
                    && corners.All(corner => corner.x >= 0 && corner.x <= 3840 && corner.y >= 0 && corner.y <= 1080)
                    && corners[1].y - corners[0].y > 950 && Math.Abs(corners[0].x + corners[2].x - 3840) < .1f
                    && Math.Abs(corners[0].y + corners[2].y - 1080) < .1f,
                "3840x1080 bounds=" + corners[0].x + "," + corners[0].y + " to " + corners[2].x + "," + corners[2].y);
            string guide = string.Join("\n", UiGo.All.Select(g => (g.GetComponent(typeof(Label)) as Label)?.text ?? ""));
            check("UI art: singleplayer opens colony status without disabled multiplayer controls",
                guide.Contains("单人游戏") && guide.Contains("食品") && guide.Contains("供暖") && !guide.Contains("然后正常进一局"),
                "colony features do not require creating or joining a room");
            var draft = new Input { text = "draft during roster rebuild" };
            Set(typeof(NetMenus), "_chatInput", draft);
            Set(typeof(NetMenus), "_builtForLive", true);
            NetMenus.Open(); Call(typeof(NetMenus), "BuildChat", panel);
            var rebuilt = (Input)typeof(NetMenus).GetField("_chatInput", Static).GetValue(null);
            check("UI art: an automatic panel rebuild retains the current chat draft",
                rebuilt.text == "draft during roster rebuild", "Open must remember input before replacing the old root");
            NetMenus.ResetRoom(); NativeMount.Reset(); UiGo.All.Clear();
            var rootField = typeof(MenuInject).GetField("_root", Static);
            Set(typeof(MenuInject), "_root", null);
            Set(typeof(MenuInject), "_titleMenu", null);
            var tab = typeof(MenuInject).GetField("_selectedTitleTab", Static);
            tab.SetValue(null, Enum.Parse(tab.FieldType, "Host"));
            DecisionPanel.Reset(); var unavailable = BindPopup();
            MenuInject.Show();
            check("UI art: a missing title owner leaves no floating lobby",
                !MenuInject.PanelOpen && rootField.GetValue(null) == null && !UiGo.All.Any(go => go.activeInHierarchy)
                    && unavailable.Open && unavailable.Buttons.Any(button => button.Text == "返回"),
                "there must be no invisible input blocker or standalone lobby while waiting for the title menu");
            DecisionPanel.Reset();
            UiRect surface = NativeSurface();
            var column = new UiGo("Native title column", new[] { typeof(UiRect) });
            column.transform.parent = surface;
            Set(typeof(MenuInject), "_titleMenu", new TitleColumn { menuPanel = (UiRect)column.transform });
            MenuInject.Show();
            var oldRoot = rootField.GetValue(null) as UiGo;
            check("UI art: title lobby uses the native menu panel parent when panelsParent is absent",
                MenuInject.PanelOpen && ReferenceEquals(oldRoot?.transform.parent, surface)
                    && ReferenceEquals(surface.Children.LastOrDefault(), oldRoot?.transform),
                "the lobby must be a sibling of the native button column and inherit its canvas");
            MenuInject.Hide();
            UnityEngine.Object.Destroy(oldRoot);
            UiRect nextSurface = NativeSurface(1920, 540);
            nextSurface.localScale = new Vector3(2, 2, 1);
            Set(typeof(MenuInject), "_titleMenu", new PausedMenu(nextSurface));
            MenuInject.Show();
            var nextRoot = rootField.GetValue(null) as UiGo;
            var lobby = nextRoot?.transform.Find("TitleLobby.Panel") as UiRect;
            lobby?.GetWorldCorners(corners);
            check("UI art: a rebuilt main menu inherits native scaling and pointer routing",
                MenuInject.PanelOpen && !ReferenceEquals(oldRoot, nextRoot) && ReferenceEquals(nextRoot?.transform.parent, nextSurface)
                    && nextRoot.GetComponent(typeof(Canvas)) == null && nextRoot.GetComponent(typeof(Scaler)) == null
                    && nextRoot.GetComponent(typeof(Raycaster)) == null && lobby != null
                    && corners.All(corner => corner.x >= 0 && corner.x <= 3840 && corner.y >= 0 && corner.y <= 1080)
                    && corners[1].y - corners[0].y > 950
                    && nextRoot.transform.Find("TitleLobby.Dimmer")?.GetComponent(typeof(Image)) is Image blocker && blocker.raycastTarget,
                "a reloaded title lobby must fit the new parent without adding a duplicate sorting or pointer layer");
            MenuInject.Hide();
        }
        finally
        {
            NativeMount.Reset();
            resolved.Clear(); foreach (var item in saved) resolved[item.Key] = item.Value;
            Set(typeof(ReflectionUtil), "_assemblyCount", AppDomain.CurrentDomain.GetAssemblies().Length);
        }
    }

    private static void TextBoundaries(Action<string, bool, string> check)
    {
        string clipped = UiText.Clip("A\U0001F642B", 1.6f);
        bool broken = clipped.Any(c => char.IsSurrogate(c)) && !clipped.Contains("\U0001F642");
        check("UI art: clipping a Unicode player name never splits a surrogate pair", !broken, "clipped=" + clipped);
        string styled = UiText.Cap("<color=#E8C47A>超长提示超长提示超长提示</color>", 1, 14, 84f);
        check("UI art: clipped rich text cannot leave a partial formatting tag visible",
            !styled.Contains("<") || styled.Contains("</color>"), "clipped=" + styled);
        check("UI art: omitted extra lines are signaled with an ellipsis",
            UiText.Cap("第一行\n第二行", 1, 14, 300f).EndsWith(UiText.Ellipsis), "omitted lines need an explicit truncation cue");
    }
}
