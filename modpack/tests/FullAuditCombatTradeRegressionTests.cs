using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using IFZ.ModPack;

internal static class FullAuditCombatTradeRegressionTests
{
    private const BindingFlags Hidden = BindingFlags.NonPublic | BindingFlags.Static;

    public static void Run(Action<string, bool, string> check)
    {
        NativeDamageGate(check);
        WoundFallback(check);
        ConvoyAffiliations(check);
    }

    private static void NativeDamageGate(Action<string, bool, string> check)
    {
        var group = new ModernDamageGroup { Allowed = false };
        var modern = new ModernDamageCharacter { IGroup = group };
        object[] args = { null, 15f, "Enemy", null, Gameplay.Units.GroupDamageType.Explosion };
        bool blocked = NativeCompatibility.DamageAllowed(modern, null, args);
        group.Allowed = true;
        bool allowed = NativeCompatibility.DamageAllowed(modern, null, args);
        check("Native damage gate: a rejected modern damage type cannot feed hit, stress or last-stand accounting",
            !blocked && allowed && group.LastDamageType == Gameplay.Units.GroupDamageType.Explosion && group.Calls == 2,
            "blocked=" + blocked + " allowed=" + allowed + " type=" + group.LastDamageType);
        bool legacy = NativeCompatibility.DamageAllowed(new LegacyDamageCharacter(), null, args);
        check("Native damage gate: legacy characters without group damage types retain their existing accounting path",
            legacy, "legacy=" + legacy);
    }

    private static void WoundFallback(Action<string, bool, string> check)
    {
        var saved = new Dictionary<FieldInfo, object>();
        foreach (FieldInfo field in typeof(NetCombat).GetFields(Hidden))
            if (!field.IsInitOnly && !field.IsLiteral) saved[field] = field.GetValue(null);
        try
        {
            NetCombat.Bind();
            typeof(NetCombat).GetField("_subtractHp", Hidden).SetValue(null, null);
            var person = new Gameplay.Units.Characters.Character { Id = "audit-wound-fallback" };
            var states = new List<CombatState>
                { new CombatState { Id = person.Id, Hp01 = 0.37f } };
            int applied = NetCombat.ApplyTo(states, id => person);
            check("Combat fallback: an optional hit-reaction binding never turns a wound into death",
                applied == 1 && Math.Abs(person.Health.Hp - 37f) < 0.01f
                    && person.Health.DeathCallbacks == 0, "hp=" + person.Health.Hp);
            states[0].Hp01 = 0.81f;
            NetCombat.ApplyTo(states, id => person);
            check("Combat fallback: healing still writes the authoritative health",
                Math.Abs(person.Health.Hp - 81f) < 0.01f, "hp=" + person.Health.Hp);
            states[0].Dead = true;
            NetCombat.ApplyTo(states, id => person);
            check("Combat fallback: explicit death still invokes the native death path",
                person.Health.Hp == 0f && person.Health.DeathCallbacks == 1,
                "callbacks=" + person.Health.DeathCallbacks);
        }
        finally { foreach (var entry in saved) entry.Key.SetValue(null, entry.Value); }
    }

    public enum Fraction { Player }
    public enum Affiliation { Own, Hostile, Neutral, Indifferent }
    public sealed class Affiliations
    {
        public Affiliation Value;
        public Affiliation Get(Fraction fraction) { return Value; }
    }
    public sealed class NativeGroup
    {
        public Affiliations AffiliationProvider { get; } = new Affiliations();
    }
    public sealed class ModernDamageGroup
    {
        public bool Allowed = true;
        public int Calls;
        public Gameplay.Units.GroupDamageType LastDamageType;
        public bool CanReceiveDamage(Gameplay.Units.GroupDamageType damageType, object weaponId)
        { Calls++; LastDamageType = damageType; return Allowed; }
    }
    public sealed class ModernDamageCharacter
    {
        public ModernDamageGroup IGroup;
        public bool ReceiveDamage(object attackedWith, float damage, object reason = null,
            object applier = null, Gameplay.Units.GroupDamageType damageType = Gameplay.Units.GroupDamageType.ConventionalWeapon)
        { return true; }
    }
    public sealed class LegacyDamageCharacter
    {
        public object IGroup;
        public bool ReceiveDamage(object attackedWith, float damage, object reason = null,
            object applier = null)
        { return true; }
    }

    private static void ConvoyAffiliations(Action<string, bool, string> check)
    {
        var native = new NativeGroup();
        int handle = NetHost.HandleOf(native);
        var oldEvent = NetTrade.OnEvent;
        MethodInfo update = typeof(NetTrade).GetMethod("UpdateSiege", Hidden);
        var mine = new GroupState { Handle = -19001, Members = 4, X = 0f, Z = 0f };
        var nearby = new GroupState { Handle = handle, Members = 4, X = 10f, Z = 0f };
        var states = new List<GroupState> { mine, nearby };
        try
        {
            NetTrade.OnEvent = null;
            foreach (Affiliation value in new[] { Affiliation.Own, Affiliation.Neutral, Affiliation.Indifferent })
            {
                native.AffiliationProvider.Value = value;
                var convoy = new NetTrade.Convoy { Owner = "p19001", Target = "p19002", Handle = mine.Handle };
                convoy.Cargo["res_ammo"] = 100f;
                int events = (int)update.Invoke(null, new object[] { states, convoy, mine, 10f });
                check("Convoy affiliation: " + value + " NPCs cannot start a siege",
                    events == 0 && convoy.BesiegedAt < 0f && convoy.Cargo["res_ammo"] == 100f,
                    "besieged=" + convoy.BesiegedAt);
            }
            native.AffiliationProvider.Value = Affiliation.Hostile;
            var attacked = new NetTrade.Convoy { Owner = "p19001", Target = "p19002", Handle = mine.Handle };
            attacked.Cargo["res_ammo"] = 100f;
            int begun = (int)update.Invoke(null, new object[] { states, attacked, mine, 10f });
            check("Convoy affiliation: actual hostile NPCs still start a siege",
                begun == 1 && attacked.BesiegedAt == 10f, "besieged=" + attacked.BesiegedAt);
            native.AffiliationProvider.Value = Affiliation.Neutral;
            int lifted = (int)update.Invoke(null, new object[] { states, attacked, mine, 70f });
            check("Convoy affiliation: a native peace change lifts the siege before cargo is seized",
                lifted == 1 && attacked.BesiegedAt < 0f && attacked.Cargo["res_ammo"] == 100f
                    && attacked.Raids == 0, "cargo=" + attacked.Cargo["res_ammo"]);
            nearby.Handle = -19003;
            var unresolved = new NetTrade.Convoy { Owner = "p19001", Target = "p19002", Handle = mine.Handle };
            int unknown = (int)update.Invoke(null, new object[] { states, unresolved, mine, 10f });
            check("Convoy affiliation: missing native identity cannot authorize a raid",
                unknown == 0 && unresolved.BesiegedAt < 0f, "besieged=" + unresolved.BesiegedAt);
        }
        finally
        {
            NetTrade.OnEvent = oldEvent;
            ((IDictionary)typeof(NetHost).GetField("Handles", Hidden).GetValue(null)).Remove(native);
            ((IDictionary)typeof(NetHost).GetField("ByHandle", Hidden).GetValue(null)).Remove(handle);
        }
    }
}

namespace Gameplay.Units
{
    public enum GroupDamageType { Any, ConventionalWeapon, Explosion, RoadKill }
}
