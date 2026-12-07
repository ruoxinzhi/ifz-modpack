using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using IFZ.ModPack;
using UnityEngine;

internal static class NativePlayerMapRegressionTests
{
    private const BindingFlags Static = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private static Type _view;
    private static string _observer;
    private static bool _active;

    // These are the native rendering boundaries, without a Unity renderer or real Harmony.
    // Palette values intentionally differ from stock red/green to catch invented colors.
    private sealed class Skin
    {
        public static Skin Instance { get; } = new Skin();
        public Palette dictionaryColors = new Palette();
    }
    private sealed class Palette
    {
        public Color colorRed = new Color(.81f, .13f, .09f);
        public Color colorGreen = new Color(.12f, .72f, .31f);
    }
    private sealed class Label
    {
        public string text { get; set; }
        public float fontSize { get; set; } = 16;
        public LabelRect rectTransform = new LabelRect();
        public int Measures;
        public UnityEngine.Vector2 GetPreferredValues(string value, float width, float height)
        {
            Measures++;
            float length = 0;
            foreach (char c in value) length += c > 0x2e80 ? fontSize : fontSize * .55f;
            return new UnityEngine.Vector2(length, fontSize * 1.4f);
        }
    }
    private sealed class LabelRect { public UnityEngine.Rect rect = new UnityEngine.Rect(0, 0, 700, 32); }
    private sealed class NativeGroup : UnityEngine.Object
    {
        public string Fraction { get; set; } = "Player";
        public string GroupName { get; set; } = "Squad 1";
        public NativePointer Pointer { get; }
        public NativeArrow GroupPointerAim { get; }
        public bool Inactive;
        public bool Visible = true;
        public bool HighlightedAtRefresh;
        public Color Circle;
        public readonly Dictionary<string, string> Affiliation = new Dictionary<string, string> { { "Player", "Own" } };
        public int Orders;
        public readonly Draft Draft = new Draft();
        public Vector3 Position { get; set; }
        public readonly RangeView FieldOfViewVisualizer = new RangeView();
        private readonly Communicates _gameCommunicatesSender = new Communicates();
        public Communicates Messages { get { return _gameCommunicatesSender; } }
        public void Spotted() { Optional("SpottedPrefix", this); }
        public NativeHandler OrdersHandlers { get; } = new NativeHandler();
        public NativeGroup() { Pointer = new NativePointer(this); GroupPointerAim = new NativeArrow(this); }
        public Color GetColor(bool gameCamera = false)
        { return Inactive ? Color.gray : Skin.Instance.dictionaryColors.colorGreen; }
        public bool IsVisible() { return Visible; }
        public void RefreshCirclesColor() { Circle = Paint(this, true); HighlightedAtRefresh = Pointer.IsHighlighted; }
    }
    private sealed class Draft { public bool ShowPanelOnClick = true; }
    private sealed class RangeView
    {
        public DisplayObject gameObject = new DisplayObject();
        public void DisableThrowableWeaponVisualization() { }
    }
    private sealed class HoverHandler
    {
        public readonly object Group;
        public HoverHandler(object group) { Group = group; }
        public void OnHovered()
        {
            if (Prefix("HoverPrefix", this)) ((NativeGroup)Group).FieldOfViewVisualizer.gameObject.SetActive(true);
        }
    }
    private sealed class LogLine { public string Text; }
    private sealed class LogBuilder
    {
        private readonly LogLine _line = new LogLine();
        public LogBuilder SetTextToShow(string text) { _line.Text = text; return this; }
        public LogBuilder SetPositionToShow(Vector3 position) { return this; }
        public LogLine Build() { return _line; }
    }
    private enum MessageKind { EnemySpotted, NeutralSpotted }
    private sealed class Communicates
    {
        public readonly List<MessageKind> Sent = new List<MessageKind>();
        public LogLine Log;
        public void SetCenterPosition(Vector3 position) { }
        public void SetTransmissionLog(LogLine log) { Log = log; }
        public void Send(MessageKind kind) { Sent.Add(kind); }
    }
    private sealed class NativeStructure
    {
        public readonly string Id;
        public NativeStructure(string id) { Id = id; }
        public string GetId() { return Id; }
        public string GetName() { return "仓库"; }
    }
    private sealed class StructureMarker
    {
        private object _structure;
        public Color Color = new Color(.2f, .5f, .8f);
        public StructurePainter Painter;
        public StructureMarker(object structure)
        { Painter = new StructurePainter(this); AssignStructure(structure); }
        public void AssignStructure(object structure) { _structure = structure; Optional("StructureAssignedPostfix", this); }
        public void SetIconColor(Color color)
        {
            object[] args = { this, color }; Optional("StructureColorPrefix", args); Color = (Color)args[1];
        }
    }
    private sealed class StructurePainter
    {
        private readonly StructureMarker _icon;
        public StructurePainter(StructureMarker icon) { _icon = icon; }
        private void SetCurrentColor() { _icon.SetIconColor(new Color(.2f, .5f, .8f)); }
    }
    private sealed class StructureHeader
    {
        private object _displayedStructure;
        public DisplayPart editNameBtn = new DisplayPart();
        public string Name;
        public UiArtAuditRegressionTests.UiGo gameObject;
        public UiArtAuditRegressionTests.UiTransform transform { get { return gameObject.transform; } }
        public StructureHeader()
        {
            var panel = new UiArtAuditRegressionTests.UiGo("Structure panel", new[] { typeof(UiArtAuditRegressionTests.UiRect) });
            panel.AddComponent(typeof(NativeGameplayModuleRegressionTests.Layout));
            gameObject = new UiArtAuditRegressionTests.UiGo("Header", new[] { typeof(UiArtAuditRegressionTests.UiRect) });
            gameObject.transform.parent = panel.transform;
        }
        public void FillName(string name, Action<string> callback = null) { Name = name; }
        public void ShowModule(NativeStructure structure)
        {
            _displayedStructure = structure;
            FillName(structure.GetName());
            Optional("StructureHeaderPostfix", this, structure);
        }
    }
    private sealed class DisplayObject
    {
        public bool activeSelf = true;
        public void SetActive(bool active) { activeSelf = active; }
    }
    private sealed class DisplayPart
    {
        public DisplayObject gameObject = new DisplayObject();
        public DisplayObject cachedGameObject { get { return gameObject; } }
    }
    private sealed class StoragePart
    {
        public DisplayObject gameObject = new DisplayObject();
        public bool Bound;
        public int Closes;
        public void ShowModule() { Bound = true; }
        public void OnPanelClose() { Bound = false; Closes++; }
    }
    private sealed class NativeHandler
    {
        public object LastOrder;
        public int Count;
        public void GiveOrder(object order, bool clearOrders = true, bool overrideClearByShifting = true, bool checkLoop = false)
        { LastOrder = order; Count++; }
    }
    private sealed class NativePointer
    {
        public NativeGroup Group { get; private set; }
        public Label unitNameText = new Label();
        public bool IsHighlighted { get; private set; }
        public Color Color;
        public int Updates;
        public bool FailUpdates;
        public DisplayPart status = new DisplayPart(), progressBar = new DisplayPart();
        public DisplayPart hpBar = new DisplayPart(), ammoBar = new DisplayPart();
        public bool Members = true, EnemyStack;
        public NativePointer(NativeGroup group) { Group = group; unitNameText.text = group.GroupName; }
        public void SetGroup(NativeGroup group)
        {
            Group = group;
            if (group.Fraction != "Player") { HideStatuses(); OverrideBillboardStackSettingsAsEnemy(); }
            else unitNameText.text = group.GroupName;
            Optional("PointerPartsPostfix", this);
        }
        public void UpdateState(object group)
        {
            if (FailUpdates) throw new InvalidOperationException("pointer is being recycled");
            Updates++; IsHighlighted = false;
            Color = Paint((NativeGroup)group, false);
            Members = true;
            unitNameText.text = Group.GroupName;
            Call("PointerPostfix", this, group);
        }
        public void HighlightIcon() { IsHighlighted = true; }
        public void EnableMembersIndicators() { Members = true; }
        public void DisableMembersIndicators() { Members = false; }
        public void HideStatuses() { status.gameObject.SetActive(false); }
        public void ShowStatuses()
        { if (Prefix("PrivateStatusPrefix", this)) status.gameObject.SetActive(true); }
        public void HideProgressBar() { progressBar.gameObject.SetActive(false); }
        public void ShowProgressBar()
        { if (Prefix("PrivateStatusPrefix", this)) progressBar.gameObject.SetActive(true); }
        public void SetProgress(float progress)
        { if (Prefix("PrivateStatusPrefix", this)) progressBar.gameObject.SetActive(true); }
        public void SetFullInfoProgressBarState(bool fullInfoLayerState)
        {
            object[] args = { this, fullInfoLayerState };
            Optional("FullInfoPrefix", args);
            hpBar.gameObject.SetActive((bool)args[1]); ammoBar.gameObject.SetActive((bool)args[1]);
        }
        public void OverrideBillboardStackSettingsAsEnemy() { EnemyStack = true; }
        public void ResetBillboardStackSettings() { EnemyStack = false; }
        private void TrySetGroupNameText(string name)
        { unitNameText.text = name; Call("NamePostfix", this); }
        public void NativeNameChange(string name) { TrySetGroupNameText(name); }
    }
    private sealed class NativeArrow
    {
        private readonly NativeGroup _group;
        private bool _isEnemy;
        private bool _fogVisibility;
        private bool _cameraVisibility;
        private bool _permanentlyHide;
        public bool Visible;
        public NativeArrow(NativeGroup group) { _group = group; }
        private void HandleAffiliationChanged()
        { _isEnemy = false; UpdateVisibility(); Call("ArrowPostfix", this); }
        private void UpdateVisibility()
        { Visible = !_permanentlyHide && !_cameraVisibility && _fogVisibility && _isEnemy; }
        public void SetCameraVisible(bool visible)
        { _cameraVisibility = visible; UpdateVisibility(); }
        public void PermanentlyHide() { _permanentlyHide = true; UpdateVisibility(); }
    }
    private sealed class Selected
    {
        private readonly List<object> _selectedSquads = new List<object>();
        public Selected(object mine) { _selectedSquads.Add(mine); }
        public void FollowWithSelected(object group) { }
    }
    private sealed class Selection
    {
        private readonly object _group;
        public bool Selected;
        public int SelectionVoice;
        public Selection(object group) { _group = group; }
        public void Select()
        {
            MethodInfo prefix = typeof(NetOrders).GetMethod("SelectGroupPrefix", Static);
            if (prefix != null && !(bool)prefix.Invoke(null, new[] { (object)this })) return;
            Selected = true; SelectionVoice++;
        }
    }
    private sealed class GroupController
    {
        public object Opened;
        private void ShowGroupInfoPanel(NativeGroup group) { Opened = group; }
    }
    private sealed class PointerHolder
    {
        public NativePointer HumanPointer { get; }
        public int Clicks;
        public PointerHolder(NativePointer pointer) { HumanPointer = pointer; }
        public void Select() { if (Prefix("BoxSelectPrefix", this)) Clicks++; }
    }
    private sealed class DistanceController
    {
        public readonly List<object> PointerAims = new List<object>();
        public void Subscribe(object arrow) { PointerAims.Add(arrow); }
        public void Unsubscribe(object arrow) { PointerAims.Remove(arrow); }
    }
    private class PanelBase
    {
        public void PreparePanel(object structure, object transform = null) { }
    }
    private sealed class GroupPanel : PanelBase
    {
        private object _group;
        public PanelHeader header;
        public StoragePart storagePanel = new StoragePart();
        public UiArtAuditRegressionTests.UiGo gameObject;
        public string Name;
        public bool Arrows = true;
        public bool IsPanelClose { get { return !gameObject.activeInHierarchy; } }
        public int Closes;
        public GroupPanel(object group)
        {
            _group = group;
            gameObject = new UiArtAuditRegressionTests.UiGo("Group panel", new[] { typeof(UiArtAuditRegressionTests.UiRect) });
            gameObject.AddComponent(typeof(NativeGameplayModuleRegressionTests.Layout));
            header = new PanelHeader(gameObject);
        }
        public void FillName(string name) { Name = name; }
        public void HideNextPrevButtons()
        { Arrows = false; header.nextPanelBtn.gameObject.SetActive(false); header.previousPanelBtn.gameObject.SetActive(false); }
        public void Prepare()
        { gameObject.SetActive(true); storagePanel.gameObject.SetActive(true); storagePanel.ShowModule(); Optional("GroupPanelPostfix", this, _group); }
        public void ClosePanel() { Closes++; gameObject.SetActive(false); storagePanel.OnPanelClose(); Optional("GroupPanelClosedPostfix", this); }
        private void PreparePanel(NativeGroup group) { }
        public void SetName(string name)
        { if (Prefix("GroupPanelNamePrefix", this)) ((NativeGroup)_group).GroupName = name; }
        public void Reuse(object group) { _group = group; Prepare(); }
    }
    private sealed class PanelHeader
    {
        public DisplayPart editNameBtn = new DisplayPart(), nextPanelBtn = new DisplayPart(), previousPanelBtn = new DisplayPart();
        public UiArtAuditRegressionTests.UiGo gameObject;
        public UiArtAuditRegressionTests.UiTransform transform { get { return gameObject.transform; } }
        public PanelHeader(UiArtAuditRegressionTests.UiGo panel)
        {
            gameObject = new UiArtAuditRegressionTests.UiGo("Header", new[] { typeof(UiArtAuditRegressionTests.UiRect) });
            gameObject.transform.parent = panel.transform;
        }
    }

