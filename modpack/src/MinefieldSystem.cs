using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace IFZ.ModPack
{
    public sealed class Mine
    {
        public int Id;
        public Vector3 Pos;
        public float Radius;
        public float Damage;
        public float ArmedAt;
    }

    /// <summary>
    /// 地雷：游戏里没有可放置的雷（Minefield 是矿区，不是雷场），这是新增的主动防守动词。
    /// 放在选中小队脚下，敌人踩进半径就引爆。
    ///
    /// 伤害走原生 Health.SubtractHp（和子弹同一条路，会正确触发死亡与尸体），
    /// 表现走原生 ExplosionsController：粒子、音效、镜头全用游戏自带的那套，
    /// 不自己造特效。原生爆炸的 damage 设为 0、radius 设为 0.01，避免和我们的
    /// 结算重复扣血。
    /// </summary>
    public static class MinefieldControl
    {
        public const int MaxMines = 8;
        public static float Radius = 4.5f;
        public static float Damage = 90f;
        public static float CostAmmo = 6f;
        public static float ArmSeconds = 1.5f;

        // 测试注入点
        public static Func<Vector3, float, List<object>> EnemiesInRadius;
        public static Func<Mine, int> Detonate;
        public static Func<float, bool> Consume;

        public static readonly List<Mine> Mines = new List<Mine>();
        public static int Placed { get; private set; }
        public static int Detonations { get; private set; }
        public static int Kills { get; private set; }
        private static int _nextId = 1;

        public static string TryPlace(Vector3 pos, float now)
        {
            return TryPlace(pos, now, Consume);
        }

        internal static string TryPlace(Vector3 pos, float now, Func<float, bool> consume)
        {
            if (Mines.Count >= MaxMines) return "地雷已经布满了";
            Func<float, bool> pay = consume;
            if (pay != null && !pay(CostAmmo)) return "弹药不够布雷";
            Mines.Add(new Mine
            {
                Id = _nextId++,
                Pos = pos,
                Radius = Radius,
                Damage = Damage,
                ArmedAt = now + ArmSeconds
            });
            Placed++;
            return null;
        }

        /// <summary>每帧调用（内部按 ArmSeconds 过滤）。返回本帧引爆数。</summary>
        public static int Tick(float now)
        {
            return Tick(now, false);
        }

        public static int Tick(float now, bool paused)
        {
            if (paused || Mines.Count == 0) return 0;
            Func<Vector3, float, List<object>> query = EnemiesInRadius;
            if (query == null) return 0;
            int blown = 0;
            for (int i = Mines.Count - 1; i >= 0; i--)
            {
                Mine m = Mines[i];
                if (now < m.ArmedAt) continue;
                List<object> hits;
                try { hits = query(m.Pos, m.Radius); }
                catch (Exception) { continue; }
                if (hits == null || hits.Count == 0) continue;

                Mines.RemoveAt(i);
                Detonations++;
                blown++;
                Func<Mine, int> boom = Detonate;
                if (boom != null)
                {
                    try { Kills += boom(m); }
                    catch (Exception e) { ModPackLog.Warn("mine detonate: " + e.Message); }
                }
            }
            return blown;
        }

        internal static MinefieldProgress Capture(float now)
        {
            var data = new MinefieldProgress { Placed = Placed, Detonations = Detonations, Kills = Kills };
            foreach (Mine mine in Mines)
                data.Mines.Add(new MinefieldProgressEntry
                {
                    X = mine.Pos.x, Y = mine.Pos.y, Z = mine.Pos.z, Radius = mine.Radius, Damage = mine.Damage,
                    ArmRemaining = Math.Max(0f, mine.ArmedAt - now)
                });
            return data;
        }

        internal static void Restore(MinefieldProgress data, float now)
        {
            ResetSession();
            if (data == null) return;
            Placed = data.Placed; Detonations = data.Detonations; Kills = data.Kills;
            foreach (MinefieldProgressEntry entry in data.Mines)
            {
                float armedAt = now + entry.ArmRemaining;
                if (float.IsInfinity(armedAt) || float.IsNaN(armedAt))
                    throw new System.IO.InvalidDataException("Saved mine clock exceeds the world clock range");
                Mines.Add(new Mine
                {
                    Id = _nextId++, Pos = new Vector3(entry.X, entry.Y, entry.Z), Radius = entry.Radius,
                    Damage = entry.Damage, ArmedAt = armedAt
                });
            }
        }

        public static void ResetSession()
        {
            Mines.Clear();
            Placed = 0;
            Detonations = 0;
            Kills = 0;
            _nextId = 1;
        }

        public static void Reset()
        {
            ResetSession();
            EnemiesInRadius = null;
            Detonate = null;
            Consume = null;
        }
    }

    public static class MinefieldPatches
    {
        private const float TickSeconds = 0.25f;

        private static Type _groupType, _healthType, _enemyReasonType;
        private static PropertyInfo _groupsProp, _charactersProp, _positionProp, _healthProp, _hpProp;
        private static MethodInfo _isEmpty, _subtractHp, _getAffiliation;
        private static PropertyInfo _affiliationProp;
        private static object _playerFraction;
        private static object[] _affiliationArgs;
        private static object _enemyReason;
        private static object _explosionsController, _applierInstance;
        private static Type _settingsType;
        private static MethodInfo _createExplosion, _invokeExplosions;
        private static FieldInfo _fDelay, _fDuration, _fRadius, _fDamage;
        private static bool _warnedVfx;
        private static float _nextTick;
        private static bool _actionOwned;

        public static bool Applied { get; private set; }
        public static bool VfxBound { get; private set; }

        public static void ResetSession()
        {
            MinefieldControl.ResetSession();
            _nextTick = 0f;
            _warnedVfx = false;
            _explosionsController = null;
            _applierInstance = null;
            VfxBound = false;
            ModPackHud.HideAction2("minefield");
            _actionOwned = false;
        }

        public static int Apply(ModPackConfig cfg)
        {
            if (cfg == null || !cfg.Enabled || cfg.Minefield == null || !cfg.Minefield.Enabled)
            {
                RemoveAll();
                return 0;
            }
            ClearBindings();

            _groupType = ReflectionUtil.FindType("Gameplay.Units.Group");
            Type enemyController = ReflectionUtil.FindType("Gameplay.Units.Enemy.GroupsController");
            if (_groupType == null || enemyController == null)
            {
                ModPackLog.Warn("minefield skipped: Group/GroupsController missing");
                return 0;
            }
            _groupsProp = enemyController.GetProperty("Groups", BindingFlags.Public | BindingFlags.Instance);
            _positionProp = _groupType.GetProperty("Position", BindingFlags.Public | BindingFlags.Instance);
            _isEmpty = _groupType.GetMethod("IsEmpty", BindingFlags.Public | BindingFlags.Instance,
                null, Type.EmptyTypes, null);
            _charactersProp = _groupType.GetProperty("Characters", BindingFlags.Public | BindingFlags.Instance);
            _affiliationProp = _groupType.GetProperty("AffiliationProvider", BindingFlags.Public | BindingFlags.Instance);
            if (_affiliationProp != null)
            {
                foreach (MethodInfo method in _affiliationProp.PropertyType.GetMethods(BindingFlags.Public | BindingFlags.Instance))
                {
                    ParameterInfo[] args = method.GetParameters();
                    if (method.Name != "Get" || args.Length != 1 || !args[0].ParameterType.IsEnum
                        || !Enum.IsDefined(args[0].ParameterType, "Player")) continue;
                    _getAffiliation = method;
                    _playerFraction = Enum.Parse(args[0].ParameterType, "Player");
                    _affiliationArgs = new[] { _playerFraction };
                    break;
                }
            }
            if (_groupsProp == null || _positionProp == null || _charactersProp == null)
            {
                ModPackLog.Warn("minefield skipped: group members not readable");
                return 0;
            }

            // 角色血量：Character 的 Health 属性，方法参数用 4 参重载（后两个可选）。
            Type characterType = _charactersProp.PropertyType.GetGenericArguments()[0];
            _healthProp = characterType.GetProperty("Health", BindingFlags.Public | BindingFlags.Instance);
            _healthType = _healthProp == null ? null : _healthProp.PropertyType;
            if (_healthType == null)
            {
                ModPackLog.Warn("minefield skipped: Character.Health missing");
                return 0;
            }
            _hpProp = _healthType.GetProperty("Hp", BindingFlags.Public | BindingFlags.Instance);
            _enemyReasonType = ReflectionUtil.FindType("Gameplay.Units.SubtractionHpReason");
            if (_enemyReasonType != null && Enum.IsDefined(_enemyReasonType, "Enemy"))
                _enemyReason = Enum.Parse(_enemyReasonType, "Enemy");
            foreach (MethodInfo m in _healthType.GetMethods(BindingFlags.Public | BindingFlags.Instance))
            {
                if (m.Name != "SubtractHp") continue;
                ParameterInfo[] ps = m.GetParameters();
                if (ps.Length == 4 && ps[0].ParameterType == typeof(float)) { _subtractHp = m; break; }
            }
            if (_subtractHp == null)
            {
                ModPackLog.Warn("minefield skipped: SubtractHp not found");
                return 0;
            }

            BindVfx();
            MinefieldControl.EnemiesInRadius = GroupsNear;
            MinefieldControl.Detonate = DetonateAt;
            MinefieldControl.Consume = delegate (float amount)
            {
                return GameBridge.ConsumeResource("res_ammo", amount);
            };
            Applied = true;
            ModPackLog.Info("minefield armed | vfx=" + VfxBound + " cost=" + MinefieldControl.CostAmmo + " ammo");
            return 1;
        }

        /// <summary>原生爆炸只负责表现：damage=0、radius≈0，伤害由本类结算，避免双扣。</summary>
        private static void BindVfx()
        {
            VfxBound = false;
            try
            {
                Type controllerType = ReflectionUtil.FindType(
                    "Gameplay.Units.Combat.Projectiles.ExplosionsController");
                Type applierType = ReflectionUtil.FindType(
                    "Gameplay.Units.Interfaces.EmptyDamageAreaApplier");
                _settingsType = ReflectionUtil.FindType(
                    "Gameplay.Explosives.Explosions.ExplosionSettings");
                if (controllerType == null || applierType == null || _settingsType == null) return;

                _explosionsController = GameBridge.ResolveType(controllerType);
                _applierInstance = Activator.CreateInstance(applierType);
                foreach (MethodInfo m in controllerType.GetMethods(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (m.Name == "CreateExplosion") { _createExplosion = m; break; }
                    if (m.Name == "InvokeExplosions") _invokeExplosions = m;
                }
                if (_createExplosion == null || _invokeExplosions == null) return;
                _fDelay = _settingsType.GetField("delay");
                _fDuration = _settingsType.GetField("duration");
                _fRadius = _settingsType.GetField("radius");
                _fDamage = _settingsType.GetField("damage");
                VfxBound = _explosionsController != null && _fRadius != null && _fDamage != null;
            }
            catch (Exception e)
            {
                ModPackLog.VerboseInfo("mine vfx bind: " + e.Message);
                VfxBound = false;
            }
        }

        public static void Tick()
        {
            if (!Applied) return;
            PresentPlacement();
            if (GameBridge.Paused) return;
            float now = GameBridge.Now;
            if (now < _nextTick) return;
            _nextTick = now + TickSeconds;
            int blown = MinefieldControl.Tick(now, GameBridge.Paused);
            if (blown > 0)
            {
                PresentPlacement();
                ModPackHud.SetStatus("地雷响了 · 累计炸倒 " + MinefieldControl.Kills, 4f);
                ModPackLog.Info("mine detonated x" + blown + " | total=" + MinefieldControl.Detonations
                                + " kills=" + MinefieldControl.Kills);
            }
        }

        /// <summary>按当前小队选择更新官方操作菜单中的独立布雷入口。</summary>
        public static void PresentPlacement()
        {
            if (!Applied) return;
            if (MinefieldControl.Mines.Count >= MinefieldControl.MaxMines)
            {
                if (_actionOwned) { ModPackHud.HideAction2("minefield"); _actionOwned = false; }
                return;
            }
            if (SelectedSquadPosition() == null)
            {
                if (_actionOwned) { ModPackHud.HideAction2("minefield"); _actionOwned = false; }
                return;
            }
            ModPackHud.SetAction2("minefield", "布地雷（剩 " + (MinefieldControl.MaxMines - MinefieldControl.Mines.Count) + "）", ClickPlace);
            _actionOwned = true;
        }

        private static void ClickPlace()
        {
            if (!Applied || !NetPatches.WorldAuthority) return;
            GameplayPresentation.ExecuteSquad(GameplayColonies.LocalOwner, SelectedSquad(), 1);
            PresentPlacement();
        }

        private static object SelectedSquad()
        {
            object controller = GameBridge.Resolve("Gameplay.Units.SquadsController");
            IEnumerable selected = GameBridge.Member(controller, "SelectedSquads") as IEnumerable;
            if (selected != null) foreach (object squad in selected) if (squad != null) return squad;
            return null;
        }

        private static Vector3? SelectedSquadPosition()
        {
            try
            {
                object controller = GameBridge.Resolve("Gameplay.Units.SquadsController");
                if (controller == null) return null;
                PropertyInfo selected = controller.GetType().GetProperty("SelectedSquads",
                    BindingFlags.Public | BindingFlags.Instance);
                IEnumerable list = selected == null ? null : selected.GetValue(controller, null) as IEnumerable;
                if (list == null) return null;
                foreach (object squad in list)
                {
                    if (squad == null) continue;
                    PropertyInfo p = squad.GetType().GetProperty("Position",
                        BindingFlags.Public | BindingFlags.Instance);
                    if (p != null) return (Vector3)p.GetValue(squad, null);
                    UnityEngine.Component c = squad as UnityEngine.Component;
                    if (c != null) return c.transform.position;
                }
            }
            catch (Exception) { }
            return null;
        }

        private static List<object> GroupsNear(Vector3 center, float radius)
        {
            var found = new List<object>();
            try
            {
                object controller = GameBridge.Resolve("Gameplay.Units.Enemy.GroupsController");
                if (controller == null) return found;
                IEnumerable groups = _groupsProp.GetValue(controller, null) as IEnumerable;
                if (groups == null) return found;
                foreach (object g in groups)
                {
                    if (g == null) continue;
                    if (!IsHostileToPlayer(g)) continue;
                    if (_isEmpty != null && (bool)_isEmpty.Invoke(g, null)) continue;
                    Vector3 p = (Vector3)_positionProp.GetValue(g, null);
                    if (Vector3.Distance(p, center) <= radius) found.Add(g);
                }
            }
            catch (Exception) { }
            return found;
        }

        private static bool IsHostileToPlayer(object group)
        {
            if (_affiliationProp == null || _getAffiliation == null || _playerFraction == null) return false;
            try
            {
                object provider = _affiliationProp.GetValue(group, null);
                object relation = provider == null ? null : _getAffiliation.Invoke(provider, _affiliationArgs);
                return relation != null && relation.ToString() == "Hostile";
            }
            catch (Exception) { return false; }
        }

        private static int DetonateAt(Mine mine)
        {
            PlayExplosion(mine.Pos);
            List<object> groups = GroupsNear(mine.Pos, mine.Radius);
            var targets = new List<object>();
            var seen = new HashSet<object>();
            for (int i = 0; i < groups.Count; i++)
            {
                IEnumerable characters;
                try { characters = _charactersProp.GetValue(groups[i], null) as IEnumerable; }
                catch (Exception) { continue; }
                if (characters == null) continue;
                foreach (object ch in characters)
                    if (ch != null && seen.Add(ch)) targets.Add(ch);
            }

            // Native OnDeath removes people and empty groups synchronously. Freeze all victims first.
            int kills = 0;
            foreach (object ch in targets)
            {
                try
                {
                    object health = _healthProp.GetValue(ch, null);
                    if (health == null) continue;
                    float before = _hpProp == null ? 1f : Convert.ToSingle(_hpProp.GetValue(health, null));
                    if (before <= 0f) continue;
                    _subtractHp.Invoke(health, new object[] {
                        mine.Damage, _enemyReason, null, true });
                    float after = _hpProp == null ? 0f : Convert.ToSingle(_hpProp.GetValue(health, null));
                    if (before > 0f && after <= 0f) kills++;
                }
                catch (Exception) { }
            }
            return kills;
        }

        private static void PlayExplosion(Vector3 pos)
        {
            if (!VfxBound || !GameBridge.Alive(_explosionsController)) BindVfx();
            if (!VfxBound) return;
            try
            {
                object settings = Activator.CreateInstance(_settingsType);
                if (_fDelay != null) _fDelay.SetValue(settings, 0.05f);
                if (_fDuration != null) _fDuration.SetValue(settings, 0.7f);
                if (_fRadius != null) _fRadius.SetValue(settings, 0.01f);   // 只出特效，不结算
                if (_fDamage != null) _fDamage.SetValue(settings, 0f);
                _createExplosion.Invoke(_explosionsController, new object[] {
                    pos, settings, _applierInstance, false });
                _invokeExplosions.Invoke(_explosionsController, null);
            }
            catch (Exception e)
            {
                if (!_warnedVfx)
                {
                    _warnedVfx = true;
                    ModPackLog.Warn("mine explosion vfx: " + e.Message);
                }
            }
        }

        public static void RemoveAll()
        {
            ClearBindings();
            MinefieldControl.ResetSession();
        }

        private static void ClearBindings()
        {
            Applied = false;
            VfxBound = false;
            ModPackHud.HideAction2("minefield");
            _actionOwned = false;
            _warnedVfx = false;
            _nextTick = 0f;
            _groupsProp = null;
            _positionProp = null;
            _isEmpty = null;
            _affiliationProp = null;
            _getAffiliation = null;
            _playerFraction = null;
            _affiliationArgs = null;
            _charactersProp = null;
            _healthProp = null;
            _hpProp = null;
            _subtractHp = null;
            _explosionsController = null;
            _applierInstance = null;
            _createExplosion = null;
            _invokeExplosions = null;
            MinefieldControl.EnemiesInRadius = null;
            MinefieldControl.Detonate = null;
            MinefieldControl.Consume = null;
        }
    }
}
