using System;
using System.Collections.Generic;
using System.Reflection;
using IFZ.ModPack;
using UnityEngine;

internal static class FunctionalGameplayAuditRegressionTests
{
    private const BindingFlags Hidden = BindingFlags.NonPublic | BindingFlags.Static;

    private sealed class Fighter
    {
        public object Weapon { get; set; }
    }

    private sealed class Target
    {
        public Vector3 Position { get; set; }
    }

    private sealed class FightHandler
    {
        private readonly Fighter _character;
        public object LastUsedWeapon { get; set; }
        public object CloseWeapon;
        public FightHandler(Fighter character) { _character = character; }
        private object SelectWeaponToUseByReach(Vector3 targetPosition, object weapon = null)
        {
            return targetPosition.x < 10f && CloseWeapon != null
                ? CloseWeapon : weapon ?? _character.Weapon;
        }
    }

    private enum DeathReason { Enemy }
    private sealed class MineHealth
    {
        public float Hp { get; private set; }
        public int Hits;
        public Action Died;
        public MineHealth(float hp) { Hp = hp; }
        public void SubtractHp(float damage, DeathReason reason, object weapon, bool invokeDeath)
        {
            Hits++; Hp = Math.Max(0f, Hp - damage);
            if (Hp == 0f && invokeDeath && Died != null) Died();
        }
    }

    private sealed class MinePerson
    {
        public MineHealth Health { get; private set; }
        public MinePerson(float hp) { Health = new MineHealth(hp); }
    }

    private sealed class MineGroup
    {
        public readonly List<MinePerson> People = new List<MinePerson>();
        public IReadOnlyList<MinePerson> Characters { get { return People; } }
        public Vector3 Position { get; set; }
        public MineAffiliations AffiliationProvider { get; } = new MineAffiliations();
    }
    private enum MineFraction { Player, Infected }
    private enum MineAffiliation { Hostile }
    private sealed class MineAffiliations
    { public MineAffiliation Get(MineFraction fraction) { return MineAffiliation.Hostile; } }

    private sealed class MineGroups
    {
        public readonly List<MineGroup> Active = new List<MineGroup>();
        public IReadOnlyList<MineGroup> Groups { get { return Active; } }
    }

    private sealed class TacticalGroup
    {
        public Vector3 Position { get; set; }
        public bool Empty;
        public bool IsEmpty() { return Empty; }
    }
    private sealed class TacticalCollision { public float Radius { get; set; } }
    private sealed class TacticalFighter
    {
        public bool IsSoldier { get; set; }
        public TacticalFighter LastAttackedBy { get; set; }
        public TacticalGroup IGroup { get; set; }
        public Vector3 Position { get; set; }
        public MineHealth Health { get; set; }
        public TacticalCollision CollisionDetector { get; set; }
        public readonly HashSet<TacticalGroup> VisibleByGroups = new HashSet<TacticalGroup>();
        public readonly HashSet<TacticalGroup> Threats = new HashSet<TacticalGroup>();
        public bool IsAThreat(TacticalGroup group) { return Threats.Contains(group); }
    }

    private sealed class NativeSelector
    {
        private readonly TacticalFighter _character;
        private readonly TacticalFighter _targetCharacter;
        public bool AttackAllowed = true;
        public NativeSelector(TacticalFighter owner, TacticalFighter selected)
        { _character = owner; _targetCharacter = selected; }
        private bool CanAttack(TacticalFighter target) { return AttackAllowed; }
    }

