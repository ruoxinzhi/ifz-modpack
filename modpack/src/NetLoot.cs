using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using Drop = Gameplay.GameResources.Resource;
using Stores = IFZ.ModPack.NetConstructionOrders;

namespace IFZ.ModPack
{
    // Pickup is a native collision, not an RPC that grants the clicked resource.
    // A trigger that was already occupied when a bag was full has no second Enter.
    internal sealed class NetPickupContact : MonoBehaviour
    {
        internal Component Detector;
        private float _next;
        private int _sampleFrame = -1;

        private void OnTriggerStay(Collider other)
        {
            if (!NetPatches.Hosting || !Detector || !other || GameplayPersistence.NativeSaveInProgress
                || GameplayPersistence.NativeLoadInProgress) return;
            // Sample all contacts in one frame, without retaining destroyed colliders
            // (Unity need not send Exit when a resource is removed).
            if (Time.time >= _next) { _next = Time.time + .5f; _sampleFrame = Time.frameCount; }
            if (Time.frameCount != _sampleFrame) return;
            NetLoot.CollectContact(Detector, other);
        }
    }

    /// <summary>Per-seat replicas, independent of construction and of local path prediction.</summary>
    internal static class NetLoot
    {
        private const string HookId = "ifz.modpack.loot";
        private const int MaxSquads = 256, MaxDrops = 4096, MaxMembers = 4096;
        private static readonly Harmony Hooks = new Harmony(HookId);
        private static readonly Dictionary<string, Sent> Last = new Dictionary<string, Sent>();
        private static readonly Dictionary<object, float> Progress = new Dictionary<object, float>();
        private static readonly Dictionary<string, Dictionary<int, string>> LastBuildings =
            new Dictionary<string, Dictionary<int, string>>(StringComparer.Ordinal);
        internal static Func<string, string, string, float, bool> SendDiscard;
        internal static Action<string> Say;
        private static float _nextSample;
        private static bool _groundAuthority;
        private sealed class Sent { internal WeakReference Session; internal byte[] Data; internal float RefreshAt; }
        private sealed class Squad
        {
            internal int Handle;
            internal string Car, Building, PreviousBuilding;
            internal bool HasPreviousWork;
            internal float PreviousTotal, PreviousLeft;
            internal bool Searching;
            internal float Total, Left;
            internal Stores.Container Bag, Trunk, Found, PreviousFound;
            internal List<Equipped> Equipment;
        }
        private sealed class Equipped
        {
            internal string Id, Weapon, Gear, Ammo;
            internal float GearQuantity, AmmoQuantity, AmmoMaximum;
        }
        private sealed class Item
        {
            internal string Kind;
            internal float Amount, Maximum;
            internal Vector3 Position;
        }

        internal static void Install()
        {
            Hooks.UnpatchAll(HookId);
            Hook("Gameplay.ResourceDetection", "OnTriggerEnter", "PickupPrefix", false);
            Hook("Gameplay.Scavenge.ScavengeHandler", "Execute", "PointerPostfix", true);
            Hook("UI.SquadLabel", "SetScavengingProgress", "LabelPrefix", false);
            Hook("Gameplay.Units.Player.PlayerGroupStatusHandler", "GetPlayerGroupStatus", "StatusPostfix", true);
            Hook("UI.InfoPanels.SquadPanelInfo", "UpdateHeader", "HeaderPostfix", true);
            Hook("Controllers.ResourceDiscardController", "HandleDiscardClicked", "DiscardPrefix", false);
        }
        private static void Hook(string type, string name, string handler, bool postfix)
        {
            var method = GameBridge.Method(ReflectionUtil.FindType(type), name);
            if (method == null) { ModPackLog.Warn("loot hook unavailable: " + type + "." + name); return; }
            var callback = typeof(NetLoot).GetMethod(handler, BindingFlags.Static | BindingFlags.NonPublic);
            if (callback.IsGenericMethodDefinition) callback = callback.MakeGenericMethod(method.ReturnType);
            var patch = new HarmonyMethod(callback);
            Hooks.Patch(method, postfix ? null : patch, postfix ? patch : null);
        }
        internal static void Reset()
        {
            Last.Clear(); Progress.Clear(); LastBuildings.Clear(); _nextSample = 0; _groundAuthority = false;
        }
        internal static void RemoveAll() { Hooks.UnpatchAll(HookId); Reset(); SendDiscard = null; Say = null; }

