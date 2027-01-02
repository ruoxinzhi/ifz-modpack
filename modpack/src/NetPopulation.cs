using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace IFZ.ModPack
{
    /// <summary>Native citizens keep their identity; ownership is enforced before native consumers use them.</summary>
    public static class NetPopulation
    {
        private const string HarmonyId = "ifz.modpack.population";
        private const BindingFlags Instance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        private static readonly Harmony Harmony = new Harmony(HarmonyId);
        public static Func<bool> Active, GuestMode;
        public static bool Bound { get; private set; }
        public static bool Authoritative { get { return Bound && Enabled() && !IsGuest(); } }
        internal static int OwnershipRevision { get; private set; }
        private static readonly Dictionary<string, string> People = new Dictionary<string, string>();
        private static readonly Dictionary<string, SeedState> Seeds = new Dictionary<string, SeedState>();
        private static readonly Dictionary<string, object> Homes = new Dictionary<string, object>();
        private static readonly Dictionary<object, string> ConsumerOwners = new Dictionary<object, string>();
        private static string _creatingOwner, _selectionOwner;
        private static SeedState _creatingSeed;
        private static int _realigning;

        public sealed class SeedState
        {
            public int Adults, Children, SquadAttempts;
            public bool Initialized;
            public HashSet<string> Created = new HashSet<string>();
        }
        public sealed class SaveData
        {
            public Dictionary<string, string> People = new Dictionary<string, string>();
            public Dictionary<string, SeedState> Seeds = new Dictionary<string, SeedState>();
        }

        private static bool Enabled() { return Active != null && Active(); }
        private static bool IsGuest() { return GuestMode != null && GuestMode(); }
        private static string Host { get { return NetBases.HostSeat ?? "p0"; } }
        private static string Id(object person) { return GameBridge.Member(person, "Id") as string; }

        public static int Install()
        {
            Harmony.UnpatchAll(HarmonyId);
            int count = 0;
            count += Hook("Controllers.CharacterLogic.CitizensController", "AddCitizen", "CitizenPrefix");
            count += Hook("Gameplay.Units.Workers.WorkSystem.WorkController", "AssignWorker", "AssignWorkerPrefix");
            Type workController = ReflectionUtil.FindType("Gameplay.Units.Workers.WorkSystem.WorkController");
            MethodInfo priorityChange = workController == null ? null : workController.GetMethod("OnPriorityChange", Instance);
            if (priorityChange != null)
                Harmony.Patch(priorityChange, new HarmonyMethod(typeof(NetPopulation).GetMethod("WorkPriorityChangePrefix")),
                    null, null, new HarmonyMethod(typeof(NetPopulation).GetMethod("WorkPriorityChangeFinalizer")));
            MethodInfo replaceMissing = workController == null ? null : workController.GetMethod("ReplaceMissingWorker", Instance);
            if (replaceMissing != null)
                Harmony.Patch(replaceMissing, new HarmonyMethod(typeof(NetPopulation).GetMethod("ReplaceMissingWorkerPrefix")), null);
            else
                ModPackLog.Warn("worker replacement guard unavailable: ReplaceMissingWorker");
            count += Hook("Gameplay.Units.Player.Workers.WorkSystem.WorkBase", "AddWorker", "AssignmentPrefix");
            count += Hook("Gameplay.Buildings.HouseAssigner", "AssignHouse", "HousePrefix");
            count += Hook("Gameplay.Buildings.HouseRequest", "AssignFoundHouse", "HouseRequestPrefix");
            count += Hook("Gameplay.Units.Player.HouseData", "AssignHouse", "HouseAssignmentPrefix");
            int consumers = Hook("Gameplay.Units.FoodConsuming.FoodConsumer", "TryToConsume", "ResourcesPrefix");
            consumers += Hook("Gameplay.Units.FoodConsuming.FoodConsumer", "TryToConsumeVaccine", "ResourcesPrefix");
            consumers += Hook("Controllers.Sickness.CharacterSickness", "TryToConsumeMedicines", "ResourcesPrefix");
            Hook("Controllers.CharacterLogic.CitizensController", "ConsumeMedicine", "CitizenPrefix");
            // Sunset, meals and vaccine unlocks can kill residents or clear the stockroom
            // without going through ResourcesPrefix. Keep healing, research and UI callbacks live.
            foreach (string method in new[] { "KillAndTurn", "MakeCitizensSick", "SetCriticalSick", "RemoveVaccineFromStockroom" })
                if (Hook("Controllers.Sickness.SicknessController", method, nameof(SicknessDecisionPrefix)) == 0)
                    ModPackLog.Warn("guest sickness guard unavailable: " + method);
            Type converter = ReflectionUtil.FindType("Gameplay.Units.Characters.CharactersConverter");
            MethodInfo toWorker = converter == null ? null : converter.GetMethod("ConvertToWorker", Instance);
            if (toWorker != null)
                Harmony.Patch(toWorker, new HarmonyMethod(typeof(NetPopulation).GetMethod("ConversionPrefix")),
                    null, null, new HarmonyMethod(typeof(NetPopulation).GetMethod("ConversionFinalizer")));
            Type priorities = ReflectionUtil.FindType("Gameplay.Units.Workers.WorkSystem.WorksPriorityManager");
            int priorityHooks = 0;
            if (priorities != null)
            {
                foreach (string name in new[] { "FindWork", "GetLeastNeededWorker" })
                {
                    MethodInfo method = priorities.GetMethod(name, Instance);
                    if (method == null) continue;
                    Harmony.Patch(method, new HarmonyMethod(typeof(NetPopulation).GetMethod("PriorityPrefix")),
                        null, null, new HarmonyMethod(typeof(NetPopulation).GetMethod("PriorityFinalizer")));
                    priorityHooks++;
                }
                MethodInfo realign = priorities.GetMethod("RealignWorkers", Instance);
                if (realign != null)
                { Harmony.Patch(realign, new HarmonyMethod(typeof(NetPopulation).GetMethod("RealignPrefix")), null); priorityHooks++; }
            }
            Type squads = ReflectionUtil.FindType("Gameplay.Units.SquadsCreator");
            Type character = ReflectionUtil.FindType("Gameplay.Units.Characters.Character");
            if (squads != null && character != null)
            {
                foreach (string name in new[] { "GetCharactersForSquad", "GetWorkersForReplenish" })
                {
                    MethodInfo method = squads.GetMethod(name, Instance);
                    if (method == null) continue;
                    MethodInfo prefix = typeof(NetPopulation).GetMethod("RecruitPrefix").MakeGenericMethod(character);
                    Harmony.Patch(method, new HarmonyMethod(prefix), null); count++;
                }
                MethodInfo select = squads.GetMethod("SelectBestWorkersToSquad", Instance);
                if (select != null)
                {
                    Harmony.Patch(select, new HarmonyMethod(typeof(NetPopulation)
                        .GetMethod("SelectPrefix").MakeGenericMethod(character)), null); count++;
                }
                foreach (string name in new[] { "TransformCiviliansToSquadAtBuilding", "ReplenishGroup" })
                {
                    MethodInfo method = squads.GetMethod(name, Instance);
                    if (method == null) continue;
                    Harmony.Patch(method, new HarmonyMethod(typeof(NetPopulation).GetMethod("SelectionPrefix")),
                        null, null, new HarmonyMethod(typeof(NetPopulation).GetMethod("SelectionFinalizer")));
                }
            }
            Bound = count == 9 && consumers == 3 && toWorker != null && priorityHooks == 3 && priorityChange != null
                && GameplayPersistence.NativeWorkRestoreBound;
            ModPackLog.Info("population ownership hooks=" + count + " | ready=" + Bound);
            return count;
        }

        private static int Hook(string typeName, string name, string prefix)
        {
            Type type = ReflectionUtil.FindType(typeName);
            MethodInfo method = type == null ? null : type.GetMethod(name, Instance);
            if (method == null) return 0;
            Harmony.Patch(method, new HarmonyMethod(typeof(NetPopulation).GetMethod(prefix)), null);
            return 1;
        }

        public static void RemoveAll()
        { Harmony.UnpatchAll(HarmonyId); Bound = false; Active = GuestMode = null; }

        public static bool Bind(object person, string owner)
        {
            string id = Id(person), previous;
            if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(owner)) return false;
            if (People.TryGetValue(id, out previous) && previous != owner) return false;
            if (previous != owner)
            {
                OwnershipRevision = unchecked(OwnershipRevision + 1);
                NetCoop.MarkDirty();
            }
            People[id] = owner;
            object sickness = GameBridge.Member(person, "Sickness");
            if (sickness != null) ConsumerOwners[sickness] = owner;
            if (_creatingSeed != null && _creatingOwner == owner && _creatingSeed.Created.Add(id))
            {
                if (Convert.ToBoolean(GameBridge.Member(person, "IsChild") ?? false)) _creatingSeed.Children++;
                else _creatingSeed.Adults++;
            }
            object purse = NetEconomy.PurseFor(owner);
            if (purse != null)
            {
                NetEconomy.BindConsumer(person, purse);
                foreach (string name in new[] { "FoodConsumer", "ResourceInHandModule", "ItemsContainer",
                    "OrdersHandlers", "Sickness" })
                    NetEconomy.BindConsumer(GameBridge.Member(person, name), purse);
            }
            return true;
        }

        public static string OwnerOf(object person)
        {
            string id = Id(person), owner;
            if (id != null && People.TryGetValue(id, out owner)) return owner;
            string group = NetCoop.OwnerOfGroup(GameBridge.Member(person, "IGroup"));
            return group ?? _creatingOwner ?? Host;
        }

        public static string AttributedOwner(object person)
        {
            string id = Id(person), owner;
            return id != null && People.TryGetValue(id, out owner) ? owner : _creatingOwner;
        }

        public static void CitizenPrefix(object __0)
        {
            if (!Enabled() || __0 == null) return;
            Bind(__0, OwnerOf(__0));
        }

        public static object HomeOf(string owner)
        {
            NetBases.Base record = NetBases.Of(owner);
            if (record != null && record.Alive && GameBridge.Alive(record.Structure)) return record.Structure;
            object home;
            if (Homes.TryGetValue(owner, out home) && GameBridge.Alive(home)
                && NetCoop.OwnerOfStructure(home) == owner) return home;
            // Native HQ adoption creates residents before the first peer registers the host base.
            if (owner != Host || IsGuest()) return null;
            home = NetHost.PlayerHq();
            if (!GameBridge.Alive(home)) return null;
            string assigned = NetCoop.OwnerOfStructure(home);
            return assigned == null || assigned == owner ? home : null;
        }

        private static void SetHouse(object person, object home)
        {
            object data = GameBridge.Member(person, "HouseData");
            PropertyInfo property = data == null ? null : data.GetType().GetProperty("House", Instance);
            if (property != null && property.CanWrite) property.SetValue(data, home, null);
        }

        public static bool HousePrefix(object __0)
        {
            if (!Enabled()) return true;
            SetHouse(__0, HomeOf(OwnerOf(__0)));
            MethodInfo find = __0.GetType().GetMethod("FindBestHouse", Instance);
            if (find != null) find.Invoke(__0, null);
            return false;
        }

        public static void HouseAssignmentPrefix(object __instance, object[] __args)
        {
            if (!Enabled() || __args == null || __args.Length == 0 || __args[0] == null) return;
            object person = GameBridge.Member(__instance, "_character");
            string owner = OwnerOf(person);
            string target = NetCoop.OwnerOfStructure(__args[0]) ?? Host;
            if (target != owner) __args[0] = HomeOf(owner);
        }

        public static bool HouseRequestPrefix(object __instance)
        {
            if (!Enabled()) return true;
            object person = GameBridge.Member(__instance, "_character");
            if (person == null) return false;
            string owner = OwnerOf(person);
            object assigner = GameBridge.Member(__instance, "_houseAssigner");
            IEnumerable houses = GameBridge.Member(assigner, "Houses") as IEnumerable;
            object best = HomeOf(owner); float distance = float.MaxValue; int bestTier = int.MaxValue;
            Vector3 position = Position(person);
            if (houses != null)
                foreach (object house in houses)
                {
                    if ((NetCoop.OwnerOfStructure(house) ?? Host) != owner) continue;
                    MethodInfo available = house.GetType().GetMethod("HasSpaceForCitizen", Instance);
                    object current = GameBridge.Member(GameBridge.Member(person, "HouseData"), "House");
                    if (!ReferenceEquals(current, house) && (available == null || !(bool)available.Invoke(house, null))) continue;
                    Vector3 p = Position(house); float d = (p.x-position.x)*(p.x-position.x)+(p.z-position.z)*(p.z-position.z);
                    // Native JobHouseData sorts level-1 housing last and compares distance only
                    // inside a level; a nearer basic house must not win over a better one.
                    int tier = HouseTier(house);
                    if (tier < bestTier || tier == bestTier && d < distance) { bestTier = tier; distance = d; best = house; }
                }
            SetHouse(person, best);
            return false;
        }

        private static int HouseTier(object house)
        {
            object level = GameBridge.Member(GameBridge.Member(house, "Draft"), "HousePriority");
            return level is int && (int)level > 1 ? 0 : 1;
        }

        public static object[] SelectRecruitWorkers(IEnumerable workers, int count, string owner)
        {
            var selected = new List<object>();
            if (workers == null || count <= 0 || string.IsNullOrEmpty(owner)) return selected.ToArray();
            foreach (object person in workers)
            {
                if (person == null || OwnerOf(person) != owner
                    || Convert.ToBoolean(GameBridge.Member(person, "IsChild") ?? false)
                    || Convert.ToBoolean(GameBridge.Member(person, "IsSick") ?? false)
                    || Convert.ToBoolean(GameBridge.Member(person, "IsSoldier") ?? false)
                    || Convert.ToBoolean(GameBridge.Member(person, "IsUnderSquadProduction") ?? false)) continue;
                object health = GameBridge.Member(person, "Health");
                MethodInfo dead = health == null ? null : health.GetType().GetMethod("IsDead", Type.EmptyTypes);
                if (dead != null && (bool)dead.Invoke(health, null)) continue;
                selected.Add(person);
            }
            selected.Sort((a,b) => Priority(b).CompareTo(Priority(a)));
            if (selected.Count > count) selected.RemoveRange(count, selected.Count-count);
            return selected.ToArray();
        }

        private static float Priority(object person)
        {
            MethodInfo method = person.GetType().GetMethod("GetSquadCreationPriority", Instance);
            return method == null ? 0f : Convert.ToSingle(method.Invoke(person, null));
        }

        public static bool AssignmentPrefix(object __instance, object __0, ref bool __result)
        {
            if (GameplayPersistence.RestoringNativeWorkforce) return true;
            if (!Enabled()) return true;
            string owner = WorkOwner(__instance);
            if (!IsGuest() && __0 != null && OwnerOf(__0) == owner) return true;
            __result = false; return false;
        }

        private static object RelatedStructure(object work)
        {
            MethodInfo method = work == null ? null : work.GetType().GetMethod("GetRelatedStructure", Instance);
            return method == null ? GameBridge.Member(work, "_structure") : method.Invoke(work, null);
        }

        private static string WorkOwner(object work)
        {
            return NetAreaWorks.OwnerOfWork(work) ?? NetVehicleRepairs.OwnerOfWork(work)
                ?? NetCoop.OwnerOfStructure(RelatedStructure(work)) ?? Host;
        }

        public static bool AssignWorkerPrefix(object __instance, object __0)
        {
            if (GameplayPersistence.RestoringNativeWorkforce) return false;
            if (!Enabled()) return true;
            if (IsGuest()) return false;
            IEnumerable available = GameBridge.Member(__instance, "AvailableWorkers") as IEnumerable;
            string owner = WorkOwner(__0);
            object best = null; float distance = float.MaxValue;
            MethodInfo position = __0 == null ? null : __0.GetType().GetMethod("GetPosition", Instance, null, Type.EmptyTypes, null);
            Vector3 point = position == null ? Position(RelatedStructure(__0)) : (Vector3)position.Invoke(__0, null);
            if (available != null)
                foreach (object person in available)
                {
                    if (OwnerOf(person) != owner) continue;
                    Vector3 p = Position(person); float d = (p.x-point.x)*(p.x-point.x)+(p.z-point.z)*(p.z-point.z);
                    // Native GetClosestAvailableWorker pushes tired workers 100 m back so a
                    // rested worker is preferred; keep that for every owner's own roster.
                    if (IsTired(person)) d += 10000f;
                    if (d < distance) { distance = d; best = person; }
                }
            MethodInfo add = __0 == null ? null : __0.GetType().GetMethod("AddWorker", Instance);
            if (best != null && add != null) add.Invoke(__0, new[] { best });
            return false;
        }

        private static bool IsTired(object person)
        {
            object tired = GameBridge.Member(person, "IsTired");
            return tired is bool && (bool)tired;
        }

        /// <summary>
        /// A death must refill its own owner's post even when another base has idle workers:
        /// the native path would see them, assign nobody and skip the realign.
        /// </summary>
        public static bool ReplaceMissingWorkerPrefix(object __instance, object __0)
        {
            if (GameplayPersistence.RestoringNativeWorkforce) return true;
            if (!Enabled()) return true;
            if (IsGuest()) return false;
            if (_realigning > 0) return true;
            string owner = WorkOwner(__0);
            IEnumerable available = GameBridge.Member(__instance, "AvailableWorkers") as IEnumerable;
            if (available != null)
                foreach (object person in available)
                    if (person != null && OwnerOf(person) == owner) return true;
            object manager = GameBridge.Member(__instance, "_worksPriorityManager");
            if (manager == null) return true;
            RealignPrefix(manager);
            return false;
        }

        public static bool WorkPriorityChangePrefix(object __instance, object __0, out object[] __state)
        {
            __state = null;
            if (GameplayPersistence.RestoringNativeWorkforce) return true;
            if (!Enabled()) return true;
            if (IsGuest()) return false;
            if (!Equals(GameBridge.Member(__0, "AllBuildings"), true)) return true;
            object source = GameBridge.Member(__0, "WorkBase");
            string owner = WorkOwner(source);
            FieldInfo field = __instance.GetType().GetField("_works", Instance);
            IList all = field == null ? null : field.GetValue(__instance) as IList;
            if (all == null) throw new InvalidOperationException("Native worker list unavailable");
            IList owned = (IList)Activator.CreateInstance(all.GetType());
            foreach (object work in all)
                if (WorkOwner(work) == owner) owned.Add(work);
            __state = new object[] { __instance, field, all };
            field.SetValue(__instance, owned);
            return true;
        }

        public static Exception WorkPriorityChangeFinalizer(Exception __exception, object[] __state)
        {
            if (__state != null) ((FieldInfo)__state[1]).SetValue(__state[0], __state[2]);
            return __exception;
        }

        private static List<object[]> ScopePriorities(object manager, string owner)
        {
            var saved = new List<object[]>();
            try
            {
                IEnumerable groups = GameBridge.Member(manager, "_prioritiesWorks") as IEnumerable;
                if (groups == null) throw new InvalidOperationException("Native work priorities unavailable");
                foreach (object group in groups)
                {
                    FieldInfo field = group.GetType().GetField("_works", Instance);
                    IList works = field == null ? null : field.GetValue(group) as IList;
                    if (works == null) throw new InvalidOperationException("Native priority work list unavailable");
                    IList filtered = (IList)Activator.CreateInstance(works.GetType());
                    foreach (object work in works)
                        if (WorkOwner(work) == owner) filtered.Add(work);
                    saved.Add(new object[] { group, field, works });
                    field.SetValue(group, filtered);
                    FieldInfo stockrooms = group.GetType().GetField("_stockroomsController", Instance);
                    if (stockrooms == null) continue;
                    object purse = NetEconomy.PurseFor(owner);
                    if (purse == null) throw new InvalidOperationException("Priority stockrooms unavailable");
                    saved.Add(new object[] { group, stockrooms, stockrooms.GetValue(group) });
                    stockrooms.SetValue(group, purse);
                }
                // GetClosestWorker reads the manager's own stockrooms, not the groups':
                // it decides per owner whether a worker carrying a crate may be moved.
                FieldInfo managerStock = manager.GetType().GetField("_stockroomsController", Instance);
                if (managerStock != null)
                {
                    object purse = NetEconomy.PurseFor(owner);
                    if (purse == null) throw new InvalidOperationException("Priority stockrooms unavailable");
                    saved.Add(new object[] { manager, managerStock, managerStock.GetValue(manager) });
                    managerStock.SetValue(manager, purse);
                }
                return saved;
            }
            catch { RestoreScope(saved); throw; }
        }

        private sealed class Scope
        {
            public string Owner;
            public List<object[]> Saved;      // state before this scope
            public List<object[]> Filtered;   // state this scope installed
            public List<object[]> Restore;    // state to reinstate when it ends
        }

        private static readonly List<Scope> ActiveScopes = new List<Scope>();

        private static void RestoreScope(List<object[]> saved)
        {
            if (saved == null) return;
            for (int i = saved.Count - 1; i >= 0; i--)
            { object[] value = saved[i]; ((FieldInfo)value[1]).SetValue(value[0], value[2]); }
        }

        private static List<object[]> CaptureFields(List<object[]> entries)
        {
            var captured = new List<object[]>(entries.Count);
            foreach (object[] value in entries)
                captured.Add(new object[] { value[0], value[1], ((FieldInfo)value[1]).GetValue(value[0]) });
            return captured;
        }

        private static List<object[]> EnterScope(object manager, string owner)
        {
            Scope outer = ActiveScopes.Count == 0 ? null : ActiveScopes[ActiveScopes.Count - 1];
            bool lifted = outer != null && !string.Equals(outer.Owner, owner, StringComparison.Ordinal);
            // A lookup for another owner inside a scoped realign must see that owner's works
            // again, or its pending workers are consumed against the outer filter and lost.
            if (lifted) RestoreScope(outer.Saved);
            List<object[]> saved;
            try { saved = ScopePriorities(manager, owner); }
            catch { if (lifted) RestoreScope(outer.Filtered); throw; }
            var scope = new Scope { Owner = owner, Saved = saved, Filtered = CaptureFields(saved), Restore = lifted ? outer.Filtered : saved };
            ActiveScopes.Add(scope);
            return saved;
        }

        public static bool PriorityPrefix(object __instance, object[] __args, out List<object[]> __state)
        {
            __state = null;
            if (!Enabled()) return true;
            if (IsGuest()) return false;
            string owner = __args != null && __args.Length > 0 ? OwnerOf(__args[0]) : _selectionOwner ?? Host;
            __state = EnterScope(__instance, owner);
            return true;
        }

        public static Exception PriorityFinalizer(Exception __exception, List<object[]> __state)
        {
            if (__state != null)
            {
                Scope top = ActiveScopes.Count == 0 ? null : ActiveScopes[ActiveScopes.Count - 1];
                if (top != null && ReferenceEquals(top.Saved, __state))
                {
                    ActiveScopes.RemoveAt(ActiveScopes.Count - 1);
                    RestoreScope(top.Restore);
                }
                else RestoreScope(__state);
            }
            return __exception;
        }

        public static bool RealignPrefix(object __instance)
        {
            if (!Enabled()) return true;
            if (IsGuest()) return false;
            if (_realigning > 0) return true;
            var owners = new HashSet<string>();
            IEnumerable groups = GameBridge.Member(__instance, "_prioritiesWorks") as IEnumerable;
            if (groups == null) throw new InvalidOperationException("Native work priorities unavailable");
            foreach (object group in groups)
            {
                IEnumerable works = GameBridge.Member(group, "_works") as IEnumerable;
                if (works == null) continue;
                foreach (object work in works) owners.Add(WorkOwner(work));
            }
            MethodInfo method = __instance.GetType().GetMethod("RealignWorkers", Instance);
            foreach (string owner in owners)
            {
                List<object[]> saved = EnterScope(__instance, owner);
                _realigning++;
                try { method.Invoke(__instance, null); }
                finally { _realigning--; PriorityFinalizer(null, saved); }
            }
            return false;
        }

        // A reconnecting guest still owns a replica even while its transport is inactive.
        public static bool SicknessDecisionPrefix() { return !IsGuest(); }

        public static bool ResourcesPrefix(object __instance, object[] __args)
        {
            if (!Enabled() || __args == null) return true;
            if (IsGuest()) return false;
            object person = GameBridge.Member(__instance, "_owner") ?? GameBridge.Member(__instance, "_character");
            string owner;
            if (person != null) owner = OwnerOf(person);
            else if (!ConsumerOwners.TryGetValue(__instance, out owner)) return true;
            object purse = NetEconomy.PurseFor(owner);
            object global = GameBridge.Member(GameBridge.Stockrooms(), "Container");
            object own = GameBridge.Member(purse, "Container");
            if (own == null || global == null) return true;
            for (int i = 0; i < __args.Length; i++)
                if (ReferenceEquals(__args[i], global)) __args[i] = own;
            NetEconomy.BindConsumer(__instance, purse);
            return true;
        }

        public static void ConversionPrefix(object __instance, object __0, out object[] __state)
        {
            __state = null;
            if (!Enabled() || __instance == null || __0 == null) return;
            FieldInfo field = __instance.GetType().GetField("_stockroomsController", Instance);
            object purse = NetEconomy.PurseFor(OwnerOf(__0));
            if (field == null || purse == null)
                throw new InvalidOperationException("Character conversion stockrooms unavailable");
            __state = new object[] { __instance, field, field.GetValue(__instance) };
            field.SetValue(__instance, purse);
        }

        public static Exception ConversionFinalizer(Exception __exception, object[] __state)
        {
            if (__state != null)
                ((FieldInfo)__state[1]).SetValue(__state[0], __state[2]);
            return __exception;
        }

        public static bool SyncRole(object person, bool soldier)
        {
            try
            {
                object converter = GameBridge.Resolve("Gameplay.Units.Characters.CharactersConverter");
                MethodInfo method = converter == null ? null : converter.GetType().GetMethod(
                    soldier ? "ConvertToSoldier" : "ConvertToWorker", Instance);
                if (method == null) return false;
                method.Invoke(converter, new[] { person });
                return true;
            }
            catch (Exception e)
            { ModPackLog.Warn("citizen role: " + (e.InnerException ?? e).Message); return false; }
        }

        public static bool RecruitPrefix<T>(object __instance, object __0, ref T[] __result)
        {
            if (!Enabled()) return true;
            string owner = NetCoop.OwnerOfStructure(__0) ?? NetCoop.OwnerOfGroup(__0) ?? Host;
            int count = 4;
            ICollection members = GameBridge.Member(__0, "Characters") as ICollection;
            if (members != null) count = Math.Max(0, 4-members.Count);
            object controller = GameBridge.Member(__instance, "_workController");
            object[] chosen = SelectForRecruit(__instance, controller, count, owner);
            __result = Array.ConvertAll(chosen, x => (T)x);
            return false;
        }

        public static bool SelectPrefix<T>(object __instance, int workersCount, ref T[] __result)
        {
            if (!Enabled()) return true;
            object controller = GameBridge.Member(__instance, "_workController");
            object[] chosen = SelectForRecruit(__instance, controller, workersCount, _selectionOwner ?? _creatingOwner ?? Host);
            __result = Array.ConvertAll(chosen, x => (T)x); return false;
        }

        private static object[] SelectForRecruit(object creator, object controller, int count, string owner)
        {
            var chosen = new List<object>(SelectRecruitWorkers(
                GameBridge.Member(controller, "AvailableWorkers") as IEnumerable, count, owner));
            object customize = GameBridge.Member(creator, "_gameCustomize");
            if (Convert.ToInt32(GameBridge.Member(customize, "WorkManagement") ?? 0) == 0) return chosen.ToArray();
            MethodInfo take = controller == null ? null : controller.GetType().GetMethod("GetWorkerForSquad", Instance);
            object priorities = GameBridge.Member(controller, "_worksPriorityManager");
            if (take == null || priorities == null) return chosen.ToArray();
            List<object[]> scoped = EnterScope(priorities, owner);
            string previous = _selectionOwner; _selectionOwner = owner;
            try
            {
                while (chosen.Count < count)
                {
                    object person = take.Invoke(controller, null);
                    if (person == null || OwnerOf(person) != owner || chosen.Contains(person)) break;
                    chosen.Add(person);
                }
            }
            finally
            {
                _selectionOwner = previous;
                PriorityFinalizer(null, scoped);
            }
            return chosen.ToArray();
        }

        public static void SelectionPrefix(object __0, out string __state)
        {
            __state = _selectionOwner;
            if (Enabled()) _selectionOwner = NetCoop.OwnerOfStructure(__0) ?? NetCoop.OwnerOfGroup(__0) ?? Host;
        }
        public static Exception SelectionFinalizer(Exception __exception, string __state)
        { _selectionOwner = __state; return __exception; }

        public static string Seed(string owner, object home, object workers, object citizens, int adults, int children)
        {
            if (string.IsNullOrEmpty(owner) || home == null || workers == null || citizens == null
                || adults < 0 || children < 0) return "居民初始化服务未就绪";
            SeedState seed;
            if (!Seeds.TryGetValue(owner, out seed)) { seed = new SeedState(); Seeds[owner] = seed; }
            Homes[owner] = home;
            if (seed.Initialized) return null;
            string previousOwner = _creatingOwner; SeedState previousSeed = _creatingSeed;
            _creatingOwner = owner; _creatingSeed = seed;
            try
            {
                MethodInfo create = workers.GetType().GetMethod("CreateNewWorkers", Instance);
                MethodInfo babies = citizens.GetType().GetMethod("MakeBabies", Instance);
                if (create == null || babies == null) return "原生居民创建接口不可用";
                // Native creation can register a citizen before a later housing callback
                // fails. Repair that same citizen before granting the remaining quota.
                CompleteSeedResidents(owner, home, seed, citizens, workers);
                while (seed.Adults < adults)
                {
                    int before = seed.Adults;
                    IEnumerable created = create.Invoke(workers, new object[] { 1, Position(home) }) as IEnumerable;
                    if (created != null) foreach (object person in created)
                    {
                        if (!Bind(person, owner)) return "原生新居民的归属无法登记";
                        AssignSeedHouse(person, home);
                    }
                    if (seed.Adults <= before) return "原生接口未返回有效居民";
                }
                while (seed.Children < children)
                {
                    int before = seed.Children;
                    babies.Invoke(citizens, new object[] { 1, false });
                    IEnumerable all = GameBridge.Member(citizens, "Citizens") as IEnumerable;
                    if (all != null)
                        foreach (object person in all)
                        {
                            string id = Id(person);
                            if (id != null && !People.ContainsKey(id))
                            {
                                if (!Bind(person, owner)) return "原生新儿童的归属无法登记";
                            }
                        }
                    if (seed.Children <= before) return "原生接口未返回有效儿童";
                }
                CompleteSeedResidents(owner, home, seed, citizens, workers);
                seed.Initialized = true;
                NetCoop.MarkDirty();
                return null;
            }
            catch (Exception e) { return "居民初始化失败：" + (e.InnerException ?? e).Message; }
            finally { _creatingOwner = previousOwner; _creatingSeed = previousSeed; }
        }

        private static void CompleteSeedResidents(string owner, object home, SeedState seed, params object[] registries)
        {
            var completed = new HashSet<string>(StringComparer.Ordinal);
            foreach (object registry in registries)
            {
                IEnumerable people = (GameBridge.Member(registry, "Citizens")
                    ?? GameBridge.Member(registry, "Workers")) as IEnumerable;
                if (people == null) continue;
                foreach (object person in people)
                {
                    string id = Id(person);
                    if (id == null || !seed.Created.Contains(id) || !completed.Add(id)) continue;
                    if (!Bind(person, owner))
                        throw new InvalidOperationException("已创建居民的归属发生变化，不能继续初始化");
                    AssignSeedHouse(person, home);
                }
            }
        }

        private static void AssignSeedHouse(object person, object home)
        {
            SetHouse(person, home);
            object data = GameBridge.Member(person, "HouseData");
            PropertyInfo house = data == null ? null : data.GetType().GetProperty("House", Instance);
            if (house == null || !ReferenceEquals(house.GetValue(data, null), home))
                throw new InvalidOperationException("开局居民尚未住进所选总部");
        }

        public static string ValidateInitialization()
        {
            if (!Enabled() || IsGuest()) return null;
            if (!Bound) return "独立居民接口未就绪，不能完成总部认领";
            object workers = GameBridge.Resolve("Gameplay.Units.Player.Workers.WorkersController");
            object citizens = GameBridge.Resolve("Controllers.CharacterLogic.CitizensController");
            if (workers == null || citizens == null
                || workers.GetType().GetMethod("CreateNewWorkers", Instance) == null
                || citizens.GetType().GetMethod("MakeBabies", Instance) == null)
                return "原生居民创建服务尚未就绪";
            Type type = ReflectionUtil.FindType("Game.GameConfig");
            object config = type == null ? null : NetTreasury.Config(type);
            object customize = GameBridge.Resolve("GameCustomization.GameCustomize");
            if (config == null || customize == null) return "开局人口配置尚未就绪";
            object creator = GameBridge.Resolve("Gameplay.Units.SquadsCreator");
            if (creator == null || creator.GetType().GetMethod("TransformCiviliansToSquadAtBuilding", Instance) == null)
                return "原生开局小队接口尚未就绪";
            return null;
        }

        public static string EnsureInitialized(string owner, object home)
        {
            if (!Enabled() || IsGuest()) return null;
            string readiness = ValidateInitialization();
            if (readiness != null) return readiness;
            object workers = GameBridge.Resolve("Gameplay.Units.Player.Workers.WorkersController");
            object citizens = GameBridge.Resolve("Controllers.CharacterLogic.CitizensController");
            Type type = ReflectionUtil.FindType("Game.GameConfig");
            object config = type == null ? null : NetTreasury.Config(type);
            object customize = GameBridge.Resolve("GameCustomization.GameCustomize");
            if (config == null || customize == null) return "开局人口配置尚未就绪";
            float multiplier = Convert.ToSingle(GameBridge.Member(customize, "PeopleCountMultiplier") ?? 1f);
            int adults = (int)(Convert.ToSingle(GameBridge.Member(config, "workersInitialValue") ?? 0f)*multiplier);
            int children = (int)Math.Round(Convert.ToSingle(GameBridge.Member(config, "childrenInitialValue") ?? 0f)*multiplier);
            int selectedAdults, selectedChildren;
            InitialPopulationCounts(workers, adults, children, out selectedAdults, out selectedChildren);
            adults = selectedAdults;
            children = selectedChildren;
            string refusal = Seed(owner, home, workers, citizens, adults, children);
            if (refusal != null) return refusal;
            object creator = GameBridge.Resolve("Gameplay.Units.SquadsCreator");
            if (creator == null) return "原生开局小队接口尚未就绪";
            int squads = Convert.ToBoolean(GameBridge.Member(customize, "TutorialEvents") ?? true) ? 1 : 3;
            SeedState seed = Seeds[owner];
            string squadError = SpawnOpeningSquads(creator, home, squads, seed, owner);
            if (squadError != null) return squadError;
            return null;
        }

        private static void InitialPopulationCounts(object workers, int adults, int children,
            out int selectedAdults, out int selectedChildren)
        {
            selectedAdults = adults;
            selectedChildren = children;
            if (workers == null || adults < 0 || children < 0) return;
            MethodInfo policy = null;
            foreach (MethodInfo candidate in workers.GetType().GetMethods(Instance))
            {
                if (candidate.Name != "GetInitialPopulation") continue;
                ParameterInfo[] parameters = candidate.GetParameters();
                if (parameters.Length != 4 || parameters[0].ParameterType != typeof(int)
                    || parameters[1].ParameterType != typeof(int)
                    || !parameters[2].IsOut || parameters[2].ParameterType != typeof(int).MakeByRefType()
                    || !parameters[3].IsOut || parameters[3].ParameterType != typeof(int).MakeByRefType()) continue;
                policy = candidate;
                break;
            }
            if (policy == null) return;
            object[] arguments = { adults, children, 0, 0 };
            policy.Invoke(workers, arguments);
            selectedAdults = (int)arguments[2];
            selectedChildren = (int)arguments[3];
            if (selectedAdults < 0 || selectedChildren < 0)
                throw new InvalidOperationException("原生开局人口规则返回了负数");
        }

        private static string SpawnOpeningSquads(object creator, object home, int squads,
            SeedState seed, string owner)
        {
            MethodInfo transform = null;
            foreach (MethodInfo candidate in creator.GetType().GetMethods(Instance))
            {
                if (candidate.Name != "TransformCiviliansToSquadAtBuilding") continue;
                ParameterInfo[] parameters = candidate.GetParameters();
                if (parameters.Length == 1 && parameters[0].ParameterType.IsInstanceOfType(home))
                { transform = candidate; break; }
                if (parameters.Length == 2 && parameters[0].ParameterType.IsInstanceOfType(home)
                    && parameters[1].ParameterType == typeof(bool))
                { transform = candidate; break; }
            }
            if (transform == null) return "原生开局小队接口尚未就绪";
            bool militaristic = transform.GetParameters().Length == 2
                && IsTraitActive(creator, "MilitaristicGroup");
            while (seed.SquadAttempts < squads)
            {
                bool makeMilitaristic = militaristic && seed.SquadAttempts == 0;
                object[] arguments = transform.GetParameters().Length == 2
                    ? new[] { home, (object)makeMilitaristic }
                    : new[] { home };
                object group = transform.Invoke(creator, arguments);
                seed.SquadAttempts++;
                NetCoop.MarkDirty();
                if (group == null) continue;
                NetCoop.BindSquad(NetHost.HandleOf(group), owner);
            }
            return null;
        }

        private static bool IsTraitActive(object source, string traitName)
        {
            if (source == null || string.IsNullOrEmpty(traitName)) return false;
            object traits = GameBridge.Member(source, "_traitsController");
            if (traits == null) return false;
            MethodInfo method = null;
            foreach (MethodInfo candidate in traits.GetType().GetMethods(Instance))
                if (candidate.Name == "IsTraitActive" && candidate.GetParameters().Length == 1
                    && candidate.GetParameters()[0].ParameterType.IsEnum)
                { method = candidate; break; }
            if (method == null) return false;
            object trait;
            try { trait = Enum.Parse(method.GetParameters()[0].ParameterType, traitName); }
            catch (ArgumentException) { return false; }
            return Equals(method.Invoke(traits, new[] { trait }), true);
        }

        public static void AttributeHostCitizens()
        {
            object controller = GameBridge.Resolve("Controllers.CharacterLogic.CitizensController");
            IEnumerable all = GameBridge.Member(controller, "Citizens") as IEnumerable;
            if (all == null) return;
            foreach (object person in all) Bind(person, OwnerOf(person));
        }

        public static object SpawnMirror(UnitState state)
        {
            if (state == null || string.IsNullOrEmpty(state.Info) || string.IsNullOrEmpty(state.Owner)) return null;
            // A visible patrol can belong to a player whose HQ is still in the fog.
            object home = HomeOf(state.Owner);
            if (home == null && (!state.Soldier || !IsGuest() || state.Owner == NetPatches.CurrentSeat)) return null;
            string previous = _creatingOwner;
            _creatingOwner = state.Owner;
            object person = null, registry = null;
            bool created = false;
            try
            {
                Type infoType = ReflectionUtil.FindType("Controllers.CharacterLogic.CharacterInfo");
                if (infoType == null) return null;
                object info = Newtonsoft.Json.JsonConvert.DeserializeObject(state.Info, infoType);
                if (info == null || !string.Equals(GameBridge.Member(info, "CharacterId") as string,
                    state.Id, StringComparison.Ordinal)) return null;
                bool child = Convert.ToBoolean(GameBridge.Member(info, "IsChild") ?? false);
                // Native SpawnChild immediately teleports to House; CreateWorker does not.
                if (child && home == null) return null;
                registry = GameBridge.Resolve(child ? "Controllers.CharacterLogic.CitizensController"
                    : "Gameplay.Units.Player.Workers.WorkersController");
                if (registry == null) return null;
                person = FindResident(registry, state.Id);
                if (person == null)
                {
                    MethodInfo create = registry.GetType().GetMethod(child ? "SpawnChild" : "CreateWorker", Instance);
                    if (create == null) return null;
                    created = true;
                    person = create.Invoke(registry, new[] { info });
                    if (child) person = FindResident(registry, state.Id);
                }
                if (person == null || !Bind(person, state.Owner))
                    throw new InvalidOperationException("Native citizen identity could not be registered");
                object nativeInfo = GameBridge.Member(person, "CharacterInfo");
                FieldInfo age = infoType.GetField("Age");
                if (age != null && nativeInfo != null) age.SetValue(nativeInfo, age.GetValue(info));
                SetHouse(person, home);
                return person;
            }
            catch (Exception e)
            {
                if (created)
                {
                    person = person ?? FindResident(registry, state.Id);
                    MethodInfo destroy = person == null ? null : person.GetType().GetMethod("DestroyCharacter", Instance);
                    if (destroy != null)
                        try { destroy.Invoke(person, new object[] { true }); }
                        catch (Exception d) { ModPackLog.Warn("citizen rollback destroy failed: " + d.GetType().Name); }
                }
                ModPackLog.Warn("citizen mirror: " + (e.InnerException ?? e).Message); return null;
            }
            finally { _creatingOwner = previous; }
        }

        private static object FindResident(object registry, string id)
        {
            IEnumerable people = (GameBridge.Member(registry, "Citizens")
                ?? GameBridge.Member(registry, "Workers")) as IEnumerable;
            if (people != null) foreach (object person in people) if (Id(person) == id) return person;
            return null;
        }

        private static Vector3 Position(object target)
        {
            object p = GameBridge.Member(target, "Position");
            return p is Vector3 ? (Vector3)p : new Vector3();
        }

        internal static void CollectRecoveryAssetOwners(HashSet<string> owners)
        {
            foreach (string owner in People.Values) owners.Add(owner);
            foreach (KeyValuePair<string, SeedState> entry in Seeds)
                if (entry.Value != null && (entry.Value.Initialized || entry.Value.Adults > 0
                    || entry.Value.Children > 0 || entry.Value.SquadAttempts > 0
                    || entry.Value.Created != null && entry.Value.Created.Count > 0)) owners.Add(entry.Key);
        }

        public static SaveData Export()
        {
            return Newtonsoft.Json.JsonConvert.DeserializeObject<SaveData>(
                Newtonsoft.Json.JsonConvert.SerializeObject(new SaveData {
                    People = new Dictionary<string,string>(People), Seeds = new Dictionary<string,SeedState>(Seeds) }));
        }
        public static void Import(SaveData data)
        {
            Reset(); if (data == null) return;
            if (data.People != null) foreach (var p in data.People) People[p.Key] = p.Value;
            if (data.Seeds != null) foreach (var s in data.Seeds) Seeds[s.Key] = s.Value;
        }
        public static void Reset()
        {
            OwnershipRevision = unchecked(OwnershipRevision + 1);
            People.Clear(); Seeds.Clear(); Homes.Clear(); ConsumerOwners.Clear();
            _creatingOwner = _selectionOwner = null; _creatingSeed = null; _realigning = 0;
            ActiveScopes.Clear();
        }
    }
}
