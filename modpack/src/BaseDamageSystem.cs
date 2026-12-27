using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace IFZ.ModPack
{
    public sealed class StructureDamage
    {
        public object Structure;
        public string Label;
        public float Ratio;
        public bool Repairing;
    }

    /// <summary>
    /// 基地受损台账。之前建筑掉血没有任何提示，玩家必须逐个点开建筑面板才知道哪里破了；
    /// 这里只做「读数 + 汇总 + 调用原生维修」，不改血量、不碰维修成本。
    ///
    /// 维修走 Structure.StartRepairing()（游戏自己的入口，缺料/缺人会由原版逻辑拒绝），
    /// 和建筑面板里的「维修全部同类」是同一个动作。
    /// </summary>
    public static class BaseDamageControl
    {
        /// <summary>低于这个比例才算「受损」，避免 99.6% 也被算成破损。</summary>
        public const float DamagedBelow = 0.995f;

        // 测试注入点：离线 harness 没有场景对象，用假结构体驱动同一套逻辑。
        public static Func<IEnumerable<object>> Structures;
        public static Func<object, bool> IsRepairable;
        public static Func<object, float> HealthRatio;
        public static Func<object, string> LabelOf;
        public static Action<object> Repair;

        public static readonly List<StructureDamage> Damaged = new List<StructureDamage>();
        public static int Repairs { get; private set; }
        public static int Scans { get; private set; }
        public static int RepairingCount { get; private set; }
        /// <summary>最严重的那处的血量比例（1 = 完好）。</summary>
        public static float WorstRatio { get; private set; }

        public static int Scan(int keep = 40)
        {
            Damaged.Clear();
            RepairingCount = 0;
            WorstRatio = 1f;
            Scans++;
            Func<IEnumerable<object>> src = Structures;
            if (src == null || IsRepairable == null || HealthRatio == null) return 0;

            try
            {
                foreach (object s in src())
                {
                    float r;
                    if (!CanRepair(s, out r)) continue;
                    string label;
                    try { label = LabelOf == null ? "建筑" : LabelOf(s); }
                    catch (Exception) { label = "建筑"; }
                    bool repairing = IsBeingRepaired(s);
                    Damaged.Add(new StructureDamage
                    {
                        Structure = s, Label = label, Ratio = r, Repairing = repairing
                    });
                    if (r < WorstRatio) WorstRatio = r;
                }
            }
            catch (Exception) { }

            Damaged.Sort(delegate (StructureDamage a, StructureDamage b)
            {
                return a.Ratio.CompareTo(b.Ratio);     // 最破的排最前
            });
            if (Damaged.Count > keep) Damaged.RemoveRange(keep, Damaged.Count - keep);
            for (int i = 0; i < Damaged.Count; i++)
                if (Damaged[i].Repairing) RepairingCount++;
            return Damaged.Count;
        }

        private static bool CanRepair(object structure, out float ratio)
        {
            ratio = 1f;
            if (!GameBridge.Alive(structure) || IsRepairable == null || HealthRatio == null) return false;
            try
            {
                if (!IsRepairable(structure)) return false;
                ratio = HealthRatio(structure);
                return ratio > 0f && ratio < DamagedBelow;
            }
            catch (Exception) { return false; }
        }

        private static bool IsBeingRepaired(object structure)
        {
            try
            {
                return GameBridge.HasMember(structure, "IsRepairing")
                    && Equals(GameBridge.Member(structure, "IsRepairing"), true);
            }
            catch (Exception) { return false; }
        }

        /// <summary>HUD 一行。完好时返回空串，界面不留痕迹。</summary>
        public static string Summary()
        {
            if (Damaged.Count == 0) return "";
            int pct = (int)((1f - WorstRatio) * 100f + 0.5f);
            string worst = Damaged[0].Label;
            string more = Damaged.Count > 1 ? " 等 " + Damaged.Count + " 处" : "";
            string repairing = RepairingCount > 0 ? "（" + RepairingCount + " 处维修中）" : "";
            return "破损 " + Damaged.Count + " 处" + repairing + " · 最重 " + worst + " 掉 " + pct + "%" + more;
        }

        /// <summary>按最破优先修，最多 cap 处。返回实际发起维修的数量。</summary>
        public static int RepairAll(int cap = 24)
        {
            Action<object> repair = Repair;
            if (repair == null) return 0;
            int done = 0;
            for (int i = 0; i < Damaged.Count && done < cap; i++)
            {
                try
                {
                    object structure = Damaged[i].Structure;
                    float ratio;
                    if (!CanRepair(structure, out ratio)) continue;
                    if (IsBeingRepaired(structure)) continue;
                    repair(structure);
                    if (GameBridge.HasMember(structure, "IsRepairing")
                        && !IsBeingRepaired(structure)) continue;
                    done++;
                }
                catch (Exception e)
                {
                    ModPackLog.Warn("repair failed: " + e.Message);
                }
            }
            Repairs += done;
            return done;
        }

        public static void ResetSession()
        {
            Damaged.Clear();
            Repairs = 0;
            Scans = 0;
            RepairingCount = 0;
            WorstRatio = 1f;
        }

        public static void Reset()
        {
            ResetSession();
            Structures = null;
            IsRepairable = null;
            HealthRatio = null;
            LabelOf = null;
            Repair = null;
        }
    }

    public static class BaseDamagePatches
    {
        private const float ScanSeconds = 2f;
        private const float RepairCooldown = 1.5f;

        private static PropertyInfo _healthProp;
        private static MethodInfo _ratioMethod;
        private static MethodInfo _repairMethod;
        private static MethodInfo _draftPropGet;
        private static PropertyInfo _draftProp;
        private static PropertyInfo _idProp;
        private static Type _structureType;
        private static float _nextScan;
        private static readonly Dictionary<string, float> RepairUntilByOwner =
            new Dictionary<string, float>(StringComparer.Ordinal);
        [ThreadStatic] private static string _repairOwner;

        public static bool Applied { get; private set; }
        public static int LastRepairBatch { get; private set; }
        public static int LastRepairWaiting { get; private set; }
        public static int LastRepairRemaining { get; private set; }

        public static void ResetSession()
        {
            BaseDamageControl.ResetSession();
            _nextScan = 0f;
            RepairUntilByOwner.Clear();
            _repairOwner = null;
            LastRepairBatch = 0;
            LastRepairWaiting = LastRepairRemaining = 0;
            ModPackHud.SetDamageLine("");
        }

        public static int Apply(ModPackConfig cfg)
        {
            RemoveAll();
            if (cfg == null || !cfg.Enabled || cfg.BaseDamage == null || !cfg.BaseDamage.Enabled) return 0;
            _structureType = ReflectionUtil.FindType("Gameplay.Rebuilding.Structure");
            if (_structureType == null)
            {
                ModPackLog.VerboseInfo("base damage: Structure type missing");
                return 0;
            }
            _healthProp = _structureType.GetProperty("Health",
                BindingFlags.Public | BindingFlags.Instance);
            Type healthType = _healthProp == null ? null : _healthProp.PropertyType;
            _ratioMethod = healthType == null ? null
                : healthType.GetMethod("GetHealthAmount01", BindingFlags.Public | BindingFlags.Instance,
                    null, Type.EmptyTypes, null);
            _repairMethod = _structureType.GetMethod("StartRepairing",
                BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
            if (_healthProp == null || _ratioMethod == null)
            {
                ModPackLog.Warn("base damage skipped: Structure.Health/GetHealthAmount01 missing");
                return 0;
            }

            // 建筑名字：Draft.Id（只有 Building 有），拿不到就按类型名归类。
            _draftProp = _structureType.GetProperty("Draft", BindingFlags.Public | BindingFlags.Instance);
            Type draftType = _draftProp == null ? null : _draftProp.PropertyType;
            _idProp = draftType == null ? null
                : draftType.GetProperty("Id", BindingFlags.Public | BindingFlags.Instance);

            BaseDamageControl.Structures = AllStructures;
            BaseDamageControl.IsRepairable = IsPlayerOwnedStructure;
            BaseDamageControl.HealthRatio = RatioOf;
            BaseDamageControl.LabelOf = LabelOf;
            BaseDamageControl.Repair = _repairMethod == null ? null : new Action<object>(DoRepair);
            _nextScan = 0f;
            RepairUntilByOwner.Clear();
            Applied = true;
            ModPackLog.Info("base damage layer armed | repair=" + (_repairMethod != null));
            return 1;
        }

        private static bool IsPlayerOwnedStructure(object structure)
        {
            object claimed = GameBridge.Member(structure, "IsClaimedByPlayer");
            if (!(claimed is bool) || !(bool)claimed) return false;

            // Match the native RepairAllController: a claimed structure is repairable
            // only after completion or when already ruined. Construction sites must not
            // be sent through StartRepairing just because their health is below maximum.
            object state = GameBridge.Member(structure, "StateMachine");
            object done = GameBridge.Member(structure, "IsDone");
            object ruined = GameBridge.Member(structure, "IsRuined");
            bool completed = (done is bool && (bool)done)
                || GameBridge.Member(state, "IsCompleted") is bool
                    && (bool)GameBridge.Member(state, "IsCompleted");
            bool isRuined = (ruined is bool && (bool)ruined)
                || GameBridge.Member(state, "IsRuined") is bool
                    && (bool)GameBridge.Member(state, "IsRuined");
            if (!completed && !isRuined) return false;

            if (!NetPatches.SessionActive) return true;
            string owner = NetCoop.OwnerOfStructure(structure);
            return !string.IsNullOrEmpty(owner)
                   && string.Equals(owner, _repairOwner ?? NetPatches.CurrentSeat, StringComparison.Ordinal);
        }

        public static void Tick()
        {
            if (!Applied) return;
            float now = Time.unscaledTime;
            if (now < _nextScan) return;
            _nextScan = now + ScanSeconds;

            int count = BaseDamageControl.Scan();
            ModPackHud.SetDamageLine(BaseDamageControl.Summary());

        }

        private static bool RepairCooling(string owner, float now)
        {
            float until;
            if (string.IsNullOrEmpty(owner) || !RepairUntilByOwner.TryGetValue(owner, out until)) return false;
            if (now < until) return true;
            RepairUntilByOwner.Remove(owner);
            return false;
        }

        internal static string RepairFor(string owner)
        {
            LastRepairBatch = LastRepairWaiting = LastRepairRemaining = 0;
            if (!Applied || !NetPatches.WorldAuthority || BaseDamageControl.Repair == null) return "维修系统当前不可用。";
            if (string.IsNullOrEmpty(owner)) return "尚未确认基地归属，无法维修。";
            if (RepairCooling(owner, Time.unscaledTime)) return "维修操作正在冷却，请稍后重试。";
            string previous = _repairOwner;
            try
            {
                _repairOwner = owner;
                int damaged = BaseDamageControl.Scan();
                LastRepairWaiting = BaseDamageControl.RepairingCount;
                LastRepairBatch = BaseDamageControl.RepairAll();
                LastRepairRemaining = Math.Max(0, damaged - LastRepairWaiting - LastRepairBatch);
                RepairUntilByOwner[owner] = Time.unscaledTime + RepairCooldown;
                _nextScan = 0f;
                return damaged > 0 && LastRepairWaiting + LastRepairBatch == 0
                    ? "检测到 " + damaged + " 处受损建筑，但原生系统未能启动维修；请检查建筑状态后重试。" : null;
            }
            finally { _repairOwner = previous; }
        }

        private static IEnumerable<object> AllStructures()
        {
            object[] all = UnityEngine.Object.FindObjectsOfType(_structureType);
            if (all == null) return new object[0];
            return all;
        }

        private static float RatioOf(object structure)
        {
            object health = _healthProp.GetValue(structure, null);
            if (health == null) return -1f;
            return Convert.ToSingle(_ratioMethod.Invoke(health, null));
        }

        private static void DoRepair(object structure)
        {
            _repairMethod.Invoke(structure, null);
        }

        private static string LabelOf(object structure)
        {
            try
            {
                if (_draftProp != null && _idProp != null)
                {
                    object draft = _draftProp.GetValue(structure, null);
                    string id = draft == null ? null : _idProp.GetValue(draft, null) as string;
                    string friendly = Friendly(id);
                    if (friendly != null) return friendly;
                }
            }
            catch (Exception) { }
            return Friendly(structure.GetType().Name) ?? "建筑";
        }

        /// <summary>把 bld_wall_wood / Wall / Tower 之类翻译成玩家看得懂的两个字。</summary>
        internal static string Friendly(string token)
        {
            if (string.IsNullOrEmpty(token)) return null;
            string t = token.ToLowerInvariant();
            if (t.Contains("wall")) return "围墙";
            if (t.Contains("gate")) return "大门";
            if (t.Contains("tower")) return "塔";
            if (t.Contains("farm")) return "农田";
            if (t.Contains("mine")) return "矿场";
            if (t.Contains("fish")) return "渔屋";
            if (t.Contains("clay")) return "陶土坑";
            if (t.Contains("hq") || t.Contains("headquarter")) return "总部";
            if (t.Contains("building")) return "建筑";
            return null;
        }

        public static void RemoveAll()
        {
            Applied = false;
            _healthProp = null;
            _ratioMethod = null;
            _repairMethod = null;
            _draftProp = null;
            _idProp = null;
            _structureType = null;
            ResetSession();
            BaseDamageControl.Reset();
        }
    }
}
