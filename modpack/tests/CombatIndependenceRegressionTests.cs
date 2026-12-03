using System;
using IFZ.ModPack;
using Gameplay.Units.Characters;
using Gameplay.Units.Equipment;

internal static class CombatIndependenceRegressionTests
{
    public static void Run(Action<string, bool, string> check)
    {
        float previousRoll = UnityEngine.Random.Value;
        var section = new CombatSection
        {
            Enabled = true, Bleeding = false, Suppression = true,
            StaggerChancePerRangedHit = 1f, StaggerAttacks = 2,
            BleedChancePerHit = 0f,
        };
        try
        {
            CombatPatches.Apply(new ModPackConfig { Enabled = true, Combat = section });
            var target = new Character("Player");
            var rifle = new Weapon { IsMelee = false };
            var melee = new Weapon { IsMelee = true };
            UnityEngine.Random.Value = 0.5f;
            CombatPatches.SubtractHpPostfix(target.Health, 10f, null, rifle);
            check("Combat: suppression works when bleeding is disabled",
                WoundSystem.Count == 0 && !CombatPatches.SimulateAttackPrefix(target)
                    && !CombatPatches.SimulateAttackPrefix(target)
                    && CombatPatches.SimulateAttackPrefix(target),
                "each ranged suppression hit must cost its configured attack ticks");

            CombatPatches.ResetSession(); section.Bleeding = true;
            CombatPatches.SubtractHpPostfix(target.Health, 10f, null, rifle);
            check("Combat: a failed bleeding roll cannot cancel ranged suppression",
                WoundSystem.Count == 0 && Suppression.Count == 1,
                "bleeding and suppression have independent chances");

            CombatPatches.ResetSession();
            CombatPatches.SubtractHpPostfix(target.Health, 10f, null, melee);
            check("Combat: melee and nonweapon damage do not add ranged suppression",
                Suppression.Count == 0, "melee must keep native attacks");
            CombatPatches.SubtractHpPostfix(target.Health, 10f, null, null);
            target.Health.SetHp(0f);
            CombatPatches.SubtractHpPostfix(target.Health, 10f, null, rifle);
            check("Combat: dead targets and nonweapon damage do not add combat effects",
                Suppression.Count == 0 && WoundSystem.Count == 0,
                "only living weapon-hit targets receive these effects");
        }
        finally
        {
            CombatPatches.RemoveAll();
            UnityEngine.Random.Value = previousRoll;
        }
    }
}
