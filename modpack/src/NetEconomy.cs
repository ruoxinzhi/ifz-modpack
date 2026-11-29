using System;
using System.Collections;
using System.Reflection;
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
            int written = BindConsumer(structure, purse);
            object machine = GameBridge.Member(structure, "StateMachine");
            object states = GameBridge.Member(machine, "_structureStates");
            IDictionary dictionary = states as IDictionary;
            IEnumerable values = dictionary == null ? states as IEnumerable : dictionary.Values;
            if (values != null)
                foreach (object state in values) written += BindConsumer(state, purse);
            foreach (string member in new[] { "ProductionWork", "BuildWork", "ExtraAdaptationWork",
                "RepairWork", "DefenseWork", "CollectingWork", "ForesterWork", "SawmillWork",
                "ResearchWork", "ForecastWork", "HandymanWork", "CurrentWork" })
                written += BindConsumer(GameBridge.Member(structure, member), purse);
            return written > 0;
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
