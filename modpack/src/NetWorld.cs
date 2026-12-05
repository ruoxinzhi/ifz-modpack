using System;
using System.Reflection;

namespace IFZ.ModPack
{
    /// <summary>
    /// Game-side world bridge for player B's colony. Every path here has an
    /// official or NPC precedent in the corpus:
    /// - already paid legacy buildings: NetBuild's registered native placement
    ///   and completion path, preserving geometry and the original paid price
    /// - squads: GameConsoleCommandHandler.SpawnSquadAt (line 857) ->
    ///   _groupBuilder...Build(draft) - the official runtime group builder
    /// - movement: Group.MoveTo(Vector3) (line 2887)
    /// Failures return human-readable errors instead of throwing: the wire
    /// carries them back as CmdResult(false) and the ledger keeps its money.
    /// </summary>
    public static class NetWorld
    {
        private static PropertyInfo _transform;          // Component.transform
        private static PropertyInfo _position;           // Transform.position
        private static MethodInfo _spawnAt;              // GameConsoleCommandHandler.SpawnSquadAt
        private static MethodInfo _moveTo;               // Group.MoveTo
        private static PropertyInfo _mainHq;             // HqController.MainHq
        private static bool _bound;
        private static string _bindError = "";

        public static bool Bind()
        {
            _bound = false;
            _bindError = "";
            try
            {
                Type component = ReflectionUtil.FindType("UnityEngine.Component");
                if (component != null)
                {
                    _transform = component.GetProperty("transform",
                        BindingFlags.Public | BindingFlags.Instance);
                    if (_transform != null)
                        _position = _transform.PropertyType.GetProperty("position",
                            BindingFlags.Public | BindingFlags.Instance);
                }
                Type handler = ReflectionUtil.FindType("Commands.GameConsoleCommandHandler");
                if (handler != null)
                    _spawnAt = handler.GetMethod("SpawnSquadAt",
                        BindingFlags.Public | BindingFlags.Instance);
                Type groupType = ReflectionUtil.FindType("Gameplay.Units.Group");
                if (groupType != null)
                    _moveTo = groupType.GetMethod("MoveTo",
                        BindingFlags.Public | BindingFlags.Instance);
                Type hq = ReflectionUtil.FindType("Controllers.HqController");
                if (hq != null)
                    _mainHq = hq.GetProperty("MainHq",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                _bound = _transform != null && _position != null;
                return _bound;
            }
            catch (Exception e)
            {
                _bindError = e.Message;
                return false;
            }
        }

        public static string BindError { get { return _bindError; } }

        public static void Unbind()
        {
            _bound = false;
            _transform = _position = null;
            _spawnAt = _moveTo = null;
            _mainHq = null;
        }

        /// <summary>Place one finished building. Null = success; otherwise the reason.</summary>
        public static string CreateBuilding(string draftId, string kind, float x, float z,
                                            float rotation = 0f, float scaleX = 1f)
        {
            return NetBuild.CompletePaidLegacy(draftId, kind, x, z, rotation, scaleX);
        }

        /// <summary>Spawn one of B's squads; returns its wire handle (0 = refused).</summary>
        public static int SpawnSquad(string draftName, float x, float z, int count)
        {
            if (!_bound || _spawnAt == null) return 0;
            try
            {
                object handler = GameBridge.Resolve("Commands.GameConsoleCommandHandler");
                if (handler == null) return 0;
                Type vehicleEnum = (ReflectionUtil.FindType("Gameplay.Vehicles.VehicleType")
                                    ?? ReflectionUtil.FindType("Gameplay.Units.VehicleType"));
                if (vehicleEnum == null) return 0;
                object none = Enum.Parse(vehicleEnum, "None");
                object group = _spawnAt.Invoke(handler, new[]
                {
                    NewVector(x, 0f, z), (object)Math.Max(1, count), none
                });
                if (group == null) return 0;
                NetLabor.Enlist(group);          // B's builders, not A's roster
                return NetHost.HandleOf(group);
            }
            catch (Exception e)
            {
                ModPackLog.Warn("squad spawn: " + e.Message);
                return 0;
            }
        }

        /// <summary>Group.MoveTo(Vector3) - the official walking order.</summary>
        public static void MoveGroup(object group, float x, float z)
        {
            if (!_bound || _moveTo == null || group == null)
                throw new InvalidOperationException("小队移动接口尚未就绪，请稍后重试");
            _moveTo.Invoke(group, new[] { NewVector(x, 0f, z) });
        }

        /// <summary>World anchor for the board and default placements.</summary>
        public static bool HqPosition(out float x, out float z)
        {
            x = z = 0f;
            try
            {
                object controller = GameBridge.Resolve("Controllers.HqController");
                if (controller == null || _mainHq == null) return false;
                object hq = _mainHq.GetValue(controller, null);
                if (hq == null) return false;
                object transform = _transform.GetValue(hq, null);
                object v = transform == null || _position == null
                    ? null : _position.GetValue(transform, null);
                if (v == null) return false;
                UnityEngine.Vector3 p = (UnityEngine.Vector3)v;
                x = p.x;
                z = p.z;
                return true;
            }
            catch (Exception) { return false; }
        }

        private static object NewVector(float x, float y, float z)
        {
            Type vt = ReflectionUtil.FindType("UnityEngine.Vector3");
            return Activator.CreateInstance(vt, x, y, z);
        }
    }
}
