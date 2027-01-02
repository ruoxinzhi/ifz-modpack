using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using HarmonyLib;
using UnityEngine;

namespace IFZ.ModPack
{
    /// <summary>
    /// Observer-relative presentation on the game's own pointers and selection circles.
    /// Native faction tables also drive AI, pathing and save data, so never edit them
    /// to make another player's squad look neutral or hostile on this machine.
    /// </summary>
    public static class NetPlayerView
    {
        private const string HarmonyId = "ifz.modpack.player-view";
        private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private static readonly Harmony Harmony = new Harmony(HarmonyId);
        private static readonly Color Neutral = new Color(83f / 85f, .7843137f, .02352941f, 1f);
        private enum Relation { Own, Neutral, Allied, Hostile }
        private sealed class Entry
        {
            public object Label;
            public string WrittenName;
            public string CaptionSource;
            public float CaptionWidth, CaptionHeight, CaptionFont;
            public object CaptionFontAsset;
            public object Arrow, ArrowController;
            public bool Spotted;
        }
        private sealed class PointerState { public bool Compact, StatusVisible; }
        private sealed class PanelState
        {
            public object Group, EditButton, NextButton, PreviousButton;
            public bool EditVisible, NextVisible, PreviousVisible, StorageClosed;
            public string WrittenName, WrittenIdentity;
            public NativeGameplayUi.Flow Identity;
        }
        private static ConditionalWeakTable<object, Entry> _entries = new ConditionalWeakTable<object, Entry>();
        private static ConditionalWeakTable<object, PointerState> _pointerStates = new ConditionalWeakTable<object, PointerState>();
        private static ConditionalWeakTable<object, PanelState> _panelStates = new ConditionalWeakTable<object, PanelState>();
        private static readonly List<WeakReference> Groups = new List<WeakReference>();
        private static readonly List<WeakReference> Panels = new List<WeakReference>();
        private static readonly List<WeakReference> StructureIcons = new List<WeakReference>();
        private sealed class HeaderState
        {
            public object Structure, Edit;
            public bool EditVisible;
            public string WrittenName;
            public string WrittenIdentity;
            public NativeGameplayUi.Flow Identity;
        }
        private static ConditionalWeakTable<object, HeaderState> _headers = new ConditionalWeakTable<object, HeaderState>();
        private static readonly List<WeakReference> Headers = new List<WeakReference>();
        private static readonly Dictionary<string, Relation> Relations = new Dictionary<string, Relation>(StringComparer.Ordinal);
        private static Func<string> _localOwner;
        private static Func<bool> _active;
        private static Type _groupType;
        private static MethodInfo _updatePointer, _refreshCircles, _refreshArrow, _updateArrowVisibility;
        private static MethodInfo _fullInfoState;
        private static PropertyInfo _fullInfoLayer;
        private static FieldInfo _arrowGroup, _arrowEnemy, _arrowFog, _nameLabel;
        private static PropertyInfo _skinInstance;
        private static string _observer;
        private static bool _live, _pvp, _dirty, _refreshing, _discover;
        private static int _relationsRevision, _squadsRevision, _structuresRevision;
        private static float _nextDiscovery;
        private static float _nextCaptionMeasure;
        private static float _retryAt = -1f;
        private static int _retryPasses;
        private static bool _paletteReady, _warned;
        private static Color _red, _green;

