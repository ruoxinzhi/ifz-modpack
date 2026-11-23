using System;
using System.Reflection;
using HarmonyLib;

namespace IFZ.ModPack
{
    /// <summary>
    /// Overwatch layer: the vanilla view-range system already rewards being inside a
    /// building (CharactersConfig.CalculateViewRange adds a per-height structure bonus to
    /// the fog-of-war radius, refreshed at sunrise/sunset), but it treats every survivor
    /// identically and opens up on the smallest shed.
    ///
    /// This layer gives the mechanic real tactical shape:
    ///  - only SOLDIERS (Character.IsSoldier) benefit - observation is a trained skill;
    ///  - the building must be tall (GetHeight >= MinHeightMeters) - a rooftop matters;
    ///  - the bonus is stronger at night - high ground is worth most when visibility drops,
    ///    which makes dawn/dusk (the vanilla refresh points) an actual tactical decision.
    ///
    /// Hook: postfix on CharactersConfig.CalculateViewRange - it multiplies the final view
    /// radius and returns; the vanilla refresh cadence (sunrise/sunset) re-runs it, so the
    /// day/night difference applies itself with no extra ticking.
    /// </summary>
    [Serializable]
    public class OverwatchSection
    {
        /// <summary>OFF by default so a new section never changes existing test contracts.</summary>
        public bool Enabled = false;
        /// <summary>Extra view-radius multiplier for a soldier garrisoned in a tall building, day.</summary>
        public float SoldierDayBonus = 0.25f;
        /// <summary>Same, at night - high ground matters most in the dark.</summary>
        public float SoldierNightBonus = 0.5f;
        /// <summary>Minimum building height (meters) that counts as an observation post.</summary>
        public float MinHeightMeters = 9f;
        /// <summary>Defence-tower reach multiplier (the vanilla research enum has no tower
        /// entry, so this ships as a mod doctrine knob; 0 = vanilla reach).</summary>
        public float TowerReachBonus = 0f;
    }

    public static class OverwatchPatches
    {
        private const string HarmonyId = "ifz.modpack.overwatch";
        private static readonly Harmony Harmony = new Harmony(HarmonyId);
        private static bool _applied;
        private static OverwatchSection _s;

        // reflection handles - types and member infos, safe to cache across maps (F-013:
        // these are type-level facts, never game state)
        private static PropertyInfo _isSoldier;
        private static MemberInfo _enterable;
        private static Type _structureType;
        private static MethodInfo _getHeight;
        private static MethodInfo _isNight;
        private static bool _membersReady;
        private static bool _towerReady;
        private static MethodInfo _updateFov;
        private static FieldInfo _fovField;
        private static FieldInfo _collisionField;

        public static bool Applied { get { return _applied; } }

        /// <summary>Test seam: when set, overrides the TimeController.IsNight probe (the
        /// offline host has no TimeController type at all).</summary>
        public static bool? NightOverrideForTest;

