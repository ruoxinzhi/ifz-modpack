using System;
using System.Reflection;
using IFZ.ModPack;
using Gameplay.Units.Characters;

internal static class PatchStateReloadRegressionTests
{
    public static void Run(Action<string, bool, string> check)
    {
        InfectionReload(check);
        DestroyedInfectionCase(check);
        VeterancyReload(check);
        GameplayExit(check);
        WorldBoundaryIntegration(check);
    }

    private static void InfectionReload(Action<string, bool, string> check)
    {
        float oldTime = Controllers.Time.TimeController.GameplayTime;
        int oldHour = Controllers.Time.TimeController.HourLengthInGts;
        InfectionPatches.RemoveAll();
        try
        {
            Controllers.Time.TimeController.HourLengthInGts = 60;
            var settings = new InfectionSection
            {
                Enabled = true, DrugsCure = false, HoursToDeath = 10f,
                NaturalRecoveryChancePerHour = 0f, HpDrainPerHourFraction = 0f
            };
            var config = new ModPackConfig { Enabled = true, Infection = settings };
            int firstHooks = InfectionPatches.Apply(config);
            var person = new Character("Player");
            InfectionControl.Infect(person.Health, person, 0.2f, 100f, 0f, 60f, settings);
            Controllers.Time.TimeController.GameplayTime = 100f;
            InfectionPatches.Tick();
            for (int i = 1; i <= 6; i++)
            {
                Controllers.Time.TimeController.GameplayTime = 100f + i * 5f;
                InfectionPatches.Tick();
            }

            int reloadedHooks = InfectionPatches.Apply(config);
            for (int i = 7; i <= 12; i++)
            {
                Controllers.Time.TimeController.GameplayTime = 100f + i * 5f;
                InfectionPatches.Tick();
            }
            InfectionCase after = InfectionControl.Get(person.Health);
            check("Gameplay reload: infection progress and partial hours survive enabled reapply",
                firstHooks > 0 && reloadedHooks == firstHooks
                    && InfectionControl.TotalInfected == 1 && after != null
                    && Math.Abs(after.Severity - 0.3f) < 0.001f
                    && HarmonyLib.Harmony.CountFor("ifz.modpack.infection") == firstHooks,
                "hooks=" + firstHooks + "/" + reloadedHooks + " cases=" + InfectionControl.Count
                    + " severity=" + (after == null ? -1f : after.Severity));

            InfectionPatches.Apply(new ModPackConfig
                { Enabled = true, Infection = new InfectionSection { Enabled = false } });
            check("Gameplay reload: disabling infection removes its hooks and live cases",
                !InfectionPatches.Applied && InfectionPatches.Settings == null
                    && InfectionControl.Count == 0 && InfectionControl.TotalInfected == 0
                    && HarmonyLib.Harmony.CountFor("ifz.modpack.infection") == 0,
                "cases=" + InfectionControl.Count + " hooks="
                    + HarmonyLib.Harmony.CountFor("ifz.modpack.infection"));
        }
        finally
        {
            InfectionPatches.RemoveAll();
            Controllers.Time.TimeController.GameplayTime = oldTime;
            Controllers.Time.TimeController.HourLengthInGts = oldHour;
        }
    }

    private static void DestroyedInfectionCase(Action<string, bool, string> check)
    {
        InfectionControl.Reset();
        var person = new Character("Player");
        var health = person.Health;
        var settings = new InfectionSection
        {
            Enabled = true, DrugsCure = true, DrugCureSeverity = 0f,
            HoursToDeath = 1f, NaturalRecoveryChancePerHour = 0f
        };
        InfectionControl.Infect(health, person, 0.2f, 100f, 0f, 60f, settings);
        UnityEngine.Object.Destroy(person);
        int doses = 0, deaths = 0, damageCalls = 0;
        InfectionControl.AdvanceHour(300f, 60f, settings, () => 1f,
            patient => { doses++; return true; }, (target, amount) => { damageCalls++; },
            target => { deaths++; });
        check("Gameplay lifecycle: a destroyed resident cannot consume drugs or die again from infection",
            InfectionControl.Count == 0 && doses == 0 && deaths == 0
                && damageCalls == 0 && InfectionControl.TotalDeaths == 0,
            "cases=" + InfectionControl.Count + " doses=" + doses + " deaths=" + deaths
                + " damage=" + damageCalls + " recordedDeaths=" + InfectionControl.TotalDeaths);
        InfectionControl.Reset();
    }