    private static string Identity(object panelOrHeader)
    {
        object header = GameBridge.Member(panelOrHeader, "header") ?? panelOrHeader;
        object go = GameBridge.Member(header, "gameObject");
        object parent = GameBridge.Member(GameBridge.Member(go, "transform"), "parent");
        return string.Join("\n", UiArtAuditRegressionTests.UiGo.All.Where(item => item.activeInHierarchy
            && ReferenceEquals(item.transform.parent, parent) && item.name.StartsWith("IFZ.ModPack.Identity"))
            .SelectMany(item => (object[])item.GetComponentsInChildren(typeof(UiArtAuditRegressionTests.Label), true))
            .Cast<UiArtAuditRegressionTests.Label>().Select(label => label.text));
    }

    private static object Call(string name, params object[] arguments)
    { RegisterUiBoundary(); return _view.GetMethod(name, Static).Invoke(null, arguments); }
    private static object Optional(string name, params object[] arguments)
    {
        MethodInfo method = _view.GetMethod(name, Static);
        RegisterUiBoundary();
        return method == null ? null : method.Invoke(null, arguments);
    }
    private static void RegisterUiBoundary()
    {
        var resolved = (Dictionary<string, Type>)typeof(ReflectionUtil).GetField("Resolved", Static).GetValue(null);
        resolved["UnityEngine.GameObject"] = typeof(UiArtAuditRegressionTests.UiGo);
        resolved["UnityEngine.RectTransform"] = typeof(UiArtAuditRegressionTests.UiRect);
        resolved["UnityEngine.UI.Image"] = typeof(UiArtAuditRegressionTests.Image);
        resolved["UnityEngine.UI.Button"] = typeof(UiArtAuditRegressionTests.Button);
        resolved["TMPro.TextMeshProUGUI"] = typeof(UiArtAuditRegressionTests.Label);
        resolved["UnityEngine.UI.VerticalLayoutGroup"] = typeof(NativeGameplayModuleRegressionTests.Layout);
        resolved["UnityEngine.UI.HorizontalLayoutGroup"] = typeof(NativeGameplayModuleRegressionTests.Layout);
        resolved["UnityEngine.UI.LayoutElement"] = typeof(NativeGameplayModuleRegressionTests.Element);
        typeof(ReflectionUtil).GetField("_assemblyCount", Static).SetValue(null, AppDomain.CurrentDomain.GetAssemblies().Length);
    }
    private static bool Prefix(string name, params object[] arguments)
    { return !object.Equals(Optional(name, arguments), false); }
    private static Color Paint(NativeGroup group, bool gameCamera)
    {
        Color original = group.GetColor(gameCamera);
        object[] arguments = { group, gameCamera, original };
        Call("ColorPostfix", arguments);
        return (Color)arguments[2];
    }
    private static bool Same(Color a, Color b)
    { return Math.Abs(a.r - b.r) < .0001f && Math.Abs(a.g - b.g) < .0001f && Math.Abs(a.b - b.b) < .0001f && Math.Abs(a.a - b.a) < .0001f; }
    private static string Rgb(Color value) { return value.r + "," + value.g + "," + value.b; }
    private static NativeGroup GroupFor(string owner)
    {
        var group = new NativeGroup();
        NetCoop.NoteSquadOwner(NetHost.HandleOf(group), owner);
        return group;
    }

