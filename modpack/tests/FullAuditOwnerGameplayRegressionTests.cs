using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using Gameplay.GameResources;
using IFZ.ModPack;
using UnityEngine;

internal static class FullAuditOwnerGameplayRegressionTests
{
    private const BindingFlags Hidden = BindingFlags.Static | BindingFlags.NonPublic;
    private sealed class Resident
    {
        public string Id { get; set; }
        public string Fraction { get; set; } = "Player";
        public string Type { get; set; } = "Human";
        public bool IsSoldier { get; set; }
        public bool IsChild { get; set; }
        public object CharacterInfo { get; } = new { Age = 25 };
        public Gameplay.Units.Health Health { get; } = new Gameplay.Units.Health();
    }
    private sealed class CitizenRegistry
    { public List<Resident> CitizensList = new List<Resident>(); public IEnumerable Citizens { get { return CitizensList; } } }
    private sealed class FoodConsumer
    {
        private readonly Resident _owner;
        public FoodConsumer(Resident owner) { _owner = owner; }
        public void TryToConsume(object resourcesContainer, object foodConsumingData) { }
    }

    private static object Call(Type type, string method, params object[] args)
    {
        MethodInfo member = type == null ? null : type.GetMethod(method, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        return member == null ? null : member.Invoke(null, args);
    }

    public static void Run(Action<string, bool, string> check)
    {
        var saved = new Dictionary<FieldInfo, object>();
        foreach (Type type in new[] { typeof(GameBridge), typeof(NetPatches), typeof(EnvironmentModel) })
            foreach (FieldInfo field in type.GetFields(Hidden))
                if (!field.IsLiteral && !field.IsInitOnly) saved[field] = field.GetValue(null);
        var owners = (IDictionary)typeof(NetPopulation).GetField("People", Hidden).GetValue(null);
        var priorPeople = new Dictionary<object, object>();
        foreach (DictionaryEntry item in owners) priorPeople[item.Key] = item.Value;
        int priorDay = Controllers.Time.TimeController.Day;
        string priorOwner = NetCoop.CurrentOwner, priorPurse = NetTreasury.CurrentOwner;
        try
        {
            FoodRegistration(check);
            typeof(NetPatches).GetField("_hosting", Hidden).SetValue(null, true);
            typeof(NetPatches).GetField("_mySeat", Hidden).SetValue(null, "p0");
            owners.Clear();
            var population = new CitizenRegistry();
            for (int i = 0; i < 100; i++)
            {
                var person = new Resident { Id = "owner-gameplay-" + i };
                population.CitizensList.Add(person); owners[person.Id] = i < 10 ? "p0" : "p1";
            }
            var host = new Controllers.StockroomsController();
            typeof(GameBridge).GetField("_pContainer", Hidden).SetValue(null, null);
            GameBridge.CaptureStockrooms(host); GameBridge.CaptureCitizens(population);
            var cfg = new ModPackConfig { Faction = new FactionSection { RecoveryPerDay = 0f } };
            using (var guest = new FunctionalRoomAuditRegressionTests.CapacityPurse())
            {
                guest.Container.Capacity = 10000f;
                host.Container.Resources[ResourceID.res_food_rations] = 60f;
                guest.Container.Stock[ResourceID.res_food_rations] = 10f;
                Rations(check, cfg, population.CitizensList[0], population.CitizensList[10]);
                Politics(check, cfg, host, guest, population.CitizensList[0], population.CitizensList[10]);
                Supply(check, cfg, host, guest, population.CitizensList[0], population.CitizensList[10]);
            }
        }
        finally
        {
            RationingPatches.RemoveAll(); FactionPatches.RemoveAll(); LogisticsPatches.RemoveAll(); WeatherPatches.RemoveAll();
            DecisionPanel.Reset();
            owners.Clear(); foreach (var entry in priorPeople) owners[entry.Key] = entry.Value;
            foreach (var entry in saved) entry.Key.SetValue(null, entry.Value);
            Controllers.Time.TimeController.Day = priorDay;
            NetCoop.Enter(priorOwner); NetTreasury.Enter(priorPurse);
        }
    }