        public static int Apply(Func<string> localOwner, Func<bool> active)
        {
            RemoveAll();
            _localOwner = localOwner; _active = active;
            _groupType = ReflectionUtil.FindType("Gameplay.Units.Group");
            Type pointer = ReflectionUtil.FindType("Gameplay.Units.Icons.Pointer");
            Type human = ReflectionUtil.FindType("Gameplay.Units.Icons.HumanPointer");
            Type arrow = ReflectionUtil.FindType("UI.DistancePointer.GroupPointerAim");
            Type skin = ReflectionUtil.FindType("ColorsMaterialsConfig");
            MethodInfo color = _groupType == null ? null : _groupType.GetMethod("GetColor", Instance,
                null, new[] { typeof(bool) }, null);
            _updatePointer = pointer == null ? null : pointer.GetMethod("UpdateState", Instance);
            _refreshCircles = _groupType == null ? null : _groupType.GetMethod("RefreshCirclesColor", Instance);
            _refreshArrow = arrow == null ? null : arrow.GetMethod("HandleAffiliationChanged", Instance);
            _updateArrowVisibility = arrow == null ? null : arrow.GetMethod("UpdateVisibility", Instance);
            _arrowGroup = arrow == null ? null : arrow.GetField("_group", Instance);
            _arrowEnemy = arrow == null ? null : arrow.GetField("_isEnemy", Instance);
            _arrowFog = arrow == null ? null : arrow.GetField("_fogVisibility", Instance);
            _nameLabel = human == null ? null : human.GetField("unitNameText", Instance);
            MethodInfo name = human == null ? null : human.GetMethod("TrySetGroupNameText", Instance);
            _skinInstance = skin == null ? null : skin.GetProperty("Instance", BindingFlags.Static | BindingFlags.Public);
            if (color == null || color.ReturnType != typeof(Color) || _updatePointer == null
                || _refreshCircles == null || _nameLabel == null || name == null
                || _refreshArrow == null || _updateArrowVisibility == null || _arrowGroup == null
                || _arrowEnemy == null || _arrowFog == null || _skinInstance == null)
            {
                ModPackLog.Warn("native player view unavailable: native pointer contract incomplete");
                RemoveAll();
                return 0;
            }
            try
            {
                Patch(color, "ColorPostfix");
                Patch(_updatePointer, "PointerPostfix");
                Patch(name, "NamePostfix");
                Patch(_refreshArrow, "ArrowPostfix");
                int count = 4;
                count += PatchOptional(human, "SetGroup", "PointerPartsPostfix", false);
                count += PatchOptional(human, "SetFullInfoProgressBarState", "FullInfoPrefix", true);
                count += PatchOptional(human, "ShowProgressBar", "PrivateStatusPrefix", true);
                count += PatchOptional(human, "SetProgress", "PrivateStatusPrefix", true);
                count += PatchOptional(human, "ShowStatuses", "PrivateStatusPrefix", true);
                _fullInfoState = human.GetMethod("SetFullInfoProgressBarState", Instance);
                _fullInfoLayer = human.GetProperty("GetStateOfFullInfo", Instance);
                Type squads = ReflectionUtil.FindType("Gameplay.Units.SquadsController");
                count += PatchOptional(squads, "OnSquadClicked", "SquadClickPrefix", true);
                count += PatchOptional(squads, "ShowSquadInfoPanel", "SquadPanelPrefix", true);
                Type panel = ReflectionUtil.FindType("UI.InfoPanels.GroupInfoPanel");
                count += PatchOptional(panel, "PreparePanel", "GroupPanelPostfix", false);
                count += PatchOptional(panel, "SetName", "GroupPanelNamePrefix", true);
                count += PatchOptional(panel, "ClosePanel", "GroupPanelClosedPostfix", false);
                Type vehicle = ReflectionUtil.FindType("Gameplay.Units.Icons.VehiclePointer");
                count += PatchOptional(vehicle, "SetVehicleStatus", "PointerPartsPostfix", false);
                Type holder = ReflectionUtil.FindType("Gameplay.Units.Icons.HumanPointerReferenceHolder");
                count += PatchOptional(holder, "Select", "BoxSelectPrefix", true);
                Type handler = ReflectionUtil.FindType("Gameplay.Units.MouseEventHandlers.PlayerMouseEventsHandler");
                count += PatchOptional(handler, "OnHovered", "HoverPrefix", true);
                count += PatchOptional(_groupType, "HandleGroupSpotted", "SpottedPrefix", true);
                MethodInfo hide = _groupType.GetMethod("Hide", Instance, null, new[] { typeof(bool) }, null);
                if (hide != null) { Patch(hide, "HiddenPostfix"); count++; }
                Type icon = ReflectionUtil.FindType("UI.MapIcons.StructureIcon");
                count += PatchOptional(icon, "AssignStructure", "StructureAssignedPostfix", false);
                count += PatchOptional(icon, "SetIconColor", "StructureColorPrefix", true);
                count += PatchOptional(icon, "SetVisualsColor", "StructureColorPrefix", true);
                Type header = ReflectionUtil.FindType("UI.InfoPanels.InfoPanelHeader");
                Type structure = ReflectionUtil.FindType("Gameplay.Rebuilding.Structure");
                MethodInfo module = header == null || structure == null ? null
                    : header.GetMethod("ShowModule", Instance, null, new[] { structure }, null);
                if (module != null) { Patch(module, "StructureHeaderPostfix"); count++; }
                count += PatchOptional(header, "OnPanelClose", "HeaderClosedPostfix", false);
                _discover = _dirty = true;
                return count;
            }
            catch (Exception e)
            {
                ModPackLog.Warn("native player view bind failed: " + ModPackLog.Detail(e));
                RemoveAll();
                return 0;
            }
        }

        private static void Patch(MethodInfo original, string postfix)
        { Harmony.Patch(original, null, new HarmonyMethod(typeof(NetPlayerView).GetMethod(postfix))); }

        private static int PatchOptional(Type type, string name, string hook, bool prefix)
        {
            MethodInfo method = type == null ? null : type.GetMethod(name, Instance | BindingFlags.DeclaredOnly);
            if (method == null) return 0;
            var patch = new HarmonyMethod(typeof(NetPlayerView).GetMethod(hook));
            Harmony.Patch(method, prefix ? patch : null, prefix ? null : patch);
            return 1;
        }

        public static void Invalidate()
        { _dirty = true; _retryAt = -1f; _retryPasses = 0; Relations.Clear(); }