    private static void VeterancyReload(Action<string, bool, string> check)
    {
        float oldTime = Controllers.Time.TimeController.GameplayTime;
        int oldHour = Controllers.Time.TimeController.HourLengthInGts;
        VeterancyPatches.RemoveAll();
        try
        {
            Controllers.Time.TimeController.HourLengthInGts = 60;
            var settings = new VeterancySection { Enabled = true };
            var config = new ModPackConfig { Enabled = true, Veterancy = settings };
            int firstHooks = VeterancyPatches.Apply(config);
            var person = new Character("Player");
            for (int i = 0; i < 3; i++) VeterancyControl.AddKill(person.Health, person, settings);
            VeterancyControl.AddStress(person.Health, person, 20f, 100f, 100f, settings);
            Controllers.Time.TimeController.GameplayTime = 100f;
            VeterancyPatches.Tick();
            int reloadedHooks = VeterancyPatches.Apply(config);
            Controllers.Time.TimeController.GameplayTime = 105f;
            VeterancyPatches.Tick();
            VeteranState after = VeterancyControl.Get(person.Health);
            check("Gameplay reload: veteran rank and stress keep advancing after enabled reapply",
                firstHooks > 0 && reloadedHooks == firstHooks
                    && VeterancyControl.TotalKills == 3 && after != null
                    && after.Kills == 3 && after.Rank == 1
                    && Math.Abs(after.Stress - 8.25f) < 0.001f
                    && HarmonyLib.Harmony.CountFor("ifz.modpack.veterancy") == firstHooks,
                "hooks=" + firstHooks + "/" + reloadedHooks + " tracked=" + VeterancyControl.Tracked
                    + " stress=" + (after == null ? -1f : after.Stress));

            VeterancyPatches.Apply(new ModPackConfig
                { Enabled = true, Veterancy = new VeterancySection { Enabled = false } });
            check("Gameplay reload: disabling veterancy removes its hooks and live progress",
                !VeterancyPatches.Applied && VeterancyControl.Tracked == 0
                    && VeterancyControl.TotalKills == 0
                    && HarmonyLib.Harmony.CountFor("ifz.modpack.veterancy") == 0,
                "tracked=" + VeterancyControl.Tracked + " hooks="
                    + HarmonyLib.Harmony.CountFor("ifz.modpack.veterancy"));
        }
        finally
        {
            VeterancyPatches.RemoveAll();
            Controllers.Time.TimeController.GameplayTime = oldTime;
            Controllers.Time.TimeController.HourLengthInGts = oldHour;
        }
    }

