using System;
using System.Collections.Generic;
using System.Reflection;
using IFZ.ModPack;
using UnityEngine;

/// <summary>
/// Regression tests for the 2027-01-02 audit fixes: stress and last stand settle on the HP a
/// soldier really lost, a reloading soldier may still fight with the weapon the native attack
/// would pick, the combat sidecar survives a save/load round trip, and telemetry scrubs the
/// credential shapes a bare token= rule misses.
/// </summary>
internal static class CombatSettleRegressionTests
{
    public static void Run(Action<string, bool, string> check)
    {
        VeterancySettle(check);
        LastStandSettle(check);
        MeleeDuringReload(check);
        CombatPersistence(check);
        ScrubSecrets(check);
    }

    // ---------------------------------------------------------------- shared fixtures

    public sealed class Gun
    {
        public bool IsExplosive;
        public object ResourceType = new object();
    }

    public sealed class Armor
    {
        public bool Blocks = true;
        public float Wear;
    }

    public sealed class Squad
    {
        public readonly List<Soldier> Members = new List<Soldier>();
        public bool Allow = true;
        public bool CanReceiveDamage(Gameplay.Units.GroupDamageType damageType, object weaponId) { return Allow; }
    }

    /// <summary>The native ReceiveDamage order: group gate, protector, armour, then SubtractHp.</summary>
    public sealed class Soldier
    {
        public string Fraction { get; set; }
        public Gameplay.Units.Health Health = new Gameplay.Units.Health();
        public Armor Gear = new Armor();
        public Squad Group;
        public Squad IGroup { get { return Group; } }
        public bool IsInGroup { get { return Group != null; } }

        public bool ReceiveDamage(Gun weapon, float dmg, Gameplay.Units.SubtractionHpReason reason,
                                  object applier, Gameplay.Units.GroupDamageType damageType)
        {
            object[] args = new object[] { weapon, dmg, reason, applier, damageType };
            object[] stressState;
            VeterancyPatches.ReceiveDamagePrefix(this, ref dmg, out stressState, weapon, args);
            object[] standState;
            CombatPatches.ReceiveDamagePrefix(this, ref dmg, weapon, reason, out standState, args);
            bool result = Native(weapon, dmg, reason, applier, damageType);
            CombatPatches.ReceiveDamageFinalizer(this, standState);
            VeterancyPatches.ReceiveDamageFinalizer(this, stressState);
            return result;
        }

        public bool Hit(Gun weapon, float damage)
        {
            return ReceiveDamage(weapon, damage, Gameplay.Units.SubtractionHpReason.Enemy, null,
                Gameplay.Units.GroupDamageType.ConventionalWeapon);
        }

        private bool Native(Gun weapon, float dmg, Gameplay.Units.SubtractionHpReason reason,
                            object applier, Gameplay.Units.GroupDamageType damageType)
        {
            if (IGroup != null && !IGroup.CanReceiveDamage(damageType, weapon == null ? null : weapon.ResourceType))
                return false;
            Soldier protector;
            if (IsProtected(weapon, out protector)
                && protector.ReceiveDamage(weapon, dmg, reason, applier, damageType)) return true;
            if (weapon != null && CanProtectFrom(weapon)) { Protect(dmg); return false; }
            Health.SubtractHp(dmg, reason, weapon);
            return true;
        }

        public bool IsProtected(Gun weapon, out Soldier protector)
        {
            protector = null;
            if (!IsInGroup) return false;
            if (Group.Members.Count >= 2 && ReferenceEquals(Group.Members[0], this)
                && (weapon == null || !weapon.IsExplosive))
            {
                protector = Group.Members[1];
                return true;
            }
            return false;
        }

        public bool CanProtectFrom(Gun weapon) { return weapon != null && Gear != null && Gear.Blocks; }
        public void Protect(float damage) { Gear.Wear += damage; }
    }

    public sealed class Roster
    {
        public List<object> Citizens = new List<object>();
    }

    private static float StressOf(Gameplay.Units.Health health)
    {
        VeteranState state = VeterancyControl.Get(health);
        return state == null ? 0f : state.Stress;
    }

    // ---------------------------------------------------------------- veterancy stress

