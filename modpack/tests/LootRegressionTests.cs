using System;
using System.Collections.Generic;

using IFZ.ModPack;
using UnityEngine;
using Kind = FullAuditConstructionRegressionTests.Resource;
using Crate = FullAuditConstructionRegressionTests.Crate;
using Drop = Gameplay.GameResources.Resource;

internal interface ILootRegressionStore
{
    void RemoveForDiscard(Kind kind, float amount);
}

namespace Controllers
{
    internal sealed class DiscardResourceCanvas
    {
        public float ResourceCount;
        public bool IsShowing;
        public int Clears;
        public void Clear() { IsShowing = false; Clears++; }
    }

    internal sealed class ResourceDiscardController
    {
        private ILootRegressionStore _selectedContainer;
        private object _selectedCharacter;
        private Kind _selectedResource;
        private DiscardResourceCanvas _discardResourceCanvas;
        public int Discards;
        public ResourceDiscardController(ILootRegressionStore container, Kind resource, float count)
        {
            _selectedContainer = container; _selectedResource = resource;
            _discardResourceCanvas = new DiscardResourceCanvas { ResourceCount = count, IsShowing = true };
        }
        private void HandleDiscardClicked()
        {
            Discards++;
            _selectedContainer.RemoveForDiscard(_selectedResource, _discardResourceCanvas.ResourceCount);
            Clear();
        }
        public void Clear()
        {
            if (!_discardResourceCanvas.IsShowing) return;
            _discardResourceCanvas.Clear();
        }
    }
}

namespace Gameplay.GameResources
{
    internal sealed class Resource : MonoBehaviour
    {
        public string ID;
        public Crate ResourceCrate;
        public bool IsDestroying, CanBeCollectedBySquad = true;
        public enum DestroyReason { Expired, PickedBySquad }
        public void Destroy(DestroyReason why) { IsDestroying = true; }
    }
}