        private static bool Context()
        {
            bool live = _active != null && _active();
            string observer = live && _localOwner != null ? _localOwner() : null;
            live &= !string.IsNullOrEmpty(observer);
            if (_live != live || _observer != observer || _pvp != NetPvp.Enabled
                || _relationsRevision != NetPact.RelationRevision)
            {
                if (live && !_live) { _discover = true; _nextDiscovery = 0f; _paletteReady = false; }
                _live = live; _observer = observer; _pvp = NetPvp.Enabled;
                _relationsRevision = NetPact.RelationRevision;
                Invalidate();
            }
            return _live;
        }

        private static Relation RelationTo(string owner)
        {
            if (owner == _observer) return Relation.Own;
            Relation relation;
            if (!Relations.TryGetValue(owner, out relation))
            {
                relation = NetPact.AreAllied(_observer, owner) ? Relation.Allied
                    : _pvp && NetPact.CanFight(_observer, owner) ? Relation.Hostile : Relation.Neutral;
                Relations[owner] = relation;
            }
            return relation;
        }

        private static bool Identify(object group, out string owner)
        {
            owner = null;
            if (!GameBridge.Alive(group) || !GameBridge.IsPlayer(group)) return false;
            owner = NetCoop.OwnerOfGroup(group);
            return !string.IsNullOrEmpty(owner);
        }

        private static Entry Observe(object group)
        {
            if (!GameBridge.Alive(group) || !GameBridge.IsPlayer(group)) return null;
            Entry entry;
            if (!_entries.TryGetValue(group, out entry))
            {
                entry = new Entry(); _entries.Add(group, entry);
                Groups.Add(new WeakReference(group)); _dirty = true;
            }
            return entry;
        }

        public static void ColorPostfix(object __instance, bool gameCamera, ref Color __result)
        {
            string owner;
            if (!Context() || !Identify(__instance, out owner)) return;
            Observe(__instance);
            Relation relation = RelationTo(owner);
            if (relation == Relation.Own || IsGray(__result)) return;
            if (relation == Relation.Neutral) __result = Neutral;
            else if (ReadPalette()) __result = relation == Relation.Hostile ? _red : _green;
        }

        private static bool IsGray(Color value)
        { return Math.Abs(value.r - .5f) < .0001f && Math.Abs(value.g - .5f) < .0001f && Math.Abs(value.b - .5f) < .0001f; }

        private static bool ReadPalette()
        {
            if (_paletteReady) return true;
            object skin = _skinInstance == null ? null : _skinInstance.GetValue(null, null);
            object palette = GameBridge.Member(skin, "dictionaryColors");
            object red = GameBridge.Member(palette, "colorRed"), green = GameBridge.Member(palette, "colorGreen");
            if (!(red is Color) || !(green is Color)) return false;
            _red = (Color)red; _green = (Color)green; _paletteReady = true;
            return true;
        }

        public static void PointerPostfix(object __instance, object group)
        {
            if (Observe(group) == null) return;
            PresentName(__instance, group);
            PresentDetails(__instance, group);
        }

        private static bool OtherPlayer(object group)
        {
            string owner;
            return Context() && Identify(group, out owner) && owner != _observer;
        }

        public static void PointerPartsPostfix(object __instance)
        { PresentDetails(__instance, GameBridge.Member(__instance, "Group")); }

        public static void FullInfoPrefix(object __instance, ref bool __0)
        { if (OtherPlayer(GameBridge.Member(__instance, "Group"))) __0 = false; }

        public static bool PrivateStatusPrefix(object __instance)
        { return !OtherPlayer(GameBridge.Member(__instance, "Group")); }

        // Not readonly: the regression harness restores static readonly collections by
        // Clear()/Add(), which a raw array refuses.
        private static Type[] BoolArgument = { typeof(bool) };

        private static void Invoke(object target, string method)
        {
            MethodInfo call = GameBridge.MethodNoArgs(target.GetType(), method);
            if (call != null) call.Invoke(target, null);
        }

        private static void SetPartActive(object part, bool active)
        {
            object go = GameBridge.Member(part, "gameObject") ?? GameBridge.Member(part, "cachedGameObject");
            MethodInfo set = go == null ? null : GameBridge.MethodWith(go.GetType(), "SetActive", BoolArgument);
            if (set != null) set.Invoke(go, new object[] { active });
        }

