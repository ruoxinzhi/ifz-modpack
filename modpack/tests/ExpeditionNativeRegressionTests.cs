using System;
using System.Collections.Generic;
using System.Reflection;
using Gameplay.Units;
using Gameplay.Units.Characters;
using IFZ.ModPack;

public static class ExpeditionNativeRegressionTests
{
    private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Static;

    public static void Run(Action<string, bool, string> check)
    {
        string[] fields = { "_s", "_infection", "_subtractHp", "_woundReason", "_hqController",
            "_currentTile", "_currentDepth" };
        Dictionary<string, object> previous = new Dictionary<string, object>();
        foreach (string name in fields) previous[name] = Field(name).GetValue(null);
        FieldInfo session = typeof(NetPatches).GetField("_session", Private);
        FieldInfo hosting = typeof(NetPatches).GetField("_hosting", Private);
        object oldSession = session.GetValue(null), oldHosting = hosting.GetValue(null);
        float oldRoll = UnityEngine.Random.Value;
        try
        {
            session.SetValue(null, null);
            hosting.SetValue(null, false);
            UnityEngine.Random.Value = 0f;
            NativeWoundAndInfection(check);
            ConfiguredSeverity(check);
            LethalWound(check);
            FailedWound(check);
            PlayerOnly(check);
            InfectionDisabled(check);
            DeadMember(check);
            NativeHordeGuards(check);
        }
        finally
        {
            InfectionControl.Reset();
            ExpeditionControl.Reset();
            foreach (string name in fields) Field(name).SetValue(null, previous[name]);
            session.SetValue(null, oldSession);
            hosting.SetValue(null, oldHosting);
            UnityEngine.Random.Value = oldRoll;
        }
    }

    private static FieldInfo Field(string name)
    { return typeof(ExpeditionPatches).GetField(name, Private); }

    private static void Prepare(MethodInfo damage, bool infectionEnabled)
    {
        ExpeditionControl.Reset();
        InfectionControl.Reset();
        Field("_s").SetValue(null, new ExpeditionSection
        {
            InjuryChanceBase = 0.95f, InjuryChancePerStep = 0f,
            InjuryHpFraction = 0.15f, InfectionChanceOnInjury = 1f,
        });
        Field("_infection").SetValue(null, new InfectionSection { Enabled = infectionEnabled });
        Field("_subtractHp").SetValue(null, damage);
        // Production resolves the unattributed reason; an expedition mishap must not be
        // credited to an enemy kill.
        Field("_woundReason").SetValue(null, SubtractionHpReason.None);
        Field("_hqController").SetValue(null, null);
    }

    private static MethodInfo NativeDamage
    { get { return typeof(Health).GetMethod("SubtractHp", BindingFlags.Public | BindingFlags.Instance); } }

    private static void NativeWoundAndInfection(Action<string, bool, string> check)
    {
        Prepare(NativeDamage, true);
        Character player = new Character("Player");
        ExpeditionPatches.ScavengeFinishedPostfix(new Tile(player));
        InfectionCase infection = InfectionControl.Get(player.Health);
        check("Expedition native damage: a completed sweep subtracts HP and records its injury and infection",
            Math.Abs(player.Health.Hp - 85f) < 0.001f
                && player.Health.HealthSubtractedCalls == 1
                && player.Health.LastDeathReason == SubtractionHpReason.None
                && player.Health.DeathCallbacks == 0
                && ExpeditionControl.SweepsFinished == 1 && ExpeditionControl.Injuries == 1
                && ExpeditionControl.Infections == 1 && infection != null
                && object.ReferenceEquals(infection.Character, player),
            "hp=" + player.Health.Hp + " nativeCalls=" + player.Health.HealthSubtractedCalls
                + " injuries=" + ExpeditionControl.Injuries + " infections=" + ExpeditionControl.Infections);
    }