    private static void FoodRegistration(Action<string, bool, string> check)
    {
        const string native = "Gameplay.Units.FoodConsuming.FoodConsumer";
        var types = (IDictionary)typeof(ReflectionUtil).GetField("Resolved", Hidden).GetValue(null);
        var prior = new Dictionary<object, object>();
        foreach (DictionaryEntry entry in types) prior[entry.Key] = entry.Value;
        FieldInfo count = typeof(ReflectionUtil).GetField("_assemblyCount", Hidden);
        object priorCount = count.GetValue(null);
        try
        {
            RationingPatches.Apply(new ModPackConfig());
            types[native] = typeof(FoodConsumer);
            count.SetValue(null, AppDomain.CurrentDomain.GetAssemblies().Length);
            RationingPatches.Apply(new ModPackConfig());
            check("Owner gameplay food: native per-character consumption registers its context prefix",
                HarmonyLib.Harmony.Active.Contains("ifz.modpack.rationing|" + typeof(FoodConsumer).FullName + ".TryToConsume|True|False"),
                "the corpus declares FoodConsumer.TryToConsume(ResourcesContainer, FoodConsumingData) and its private _owner");
        }
        finally
        {
            RationingPatches.RemoveAll();
            types.Clear(); foreach (var entry in prior) types[entry.Key] = entry.Value;
            count.SetValue(null, priorCount);
        }
    }

    private static float Consumption(Resident person)
    {
        object[] enter = { new FoodConsumer(person), null };
        Call(typeof(RationingPatches), "FoodContextPrefix", enter);
        float result = 1f; RationingPatches.ConsumptionPostfix(ref result);
        Call(typeof(RationingPatches), "FoodContextFinalizer", enter[1], null);
        return result;
    }

    private static void Rations(Action<string, bool, string> check, ModPackConfig cfg, Resident host, Resident guest)
    {
        RationingPatches.Apply(cfg); RationingPatches.Evaluate();
        float hostWork = 1f, guestWork = 1f;
        RationingPatches.EfficiencyPostfix(host, ref hostWork); RationingPatches.EfficiencyPostfix(guest, ref guestWork);
        check("Owner gameplay rations: ten host residents use their own sixty meals without counting ninety guest mouths",
            Math.Abs(hostWork - 1f) < 0.001f && RationingState.LastCitizens == 10,
            "host has six days of food and must keep full work efficiency");
        check("Owner gameplay rations: a guest colony uses its own low food buffer",
            Math.Abs(guestWork - 0.75f) < 0.001f, "guest has ten meals for ninety people and receives only its own quarter-ration penalty");
        check("Owner gameplay food: native consumption follows the eating character rather than the host law scope",
            Math.Abs(Consumption(host) - 1f) < 0.001f && Math.Abs(Consumption(guest) - 0.4f) < 0.001f,
            "FoodConsumer.TryToConsume calls the global LawsController from a per-character operation");
        check("Owner gameplay food: neutral NPC consumers are not subject to player emergency rations",
            Math.Abs(Consumption(new Resident { Id = "npc", Fraction = "Immigrants" }) - 1f) < 0.001f,
            "a native non-player consumer must retain the original law result");
    }

    private static void Politics(Action<string, bool, string> check, ModPackConfig cfg, Controllers.StockroomsController hostPurse,
        FunctionalRoomAuditRegressionTests.CapacityPurse guestPurse, Resident host, Resident guest)
    {
        FactionPatches.RemoveAll(); FactionPatches.Apply(cfg);
        Controllers.Time.TimeController.Day = 1; FactionPatches.Tick();
        for (int i = 0; i < 4; i++) FactionControl.ResolveRefuse(Faction.Workers, cfg.Faction);
        float hostWork = 1f, guestWork = 1f;
        FactionPatches.EfficiencyPostfix(host, ref hostWork); FactionPatches.EfficiencyPostfix(guest, ref guestWork);
        check("Owner gameplay politics: refusing the host workers does not put guest workers on strike",
            Math.Abs(hostWork - 0.7f) < 0.001f && Math.Abs(guestWork - 1f) < 0.001f,
            "loyalty belongs to a colony even though all native human residents use Fraction.Player");
        Controllers.Time.TimeController.Day = 9; FactionPatches.Tick();
        hostPurse.Container.Resources[ResourceID.res_food_rations] = 100f;
        guestPurse.Container.Stock[ResourceID.res_food_rations] = 100f;
        NetMessage remoteDecision = new NetMessage(NetMsg.Command, new NetWriter().U16(32001).U8(25).U8((byte)Faction.Workers).I32(9).U8(0).Build());
        NetCoop.Enter("p1");
        NetMessage result = NetCmd.Execute(remoteDecision, new NetCmd.Env());
        var answer = new NetReader(result.Payload); answer.U16(); bool accepted = answer.Bool();
        check("Owner gameplay politics: a guest can answer its own pending demand and only its colony pays",
            accepted && Math.Abs(guestPurse.Container.GetResourceQuantity(ResourceID.res_food_rations) - 85f) < 0.001f
                && hostPurse.Container.GetResourceQuantity(ResourceID.res_food_rations) == 100f,
            "the host adjudicates the guest intent using the authenticated command owner");
        result = NetCmd.Execute(remoteDecision, new NetCmd.Env());
        answer = new NetReader(result.Payload); answer.U16(); accepted = answer.Bool();
        check("Owner gameplay politics: a stale repeated demand answer cannot charge or raise loyalty twice",
            !accepted && Math.Abs(guestPurse.Container.GetResourceQuantity(ResourceID.res_food_rations) - 85f) < 0.001f,
            "the active faction and issued day are a domain guard in addition to transport command deduplication");
        NetCoop.Enter("p3");
    }