    public static void Run(Action<string, bool, string> check)
    {
        var saved = new Dictionary<FieldInfo, object>();
        Save(saved, typeof(WeatherPatches), "_s", new WeatherSection { MisfireChance = 1f });
        Save(saved, typeof(WeatherPatches), "_applied", true);
        Save(saved, typeof(WeatherPatches), "_misfires", 0);
        Save(saved, typeof(EnvironmentModel), "_current", new EnvSnapshot { Valid = true, Snowing = true, Cold = 1f });
        Save(saved, typeof(NetPatches), "_hosting", true);
        float random = UnityEngine.Random.Value;
        try
        {
            UnityEngine.Random.Value = 0f;
            var melee = new Gameplay.Units.Equipment.Weapon { IsMelee = true };
            var gun = new Gameplay.Units.Equipment.Weapon { IsMelee = false };
            var fighter = new Fighter { Weapon = melee };
            var handler = new FightHandler(fighter);
            check("Gameplay audit: a blizzard never jams an unknown or absent weapon",
                Misfire(null, null, null, null), "unknown attacks retain the native decision");
            check("Gameplay audit: a first melee attack is allowed before LastUsedWeapon exists",
                Misfire(handler, null, null, null), "fresh infected and melee survivors can attack");
            fighter.Weapon = gun;
            check("Gameplay audit: a first actual firearm attack can still jam in a blizzard",
                !Misfire(handler, null, null, null), "a missing attack history does not exempt a known gun");
            handler.LastUsedWeapon = gun; fighter.Weapon = melee;
            check("Gameplay audit: switching from a gun to melee does not reuse the previous firearm",
                Misfire(handler, null, null, null), "the equipped weapon replaces stale shot history");
            check("Gameplay audit: an explicit firearm is classified independently of the equipped melee weapon",
                !Misfire(handler, gun, null, null), "ground attacks retain their explicit weapon");
            check("Gameplay audit: an explicit melee weapon is never jammed",
                Misfire(handler, melee, null, null), "explicit native weapon remains authoritative");
            fighter.Weapon = gun; handler.LastUsedWeapon = gun; handler.CloseWeapon = melee;
            check("Gameplay audit: native close-range weapon selection keeps a rifle carrier's melee attack working",
                Misfire(handler, null, new Target { Position = new Vector3(2f, 0f, 0f) }, null),
                "the next attack uses the native reach-selected melee weapon");
            check("Gameplay audit: the same carrier's distant firearm attack still receives the blizzard roll",
                !Misfire(handler, null, new Target { Position = new Vector3(100f, 0f, 0f) }, null),
                "native selection of a distant firearm can jam");
            check("Gameplay audit: an explicit target position takes precedence during native weapon selection",
                Misfire(handler, null, new Target { Position = new Vector3(100f, 0f, 0f) }, new Vector3(2f, 0f, 0f)),
                "the override point selects melee even when the target's current position is distant");
        }
        finally
        {
            UnityEngine.Random.Value = random;
            foreach (var entry in saved) entry.Key.SetValue(null, entry.Value);
        }
        MineDamage(check);
        ReturnFire(check);
        WorkerFlee(check);
        FinishWounded(check);
    }

    private sealed class SquadHealth
    {
        public float Average;
        public float GetAverageHp() { return Average; }
        public float GetAverageMaxHp() { return 100f; }
    }

    private static void FinishWounded(Action<string, bool, string> check)
    {
        var saved = new Dictionary<FieldInfo, object>();
        var config = new NpcAiSection { Enabled = true, FinishWounded = true };
        Save(saved, typeof(NpcAiPatches), "_s", config);
        Save(saved, typeof(NetPatches), "_hosting", true);
        try
        {
            float Score(object target, float score = 2f)
            {
                NpcAiPatches.AppetitePostfix(null, new object[] { target, false }, ref score);
                return score;
            }
            var wounded = new SquadHealth { Average = 25f };
            float person = Score(new { Health = new { Hp = 25f, MaxHp = 100f } });
            float group = Score(wounded);
            check("NPC targeting: a wounded squad receives the same focus as an equally injured character",
                person > 2f && group == person, "squad=" + group + " person=" + person);
            check("NPC targeting: unknown health, empty or healthy groups and untargetable enemies keep native scores",
                Score(new { Health = new { MaxHp = 100f } }) == 2f && Score(new SquadHealth { Average = float.NaN }) == 2f
                && Score(new SquadHealth { Average = 100f }) == 2f && Score(wounded, float.MinValue) == float.MinValue,
                "an unreadable balance is not a critically wounded target");
            config.FinishWounded = false;
            check("NPC targeting: disabling focus keeps the original squad score", Score(wounded) == 2f, "disabled");
        }
        finally { foreach (var entry in saved) entry.Key.SetValue(null, entry.Value); }
    }