        internal static void WatchDetector(Component detector)
        {
            if (detector == null) return;
            var contact = detector.gameObject.GetComponent<NetPickupContact>();
            if (contact == null) contact = detector.gameObject.AddComponent<NetPickupContact>();
            contact.Detector = detector;
        }
        internal static void CollectContact(Component detector, Collider other)
        {
            Drop item = other.gameObject.GetComponent<Drop>();
            if (item == null || item.IsDestroying || !item.CanBeCollectedBySquad) return;
            // Keep native blocked-group, equipment, ammo, vehicle and capacity checks.
            GameBridge.Method(detector.GetType(), "OnTriggerEnter", 1).Invoke(detector, new object[] { other });
        }
        internal static bool DiscardPrefix(object __instance)
        {
            if (NetPatches.WorldAuthority || SendDiscard == null) return true;
            try
            {
                object selected = GameBridge.Member(__instance, "_selectedCharacter");
                object resource = GameBridge.Member(__instance, "_selectedResource");
                object canvas = GameBridge.Member(__instance, "_discardResourceCanvas");
                float amount = Convert.ToSingle(GameBridge.Member(canvas, "ResourceCount") ?? 0f);
                if (resource == null || !Finite(amount) || amount <= 0f) return false;
                string person = selected == null ? "" : GameBridge.Member(selected, "Id") as string;
                string target = "";
                if (selected == null)
                    target = LocateContainer(NetPatches.CurrentSeat,
                        GameBridge.Member(__instance, "_selectedContainer"));
                if (string.IsNullOrEmpty(person) && string.IsNullOrEmpty(target))
                {
                    Say?.Invoke("暂时无法定位要丢弃的物资，请关闭窗口后重试。");
                    return false;
                }
                if (!SendDiscard(target ?? "", person ?? "", resource.ToString(), amount)) return false;
                GameBridge.Method(__instance.GetType(), "Clear", 0)?.Invoke(__instance, null);
                return false;
            }
            catch (Exception e)
            {
                Say?.Invoke("丢弃命令未发出：" + e.GetBaseException().Message);
                return false;
            }
        }
        private static string LocateContainer(string owner, object container)
        {
            if (container == null || string.IsNullOrEmpty(owner)) return null;
            foreach (int handle in NetCoop.SquadsOf(owner))
            {
                object group = NetGroups.ByHandle(handle) ?? NetHost.GroupByHandle(handle);
                if (group == null) continue;
                if (ReferenceEquals(GameBridge.Member(group, "ResourcesContainer"), container))
                    return "g:" + handle;
                object car = Vehicle(group);
                if (ReferenceEquals(GameBridge.Member(car, "Trunk"), container))
                {
                    string carId = GameBridge.Member(car, "Id") as string;
                    return string.IsNullOrEmpty(carId) ? null : "t:" + handle + ":" + carId;
                }
            }
            object controller = GameBridge.Resolve("Controllers.BuildingsController");
            string key = FindStructureContainer(GameBridge.Member(controller, "AdaptedBuildings") as IEnumerable, container);
            if (key != null) return "s:" + key;
            IDictionary indexed = GameBridge.Member(controller, "BuildingsToId") as IDictionary;
            if (indexed != null)
                foreach (DictionaryEntry item in indexed)
                {
                    key = StructureKeyForContainer(item.Value, container);
                    if (key != null) return "s:" + key;
                }
            key = FindStructureContainer(GameBridge.Member(controller, "Buildings") as IEnumerable, container);
            return key == null ? null : "s:" + key;
        }
        private static string FindStructureContainer(IEnumerable structures, object container)
        {
            if (structures == null) return null;
            foreach (object structure in structures)
            {
                string key = StructureKeyForContainer(structure, container);
                if (key != null) return key;
            }
            return null;
        }
        private static string StructureKeyForContainer(object structure, object container)
        {
            return GameBridge.Alive(structure)
                && ReferenceEquals(GameBridge.Member(structure, "ResourcesContainer"), container)
                ? NetHeadquarters.Key(structure) : null;
        }
        internal static string ExecuteDiscard(string target, string person, string resource, float amount)
        {
            string seat = NetCoop.CurrentOwner;
            if (string.IsNullOrEmpty(seat)) return "没有有效的玩家身份";
            if (string.IsNullOrEmpty(resource) || resource.Length > 128
                || !Finite(amount) || amount <= 0f || amount > 10000f)
                return "丢弃数量无效";
            object controller = GameBridge.Resolve("Controllers.ResourceDiscardController");
            if (controller == null) return "丢弃界面尚未就绪";
            try
            {
                object selected = null, container = null;
                if (!string.IsNullOrEmpty(person))
                {
                    if (person.Length > 128) return "人物身份无效";
                    selected = NetUnits.Find(person);
                    if (selected == null || !string.Equals(NetCoop.OwnerOfGroup(
                        GameBridge.Member(selected, "Group")), seat, StringComparison.Ordinal))
                        return "只能丢弃自己小队的装备";
                }
                else
                {
                    container = ResolveContainer(seat, target);
                    if (container == null) return "要丢弃的物资不在你的库存中";
                }
                FieldInfo resourceField = GameBridge.DeclaredField(controller.GetType(), "_selectedResource");
                FieldInfo containerField = GameBridge.DeclaredField(controller.GetType(), "_selectedContainer");
                FieldInfo characterField = GameBridge.DeclaredField(controller.GetType(), "_selectedCharacter");
                if (resourceField == null || containerField == null || characterField == null)
                    return "丢弃界面绑定不完整";
                Type kind = resourceField.FieldType;
                if (!kind.IsEnum || !Enum.IsDefined(kind, resource)) return "物资类型无效";
                object parsed = Enum.Parse(kind, resource);
                object canvas = GameBridge.Member(controller, "_discardResourceCanvas");
                object oldContainer = containerField.GetValue(controller);
                object oldCharacter = characterField.GetValue(controller);
                object oldResource = resourceField.GetValue(controller);
                object oldShowing = GameBridge.Member(controller, "IsShowing");
                object oldCount = GameBridge.Member(canvas, "ResourceCount");
                try
                {
                    containerField.SetValue(controller, container);
                    characterField.SetValue(controller, selected);
                    resourceField.SetValue(controller, parsed);
                    SetMember(canvas, "ResourceCount", amount);
                    SetMember(controller, "IsShowing", false);
                    MethodInfo method = selected == null
                        ? GameBridge.Method(controller.GetType(), "HandleDiscardClicked", 0)
                        : GameBridge.Method(controller.GetType(), "DiscardResourceFromCharacter", 0);
                    if (method == null) return "原生丢弃入口不可用";
                    method.Invoke(controller, null);
                    return null;
                }
                finally
                {
                    containerField.SetValue(controller, oldContainer);
                    characterField.SetValue(controller, oldCharacter);
                    resourceField.SetValue(controller, oldResource);
                    SetMember(canvas, "ResourceCount", oldCount);
                    SetMember(controller, "IsShowing", oldShowing);
                }
            }
            catch (Exception e) { return "丢弃失败：" + e.GetBaseException().Message; }
        }
        private static object ResolveContainer(string seat, string target)
        {
            if (string.IsNullOrEmpty(target) || target.Length < 3 || target[1] != ':') return null;
            if (target[0] == 'g' || target[0] == 't')
            {
                string rest = target.Substring(2), carId = "";
                if (target[0] == 't')
                {
                    int divider = rest.IndexOf(':');
                    if (divider <= 0 || divider == rest.Length - 1) return null;
                    carId = rest.Substring(divider + 1);
                    rest = rest.Substring(0, divider);
                    if (carId.Length > 256) return null;
                }
                int handle;
                if (!int.TryParse(rest, out handle) || handle <= 0
                    || !NetCoop.OwnsSquad(seat, handle)) return null;
                object group = NetHost.GroupByHandle(handle) ?? NetGroups.ByHandle(handle);
                if (group == null) return null;
                if (target[0] == 'g') return GameBridge.Member(group, "ResourcesContainer");
                object selected = NetVehicleRepairs.FindForOrder(carId);
                object handler = GameBridge.Member(group, "VehicleHandler");
                object current = GameBridge.Member(handler, "Vehicle");
                object waiting = GameBridge.Member(handler, "VehicleWaiting");
                if (!GameBridge.Alive(selected)
                    || !(ReferenceEquals(selected, current) || ReferenceEquals(selected, waiting)))
                    return null;
                return GameBridge.Member(selected, "Trunk");
            }
            if (target[0] != 's') return null;
            string key = target.Substring(2);
            object structure = NetBasesPatches.FindBuilding(key);
            if (!GameBridge.Alive(structure)
                || !string.Equals(NetCoop.OwnerOfStructure(structure), seat, StringComparison.Ordinal))
                return null;
            return GameBridge.Member(structure, "ResourcesContainer");
        }
        private static void SetMember(object target, string name, object value)
        {
            if (target == null) return;
            FieldInfo field = GameBridge.DeclaredField(target.GetType(), name);
            if (field != null && !field.IsInitOnly && !field.IsLiteral) { field.SetValue(target, value); return; }
            PropertyInfo property = target.GetType().GetProperty(name,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (property != null && property.CanWrite) property.SetValue(target, value, null);
        }
        private static bool PickupPrefix() { return !_groundAuthority || NetPatches.WorldAuthority; }
        private static void PointerPostfix(object __instance)
        {
            if (Progress.Count == 0) return;
            object group = GameBridge.Member(__instance, "_group"); float value;
            if (group != null && Progress.TryGetValue(group, out value) && value < 1f
                && GameBridge.Alive(GameBridge.Member(group, "Pointer")))
                GameBridge.Method(__instance.GetType(), "EnablePointerScavengeMode", 1)?.Invoke(__instance, new object[] { value });
        }
        private static void LabelPrefix(object __instance, ref float __0)
        {
            if (Progress.Count == 0) return;
            object group = GameBridge.Member(__instance, "Squad"); float value;
            if (group != null && Progress.TryGetValue(group, out value)) __0 = value;
        }
        private static void StatusPostfix<T>(object __instance, ref T __result)
        {
            if (Progress.Count == 0) return;
            object group = GameBridge.Member(__instance, "_group"); float value;
            if (group != null && Progress.TryGetValue(group, out value) && value < 1f)
                __result = (T)Enum.Parse(typeof(T), "Scavenging");
        }
        private static void HeaderPostfix(object __instance)
        {
            if (Progress.Count == 0) return;
            object group = GameBridge.Member(__instance, "Squad"); float value;
            if (group != null && Progress.TryGetValue(group, out value) && value < 1f)
                GameBridge.Method(__instance.GetType(), "UpdateScavengeProgress", 1)?.Invoke(__instance, new object[] { value });
        }

        internal static void Tick(float now)
        {
            if (now < _nextSample) return;
            _nextSample = now + .25f;
            if (NetRoom.Count == 0) { Last.Clear(); LastBuildings.Clear(); return; }
            if (Last.Count > NetRoom.Count)
                foreach (string owner in new List<string>(Last.Keys))
                    if (NetRoom.SessionOf(owner) == null) Last.Remove(owner);
            foreach (string owner in new List<string>(LastBuildings.Keys))
                if (NetRoom.SessionOf(owner) == null) LastBuildings.Remove(owner);
            object controller = NetVision.Active ? GameBridge.Resolve("Gameplay.GameResources.ResourcesController") : null;
            foreach (var peer in NetRoom.Snapshot)
            {
                if (!peer.Session.Active || !peer.Session.WorldSynchronized) continue;
                try
                {
                    NetMessage packet = Capture(peer.Owner, controller);
                    Sent last;
                    if (Last.TryGetValue(peer.Owner, out last) && ReferenceEquals(last.Session.Target, peer.Session)
                        && now < last.RefreshAt && Same(packet.Payload, last.Data)) continue;
                    peer.Session.SendTo(packet);
                    // An unchanged refresh repairs a late native group/vehicle bind after join.
                    Last[peer.Owner] = new Sent { Session = new WeakReference(peer.Session), Data = packet.Payload, RefreshAt = now + 2f };
                }
                catch (Exception e) { ModPackLog.Warn("loot capture: " + e.GetBaseException().Message); }
            }
        }
        private static bool Same(byte[] a, byte[] b)
        {
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }
        private static object Vehicle(object group)
        { return GameBridge.Member(GameBridge.Member(group, "VehicleHandler"), "Vehicle"); }
        private static string ResourceId(object resource)
        {
            if (resource == null) return "";
            object id = GameBridge.Member(resource, "ResourceType") ?? GameBridge.Member(resource, "ResourceID");
            return id == null ? "" : id.ToString();
        }
        private static List<Equipped> CaptureEquipment(object group)
        {
            var result = new List<Equipped>();
            IEnumerable people = GameBridge.Member(group, "Characters") as IEnumerable;
            if (people == null) return result;
            foreach (object person in people)
            {
                string id = GameBridge.Member(person, "Id") as string;
                object items = GameBridge.Member(person, "ItemsContainer");
                if (string.IsNullOrEmpty(id) || items == null) continue;
                object weapons = GameBridge.Member(items, "WeaponHandler");
                object gear = GameBridge.Member(items, "GearHandler");
                object ammunition = GameBridge.Member(items, "AmmunitionHandler");
                object crate = GameBridge.Member(ammunition, "Ammunition");
                result.Add(new Equipped
                {
                    Id = id,
                    Weapon = ResourceId(GameBridge.Member(weapons, "Weapon")),
                    Gear = ResourceId(GameBridge.Member(gear, "Gear")),
                    GearQuantity = Convert.ToSingle(GameBridge.Member(gear, "CurrentGearQuantity") ?? 0f),
                    Ammo = ResourceId(crate),
                    AmmoQuantity = Convert.ToSingle(GameBridge.Member(crate, "Quantity") ?? 0f),
                    AmmoMaximum = Convert.ToSingle(GameBridge.Member(crate, "MaxQuantity") ?? 0f)
                });
                if (result.Count > MaxMembers) throw new InvalidOperationException("too many squad members");
            }
            return result;
        }
        private static void WriteStore(NetWriter w, object target, string name)
        { Stores.WriteContainer(w, Stores.CaptureContainer(GameBridge.Member(target, name))); }
        internal static NetMessage Capture(string owner, object controller)
        {
            var w = new NetWriter().Text(owner);
            var handles = NetCoop.SquadsOf(owner);
            handles.RemoveAll(h => !GameBridge.Alive(NetHost.GroupByHandle(h)));
            if (handles.Count > MaxSquads) throw new InvalidOperationException("too many squad inventories");
            Dictionary<int, string> lastBuildings;
            if (!LastBuildings.TryGetValue(owner, out lastBuildings) || lastBuildings == null)
                LastBuildings[owner] = lastBuildings = new Dictionary<int, string>();
            if (lastBuildings.Count > 0)
            {
                var live = new HashSet<int>(handles);
                foreach (int handle in new List<int>(lastBuildings.Keys))
                    if (!live.Contains(handle)) lastBuildings.Remove(handle);
            }
            w.U16((ushort)handles.Count);
            foreach (int handle in handles)
            {
                object group = NetHost.GroupByHandle(handle), car = Vehicle(group);
                w.I32(handle);
                WriteStore(w, group, "ResourcesContainer");
                string carId = GameBridge.Member(car, "Id") as string;
                w.Text(carId ?? "");
                if (!string.IsNullOrEmpty(carId)) WriteStore(w, car, "Trunk");
                object lot = GameBridge.Member(group, "Enterable");
                object work = GameBridge.Member(lot, "ScavengeWork");
                // Never serialize undiscovered crates or an occupied foreign stockroom.
                string key = work != null && Equals(GameBridge.Member(lot, "IsClaimedByPlayer"), false)
                    ? NetHeadquarters.Key(lot) : null;
                w.Text(key ?? "");
                string previous;
                if (lastBuildings.TryGetValue(handle, out previous)
                    && !string.Equals(previous, key, StringComparison.Ordinal))
                {
                    object old = NetBasesPatches.FindBuilding(previous);
                    w.Text(previous).Bool(GameBridge.Alive(old));
                    if (GameBridge.Alive(old))
                    {
                        WriteStore(w, old, "ResourcesContainer");
                        object oldWork = GameBridge.Member(old, "ScavengeWork");
                        w.Bool(oldWork != null)
                            .F32(oldWork == null ? 0f : Convert.ToSingle(GameBridge.Member(oldWork, "TimeToScavenge") ?? 0f))
                            .F32(oldWork == null ? 0f : Convert.ToSingle(GameBridge.Member(oldWork, "TimeLeftToScavenge") ?? 0f));
                    }
                }
                else w.Text("").Bool(false);
                if (string.IsNullOrEmpty(key)) lastBuildings.Remove(handle);
                else lastBuildings[handle] = key;
                if (!string.IsNullOrEmpty(key))
                {
                    w.Bool(Equals(GameBridge.Member(group, "IsScavenging"), true))
                        .F32(Convert.ToSingle(GameBridge.Member(work, "TimeToScavenge")))
                        .F32(Convert.ToSingle(GameBridge.Member(work, "TimeLeftToScavenge")));
                    WriteStore(w, lot, "ResourcesContainer");
                }
                List<Equipped> equipment = CaptureEquipment(group);
                w.U16((ushort)equipment.Count);
                foreach (Equipped member in equipment)
                    w.Text(member.Id).Text(member.Weapon).Text(member.Gear).F32(member.GearQuantity)
                        .Text(member.Ammo).F32(member.AmmoQuantity).F32(member.AmmoMaximum);
            }
            IDictionary resources = GameBridge.Member(controller, "Resources") as IDictionary;
            if (resources != null)
            {
                var visible = new List<Drop>();
                foreach (Drop drop in resources.Values)
                {
                    if (drop == null || drop.IsDestroying || !drop.CanBeCollectedBySquad || drop.ResourceCrate == null
                        || !(drop.ResourceCrate.Quantity > 0)) continue;
                    Vector3 p = drop.transform.position;
                    if (NetVision.CanSee(owner, p.x, p.z)) visible.Add(drop);
                    if (visible.Count > MaxDrops) break;
                }
                // Never reconcile a truncated set as if the remaining items had
                // disappeared. Squad searches and bags still have to get through.
                if (visible.Count > MaxDrops) w.Bool(false);
                else
                {
                    w.Bool(true).U16((ushort)visible.Count);
                    foreach (Drop drop in visible)
                    {
                        Vector3 p = drop.transform.position; var crate = drop.ResourceCrate;
                        w.Text(crate.ResourceID.ToString()).F32(crate.Quantity).F32(crate.MaxQuantity).F32(p.x).F32(p.y).F32(p.z);
                    }
                }
            }
            else w.Bool(false);
            byte[] data = w.Build();
            if (data.Length >= NetLink.MaxFrameBytes) throw new InvalidOperationException("loot snapshot too large");
            return new NetMessage(NetMsg.LootState, data, owner);
        }

        private static bool Finite(float value) { return !float.IsInfinity(value) && !float.IsNaN(value); }
        internal static void Receive(NetMessage packet, string seat, object controller)
        {
            if (packet.Type != NetMsg.LootState || string.IsNullOrEmpty(seat)) return;
            var r = new NetReader(packet.Payload);
            if (r.Text() != seat) return;
            int count = r.U16();
            if (count > MaxSquads) throw new InvalidOperationException("invalid inventory count");
            var squads = new List<Squad>(count); var seen = new HashSet<int>();
            for (int i = 0; i < count; i++)
            {
                var s = new Squad { Handle = r.I32(), Bag = Stores.ReadContainer(r), Car = r.Text() };
                if (s.Handle <= 0 || !seen.Add(s.Handle) || s.Car.Length > 256) throw new InvalidOperationException("invalid loot squad");
                if (s.Car.Length != 0) s.Trunk = Stores.ReadContainer(r);
                s.Building = r.Text();
                s.PreviousBuilding = r.Text();
                bool hasPrevious = r.Bool();
                if (s.PreviousBuilding.Length > 256 || s.PreviousBuilding.Length == 0 && hasPrevious)
                    throw new InvalidOperationException("invalid previous loot building");
                if (hasPrevious)
                    s.PreviousFound = Stores.ReadContainer(r);
            if (hasPrevious)
            {
                s.HasPreviousWork = r.Bool();
                s.PreviousTotal = r.F32();
                s.PreviousLeft = r.F32();
                if (!Finite(s.PreviousTotal) || !Finite(s.PreviousLeft)
                    || s.PreviousTotal < 0f || s.PreviousLeft < 0f || s.PreviousLeft > s.PreviousTotal)
                    throw new InvalidOperationException("invalid previous search progress");
            }
                if (s.Building.Length != 0)
                {
                    s.Searching = r.Bool(); s.Total = r.F32(); s.Left = r.F32(); s.Found = Stores.ReadContainer(r);
                    if (s.Building.Length > 256 || !Finite(s.Total) || !Finite(s.Left)
                        || s.Total < 0 || s.Left < 0 || s.Left > s.Total) throw new InvalidOperationException("invalid search progress");
                }
                int equipped = r.U16();
                if (equipped > MaxMembers) throw new InvalidOperationException("invalid squad equipment count");
                s.Equipment = new List<Equipped>(equipped);
                var memberIds = new HashSet<string>(StringComparer.Ordinal);
                for (int m = 0; m < equipped; m++)
                {
                    var member = new Equipped { Id = r.Text(), Weapon = r.Text(), Gear = r.Text(), GearQuantity = r.F32(),
                        Ammo = r.Text(), AmmoQuantity = r.F32(), AmmoMaximum = r.F32() };
                    if (member.Id.Length == 0 || member.Id.Length > 128
                        || member.Weapon.Length > 128 || member.Gear.Length > 128 || member.Ammo.Length > 128
                        || !memberIds.Add(member.Id) || !Finite(member.GearQuantity) || member.GearQuantity < 0
                        || !Finite(member.AmmoQuantity) || !Finite(member.AmmoMaximum)
                        || member.AmmoQuantity < 0 || member.AmmoMaximum < 0 || member.AmmoQuantity > member.AmmoMaximum + .001f)
                        throw new InvalidOperationException("invalid squad equipment");
                    s.Equipment.Add(member);
                }
                squads.Add(s);
            }
            List<Item> ground = null;
            if (r.Bool())
            {
                int n = r.U16();
                if (n > MaxDrops) throw new InvalidOperationException("invalid ground resource count");
                ground = new List<Item>(n);
                for (int i = 0; i < n; i++)
                {
                    var item = new Item { Kind = r.Text(), Amount = r.F32(), Maximum = r.F32(),
                        Position = new Vector3(r.F32(), r.F32(), r.F32()) };
                    if (item.Kind.Length == 0 || item.Kind.Length > 128 || !Finite(item.Amount) || !Finite(item.Maximum)
                        || item.Amount <= 0 || item.Amount > item.Maximum || item.Maximum > 1f
                        || !Finite(item.Position.x) || !Finite(item.Position.y) || !Finite(item.Position.z))
                        throw new InvalidOperationException("invalid ground resource");
                    ground.Add(item);
                }
            }
            if (r.HasMore()) throw new InvalidOperationException("trailing loot data");
            Progress.Clear();
            foreach (Squad s in squads)
            {
                object group = NetGroups.ByHandle(s.Handle);
                if (group == null || !NetCoop.OwnsSquad(seat, s.Handle)) continue;
                ApplyStore(group, "ResourcesContainer", s.Bag);
                object car = Vehicle(group);
                if (s.Trunk != null && Equals(GameBridge.Member(car, "Id"), s.Car)) ApplyStore(car, "Trunk", s.Trunk);
                ApplyEquipment(group, s.Equipment);
                if (s.PreviousBuilding.Length != 0 && s.PreviousFound != null)
                {
                    object previous = NetBasesPatches.FindBuilding(s.PreviousBuilding);
                    if (GameBridge.Alive(previous)
                        && Equals(GameBridge.Member(previous, "IsClaimedByPlayer"), false))
                {
                    ApplyStore(previous, "ResourcesContainer", s.PreviousFound);
                    if (s.HasPreviousWork)
                    {
                        object previousWork = GameBridge.Member(previous, "ScavengeWork")
                            ?? Stores.CreateScavengeWork(previous);
                        if (previousWork != null)
                        {
                            var previousUndiscovered = GameBridge.Member(previousWork, "ResourcesToFind") as IList;
                            previousUndiscovered?.Clear();
                            GameBridge.DeclaredField(previousWork.GetType(), "_timeToScavenge")
                                .SetValue(previousWork, s.PreviousTotal > 0f ? s.PreviousTotal : 1f);
                            GameBridge.DeclaredField(previousWork.GetType(), "_timeLeftToScavenge")
                                .SetValue(previousWork, s.PreviousLeft);
                            float previousFraction = s.PreviousTotal > 0f
                                ? 1f - s.PreviousLeft / s.PreviousTotal : 1f;
                            (GameBridge.Member(previousWork, "OnProgressChange") as Action<float>)
                                ?.Invoke(previousFraction);
                        }
                    }
                }
                }
                if (s.Building.Length == 0) continue;
                float fraction = s.Total > 0f ? 1f - s.Left / s.Total : 1f;
                if (s.Searching) Progress[group] = fraction;
                object lot = NetBasesPatches.FindBuilding(s.Building);
                if (!GameBridge.Alive(lot) || !Equals(GameBridge.Member(lot, "IsClaimedByPlayer"), false)) continue;
                ApplyStore(lot, "ResourcesContainer", s.Found);
                object work = GameBridge.Member(lot, "ScavengeWork") ?? Stores.CreateScavengeWork(lot);
                if (work == null) continue;
                // UpdateProgress() rolls RNG, generates resources and can fire gameplay
                // objectives. Publish only the presentation event on the guest.
                var undiscovered = GameBridge.Member(work, "ResourcesToFind") as IList;
                if (undiscovered != null && undiscovered.Count == 0 &&
                    Equals(GameBridge.Member(work, "TimeToScavenge"), s.Total) &&
                    Equals(GameBridge.Member(work, "TimeLeftToScavenge"), s.Left)) continue;
                undiscovered?.Clear();
                GameBridge.DeclaredField(work.GetType(), "_timeToScavenge").SetValue(work, s.Total > 0f ? s.Total : 1f);
                GameBridge.DeclaredField(work.GetType(), "_timeLeftToScavenge").SetValue(work, s.Left);
                (GameBridge.Member(work, "OnProgressChange") as Action<float>)?.Invoke(fraction);
            }
            if (ground != null && controller != null) ApplyGround(controller, ground);
            else _groundAuthority = false;
        }
        private static void ApplyEquipment(object group, List<Equipped> equipment)
        {
            if (equipment == null || equipment.Count == 0) return;
            IEnumerable people = GameBridge.Member(group, "Characters") as IEnumerable;
            if (people == null) return;
            var byId = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (object person in people)
            {
                string id = GameBridge.Member(person, "Id") as string;
                if (!string.IsNullOrEmpty(id)) byId[id] = person;
            }
            bool changed = false;
            foreach (Equipped member in equipment)
            {
                object person;
                if (!byId.TryGetValue(member.Id, out person)) continue;
                try { changed |= ApplyMemberEquipment(person, member); }
                catch (Exception e) { ModPackLog.Warn("loot equipment: " + e.GetBaseException().Message); }
            }
            if (!changed) return;
            object groupWeapons = GameBridge.Member(group, "WeaponsHandler");
            GameBridge.Method(groupWeapons == null ? null : groupWeapons.GetType(), "UpdateGroupWeapon", 0)
                ?.Invoke(groupWeapons, null);
        }
        private static bool ApplyMemberEquipment(object person, Equipped member)
        {
            object items = GameBridge.Member(person, "ItemsContainer");
            object weapons = GameBridge.Member(items, "WeaponHandler");
            object gear = GameBridge.Member(items, "GearHandler");
            object ammunition = GameBridge.Member(items, "AmmunitionHandler");
            if (weapons == null || gear == null || ammunition == null) return false;
            bool changed = false;
            object crate = GameBridge.Member(ammunition, "Ammunition");
            string weapon = ResourceId(GameBridge.Member(weapons, "Weapon"));
            if (member.Weapon.Length != 0 && !string.Equals(weapon, member.Weapon, StringComparison.Ordinal))
            {
                // Clear the old magazine first so the native weapon-change callback cannot
                // drop a guest-only copy of ammunition into the shared world.
                SetQuantity(crate, 0f);
                MethodInfo assign = EnumMethod(weapons.GetType(), "TryAssignWeapon", 2);
                if (assign == null) throw new MissingMethodException("WeaponHandler.TryAssignWeapon");
                Type kind = assign.GetParameters()[0].ParameterType;
                object result = assign.Invoke(weapons, new[] { Enum.Parse(kind, member.Weapon), (object)false });
                if (result is bool && !(bool)result) throw new InvalidOperationException("weapon rejected");
                changed = true;
            }
            crate = GameBridge.Member(ammunition, "Ammunition");
            string ammunitionId = ResourceId(crate);
            if (member.Ammo.Length != 0 && !string.Equals(ammunitionId, member.Ammo, StringComparison.Ordinal))
            {
                SetQuantity(crate, 0f);
                MethodInfo set = GameBridge.Method(ammunition.GetType(), "SetCurrentWeapon", 1);
                if (set == null) throw new MissingMethodException("AmmunitionHandler.SetCurrentWeapon");
                set.Invoke(ammunition, new[] { GameBridge.Member(weapons, "Weapon") });
                crate = GameBridge.Member(ammunition, "Ammunition");
                changed = true;
            }
            if (crate != null && member.Ammo.Length != 0)
            {
                float currentQuantity = Convert.ToSingle(GameBridge.Member(crate, "Quantity") ?? 0f);
                float currentMaximum = Convert.ToSingle(GameBridge.Member(crate, "MaxQuantity") ?? 0f);
                if (Math.Abs(currentQuantity - member.AmmoQuantity) > .0001f
                    || Math.Abs(currentMaximum - member.AmmoMaximum) > .0001f)
                {
                    MethodInfo max = GameBridge.Method(crate.GetType(), "SetMaxQuantity", 1);
                    MethodInfo quantity = GameBridge.Method(crate.GetType(), "SetQuantity", 1);
                    if (max == null || quantity == null) throw new MissingMethodException("ResourceCrate ammunition state");
                    max.Invoke(crate, new object[] { member.AmmoMaximum });
                    quantity.Invoke(crate, new object[] { member.AmmoQuantity });
                    changed = true;
                }
            }
            string gearId = ResourceId(GameBridge.Member(gear, "Gear"));
            float gearQuantity = Convert.ToSingle(GameBridge.Member(gear, "CurrentGearQuantity") ?? 0f);
            if (member.Gear.Length != 0
                && (!string.Equals(gearId, member.Gear, StringComparison.Ordinal)
                    || Math.Abs(gearQuantity - member.GearQuantity) > .0001f))
            {
                MethodInfo assign = EnumMethod(gear.GetType(), "AssignGear", 3);
                if (assign == null) throw new MissingMethodException("GearHandler.AssignGear");
                Type kind = assign.GetParameters()[0].ParameterType;
                assign.Invoke(gear, new[] { Enum.Parse(kind, member.Gear), (object)member.GearQuantity, (object)false });
                changed = true;
            }
            return changed;
        }
        private static MethodInfo EnumMethod(Type type, string name, int parameters)
        {
            if (type == null) return null;
            foreach (MethodInfo method in type.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                if (method.Name == name && method.GetParameters().Length == parameters
                    && method.GetParameters()[0].ParameterType.IsEnum) return method;
            return null;
        }
        private static void SetQuantity(object crate, float quantity)
        {
            if (crate == null) return;
            GameBridge.Method(crate.GetType(), "SetQuantity", 1)?.Invoke(crate, new object[] { quantity });
        }
        private static void ApplyStore(object owner, string name, Stores.Container state)
        {
            object store = GameBridge.Member(owner, name);
            if (store == null || state == null) return;
            var current = Stores.CaptureContainer(store);
            if (current.Capacity == state.Capacity && SameEntries(current.Resources, state.Resources)
                && SameEntries(current.Locked, state.Locked)) return;
            Stores.ApplyContainer(store, state);
            GameBridge.Method(store.GetType(), "InvokeResourcesUpdated", 0)?.Invoke(store, null);
        }
        private static bool SameEntries<T>(Dictionary<string, T> a, Dictionary<string, T> b) where T : struct
        {
            if (a.Count != b.Count) return false;
            foreach (var pair in a)
                if (!b.TryGetValue(pair.Key, out T value) || !EqualityComparer<T>.Default.Equals(pair.Value, value)) return false;
            return true;
        }
        private static void ApplyGround(object controller, List<Item> ground)
        {
            IDictionary resources = GameBridge.Member(controller, "Resources") as IDictionary;
            if (resources == null) return;
            // The native ID provider is local. Reconcile a multiset, including duplicate
            // crates on one tile, without renaming Unity objects or touching carried items.
            var local = new Dictionary<Vector3, List<Drop>>();
            foreach (Drop drop in resources.Values)
            {
                if (drop == null || drop.IsDestroying || !drop.CanBeCollectedBySquad || drop.ResourceCrate == null) continue;
                Vector3 p = drop.transform.position; List<Drop> at;
                if (!local.TryGetValue(p, out at)) local[p] = at = new List<Drop>();
                at.Add(drop);
            }
            MethodInfo create = GameBridge.Method(controller.GetType(), "Create", 5);
            foreach (Item item in ground)
            {
                List<Drop> at;
                if (local.TryGetValue(item.Position, out at))
                {
                    int index = at.FindIndex(d => d.ResourceCrate.ResourceID.ToString() == item.Kind
                        && d.ResourceCrate.Quantity == item.Amount && d.ResourceCrate.MaxQuantity == item.Maximum);
                    if (index >= 0) { at.RemoveAt(index); continue; }
                }
                Type crateType = create.GetParameters()[0].ParameterType;
                Type kind = crateType.GetField("ResourceID").FieldType;
                if (!Enum.IsDefined(kind, item.Kind)) throw new InvalidOperationException("unknown ground resource");
                object crate = Activator.CreateInstance(crateType, Enum.Parse(kind, item.Kind), item.Amount, item.Maximum);
                var spawned = (Drop)create.Invoke(controller, new object[] { crate, item.Position, false, 1f, 0f });
                if (spawned != null) spawned.transform.position = item.Position;
            }
            foreach (var at in local.Values) foreach (Drop drop in at) drop.Destroy(Drop.DestroyReason.Expired);
            _groundAuthority = true;
        }
    }
}