    internal static void Run(Action<string, bool, string> check)
    {
        SquadNameSyncRegressionTests.Run(check);
        PlayerVisionRegressionTests.Run(check);
        NativeTargetClick(check);
        _view = typeof(NetPvp).Assembly.GetType("IFZ.ModPack.NetPlayerView");
        check("Native player map: observer-relative presentation is wired to native rendering boundaries",
            _view != null, "native colors, labels and enemy arrows need a shared observer-relative adapter");
        if (_view == null) return;

        var peers = NetPeerRegistry.Snapshot();
        bool pvp = NetPvp.Enabled;
        var resolved = (Dictionary<string, Type>)typeof(ReflectionUtil).GetField("Resolved", Static).GetValue(null);
        var saved = new Dictionary<string, Type>(resolved);
        FieldInfo count = typeof(ReflectionUtil).GetField("_assemblyCount", Static);
        object oldCount = count.GetValue(null);
        float oldTime = Time.unscaledTime;
        UnityEngine.Object[] oldScenes;
        UnityEngine.Resources.All.TryGetValue(typeof(Zenject.SceneContext), out oldScenes);
        try
        {
            resolved["Gameplay.Units.Group"] = typeof(NativeGroup);
            resolved["Gameplay.Units.Icons.Pointer"] = typeof(NativePointer);
            resolved["Gameplay.Units.Icons.HumanPointer"] = typeof(NativePointer);
            resolved["UI.DistancePointer.GroupPointerAim"] = typeof(NativeArrow);
            resolved["ColorsMaterialsConfig"] = typeof(Skin);
            resolved["Controllers.DistancePointerController"] = typeof(DistanceController);
            resolved["UI.InfoPanels.GroupInfoPanel"] = typeof(GroupPanel);
            resolved["Gameplay.Units.MouseEventHandlers.PlayerMouseEventsHandler"] = typeof(HoverHandler);
            resolved["UI.TransmissionLogLogic.LogDialogueLineData+Builder"] = typeof(LogBuilder);
            resolved["Gameplay.Rebuilding.Structure"] = typeof(NativeStructure);
            resolved["UI.MapIcons.StructureIcon"] = typeof(StructureMarker);
            resolved["UI.InfoPanels.InfoPanelHeader"] = typeof(StructureHeader);
            resolved["UnityEngine.GameObject"] = typeof(UiArtAuditRegressionTests.UiGo);
            resolved["UnityEngine.RectTransform"] = typeof(UiArtAuditRegressionTests.UiRect);
            resolved["UnityEngine.UI.Image"] = typeof(UiArtAuditRegressionTests.Image);
            resolved["UnityEngine.UI.Button"] = typeof(UiArtAuditRegressionTests.Button);
            resolved["TMPro.TextMeshProUGUI"] = typeof(UiArtAuditRegressionTests.Label);
            resolved["UnityEngine.UI.VerticalLayoutGroup"] = typeof(NativeGameplayModuleRegressionTests.Layout);
            resolved["UnityEngine.UI.HorizontalLayoutGroup"] = typeof(NativeGameplayModuleRegressionTests.Layout);
            resolved["UnityEngine.UI.LayoutElement"] = typeof(NativeGameplayModuleRegressionTests.Element);
            count.SetValue(null, AppDomain.CurrentDomain.GetAssemblies().Length);
            var distance = new DistanceController();
            var scene = new Zenject.SceneContext();
            scene.Container.Values[typeof(DistanceController)] = distance;
            UnityEngine.Resources.All[typeof(Zenject.SceneContext)] = new UnityEngine.Object[] { scene };
            var cache = (Dictionary<Type, object>)typeof(GameBridge).GetField("Resolved", Static).GetValue(null);
            var cacheAt = (Dictionary<Type, float>)typeof(GameBridge).GetField("ResolvedAt", Static).GetValue(null);
            cache[typeof(DistanceController)] = distance; cacheAt[typeof(DistanceController)] = Time.unscaledTime;
            NetPeerRegistry.Reset(); NetCoop.Reset(); NetPact.Reset(); NetPvp.Enabled = true;
            for (int i = 0; i < 8; i++) NetPeerRegistry.Join("Player " + i, "native-map-" + i);
            _observer = "p0"; _active = true;
            int hooks = (int)Call("Apply", (Func<string>)(() => _observer), (Func<bool>)(() => _active));
            check("Native player map: the adapter installs native color, pointer, name and direction hooks",
                hooks >= 4 && HarmonyLib.Harmony.CountFor("ifz.modpack.player-view") >= 4,
                "registered native hooks=" + hooks);
            if (hooks == 0) return;

            MapOwnershipAndDiscovery(check);
            Call("Apply", (Func<string>)(() => _observer), (Func<bool>)(() => _active));
            NativeGroup mine = GroupFor("p0"), target = GroupFor("p1"), npc = new NativeGroup { Fraction = "Bandits" };
            Color yellow = new Color(83f / 85f, .7843137f, .02352941f);
            check("Native player map: another peaceful player's squad uses the game's neutral yellow",
                Same(Paint(target, false), yellow), Rgb(Paint(target, false)));
            check("Native player map: own squads and unowned NPCs retain their native color",
                Same(Paint(mine, false), mine.GetColor()) && Same(Paint(npc, false), npc.GetColor()),
                "ownership, not Fraction.Player alone, identifies a multiplayer opponent");
            target.Pointer.UpdateState(target); target.Pointer.SetFullInfoProgressBarState(true);
            target.Pointer.ShowStatuses(); target.Pointer.SetProgress(.6f); target.Pointer.ShowProgressBar();
            check("Native player map: another player uses the native NPC detail and stacking profile",
                !target.Pointer.Members && target.Pointer.EnemyStack && !target.Pointer.status.gameObject.activeSelf
                    && !target.Pointer.hpBar.gameObject.activeSelf && !target.Pointer.ammoBar.gameObject.activeSelf
                    && !target.Pointer.progressBar.gameObject.activeSelf,
                "full-info toggles and native fuel updates must not restore own-squad-only details");
            mine.Pointer.UpdateState(mine); mine.Pointer.SetFullInfoProgressBarState(true);
            check("Native player map: own native squad details remain available",
                mine.Pointer.Members && !mine.Pointer.EnemyStack && mine.Pointer.hpBar.gameObject.activeSelf,
                "the compact profile applies only to a different registered owner");
            var foreignBox = new PointerHolder(target.Pointer); foreignBox.Select();
            var ownBox = new PointerHolder(mine.Pointer); ownBox.Select();
            check("Native player map: box selection does not turn a foreign pointer into a detail-panel click",
                foreignBox.Clicks == 0 && ownBox.Clicks == 1,
                "HumanPointerReferenceHolder.Select otherwise sends OnReleasedPrimary before the squad-selection guard");
            var pooled = GroupFor("p3"); pooled.Pointer.UpdateState(pooled);
            pooled.Pointer.SetGroup(npc);
            check("Native player map: a recycled player pointer retains the native NPC stacking and hidden status",
                pooled.Pointer.EnemyStack && !pooled.Pointer.status.gameObject.activeSelf
                    && !pooled.Pointer.unitNameText.text.Contains("Player 3"),
                "the presentation adapter must not restore a saved player profile over a newly assigned NPC");
            pooled.Pointer.SetGroup(pooled);
            var controller = new GroupController();
            scene.Container.Values[typeof(GroupController)] = controller;
            resolved["Gameplay.Units.Enemy.GroupsController"] = typeof(GroupController);
            cache[typeof(GroupController)] = controller; cacheAt[typeof(GroupController)] = Time.unscaledTime;
            object nativeClick = Optional("SquadClickPrefix", target);
            check("Native player map: inspecting another player uses the native group information panel",
                object.Equals(nativeClick, false) && ReferenceEquals(controller.Opened, target),
                "no squad command panel or rebuilt popup");
            var panel = new GroupPanel(target); panel.Prepare(); panel.SetName("stolen name");
            check("Native player map: another player's information panel hides inventory actions and renaming",
                !panel.storagePanel.gameObject.activeSelf && !panel.Arrows && target.GroupName == "Squad 1"
                    && !panel.header.editNameBtn.gameObject.activeSelf
                    && panel.Name == "Squad 1" && Identity(panel).Contains("中立") && Identity(panel).Contains("Player 1"),
                "the native squad storage template enables drag, use and discard controls by default");
            panel.Reuse(mine);
            check("Native player map: reused native information panels restore their original edit control",
                panel.header.editNameBtn.gameObject.activeSelf && panel.storagePanel.gameObject.activeSelf
                    && panel.header.nextPanelBtn.gameObject.activeSelf && panel.header.previousPanelBtn.gameObject.activeSelf && panel.storagePanel.Bound,
                "read-only player details must not disable later native panels");
            var secondPanel = new GroupPanel(target);
            secondPanel.header.nextPanelBtn.gameObject.SetActive(false);
            secondPanel.Prepare();
            secondPanel.Reuse(npc);
            check("Native player map: each reused panel restores its exact next and previous visibility",
                !secondPanel.header.nextPanelBtn.gameObject.activeSelf && secondPanel.header.previousPanelBtn.gameObject.activeSelf
                    && panel.header.nextPanelBtn.gameObject.activeSelf && panel.header.previousPanelBtn.gameObject.activeSelf,
                "main and secondary instances cannot share saved native button state");

            NetPeerRegistry.Of("p1").Name = "华北联合幸存者总部甲";
            target.GroupName = "东部远征侦察行动队甲";
            target.Pointer.UpdateState(target);
            string firstIdentity = target.Pointer.unitNameText.text;
            NetPeerRegistry.Of("p1").Name = "华北联合幸存者总部乙";
            target.Pointer.UpdateState(target);
            check("Native player map: long player names with different suffixes remain distinguishable",
                firstIdentity != target.Pointer.unitNameText.text
                    && firstIdentity.Contains("甲") && target.Pointer.unitNameText.text.Contains("乙"),
                firstIdentity + " / " + target.Pointer.unitNameText.text);
            panel.Reuse(target);
            check("Native player map: native details retain the complete player and squad identity",
                panel.Name == "东部远征侦察行动队甲" && Identity(panel).Contains("华北联合幸存者总部乙") && Identity(panel).Contains("p1"),
                panel.Name + " / " + Identity(panel));
            target.Pointer.unitNameText.rectTransform.rect = new UnityEngine.Rect(0, 0, 180, 32);
            Time.unscaledTime += 1f; Call("Tick");
            UnityEngine.Vector2 captionSize = target.Pointer.unitNameText.GetPreferredValues(target.Pointer.unitNameText.text, float.PositiveInfinity, float.PositiveInfinity);
            check("Native player map: the complete map caption is measured against its native TMP rectangle",
                target.Pointer.unitNameText.Measures > 1 && captionSize.x <= 180 && captionSize.y <= 32,
                target.Pointer.unitNameText.text + " width=" + captionSize.x + "; the native panel did not reopen");
            target.Pointer.unitNameText.rectTransform.rect = new UnityEngine.Rect(0, 0, 700, 32);
            NetPact.SetTruce("p0", "p1", false);
            target.Pointer.UpdateState(target); target.Pointer.HighlightIcon();
            Call("Tick");
            check("Native player map: declaring war updates an already open information panel",
                Identity(panel).Contains("敌对") && !panel.header.editNameBtn.gameObject.activeSelf
                    && !panel.storagePanel.gameObject.activeSelf,
                panel.Name);
            NetPeerRegistry.Of("p1").Name = "Player 1"; target.GroupName = "Squad 1";
            check("Native player map: declaration refreshes the native marker, circle and enemy arrow",
                Same(target.Pointer.Color, Skin.Instance.dictionaryColors.colorRed)
                    && Same(target.Circle, Skin.Instance.dictionaryColors.colorRed) && target.GroupPointerAim.Visible,
                "palette red=" + Rgb(target.Pointer.Color) + " arrow=" + target.GroupPointerAim.Visible);
            check("Native player map: a declared enemy is registered exactly once with native off-screen rendering",
                distance.PointerAims.Count == 1 && ReferenceEquals(distance.PointerAims[0], target.GroupPointerAim),
                "GroupBuilder only subscribes native Hostile groups; a player needs its own registration");
            Call("ArrowPostfix", target.GroupPointerAim); Call("ArrowPostfix", target.GroupPointerAim);
            check("Native player map: repeated native arrow refreshes do not duplicate its registration",
                distance.PointerAims.Count == 1, "the native Subscribe method itself allows duplicates");
            target.GroupPointerAim.PermanentlyHide(); Call("ArrowPostfix", target.GroupPointerAim);
            check("Native player map: a retiring native direction marker cannot be made visible again",
                !target.GroupPointerAim.Visible, "the native permanent-hide gate is preserved");
            typeof(NativeArrow).GetField("_permanentlyHide", Instance).SetValue(target.GroupPointerAim, false);
            Call("ArrowPostfix", target.GroupPointerAim);
            check("Native player map: presentation refresh preserves the selected marker",
                target.Pointer.IsHighlighted && target.HighlightedAtRefresh,
                "refreshing diplomacy cannot clear the native highlighted state");
            target.GroupPointerAim.SetCameraVisible(true); Call("ArrowPostfix", target.GroupPointerAim);
            check("Native player map: an on-screen enemy does not also show an off-screen direction",
                !target.GroupPointerAim.Visible, "native camera visibility still owns the direction marker");
            target.GroupPointerAim.SetCameraVisible(false); target.Visible = false;
            Call("ArrowPostfix", target.GroupPointerAim);
            check("Native player map: a hidden enemy does not leak through its direction marker",
                !target.GroupPointerAim.Visible, "native group visibility is also required");
            target.Visible = true; Call("ArrowPostfix", target.GroupPointerAim);
            check("Native player map: an already visible player gets an enemy direction without a fog event",
                target.GroupPointerAim.Visible, "player groups skip the native non-player fog handshake");

            NetPact.SetTruce("p0", "p1", true); Call("Tick");
            check("Native player map: peace refreshes an existing marker and removes its enemy direction",
                Same(target.Pointer.Color, yellow) && !target.GroupPointerAim.Visible && distance.PointerAims.Count == 0,
                "an existing pointer must not wait for destruction/recreation");
            int idleUpdates = target.Pointer.Updates;
            for (int i = 0; i < 120; i++) Call("Tick");
            check("Native player map: idle rendering does not rebuild pointers every frame",
                target.Pointer.Updates == idleUpdates, "updates=" + target.Pointer.Updates);

            NetPact.TryOfferAlliance("p0", "p1"); NetPact.TryAcceptAlliance("p1", "p0");
            NetPact.SetTruce("p2", "p1", false); Call("Tick");
            check("Native player map: allies use native friendly coloring and an explicit alliance label",
                Same(target.Pointer.Color, Skin.Instance.dictionaryColors.colorGreen)
                    && target.Pointer.unitNameText.text.Contains("同盟"), target.Pointer.unitNameText.text);
            _observer = "p2"; Call("Tick");
            check("Native player map: the same squad is red to its enemy without changing its authoritative faction",
                Same(target.Pointer.Color, Skin.Instance.dictionaryColors.colorRed) && target.GroupPointerAim.Visible
                    && target.Fraction == "Player" && target.Affiliation["Player"] == "Own" && target.Orders == 0,
                "changing observers cannot modify faction, affiliation tables or orders");
            _observer = "p7"; Call("Tick");
            check("Native player map: a third uninvolved observer sees that same squad as neutral",
                Same(target.Pointer.Color, yellow) && !target.GroupPointerAim.Visible,
                "one globally assigned red/green color cannot represent all eight observers");
            bool allObservers = true;
            for (int i = 0; i < 8; i++)
            {
                _observer = "p" + i; Call("Tick");
                Color expected = i <= 1 ? Skin.Instance.dictionaryColors.colorGreen
                    : i == 2 ? Skin.Instance.dictionaryColors.colorRed : yellow;
                allObservers &= Same(Paint(target, false), expected);
            }
            check("Native player map: all eight observers resolve the same target independently",
                allObservers, "owner, ally, enemy and five neutral observers");

            _observer = "p0"; Call("Tick");
            panel.Reuse(target);
            NetPeerRegistry.Of("p1").Name = "Guest <b>\nOne";
            FieldInfo hosting = typeof(NetPatches).GetField("_hosting", Static);
            object wasHosting = hosting.GetValue(null);
            try
            {
                hosting.SetValue(null, true);
                typeof(NetPatches).GetMethod("BroadcastRoster", Static).Invoke(null, null);
                Call("Tick");
            }
            finally { hosting.SetValue(null, wasHosting); }
            string originalName = target.GroupName;
            check("Native player map: host roster changes refresh safe player identity without renaming the squad",
                target.Pointer.unitNameText.text.Contains("Guest") && !target.Pointer.unitNameText.text.Contains("<b>")
                    && !target.Pointer.unitNameText.text.Contains("\n") && target.GroupName == originalName,
                target.Pointer.unitNameText.text);
            check("Native player map: roster changes refresh identity in an already open information panel",
                panel.Name == originalName && Identity(panel).Contains("Guest") && !Identity(panel).Contains("<b>") && !Identity(panel).Contains("\n<b>"),
                panel.Name + " / " + Identity(panel));
            target.GroupName = "Scout"; target.Pointer.NativeNameChange("Scout");
            check("Native player map: native squad renaming retains the current player attribution",
                target.Pointer.unitNameText.text.Contains("Guest") && target.Pointer.unitNameText.text.Contains("Scout"),
                target.Pointer.unitNameText.text);
            NetPvp.Enabled = false; _observer = "p2"; Call("Tick");
            check("Native player map: disabling player combat removes hostile presentation while retaining diplomacy",
                Same(target.Pointer.Color, yellow) && !target.GroupPointerAim.Visible,
                "the render cannot announce an attackable enemy when PvP is disabled");
            NetPvp.Enabled = true; _observer = "p0"; Call("Tick");
            target.Inactive = true;
            check("Native player map: inactive native squads preserve the native gray state",
                Same(Paint(target, false), Color.gray), "inactive overrides diplomatic colors");
            target.Inactive = false;

            NetCoop.NoteSquadOwner(NetHost.HandleOf(target), "p0"); Call("Tick");
            check("Native player map: a changed owner updates the existing marker and retires the old player's label",
                Same(target.Pointer.Color, target.GetColor()) && target.Pointer.unitNameText.text == "Scout"
                    && target.Pointer.Members && !target.Pointer.EnemyStack,
                target.Pointer.unitNameText.text);
            NetCoop.NoteSquadOwner(NetHost.HandleOf(target), "p1"); Call("Tick");
            var broken = GroupFor("p1"); Paint(broken, false); broken.Pointer.FailUpdates = true;
            NetPact.LeaveAlliance("p0"); NetPact.SetTruce("p0", "p1", false); Call("Tick");
            check("Native player map: a recycled pointer cannot prevent other squads from changing relation",
                Same(target.Pointer.Color, Skin.Instance.dictionaryColors.colorRed),
                "one native object failure must not discard the rest of the diplomatic refresh");
            broken.Pointer.FailUpdates = false; Time.unscaledTime += 1.1f; Call("Tick");
            check("Native player map: a transient pointer failure is retried after the object recovers",
                Same(broken.Pointer.Color, Skin.Instance.dictionaryColors.colorRed),
                "the failed object needs a bounded delayed refresh without another diplomatic change");
            broken.Pointer.FailUpdates = true; Call("Invalidate"); Call("Tick");
            for (int i = 0; i < 3; i++) { Time.unscaledTime += 1.1f; Call("Tick"); }
            broken.Pointer.FailUpdates = false; broken.Pointer.Color = yellow;
            Time.unscaledTime += 20f; Call("Tick");
            check("Native player map: persistent native failures stop after three delayed retries",
                Same(broken.Pointer.Color, yellow), "no infinite frame retry loop");
            Call("Invalidate"); Call("Tick");
            check("Native player map: a new relation refresh recovers an object after exhausted retries",
                Same(broken.Pointer.Color, Skin.Instance.dictionaryColors.colorRed), "a new event starts a new bounded cycle");
            panel.Reuse(target);
            int storageCloses = panel.storagePanel.Closes;
            Call("Invalidate"); Call("Tick");
            check("Native player map: refreshing read-only details does not repeatedly close the same storage binding",
                panel.storagePanel.Closes == storageCloses && !panel.storagePanel.Bound, "release the foreign resource subscription exactly once");
            var panelsCanvas = new UiArtAuditRegressionTests.UiGo("Native info panels canvas", new[] { typeof(UiArtAuditRegressionTests.UiRect) });
            panel.gameObject.transform.parent = panelsCanvas.transform;
            panelsCanvas.SetActive(false); Time.unscaledTime += 1; Call("Invalidate"); Call("Tick");
            panelsCanvas.SetActive(true); Time.unscaledTime += 1; Call("Tick");
            check("Native player map: restoring a hidden native UI layer retains foreign identity and read-only controls",
                Identity(panel).Contains("p1") && !panel.header.editNameBtn.gameObject.activeSelf
                    && !panel.header.nextPanelBtn.gameObject.activeSelf && !panel.storagePanel.Bound,
                "the same panel reappears without another native PreparePanel call");
            string playerName = NetPeerRegistry.Of("p1").Name;
            panelsCanvas.SetActive(false);
            NetPeerRegistry.Of("p1").Name = "界面隐藏期间更新的玩家";
            Call("Invalidate"); Time.unscaledTime += 1; Call("Tick");
            panelsCanvas.SetActive(true); Time.unscaledTime += 1; Call("Tick");
            check("Native player map: a retained hidden panel receives roster changes before it reappears",
                Identity(panel).Contains("界面隐藏期间更新的玩家"), "hidden identity cannot remain at the previous player's name");
            NetPeerRegistry.Of("p1").Name = playerName; Call("Invalidate"); Call("Tick");
            panelsCanvas.SetActive(false); Time.unscaledTime += 1; Call("Tick");
            _active = false; Call("Tick");
            check("Native player map: ending the session restores native markers, names and direction state",
                Same(target.Pointer.Color, target.GetColor()) && target.Pointer.unitNameText.text == "Scout"
                    && !target.GroupPointerAim.Visible && !target.Pointer.EnemyStack
                    && target.Pointer.status.gameObject.activeSelf && distance.PointerAims.Count == 0,
                target.Pointer.unitNameText.text);
            check("Native player map: ending adaptation closes the native panel and releases its subscriptions",
                !panel.gameObject.activeSelf && panel.Closes > 0 && !panel.storagePanel.Bound
                    && panel.header.nextPanelBtn.gameObject.activeSelf && panel.header.previousPanelBtn.gameObject.activeSelf,
                "native ClosePanel must release group, vehicle and storage bindings before reopening");
            panelsCanvas.SetActive(true); _active = true; panel.Reuse(target); Call("Tick");
            check("Native player map: a closed adapted panel can bind and display again", !panel.IsPanelClose
                && !panel.storagePanel.Bound && Identity(panel).Contains("p1"), "opening creates one current identity row");
            panelsCanvas.SetActive(false); Time.unscaledTime += 1; Call("Tick");
            int beforeUnload = panel.Closes;
            Call("RemoveAll");
            check("Native player map: unload closes an open adapted native panel", !panel.gameObject.activeSelf && panel.Closes == beforeUnload + 1 && !panel.storagePanel.Bound,
                "unload follows the same native lifecycle as leaving the room");
            check("Native player map: teardown removes only its native presentation hooks",
                HarmonyLib.Harmony.CountFor("ifz.modpack.player-view") == 0, "presentation hooks removed");
            resolved["Gameplay.Units.Group"] = typeof(NativeGroup);
            resolved["Gameplay.Units.Icons.Pointer"] = typeof(NativePointer);
            resolved["Gameplay.Units.Icons.HumanPointer"] = typeof(NativePointer);
            resolved["UI.DistancePointer.GroupPointerAim"] = typeof(NativeArrow);
            resolved["ColorsMaterialsConfig"] = typeof(Palette);
            count.SetValue(null, AppDomain.CurrentDomain.GetAssemblies().Length);
            hooks = (int)Call("Apply", (Func<string>)(() => _observer), (Func<bool>)(() => _active));
            check("Native player map: missing native palette cannot leave a falsely armed presentation adapter",
                hooks == 0 && HarmonyLib.Harmony.CountFor("ifz.modpack.player-view") == 0,
                "red and friendly colors must come from a resolvable native palette");
        }
        finally
        {
            Call("RemoveAll"); resolved.Clear(); foreach (var entry in saved) resolved[entry.Key] = entry.Value;
            count.SetValue(null, oldCount); NetPact.Reset(); NetCoop.Reset(); NetPeerRegistry.ApplyRoster(peers);
            NetPvp.Enabled = pvp;
            Time.unscaledTime = oldTime;
            if (oldScenes == null) UnityEngine.Resources.All.Remove(typeof(Zenject.SceneContext));
            else UnityEngine.Resources.All[typeof(Zenject.SceneContext)] = oldScenes;
            GameBridge.ClearResolveCache();
        }
    }