    private static void WorkerFlee(Action<string, bool, string> check)
    {
        var saved = new Dictionary<FieldInfo, object>();
        Save(saved, typeof(NpcAiPatches), "_s", new NpcAiSection { ThreatGradedFlee = true, CloseThreatRadiusFactor = 3f });
        Save(saved, typeof(NetPatches), "_hosting", true);
        FieldInfo threat = typeof(NpcAiPatches).GetField("_isThreat", Hidden);
        if (threat != null) { saved[threat] = threat.GetValue(null); threat.SetValue(null, typeof(TacticalFighter).GetMethod("IsAThreat")); }
        try
        {
            var worker = new TacticalFighter { CollisionDetector = new TacticalCollision { Radius = 10f } };
            var neutral = new TacticalGroup { Position = new Vector3(1f, 0f, 0f) };
            var hostile = new TacticalGroup { Position = new Vector3(40f, 0f, 0f) };
            worker.VisibleByGroups.Add(neutral); worker.VisibleByGroups.Add(hostile); worker.Threats.Add(hostile);
            bool flee = true; NpcAiPatches.VisiblePostfix(worker, ref flee);
            check("Gameplay audit: a nearby neutral group does not make a worker flee a distant actual threat",
                !flee, "native IsAThreat filters visible groups before distance grading");
            hostile.Position = new Vector3(20f, 0f, 0f); flee = true; NpcAiPatches.VisiblePostfix(worker, ref flee);
            check("Gameplay audit: a worker still flees a nearby nonempty hostile group",
                flee, "the existing close-threat radius remains effective");
            hostile.Position = new Vector3(40f, 0f, 0f); neutral.Empty = true; worker.Threats.Add(neutral);
            flee = true; NpcAiPatches.VisiblePostfix(worker, ref flee);
            check("Gameplay audit: an empty hostile group awaiting cleanup cannot trigger worker retreat",
                !flee, "native nonempty eligibility is preserved");
            worker.VisibleByGroups.Remove(neutral);
            if (threat != null) threat.SetValue(null, null);
            flee = true; NpcAiPatches.VisiblePostfix(worker, ref flee);
            check("Gameplay audit: unavailable native threat eligibility preserves the vanilla worker retreat",
                flee, "unknown enemy eligibility cannot suppress a native safety decision");
            flee = false; NpcAiPatches.VisiblePostfix(worker, ref flee);
            check("Gameplay audit: distance grading never invents a threat after native visibility refused it",
                !flee, "the hook only narrows an existing native flee answer");
        }
        finally { foreach (var field in saved) field.Key.SetValue(null, field.Value); }
    }

    private static void ReturnFire(Action<string, bool, string> check)
    {
        var saved = new Dictionary<FieldInfo, object>();
        foreach (FieldInfo field in typeof(NpcAiPatches).GetFields(Hidden))
            if (!field.IsLiteral && !field.IsInitOnly) saved[field] = field.GetValue(null);
        Save(saved, typeof(NetPatches), "_hosting", true);
        try
        {
            var settings = new NpcAiSection { Enabled = true, ReturnFire = true, ReturnFireDistanceTolerance = 0.15f };
            var current = new TacticalFighter { Position = new Vector3(10f, 0f, 0f) };
            var attacker = new TacticalFighter { Position = new Vector3(11f, 0f, 0f),
                IGroup = new TacticalGroup(), Health = new MineHealth(100f) };
            var self = new TacticalFighter { IsSoldier = true, LastAttackedBy = attacker, Health = new MineHealth(100f) };
            self.Threats.Add(attacker.IGroup);
            var selector = new NativeSelector(self, current);
            SetNpc("_s", settings);
            SetNpc("_characterField", typeof(NativeSelector).GetField("_character", BindingFlags.Instance | BindingFlags.NonPublic));
            SetNpc("_opponentField", typeof(NativeSelector).GetField("_targetCharacter", BindingFlags.Instance | BindingFlags.NonPublic));
            SetNpc("_getPosition", typeof(TacticalFighter).GetProperty("Position").GetGetMethod());
            SetNpc("_canAttack", typeof(NativeSelector).GetMethod("CanAttack", BindingFlags.Instance | BindingFlags.NonPublic));
            SetNpc("_isThreat", typeof(TacticalFighter).GetMethod("IsAThreat"));
            object picked = current; NpcAiPatches.SelectTargetPostfix(selector, ref picked);
            check("Gameplay audit: return-fire chooses the real last attacker within the native attack constraints",
                ReferenceEquals(picked, attacker), "the selector's current target is not the attacker record");
            selector.AttackAllowed = false; picked = current; NpcAiPatches.SelectTargetPostfix(selector, ref picked);
            check("Gameplay audit: return-fire cannot bypass native range and shot-blocking checks",
                ReferenceEquals(picked, current), "native CanAttack refusal preserves the original target");
            selector.AttackAllowed = true; self.Threats.Clear(); picked = current;
            NpcAiPatches.SelectTargetPostfix(selector, ref picked);
            check("Gameplay audit: return-fire preserves peace and visibility decisions from native IsAThreat",
                ReferenceEquals(picked, current), "a former attacker is not automatically still an enemy");
            self.Threats.Add(attacker.IGroup); attacker.Health = new MineHealth(0f); picked = current;
            NpcAiPatches.SelectTargetPostfix(selector, ref picked);
            check("Gameplay audit: return-fire never chooses a dead attacker awaiting native cleanup",
                ReferenceEquals(picked, current), "a living object reference is insufficient when HP is zero");
            attacker.Health = new MineHealth(100f); settings.ReturnFire = false; picked = current;
            NpcAiPatches.SelectTargetPostfix(selector, ref picked);
            check("Gameplay audit: disabling return-fire preserves the native target selection",
                ReferenceEquals(picked, current), "the feature switch stops the override");
            settings.ReturnFire = true; self.IsSoldier = false; picked = current;
            NpcAiPatches.SelectTargetPostfix(selector, ref picked);
            check("Gameplay audit: soldier return-fire does not retarget civilian workers",
                ReferenceEquals(picked, current), "the documented soldier rule leaves workers alone");
            self.IsSoldier = true; self.LastAttackedBy = null; picked = current;
            NpcAiPatches.SelectTargetPostfix(selector, ref picked);
            check("Gameplay audit: no valid last attacker leaves the native target intact",
                ReferenceEquals(picked, current), "ordinary nearest-enemy selection still works");
            self.LastAttackedBy = attacker; attacker.Position = new Vector3(12f, 0f, 0f); picked = current;
            NpcAiPatches.SelectTargetPostfix(selector, ref picked);
            check("Gameplay audit: return-fire leaves a meaningfully closer native target selected",
                ReferenceEquals(picked, current), "a target outside the 15 percent tolerance does not win");
            attacker.Position = new Vector3(11f, 0f, 0f); self.Health = new MineHealth(0f); picked = current;
            NpcAiPatches.SelectTargetPostfix(selector, ref picked);
            check("Gameplay audit: a dead soldier awaiting cleanup cannot retarget",
                ReferenceEquals(picked, current), "zero-HP owners retain the native selection");
        }
        finally { foreach (var field in saved) field.Key.SetValue(null, field.Value); }
    }