        private static void PresentDetails(object pointer, object group)
        {
            if (!GameBridge.Alive(pointer) || _nameLabel == null || !_nameLabel.DeclaringType.IsInstanceOfType(pointer)) return;
            PointerState state = _pointerStates.GetOrCreateValue(pointer);
            bool other = OtherPlayer(group);
            if (other)
            {
                if (!state.Compact)
                {
                    object status = GameBridge.Member(pointer, "status");
                    state.StatusVisible = object.Equals(GameBridge.Member(GameBridge.Member(status, "gameObject"), "activeSelf"), true);
                    Invoke(pointer, "OverrideBillboardStackSettingsAsEnemy");
                    state.Compact = true;
                }
                Invoke(pointer, "DisableMembersIndicators");
                Invoke(pointer, "HideStatuses");
                Invoke(pointer, "HideProgressBar");
                if (_fullInfoState != null) _fullInfoState.Invoke(pointer, new object[] { false });
            }
            else if (state.Compact)
            {
                state.Compact = false;
                if (!GameBridge.IsPlayer(group))
                {
                    // SetGroup already installed the new NPC's native appearance.
                    SetText(_nameLabel.GetValue(pointer), "");
                    return;
                }
                Invoke(pointer, "ResetBillboardStackSettings");
                Invoke(pointer, "EnableMembersIndicators");
                SetPartActive(GameBridge.Member(pointer, "status"), state.StatusVisible);
                bool full = _fullInfoLayer != null && object.Equals(_fullInfoLayer.GetValue(pointer, null), true);
                if (_fullInfoState != null) _fullInfoState.Invoke(pointer, new object[] { full });
            }
        }

        public static bool SquadClickPrefix(object __0)
        {
            if (!OtherPlayer(__0)) return true;
            ShowGroupInfo(__0);
            return false;
        }

        public static bool SquadPanelPrefix(object __0)
        { return SquadClickPrefix(__0); }

        public static bool BoxSelectPrefix(object __instance)
        {
            object pointer = GameBridge.Member(__instance, "HumanPointer");
            return !OtherPlayer(GameBridge.Member(pointer, "Group"));
        }

        public static bool HoverPrefix(object __instance)
        {
            object group = GameBridge.Member(__instance, "Group");
            if (!OtherPlayer(group)) return true;
            Invoke(group, "RefreshCirclesColor");
            object range = GameBridge.Member(group, "FieldOfViewVisualizer");
            if (range != null) { Invoke(range, "DisableThrowableWeaponVisualization"); SetPartActive(range, false); }
            return false;
        }

        public static bool SpottedPrefix(object __instance)
        {
            if (NetVision.Active && !NetVision.Visible(__instance)) return false;
            if (!OtherPlayer(__instance)) return true;
            Entry entry = Observe(__instance);
            if (entry == null || entry.Spotted || RelationTo(NetCoop.OwnerOfGroup(__instance)) == Relation.Allied) return false;
            MethodInfo visible = GameBridge.MethodNoArgs(__instance.GetType(), "IsVisible");
            if (visible != null && !object.Equals(visible.Invoke(__instance, null), true)) return false;
            try
            {
                object sender = GameBridge.Member(__instance, "_gameCommunicatesSender");
                Type builderType = ReflectionUtil.FindType("UI.TransmissionLogLogic.LogDialogueLineData+Builder");
                if (sender == null || builderType == null) return false;
                object builder = Activator.CreateInstance(builderType, true);
                object position = GameBridge.Member(__instance, "Position");
                builderType.GetMethod("SetPositionToShow").Invoke(builder, new[] { position });
                builderType.GetMethod("SetTextToShow").Invoke(builder, new object[] { "发现玩家：" + DisplayName(__instance, false) });
                object line = builderType.GetMethod("Build").Invoke(builder, null);
                sender.GetType().GetMethod("SetCenterPosition").Invoke(sender, new[] { position });
                sender.GetType().GetMethod("SetTransmissionLog").Invoke(sender, new[] { line });
                MethodInfo send = sender.GetType().GetMethod("Send");
                Type kind = send.GetParameters()[0].ParameterType;
                bool hostile = RelationTo(NetCoop.OwnerOfGroup(__instance)) == Relation.Hostile;
                send.Invoke(sender, new[] { Enum.Parse(kind, hostile ? "EnemySpotted" : "NeutralSpotted") });
                entry.Spotted = true;
            }
            catch (Exception e) { ModPackLog.VerboseInfo("native player discovery: " + ModPackLog.Detail(e)); }
            return false;
        }

        public static void HiddenPostfix(object __instance)
        {
            Entry entry;
            if (_entries.TryGetValue(__instance, out entry)) entry.Spotted = false;
        }

        public static void StructureAssignedPostfix(object __instance)
        {
            StructureIcons.RemoveAll(reference => !GameBridge.Alive(reference.Target));
            foreach (WeakReference reference in StructureIcons)
                if (ReferenceEquals(reference.Target, __instance)) { RefreshStructure(__instance); return; }
            StructureIcons.Add(new WeakReference(__instance));
            RefreshStructure(__instance);
        }

        public static void StructureColorPrefix(object __instance, ref Color __0)
        {
            if (!Context()) return;
            string owner = NetCoop.OwnerOfStructure(GameBridge.Member(__instance, "_structure"));
            if (string.IsNullOrEmpty(owner) || owner == _observer || IsGray(__0)) return;
            Relation relation = RelationTo(owner);
            if (relation == Relation.Neutral) __0 = Neutral;
            else if (ReadPalette()) __0 = relation == Relation.Hostile ? _red : _green;
        }