    private static void MapOwnershipAndDiscovery(Action<string, bool, string> check)
    {
        var foreign = GroupFor("p1"); new HoverHandler(foreign).OnHovered();
        check("Native player map: hovering another player cannot expose the own-squad weapon range",
            !foreign.FieldOfViewVisualizer.gameObject.activeSelf, "the native player handler otherwise reveals ammunition-dependent ranges");
        var mine = GroupFor("p0"); mine.FieldOfViewVisualizer.gameObject.SetActive(false);
        new HoverHandler(mine).OnHovered();
        check("Native player map: hovering an owned squad preserves its native weapon range",
            mine.FieldOfViewVisualizer.gameObject.activeSelf, "own controls stay native");
        foreign.Spotted(); foreign.Spotted();
        check("Native player map: a newly spotted peaceful player uses one native neutral notification",
            foreign.Messages.Sent.Count == 1 && foreign.Messages.Sent[0] == MessageKind.NeutralSpotted
                && foreign.Messages.Log.Text.Contains("Player 1"), "native discovery includes the real player identity");
        var hostile = GroupFor("p2"); NetPact.SetTruce("p0", "p2", false); hostile.Spotted();
        check("Native player map: a newly spotted hostile player uses the native enemy notification",
            hostile.Messages.Sent.Count == 1 && hostile.Messages.Sent[0] == MessageKind.EnemySpotted,
            "faction tables remain unchanged");
        NetPact.SetTruce("p0", "p2", true);
        var structure = new NativeStructure("native-map-owner-test");
        NetCoop.BindStructure(structure, "p1");
        var marker = new StructureMarker(structure);
        marker.Painter.GetType().GetMethod("SetCurrentColor", Instance).Invoke(marker.Painter, null);
        var header = new StructureHeader(); header.ShowModule(structure);
        check("Native player map: a foreign building uses neutral map coloring and names its actual owner",
            Same(marker.Color, new Color(83f / 85f, .7843137f, .02352941f))
                && header.Name == "仓库" && Identity(header).Contains("Player 1") && !header.editNameBtn.gameObject.activeSelf,
            header.Name + " / " + Identity(header));
        NetPact.SetTruce("p0", "p1", false); Call("Tick");
        check("Native player map: diplomacy updates an existing building marker and its open native header",
            Same(marker.Color, Skin.Instance.dictionaryColors.colorRed) && header.Name == "仓库" && Identity(header).Contains("敌对"),
            header.Name + " / " + Identity(header));
        NetPact.SetTruce("p0", "p1", true);
        _active = false; Call("Tick");
        check("Native player map: leaving restores building colors, native title and editing",
            Same(marker.Color, new Color(.2f, .5f, .8f)) && header.Name == "仓库"
                && header.editNameBtn.gameObject.activeSelf, header.Name);
        _active = true; Call("Tick");
    }