    private static void ConfiguredSeverity(Action<string, bool, string> check)
    {
        Prepare(NativeDamage, true);
        Field("_infection").SetValue(null, new InfectionSection { Enabled = true, SeverityPerBite = 0.4f });
        Character configured = new Character("Player");
        ExpeditionPatches.ScavengeFinishedPostfix(new Tile(configured));
        InfectionCase infection = InfectionControl.Get(configured.Health);
        float severity = infection == null ? 0f : infection.Severity;

        Prepare(NativeDamage, true);
        Field("_infection").SetValue(null, new InfectionSection { Enabled = true, SeverityPerBite = 0f });
        Character zero = new Character("Player");
        ExpeditionPatches.ScavengeFinishedPostfix(new Tile(zero));
        bool zeroBlocked = InfectionControl.Get(zero.Health) == null && ExpeditionControl.Infections == 0;

        check("Expedition native damage: the infection follows the configured bite severity",
            Math.Abs(severity - 0.4f) < 0.001f && zeroBlocked,
            "severity=" + severity + " zeroBlocked=" + zeroBlocked);
    }

    private static void LethalWound(Action<string, bool, string> check)
    {
        Prepare(NativeDamage, true);
        Character player = new Character("Player");
        player.Health.SetHp(10f);
        ExpeditionPatches.ScavengeFinishedPostfix(new Tile(player));
        check("Expedition native damage: a lethal wound invokes native death once without infecting the dead",
            player.Health.Hp == 0f && player.Health.HealthSubtractedCalls == 1
                && player.Health.DeathCallbacks == 1 && player.Health.DeathFlag
                && ExpeditionControl.Injuries == 1
                && ExpeditionControl.Infections == 0 && InfectionControl.Count == 0,
            "hp=" + player.Health.Hp + " deaths=" + player.Health.DeathCallbacks
                + " injuries=" + ExpeditionControl.Injuries + " infections=" + ExpeditionControl.Infections);
    }

    private static void FailedWound(Action<string, bool, string> check)
    {
        Prepare(typeof(FailingHealth).GetMethod("SubtractHp"), true);
        FailingHealth health = new FailingHealth();
        ExpeditionPatches.ScavengeFinishedPostfix(new Tile(new Member(health, "Player")));
        bool invocationFailed = health.Attempts == 1 && health.Hp == 100f
            && ExpeditionControl.SweepsFinished == 1 && ExpeditionControl.Injuries == 0
            && ExpeditionControl.Infections == 0 && InfectionControl.Count == 0;

        Prepare(null, true);
        Character player = new Character("Player");
        ExpeditionPatches.ScavengeFinishedPostfix(new Tile(player));
        check("Expedition native damage: failed or unavailable damage cannot report an injury or infection",
            invocationFailed && player.Health.Hp == 100f && player.Health.HealthSubtractedCalls == 0
                && ExpeditionControl.Injuries == 0 && ExpeditionControl.Infections == 0
                && InfectionControl.Count == 0,
            "attempts=" + health.Attempts + " failureRetained=" + invocationFailed
                + " unboundHp=" + player.Health.Hp + " injuries=" + ExpeditionControl.Injuries);
    }

    private static void PlayerOnly(Action<string, bool, string> check)
    {
        Prepare(NativeDamage, true);
        Character player = new Character("Player"), npc = new Character("Bandits");
        ExpeditionPatches.ScavengeFinishedPostfix(new Tile(npc, player));
        check("Expedition native damage: NPC occupants do not receive player expedition wounds or infection",
            player.Health.Hp == 85f && npc.Health.Hp == 100f
                && npc.Health.HealthSubtractedCalls == 0 && InfectionControl.Get(npc.Health) == null
                && ExpeditionControl.Injuries == 1 && ExpeditionControl.Infections == 1,
            "playerHp=" + player.Health.Hp + " npcHp=" + npc.Health.Hp
                + " injuries=" + ExpeditionControl.Injuries + " infections=" + ExpeditionControl.Infections);
    }

    private static void InfectionDisabled(Action<string, bool, string> check)
    {
        Prepare(NativeDamage, false);
        Character player = new Character("Player");
        ExpeditionPatches.ScavengeFinishedPostfix(new Tile(player));
        check("Expedition native damage: disabling infection preserves actual wounds without adding cases",
            player.Health.Hp == 85f && player.Health.HealthSubtractedCalls == 1
                && ExpeditionControl.Injuries == 1 && ExpeditionControl.Infections == 0
                && InfectionControl.Count == 0,
            "hp=" + player.Health.Hp + " injuries=" + ExpeditionControl.Injuries
                + " infections=" + ExpeditionControl.Infections);
    }