        public static int Apply(ModPackConfig cfg)
        {
            RemoveAll();
            if (cfg == null || !cfg.Enabled) return 0;
            OverwatchSection section = cfg.Overwatch;
            if (section == null || !section.Enabled)
            {
                ModPackLog.VerboseInfo("overwatch disabled by config");
                return 0;
            }
            _s = section;
            int applied = 0;

            if (!EnsureMembers())
            {
                ModPackLog.Warn("overwatch unavailable: view-range consumer not found, vanilla stays");
                return 0;
            }

            Type charactersConfig = ReflectionUtil.FindType(
                "Gameplay.Units.Characters.CharactersConfig");
            if (charactersConfig == null)
            {
                ModPackLog.Warn("overwatch unavailable: CharactersConfig not found");
                return 0;
            }
            MethodInfo calc = charactersConfig.GetMethod("CalculateViewRange",
                BindingFlags.Public | BindingFlags.Instance);
            if (calc == null)
            {
                ModPackLog.Warn("overwatch unavailable: CalculateViewRange not found");
                return 0;
            }

            Harmony.Patch(calc, null, new HarmonyMethod(typeof(OverwatchPatches)
                .GetMethod("CalculateViewRangePostfix", BindingFlags.Public | BindingFlags.Static)));
            applied++;
            if (section.TowerReachBonus > 0f && PrepareTowerMembers())
            {
                Harmony.Patch(_updateFov, null, new HarmonyMethod(typeof(OverwatchPatches)
                    .GetMethod("UpdateFieldOfViewPostfix", BindingFlags.Public | BindingFlags.Static)));
                applied++;
                ModPackLog.Info("tower doctrine armed | reach x"
                                + (1f + section.TowerReachBonus).ToString("0.00"));
            }
            _applied = true;
            ModPackLog.Info("overwatch armed | day=+" + (section.SoldierDayBonus * 100f).ToString("0") + "%"
                            + " night=+" + (section.SoldierNightBonus * 100f).ToString("0") + "%"
                            + " minHeight=" + section.MinHeightMeters.ToString("0") + "m");
            return 1;
        }

        public static void RemoveAll()
        {
            try { Harmony.UnpatchAll(HarmonyId); }
            catch (Exception e) { ModPackLog.Warn("overwatch unpatch failed: " + e.Message); }
            _applied = false;
            _s = null;
            NightOverrideForTest = null;
            _isSoldier = null;
            _enterable = null;
            _structureType = null;
            _getHeight = _isNight = null;
            _membersReady = false;
            _towerReady = false;
            _updateFov = null;
            _fovField = null;
            _collisionField = null;
        }

        private static bool EnsureMembers()
        {
            if (_membersReady) return true;
            _membersReady = PrepareMembers();
            return _membersReady;
        }

        /// <summary>True while the character is inside an enterable structure - the shared
        /// garrison probe for the cover and ambush mechanics (combat layer reuses this).</summary>
        public static bool IsGarrisoned(object character)
        {
            try
            {
                if (!EnsureMembers() || character == null) return false;
                object enterable = ReadMember(character, _enterable);
                return enterable != null && _structureType.IsInstanceOfType(enterable);
            }
            catch (Exception) { return false; }
        }

