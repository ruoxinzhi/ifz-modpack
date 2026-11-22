using System;
using System.Reflection;

namespace IFZ.ModPack
{
    /// <summary>
    /// Game-side world bridge for player B's colony. Every path here has an
    /// official or NPC precedent in the corpus:
    /// - buildings: StructuresController.CreateStructure(draft) -> position ->
    ///   AdjustToTerrain -> Structure.BuildImmediately() -> ChangeTo(Completed)
    ///   (NpcZoneController:418-426 runs the identical triple for NPC camps)
    /// - squads: GameConsoleCommandHandler.SpawnSquadAt (line 857) ->
    ///   _groupBuilder...Build(draft) - the official runtime group builder
    /// - movement: Group.MoveTo(Vector3) (line 2887)
    /// Failures return human-readable errors instead of throwing: the wire
    /// carries them back as CmdResult(false) and the ledger keeps its money.
    /// </summary>
    public static class NetWorld
    {
        private static PropertyInfo _datasInstance;      // BuildingsDatas.Instance
        private static MethodInfo _draftById;            // GetPlaceableObjectDraftById
        private static MethodInfo _createStructure;      // StructuresController<T>.CreateStructure
        private static PropertyInfo _transform;          // Component.transform
        private static PropertyInfo _position;           // Transform.position
        private static MethodInfo _adjustTerrain;        // resolved per instance (production subtype)
        private static MethodInfo _buildNow;             // Structure.BuildImmediately
        private static FieldInfo _stateMachine;          // Structure.StateMachine (field, not property)
        private static MethodInfo _changeTo;             // StateMachine.ChangeTo(type)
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
                Type datas = ReflectionUtil.FindType("Data.Building.BuildingsDatas");
                if (datas == null) { _bindError = "BuildingsDatas missing"; return false; }
                _datasInstance = datas.GetProperty("Instance",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                _draftById = datas.GetMethod("GetPlaceableObjectDraftById",
                    BindingFlags.Public | BindingFlags.Instance);
                Type controller = ReflectionUtil.FindType(
                    "Gameplay.Rebuilding.Farmlands.FarmlandsController");
                if (controller != null)
                    _createStructure = controller.GetMethod("CreateStructure",
                        BindingFlags.Public | BindingFlags.Instance);
                Type structure = ReflectionUtil.FindType("Gameplay.Rebuilding.Structure");
                if (structure != null)
                {
                    // AdjustToTerrain is declared on the production subtype, not on Structure,
                    // so GetMethod on the base silently returned null and buildings just
                    // floated on uneven ground. Resolve it from the built object's real type.
                    _buildNow = structure.GetMethod("BuildImmediately",
                        BindingFlags.Public | BindingFlags.Instance);
                    // StateMachine is a FIELD on Structure (not a property). GetProperty
                    // always returned null, so the post-build "Constructed" transition never ran.
                    _stateMachine = structure.GetField("StateMachine",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                }
                Type component = ReflectionUtil.FindType("UnityEngine.Component");
                if (component != null)
                {
                    _transform = component.GetProperty("transform",
                        BindingFlags.Public | BindingFlags.Instance);
                    if (_transform != null)
                        _position = _transform.PropertyType.GetProperty("position",
                            BindingFlags.Public | BindingFlags.Instance);
                }
                Type stateType = ReflectionUtil.FindType(
                    "Gameplay.Rebuilding.StateMachine.StructureStateType");
                if (_stateMachine != null && stateType != null)
                {
                    MethodInfo[] methods = _stateMachine.FieldType.GetMethods(
                        BindingFlags.Public | BindingFlags.Instance);
                    foreach (MethodInfo m in methods)
                    {
                        if (m.Name != "ChangeTo") continue;
                        // ChangeTo(StructureStateType, bool silently = false). Looking for a
                        // one-parameter overload never matched, so the built structure kept
                        // its Constructing state on the guest.
                        ParameterInfo[] ps = m.GetParameters();
                        if (ps.Length >= 1 && ps[0].ParameterType == stateType)
                        {
                            _changeTo = m;
                            break;
                        }
                    }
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
                _bound = _datasInstance != null && _draftById != null
                         && _createStructure != null && _buildNow != null
                         && _transform != null && _position != null;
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
            _datasInstance = null;
            _draftById = _createStructure = null;
            _transform = _position = null;
            _adjustTerrain = _buildNow = null;
            _stateMachine = null;
            _changeTo = _spawnAt = _moveTo = null;
            _mainHq = null;
        }

        /// <summary>Place one finished building. Null = success; otherwise the reason.</summary>
        public static string CreateBuilding(string draftId, string kind, float x, float z)
        {
            if (!_bound) return "world bridge not bound";
            if (kind == "building")
                return "full buildings arrive in the next iteration";   // honest, wired later
            try
            {
                object datas = _datasInstance.GetValue(null, null);
                if (datas == null) return "no building catalogue";
                object draft = _draftById.Invoke(datas, new object[] { draftId });
                if (draft == null) return "unknown blueprint " + draftId;
                string controllerType = kind == "tower"
                    ? "Gameplay.Rebuilding.Towers.TowersController"
                    : "Gameplay.Rebuilding.Farmlands.FarmlandsController";
                object controller = GameBridge.Resolve(controllerType);
                if (controller == null) return "no " + kind + " controller in this scene";
                object structure = _createStructure.Invoke(controller, new[] { draft });
                if (structure == null) return "factory returned nothing";
                object transform = _transform.GetValue(structure, null);
                if (transform == null) return "no transform";
                _position.SetValue(transform, NewVector(x, 0f, z), null);
                // AdjustToTerrain lives on PlaceableProductionObject (farms, mines, towers).
                // Resolve it from the instance actually returned by the factory; base-type
                // lookup silently skipped it for exactly the structures that need it.
                MethodInfo adjust = structure.GetType().GetMethod("AdjustToTerrain",
                    BindingFlags.Public | BindingFlags.Instance);
                if (adjust != null) adjust.Invoke(structure, null);
                if (_buildNow != null) _buildNow.Invoke(structure, null);
                if (_changeTo != null && _stateMachine != null)
                {
                    object machine = _stateMachine.GetValue(structure);
                    // The finished state is "Completed"; the old "Constructed" made Enum.Parse
                    // throw, which the catch below turned into a bogus "build failed" notice.
                    object state = Enum.Parse(_changeTo.GetParameters()[0].ParameterType, "Completed");
                    if (machine != null && state != null)
                    {
                        ParameterInfo[] ps = _changeTo.GetParameters();
                        _changeTo.Invoke(machine, ps.Length >= 2
                            ? new object[] { state, true } : new object[] { state });
                    }
                }
                return null;
            }
            catch (Exception e)
            {
                return "build failed: " + e.Message;
            }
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
            if (!_bound || _moveTo == null || group == null) return;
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
