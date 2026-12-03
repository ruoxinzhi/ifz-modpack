using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;

namespace IFZ.ModPack
{
    /// <summary>
    /// Difficulty per extra player.
    ///
    /// The shipped wave sizes assume one colony. A room of eight split one wave eight ways
    /// and the game got easier the more people joined, which is backwards for a co-op
    /// mode. The knob the game itself uses for this is
    /// SwarmSpawner.CreateSwarm: each GroupAmount carries an Amount (how many squads) and a
    /// Size (how many bodies), taken from the swarm definition and multiplied by
    /// GameCustomize.HordeSizeMultiplier only when the definition opts in.
    ///
    /// Rather than flipping a global difficulty switch (that would also change the host's
    /// single-player setting) we rewrite the group list for the wave being spawned: sizes
    /// scale with the number of seated players and group counts take the room pressure,
    /// while the definitions themselves are untouched.
    /// That is why this is a prefix that replaces __args[0] instead of mutating the
    /// ScriptableObject - mutating it would compound on every wave.
    /// </summary>
    public static class NetDifficulty
    {
        private const string HarmonyId = "ifz.modpack.difficulty";
        private static readonly Harmony Harmony = new Harmony(HarmonyId);
        private static bool _applied;

        /// <summary>
        /// Growth per extra seat, applied to squad SIZE. 0.12 means four players face
        /// 1.36x the bodies per squad.
        ///
        /// This used to be 0.5, which stacked with the per-base wave duplication below:
        /// four players over two bases met 2.5 x 3.5 = 8.75x a solo wave, and the room
        /// stopped being winnable somewhere around day 6. Co-op should be about coverage
        /// and coordination, not about the same fight with nine times the bodies.
        /// </summary>
        public static float PerExtraPlayer = 0.12f;
        /// <summary>Ceiling on squad size scaling, so an 8-player room stays playable.</summary>
        public static float MaxMultiplier = 2.2f;

        private static Type _spawnerType;
        private static MethodInfo _createSwarm;
        private static FieldInfo _draftField;      // GroupAmount.Draft
        private static FieldInfo _amountField;     // GroupAmount.Amount
        private static FieldInfo _sizeField;       // GroupAmount.Size
        private static PropertyInfo _vecX, _vecY;
        private static ConstructorInfo _vecCtor;

        public static bool Applied { get { return _applied; } }
        public static int ScaleCount { get; private set; }

        // ------------------------------------------------------------- pure core

        /// <summary>Players actually seated; a single player is the baseline, not zero.</summary>
        public static int Seats
        {
            get
            {
                int n = NetPeerRegistry.ActiveCount;
                return n < 1 ? 1 : n;
            }
        }

        /// <summary>Multiplier for a given seat count. Pure, so the curve is testable.</summary>
        public static float MultiplierFor(int seats)
        {
            if (seats <= 1) return 1f;
            float per = PerExtraPlayer;
            if (per < 0f) per = 0f;
            float max = MaxMultiplier < 1f ? 1f : MaxMultiplier;
            float m = 1f + per * (seats - 1);
            return m > max ? max : m;
        }

        public static float Multiplier { get { return MultiplierFor(Seats); } }

        /// <summary>
        /// Groups per base. Every base gets its own wave (a room of eight should threaten
        /// eight places, not one shared pile), but the per-base growth has to stay small:
        /// this multiplies with the size curve above, so 0.05 + 0.12 keeps a full room at
        /// roughly 2.5x a solo wave per base instead of the old 4.6x.
        /// </summary>
        public static float AmountMultiplier(int seats, int bases)
        {
            int n = bases < 1 ? 1 : bases;
            float perBase = 1f + 0.05f * ((seats < 1 ? 1 : seats) - 1);
            if (perBase > 1.5f) perBase = 1.5f;
            float total = n * perBase;
            return total > 12f ? 12f : total;
        }

        public static int ScaleGroupCount(int amount, float multiplier)
        {
            if (amount <= 0) return 0;
            int v = (int)Math.Round(amount * multiplier, MidpointRounding.AwayFromZero);
            return v < 1 ? 1 : v;
        }

        /// <summary>Bodies in one squad after scaling, never below one.</summary>
        public static int ScaleSize(int size, float multiplier)
        {
            if (size <= 0) return 0;
            float scaled = size * multiplier;
            int n = (int)Math.Round(scaled, MidpointRounding.AwayFromZero);
            return n < 1 ? 1 : n;
        }

        /// <summary>Squads in the wave. Grows half as fast as bodies: many small groups
        /// path badly, one huge group dies to a single grenade.</summary>
        public static int ScaleAmount(int amount, float multiplier)
        {
            if (amount <= 0) return 0;
            float extra = (multiplier - 1f) * 0.5f;
            int n = (int)Math.Round(amount * (1f + extra), MidpointRounding.AwayFromZero);
            return n < 1 ? 1 : n;
        }

        // --------------------------------------------------------------- patching