        private static bool PrepareTowerMembers()
        {
            if (_towerReady) return true;
            try
            {
                Type sdm = ReflectionUtil.FindType("Gameplay.Rebuilding.Towers.StructureDefenceModule");
                if (sdm == null) return false;
                _updateFov = sdm.GetMethod("UpdateFieldOfView",
                    BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
                _fovField = sdm.GetField("fieldOfViewVisualizer",
                    BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
                _collisionField = sdm.GetField("collisionDetector",
                    BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
                if (_updateFov == null || _fovField == null || _collisionField == null) return false;
                _towerReady = true;
                return true;
            }
            catch (Exception) { return false; }
        }

        public static void UpdateFieldOfViewPostfix(object __instance)
        {
            OverwatchSection s = _s;
            if (s == null || s.TowerReachBonus <= 0f || __instance == null) return;
            try
            {
                float reach = 1f + s.TowerReachBonus;
                object visualizer = _fovField.GetValue(__instance);
                if (visualizer != null)
                {
                    FieldInfo vr = visualizer.GetType().GetField("ViewRadius",
                        BindingFlags.Public | BindingFlags.Instance);
                    float radius = vr != null ? (float)vr.GetValue(visualizer) : 0f;
                    if (vr != null && radius > 0f) vr.SetValue(visualizer, radius * reach);
                }
                object detector = _collisionField.GetValue(__instance);
                if (detector != null)
                {
                    // Collider/radius can be properties or fields depending on the build
                    PropertyInfo colliderProp = detector.GetType().GetProperty("Collider",
                        BindingFlags.Public | BindingFlags.Instance);
                    FieldInfo colliderField = colliderProp == null
                        ? detector.GetType().GetField("Collider",
                            BindingFlags.Public | BindingFlags.Instance)
                        : null;
                    object col = colliderProp != null
                        ? colliderProp.GetValue(detector, null)
                        : (colliderField != null ? colliderField.GetValue(detector) : null);
                    if (col != null)
                    {
                        Type colType = col.GetType();
                        MemberInfo radius = (MemberInfo)colType.GetProperty("radius",
                            BindingFlags.Public | BindingFlags.Instance)
                            ?? (MemberInfo)colType.GetField("radius",
                                BindingFlags.Public | BindingFlags.Instance);
                        if (radius == null) return;
                        float r = 0f;
                        PropertyInfo radProp = radius as PropertyInfo;
                        FieldInfo radField = radius as FieldInfo;
                        if (radProp != null) r = (float)radProp.GetValue(col, null);
                        else if (radField != null) r = (float)radField.GetValue(col);
                        if (r > 0f)
                        {
                            if (radProp != null) radProp.SetValue(col, r * reach, null);
                            else if (radField != null) radField.SetValue(col, r * reach);
                        }
                    }
                }
            }
            catch (Exception)
            {
                // tower reach is a bonus - a hiccup must never break weapon selection
            }
        }

        private static bool PrepareMembers()
        {
            try
            {
                Type character = ReflectionUtil.FindType("Gameplay.Units.Characters.Character");
                if (character == null) return false;
                _isSoldier = character.GetProperty("IsSoldier",
                    BindingFlags.Public | BindingFlags.Instance);
                // Enterable is a property on some builds and a field on others - probe both.
                _enterable = (MemberInfo)character.GetProperty("Enterable",
                    BindingFlags.Public | BindingFlags.Instance)
                    ?? (MemberInfo)character.GetField("Enterable",
                        BindingFlags.Public | BindingFlags.Instance);
                _structureType = ReflectionUtil.FindType("Gameplay.Rebuilding.Structure");
                if (_isSoldier == null || _enterable == null || _structureType == null) return false;
                // GetHeight is protected virtual (Structure.cs:771): asking for public
                // members only returned null, and that one miss switched off the whole
                // layer - day/night view range and tower reach never armed at all.
                _getHeight = _structureType.GetMethod("GetHeight",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (_getHeight == null) return false;

                Type timeController = ReflectionUtil.FindType("Controllers.Time.TimeController");
                _isNight = timeController != null
                    ? timeController.GetMethod("IsNight",
                        BindingFlags.Public | BindingFlags.Static)
                    : null;   // missing night probe -> day bonus always applies
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static object ReadMember(object obj, MemberInfo member)
        {
            if (member == null || obj == null) return null;
            PropertyInfo pi = member as PropertyInfo;
            if (pi != null) return pi.GetValue(obj, null);
            FieldInfo fi = member as FieldInfo;
            return fi != null ? fi.GetValue(obj) : null;
        }

        private static bool IsNightNow()
        {
            if (NightOverrideForTest.HasValue) return NightOverrideForTest.Value;
            try { return _isNight != null && (bool)_isNight.Invoke(null, null); }
            catch (Exception) { return false; }
        }

        public static void CalculateViewRangePostfix(object character, ref float __result)
        {
            if (_s == null || character == null) return;
            try
            {
                if (_isSoldier == null || !(bool)_isSoldier.GetValue(character, null)) return;
                if (_enterable == null) return;
                object enterable = ReadMember(character, _enterable);
                if (enterable == null) return;
                if (_structureType == null || !_structureType.IsInstanceOfType(enterable)) return;
                float height = (float)_getHeight.Invoke(enterable, null);
                if (height < _s.MinHeightMeters) return;
                float bonus = IsNightNow() ? _s.SoldierNightBonus : _s.SoldierDayBonus;
                __result *= 1f + bonus;
            }
            catch (Exception)
            {
                // never break the vanilla view computation over a mod hiccup
            }
        }
    }
}
