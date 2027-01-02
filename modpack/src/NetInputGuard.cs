using System;
using System.Reflection;

namespace IFZ.ModPack
{
    /// <summary>
    /// Keeps the guest from changing its own copy of the world.
    ///
    /// A frozen guest can still open the game's build menu and place a wall; that wall
    /// would exist only on the guest's machine, never on the host's, and the two
    /// screens would disagree for good. Every placement and adaptation goes through
    /// one entry - CursorsManager.SelectCursor (CursorsManager.cs:153), the same call
    /// the vanilla menu buttons make - so blocking that entry while frozen closes the
    /// hole in one place.
    ///
    /// Cursors that do not change the world (default/empty) pass through untouched, so
    /// the guest can still look around and open panels.
    /// </summary>
    public static class NetInputGuard
    {
        private const string HarmonyId = "ifz.modpack.net";

        private static HarmonyLib.Harmony _harmony;
        private static bool _warned;

        public static bool Installed { get { return _harmony != null; } }

        public static bool Install()
        {
            if (_harmony != null) return true;
            try
            {
                Type manager = ReflectionUtil.FindType("GameInput.CursorsManager");
                Type cursor = (ReflectionUtil.FindType("GameInput.Interfaces.ICursor")
                              ?? ReflectionUtil.FindType("GameInput.ICursor"));
                if (manager == null || cursor == null) return false;
                MethodInfo target = manager.GetMethod("SelectCursor",
                    BindingFlags.Public | BindingFlags.Static, null,
                    new[] { cursor, typeof(bool) }, null);
                if (target == null) return false;
                MethodInfo prefix = typeof(NetInputGuard).GetMethod("Prefix",
                    BindingFlags.NonPublic | BindingFlags.Static);
                if (prefix == null) return false;
                _harmony = new HarmonyLib.Harmony(HarmonyId);
                _harmony.Patch(target, new HarmonyLib.HarmonyMethod(prefix), null);
                ModPackLog.Info("guest input guard installed");
                return true;
            }
            catch (Exception e)
            {
                ModPackLog.Warn("guest input guard: " + e.Message);
                _harmony = null;
                return false;
            }
        }

        public static void Uninstall()
        {
            if (_harmony == null) return;
            try { _harmony.UnpatchAll(HarmonyId); }
            catch (Exception) { }
            _harmony = null;
        }

        /// <summary>
        /// True while this machine must not change its own copy of the world. Set by the
        /// facade to "I am the guest of a live session", so the guard works whether or
        /// not the guest's clock could be driven (a guest that follows the host's clock
        /// is not frozen, and would otherwise be free to build locally).
        /// </summary>
        public static Func<bool> Restricted;
        public static Func<bool> CanSend;

        /// <summary>True = the switch may happen.</summary>
        private static bool Prefix(object __0)
        {
            bool restricted = Restricted != null ? Restricted() : NetFreeze.Frozen;
            if (!restricted) return true;
            string name = __0 == null ? null : __0.GetType().Name;
            if (CanSend != null && !CanSend() && (BlockedName(name) || BlockedWhenRouting(name)))
            {
                NetPatches.PushNotice("世界尚未同步，暂时不能建造或改造。");
                return false;
            }
            if (NetHeadquarters.Selecting && (name == "StartAdaptHqCursor"
                || name == "HorizontalAdaptHqCursor")) return true;
            bool blocked = NetNative.Installed
                ? BlockedWhenRouting(name, NetNative.PartialLive, NetNative.WallLive)
                : BlockedName(name);
            if (!blocked) return true;
            NetPatches.PushNotice("这一步只能在房主那边做");
            if (!_warned)
            {
                ModPackLog.Info("guest: local world change refused, it has to happen on the host");
                _warned = true;
            }
            return false;
        }

        /// <summary>
        /// Which cursors can change the world. Name-based on purpose: the placement
        /// cursors are the ones the vanilla menu creates, and this must compile
        /// without the game's assemblies.
        /// </summary>
        public static bool Blocked(object cursor)
        {
            return cursor != null && BlockedName(cursor.GetType().Name);
        }

        /// <summary>
        /// Once the native menu is hooked, nearly every cursor is safe: its result is
        /// turned into an order (NetNative). Only the flows that create local state we do
        /// not forward stay refused: partial / vertical adaptation (the drag-a-floor
        /// flow), custom buildings, and splitting a building into apartments.
        /// </summary>
        public static bool BlockedWhenRouting(string name)
        {
            return BlockedWhenRouting(name, false, false);
        }

        /// <summary>
        /// Each cursor is allowed exactly when the path it feeds is being forwarded.
        /// Refusing a cursor whose result we forward would be a lie; allowing one whose
        /// result we cannot forward would fork the world.
        /// </summary>
        public static bool BlockedWhenRouting(string name, bool partialLive, bool wallLive)
        {
            if (string.IsNullOrEmpty(name)) return false;
            if (name.IndexOf("AreaDeconstruct", StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
            bool partial = name.IndexOf("PartialAdapt", StringComparison.OrdinalIgnoreCase) >= 0
                           || name.IndexOf("VerticalAdapt", StringComparison.OrdinalIgnoreCase) >= 0;
            if (partial) return !partialLive;
            bool wall = name.IndexOf("Wall", StringComparison.OrdinalIgnoreCase) >= 0;
            if (wall) return !wallLive;
            return name.IndexOf("CustomBuilding", StringComparison.OrdinalIgnoreCase) >= 0
                   || name.IndexOf("BuildingSplit", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>Same rule, by type name - pure and asserted offline.</summary>
        public static bool BlockedName(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            return name.IndexOf("Adapt", StringComparison.OrdinalIgnoreCase) >= 0
                   || name.IndexOf("PlaceObject", StringComparison.OrdinalIgnoreCase) >= 0
                   || name.IndexOf("WallCursor", StringComparison.OrdinalIgnoreCase) >= 0
                   || name.IndexOf("TowerCursor", StringComparison.OrdinalIgnoreCase) >= 0
                   || name.IndexOf("GateCursor", StringComparison.OrdinalIgnoreCase) >= 0
                   || name.IndexOf("FishermanCursor", StringComparison.OrdinalIgnoreCase) >= 0;
        }
    }
}