        public static bool Bind()
        {
            try
            {
                _spawnerType = ReflectionUtil.FindType("Gameplay.Units.Spawning.SwarmSpawner");
                if (_spawnerType == null) return false;
                _createSwarm = _spawnerType.GetMethod("CreateSwarm",
                    BindingFlags.NonPublic | BindingFlags.Instance);
                if (_createSwarm == null) return false;

                Type groupAmount = ReflectionUtil.FindType("Gameplay.Units.Spawning.SwarmDefinition+GroupAmount");
                if (groupAmount == null)
                {
                    // Nested types are sometimes flattened by the decompiler.
                    Type def = ReflectionUtil.FindType("Gameplay.Units.Spawning.SwarmDefinition");
                    if (def != null)
                    {
                        Type[] nested = def.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic);
                        for (int i = 0; i < nested.Length; i++)
                            if (nested[i].Name == "GroupAmount") { groupAmount = nested[i]; break; }
                    }
                }
                if (groupAmount == null) return false;
                _amountField = groupAmount.GetField("Amount", BindingFlags.Public | BindingFlags.Instance);
                _sizeField = groupAmount.GetField("Size", BindingFlags.Public | BindingFlags.Instance);
                _draftField = groupAmount.GetField("Draft", BindingFlags.Public | BindingFlags.Instance);
                if (_amountField == null || _sizeField == null) return false;

                Type vec = _amountField.FieldType;
                _vecX = vec.GetProperty("x", BindingFlags.Public | BindingFlags.Instance);
                _vecY = vec.GetProperty("y", BindingFlags.Public | BindingFlags.Instance);
                _vecCtor = vec.GetConstructor(new[] { typeof(int), typeof(int) });
                return _vecX != null && _vecY != null && _vecCtor != null;
            }
            catch (Exception e)
            {
                ModPackLog.Warn("difficulty bind failed: " + e.Message);
                return false;
            }
        }

        public static int Apply()
        {
            RemoveAll();
            if (!Bind()) return 0;
            int applied = 0;
            try
            {
                Harmony.Patch(_createSwarm, new HarmonyMethod(typeof(NetDifficulty)
                    .GetMethod("CreateSwarmPrefix", BindingFlags.Public | BindingFlags.Static)), null);
                applied++;
            }
            catch (Exception e) { ModPackLog.Warn("difficulty patch failed: " + e.Message); }
            _applied = applied > 0;
            ModPackLog.Info("difficulty layer armed | hooks=" + applied);
            return applied;
        }

        public static void RemoveAll()
        {
            try { Harmony.UnpatchAll(HarmonyId); }
            catch (Exception) { }
            _applied = false;
        }

        /// <summary>
        /// Prefix on SwarmSpawner.CreateSwarm(IList&lt;GroupAmount&gt;). Replaces the list with
        /// scaled copies only in the authoritative room. Pressure scales group count once,
        /// leaving the native per-group size cap and the separate seat curve intact.
        /// </summary>
        public static void CreateSwarmPrefix(object[] __args)
        {
            try
            {
                if (!NetPatches.Hosting || __args == null || __args.Length == 0) return;
                float mult = Multiplier;
                int seats = Seats;
                int bases = NetBases.AliveCount < 1 ? 1 : NetBases.AliveCount;
                float amountMult = AmountMultiplier(seats, bases) * NetPact.Tide;
                if (Math.Abs(mult - 1f) <= 0.0001f && Math.Abs(amountMult - 1f) <= 0.0001f) return;
                IList source = __args[0] as IList;
                if (source == null || source.Count == 0) return;

                Type elem = null;
                for (int i = 0; i < source.Count; i++)
                    if (source[i] != null) { elem = source[i].GetType(); break; }
                if (elem == null) return;

                IList scaled = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(elem));
                for (int i = 0; i < source.Count; i++)
                {
                    object entry = source[i];
                    if (entry == null) continue;
                    object copy = CopyWithScale(entry, mult, amountMult);
                    if (copy != null) scaled.Add(copy);
                }
                if (scaled.Count == 0) return;
                __args[0] = scaled;
                ScaleCount++;
                ModPackLog.VerboseInfo("wave scaled groups x" + amountMult.ToString("0.##")
                                       + " size x" + mult.ToString("0.##")
                                       + " for " + seats + " seats");
            }
            catch (Exception e)
            {
                // A failed scale must never stop a wave: the vanilla list stays in place.
                ModPackLog.Warn("wave scale skipped: " + e.Message);
            }
        }

        private static object CopyWithScale(object entry, float mult, float amountMult)
        {
            Type t = entry.GetType();
            object copy = Activator.CreateInstance(t);
            FieldInfo[] fields = t.GetFields(BindingFlags.Public | BindingFlags.Instance);
            for (int i = 0; i < fields.Length; i++)
            {
                FieldInfo f = fields[i];
                if (f == _amountField || f == _sizeField)
                {
                    object v = f.GetValue(entry);
                    bool amount = ReferenceEquals(f, _amountField);
                    object scaledVec = ScaleVec(v, amount ? amountMult : mult, amount);
                    f.SetValue(copy, scaledVec ?? v);
                    continue;
                }
                try { f.SetValue(copy, f.GetValue(entry)); }
                catch (Exception) { }
            }
            return copy;
        }

        private static object ScaleVec(object vec, float mult, bool forAmount)
        {
            if (vec == null || _vecX == null || _vecY == null) return null;
            try
            {
                int x = Convert.ToInt32(_vecX.GetValue(vec, null));
                int y = Convert.ToInt32(_vecY.GetValue(vec, null));
                // The pair is a min/max range: scaling both keeps the spread, and scaling
                // the upper bound first avoids ending with min > max after rounding.
                int nx = forAmount ? ScaleGroupCount(x, mult) : ScaleSize(x, mult);
                int ny = forAmount ? ScaleGroupCount(y, mult) : ScaleSize(y, mult);
                if (ny < nx)
                {
                    int tmp = nx; nx = ny; ny = tmp;
                }
                return _vecCtor.Invoke(new object[] { nx, ny });
            }
            catch (Exception) { return null; }
        }
    }
}
