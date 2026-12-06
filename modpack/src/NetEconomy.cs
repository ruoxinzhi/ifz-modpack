using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;

namespace IFZ.ModPack
{
    /// <summary>Bind native consumers at their owner boundary, before constructors cache them.</summary>
    public static class NetEconomy
    {
        private const string HarmonyId = "ifz.modpack.economy";
        private const BindingFlags Fields = BindingFlags.Instance | BindingFlags.Public
            | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        private static readonly Harmony Harmony = new Harmony(HarmonyId);
        private static readonly string[] StructureWorks = { "ProductionWork", "BuildWork", "ExtraAdaptationWork",
            "RepairWork", "DefenseWork", "CollectingWork", "ForesterWork", "SawmillWork", "ResearchWork",
            "ForecastWork", "HandymanWork", "CarWorkshopWork", "MendWork", "DeconstructWork", "DeadaptationWork",
            "CustomizationRepairWork", "CustomizationWork", "PlantExplosivesWork", "ScavengeWork",
            "TreatmentSubWork", "HealingSubWork", "CurrentWork" };
        public static Func<bool> Active;

        public static int Install()
        {
            Harmony.UnpatchAll(HarmonyId);
            Type work = ReflectionUtil.FindType("Gameplay.Units.Workers.Work");
            Type rooms = ReflectionUtil.FindType("Controllers.StockroomsController");
            if (work == null || rooms == null) return 0;
            MethodInfo prefix = typeof(NetEconomy).GetMethod("ConstructorPrefix");
            int count = 0;
            foreach (Type type in work.Assembly.GetTypes())
            {
                if (!work.IsAssignableFrom(type)) continue;
                foreach (ConstructorInfo constructor in type.GetConstructors(Fields))
                {
                    bool consumes = false;
                    foreach (ParameterInfo parameter in constructor.GetParameters())
                        if (parameter.ParameterType == rooms) consumes = true;
                    if (!consumes) continue;
                    Harmony.Patch(constructor, new HarmonyMethod(prefix), null);
                    count++;
                }
            }
            return count;
        }

        public static void RemoveAll()
        { Harmony.UnpatchAll(HarmonyId); Active = null; }

        public static void ConstructorPrefix(object[] __args)
        {
            if (Active == null || !Active() || __args == null) return;
            string owner = null;
            foreach (object argument in __args)
            {
                if (argument == null || !GameBridge.HasMember(argument, "StateMachine")) continue;
                owner = NetCoop.OwnerOfStructure(argument);
                if (!string.IsNullOrEmpty(owner)) break;
            }
            if (string.IsNullOrEmpty(owner) || owner == NetBases.HostSeat) return;
            object purse = PurseFor(owner);
            if (purse == null) throw new InvalidOperationException("Owner stockrooms unavailable: " + owner);
            for (int i = 0; i < __args.Length; i++)
                if (__args[i] != null && __args[i].GetType() == purse.GetType()) __args[i] = purse;
        }

        public static object PurseFor(string owner)
        {
            if (string.IsNullOrEmpty(owner)) return null;
            if (owner == NetBases.HostSeat) return GameBridge.Stockrooms();
            string keep = NetTreasury.CurrentOwner;
            try { NetTreasury.Enter(owner); return NetTreasury.Native ? NetTreasury.Purse : null; }
            finally { NetTreasury.Enter(keep); }
        }

        public static bool BindStructure(object structure, object purse)
        {
            if (structure == null || purse == null) return false;
            int written = 0;
            foreach (object consumer in StructureConsumers(structure)) written += BindConsumer(consumer, purse);
            return written > 0;
        }

        private static List<object> StructureConsumers(object structure)
        {
            var consumers = new List<object>();
            var seen = new HashSet<object>(ReferenceComparer.Instance);
            AddConsumer(structure, consumers, seen);
            object machine = GameBridge.Member(structure, "StateMachine");
            object states = GameBridge.Member(machine, "_structureStates");
            IDictionary dictionary = states as IDictionary;
            IEnumerable values = dictionary == null ? states as IEnumerable : dictionary.Values;
            if (values != null)
                foreach (object state in values) AddConsumer(state, consumers, seen);
            foreach (string member in StructureWorks) AddConsumer(GameBridge.Member(structure, member), consumers, seen);
            return consumers;
        }