    private static void VeterancySettle(Action<string, bool, string> check)
    {
        CombatPatches.RemoveAll();
        VeterancyPatches.RemoveAll();
        VeterancyControl.Reset();
        VeterancyPatches.Apply(new ModPackConfig { Enabled = true, Veterancy = new VeterancySection() });
        try
        {
            if (!VeterancyPatches.Applied) throw new InvalidOperationException("veterancy layer is not armed");
            var gun = new Gun();

            var armoured = new Soldier { Fraction = "Player" };
            armoured.Hit(gun, 30f);
            bool blocked = Math.Abs(armoured.Health.Hp - 100f) < 0.001f
                && Math.Abs(armoured.Gear.Wear - 30f) < 0.001f && StressOf(armoured.Health) == 0f;

            var gated = new Soldier { Fraction = "Player", Gear = null };
            var gateSquad = new Squad { Allow = false };
            gateSquad.Members.Add(gated);
            gated.Group = gateSquad;
            gated.Hit(gun, 30f);
            bool refused = Math.Abs(gated.Health.Hp - 100f) < 0.001f && StressOf(gated.Health) == 0f;

            var pair = new Squad();
            var leader = new Soldier { Fraction = "Player", Gear = null };
            var shield = new Soldier { Fraction = "Player", Gear = null };
            pair.Members.Add(leader);
            pair.Members.Add(shield);
            leader.Group = pair;
            shield.Group = pair;
            leader.Hit(gun, 30f);
            bool covered = Math.Abs(leader.Health.Hp - 100f) < 0.001f && StressOf(leader.Health) == 0f
                && Math.Abs(shield.Health.Hp - 70f) < 0.001f
                && Math.Abs(StressOf(shield.Health) - 13.5f) < 0.001f;

            var wounded = new Soldier { Fraction = "Player", Gear = null };
            wounded.Hit(gun, 30f);
            bool stressed = Math.Abs(wounded.Health.Hp - 70f) < 0.001f
                && Math.Abs(StressOf(wounded.Health) - 13.5f) < 0.001f;

            check("老兵压力：护甲格挡、编队拒绝和队友替挡都不计压力，只有真实掉血才计",
                blocked && refused && covered && stressed,
                "blocked=" + blocked + " refused=" + refused + " covered=" + covered + " stressed=" + stressed
                    + " leader=" + StressOf(leader.Health) + " shield=" + StressOf(shield.Health));
        }
        finally
        {
            VeterancyPatches.RemoveAll();
            VeterancyControl.Reset();
        }
    }

    // ---------------------------------------------------------------- last stand

    private static void LastStandSettle(Action<string, bool, string> check)
    {
        VeterancyPatches.RemoveAll();
        CombatPatches.RemoveAll();
        var config = new ModPackConfig
        {
            Enabled = true,
            Combat = new CombatSection { LastStand = true, CoverDamageReduction = 0f, LastStandCooldownHours = 8f }
        };
        CombatPatches.Apply(config);
        try
        {
            if (!CombatPatches.Applied) throw new InvalidOperationException("combat layer is not armed");
            float cooldown = config.Combat.LastStandCooldownHours * GameBridge.HourSeconds;
            var gun = new Gun();

            var soldier = new Soldier { Fraction = "Player" };
            soldier.Health.SetHp(20f);
            soldier.Hit(gun, 50f);                       // armour eats the whole blow
            bool refunded = Math.Abs(soldier.Health.Hp - 20f) < 0.001f && CombatPatches.Saves == 0
                && LastStand.TotalSaves == 0
                && LastStand.Remaining(soldier.Health, GameBridge.Now, cooldown) <= 0f;

            soldier.Gear = null;
            soldier.Hit(gun, 50f);                       // the same cooldown still saves the next blow
            bool landed = Math.Abs(soldier.Health.Hp - 1f) < 0.001f && CombatPatches.Saves == 1
                && LastStand.TotalSaves == 1
                && LastStand.Remaining(soldier.Health, GameBridge.Now, cooldown) > 0f;

            float third = 50f;
            object[] thirdState;
            CombatPatches.ReceiveDamagePrefix(soldier, ref third, gun,
                Gameplay.Units.SubtractionHpReason.Enemy, out thirdState);
            bool spent = Math.Abs(third - 50f) < 0.001f && thirdState == null;

            // A soldier already standing at 1 hp loses nothing when last stand zeroes the blow.
            // That is a save, not a block: the cooldown has to stay spent, otherwise 1 hp turns
            // into a permanent shield against every blow a full cooldown apart.
            var edge = new Soldier { Fraction = "Player", Gear = null };
            edge.Health.SetHp(1f);
            LastStand.Restore(edge.Health, GameBridge.Now - cooldown - 1f);
            int savesBefore = CombatPatches.Saves;
            edge.Hit(gun, 50f);
            bool edgeSaved = Math.Abs(edge.Health.Hp - 1f) < 0.001f && CombatPatches.Saves == savesBefore + 1
                && LastStand.Remaining(edge.Health, GameBridge.Now, cooldown) > 0f;

            float fourth = 50f;
            object[] fourthState;
            CombatPatches.ReceiveDamagePrefix(edge, ref fourth, gun,
                Gameplay.Units.SubtractionHpReason.Enemy, out fourthState);
            bool edgeSpent = Math.Abs(fourth - 50f) < 0.001f && fourthState == null;

            check("坚守：被护甲完全挡下的致命一击退还冷却，下一次真实致命伤仍然生效；1 血时由坚守清零的致命伤算救援并消耗冷却",
                refunded && landed && spent && edgeSaved && edgeSpent,
                "refunded=" + refunded + " landed=" + landed + " spent=" + spent
                    + " edgeSaved=" + edgeSaved + " edgeSpent=" + edgeSpent
                    + " hp=" + soldier.Health.Hp + " saves=" + CombatPatches.Saves);
        }
        finally { CombatPatches.RemoveAll(); }
    }