        private static void RefreshStructure(object icon)
        {
            object painter = GameBridge.Member(icon, "Painter");
            if (GameBridge.Alive(painter)) Invoke(painter, "SetCurrentColor");
        }

        public static void StructureHeaderPostfix(object __instance, object __0)
        {
            RestoreHeader(__instance);
            if (!Context() || NetCoop.OwnerOfStructure(__0) == null) return;
            object edit = GameBridge.Member(__instance, "editNameBtn");
            _headers.Add(__instance, new HeaderState { Structure = __0, Edit = edit,
                EditVisible = object.Equals(GameBridge.Member(GameBridge.Member(edit, "gameObject"), "activeSelf"), true) });
            Headers.Add(new WeakReference(__instance));
            PresentHeader(__instance);
        }

        private static void PresentHeader(object header)
        {
            HeaderState state;
            if (!_headers.TryGetValue(header, out state)) return;
            if (!ReferenceEquals(GameBridge.Member(header, "_displayedStructure"), state.Structure)) return;
            string owner = NetCoop.OwnerOfStructure(state.Structure);
            bool other = _live && !string.IsNullOrEmpty(owner) && owner != _observer;
            MethodInfo getName = GameBridge.MethodNoArgs(state.Structure.GetType(), "GetName");
            string name = getName == null ? "" : getName.Invoke(state.Structure, null) as string;
            name = Clean(name);
            string identity = other ? name + "\n" + PlayerIdentity(owner) : null;
            if (state.WrittenIdentity != identity || state.Identity == null && identity != null)
            {
                if (state.Identity != null) state.Identity.Dispose();
                state.Identity = identity == null ? null : NativeGameplayUi.Identity(header, identity,
                    () => _live && ReferenceEquals(GameBridge.Member(header, "_displayedStructure"), state.Structure));
                state.WrittenIdentity = identity;
                NativeGameplayUi.Rebuild(header, state.Identity == null ? null : state.Identity.Root);
            }
            SetPartActive(state.Edit, other ? false : state.EditVisible);
            if (state.WrittenName == name) return;
            MethodInfo fill = header.GetType().GetMethod("FillName", Instance, null,
                new[] { typeof(string), typeof(Action<string>) }, null);
            if (fill != null) fill.Invoke(header, new object[] { name, null });
            state.WrittenName = name;
        }

        private static void RestoreHeader(object header)
        {
            HeaderState state;
            if (!_headers.TryGetValue(header, out state)) return;
            if (state.Identity != null) state.Identity.Dispose();
            state.Identity = null; state.WrittenIdentity = null;
            SetPartActive(state.Edit, state.EditVisible);
            if (ReferenceEquals(GameBridge.Member(header, "_displayedStructure"), state.Structure))
            {
                state.WrittenName = null;
                bool live = _live; _live = false;
                try { PresentHeader(header); }
                finally { _live = live; }
            }
            _headers.Remove(header);
            Headers.RemoveAll(reference => !GameBridge.Alive(reference.Target) || ReferenceEquals(reference.Target, header));
        }

        public static void HeaderClosedPostfix(object __instance)
        { RestoreHeader(__instance); }

        public static void ShowGroupInfo(object group)
        {
            object controller = GameBridge.Resolve("Gameplay.Units.Enemy.GroupsController");
            MethodInfo show = controller == null ? null : GameBridge.Method(controller.GetType(), "ShowGroupInfoPanel");
            if (show == null)
            { ModPackLog.Warn("native player group information unavailable"); return; }
            show.Invoke(controller, new[] { group });
        }

        public static void GroupPanelPostfix(object __instance, object __0)
        {
            RestorePanel(__instance);
            if (!OtherPlayer(__0)) return;
            object edit = GameBridge.Member(GameBridge.Member(__instance, "header"), "editNameBtn");
            object header = GameBridge.Member(__instance, "header");
            object next = GameBridge.Member(header, "nextPanelBtn"), previous = GameBridge.Member(header, "previousPanelBtn");
            var state = new PanelState { Group = __0, EditButton = edit,
                EditVisible = PartActive(edit), NextButton = next, PreviousButton = previous,
                NextVisible = PartActive(next), PreviousVisible = PartActive(previous) };
            _panelStates.Add(__instance, state);
            Panels.Add(new WeakReference(__instance));
            PresentPanel(__instance, state);
        }