    private static void NativeTargetClick(Action<string, bool, string> check)
    {
        FieldInfo selection = typeof(NetOrders).GetField("_selectedSquads", Static);
        object previousSelection = selection.GetValue(null);
        var previousGuest = NetOrders.GuestMode; var previousActive = NetOrders.Active;
        var previousCanSend = NetOrders.CanSend; var previousCanControl = NetOrders.CanControl;
        var previousHandle = NetOrders.HandleOf; var previousSend = NetOrders.SendIntent;
        bool previousPvp = NetPvp.Enabled;
        try
        {
            NetCoop.Reset(); NetPact.Reset(); NetPvp.Enabled = true;
            object mine = new object(), theirs = new object();
            int myHandle = NetHost.HandleOf(mine), theirHandle = NetHost.HandleOf(theirs);
            NetCoop.NoteSquadOwner(myHandle, "p0"); NetCoop.NoteSquadOwner(theirHandle, "p1");
            var selected = new Selected(mine);
            selection.SetValue(null, typeof(Selected).GetField("_selectedSquads", Instance));
            NetOrders.GuestMode = () => true; NetOrders.Active = () => true; NetOrders.CanSend = () => true;
            NetOrders.CanControl = group => ReferenceEquals(group, mine);
            var foreignSelection = new Selection(theirs); foreignSelection.Select();
            check("Native player map: another player's squad is rejected before native highlight and radio selection",
                !foreignSelection.Selected && foreignSelection.SelectionVoice == 0,
                "blocking only SquadsController.SquadSelected happens after these side effects");
            var ownSelection = new Selection(mine); ownSelection.Select();
            check("Native player map: early selection guard retains own-squad selection",
                ownSelection.Selected && ownSelection.SelectionVoice == 1, "own native selection still executes");
            NetOrders.HandleOf = group => ReferenceEquals(group, mine) ? myHandle : theirHandle;
            var sent = new List<NetOrders.Intent>(); NetOrders.SendIntent = sent.Add;
            MethodInfo click = typeof(Selected).GetMethod("FollowWithSelected");
            NetPact.SetTruce("p0", "p1", false);
            bool native = NetOrders.IntentPrefix(selected, click, new[] { theirs });
            check("Native player map: clicking a declared enemy sends the existing authoritative attack intent",
                !native && sent.Count == 1 && sent[0].Kind == NetOrders.AttackGroup
                    && sent[0].Handle == myHandle && sent[0].TargetHandle == theirHandle,
                "sent=" + sent.Count + " kind=" + (sent.Count == 0 ? 0 : sent[0].Kind));
            NetPact.SetTruce("p0", "p1", true); sent.Clear();
            NetOrders.IntentPrefix(selected, click, new[] { theirs });
            check("Native player map: clicking a peaceful player retains native follow behavior",
                sent.Count == 1 && sent[0].Kind == NetOrders.Follow, "peace must not become an attack");

            var hostGroup = GroupFor("p0"); var enemyGroup = GroupFor("p1");
            selected = new Selected(hostGroup);
            NetOrders.GuestMode = () => false; NetOrders.CanControl = group => ReferenceEquals(group, hostGroup);
            NetOrders.HandleOf = NetHost.HandleOf; NetCoop.Enter("p7");
            NetPact.SetTruce("p0", "p1", false);
            native = NetOrders.IntentPrefix(selected, click, new object[] { enemyGroup });
            var attack = hostGroup.OrdersHandlers.LastOrder as Gameplay.Units.Orders.AttackGroupOrder;
            check("Native player map: host target clicks execute one native attack with the squad owner's context",
                !native && hostGroup.OrdersHandlers.Count == 1 && attack != null
                    && ReferenceEquals(attack.Target, enemyGroup) && NetCoop.CurrentOwner == "p7",
                "a host click must not fall back to a native follow or borrow the ambient purse owner");
        }
        finally
        {
            selection.SetValue(null, previousSelection); NetOrders.GuestMode = previousGuest;
            NetOrders.Active = previousActive; NetOrders.CanSend = previousCanSend;
            NetOrders.CanControl = previousCanControl; NetOrders.HandleOf = previousHandle;
            NetOrders.SendIntent = previousSend; NetPvp.Enabled = previousPvp;
            NetPact.Reset(); NetCoop.Reset();
        }
    }
}

namespace Gameplay.Units.Orders
{
    public sealed class AttackGroupOrder
    {
        public object Target;
        public AttackGroupOrder(object group) { Target = group; }
    }
}