    // ---------------------------------------------------------------- reload gate

    private static void MeleeDuringReload(Action<string, bool, string> check)
    {
        CombatPatches.RemoveAll();
        var config = new ModPackConfig
        {
            Enabled = true,
            Combat = new CombatSection
            {
                ReloadPacing = true, MagazineShots = 3, ReloadSeconds = 30f,
                LastStand = false, CoverDamageReduction = 0f, AmbushHeadChanceMultiplier = 0f
            }
        };
        CombatPatches.Apply(config);
        try
        {
            if (!CombatPatches.Applied) throw new InvalidOperationException("combat layer is not armed");
            var character = new Gameplay.Units.Characters.Character("Player");
            var handler = new Gameplay.Units.Characters.CharacterFightHandler(character);
            var rifle = new Gameplay.Units.Equipment.Weapon { IsMelee = false };
            var knife = new Gameplay.Units.Equipment.Weapon { IsMelee = true };
            var target = new FakeCombatant { Position = new Vector3(10f, 0f, 0f) };

            for (int i = 0; i < 3; i++) CombatPatches.TryRemoveAmmoPostfix(handler, rifle);
            bool rangedBlocked = !CombatPatches.CanAttackThisFramePrefix(handler, target, rifle);

            handler.WeaponToUse = knife;
            bool selectedMelee = CombatPatches.CanAttackThisFramePrefix(handler, target);
            bool explicitMelee = CombatPatches.CanAttackThisFramePrefix(handler, target, knife);

            handler.WeaponToUse = rifle;
            bool selectedRifle = !CombatPatches.CanAttackThisFramePrefix(handler, target);

            handler.WeaponToUse = null;
            bool unknown = !CombatPatches.CanAttackThisFramePrefix(handler, target);

            check("装弹：原生按射程选出的近战武器不受弹匣封锁，枪械和未知武器仍然封锁",
                rangedBlocked && selectedMelee && explicitMelee && selectedRifle && unknown,
                "ranged=" + rangedBlocked + " melee=" + selectedMelee + " explicit=" + explicitMelee
                    + " selectedRifle=" + selectedRifle + " unknown=" + unknown);
        }
        finally { CombatPatches.RemoveAll(); }
    }

    // ---------------------------------------------------------------- sidecar round trip

    private static void CombatPersistence(Action<string, bool, string> check)
    {
        CombatPatches.RemoveAll();
        var config = new ModPackConfig
        {
            Enabled = true,
            Combat = new CombatSection
            {
                Bleeding = true, BleedSeconds = 45f, BleedDpsFraction = 0.05f, BleedMaxStacks = 3,
                Suppression = true, StaggerAttacks = 1,
                ReloadPacing = true, MagazineShots = 12, ReloadSeconds = 20f,
                LastStand = true, LastStandCooldownHours = 8f, CoverDamageReduction = 0f
            }
        };
        CombatPatches.Apply(config);
        var roster = new Roster();
        try
        {
            if (!CombatPatches.Applied) throw new InvalidOperationException("combat layer is not armed");
            float now = GameBridge.Now;
            float cooldown = config.Combat.LastStandCooldownHours * GameBridge.HourSeconds;

            var first = new Gameplay.Units.Characters.Character("Player") { Id = "soldier-1" };
            var firstHandler = new Gameplay.Units.Characters.CharacterFightHandler(first);
            first.FightModule = firstHandler;
            var second = new Gameplay.Units.Characters.Character("Player") { Id = "soldier-2" };
            var secondHandler = new Gameplay.Units.Characters.CharacterFightHandler(second);
            second.FightModule = secondHandler;
            roster.Citizens.Add(first);
            roster.Citizens.Add(second);
            GameBridge.CaptureCitizens(roster);

            var rifle = new Gameplay.Units.Equipment.Weapon { IsMelee = false };
            WoundSystem.Add(first.Health, 40f, 100f, config.Combat, now);
            Suppression.Stagger(first.Health, 2);
            for (int i = 0; i < 12; i++) CombatPatches.TryRemoveAmmoPostfix(firstHandler, rifle);
            LastStand.TryUse(first.Health, now, cooldown);
            for (int i = 0; i < 5; i++) CombatPatches.TryRemoveAmmoPostfix(secondHandler, rifle);

            CombatProgress data = CombatPatches.Capture(now);
            CombatProgressEntry firstEntry = null, secondEntry = null;
            foreach (CombatProgressEntry entry in data.People)
            {
                if (entry.Id == "soldier-1") firstEntry = entry;
                if (entry.Id == "soldier-2") secondEntry = entry;
            }
            bool captured = data.People.Count == 2 && firstEntry != null && secondEntry != null
                && firstEntry.WoundDps.Count == 1 && Math.Abs(firstEntry.WoundDps[0] - 2f) < 0.001f
                && firstEntry.Stagger == 2 && Math.Abs(firstEntry.ReloadRemaining - 20f) < 0.01f
                && firstEntry.LastStandRemaining > 0f
                && secondEntry.MagazineShots == 5 && secondEntry.ReloadRemaining <= 0f;

            CombatPatches.ResetSession();
            int shots;
            float until;
            ReloadPacing.Peek(firstHandler, out shots, out until);
            bool cleared = WoundSystem.Count == 0 && Suppression.Peek(first.Health) == 0
                && shots == 0 && until <= 0f
                && LastStand.Remaining(first.Health, now, cooldown) <= 0f;

            data.People.Add(new CombatProgressEntry { Id = "ghost" });
            var index = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "soldier-1", first }, { "soldier-2", second }
            };
            CombatPatches.Restore(data, index, now);

