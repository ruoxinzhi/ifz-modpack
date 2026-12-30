using System;
using System.Runtime.CompilerServices;
using IFZ.ModPack;
using Gameplay.Units;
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
            LargeBattle(check);
            Cleanup(check);
            Wounds(check);
            CombatClock(check, section, rifle);
        }
        finally
        {
            CombatPatches.RemoveAll();
            UnityEngine.Random.Value = previousRoll;
        }
        Gameplay137RegressionTests.Run(check);
    }

    private static void LargeBattle(Action<string, bool, string> check)
    {
        CombatPatches.ResetSession();
        var targets = new Health[4097];
        var shooters = new CharacterFightHandler[targets.Length];
        for (int i = 0; i < targets.Length; i++)
        {
            var health = targets[i] = new Health();
            var shooter = shooters[i] = new CharacterFightHandler(null);
            Suppression.Stagger(health, 1);
            ReloadPacing.OnShot(shooter, 1, 10f, 2f);
            LastStand.TryUse(health, 10f, 5f);
        }
        int suppressed = 0, reloading = 0, protectedAgain = 0;
        for (int i = 0; i < targets.Length; i++)
        {
            if (Suppression.Consume(targets[i])) suppressed++;
            if (ReloadPacing.IsReloading(shooters[i], 11f)) reloading++;
            if (LastStand.TryUse(targets[i], 11f, 5f)) protectedAgain++;
        }
        check("Combat lifetime: a large battle does not cancel unrelated suppression ticks",
            suppressed == 4097 && !Suppression.Consume(targets[0]), "suppressed=" + suppressed);
        check("Combat lifetime: all live shooters finish their own reloads",
            reloading == 4097 && ReloadPacing.TotalReloads == 4097 && !ReloadPacing.IsReloading(shooters[0], 12f),
            "reloading=" + reloading);
        check("Combat lifetime: late arrivals do not grant another last stand to earlier survivors",
            protectedAgain == 0 && LastStand.TryUse(targets[0], 15f, 5f), "premature=" + protectedAgain);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference[] Retired()
    {
        var health = new Health();
        var handler = new CharacterFightHandler(null);
        Suppression.Stagger(health, 1);
        ReloadPacing.OnShot(handler, 12, 10f, 2f);
        LastStand.TryUse(health, 10f, 5f);
        return new[] { new WeakReference(health), new WeakReference(handler) };
    }

    private static void Cleanup(Action<string, bool, string> check)
    {
        CombatPatches.ResetSession();
        var remains = Retired();
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        check("Combat lifetime: abandoned partial magazines and health objects can be collected",
            !remains[0].IsAlive && !remains[1].IsAlive && Suppression.Count == 0,
            "health=" + remains[0].IsAlive + " handler=" + remains[1].IsAlive);
        var killed = new Health();
        Suppression.Stagger(killed, 1);
        killed.Kill();
        CombatPatches.SubtractHpPostfix(killed, 200f, null, null);
        killed.SetHp(100f);
        check("Combat lifetime: a lethal nonweapon hit clears pending suppression before revival",
            !Suppression.Consume(killed), "old suppression cannot follow a dead target");
    }

    private static void Wounds(Action<string, bool, string> check)
    {
        CombatPatches.ResetSession();
        var section = new CombatSection { Bleeding = true, BleedSeconds = 1f, BleedDpsFraction = 0.1f, BleedMaxStacks = 2 };
        var first = new Health();
        WoundSystem.Add(first, 10f, 100f, section, 10f);
        WoundSystem.Tick(10.5f, 0.5f, CombatPatches.ApplyBleed);
        WoundSystem.Tick(11.25f, 0.75f, CombatPatches.ApplyBleed);
        check("Combat wounds: the last partial tick ends exactly at expiry",
            first.Hp == 99f && WoundSystem.Count == 0, "hp=" + first.Hp);
        var next = new Health();
        WoundSystem.Add(next, 10f, 100f, section, 12f);
        WoundSystem.Tick(12.25f, 1f, CombatPatches.ApplyBleed);
        check("Combat wounds: no damage accrues before a target was wounded",
            next.Hp == 99.75f, "hp=" + next.Hp);
        WoundSystem.Clear();
        var twice = new Health();
        WoundSystem.Add(twice, 10f, 100f, section, 15f);
        WoundSystem.Add(twice, 20f, 100f, section, 15.5f);
        bool capped = !WoundSystem.Add(twice, 30f, 100f, section, 15.75f);
        WoundSystem.Tick(16f, 1f, CombatPatches.ApplyBleed);
        bool firstWindow = twice.Hp == 98f;
        WoundSystem.Tick(16.75f, 0.75f, CombatPatches.ApplyBleed);
        check("Combat wounds: a later stack starts on hit and the cap refreshes only existing stacks",
            capped && firstWindow && twice.Hp == 95.75f && WoundSystem.Count == 0, "hp=" + twice.Hp);
        var reopened = new Health();
        WoundSystem.Add(reopened, 10f, 100f, section, 17f);
        WoundSystem.Tick(17.75f, 0.75f, CombatPatches.ApplyBleed);
        WoundSystem.Add(reopened, 20f, 100f, section, 18.25f);
        WoundSystem.Tick(18.5f, 0.75f, CombatPatches.ApplyBleed);
        bool retainedTail = reopened.Hp == 98.5f;
        WoundSystem.Tick(19.25f, 0.75f, CombatPatches.ApplyBleed);
        check("Combat wounds: reopening after expiry preserves only the unpaid tail and the new hit",
            retainedTail && reopened.Hp == 97f && WoundSystem.Count == 0, "hp=" + reopened.Hp);
        WoundSystem.Clear();
        var dead = new Health();
        var alive = new Health();
        WoundSystem.Add(dead, 10f, 100f, section, 20f);
        WoundSystem.Add(alive, 10f, 100f, section, 20f);
        dead.SetHp(0.25f);
        WoundSystem.Tick(20.5f, 0.5f, CombatPatches.ApplyBleed);
        check("Combat wounds: death immediately retires a wound without skipping its neighbor",
            WoundSystem.Count == 1 && dead.DeathCallbacks == 1 && alive.Hp == 99.5f,
            "remaining=" + WoundSystem.Count + " hp=" + alive.Hp);
    }

    private static void CombatClock(Action<string, bool, string> check, CombatSection section, Weapon rifle)
    {
        CombatPatches.ResetSession();
        float saved = Controllers.Time.TimeController.GameplayTime;
        try
        {
            Controllers.Time.TimeController.GameplayTime = 100f;
            for (int i = 0; i < 128; i++) CombatPatches.Tick();
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 2048; i++) CombatPatches.Tick();
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            check("Combat clock: idle ticks do not allocate boxed time values after warmup",
                allocated == 0, "ticks=2048 bytes=" + allocated);
            section.Bleeding = true; section.BleedChancePerHit = 1f;
            section.BleedDpsFraction = 0.1f; section.BleedSeconds = 1f;
            var health = new Health();
            CombatPatches.SubtractHpPostfix(health, 10f, null, rifle);
            Controllers.Time.TimeController.GameplayTime = 100.75f;
            CombatPatches.Tick();
            CombatPatches.Tick();
            bool partial = health.Hp == 99.25f;
            Controllers.Time.TimeController.GameplayTime = 101.25f;
            CombatPatches.Tick();
            check("Combat clock: the first wound pays from the hit, with zero extra damage during a pause",
                partial && health.Hp == 99f && WoundSystem.Count == 0, "hp=" + health.Hp);

            section.BleedSeconds = 30f; section.Suppression = false;
            var wounded = new Health[256];
            for (int i = 0; i < wounded.Length; i++)
                CombatPatches.SubtractHpPostfix(wounded[i] = new Health(), 10f, null, rifle);
            for (int frame = 0; frame < 16; frame++)
            {
                Controllers.Time.TimeController.GameplayTime += 0.03125f;
                CombatPatches.Tick();
            }
            before = GC.GetAllocatedBytesForCurrentThread();
            for (int frame = 0; frame < 128; frame++)
            {
                Controllers.Time.TimeController.GameplayTime += 0.03125f;
                CombatPatches.Tick();
            }
            allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            int correct = 0;
            foreach (var target in wounded)
                if (target.Hp == 95.5f && target.HealthSubtractedCalls == 0) correct++;
            check("Combat wounds: a sustained 256-target battle updates each health without per-target garbage",
                correct == wounded.Length && allocated == 0, "frames=128 correct=" + correct + " bytes=" + allocated);
        }
        finally { Controllers.Time.TimeController.GameplayTime = saved; }
    }
}