    private static void GameplayExit(Action<string, bool, string> check)
    {
        bool oldStarted = ZenjectExtensions.Installers.GameInitializer.IsGameStarted;
        MethodInfo track = typeof(ModPackRunner).GetMethod("TrackGameplayLifecycle",
            BindingFlags.Static | BindingFlags.NonPublic);
        InfectionPatches.RemoveAll(); VeterancyPatches.RemoveAll();
        GameplayPersistence.Apply(new ModPackConfig { Enabled = true });
        try
        {
            ZenjectExtensions.Installers.GameInitializer.IsGameStarted = true;
            if (track != null) track.Invoke(null, null);
            var person = new Character("Player");
            InfectionControl.Infect(person.Health, person, 0.2f, 100f, 0f, 60f,
                new InfectionSection());
            VeterancyControl.AddKill(person.Health, person, new VeterancySection());
            SpecControl.RecordKill(person.Health, person, false, new SpecializationSection());
            FactionControl.Seed(new FactionSection());
            FactionControl.ResolveRefuse(Faction.Workers, new FactionSection());
            GameBridge.Reset();
            if (track != null) track.Invoke(null, null);
            bool cacheResetPreserved = InfectionControl.Count == 1 && VeterancyControl.TotalKills == 1;
            ZenjectExtensions.Installers.GameInitializer.IsGameStarted = false;
            if (track != null) track.Invoke(null, null);
            check("Gameplay lifecycle: exiting the native run clears all persistent gameplay progress",
                track != null && cacheResetPreserved
                    && InfectionControl.Count == 0 && VeterancyControl.Tracked == 0
                    && SpecControl.Tracked == 0 && FactionControl.Refused == 0,
                "tracker=" + (track != null) + " cacheResetPreserved=" + cacheResetPreserved
                    + " cases=" + InfectionControl.Count + " tracked=" + VeterancyControl.Tracked);
        }
        finally
        {
            GameplayPersistence.RemoveAll();
            InfectionPatches.RemoveAll(); VeterancyPatches.RemoveAll();
            ZenjectExtensions.Installers.GameInitializer.IsGameStarted = false;
            if (track != null) track.Invoke(null, null);
            ZenjectExtensions.Installers.GameInitializer.IsGameStarted = oldStarted;
        }
    }

    private static void WorldBoundaryIntegration(Action<string, bool, string> check)
    {
        bool oldStarted = ZenjectExtensions.Installers.GameInitializer.IsGameStarted;
        bool oldMarked = Ifz.SaveHandler.MarkedToLoadSave;
        GameplayPersistence.Apply(new ModPackConfig { Enabled = true });
        try
        {
            Ifz.SaveHandler.MarkedToLoadSave = false;
            NoiseHeat.Arm(new NoiseSection());
            NoiseHeat.AddNoise(false);
            ThreatDirector.Arm(new GameplaySection { Enabled = true });
            ThreatDirector.Suppress(90000f, 1000f);
            GameplayPersistence.NativeInitPostfix();
            check("World lifecycle integration: native initialization clears old noise and horde reprieve",
                NoiseHeat.Heat == 0f && NoiseHeat.Armed
                    && !ThreatDirector.IsSuppressed(100f) && ThreatDirector.Armed
                    && HarmonyLib.Harmony.CountFor("ifz.modpack.gameplay.persistence") >= 13
                    && GameplayPersistence.NativeWorkRestoreBound,
                "heat=" + NoiseHeat.Heat + " suppressed=" + ThreatDirector.IsSuppressed(100f));

            ZenjectExtensions.Installers.GameInitializer.IsGameStarted = true;
            GameplayPersistence.Tick();
            NoiseHeat.AddNoise(false);
            ThreatDirector.Suppress(90000f, 1000f);
            ZenjectExtensions.Installers.GameInitializer.IsGameStarted = false;
            GameplayPersistence.Tick();
            check("World lifecycle integration: returning to the menu clears world state without removing hooks",
                NoiseHeat.Heat == 0f && NoiseHeat.Armed
                    && !ThreatDirector.IsSuppressed(100f) && ThreatDirector.Armed
                    && HarmonyLib.Harmony.CountFor("ifz.modpack.gameplay.persistence") >= 13
                    && GameplayPersistence.NativeWorkRestoreBound,
                "heat=" + NoiseHeat.Heat + " suppressed=" + ThreatDirector.IsSuppressed(100f));
        }
        finally
        {
            GameplayPersistence.RemoveAll();
            NoiseHeat.Disarm();
            ThreatDirector.Armed = false; ThreatDirector.Settings = null; ThreatDirector.Reset();
            Ifz.SaveHandler.MarkedToLoadSave = oldMarked;
            ZenjectExtensions.Installers.GameInitializer.IsGameStarted = oldStarted;
        }
    }
}