    private static void SetNpc(string name, object value)
    {
        FieldInfo field = typeof(NpcAiPatches).GetField(name, Hidden);
        if (field != null) field.SetValue(null, value);
    }

    private static void MineDamage(Action<string, bool, string> check)
    {
        const string nativeName = "Gameplay.Units.Enemy.GroupsController";
        ReflectionUtil.FindType(nativeName);
        var types = (Dictionary<string, Type>)typeof(ReflectionUtil).GetField("Resolved", Hidden).GetValue(null);
        Type oldType = types[nativeName];
        var resolved = (Dictionary<Type, object>)typeof(GameBridge).GetField("Resolved", Hidden).GetValue(null);
        var resolvedAt = (Dictionary<Type, float>)typeof(GameBridge).GetField("ResolvedAt", Hidden).GetValue(null);
        object oldController; float oldAt;
        bool hadController = resolved.TryGetValue(typeof(MineGroups), out oldController);
        bool hadAt = resolvedAt.TryGetValue(typeof(MineGroups), out oldAt);
        var fields = new Dictionary<FieldInfo, object>();
        foreach (FieldInfo field in typeof(MinefieldPatches).GetFields(Hidden))
            if (!field.IsLiteral && !field.IsInitOnly) fields[field] = field.GetValue(null);
        foreach (FieldInfo field in typeof(MinefieldControl).GetFields(Hidden | BindingFlags.Public))
            if (!field.IsLiteral && !field.IsInitOnly) fields[field] = field.GetValue(null);
        var priorMines = new List<Mine>(MinefieldControl.Mines);
        try
        {
            var groups = new MineGroups();
            var first = new MineGroup { Position = new Vector3(0f, 0f, 0f) };
            var second = new MineGroup { Position = new Vector3(1f, 0f, 0f) };
            var outside = new MineGroup { Position = new Vector3(100f, 0f, 0f) };
            groups.Active.Add(first); groups.Active.Add(second); groups.Active.Add(outside);
            var a = new MinePerson(40f); var b = new MinePerson(40f); var c = new MinePerson(40f);
            var distant = new MinePerson(40f);
            first.People.Add(a); first.People.Add(b); second.People.Add(c); outside.People.Add(distant);
            a.Health.Died = () => first.People.Remove(a);
            b.Health.Died = () => { first.People.Remove(b); groups.Active.Remove(first); };
            c.Health.Died = () => { second.People.Remove(c); groups.Active.Remove(second); };
            types[nativeName] = typeof(MineGroups);
            resolved[typeof(MineGroups)] = groups; resolvedAt[typeof(MineGroups)] = Time.unscaledTime;
            SetMine("_groupsProp", typeof(MineGroups).GetProperty("Groups"));
            SetMine("_positionProp", typeof(MineGroup).GetProperty("Position"));
            SetMine("_isEmpty", null);
            SetMine("_charactersProp", typeof(MineGroup).GetProperty("Characters"));
            SetMine("_affiliationProp", typeof(MineGroup).GetProperty("AffiliationProvider"));
            SetMine("_getAffiliation", typeof(MineAffiliations).GetMethod("Get"));
            SetMine("_playerFraction", MineFraction.Player);
            SetMine("_affiliationArgs", new object[] { MineFraction.Player });
            SetMine("_healthProp", typeof(MinePerson).GetProperty("Health"));
            SetMine("_hpProp", typeof(MineHealth).GetProperty("Hp"));
            SetMine("_subtractHp", typeof(MineHealth).GetMethod("SubtractHp"));
            SetMine("_enemyReason", DeathReason.Enemy);
            MethodInfo detonate = typeof(MinefieldPatches).GetMethod("DetonateAt", Hidden);
            MinefieldControl.Mines.Clear();
            MinefieldControl.Mines.Add(new Mine { Id = 100, Radius = 5f, Damage = 90f });
            MinefieldControl.EnemiesInRadius = (center, radius) => new List<object> { first, second };
            MinefieldControl.Detonate = mine => (int)detonate.Invoke(null, new object[] { mine });
            int priorKills = MinefieldControl.Kills, priorBlasts = MinefieldControl.Detonations;
            int blasts = MinefieldControl.Tick(10f);
            check("Gameplay audit: one mine damages every original member when native deaths remove members synchronously",
                a.Health.Hp == 0f && b.Health.Hp == 0f && a.Health.Hits == 1 && b.Health.Hits == 1,
                "same-group hit counts=" + a.Health.Hits + "/" + b.Health.Hits);
            check("Gameplay audit: a mine continues across groups that retire during the same explosion",
                c.Health.Hp == 0f && c.Health.Hits == 1 && !groups.Active.Contains(first) && !groups.Active.Contains(second),
                "second-group hits=" + c.Health.Hits + " remaining groups=" + groups.Active.Count);
            check("Gameplay audit: mine deaths are counted once and targets outside the existing group radius stay untouched",
                blasts == 1 && MinefieldControl.Mines.Count == 0 && MinefieldControl.Kills == priorKills + 3
                    && MinefieldControl.Detonations == priorBlasts + 1 && distant.Health.Hits == 0,
                "kills=" + (MinefieldControl.Kills - priorKills) + " outside hits=" + distant.Health.Hits);
        }
        finally
        {
            types[nativeName] = oldType;
            if (hadController) resolved[typeof(MineGroups)] = oldController; else resolved.Remove(typeof(MineGroups));
            if (hadAt) resolvedAt[typeof(MineGroups)] = oldAt; else resolvedAt.Remove(typeof(MineGroups));
            foreach (var field in fields) field.Key.SetValue(null, field.Value);
            MinefieldControl.Mines.Clear(); MinefieldControl.Mines.AddRange(priorMines);
        }
    }

    private static void SetMine(string name, object value)
    { typeof(MinefieldPatches).GetField(name, Hidden).SetValue(null, value); }

    private static bool Misfire(object handler, object weapon, object target, Vector3? targetPosition)
    {
        MethodInfo method = typeof(WeatherPatches).GetMethod("MisfirePrefix");
        object[] arguments = method.GetParameters().Length == 2
            ? new[] { handler, weapon } : new object[] { handler, weapon, target, targetPosition };
        return (bool)method.Invoke(null, arguments);
    }

    private static void Save(Dictionary<FieldInfo, object> saved, Type type, string name, object value)
    {
        FieldInfo field = type.GetField(name, Hidden);
        saved[field] = field.GetValue(null); field.SetValue(null, value);
    }
}