        private static void PresentPanel(object panel, PanelState state)
        {
            SetPartActive(state.EditButton, false);
            string name = Clean(GameBridge.Member(state.Group, "GroupName") as string);
            if (state.WrittenName != name)
            {
                MethodInfo fill = panel.GetType().GetMethod("FillName", Instance, null, new[] { typeof(string) }, null);
                if (fill != null) fill.Invoke(panel, new object[] { name });
                state.WrittenName = name;
            }
            string identity = name + "\n" + PlayerIdentity(NetCoop.OwnerOfGroup(state.Group));
            if (state.WrittenIdentity != identity || state.Identity == null)
            {
                if (state.Identity != null) state.Identity.Dispose();
                state.Identity = NativeGameplayUi.Identity(GameBridge.Member(panel, "header"), identity,
                    () => OtherPlayer(state.Group) && ReferenceEquals(GameBridge.Member(panel, "_group"), state.Group)
                        && !Equals(GameBridge.Member(panel, "IsPanelClose"), true));
                state.WrittenIdentity = identity;
                NativeGameplayUi.Rebuild(panel, state.Identity == null ? null : state.Identity.Root);
            }
            Invoke(panel, "HideNextPrevButtons");
            object storage = GameBridge.Member(panel, "storagePanel");
            if (GameBridge.Alive(storage) && !state.StorageClosed)
            {
                Invoke(storage, "OnPanelClose");
                SetPartActive(storage, false);
                state.StorageClosed = true;
            }
        }

        private static bool PartActive(object part)
        { return Equals(GameBridge.Member(GameBridge.Member(part, "gameObject"), "activeSelf"), true); }

        public static bool GroupPanelNamePrefix(object __instance)
        { return !OtherPlayer(GameBridge.Member(__instance, "_group")); }

        public static void GroupPanelClosedPostfix(object __instance)
        { RestorePanel(__instance); }

        private static void RestorePanel(object panel, bool close = false)
        {
            PanelState state;
            if (panel == null || !_panelStates.TryGetValue(panel, out state)) return;
            SetPartActive(state.EditButton, state.EditVisible);
            SetPartActive(state.NextButton, state.NextVisible);
            SetPartActive(state.PreviousButton, state.PreviousVisible);
            if (state.Identity != null) state.Identity.Dispose();
            state.Identity = null;
            _panelStates.Remove(panel);
            Panels.RemoveAll(reference => ReferenceEquals(reference.Target, panel) || !GameBridge.Alive(reference.Target));
            if (close && ReferenceEquals(GameBridge.Member(panel, "_group"), state.Group))
                try { Invoke(panel, "ClosePanel"); }
                catch (Exception e) { ModPackLog.Warn("native player panel close: " + ModPackLog.Detail(e)); }
        }

        private static void RestorePanels()
        {
            while (Panels.Count > 0)
            {
                object panel = Panels[Panels.Count - 1].Target;
                Panels.RemoveAt(Panels.Count - 1);
                if (GameBridge.Alive(panel)) RestorePanel(panel, true);
            }
        }

        private static void RefreshPanels()
        {
            for (int i = Panels.Count - 1; i >= 0; i--)
            {
                object panel = Panels[i].Target;
                if (!GameBridge.Alive(panel)) { Panels.RemoveAt(i); continue; }
                PanelState state;
                if (!_panelStates.TryGetValue(panel, out state)) { Panels.RemoveAt(i); continue; }
                bool same = ReferenceEquals(GameBridge.Member(panel, "_group"), state.Group);
                if (!OtherPlayer(state.Group) || !same)
                { RestorePanel(panel, same && !OtherPlayer(state.Group)); continue; }
                PresentPanel(panel, state);
            }
        }

        public static void NamePostfix(object __instance)
        { PresentName(__instance, GameBridge.Member(__instance, "Group")); }

        private static void PresentName(object pointer, object group)
        {
            Entry entry = Observe(group);
            if (entry == null || pointer == null || _nameLabel == null
                || !_nameLabel.DeclaringType.IsInstanceOfType(pointer)) return;
            object label = _nameLabel.GetValue(pointer);
            if (!GameBridge.Alive(label)) return;
            string owner;
            if (!Context() || !Identify(group, out owner) || RelationTo(owner) == Relation.Own)
            { RestoreName(entry, group); return; }
            string source = DisplayName(group, true);
            object rect = GameBridge.Member(GameBridge.Member(label, "rectTransform"), "rect");
            object margin = GameBridge.Member(label, "margin");
            float width = NativeTypography.Number(GameBridge.Member(rect, "width"))
                - NativeTypography.Number(GameBridge.Member(margin, "x")) - NativeTypography.Number(GameBridge.Member(margin, "z"));
            float height = NativeTypography.Number(GameBridge.Member(rect, "height"))
                - NativeTypography.Number(GameBridge.Member(margin, "y")) - NativeTypography.Number(GameBridge.Member(margin, "w"));
            float font = NativeTypography.FontSize(label, 14f);
            object fontAsset = GameBridge.Member(label, "font");
            string value = entry.WrittenName;
            if (!ReferenceEquals(entry.Label, label) || entry.CaptionSource != source || entry.CaptionWidth != width
                || entry.CaptionHeight != height || entry.CaptionFont != font || !ReferenceEquals(entry.CaptionFontAsset, fontAsset))
            {
                if (!_refreshing && entry.CaptionSource != null && entry.CaptionSource != source) _dirty = true;
                value = NativeGameplayUi.FitLine(label, source, width, height);
                entry.CaptionSource = source; entry.CaptionWidth = width; entry.CaptionHeight = height; entry.CaptionFont = font;
                entry.CaptionFontAsset = fontAsset;
            }
            SetText(label, value);
            entry.Label = label; entry.WrittenName = value;
        }

