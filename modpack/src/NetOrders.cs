using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;

namespace IFZ.ModPack
{
    /// <summary>
    /// The two squad orders the game already has, routed to the world that owns them.
    ///
    /// Why hook instead of a hotkey: the guest's world runs the same code, so clicking the
    /// ground and clicking "adapt" produce real native calls here too. Locally those calls
    /// move ghost units and burn a mirrored purse - the host never hears about them. So we
    /// intercept at the exact method the player's action reaches and forward the same
    /// order. The player uses the game, not a key.
    ///
    /// One hook:
    ///   SquadsController.MoveSelectedTo(Vector3) - the click/right-click that commands squads
    ///
    /// Adaptation (taking over a building) is already routed by NetNative's postfix on
    /// AdaptController.StartFullAdapt, so it needs nothing here.
    ///
    /// Both keep running locally after forwarding: the squad really walks on the guest's
    /// screen and the adaptation starts immediately, then the host's state corrects it.
    /// A press that waits for the round trip looks broken.
    ///
    /// <see cref="Mirror"/> guards the echo: state pushed *from* the host must never travel
    /// back as if the guest had ordered it.
    /// </summary>
    public static class NetOrders
    {
        private const string HarmonyId = "ifz.modpack.orders";
        private static readonly Harmony Harmony = new Harmony(HarmonyId);

        private static Type _squadsControllerType;
        private static FieldInfo _selectedSquads;
        private static MethodInfo _moveSelected;
        private static int _applied;
        private static int _mirror;

        /// <summary>True while this machine is a guest in a live session.</summary>
        public static Func<bool> GuestMode;
        /// <summary>Group -> wire handle, 0 when the group is not one we sync.</summary>
        public static Func<object, int> HandleOf;
        /// <summary>Send one squad's destination to the host.</summary>
        public static Action<int, float, float> SendMove;
        /// <summary>One line for the player.</summary>
        public static Action<string> Say;

        public static int HookCount { get { return _applied; } }

        /// <summary>State pushed from the host: run the native method, forward nothing.</summary>
        public static void BeginMirror() { _mirror++; }
        public static void EndMirror() { if (_mirror > 0) _mirror--; }

        private static void Notify(string text)
        {
            Action<string> say = Say;
            if (say != null) say(text);
        }

        private static bool IsGuest()
        {
            return GuestMode != null && GuestMode();
        }

        public static bool Bind()
        {
            try
            {
                _squadsControllerType = ReflectionUtil.FindType("Gameplay.Units.SquadsController");
                if (_squadsControllerType == null)
                {
                    ModPackLog.Warn("order layer skipped: SquadsController missing");
                    return false;
                }
                _selectedSquads = _squadsControllerType.GetField("_selectedSquads",
                    BindingFlags.NonPublic | BindingFlags.Instance);
                _moveSelected = _squadsControllerType.GetMethod("MoveSelectedTo",
                    BindingFlags.Public | BindingFlags.Instance, null,
                    new[] { typeof(UnityEngine.Vector3) }, null);
                return _moveSelected != null && _selectedSquads != null;
            }
            catch (Exception e)
            {
                ModPackLog.Warn("order bind failed: " + e.Message);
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
                Harmony.Patch(_moveSelected,
                    new HarmonyMethod(typeof(NetOrders)
                        .GetMethod("MoveSelectedPrefix", BindingFlags.Public | BindingFlags.Static)),
                    null);
                applied++;
            }
            catch (Exception e) { ModPackLog.Warn("order patch failed: " + e.Message); }
            _applied = applied;
            ModPackLog.Info("order layer armed | hooks=" + applied
                            + "（点地移动走原生入口，不再用快捷键）");
            return applied;
        }

        public static void RemoveAll()
        {
            try { Harmony.UnpatchAll(HarmonyId); }
            catch (Exception) { }
            _applied = 0;
            _mirror = 0;
        }

        /// <summary>
        /// The player clicked the ground with squads selected. Forward one destination per
        /// squad and let the local native call run, so the walk starts on this screen too.
        /// </summary>
        public static bool MoveSelectedPrefix(object __instance, UnityEngine.Vector3 target)
        {
            if (!IsGuest() || _mirror > 0) return true;
            try
            {
                IEnumerable selected = _selectedSquads.GetValue(__instance) as IEnumerable;
                if (selected == null) return true;
                int sent = Forward(selected, HandleOf, SendMove, target.x, target.z);
                if (sent > 0) Notify("移动命令已发给房主（" + sent + " 支队伍）");
            }
            catch (Exception e) { ModPackLog.Warn("move order hook: " + e.Message); }
            // Let the native move run: the guest's screen must not wait for a round trip.
            return true;
        }

        /// <summary>
        /// Forward every selected squad we have a handle for. Pure: the prefix is a shell,
        /// so the rule "skip groups the host does not know, skip nothing else" is asserted
        /// offline instead of hoped for.
        /// </summary>
        public static int Forward(IEnumerable selected, Func<object, int> handleOf,
                                  Action<int, float, float> send, float x, float z)
        {
            if (selected == null || handleOf == null || send == null) return 0;
            int sent = 0;
            foreach (object group in selected)
            {
                if (group == null) continue;
                int handle = handleOf(group);
                if (handle == 0) continue;
                send(handle, x, z);
                sent++;
            }
            return sent;
        }

    }
}
