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
        private static int _hookCount;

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
        /// <summary>Supplies the current in-game day for the fallen marker.</summary>
        public static Func<int> CurrentDay;

        /// <summary>Set by NetPatches: only route when a coop session is live and hosting.</summary>
        public static Func<bool> Active;
        /// <summary>Resolve the live Structure for an owner's base (supplied by NetPatches).</summary>
        public static Func<string, object> StructureOf;

        public static bool Applied { get { return _applied; } }
        public static int HookCount { get { return _hookCount; } }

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
                    if (_transform != null && _getPosition == null)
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
                Type rooms = ReflectionUtil.FindType("Controllers.StockroomsController");
                MethodInfo addRoom = rooms == null ? null : rooms.GetMethod("TryAddStockroom",
                    BindingFlags.NonPublic | BindingFlags.Instance);
                if (addRoom != null)
                {
                    Harmony.Patch(addRoom, new HarmonyMethod(typeof(NetBasesPatches)
                        .GetMethod("StockroomPrefix")), null);
                    applied++;
                }
            }
            catch (Exception e)
            {
                ModPackLog.Warn("two-base patch failed: " + e.Message);
            }
            _applied = applied > 0;
            _hookCount = applied;
            ModPackLog.Info("two-base layer armed | hooks=" + applied);
            return applied;
        }

        public static void RemoveAll()
        {
            try { Harmony.UnpatchAll(HarmonyId); }
            catch (Exception) { }
            _applied = false;
            _hookCount = 0;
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
            return ClaimBuilding(building, owner, partialValue, false);
        }

        private static string ClaimBuilding(object building, string owner, float partialValue,
                                            bool horizontal, float length = 0f, float rotation = 0f)
        {
            if (building == null) return "没有选中建筑";
            if (string.IsNullOrEmpty(owner)) return "没有归属方";
            if (float.IsNaN(partialValue) || float.IsInfinity(partialValue)
                || partialValue <= 0f || partialValue > 1f || !ValidGeometry(length, rotation)) return "总部面积无效";
            if (_adaptImmediately == null || _datasType == null)
                return "认领接口未就绪";
            string keep = NetCoop.CurrentOwner;
            NetCoop.Enter(owner);
            NetAdopt.NativeMutation before = null;
            bool nativeCompleted = false;
            object previous = null;
            try
            {
                string id = _getId == null ? null : _getId.Invoke(building, null) as string;
                if (string.IsNullOrEmpty(id)) return "这栋建筑没有有效编号";
                NetBases.Base existing = NetBases.Find(id);
                if (existing != null && existing.Owner != owner) return "这座总部属于其他玩家";
                string assigned = NetCoop.OwnerOfStructure(building);
                if (assigned != null && assigned != owner) return "这栋建筑属于其他玩家";
                if (NetAdopt.RecoveryPending(id, owner, "bld_hq"))
                    return "上次总部转换的原建筑尚未恢复，请等待恢复或点击重试建筑恢复";
                if (HasIncompleteHeadquarters(owner, id))
                    return "你上次选定的总部尚未完成初始化，请重新选择那栋总部继续恢复";
                bool alreadyHq = CompletedHeadquarters(building);
                PropertyInfo claimed = building.GetType().GetProperty("IsClaimedByPlayer");
                if (claimed != null && (bool)claimed.GetValue(building, null) && !(alreadyHq && assigned == owner))
                    return "这栋建筑已被占用，请选择一栋空楼";
                if (!NetTreasury.Native) return "独立库房尚未就绪，请稍后重试";
                object datas = _datasInstance == null ? null : _datasInstance.GetValue(null, null);
                object draft = datas == null || _getDraftById == null
                    ? null : _getDraftById.Invoke(datas, new object[] { "bld_hq" });
                if (draft == null) return "找不到基地蓝图";
                object warehouse = null;
                NetBases.Base home = NetBases.Of(owner);
                if (home != null && home.Key != id)
                {
                    previous = GameBridge.Alive(home.Structure) ? home.Structure : FindBuilding(home.Key);
                    if (!GameBridge.Alive(previous) || NetHeadquarters.Key(previous) != home.Key
                        || !CompletedHeadquarters(previous))
                        return "请等原总部恢复正常后再迁移";
                    warehouse = _getDraftById.Invoke(datas, new object[] { "bld_warehouse" });
                    if (warehouse == null || GameBridge.Method(previous.GetType(), "SetDraft", 1) == null)
                        return "无法将原总部转为仓库，迁移已取消";
                }

                if (_styleEnum == null) return "改造样式接口缺失";
                object style = Enum.Parse(_styleEnum, horizontal ? "Horizontal" : "Vertical");
                object[] args = new object[_adaptImmediately.GetParameters().Length];
                args[0] = draft;
                args[1] = style;
                args[2] = partialValue;
                for (int i = 3; i < args.Length; i++)
                    args[i] = i == 3 ? (object)true : (i == 4 ? (object)true : null);
                if (owner != (NetBases.HostSeat ?? "p0"))
                {
                    string readiness = NetPopulation.ValidateInitialization();
                    if (readiness != null) return readiness;
                }
                if (!alreadyHq) before = new NetAdopt.NativeMutation(building, owner);
                if (!NetBuild.AttachPurse(building)) throw new InvalidOperationException("无法接入总部的独立库房");
                if (!NetCoop.BindStructure(building, owner)) throw new InvalidOperationException("总部归属无法登记");
                if (!alreadyHq)
                {
                    ApplyGeometry(building, length, rotation);
                    try { _adaptImmediately.Invoke(building, args); }
                    catch (Exception e)
                    {
                        if (!CompletedHeadquarters(building)) throw;
                        ModPackLog.Warn("HQ native conversion completed; terminal callback failed: " + (e.InnerException ?? e).Message);
                    }
                }
                if (!CompletedHeadquarters(building)) throw new InvalidOperationException("原生总部改造未完成");
                nativeCompleted = true;
                if (!NetBuild.CompleteOwnedStructure(building)) throw new InvalidOperationException("总部库房登记失败");
                if (owner != (NetBases.HostSeat ?? "p0"))
                {
                    string population = NetPopulation.EnsureInitialized(owner, building);
                    if (population != null) throw new InvalidOperationException(population);
                }

                float x, z;
                ReadPosition(building, out x, out z);
                if (previous != null) RetireHeadquarters(previous, warehouse, owner);
                NetBases.Base registered = NetBases.Register(id, owner, x, z, building);
                if (registered == null) return "总部登记失败，请重新选择";
                registered.Partial = partialValue;
                registered.Horizontal = horizontal;
                ReadGeometry(building, out registered.Partial, out registered.Horizontal,
                    out registered.Length, out registered.Rotation);
                ModPackLog.Info("base claimed: " + owner + " " + id);
                return null;
            }
            catch (Exception e)
            {
                if (before != null && (!nativeCompleted || previous != null && CompletedHeadquarters(previous)))
                {
                    float x, z; ReadPosition(building, out x, out z);
                    return NetAdopt.StartFailure(before, "认领失败：", e, "bld_hq", x, z, false);
                }
                return "认领失败：" + (e.InnerException ?? e).Message;
            }
            finally { NetCoop.Enter(keep); }
        }

        private static bool CompletedHeadquarters(object building)
        {
            return object.Equals(GameBridge.Member(building, "IsHq"), true)
                && object.Equals(GameBridge.Member(building, "IsDone"), true);
        }

        // A moved-away row in NetBases is not enough: native UI, training and
        // HqController also consult the actual draft. Keep the old building and
        // its contents; never run a second build, refund or starting grant here.
        internal static void RetireHeadquarters(object building, object warehouse, string owner)
        {
            if (!Equals(GameBridge.Member(building, "IsHq"), true)) return;
            if (!NetTreasury.RetireStockroom(building, owner))
                throw new InvalidOperationException("原总部库房无法注销");
            object original = GameBridge.Stockrooms();
            if (original != null) NetEconomy.BindStructure(building, original);
            RetireTrainingModule(building);
            var set = GameBridge.Method(building.GetType(), "SetDraft", 1);
            if (warehouse == null || set == null) throw new InvalidOperationException("原总部无法转为仓库");
            try { set.Invoke(building, new[] { warehouse }); }
            catch (TargetInvocationException)
            {
                if (!ReferenceEquals(GameBridge.Member(building, "Draft"), warehouse)) throw;
                ModPackLog.Warn("HQ relocation: warehouse draft committed before native callback failed");
            }
            if (!Equals(GameBridge.Member(building, "IsHq"), false))
                throw new InvalidOperationException("原总部仍在使用总部蓝图");
            NetAdopt.RememberRetired(building, "bld_warehouse");
            string key = NetHeadquarters.Key(building);
            if (Equals(GameBridge.Member(building, "IsClaimedByPlayer"), true))
            {
                MethodInfo unclaim = GameBridge.Method(building.GetType(), "MarkAsUnclaimedByPlayer", 0);
                if (unclaim == null) throw new InvalidOperationException("原总部无法解除占用");
                unclaim.Invoke(building, null);
            }
            if (Equals(GameBridge.Member(building, "IsClaimedByPlayer"), true))
                throw new InvalidOperationException("原总部仍被占用");
            if (!NetBases.Release(key, owner))
                throw new InvalidOperationException("原总部记录无法释放");
            NetCoop.ForgetStructure(key, owner);
            NetStructureOrders.StructureRemoved(key);
            try
            {
                object hq = GameBridge.Resolve("Controllers.HqController");
                if (hq != null) GameBridge.Method(hq.GetType(), "OnStructureStateChanged", 1)?.Invoke(hq, new[] { building });
                GameBridge.Method(building.GetType(), "InvokeRefreshUI", 0)?.Invoke(building, null);
            }
            catch (Exception e) { ModPackLog.Warn("HQ relocation refresh: " + e.GetBaseException().Message); }
        }

        private static bool HasIncompleteHeadquarters(string owner, string selectedKey)
        {
            // Structure ownership and the native HQ are both saved already. This also
            // recognizes an interrupted initialization after loading, without a second ledger.
            Dictionary<string, string> ownership = NetCoop.ExportStructureOwners();
            object controller = GameBridge.Resolve("Controllers.BuildingsController");
            IEnumerable buildings = GameBridge.Member(controller, "Buildings") as IEnumerable;
            if (buildings == null) return false;
            foreach (object candidate in buildings)
            {
                if (!GameBridge.Alive(candidate)) continue;
                string key = NetHeadquarters.Key(candidate), assigned;
                if (string.IsNullOrEmpty(key) || key == selectedKey || NetBases.Find(key) != null
                    || !ownership.TryGetValue(key, out assigned) || assigned != owner) continue;
                PropertyInfo isHq = candidate.GetType().GetProperty("IsHq");
                if ((isHq != null && object.Equals(isHq.GetValue(candidate, null), true))
                    || string.Equals(GameBridge.Member(GameBridge.Member(candidate, "Draft"), "Id") as string,
                        "bld_hq", StringComparison.Ordinal)) return true;
            }
            return false;
        }

        /// <summary>
        /// Host side: find the building nearest a world point and claim it as an owner's
        /// base. This is what a guest claim order calls - the guest clicks the same city
        /// at the same coordinates, so the point identifies the same building.
        /// </summary>
        public static string ClaimAt(float x, float z, string owner, float partial)
        {
            if (_getBuildingsByPosition == null)
                return "找楼接口未就绪";
            try
            {
                object controller = GameBridge.Resolve("Controllers.BuildingsController");
                if (controller == null && _buildingsInstance != null)
                    controller = _buildingsInstance.GetValue(null, null);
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

        public static object FindBuilding(string key)
        {
            if (string.IsNullOrEmpty(key)) return null;
            object controller = GameBridge.Resolve("Controllers.BuildingsController");
            if (controller == null) return null;
            IDictionary index = GameBridge.Member(controller, "BuildingsToId") as IDictionary;
            long id;
            if (index != null && long.TryParse(key, out id))
            {
                object candidate = index[id];
                return GameBridge.Alive(candidate) && NetHeadquarters.Key(candidate) == key ? candidate : null;
            }
            PropertyInfo property = controller.GetType().GetProperty("Buildings");
            IEnumerable buildings = property == null ? null : property.GetValue(controller, null) as IEnumerable;
            if (buildings == null) return null;
            foreach (object b in buildings)
            {
                if (b == null) continue;
                MethodInfo method = b.GetType().GetMethod("GetId", Type.EmptyTypes);
                if (method != null && (string)method.Invoke(b, null) == key) return b;
            }
            return null;
        }

        public static string ClaimSelected(string key, float x, float z, string owner,
                                            float partial, bool horizontal)
        {
            if (string.IsNullOrEmpty(key)) return ClaimAt(x, z, owner, partial);
            object building = FindBuilding(key);
            if (building == null) return "房主的地图中找不到选中的楼，请重新选择";
            return ClaimBuilding(building, owner, partial, horizontal);
        }

        public static void ReadGeometry(object building, out float partial, out bool horizontal)
        {
            float length, rotation;
            ReadGeometry(building, out partial, out horizontal, out length, out rotation);
        }

        public static string ClaimSelectedGeometry(string key, float x, float z, string owner,
            float partial, bool horizontal, float length, float rotation)
        {
            object building = FindBuilding(key);
            return building == null ? "房主的地图中找不到选中的楼"
                : ClaimBuilding(building, owner, partial, horizontal, length, rotation);
        }

        public static void ReadGeometry(object building, out float partial, out bool horizontal,
            out float length, out float rotation)
        {
            partial = 1f; horizontal = false;
            length = rotation = 0f;
            object handler = GameBridge.Member(building, "PartialBuildingHandler");
            object value = GameBridge.Member(handler, "CurrentPartialValue");
            if (value != null)
            {
                float share = Convert.ToSingle(value);
                if (!float.IsNaN(share) && !float.IsInfinity(share) && share > 0f && share <= 1f)
                    partial = share;
            }
            object style = GameBridge.Member(handler, "AdaptationStyle");
            horizontal = style != null && style.ToString() == "Horizontal";
            length = Convert.ToSingle(GameBridge.Member(handler, "Lenght") ?? 0f);
            rotation = Convert.ToSingle(GameBridge.Member(handler, "Rotation") ?? 0f);
            if (!ValidGeometry(length, rotation)) length = rotation = 0f;
        }

        public static bool ValidGeometry(float length, float rotation)
        {
            return !float.IsNaN(length) && !float.IsInfinity(length) && length >= 0f && length <= 10000f
                && !float.IsNaN(rotation) && !float.IsInfinity(rotation) && Math.Abs(rotation) <= 36000f;
        }

        public static void ApplyGeometry(object building, float length, float rotation)
        {
            if (!ValidGeometry(length, rotation)) throw new ArgumentException("Invalid adaptation geometry");
            object material = GameBridge.Member(building, "BuildingMaterialChanger");
            if (material == null) return;
            MethodInfo setLength = material.GetType().GetMethod("SetLength");
            MethodInfo setRotation = material.GetType().GetMethod("SetRotation");
            if (length > 0f && setLength != null) setLength.Invoke(material, new object[] { length });
            if (setRotation != null) setRotation.Invoke(material, new object[] { rotation });
        }

        public static bool BindMirror(NetBases.Base record)
        {
            if (record == null || !record.Alive) return true;
            if (record.Structure == null) record.Structure = FindBuilding(record.Key);
            if (record.Structure == null) return false;
            try
            {
                PropertyInfo isHq = record.Structure.GetType().GetProperty("IsHq");
                object purse = NetEconomy.PurseFor(record.Owner);
                if (purse == null && NetEconomy.Active != null && NetEconomy.Active()) return false;
                if (purse != null) NetEconomy.BindStructure(record.Structure, purse);
                float partial, length, rotation; bool horizontal;
                ReadGeometry(record.Structure, out partial, out horizontal, out length, out rotation);
                bool matches = Math.Abs(partial-record.Partial) < 0.001f && horizontal == record.Horizontal
                    && Math.Abs(length-record.Length) < 0.001f && Math.Abs(rotation-record.Rotation) < 0.001f;
                if (isHq != null && (bool)isHq.GetValue(record.Structure, null) && matches) return true;
                object datas = _datasInstance == null ? null : _datasInstance.GetValue(null, null);
                object draft = datas == null || _getDraftById == null ? null
                    : _getDraftById.Invoke(datas, new object[] { "bld_hq" });
                if (draft == null || _adaptImmediately == null || _styleEnum == null) return false;
                ApplyGeometry(record.Structure, record.Length, record.Rotation);
                ParameterInfo[] ps = _adaptImmediately.GetParameters();
                object[] args = new object[ps.Length];
                args[0] = draft;
                args[1] = Enum.Parse(_styleEnum, record.Horizontal ? "Horizontal" : "Vertical");
                args[2] = record.Partial;
                for (int i = 3; i < ps.Length; i++)
                    args[i] = ps[i].Name == "force" ? (object)true : ps[i].HasDefaultValue ? ps[i].DefaultValue
                        : ps[i].ParameterType.IsValueType ? Activator.CreateInstance(ps[i].ParameterType) : null;
                _adaptImmediately.Invoke(record.Structure, args);
                if (purse != null) NetEconomy.BindStructure(record.Structure, purse);
                return isHq != null && (bool)isHq.GetValue(record.Structure, null);
            }
            catch (Exception e) { ModPackLog.Warn("HQ mirror: " + e.Message); return false; }
        }

        public static bool StockroomPrefix(object __instance, object __0)
        {
            bool economy = NetEconomy.Active != null && NetEconomy.Active();
            if (!economy && (Active == null || !Active())) return true;
            string owner = NetCoop.OwnerOfStructure(__0);
            if (string.IsNullOrEmpty(owner) || owner == NetBases.HostSeat) return true;
            string keep = NetTreasury.CurrentOwner;
            try
            {
                NetTreasury.Enter(owner);
                if (ReferenceEquals(__instance, NetTreasury.Purse)) return true;
                if (!NetTreasury.AdoptStockroom(__0))
                    ModPackLog.Warn("stockroom registration refused | owner=" + owner);
                return false;
            }
            finally { NetTreasury.Enter(keep); }
        }

        private static void ReadPosition(object structure, out float x, out float z)
        {
            x = z = 0f;
            try
            {
                if (NetPick.PositionOf(structure, out x, out z)) return;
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
                bool dead = !GameBridge.Alive(b.Structure);
                if (!dead)
                {
                    try
                    {
                        if (_isRuined != null && (bool)_isRuined.GetValue(b.Structure, null)) dead = true;
                    }
                    catch (Exception) { }
                    if (GameBridge.IsDemolishedOrRubble(b.Structure)) dead = true;
                }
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

        private static void RetireTrainingModule(object building)
        {
            object creator = GameBridge.Resolve("Gameplay.Units.SquadCreatorController");
            if (!GameBridge.Alive(creator)) return;
            IList structures = GameBridge.Member(creator, "StructuresWithSquadCreator") as IList;
            if (structures == null || !structures.Contains(building)) return;
            GameBridge.Method(creator.GetType(), "RemoveStructureWithSquadCreator", 1)?
                .Invoke(creator, new[] { building });
            object squads = GameBridge.Resolve("Gameplay.Units.SquadsController");
            if (!GameBridge.Alive(squads)) return;
            MethodInfo decrease = null;
            for (Type type = building.GetType(); type != null && decrease == null; type = type.BaseType)
                decrease = squads.GetType().GetMethod("DecreaseMaxSquadCount", new[] { type });
            if (decrease != null) decrease.Invoke(squads, new[] { building });
        }

        /// <summary>
        /// Prefix on GameOverController.HandleHqFallen. A single base falling never ends the
        /// run when the two-base layer is live; only the last one does.
        /// </summary>
        public static bool HandleHqFallenPrefix()
        {
            if (Active == null || !Active()) return true;
            // HqController raises this synchronously inside the native destruction
            // callback, before the regular per-frame base watcher gets a chance to run.
            Watch();
            return NetBases.ShouldLose();
        }
    }
}