        private static string DisplayName(object group, bool compact)
        {
            string owner = NetCoop.OwnerOfGroup(group);
            string squad = Clean(GameBridge.Member(group, "GroupName") as string);
            return PlayerIdentity(owner) + (squad.Length == 0 ? "" : " \u00b7 " + squad);
        }

        private static string PlayerIdentity(string owner)
        {
            string relation = RelationTo(owner) == Relation.Allied ? "\u540c\u76df"
                : RelationTo(owner) == Relation.Hostile ? "\u654c\u5bf9" : "\u4e2d\u7acb";
            return "[" + relation + "] " + Clean(NetPeerRegistry.NameOf(owner)) + " (" + Clean(owner) + ")";
        }

        private static string Clean(string value)
        {
            var clean = new StringBuilder();
            foreach (char c in value ?? "")
                clean.Append(c == '<' ? '\uff1c' : c == '>' ? '\uff1e' : char.IsControl(c) ? ' ' : c);
            return clean.ToString().Trim();
        }

        private static void SetText(object label, string text)
        {
            PropertyInfo property = label.GetType().GetProperty("text", Instance);
            if (property != null && property.CanWrite) property.SetValue(label, text, null);
        }

        private static void RestoreName(Entry entry, object group)
        {
            if (GameBridge.Alive(entry.Label) && entry.WrittenName != null
                && string.Equals(GameBridge.Member(entry.Label, "text") as string, entry.WrittenName, StringComparison.Ordinal))
                SetText(entry.Label, GameBridge.Member(group, "GroupName") as string ?? "");
            entry.Label = null; entry.WrittenName = null;
            entry.CaptionSource = null;
        }

        public static void ArrowPostfix(object __instance)
        {
            if (_arrowGroup == null || _arrowEnemy == null || _updateArrowVisibility == null) return;
            object group = _arrowGroup.GetValue(__instance);
            string owner;
            bool live = Context();
            Entry entry;
            if (!Identify(group, out owner))
            {
                if (group != null && _entries.TryGetValue(group, out entry)) RemoveArrow(entry);
                return;
            }
            entry = Observe(group);
            bool hostile = live && RelationTo(owner) == Relation.Hostile;
            if (hostile) RegisterArrow(entry, __instance);
            else RemoveArrow(entry);
            if (!live) return;
            _arrowEnemy.SetValue(__instance, hostile);
            // Player groups are visible before SetGroup subscribes to fog events.
            // Seed the same native gate; subsequent Show/Hide events keep it current.
            MethodInfo visible = GameBridge.MethodNoArgs(group.GetType(), "IsVisible");
            if (visible != null) _arrowFog.SetValue(__instance,
                object.Equals(visible.Invoke(group, null), true) && NetVision.Visible(group));
            _updateArrowVisibility.Invoke(__instance, null);
        }

        private static void RegisterArrow(Entry entry, object arrow)
        {
            if (ReferenceEquals(entry.Arrow, arrow) && GameBridge.Alive(entry.ArrowController)) return;
            RemoveArrow(entry);
            object controller = GameBridge.Resolve("Controllers.DistancePointerController");
            IList arrows = GameBridge.Member(controller, "PointerAims") as IList;
            if (arrows == null || arrows.Contains(arrow)) return;
            MethodInfo subscribe = GameBridge.Method(controller.GetType(), "Subscribe");
            if (subscribe == null) return;
            subscribe.Invoke(controller, new[] { arrow });
            entry.Arrow = arrow; entry.ArrowController = controller;
        }

        private static void RemoveArrow(Entry entry)
        {
            if (entry == null || entry.Arrow == null) return;
            if (GameBridge.Alive(entry.ArrowController))
            {
                MethodInfo remove = GameBridge.Method(entry.ArrowController.GetType(), "Unsubscribe");
                if (remove != null) remove.Invoke(entry.ArrowController, new[] { entry.Arrow });
            }
            entry.Arrow = entry.ArrowController = null;
        }