    private static float WeatherEfficiency(Resident person)
    {
        MethodInfo method = typeof(WeatherPatches).GetMethod("EfficiencyPostfix");
        object[] args = method.GetParameters().Length == 1 ? new object[] { 1f } : new object[] { person, 1f };
        method.Invoke(null, args); return (float)args[args.Length - 1];
    }

    private static void Supply(Action<string, bool, string> check, ModPackConfig cfg, Controllers.StockroomsController hostPurse,
        FunctionalRoomAuditRegressionTests.CapacityPurse guestPurse, Resident host, Resident guest)
    {
        cfg.Weather.ColdEfficiencyPenalty = 0.5f; cfg.Weather.HeatingRelief = 1f;
        cfg.Weather.MinEfficiencyFactor = 0.5f;
        WeatherPatches.Apply(cfg); LogisticsPatches.Apply(cfg);
        typeof(EnvironmentModel).GetField("_current", Hidden).SetValue(null, new EnvSnapshot { Valid = true, Temperature = -12f, Cold = 1f });
        hostPurse.Container.Resources[ResourceID.res_fuel] = 10f; hostPurse.Container.Resources[ResourceID.res_wood] = 0f;
        guestPurse.Container.Stock[ResourceID.res_fuel] = 0f; guestPurse.Container.Stock[ResourceID.res_wood] = 0f;
        LogisticsPatches.Check();
        check("Owner gameplay heating: paying host fuel does not heat the empty guest fuel store",
            Math.Abs(WeatherEfficiency(host) - 1f) < 0.001f && Math.Abs(WeatherEfficiency(guest) - 0.5f) < 0.001f,
            "each character must use its own colony's heating coverage");
        hostPurse.Container.Resources[ResourceID.res_fuel] = 0f; guestPurse.Container.Stock[ResourceID.res_fuel] = 10f;
        LogisticsPatches.Check();
        check("Owner gameplay heating: guest fuel is settled independently while the host is short",
            Math.Abs(guestPurse.Container.GetResourceQuantity(ResourceID.res_fuel) - 9.55f) < 0.001f
                && Math.Abs(WeatherEfficiency(host) - 0.5f) < 0.001f && Math.Abs(WeatherEfficiency(guest) - 1f) < 0.001f,
            "the resource debit and efficiency relief must belong to the same colony");
        typeof(EnvironmentModel).GetField("_current", Hidden).SetValue(null, new EnvSnapshot { Valid = true, Temperature = 30f });
        cfg.Logistics.CheckHours = 24f;
        hostPurse.Container.Resources[ResourceID.res_food_rations] = 100f; guestPurse.Container.Stock[ResourceID.res_food_rations] = 200f;
        LogisticsPatches.Check();
        check("Owner gameplay spoilage: heat affects each colony's own perishable inventory",
            Math.Abs(hostPurse.Container.GetResourceQuantity(ResourceID.res_food_rations) - 94f) < 0.001f
                && Math.Abs(guestPurse.Container.GetResourceQuantity(ResourceID.res_food_rations) - 188f) < 0.001f,
            "equal weather applies the same six percent loss without borrowing another colony's stock");
        check("Owner gameplay settlement: iterating colonies restores the caller's resource identity",
            NetCoop.CurrentOwner == "p3" && NetTreasury.CurrentOwner == "p3", "per-colony settlement cannot leak into the next command");
        cfg.Weather.Enabled = false; LogisticsPatches.Apply(cfg);
        typeof(EnvironmentModel).GetField("_current", Hidden).SetValue(null, new EnvSnapshot { Valid = true, Temperature = -12f, Cold = 1f });
        hostPurse.Container.Resources[ResourceID.res_fuel] = 10f;
        guestPurse.Container.Stock[ResourceID.res_fuel] = 10f;
        LogisticsPatches.Check();
        check("Owner gameplay weather toggle: independent solar sampling cannot re-enable disabled weather fuel costs",
            hostPurse.Container.GetResourceQuantity(ResourceID.res_fuel) == 10f
                && guestPurse.Container.GetResourceQuantity(ResourceID.res_fuel) == 10f,
            "a valid environmental sample is also consumed by solar terms while weather gameplay remains disabled");
    }
}