        private static void AddConsumer(object consumer, List<object> consumers, HashSet<object> seen)
        {
            if (consumer == null || !seen.Add(consumer)) return;
            consumers.Add(consumer);
            IEnumerable children = GameBridge.Member(consumer, "Works") as IEnumerable;
            if (children != null)
                foreach (object child in children) AddConsumer(child, consumers, seen);
            AddConsumer(GameBridge.Member(consumer, "UnemployedWork"), consumers, seen);
            AddConsumer(GameBridge.Member(consumer, "BaseWork"), consumers, seen);
        }

        internal sealed class StructureTransfer
        {
            private sealed class Binding
            { internal object Consumer, Previous; internal FieldInfo Field; }
            private sealed class Workforce
            { internal object Work; internal MethodInfo Remove; internal readonly List<object> Foreign = new List<object>(); }
            private readonly List<Binding> _bindings = new List<Binding>();
            private readonly List<Workforce> _workforce = new List<Workforce>();
            private readonly HashSet<object> _works = new HashSet<object>(ReferenceComparer.Instance);

            internal StructureTransfer(object structure, string destination)
            {
                foreach (object consumer in StructureConsumers(structure))
                {
                    IEnumerable people = GameBridge.Member(consumer, "Workers") as IEnumerable;
                    if (people == null) continue;
                    var work = new Workforce { Work = consumer };
                    _works.Add(consumer);
                    foreach (object person in people)
                        if (NetPopulation.OwnerOf(person) != destination) work.Foreign.Add(person);
                    if (work.Foreign.Count == 0) continue;
                    work.Remove = consumer.GetType().GetMethod("RemoveWorker", BindingFlags.Instance | BindingFlags.Public
                        | BindingFlags.NonPublic, null, new[] { typeof(int) }, null);
                    if (work.Remove == null) throw new MissingMethodException("Native indexed worker removal unavailable");
                    foreach (object person in work.Foreign)
                    {
                        object module = GameBridge.Member(person, "WorkModule");
                        if (module == null || module.GetType().GetMethod("UnassignWork", BindingFlags.Instance | BindingFlags.Public
                            | BindingFlags.NonPublic, null, new[] { typeof(bool) }, null) == null)
                            throw new MissingMethodException("Native worker unassignment unavailable");
                    }
                    // Aggregate removal unsubscribes its child reassignment listener first.
                    // Always remove its roster before considering any nested child work.
                    if (GameBridge.Member(consumer, "Works") is IEnumerable) _workforce.Insert(0, work);
                    else _workforce.Add(work);
                }
                Consumers = StructureConsumers(structure);
            }

            private readonly List<object> Consumers;

            internal void Bind(object purse)
            {
                var seen = new HashSet<object>(ReferenceComparer.Instance);
                foreach (object consumer in Consumers)
                {
                    CaptureBindings(consumer, purse, seen);
                    CaptureBindings(GameBridge.Member(consumer, "_resourcesDispatcher"), purse, seen);
                    CaptureBindings(GameBridge.Member(consumer, "ResourcesDispatcher"), purse, seen);
                }
                foreach (Binding binding in _bindings) binding.Field.SetValue(binding.Consumer, purse);
            }

            private void CaptureBindings(object consumer, object purse, HashSet<object> seen)
            {
                if (consumer == null || !seen.Add(consumer)) return;
                for (Type type = consumer.GetType(); type != null && type != typeof(object); type = type.BaseType)
                    foreach (FieldInfo field in type.GetFields(Fields))
                        if (field.FieldType == purse.GetType())
                            _bindings.Add(new Binding { Consumer = consumer, Field = field, Previous = field.GetValue(consumer) });
            }

            internal void RestoreBindings()
            {
                for (int i = _bindings.Count - 1; i >= 0; i--)
                    _bindings[i].Field.SetValue(_bindings[i].Consumer, _bindings[i].Previous);
            }