    private static void DeadMember(Action<string, bool, string> check)
    {
        Prepare(NativeDamage, true);
        Character player = new Character("Player");
        player.Health.SetHp(0f);
        ExpeditionPatches.ScavengeFinishedPostfix(new Tile(player));
        check("Expedition native damage: an already dead occupant does not become a new injury or infection",
            player.Health.Hp == 0f && player.Health.HealthSubtractedCalls == 0
                && player.Health.DeathCallbacks == 0 && ExpeditionControl.Injuries == 0
                && ExpeditionControl.Infections == 0 && InfectionControl.Count == 0,
            "nativeCalls=" + player.Health.HealthSubtractedCalls + " injuries=" + ExpeditionControl.Injuries
                + " infections=" + ExpeditionControl.Infections);
    }

    private sealed class Tile
    {
        public List<object> CharactersInside { get; private set; }
        public Tile(params object[] members) { CharactersInside = new List<object>(members); }
    }

    private sealed class GateTile
    {
        public bool Enemies;
        public float LastSpawnedHordeTime;
        public bool ArePlayerEnemiesInside(bool checkVisibility) { return Enemies; }
    }

    private sealed class Member
    {
        public object Health { get; private set; }
        public string Fraction { get; private set; }
        public Member(object health, string fraction) { Health = health; Fraction = fraction; }
    }

    private sealed class FailingHealth
    {
        public float Hp { get { return 100f; } }
        public float MaxHp { get { return 100f; } }
        public int Attempts;
        public void SubtractHp(float amount, SubtractionHpReason reason,
            object damageWeapon = null, bool shouldInvokeOnDeath = true)
        { Attempts++; throw new InvalidOperationException("damage refused"); }
    }

    private static void NativeHordeGuards(Action<string, bool, string> check)
    {
        FieldInfo section = Field("_s");
        FieldInfo tile = Field("_currentTile");
        FieldInfo depth = Field("_currentDepth");
        object oldSection = section.GetValue(null), oldTile = tile.GetValue(null), oldDepth = depth.GetValue(null);
        float oldNow = Controllers.Time.TimeController.GameplayTime;
        try
        {
            ExpeditionControl.Reset();
            section.SetValue(null, new ExpeditionSection());
            var gate = new GateTile();
            tile.SetValue(null, gate);
            depth.SetValue(null, 4f);
            Controllers.Time.TimeController.GameplayTime = 1000f;
            UnityEngine.Random.Value = 0f;

            bool blockedByEnemies = false;
            gate.Enemies = true;
            ExpeditionPatches.SpawnHordePostfix(ref blockedByEnemies);
            bool enemiesGuarded = !blockedByEnemies && ExpeditionControl.HordesForced == 0;

            bool blockedByCooldown = false;
            gate.Enemies = false;
            gate.LastSpawnedHordeTime = 1000f - GameBridge.HourSeconds * 10f;
            ExpeditionPatches.SpawnHordePostfix(ref blockedByCooldown);
            bool cooldownGuarded = !blockedByCooldown && ExpeditionControl.HordesForced == 0;

            bool forcedAfterGates = false;
            gate.LastSpawnedHordeTime = 1000f - GameBridge.HourSeconds * 25f;
            ExpeditionPatches.SpawnHordePostfix(ref forcedAfterGates);
            check("Expedition extra horde still obeys occupied-tile and 24-hour guards",
                enemiesGuarded && cooldownGuarded && forcedAfterGates
                    && ExpeditionControl.HordesForced == 1,
                "enemies=" + enemiesGuarded + " cooldown=" + cooldownGuarded
                    + " forced=" + forcedAfterGates + " count=" + ExpeditionControl.HordesForced);
        }
        finally
        {
            ExpeditionControl.Reset();
            section.SetValue(null, oldSection);
            tile.SetValue(null, oldTile);
            depth.SetValue(null, oldDepth);
            Controllers.Time.TimeController.GameplayTime = oldNow;
        }
    }
}
