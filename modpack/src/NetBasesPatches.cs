using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace IFZ.ModPack
{
    /// <summary>
    /// Harmony/reflection shell for the two-base layer. Kept separate from the pure
    /// registry so the logic is testable offline without game assemblies.
    ///
    /// Three hooks, all on verified consumers:
    ///   1. Swarm.StartAttackingHq (prefix) - split groups between host/guest bases
    ///   2. GameOverController.HandleHqFallen (prefix) - only fail when both bases gone
    ///   3. Building.AdaptImmediately is called by Claim() (not a hook) to make a real HQ
    /// </summary>
    public static class NetBasesPatches
    {
        private const string HarmonyId = "ifz.modpack.bases";
        private static readonly Harmony Harmony = new Harmony(HarmonyId);
        private static bool _applied;

        private static Type _swarmType;
        private static Type _groupType;
        private static Type _handlerType;
        private static Type _buildingType;
        private static Type _structureType;
        private static Type _datasType;
        private static Type _styleEnum;
        private static FieldInfo _groupsField;
        private static MethodInfo _setTarget;
        private static PropertyInfo _targetHandlerProp;
        private static MethodInfo _getDraftById;
        private static PropertyInfo _datasInstance;
        private static MethodInfo _adaptImmediately;
        private static MethodInfo _getId;

        private static PropertyInfo _transform;
        private static MethodInfo _getPosition;
        private static PropertyInfo _buildingsInstance;
        private static MethodInfo _getBuildingsByPosition;
        private static PropertyInfo _isRuined;
        private static PropertyInfo _isDemolished;
        /// <summary>Supplies the current in-game day for the fallen marker.</summary>
        public static Func<int> CurrentDay;

        /// <summary>Set by NetPatches: only route when a coop session is live and hosting.</summary>
        public static Func<bool> Active;
        /// <summary>Resolve the live Structure for an owner's base (supplied by NetPatches).</summary>
        public static Func<string, object> StructureOf;

        public static bool Applied { get { return _applied; } }
        public static int HookCount { get { return _applied ? 2 : 0; } }

        public static bool Bind()
        {
            try
            {
                _swarmType = ReflectionUtil.FindType("Gameplay.Units.Swarms.Swarm");
                _groupType = ReflectionUtil.FindType("Gameplay.Units.Group");
                _handlerType = ReflectionUtil.FindType("Gameplay.Units.Enemy.TargetHandler");
                _buildingType = ReflectionUtil.FindType("Gameplay.Buildings.Building");
                _structureType = ReflectionUtil.FindType("Gameplay.Rebuilding.Structure");
                _datasType = ReflectionUtil.FindType("Data.Building.BuildingsDatas");
                if (_swarmType == null || _groupType == null || _handlerType == null)
                {
                    ModPackLog.Warn("two-base layer skipped: swarm/group/target types missing");
                    return false;
                }
                _groupsField = _swarmType.GetField("_groups", BindingFlags.NonPublic | BindingFlags.Instance);
                Type targetableType = ReflectionUtil.FindType("Gameplay.Units.Interfaces.ITargetable");
                const BindingFlags targetFlags = BindingFlags.Public | BindingFlags.Instance;
                _setTarget = null;
                if (targetableType != null)
                    _setTarget = _handlerType.GetMethod("SetTarget", targetFlags | BindingFlags.ExactBinding, null,
                        new Type[] { targetableType, typeof(bool), typeof(bool) }, null);
                else
                {
                    Type targetType = _buildingType ?? typeof(object);
                    foreach (MethodInfo candidate in _handlerType.GetMethods(targetFlags))
                    {
                        if (candidate.Name != "SetTarget") continue;
                        ParameterInfo[] ps = candidate.GetParameters();
                        if (ps.Length != 3 || ps[1].ParameterType != typeof(bool) ||
                            ps[2].ParameterType != typeof(bool) ||
                            !ps[0].ParameterType.IsAssignableFrom(targetType)) continue;
                        if (_setTarget != null)
                            throw new AmbiguousMatchException("multiple compatible SetTarget methods");
                        _setTarget = candidate;
                    }
                }
                _targetHandlerProp = _groupType.GetProperty("TargetHandler",
                    BindingFlags.Public | BindingFlags.Instance);

                if (_buildingType != null)
                {
                    _adaptImmediately = _buildingType.GetMethod("AdaptImmediately",
                        BindingFlags.Public | BindingFlags.Instance);
                    if (_adaptImmediately != null)
                    {
                        ParameterInfo[] ps = _adaptImmediately.GetParameters();
                        if (ps.Length > 1 && ps[1].ParameterType.IsEnum) _styleEnum = ps[1].ParameterType;
                    }
                }
                if (_datasType != null)
                {
                    _datasInstance = _datasType.GetProperty("Instance",
                        BindingFlags.Public | BindingFlags.Static);
                    _getDraftById = _datasType.GetMethod("GetPlaceableObjectDraftById",
                        BindingFlags.Public | BindingFlags.Instance);
                }
                if (_structureType != null)
                {
                    _isRuined = _structureType.GetProperty("IsRuined",
                        BindingFlags.Public | BindingFlags.Instance);
                    _isDemolished = _structureType.GetProperty("IsDemolished",
                        BindingFlags.Public | BindingFlags.Instance);
                    _getId = _structureType.GetMethod("GetId",
                        BindingFlags.Public | BindingFlags.Instance);
                    _getPosition = _structureType.GetProperty("Position",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance) == null
                        ? null : _structureType.GetProperty("Position",
                            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance).GetGetMethod(true);
                }
                Type blds = ReflectionUtil.FindType("Controllers.BuildingsController");
                if (blds != null)
                {
                    _buildingsInstance = blds.GetProperty("Instance",
                        BindingFlags.Public | BindingFlags.Static);
                    _getBuildingsByPosition = blds.GetMethod("GetBuildingsByPosition",
                        BindingFlags.Public | BindingFlags.Instance);
                }
                Type component = ReflectionUtil.FindType("UnityEngine.Component");
                if (component != null)
                {
                    _transform = component.GetProperty("transform",
                        BindingFlags.Public | BindingFlags.Instance);
                    if (_transform != null)
                        _getPosition = _transform.PropertyType.GetProperty("position",
                            BindingFlags.Public | BindingFlags.Instance).GetGetMethod(true);
                }
                return _groupsField != null && _setTarget != null && _targetHandlerProp != null;
            }
            catch (Exception e)
            {
                ModPackLog.Warn("two-base bind failed: " + e.Message);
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
                MethodInfo start = _swarmType.GetMethod("StartAttackingHq",
                    BindingFlags.Public | BindingFlags.Instance);
                if (start != null)
                {
                    Harmony.Patch(start,
                        new HarmonyMethod(typeof(NetBasesPatches)
                            .GetMethod("StartAttackingHqPrefix",
                                BindingFlags.Public | BindingFlags.Static)), null);
                    applied++;
                }
                Type over = ReflectionUtil.FindType("Controllers.GameOverController");
                if (over != null)
                {
                    MethodInfo fallen = over.GetMethod("HandleHqFallen",
                        BindingFlags.Public | BindingFlags.Instance);
                    if (fallen != null)
                    {
                        Harmony.Patch(fallen,
                            new HarmonyMethod(typeof(NetBasesPatches)
                                .GetMethod("HandleHqFallenPrefix",
                                    BindingFlags.Public | BindingFlags.Static)), null);
                        applied++;
                    }
                }
            }
            catch (Exception e)
            {
                ModPackLog.Warn("two-base patch failed: " + e.Message);
            }
            _applied = applied > 0;
            ModPackLog.Info("two-base layer armed | hooks=" + applied);
            return applied;
        }

        public static void RemoveAll()
        {
            try { Harmony.UnpatchAll(HarmonyId); }
            catch (Exception) { }
            _applied = false;
        }

        // --------------------------------------------------------------- claim

        /// <summary>
        /// Turn a picked, completed city building into a real HQ (bld_hq draft), then
        /// register it as this owner's base. AdaptImmediately is the exact call the game's
        /// own HqSetterController uses, so the result is a native, functional headquarters.
        /// Returns null on success or a plain-language refusal.
        /// </summary>
        public static string Claim(object building, string owner, float partialValue)
        {
            if (building == null) return "没有选中建筑";
            if (string.IsNullOrEmpty(owner)) return "没有归属方";
            if (_adaptImmediately == null || _datasType == null)
                return "认领接口未就绪";
            try
            {
                object datas = _datasInstance == null ? null : _datasInstance.GetValue(null, null);
                object draft = datas == null || _getDraftById == null
                    ? null : _getDraftById.Invoke(datas, new object[] { "bld_hq" });
                if (draft == null) return "找不到基地蓝图";

                if (_styleEnum == null) return "改造样式接口缺失";
                object style = Enum.ToObject(_styleEnum, 0); // Vertical
                object[] args = new object[_adaptImmediately.GetParameters().Length];
                args[0] = draft;
                args[1] = style;
                args[2] = partialValue;
                for (int i = 3; i < args.Length; i++)
                    args[i] = i == 3 ? (object)true : (i == 4 ? (object)true : null);
                _adaptImmediately.Invoke(building, args);

                string id = _getId == null ? null : _getId.Invoke(building, null) as string;
                float x, z;
                ReadPosition(building, out x, out z);
                if (string.IsNullOrEmpty(id)) id = owner + "@" + x.ToString("0") + "," + z.ToString("0");
                NetBases.Register(id, owner, x, z, building);
                ModPackLog.Info("base claimed: " + owner + " " + id);
                return null;
            }
            catch (Exception e)
            {
                return "认领失败：" + e.Message;
            }
        }

        /// <summary>
        /// Host side: find the building nearest a world point and claim it as an owner's
        /// base. This is what a guest claim order calls - the guest clicks the same city
        /// at the same coordinates, so the point identifies the same building.
        /// </summary>
        public static string ClaimAt(float x, float z, string owner, float partial)
        {
            if (_getBuildingsByPosition == null || _buildingsInstance == null)
                return "找楼接口未就绪";
            try
            {
                object controller = _buildingsInstance.GetValue(null, null);
                if (controller == null) return "没有建筑管理器";
                object vec = Activator.CreateInstance(ReflectionUtil.FindType("UnityEngine.Vector3"),
                    new object[] { x, 0f, z });
                object list = _getBuildingsByPosition.Invoke(controller, new object[] { vec, 12f });
                IEnumerable found = list as IEnumerable;
                object best = null;
                float bestD = float.MaxValue;
                if (found != null)
                    foreach (object b in found)
                    {
                        float bx, bz;
                        ReadPosition(b, out bx, out bz);
                        float d = (bx - x) * (bx - x) + (bz - z) * (bz - z);
                        if (d < bestD) { bestD = d; best = b; }
                    }
                if (best == null) return "这个位置没有可认领的楼";
                return Claim(best, owner, partial);
            }
            catch (Exception e) { return "认领失败：" + e.Message; }
        }

        private static void ReadPosition(object structure, out float x, out float z)
        {
            x = z = 0f;
            try
            {
                object v = _getPosition == null ? null : _getPosition.Invoke(structure, null);
                if (v is Vector3) { x = ((Vector3)v).x; z = ((Vector3)v).z; return; }
                if (_transform != null)
                {
                    object t = _transform.GetValue(structure, null);
                    v = _getPosition.Invoke(t, null);
                    if (v is Vector3) { x = ((Vector3)v).x; z = ((Vector3)v).z; }
                }
            }
            catch (Exception) { }
        }

        /// <summary>
        /// Host tick: detect a base building that has been ruined/demolished this frame and
        /// mark it fallen. Keeps the registry honest so the swarm split and defeat verdict
        /// follow the real world. Returns the number of bases that just fell.
        /// </summary>
        public static int Watch()
        {
            if (Active == null || !Active()) return 0;
            int fell = 0;
            for (int i = 0; i < NetBases.All.Count; i++)
            {
                NetBases.Base b = NetBases.All[i];
                if (!b.Alive || b.Structure == null) continue;
                bool dead = false;
                try
                {
                    if (_isRuined != null && (bool)_isRuined.GetValue(b.Structure, null)) dead = true;
                    if (_isDemolished != null && (bool)_isDemolished.GetValue(b.Structure, null)) dead = true;
                }
                catch (Exception) { }
                if (!dead) continue;
                int day = CurrentDay == null ? 0 : CurrentDay();
                NetBases.Fallen(b.Key, day);
                b.Structure = null;
                fell++;
                ModPackLog.Info("two-base: " + b.Owner + " base fell " + b.Key);
            }
            return fell;
        }

        // --------------------------------------------------------------- hooks

        /// <summary>
        /// Prefix on Swarm.StartAttackingHq. When the two-base layer is live, aim each group
        /// at its assigned base instead of the single static MainHeadquarter. Returning false
        /// suppresses the vanilla loop that would otherwise re-aim everyone at the one HQ.
        /// </summary>
        public static bool StartAttackingHqPrefix(object __instance)
        {
            if (Active == null || !Active() || NetBases.AliveCount < 2) return true;
            try
            {
                object groups = _groupsField.GetValue(__instance);
                if (groups == null) return false;
                NetBases.NextWave();
                int index = 0;
                foreach (object group in (IEnumerable)groups)
                {
                    string owner = NetBases.TargetOwner(index++);
                    object target = owner == null ? null : StructureOf == null ? null : StructureOf(owner);
                    if (target == null) continue;
                    object th = _targetHandlerProp.GetValue(group, null);
                    if (th != null && _setTarget != null) _setTarget.Invoke(th, new object[] { target, false, true });
                }
                // The spawn-time report had no targets yet; send the aimed wave now so
                // every guest rebuilds the same split instead of aiming at its own HQ.
                NetHorde.Report(__instance);
                return false;
            }
            catch (Exception e)
            {
                ModPackLog.Warn("two-base swarm split failed: " + e.Message);
                return true;
            }
        }

        /// <summary>
        /// Prefix on GameOverController.HandleHqFallen. A single base falling never ends the
        /// run when the two-base layer is live; only the last one does.
        /// </summary>
        public static bool HandleHqFallenPrefix()
        {
            if (Active == null || !Active()) return true;
            return NetBases.ShouldLose();
        }
    }
}
