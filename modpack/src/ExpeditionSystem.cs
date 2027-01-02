using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace IFZ.ModPack
{
    /// <summary>
    /// Expedition layer. Vanilla's world-map expedition is a flat risk surface: a tile two
    /// kilometres out rolls the same horde as one on your doorstep, scavenging takes the same
    /// time in a blizzard as in clear weather, and the squad walks home untouched no matter how
    /// far it went. This layer turns the native expedition view into the mod's risk/reward loop:
    /// the further you push the antenna, the richer the tile and the bigger the horde; storms
    /// slow the sweep and cut the haul; veterans come home cleaner than rookies; and a completed
    /// sweep can cost you a wound or an infection.
    ///
    /// Every number below feeds a consumer that already exists in the game:
    ///   - depth is measured against the real HQ (HqController.MainHq.Position) in grid tiles
    ///     (ExpeditionGrid.TileWorldSize);
    ///   - horde chance / size reach ExpeditionConfig.SpawnHorde / GetRandomHordeMembersCount;
    ///   - scavenge time reaches ExpeditionTilerTile.GetScavengeWorkVolume -> ScavengeWork;
    ///   - loot reaches ExpeditionTilerTile.AddResourceWithIcon -> ResourcesContainer;
    ///   - wounds reach Health.SubtractHp, infection reaches InfectionControl.Infect.
    /// </summary>
    [Serializable]
    public class ExpeditionSection
    {
        public bool Enabled = true;

        // Depth: distance from the main HQ, in expedition grid tiles.
        public float TilesPerDepthStep = 2f;
        public float MaxDepthSteps = 8f;

        // Danger grows with depth.
        public float DepthHordeChancePerStep = 0.06f;   // extra spawn roll per depth step
        public float DepthHordeSizePerStep = 0.15f;     // +15% horde members per step
        public float MaxHordeSizeBonus = 1.5f;          // cap at +150%
        public float BadWeatherHordeBonus = 0.25f;      // storm/blizzard/freeze/heatwave

        // Time: deeper and rougher is slower, a bigger squad is faster.
        public float DepthScavengePerStep = 0.05f;
        public float BadWeatherScavengePenalty = 0.30f;
        public float PerExtraMemberSpeedup = 0.06f;
        public float MinScavengeScale = 0.60f;
        public float MaxScavengeScale = 2.20f;

        // Reward: deeper is richer, bad weather costs you part of the haul.
        public float DepthLootPerStep = 0.10f;
        public float MaxLootBonus = 0.80f;
        public float BadWeatherLootPenalty = 0.20f;

        // The bill: a completed sweep can wound or infect the people who ran it.
        public float InjuryChanceBase = 0.10f;
        public float InjuryChancePerStep = 0.02f;
        public float InjuryHpFraction = 0.15f;
        public float InfectionChanceOnInjury = 0.05f;
        public float VeteranInjuryReductionPerRank = 0.04f;
    }

    /// <summary>Pure math, no Unity objects. Everything testable lives here.</summary>
    public static class ExpeditionMath
    {
        public static float Clamp(float v, float lo, float hi)
        {
            if (v < lo) return lo;
            return v > hi ? hi : v;
        }

        /// <summary>Depth in steps: distance in tiles / step size, capped.</summary>
        public static float DepthSteps(float distanceTiles, ExpeditionSection s)
        {
            if (s == null) return 0f;
            float step = s.TilesPerDepthStep > 0.01f ? s.TilesPerDepthStep : 1f;
            float d = distanceTiles / step;
            if (d < 0f) d = 0f;
            float cap = s.MaxDepthSteps > 0f ? s.MaxDepthSteps : 8f;
            return d > cap ? cap : d;
        }

        /// <summary>Extra probability (0..1) that a horde spawns because the tile is deep.</summary>
        public static float ExtraHordeChance(float depth, ExpeditionSection s)
        {
            if (s == null) return 0f;
            return Clamp(depth * s.DepthHordeChancePerStep, 0f, 0.75f);
        }

        /// <summary>Multiplier on horde member count.</summary>
        public static float HordeSizeMultiplier(float depth, bool badWeather, ExpeditionSection s)
        {
            if (s == null) return 1f;
            float bonus = depth * s.DepthHordeSizePerStep;
            float cap = s.MaxHordeSizeBonus > 0f ? s.MaxHordeSizeBonus : 1.5f;
            if (bonus > cap) bonus = cap;
            if (badWeather) bonus += s.BadWeatherHordeBonus;
            return 1f + bonus;
        }

        /// <summary>Multiplier on scavenge work volume. &gt;1 is slower.</summary>
        public static float ScavengeMultiplier(float depth, int members, bool badWeather, ExpeditionSection s)
        {
            if (s == null) return 1f;
            float m = 1f + depth * s.DepthScavengePerStep;
            if (badWeather) m += s.BadWeatherScavengePenalty;
            int extra = members > 1 ? members - 1 : 0;
            m *= 1f - extra * s.PerExtraMemberSpeedup;
            float lo = s.MinScavengeScale > 0f ? s.MinScavengeScale : 0.6f;
            float hi = s.MaxScavengeScale > 0f ? s.MaxScavengeScale : 2.2f;
            return Clamp(m, lo, hi);
        }

        /// <summary>Multiplier on loot quantity found in a tile.</summary>
        public static float LootMultiplier(float depth, bool badWeather, ExpeditionSection s)
        {
            if (s == null) return 1f;
            float bonus = depth * s.DepthLootPerStep;
            float cap = s.MaxLootBonus > 0f ? s.MaxLootBonus : 0.8f;
            if (bonus > cap) bonus = cap;
            float m = 1f + bonus;
            if (badWeather) m -= s.BadWeatherLootPenalty;
            return m < 0.25f ? 0.25f : m;
        }

        /// <summary>Per-member chance to come back wounded from a completed sweep.</summary>
        public static float InjuryChance(float depth, int rank, ExpeditionSection s)
        {
            if (s == null) return 0f;
            float c = s.InjuryChanceBase + depth * s.InjuryChancePerStep;
            if (rank > 0) c -= rank * s.VeteranInjuryReductionPerRank;
            return Clamp(c, 0f, 0.95f);
        }
    }

    /// <summary>Session ledger for the expedition layer. Reset on reload/uninstall.</summary>
    public static class ExpeditionControl
    {
        private static int _tilesEntered;
        private static int _hordesForced;
        private static int _sweeps;
        private static int _injuries;
        private static int _infections;
        private static int _lootEvents;
        private static float _lootScaleSum;
        private static float _lastDepth;

        public static int TilesEntered { get { return _tilesEntered; } }
        public static int HordesForced { get { return _hordesForced; } }
        public static int SweepsFinished { get { return _sweeps; } }
        public static int Injuries { get { return _injuries; } }
        public static int Infections { get { return _infections; } }
        public static int LootEvents { get { return _lootEvents; } }
        public static float LastDepth { get { return _lastDepth; } }

        public static void Reset()
        {
            _tilesEntered = 0;
            _hordesForced = 0;
            _sweeps = 0;
            _injuries = 0;
            _infections = 0;
            _lootEvents = 0;
            _lootScaleSum = 0f;
            _lastDepth = 0f;
        }

        public static void OnTileEntered(float depth)
        {
            _tilesEntered++;
            _lastDepth = depth;
        }

        public static void OnHordeForced() { _hordesForced++; }
        public static void OnSweepFinished() { _sweeps++; }
        public static void OnInjury() { _injuries++; }
        public static void OnInfection() { _infections++; }

        public static void OnLoot(float scale)
        {
            _lootEvents++;
            _lootScaleSum += scale;
        }

        public static string StatsLine()
        {
            float avgLoot = _lootEvents > 0 ? _lootScaleSum / _lootEvents : 1f;
            return "expedition | tiles=" + _tilesEntered + " forced=" + _hordesForced
                   + " sweeps=" + _sweeps + " injuries=" + _injuries
                   + " infections=" + _infections
                   + " loot=" + avgLoot.ToString("0.00") + "x depth=" + _lastDepth.ToString("0.0");
        }
    }

    public static class ExpeditionPatches
    {
        private const string HarmonyId = "ifz.modpack.expedition";
        private static readonly Harmony Harmony = new Harmony(HarmonyId);
        private static bool _applied;
        private static ExpeditionSection _s;
        private static InfectionSection _infection;

        // ExpeditionHordeSpawner.OnSquadEnterTile calls SpawnHorde() and (through Spawn) the
        // member-count roll synchronously. A single static therefore carries the tile's depth
        // into those two methods without changing signatures the game owns.
        private static object _currentTile;
        private static float _currentDepth;

        private static MethodInfo _subtractHp;
        private static object _woundReason;
        private static object _hqController;

        public static bool Applied { get { return _applied; } }

        public static int Apply(ModPackConfig cfg)
        {
            RemoveAll();
            if (cfg == null || !cfg.Enabled) return 0;
            ExpeditionSection section = cfg.Expedition;
            if (section == null || !section.Enabled)
            {
                ModPackLog.VerboseInfo("expedition layer disabled by config");
                return 0;
            }

            Type tile = ReflectionUtil.FindType("Expedition.ExpeditionTilerTile");
            Type config = ReflectionUtil.FindType("Expedition.ExpeditionConfig");
            Type spawner = ReflectionUtil.FindType("Expedition.ExpeditionHordeSpawner");
            Type health = ReflectionUtil.FindType("Gameplay.Units.Health");
            if (tile == null || config == null)
            {
                ModPackLog.Warn("expedition layer skipped: ExpeditionTilerTile/ExpeditionConfig not found");
                return 0;
            }

            _s = section;
            _infection = cfg.Infection;
            _subtractHp = health == null
                ? null
                : health.GetMethod("SubtractHp", BindingFlags.Public | BindingFlags.Instance);
            // An expedition mishap is not an enemy hit. The native reason decides who the game
            // credits with the death (objective kill counts, group death attribution, analytics),
            // so the unattributed reason keeps a scavenging accident out of the kill tallies.
            _woundReason = EnumValue(_subtractHp, 1, "None");
            int applied = 0;

            // 1. entering a tile: remember where the squad is so depth is available to (2) and (3).
            if (spawner != null)
            {
                MethodInfo enter = spawner.GetMethod("OnSquadEnterTile",
                    BindingFlags.NonPublic | BindingFlags.Instance);
                if (enter != null)
                {
                    Harmony.Patch(enter, new HarmonyMethod(typeof(ExpeditionPatches)
                        .GetMethod("EnterPrefix", BindingFlags.Public | BindingFlags.Static)), null);
                    applied++;
                }
            }

            // 2. horde chance: depth adds an extra roll on top of the game's own.
            MethodInfo spawnHorde = config.GetMethod("SpawnHorde",
                BindingFlags.Public | BindingFlags.Instance);
            if (spawnHorde != null)
            {
                Harmony.Patch(spawnHorde, null, new HarmonyMethod(typeof(ExpeditionPatches)
                    .GetMethod("SpawnHordePostfix", BindingFlags.Public | BindingFlags.Static)));
                applied++;
            }

            // 3. horde size.
            MethodInfo members = config.GetMethod("GetRandomHordeMembersCount",
                BindingFlags.Public | BindingFlags.Instance);
            if (members != null)
            {
                Harmony.Patch(members, null, new HarmonyMethod(typeof(ExpeditionPatches)
                    .GetMethod("HordeSizePostfix", BindingFlags.Public | BindingFlags.Static)));
                applied++;
            }

            // 4. scavenge time.
            MethodInfo work = tile.GetMethod("GetScavengeWorkVolume",
                BindingFlags.Public | BindingFlags.Instance);
            if (work != null)
            {
                Harmony.Patch(work, null, new HarmonyMethod(typeof(ExpeditionPatches)
                    .GetMethod("ScavengePostfix", BindingFlags.Public | BindingFlags.Static)));
                applied++;
            }

            // 5. completed sweep: wounds and infection for the people who ran it.
            MethodInfo finished = tile.GetMethod("OnScavengeFinished",
                BindingFlags.NonPublic | BindingFlags.Instance);
            if (finished != null && _subtractHp != null)
            {
                Harmony.Patch(finished, null, new HarmonyMethod(typeof(ExpeditionPatches)
                    .GetMethod("ScavengeFinishedPostfix", BindingFlags.Public | BindingFlags.Static)));
                applied++;
            }

            // 6. loot quantity.
            MethodInfo add = tile.GetMethod("AddResourceWithIcon",
                BindingFlags.Public | BindingFlags.Instance);
            if (add != null)
            {
                Harmony.Patch(add, new HarmonyMethod(typeof(ExpeditionPatches)
                    .GetMethod("LootPrefix", BindingFlags.Public | BindingFlags.Static)), null);
                applied++;
            }

            _applied = applied > 0;
            ModPackLog.Info("expedition layer armed | hooks=" + applied
                            + " depthStep=" + section.TilesPerDepthStep + " tiles"
                            + " loot=" + section.MaxLootBonus + "x max"
                            + " injuryBase=" + section.InjuryChanceBase);
            return applied;
        }

        public static void RemoveAll()
        {
            try { Harmony.UnpatchAll(HarmonyId); }
            catch (Exception e) { ModPackLog.Warn("expedition unpatch failed: " + e.Message); }
            _applied = false;
            _s = null;
            _infection = null;
            _subtractHp = null;
            _woundReason = null;
            ResetSession();
        }

        public static void ResetSession()
        {
            _currentTile = null;
            _currentDepth = 0f;
            _hqController = null;
            ExpeditionControl.Reset();
        }

        // ---- hooks ----------------------------------------------------------------

        public static void EnterPrefix(object tile)
        {
            // Harmony injects the original's first argument by name. Naming it __instance
            // would hand us the ExpeditionHordeSpawner instead of the tile, making depth 0
            // and silently killing the entire deeper-horde gradient.
            _currentTile = tile;
            _currentDepth = DepthOf(tile);
            ExpeditionControl.OnTileEntered(_currentDepth);
        }

        public static void SpawnHordePostfix(ref bool __result)
        {
            if (__result || _s == null || !NetPatches.WorldAuthority || _currentDepth <= 0f) return;
            if (!NativeSpawnAllowed(_currentTile)) return;
            float extra = ExpeditionMath.ExtraHordeChance(_currentDepth, _s);
            if (extra <= 0f) return;
            if (UnityEngine.Random.value >= extra) return;
            __result = true;
            ExpeditionControl.OnHordeForced();
        }

        private static bool NativeSpawnAllowed(object tile)
        {
            if (tile == null) return false;
            try
            {
                MethodInfo enemies = GameBridge.Method(tile.GetType(), "ArePlayerEnemiesInside", 1);
                if (enemies == null) return false;
                object occupied = enemies.Invoke(tile, new object[] { false });
                if (!(occupied is bool) || (bool)occupied) return false;

                object last = GameBridge.Member(tile, "LastSpawnedHordeTime");
                if (last == null) return false;
                float lastTime = Convert.ToSingle(last);
                float hourSeconds = GameBridge.HourSeconds;
                if (hourSeconds <= 0f) return false;
                if (lastTime != 0f && (GameBridge.Now - lastTime) / hourSeconds <= 24f)
                    return false;
                return true;
            }
            catch (Exception e)
            {
                ModPackLog.VerboseInfo("expedition native guard unavailable: " + ModPackLog.Detail(e));
                return false;
            }
        }

        public static void HordeSizePostfix(ref int __result)
        {
            if (_s == null || !NetPatches.WorldAuthority) return;
            float m = ExpeditionMath.HordeSizeMultiplier(_currentDepth, BadWeather, _s);
            if (m <= 1.0001f) return;
            int scaled = (int)Math.Round(__result * m);
            if (scaled > __result) __result = scaled;
        }

        public static void ScavengePostfix(object __instance, ref float __result)
        {
            if (_s == null || !NetPatches.WorldAuthority || __result <= 0f) return;
            float depth = DepthOf(__instance);
            int members = MembersInside(__instance);
            float m = ExpeditionMath.ScavengeMultiplier(depth, members, BadWeather, _s);
            if (Math.Abs(m - 1f) < 0.0001f) return;
            __result = __result * m;
        }

        public static void ScavengeFinishedPostfix(object __instance)
        {
            if (_s == null || !NetPatches.WorldAuthority || __instance == null) return;
            ExpeditionControl.OnSweepFinished();
            float depth = DepthOf(__instance);
            List<object> squad = PlayerCharactersInside(__instance);
            for (int i = 0; i < squad.Count; i++)
            {
                object character = squad[i];
                object health = GameBridge.HealthOf(character);
                if (health == null || GameBridge.HpOf(health) <= 0f) continue;
                int rank = RankOf(health);
                float chance = ExpeditionMath.InjuryChance(depth, rank, _s);
                if (chance <= 0f || UnityEngine.Random.value > chance) continue;
                float maxHp = GameBridge.MaxHpOf(health);
                if (maxHp <= 0f) continue;
                if (!ApplyWound(health, maxHp * _s.InjuryHpFraction)) continue;
                ExpeditionControl.OnInjury();

                if (GameBridge.HpOf(health) <= 0f) continue;
                if (_infection == null || !_infection.Enabled) continue;
                if (_s.InfectionChanceOnInjury <= 0f) continue;
                // The case enters the shared infection system at the configured bite severity;
                // a hardcoded value silently ignored the player's own Infection settings.
                if (_infection.SeverityPerBite <= 0f) continue;
                if (UnityEngine.Random.value >= _s.InfectionChanceOnInjury) continue;
                float incubation = _infection.IncubationHours * GameBridge.HourSeconds;
                if (InfectionControl.Infect(health, character, _infection.SeverityPerBite, GameBridge.Now,
                        incubation, GameBridge.HourSeconds, _infection))
                    ExpeditionControl.OnInfection();
            }
        }

        public static void LootPrefix(object __instance, ref float amount)
        {
            if (_s == null || !NetPatches.WorldAuthority || amount <= 0f) return;
            float depth = DepthOf(__instance);
            float m = ExpeditionMath.LootMultiplier(depth, BadWeather, _s);
            if (Math.Abs(m - 1f) < 0.0001f) return;
            amount *= m;
            ExpeditionControl.OnLoot(m);
        }

        // ---- helpers --------------------------------------------------------------

        private static bool ApplyWound(object health, float amount)
        {
            if (health == null || amount <= 0f || _subtractHp == null) return false;
            try
            {
                _subtractHp.Invoke(health, new object[] { amount, _woundReason, null, true });
                return true;
            }
            catch (Exception e)
            {
                ModPackLog.VerboseInfo("expedition wound failed: " + e.Message);
                return false;
            }
        }

        private static int RankOf(object health)
        {
            VeteranState st = VeterancyControl.Get(health);
            return st == null ? 0 : st.Rank;
        }

        /// <summary>Depth in steps from the main HQ, in expedition grid tiles. 0 when unknown.</summary>
        private static float DepthOf(object tile)
        {
            if (tile == null || _s == null) return 0f;
            Vector3 hq;
            if (!TryHqPosition(out hq)) return 0f;
            object raw = GameBridge.Member(tile, "Position");
            if (!(raw is Vector3)) return 0f;
            float size = TileWorldSize();
            if (size <= 1f) return 0f;
            float distanceTiles = Vector3.Distance((Vector3)raw, hq) / size;
            return ExpeditionMath.DepthSteps(distanceTiles, _s);
        }

        private static bool TryHqPosition(out Vector3 position)
        {
            position = default(Vector3);
            try
            {
                if (!GameBridge.Alive(_hqController)) _hqController = null;
                if (_hqController == null)
                    _hqController = GameBridge.Resolve("Controllers.HqController");
                if (!GameBridge.Alive(_hqController)) return false;
                object hq = GameBridge.Member(_hqController, "MainHq");
                if (hq == null) return false;
                object raw = GameBridge.Member(hq, "Position");
                if (!(raw is Vector3)) return false;
                position = (Vector3)raw;
                return true;
            }
            catch (Exception) { return false; }
        }

        private static float TileWorldSize()
        {
            // ExpeditionGrid.TileWorldSize is recomputed for every map. Caching it made a
            // second map in the same process reuse the first map's tile size, so depth (and
            // therefore horde/loot scaling) was wrong until the game restarted.
            float size = 0f;
            try
            {
                Type grid = ReflectionUtil.FindType("Expedition.ExpeditionGrid");
                if (grid != null)
                {
                    PropertyInfo p = grid.GetProperty("TileWorldSize",
                        BindingFlags.Public | BindingFlags.Static);
                    if (p != null) size = Convert.ToSingle(p.GetValue(null, null));
                }
            }
            catch (Exception) { }
            return size > 1f ? size : 950f;
        }

        private static List<object> PlayerCharactersInside(object tile)
        {
            List<object> result = new List<object>();
            IEnumerable list = GameBridge.Member(tile, "CharactersInside") as IEnumerable;
            if (list == null) return result;
            foreach (object c in list)
                if (c != null && GameBridge.IsPlayer(c)) result.Add(c);
            return result;
        }

        private static int MembersInside(object tile)
        {
            return PlayerCharactersInside(tile).Count;
        }

        private static bool BadWeather
        {
            get
            {
                string regime = EnvironmentModel.Regime;
                return regime == "storm" || regime == "blizzard"
                       || regime == "freeze" || regime == "heatwave";
            }
        }

        private static object EnumValue(MethodInfo method, int index, string name)
        {
            try
            {
                if (method == null) return null;
                ParameterInfo[] parameters = method.GetParameters();
                if (index >= parameters.Length) return null;
                Type enumType = parameters[index].ParameterType;
                if (!enumType.IsEnum) return null;
                return Enum.Parse(enumType, name);
            }
            catch (Exception) { return null; }
        }
    }
}