internal static class LootRegressionTests
{
    private sealed class Store : ILootRegressionStore
    {
        public int _capacity = 6, _usedCapacity;
        public int Capacity => _capacity;
        public readonly Dictionary<Kind, float> _resources = new Dictionary<Kind, float>();
        public readonly Dictionary<Kind, int> lockedResources = new Dictionary<Kind, int>();
        public IReadOnlyDictionary<Kind, float> Resources => _resources;
        public IReadOnlyDictionary<Kind, int> LockedResources => lockedResources;
        public event Action OnResourcesUpdated;
        public void InvokeResourcesUpdated() { OnResourcesUpdated?.Invoke(); }
        public void RemoveForDiscard(Kind kind, float amount)
        {
            float current;
            if (!_resources.TryGetValue(kind, out current)) return;
            float left = Math.Max(0f, current - amount);
            if (left <= 0f) _resources.Remove(kind); else _resources[kind] = left;
            _usedCapacity = Math.Max(0, _usedCapacity - (int)Math.Ceiling(amount));
        }
    }
    private sealed class Search
    {
        public float _timeToScavenge = 60f, _timeLeftToScavenge = 60f;
        public float TimeToScavenge => _timeToScavenge;
        public float TimeLeftToScavenge => _timeLeftToScavenge;
        public List<Crate> ResourcesToFind = new List<Crate>();
        public event Action<float> OnProgressChange;
        public void UpdateProgress() { throw new Exception("guest tried to roll loot"); }
        public void NativeProgress(float value) { OnProgressChange?.Invoke(value); }
    }
    private sealed class Lot
    {
        public string Id = "923";
        public string GetId() => Id;
        public Search ScavengeWork;
        public Store ResourcesContainer = new Store();
        public bool IsClaimedByPlayer => false;
        public bool TryInitializeScavengeWork(List<Crate> resources)
        { ScavengeWork = new Search { ResourcesToFind = resources }; return true; }
    }
    private sealed class Car
    {
        public string Id = "car-1";
        public Store Trunk = new Store();
    }
    private sealed class Vehicles { public Car Vehicle = new Car(); }
    private enum EquipKind
    {
        res_none, eq_basic_melee_weapon, eq_rifle, eq_wear_default, eq_wear_riot_gear, res_ammo
    }
    private sealed class EquippedWeapon { public EquipKind ResourceType; }
    private sealed class EquippedGear { public EquipKind ResourceType; }
    private sealed class EquipmentCrate
    {
        public EquipKind ResourceID;
        public float Quantity, MaxQuantity;
        public EquipmentCrate(EquipKind kind, float quantity = 0f, float max = 0f)
        { ResourceID = kind; Quantity = quantity; MaxQuantity = max; }
        public void SetMaxQuantity(float max) { MaxQuantity = max; Quantity = Math.Min(Quantity, max); }
        public void SetQuantity(float quantity) { Quantity = Math.Max(0f, Math.Min(quantity, MaxQuantity)); }
    }
    private sealed class EquippedWeaponHandler
    {
        public EquippedWeapon Weapon = new EquippedWeapon { ResourceType = EquipKind.eq_basic_melee_weapon };
        public int Assigned;
        public bool TryAssignWeapon(EquipKind kind, bool dropPrevious)
        {
            Weapon = new EquippedWeapon { ResourceType = kind };
            Assigned++;
            return true;
        }
    }
    private sealed class EquippedGearHandler
    {
        public EquippedGear Gear = new EquippedGear { ResourceType = EquipKind.eq_wear_default };
        public float CurrentGearHp = 100f, MaxGearHp = 100f;
        public float CurrentGearQuantity => CurrentGearHp / MaxGearHp;
        public int Assigned;
        public void AssignGear(EquipKind kind, float quantity, bool dropPrevious)
        {
            Gear = new EquippedGear { ResourceType = kind };
            CurrentGearHp = quantity * MaxGearHp;
            Assigned++;
        }
    }
    private sealed class EquippedAmmunitionHandler
    {
        public EquipmentCrate Ammunition = new EquipmentCrate(EquipKind.res_none);
        public void SetCurrentWeapon(EquippedWeapon weapon)
        {
            EquipKind kind = weapon.ResourceType == EquipKind.eq_rifle ? EquipKind.res_ammo : EquipKind.res_none;
            if (Ammunition.ResourceID != kind) Ammunition = new EquipmentCrate(kind);
        }
    }
    private sealed class EquippedItems
    {
        public EquippedWeaponHandler WeaponHandler = new EquippedWeaponHandler();
        public EquippedGearHandler GearHandler = new EquippedGearHandler();
        public EquippedAmmunitionHandler AmmunitionHandler = new EquippedAmmunitionHandler();
    }
    private sealed class SquadMember
    {
        public string Id;
        public EquippedItems ItemsContainer = new EquippedItems();
        public SquadMember(string id) { Id = id; }
    }
    private sealed class Squad
    {
        public string Id = "squad-search";
        public Store ResourcesContainer = new Store();
        public Vehicles VehicleHandler = new Vehicles();
        public readonly List<SquadMember> Characters = new List<SquadMember>();
        public Lot Enterable;
        public bool IsScavenging = true;
        public object Pointer = new object();
    }
    private sealed class PointerDisplay
    {
        public Squad _group;
        public float Progress = -1;
        private void EnablePointerScavengeMode(float progress) { Progress = progress; }
    }
    private sealed class Ground
    {
        public readonly Dictionary<string, Drop> Resources = new Dictionary<string, Drop>();
        public Drop Create(Crate crate, Vector3 position, bool offset, float distance, float expiration)
        {
            var drop = new Drop { ID = (Resources.Count + 1).ToString(), ResourceCrate = crate };
            drop.transform.position = position; Resources.Add(drop.ID, drop); return drop;
        }
    }
    private sealed class Detector : MonoBehaviour
    {
        public int Free, Collected;
        public void OnTriggerEnter(Collider other)
        {
            var item = other.gameObject.GetComponent<Drop>();
            if (Free > 0 && item.CanBeCollectedBySquad && !item.IsDestroying)
            { Collected++; Free--; item.Destroy(Drop.DestroyReason.PickedBySquad); }
        }
    }
    internal static void Run(Action<string, bool, string> check)
    {
        var host = new Squad { Enterable = new Lot { ScavengeWork = new Search { _timeLeftToScavenge = 45f } } };
        host.Enterable.ScavengeWork.ResourcesToFind.Add(new Crate(Kind.res_metal, 1, 1));
        host.Enterable.ResourcesContainer._resources[Kind.res_wood] = 2.5f;
        var guest = new Squad();
        var hostMember = new SquadMember("member-auto");
        hostMember.ItemsContainer.WeaponHandler.Weapon.ResourceType = EquipKind.eq_rifle;
        hostMember.ItemsContainer.GearHandler.AssignGear(EquipKind.eq_wear_riot_gear, .75f, false);
        hostMember.ItemsContainer.AmmunitionHandler.Ammunition =
            new EquipmentCrate(EquipKind.res_ammo, .5f, 1f);
        host.Characters.Add(hostMember);
        var guestMember = new SquadMember("member-auto");
        guest.Characters.Add(guestMember);
        var local = new Lot { ScavengeWork = new Search() };
        var ground = new Ground(); var replica = new Ground();
        var source = ground.Create(new Crate(Kind.res_wood, 1, 1), new Vector3(12, 0, 13), false, 1, 0);
        var reserved = ground.Create(new Crate(Kind.res_metal, 1, 1), new Vector3(18, 0, 14), false, 1, 0);
        reserved.CanBeCollectedBySquad = false;
        int handle = NetHost.HandleOf(host);
        var scenes = typeof(Zenject.SceneContext);
        UnityEngine.Object[] saved; bool had = UnityEngine.Resources.All.TryGetValue(scenes, out saved);
        float progress = -1; int changes = 0;
        try
        {
            var scene = new Zenject.SceneContext();
            scene.Container.Values[typeof(Controllers.BuildingsController)] =
                new Controllers.BuildingsController { Buildings = new[] { local } };
            UnityEngine.Resources.All[scenes] = new UnityEngine.Object[] { scene }; GameBridge.ClearResolveCache();
            NetCoop.BindSquad(handle, "p2"); NetGroups.IndexHandle(handle, host.Id, guest);
            local.ScavengeWork.OnProgressChange += p => progress = p;
            guest.ResourcesContainer.OnResourcesUpdated += () => changes++;
            var packet = NetLoot.Capture("p2", ground);
            NetLoot.Receive(packet, "p2", replica);
            check("Loot: owner sees progress and only discovered goods in an unclaimed lot without a local enter order",
                progress == .25f && local.ScavengeWork.ResourcesToFind.Count == 0
                && local.ResourcesContainer._resources[Kind.res_wood] == 2.5f && local.ResourcesContainer._usedCapacity == 3
                && NetCoop.OwnerOfStructure(local) == null, "progress=" + progress);
            var display = new PointerDisplay { _group = guest };
            var show = typeof(NetLoot).GetMethod("PointerPostfix", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            show?.Invoke(null, new object[] { display });
            check("Loot: the native squad pointer shows the host search even without guest path prediction",
                display.Progress == .25f, "pointer=" + display.Progress);
            check("Loot: visible ground items present before joining appear, reserved items do not",
                replica.Resources.Count == 1 && replica.Resources["1"].transform.position.x == 12, "items=" + replica.Resources.Count);
            var guestItems = guestMember.ItemsContainer;
            check("Loot: host auto-equip changes replicate the member weapon, armor and ammunition",
                guestItems.WeaponHandler.Weapon.ResourceType == EquipKind.eq_rifle
                && guestItems.GearHandler.Gear.ResourceType == EquipKind.eq_wear_riot_gear
                && Math.Abs(guestItems.GearHandler.CurrentGearQuantity - .75f) < .001f
                && guestItems.AmmunitionHandler.Ammunition.ResourceID == EquipKind.res_ammo
                && Math.Abs(guestItems.AmmunitionHandler.Ammunition.Quantity - .5f) < .001f
                && Math.Abs(guestItems.AmmunitionHandler.Ammunition.MaxQuantity - 1f) < .001f,
                "weapon=" + guestItems.WeaponHandler.Weapon.ResourceType
                + " gear=" + guestItems.GearHandler.Gear.ResourceType
                + " ammo=" + guestItems.AmmunitionHandler.Ammunition.Quantity);
            host.ResourcesContainer._resources[Kind.res_wood] = 4f;
            host.ResourcesContainer._usedCapacity = 4;
            guest.ResourcesContainer._resources[Kind.res_wood] = 4f;
            guest.ResourcesContainer._usedCapacity = 4;
            var discard = new Controllers.ResourceDiscardController(
                guest.ResourcesContainer, Kind.res_wood, 2f);
            var flags = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic
                | System.Reflection.BindingFlags.Public;
            var sendDiscard = typeof(NetLoot).GetField("SendDiscard", flags);
            var guestReady = typeof(NetPatches).GetField("_guestReadySent", flags);
            var currentSeat = typeof(NetPatches).GetField("_mySeat", flags);
            bool savedGuestReady = (bool)guestReady.GetValue(null);
            string savedSeat = (string)currentSeat.GetValue(null);
            guestReady.SetValue(null, true);
            currentSeat.SetValue(null, "p2");
            string sentTarget = null, sentPerson = null, sentResource = null;
            float sentAmount = 0f;
            if (sendDiscard != null)
                sendDiscard.SetValue(null, new Func<string, string, string, float, bool>(delegate(
                    string target, string person, string resource, float amount)
                {
                    sentTarget = target; sentPerson = person; sentResource = resource; sentAmount = amount;
                    host.ResourcesContainer.RemoveForDiscard(Kind.res_wood, amount);
                    return true;
                }));
            var discardPrefix = typeof(NetLoot).GetMethod("DiscardPrefix", flags);
            bool runLocally = discardPrefix == null
                || (bool)discardPrefix.Invoke(null, new object[] { discard });
            if (runLocally)
                typeof(Controllers.ResourceDiscardController)
                    .GetMethod("HandleDiscardClicked", System.Reflection.BindingFlags.Instance
                        | System.Reflection.BindingFlags.NonPublic).Invoke(discard, null);
            NetLoot.Receive(NetLoot.Capture("p2", ground), "p2", replica);
            check("Loot: a guest discard is forwarded to the host instead of being undone by the next snapshot",
                sendDiscard != null && sentTarget == "g:" + handle && sentPerson == ""
                && sentResource == "res_wood" && Math.Abs(sentAmount - 2f) < .001f
                && discard.Discards == 0
                && guest.ResourcesContainer._resources[Kind.res_wood] == 2f
                && host.ResourcesContainer._resources[Kind.res_wood] == 2f,
                "target=" + sentTarget + " local=" + discard.Discards
                + " guest=" + (guest.ResourcesContainer._resources.ContainsKey(Kind.res_wood)
                    ? guest.ResourcesContainer._resources[Kind.res_wood] : 0f));
            if (sendDiscard != null) sendDiscard.SetValue(null, null);
            guestReady.SetValue(null, savedGuestReady);
            currentSeat.SetValue(null, savedSeat);
            host.ResourcesContainer._resources[Kind.res_wood] = 4f;
            host.ResourcesContainer._usedCapacity = 4;
            guest.ResourcesContainer._resources[Kind.res_wood] = 4f;
            guest.ResourcesContainer._usedCapacity = 4;
            var hostDiscard = new Controllers.ResourceDiscardController(
                guest.ResourcesContainer, Kind.res_wood, 1f);
            scene.Container.Values[typeof(Controllers.ResourceDiscardController)] = hostDiscard;
            GameBridge.ClearResolveCache();
            string ownerBefore = NetCoop.CurrentOwner;
            try
            {
                NetCoop.Enter("p2");
                var discardCommand = NetCmd.EncLootDiscard("g:" + handle, "", "res_wood", 1f, 701);
                var discardResult = new NetReader(NetCmd.Execute(discardCommand, new NetCmd.Env
                    { LootDiscard = NetLoot.ExecuteDiscard }).Payload);
                discardResult.U16();
                bool accepted = discardResult.Bool();
                string detail = discardResult.Text();
                check("Loot: the host executes a forwarded discard through the native controller exactly once",
                    accepted && hostDiscard.Discards == 1
                    && host.ResourcesContainer._resources[Kind.res_wood] == 3f,
                    "accepted=" + accepted + " detail=" + detail + " discards=" + hostDiscard.Discards
                    + " wood=" + (host.ResourcesContainer._resources.ContainsKey(Kind.res_wood)
                        ? host.ResourcesContainer._resources[Kind.res_wood] : 0f));
            }
            finally { NetCoop.Enter(ownerBefore); }
            host.ResourcesContainer._resources.Clear(); guest.ResourcesContainer._resources.Clear();
            host.ResourcesContainer._usedCapacity = guest.ResourcesContainer._usedCapacity = 0;
            check("Loot: recipient-specific packet cannot be forwarded to a different seat",
                NetVision.FilterFor("p1", packet) == null, "");
            source.IsDestroying = true;
            host.Enterable.ScavengeWork._timeLeftToScavenge = 0; host.Enterable.ScavengeWork.ResourcesToFind.Clear();
            host.Enterable.ResourcesContainer._resources.Clear();
            host.ResourcesContainer._resources[Kind.res_wood] = 1;
            host.VehicleHandler.Vehicle.Trunk._resources[Kind.res_metal] = 2;
            changes = 0;
            packet = NetLoot.Capture("p2", ground);
            NetLoot.Receive(packet, "p2", replica);
            check("Loot: host pickup removes the ground item and refreshes the squad bag and vehicle trunk",
                changes > 0 && guest.ResourcesContainer._resources[Kind.res_wood] == 1
                && guest.VehicleHandler.Vehicle.Trunk._resources[Kind.res_metal] == 2
                && replica.Resources["1"].IsDestroying && local.ResourcesContainer._usedCapacity == 0 && progress == 1,
                "notifications=" + changes + " progress=" + progress);
            changes = 0;
            NetLoot.Receive(packet, "p2", replica);
            check("Loot: an unchanged recovery snapshot does not repeat native inventory side effects",
                changes == 0, "extra notifications=" + changes);
            var invalid = new byte[packet.Payload.Length + 1]; packet.Payload.CopyTo(invalid, 0);
            bool rejected = false;
            try { NetLoot.Receive(new NetMessage(packet.Type, invalid), "p2", replica); }
            catch (InvalidOperationException) { rejected = true; }
            check("Loot: trailing data is refused before mutation", rejected && changes == 0, "");
            guest.ResourcesContainer._resources.Clear();
            NetLoot.Receive(packet, "p3", replica);
            check("Loot: a stale recipient cannot overwrite another player's inventory",
                guest.ResourcesContainer._resources.Count == 0, "");
            NetCoop.BindSquad(handle, "p3");
            NetLoot.Receive(packet, "p2", replica);
            check("Loot: a transferred squad rejects its former owner's inventory",
                guest.ResourcesContainer._resources.Count == 0, "");
            NetCoop.BindSquad(handle, "p2");
            host.IsScavenging = false;
            host.Enterable.ScavengeWork._timeLeftToScavenge = 22;
            NetLoot.Receive(NetLoot.Capture("p2", ground), "p2", replica);
            display.Progress = -1;
            show?.Invoke(null, new object[] { display });
            check("Loot: paused search during exchange leaves the native pointer alone", display.Progress == -1, "");
            host.IsScavenging = true;
            host.Enterable.ScavengeWork._timeLeftToScavenge = 30;
            host.Enterable.ResourcesContainer._resources[Kind.res_wood] = 1.5f;
            NetLoot.Receive(NetLoot.Capture("p2", ground), "p2", replica);
            var next = new Lot { Id = "924", ScavengeWork = new Search() };
            scene.Container.Values[typeof(Controllers.BuildingsController)] =
                new Controllers.BuildingsController { Buildings = new[] { local, next } };
            GameBridge.ClearResolveCache();
            host.Enterable.ResourcesContainer._resources.Clear();
            local.ResourcesContainer._resources.Clear();
            local.ResourcesContainer._usedCapacity = 0;
            host.Enterable = next;
            NetLoot.Receive(NetLoot.Capture("p2", ground), "p2", replica);
            check("Loot: moving to the next building clears the previously scavenged lot",
                local.ResourcesContainer._resources.Count == 0 && local.ResourcesContainer._usedCapacity == 0,
                "wood=" + (local.ResourcesContainer._resources.ContainsKey(Kind.res_wood)
                    ? local.ResourcesContainer._resources[Kind.res_wood] : 0f));
            host.Enterable = null;
            host.ResourcesContainer._resources[Kind.res_wood] = 2;
            packet = NetLoot.Capture("p2", ground);
            NetLoot.Receive(packet, "p2", replica);
            check("Loot: ground pickup outside a building still synchronizes the bag",
                guest.ResourcesContainer._resources[Kind.res_wood] == 2, "");

            var discardCallback = typeof(NetLoot).GetMethod("DiscardPrefix",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            check("Loot: Harmony can inject the native discard controller instance",
                discardCallback != null && discardCallback.GetParameters().Length == 1
                && discardCallback.GetParameters()[0].Name == "__instance",
                discardCallback == null ? "missing callback"
                : string.Join(",", System.Linq.Enumerable.Select(discardCallback.GetParameters(), p => p.Name)));

            NetLoot.Reset();
            var previousHost = new Lot { Id = "previous-host", ScavengeWork = new Search() };
            var previousReplica = new Lot { Id = "previous-host", ScavengeWork = new Search() };
            previousHost.ScavengeWork._timeLeftToScavenge = 10f;
            previousHost.ResourcesContainer._resources[Kind.res_wood] = 2f;
            scene.Container.Values[typeof(Controllers.BuildingsController)] =
                new Controllers.BuildingsController { Buildings = new[] { previousReplica } };
            GameBridge.ClearResolveCache();
            host.Enterable = previousHost;
            host.IsScavenging = true;
            NetLoot.Receive(NetLoot.Capture("p2", ground), "p2", replica);
            NetLoot.Capture("p3", ground);
            previousHost.ResourcesContainer._resources.Clear();
            previousHost.ScavengeWork._timeLeftToScavenge = 0f;
            host.Enterable = null;
            host.IsScavenging = false;
            scene.Container.Values[typeof(Controllers.BuildingsController)] =
                new Controllers.BuildingsController { Buildings = new[] { previousHost } };
            GameBridge.ClearResolveCache();
            var previousPacket = NetLoot.Capture("p2", ground);
            scene.Container.Values[typeof(Controllers.BuildingsController)] =
                new Controllers.BuildingsController { Buildings = new[] { previousReplica } };
            GameBridge.ClearResolveCache();
            NetLoot.Receive(previousPacket, "p2", replica);
            check("Loot: another peer does not drop this peer's previous-building cleanup",
                (previousReplica.ResourcesContainer._resources.ContainsKey(Kind.res_wood)
                    ? previousReplica.ResourcesContainer._resources[Kind.res_wood] : 0f) == 0f
                && previousReplica.ScavengeWork.TimeLeftToScavenge == 0f,
                "wood=" + (previousReplica.ResourcesContainer._resources.ContainsKey(Kind.res_wood)
                    ? previousReplica.ResourcesContainer._resources[Kind.res_wood] : 0f)
                + " left=" + previousReplica.ScavengeWork.TimeLeftToScavenge);

            var carA = new Car { Id = "car-a" };
            var carB = new Car { Id = "car-b" };
            carA.Trunk._resources[Kind.res_wood] = 1f;
            carB.Trunk._resources[Kind.res_wood] = 1f;
            host.VehicleHandler.Vehicle = carA;
            guest.VehicleHandler.Vehicle = carA;
            var oldVehicles = NetVehicleRepairs.Snapshot;
            string seatBeforeTrunk = (string)currentSeat.GetValue(null);
            string ownerBeforeTrunk = NetCoop.CurrentOwner;
            object oldDiscardController = null;
            scene.Container.Values.TryGetValue(typeof(Controllers.ResourceDiscardController),
                out oldDiscardController);
            try
            {
                NetVehicleRepairs.Snapshot = () => new List<object> { carA, carB };
                currentSeat.SetValue(null, "p2");
                NetCoop.Enter("p2");
                var locate = typeof(NetLoot).GetMethod("LocateContainer",
                    System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
                string trunkTarget = (string)locate.Invoke(null,
                    new object[] { "p2", guest.VehicleHandler.Vehicle.Trunk });
                host.VehicleHandler.Vehicle = carB;
                scene.Container.Values[typeof(Controllers.ResourceDiscardController)] =
                    new Controllers.ResourceDiscardController(carA.Trunk, Kind.res_wood, 1f);
                GameBridge.ClearResolveCache();
                string refusal = NetLoot.ExecuteDiscard(trunkTarget, "", "res_wood", 1f);
                float carAWood = carA.Trunk._resources.ContainsKey(Kind.res_wood)
                    ? carA.Trunk._resources[Kind.res_wood] : 0f;
                float carBWood = carB.Trunk._resources.ContainsKey(Kind.res_wood)
                    ? carB.Trunk._resources[Kind.res_wood] : 0f;
                check("Loot: a stale trunk discard is refused instead of removing cargo from another vehicle",
                    refusal != null && carAWood == 1f && carBWood == 1f,
                    "target=" + trunkTarget + " refusal=" + (refusal ?? "accepted")
                    + " carA=" + carAWood + " carB=" + carBWood);

                host.VehicleHandler.Vehicle = carA;
                scene.Container.Values[typeof(Controllers.ResourceDiscardController)] =
                    new Controllers.ResourceDiscardController(carA.Trunk, Kind.res_wood, 1f);
                GameBridge.ClearResolveCache();
                string accepted = NetLoot.ExecuteDiscard(trunkTarget, "", "res_wood", 1f);
                carAWood = carA.Trunk._resources.ContainsKey(Kind.res_wood)
                    ? carA.Trunk._resources[Kind.res_wood] : 0f;
                carBWood = carB.Trunk._resources.ContainsKey(Kind.res_wood)
                    ? carB.Trunk._resources[Kind.res_wood] : 0f;
                check("Loot: a trunk discard still removes cargo from the selected vehicle",
                    accepted == null && carAWood == 0f && carBWood == 1f,
                    "refusal=" + (accepted ?? "accepted") + " carA=" + carAWood + " carB=" + carBWood);
            }
            finally
            {
                NetVehicleRepairs.Snapshot = oldVehicles;
                currentSeat.SetValue(null, seatBeforeTrunk);
                NetCoop.Enter(ownerBeforeTrunk);
                if (oldDiscardController == null)
                    scene.Container.Values.Remove(typeof(Controllers.ResourceDiscardController));
                else scene.Container.Values[typeof(Controllers.ResourceDiscardController)] = oldDiscardController;
                GameBridge.ClearResolveCache();
            }

            var detector = new Detector(); var item = new GameObject("contact");
            var drop = item.AddComponent<Drop>(); var collider = item.AddComponent<Collider>();
            detector.OnTriggerEnter(collider);
            detector.Free = 1;
            NetLoot.CollectContact(detector, collider);
            NetLoot.CollectContact(detector, collider);
            check("Loot: an already touching crate can be taken once space opens without leaving the trigger",
                detector.Collected == 1 && drop.IsDestroying, "collected=" + detector.Collected);
        }
        finally
        {
            NetLoot.Reset(); NetCoop.ForgetSquad(handle); NetHost.ForgetGroup(host); NetGroups.Forget(host.Id, guest);
            if (had) UnityEngine.Resources.All[scenes] = saved; else UnityEngine.Resources.All.Remove(scenes);
            GameBridge.ClearResolveCache();
        }
    }
}
