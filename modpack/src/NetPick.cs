using System;
using System.Reflection;
using HarmonyLib;

namespace IFZ.ModPack
{
    /// <summary>
    /// Remembers the last building the player opened a structure panel on.
    ///
    /// Why: "claim this building as my headquarters" has no native button, and it must not
    /// need one either - the player already selects a building to look at it. Keeping the
    /// last one lets the 联机 entry in the pause menu act on "the building I just had open"
    /// instead of asking for a cursor coordinate while a menu covers the screen.
    ///
    /// The hook is a postfix on SpecificPanelInfo.PreparePanel, and only structure panels
    /// (NewStructurePanelInfo) are recorded: squad and swarm panels pass different objects.
    /// </summary>
    public static class NetPick
    {
        private const string HarmonyId = "ifz.modpack.pick";
        private static readonly Harmony Harmony = new Harmony(HarmonyId);

        private static Type _basePanelType;
        private static Type _structurePanelType;
        private static int _applied;

        /// <summary>The last Structure a structure panel was opened on, or null.</summary>
        public static object Last;

        public static int HookCount { get { return _applied; } }

        public static void Reset() { Last = null; }

        public static int Apply()
        {
            RemoveAll();
            try
            {
                _basePanelType = ReflectionUtil.FindType("UI.InfoPanels.SpecificPanelInfo");
                _structurePanelType = ReflectionUtil.FindType("UI.InfoPanels.NewStructurePanelInfo");
                if (_basePanelType == null || _structurePanelType == null)
                {
                    ModPackLog.Warn("pick layer skipped: panel types missing");
                    return 0;
                }
                MethodInfo prepare = _basePanelType.GetMethod("PreparePanel",
                    BindingFlags.Public | BindingFlags.Instance);
                if (prepare == null) return 0;
                Harmony.Patch(prepare, null,
                    new HarmonyMethod(typeof(NetPick)
                        .GetMethod("PreparePostfix", BindingFlags.Public | BindingFlags.Static)));
                _applied = 1;
                ModPackLog.Info("pick layer armed（记住最近打开的建筑面板）");
                return 1;
            }
            catch (Exception e)
            {
                ModPackLog.Warn("pick patch failed: " + e.Message);
                return 0;
            }
        }

        public static void RemoveAll()
        {
            try { Harmony.UnpatchAll(HarmonyId); }
            catch (Exception) { }
            _applied = 0;
            Last = null;
        }

        /// <summary>
        /// Postfix on the shared PreparePanel: keep the structure, ignore the rest.
        /// __0 is the panel's argument (a Structure for building panels).
        /// </summary>
        public static void PreparePostfix(object __instance, object __0)
        {
            try
            {
                if (__instance == null || __0 == null) return;
                if (_structurePanelType == null
                    || !_structurePanelType.IsInstanceOfType(__instance)) return;
                Last = __0;
            }
            catch (Exception) { }
        }

        /// <summary>World position of a Structure, by property or transform.</summary>
        public static bool PositionOf(object structure, out float x, out float z)
        {
            x = z = 0f;
            if (structure == null) return false;
            try
            {
                Type building = ReflectionUtil.FindType("Gameplay.Buildings.Building");
                PropertyInfo pos = building == null ? null : building.GetProperty("Position",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (pos != null)
                {
                    object v = pos.GetValue(structure, null);
                    if (v != null)
                    {
                        UnityEngine.Vector3 p = (UnityEngine.Vector3)v;
                        x = p.x; z = p.z;
                        return true;
                    }
                }
                Type component = ReflectionUtil.FindType("UnityEngine.Component");
                object t = Member(structure, component, "transform");
                if (t == null) return false;
                object vv = Member(t, t.GetType(), "position");
                if (vv == null) return false;
                UnityEngine.Vector3 q = (UnityEngine.Vector3)vv;
                x = q.x; z = q.z;
                return true;
            }
            catch (Exception) { return false; }
        }

        private static object Member(object target, Type type, string name)
        {
            if (target == null || type == null) return null;
            try
            {
                PropertyInfo p = type.GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
                if (p != null) return p.GetValue(target, null);
                FieldInfo f = type.GetField(name, BindingFlags.Public | BindingFlags.Instance);
                return f == null ? null : f.GetValue(target);
            }
            catch (Exception) { return null; }
        }
    }
}