            internal void ReleaseWorkers()
            {
                foreach (Workforce work in _workforce)
                    foreach (object person in work.Foreign)
                    {
                        IList roster = GameBridge.Member(work.Work, "Workers") as IList;
                        int index = roster == null ? -1 : roster.IndexOf(person);
                        if (index >= 0)
                            try { work.Remove.Invoke(work.Work, new object[] { index }); }
                            catch (Exception e) { ModPackLog.Warn("captured work observer: " + (e.InnerException ?? e).Message); }
                        object module = GameBridge.Member(person, "WorkModule");
                        object current = GameBridge.Member(module, "CurrentWork");
                        MethodInfo parentMethod = module.GetType().GetMethod("GetParentWork", BindingFlags.Instance
                            | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
                        object parent = parentMethod == null ? null : parentMethod.Invoke(module, null);
                        bool parentCaptured = parent != null && _works.Contains(parent);
                        // An observer can throw after native RemoveWorker has removed the
                        // roster entry but before WorkModule clears the assignment. Complete
                        // that native cleanup without touching an unrelated new workplace.
                        if (parentCaptured || current != null && _works.Contains(current))
                            try
                            {
                                module.GetType().GetMethod("UnassignWork", BindingFlags.Instance | BindingFlags.Public
                                    | BindingFlags.NonPublic, null, new[] { typeof(bool) }, null)
                                    .Invoke(module, new object[] { parentCaptured });
                            }
                            catch (Exception e) { ModPackLog.Warn("captured worker cleanup observer: " + (e.InnerException ?? e).Message); }
                        parent = parentMethod == null ? null : parentMethod.Invoke(module, null);
                        if (parent != null && _works.Contains(parent))
                        {
                            IList parentRoster = GameBridge.Member(parent, "Workers") as IList;
                            if (parentRoster != null && !parentRoster.Contains(person))
                            {
                                // AggregateWorkWithBuilding clears this only after its
                                // base removal and notifications return successfully.
                                MethodInfo clearParent = module.GetType().GetMethod("SetParentWork", BindingFlags.Instance
                                    | BindingFlags.Public | BindingFlags.NonPublic);
                                if (clearParent == null) throw new MissingMethodException("Native parent-work cleanup unavailable");
                                try { clearParent.Invoke(module, new object[] { null }); }
                                catch (Exception e) { ModPackLog.Warn("captured parent-work cleanup observer: " + (e.InnerException ?? e).Message); }
                            }
                        }
                        if (roster != null && roster.Contains(person))
                            throw new InvalidOperationException("Native captured-work roster retained a foreign worker");
                        current = GameBridge.Member(module, "CurrentWork");
                        parent = parentMethod == null ? null : parentMethod.Invoke(module, null);
                        if (current != null && _works.Contains(current) || parent != null && _works.Contains(parent))
                            throw new InvalidOperationException("Native captured-work assignment was not released");
                    }
            }
        }

        internal sealed class ReferenceComparer : IEqualityComparer<object>
        {
            internal static readonly ReferenceComparer Instance = new ReferenceComparer();
            public new bool Equals(object x, object y) { return ReferenceEquals(x, y); }
            public int GetHashCode(object value) { return RuntimeHelpers.GetHashCode(value); }
        }

        internal static int BindConsumer(object consumer, object purse)
        {
            if (consumer == null || purse == null) return 0;
            int written = BindFields(consumer, purse);
            foreach (string name in new[] { "_resourcesDispatcher", "ResourcesDispatcher" })
                written += BindFields(GameBridge.Member(consumer, name), purse);
            return written;
        }

        private static int BindFields(object target, object purse)
        {
            if (target == null) return 0;
            int written = 0;
            for (Type type = target.GetType(); type != null && type != typeof(object); type = type.BaseType)
                foreach (FieldInfo field in type.GetFields(Fields))
                    if (field.FieldType == purse.GetType())
                    { field.SetValue(target, purse); written++; }
            return written;
        }
    }
}