        public static void Tick()
        {
            if (_groupType == null || _refreshing) return;
            try
            {
                bool live = Context();
                if (_squadsRevision != NetCoop.SquadOwnershipRevision)
                { _squadsRevision = NetCoop.SquadOwnershipRevision; _discover = true; _nextDiscovery = 0f; Invalidate(); }
                if (_structuresRevision != NetCoop.OwnershipRevision)
                { _structuresRevision = NetCoop.OwnershipRevision; Invalidate(); }
                if (live && _discover && Time.unscaledTime >= _nextDiscovery)
                {
                    _nextDiscovery = Time.unscaledTime + 1f;
                    IEnumerable squads = GameBridge.Member(GameBridge.Resolve("Gameplay.Units.SquadsController"), "Squads") as IEnumerable;
                    if (squads != null)
                    {
                        foreach (object group in squads) Observe(group);
                        _discover = false;
                    }
                }
                if (live && Time.unscaledTime >= _nextCaptionMeasure)
                {
                    _nextCaptionMeasure = Time.unscaledTime + .5f;
                    foreach (WeakReference reference in Groups)
                    {
                        object group = reference.Target;
                        if (!GameBridge.Alive(group)) continue;
                        object pointer = GameBridge.Member(group, "Pointer");
                        if (GameBridge.Alive(pointer)) PresentName(pointer, group);
                    }
                }
                if (!_dirty && (_retryAt < 0f || Time.unscaledTime < _retryAt)) return;
                if (!live) RestorePanels();
                _dirty = false; _refreshing = true;
                _retryAt = -1f;
                bool failed = false;
                for (int i = Groups.Count - 1; i >= 0; i--)
                {
                    object group = Groups[i].Target;
                    if (!GameBridge.Alive(group)) { Groups.RemoveAt(i); continue; }
                    try { Refresh(group); }
                    catch (Exception e)
                    {
                        failed = true;
                        if (!_warned) ModPackLog.Warn("native player view refresh: " + ModPackLog.Detail(e));
                        _warned = true;
                    }
                }
                RefreshPanels();
                for (int i = StructureIcons.Count - 1; i >= 0; i--)
                {
                    object icon = StructureIcons[i].Target;
                    if (!GameBridge.Alive(icon)) { StructureIcons.RemoveAt(i); continue; }
                    RefreshStructure(icon);
                }
                for (int i = Headers.Count - 1; i >= 0; i--)
                {
                    object header = Headers[i].Target;
                    if (!GameBridge.Alive(header)) { Headers.RemoveAt(i); continue; }
                    if (live) PresentHeader(header);
                    else RestoreHeader(header);
                }
                if (failed && _retryPasses < 3)
                { _retryPasses++; _retryAt = Time.unscaledTime + 1f; }
                if (!failed) { _warned = false; _retryPasses = 0; }
            }
            catch (Exception e)
            {
                if (!_warned) ModPackLog.Warn("native player view refresh: " + ModPackLog.Detail(e));
                _warned = true;
            }
            finally { _refreshing = false; }
        }

        private static void Refresh(object group)
        {
            Entry entry;
            if (!_entries.TryGetValue(group, out entry)) return;
            if (!_live) RemoveArrow(entry);
            object pointer = GameBridge.Member(group, "Pointer");
            if (GameBridge.Alive(pointer))
            {
                bool highlighted = object.Equals(GameBridge.Member(pointer, "IsHighlighted"), true);
                if (!_live) RestoreName(entry, group);
                _updatePointer.Invoke(pointer, new[] { group });
                PresentDetails(pointer, group);
                if (highlighted)
                {
                    MethodInfo highlight = GameBridge.Method(pointer.GetType(), "HighlightIcon");
                    if (highlight != null) highlight.Invoke(pointer, null);
                }
                _refreshCircles.Invoke(group, null);
            }
            object arrow = GameBridge.Member(group, "GroupPointerAim");
            if (GameBridge.Alive(arrow) && _arrowGroup.GetValue(arrow) != null)
                _refreshArrow.Invoke(arrow, null);
        }

        public static void RemoveAll()
        {
            _active = null; _localOwner = null; _live = false;
            RestorePanels();
            for (int i = Headers.Count - 1; i >= 0; i--)
                if (GameBridge.Alive(Headers[i].Target)) RestoreHeader(Headers[i].Target);
            foreach (WeakReference reference in StructureIcons)
                if (GameBridge.Alive(reference.Target)) RefreshStructure(reference.Target);
            StructureIcons.Clear(); Headers.Clear(); _headers = new ConditionalWeakTable<object, HeaderState>();
            if (_groupType != null)
            {
                foreach (WeakReference reference in Groups)
                {
                    object group = reference.Target;
                    if (!GameBridge.Alive(group)) continue;
                    try { Refresh(group); }
                    catch (Exception e) { ModPackLog.VerboseInfo("native player view restore: " + ModPackLog.Detail(e)); }
                }
            }
            Harmony.UnpatchAll(HarmonyId);
            Groups.Clear(); _entries = new ConditionalWeakTable<object, Entry>(); Relations.Clear();
            _pointerStates = new ConditionalWeakTable<object, PointerState>();
            _panelStates = new ConditionalWeakTable<object, PanelState>();
            _groupType = null; _observer = null; _skinInstance = null;
            _updatePointer = _refreshCircles = _refreshArrow = _updateArrowVisibility = null;
            _fullInfoState = null;
            _fullInfoLayer = null;
            _arrowGroup = _arrowEnemy = _arrowFog = _nameLabel = null;
            _dirty = _discover = _refreshing = _paletteReady = _warned = false;
            _relationsRevision = _squadsRevision = _structuresRevision = -1; _nextDiscovery = 0f;
            _nextCaptionMeasure = 0f;
            _retryAt = -1f; _retryPasses = 0;
        }
    }
}