            int restoredShots, secondShots;
            float restoredUntil, secondUntil;
            ReloadPacing.Peek(firstHandler, out restoredShots, out restoredUntil);
            ReloadPacing.Peek(secondHandler, out secondShots, out secondUntil);
            bool restored = WoundSystem.Count == 1 && Suppression.Peek(first.Health) == 2
                && ReloadPacing.IsReloading(firstHandler, now)
                && Math.Abs(restoredUntil - (now + 20f)) < 0.01f
                && secondShots == 5 && secondUntil <= 0f
                && Math.Abs(LastStand.Remaining(first.Health, now, cooldown) - firstEntry.LastStandRemaining) < 0.01f;

            check("战斗状态存档：流血、压制、弹匣和坚守冷却在读档后按原样恢复，陌生 id 被忽略",
                captured && cleared && restored,
                "captured=" + captured + " cleared=" + cleared + " restored=" + restored
                    + " wounds=" + WoundSystem.Count + " stagger=" + Suppression.Peek(first.Health)
                    + " shots=" + secondShots + " reload=" + restoredUntil);
        }
        finally
        {
            GameBridge.ClearResolveCache();
            CombatPatches.RemoveAll();
        }
    }

    // ---------------------------------------------------------------- telemetry

    private static void ScrubSecrets(Action<string, bool, string> check)
    {
        string keys = Telemetry.Scrub("GET /api/room/ABC?access_token=9f8e7d6c5b4a&password=hunter2&api_key=abcdef123456");
        string header = Telemetry.Scrub("Authorization: Bearer 8f7e6d5c4b3a2918");
        string basic = Telemetry.Scrub("proxy replied with basic dXNlcjpwYXNzd29yZA==");
        string jwt = Telemetry.Scrub("session eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.dBjftJeZ4CVP expired");
        string prose = Telemetry.Scrub("author=bob exit code: 1 basic authentication failed passenger=3");

        check("遥测脱敏：带前后缀的键名、Authorization 头、Basic 凭据和 JWT 都被擦掉，普通诊断文本保留",
            keys.IndexOf("9f8e7d6c5b4a", StringComparison.Ordinal) < 0
                && keys.IndexOf("hunter2", StringComparison.Ordinal) < 0
                && keys.IndexOf("abcdef123456", StringComparison.Ordinal) < 0
                && keys.Contains("access_token=<redacted>") && keys.Contains("password=<redacted>")
                && keys.Contains("api_key=<redacted>")
                && header.IndexOf("8f7e6d5c4b3a2918", StringComparison.Ordinal) < 0
                && header.Contains("Authorization: <redacted>")
                && basic.IndexOf("dXNlcjpwYXNzd29yZA==", StringComparison.Ordinal) < 0
                && jwt.IndexOf("eyJ", StringComparison.Ordinal) < 0 && jwt.Contains("<jwt>")
                && prose == "author=bob exit code: 1 basic authentication failed passenger=3",
            "keys=" + keys + " | header=" + header + " | basic=" + basic + " | jwt=" + jwt + " | prose=" + prose);
    }
}
