using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;

namespace IFZ.ModPack
{
    /// <summary>
    /// Recruiting a squad the way the game does it, instead of spawning one out of thin air.
    ///
    /// The old path called GameConsoleCommandHandler.SpawnSquadAt - a `[GameCommand(Unlocked
    /// = false)]` console cheat that ignores workers, weapons and training time. A guest
    /// pressing that key got a free squad the host's own economy never paid for.
    ///
    /// The native route is SquadCreatorController.AddCreationRequestAtStructure: it takes
    /// workers out of the barracks, pulls weapons and gear from that barracks' own container,
    /// queues a training request, and only when training finishes does
    /// HandleRequestComplete build the Group. This module calls exactly that, then makes
    /// sure the finished squad ends up in the guest's labour corps rather than the host's.
    ///
    /// Nothing here is a cheat: no barracks, no workers, or no weapons means no squad, and
    /// the player is told which of the three is missing.
    /// </summary>
    public static class NetRecruit
    {
        private const string HarmonyId = "ifz.modpack.recruit";
        private static readonly Harmony Harmony = new Harmony(HarmonyId);
        private static bool _applied;

        private static Type _controllerType;
        private static Type _structureType;
        private static Type _moduleType;
        private static Type _resourceIdType;
        private static MethodInfo _addRequest;         // AddCreationRequestAtStructure
        private static Type _squadsCreatorType;
        private static MethodInfo _createSquad;        // SquadsCreator.CreateSquadFromRequest
        private static FieldInfo _moduleField;         // Structure.SquadCreatorModule
        private static PropertyInfo _requestsProp;     // module.Requests
        private static PropertyInfo _structuresProp;   // controller.StructuresWithSquadCreator
        private static PropertyInfo _buildingPosition;
        private static Type _squadsConfigType;         // Gameplay.Units.Player.SquadsConfig
        private static Type _skillInfoType;            // Gameplay.Units.Skills.StaticSkillInfo
        private static MethodInfo _allConfigs;         // JutsuGamesConfig.Runtime.Configs.GetConfigs
        private static PropertyInfo _skillsForTraining;// SquadsConfig.SkillsForTraining
        private static PropertyInfo _skillIdOf;        // StaticSkillInfo.SkillId
        private static object _squadsConfig;           // cached ScriptableObject
        private static int _hooks;

        /// <summary>Which owner the barracks must belong to. Set by the facade.</summary>
        public static Func<object, string> OwnerOf;
        /// <summary>Called with the finished Group so the guest's corps can take it.</summary>
        public static Action<object, string> OnSquadReady;
        /// <summary>True while this machine is a guest in a live session. Hosts and
        /// single-player never see the intercept.</summary>
        public static Func<bool> GuestMode;
        /// <summary>Sends a recruit order to the host: x, z, owner, weapon, gear, skills.</summary>
        public static Action<float, float, string, int, int, int[]> SendRecruit;
        /// <summary>This machine's seat id, so "my barracks" is a real comparison, not a role.</summary>
        public static Func<string> MySeat;
        /// <summary>One line for the player, so a press is never silently swallowed.</summary>
        public static Action<string> Notify;

        public static bool Applied { get { return _applied; } }
        public static int HookCount { get { return _hooks; } }

        private static void Say(string text)
        {
            Action<string> n = Notify;
            if (n != null) n(text);
        }

        public static bool Bind()
        {
            try
            {
                _controllerType = ReflectionUtil.FindType("Gameplay.Units.SquadCreatorController");
                _structureType = ReflectionUtil.FindType("Gameplay.Rebuilding.Structure");
                _moduleType = ReflectionUtil.FindType("Gameplay.Units.SquadCreatorModule");
                _resourceIdType = ReflectionUtil.FindType("Gameplay.GameResources.ResourceID");
                if (_controllerType == null || _structureType == null || _moduleType == null)
                {
                    ModPackLog.Warn("recruit layer skipped: squad creator types missing");
                    return false;
                }
                _addRequest = _controllerType.GetMethod("AddCreationRequestAtStructure",
                    BindingFlags.Public | BindingFlags.Instance);
                _moduleField = _structureType.GetField("SquadCreatorModule",
                    BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Public);
                _requestsProp = _moduleType.GetProperty("Requests",
                    BindingFlags.Public | BindingFlags.Instance);
                _structuresProp = _controllerType.GetProperty("StructuresWithSquadCreator",
                    BindingFlags.Public | BindingFlags.Instance);
                Type building = ReflectionUtil.FindType("Gameplay.Buildings.Building");
                if (building != null)
                    _buildingPosition = building.GetProperty("Position",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                _squadsCreatorType = ReflectionUtil.FindType("Gameplay.Units.SquadsCreator");
                if (_squadsCreatorType != null)
                    _createSquad = _squadsCreatorType.GetMethod("CreateSquadFromRequest",
                        BindingFlags.Public | BindingFlags.Instance);

                // Skill names live in a ScriptableObject table; a guest's chosen skill ids
                // have to be turned back into those objects on the host side.
                _squadsConfigType = ReflectionUtil.FindType("Gameplay.Units.Player.SquadsConfig");
                _skillInfoType = ReflectionUtil.FindType("Gameplay.Units.Skills.StaticSkillInfo");
                Type configsType = ReflectionUtil.FindType("JutsuGamesConfig.Runtime.Configs");
                if (configsType != null)
                    _allConfigs = configsType.GetMethod("GetConfigs",
                        BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null);
                if (_squadsConfigType != null)
                    _skillsForTraining = _squadsConfigType.GetProperty("SkillsForTraining",
                        BindingFlags.Public | BindingFlags.Instance);
                if (_skillInfoType != null)
                    _skillIdOf = _skillInfoType.GetProperty("SkillId",
                        BindingFlags.Public | BindingFlags.Instance);

                return _addRequest != null && _moduleField != null && _createSquad != null;
            }
            catch (Exception e)
            {
                ModPackLog.Warn("recruit bind failed: " + e.Message);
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
                // The entry point: the real "create squad" button calls this, whether it
                // comes from the structure panel or the skill-training confirm. A guest
                // gets here with its own barracks, so the order is forwarded instead of
                // being paid out of a world that is not authoritative.
                if (_addRequest != null)
                {
                    Harmony.Patch(_addRequest,
                        new HarmonyMethod(typeof(NetRecruit)
                            .GetMethod("AddRequestPrefix", BindingFlags.Public | BindingFlags.Static)),
                        null);
                    applied++;
                }
                // SquadsCreator.CreateSquadFromRequest returns the finished Group and takes
                // the barracks as its first argument - exactly the two things we need.
                if (_createSquad != null)
                {
                    Harmony.Patch(_createSquad, null,
                        new HarmonyMethod(typeof(NetRecruit)
                            .GetMethod("CreatedPostfix", BindingFlags.Public | BindingFlags.Static)));
                    applied++;
                }
            }
            catch (Exception e) { ModPackLog.Warn("recruit patch failed: " + e.Message); }
            _hooks = applied;
            _applied = applied > 0;
            ModPackLog.Info("recruit layer armed | hooks=" + applied
                            + "（原生兵营按钮接管 + 完工归属，无快捷键）");
            return applied;
        }

        public static void RemoveAll()
        {
            try { Harmony.UnpatchAll(HarmonyId); }
            catch (Exception) { }
            _applied = false;
            _hooks = 0;
            _squadsConfig = null;
        }

        /// <summary>
        /// Prefix on SquadCreatorController.AddCreationRequestAtStructure.
        ///
        /// Host and single player: returns true, the native method runs untouched.
        /// Guest: the barracks, the workers and the weapons all live in the host's world,
        /// so the same order travels there and this side queues nothing. The player
        /// pressed the game's own button, which is the whole point - no hotkey to learn.
        /// </summary>
        public static bool AddRequestPrefix(object[] __args)
        {
            try
            {
                if (GuestMode == null || !GuestMode()) return true;
                if (__args == null || __args.Length < 4) return true;
                object structure = __args[3];
                if (structure == null) return true;

                string owner = OwnerOf == null ? null : OwnerOf(structure);
                string mine = MySeat == null ? null : MySeat();
                if (owner == null || mine == null || owner != mine)
                {
                    // The fallback path hands over the first barracks in the world, which is
                    // normally the host's. Training there would spend the host's workers
                    // without the host asking for it.
                    Say("这个兵营不是你的，训练要在自己的兵营里");
                    return false;
                }

                float x, z;
                if (!PositionOf(structure, out x, out z))
                {
                    Say("找不到这栋兵营的位置，训练没发出去");
                    return false;
                }

                int weapon = ArgInt(__args[1], -1);
                int gear = ArgInt(__args[2], -1);
                int[] skills = SkillIdsOf(__args[0]);
                Action<float, float, string, int, int, int[]> send = SendRecruit;
                if (send == null)
                {
                    Say("联机通道未就绪，训练没发出去");
                    return false;
                }
                send(x, z, owner, weapon, gear, skills);
                Say("已下单：你自己的兵营开始训练，完成后小队归你");
                // Never queue locally: this world does not own the workers or the weapons.
                return false;
            }
            catch (Exception e)
            {
                ModPackLog.Warn("recruit intercept: " + e.Message);
                Say("联机招兵出错：" + e.Message);
                return false;
            }
        }

        private static int ArgInt(object boxed, int fallback)
        {
            if (boxed == null) return fallback;
            try { return Convert.ToInt32(boxed); }
            catch (Exception) { return fallback; }
        }

        /// <summary>SkillId list out of the List&lt;StaticSkillInfo&gt; the panel passed in.</summary>
        private static int[] SkillIdsOf(object list)
        {
            IEnumerable all = list as IEnumerable;
            if (all == null) return null;
            List<int> ids = new List<int>();
            try
            {
                foreach (object info in all)
                {
                    if (info == null) continue;
                    // Real entries are StaticSkillInfo objects; a harness can hand over the
                    // bare ids, in which case the id is the element itself.
                    object id = _skillIdOf == null ? info : _skillIdOf.GetValue(info, null);
                    if (id != null) ids.Add(Convert.ToInt32(id));
                }
            }
            catch (Exception) { }
            return ids.Count == 0 ? null : ids.ToArray();
        }

        /// <summary>
        /// Queue a native training request on the barracks nearest a world point. Returns
        /// null when the request was queued, or a plain-language reason it could not be -
        /// "no barracks", "no workers", "no weapons" are the real in-game requirements.
        /// </summary>
        public static string RecruitAt(float x, float z, string owner)
        {
            return RecruitAt(x, z, owner, -1, -1, null);
        }

        /// <summary>
        /// Same, with the three choices the panel made: weapon id, gear id and skill ids.
        /// A negative weapon/gear means "let the barracks pick", which is what the basic
        /// create button sends.
        /// </summary>
        public static string RecruitAt(float x, float z, string owner,
                                       int weapon, int gear, int[] skills)
        {
            if (_addRequest == null) return "招兵接口未就绪";
            object structure = FindBarracksNear(x, z);
            if (structure == null) return "这附近没有兵营（要先盖一个带训练模块的建筑）";
            string actualOwner = OwnerOf == null ? null : OwnerOf(structure);
            if (!string.IsNullOrEmpty(owner) && actualOwner != owner)
                return "这个兵营不是你的";

            object module = _moduleField.GetValue(structure);
            if (module == null) return "这栋建筑不能训练小队";
            int queued = CountRequests(module);
            try
            {
                object skillList = BuildSkillList(skills);
                object selectedWeapon = PickResource(weapon, "eq_basic_melee_weapon");
                object selectedGear = PickResource(gear, "eq_wear_default");
                if (skillList == null) return "技能列表构造失败";
                _addRequest.Invoke(Controller(), new object[] { skillList, selectedWeapon, selectedGear, structure });

                int after = CountRequests(module);
                if (after <= queued)
                    return "没排上：确认这个兵营有可用的工人和武器";
                ModPackLog.Info("recruit queued at " + x.ToString("0") + "," + z.ToString("0")
                                + " owner=" + (actualOwner ?? "?")
                                + " skills=" + (skills == null ? 0 : skills.Length));
                return null;
            }
            catch (Exception e)
            {
                return "招兵失败：" + e.Message;
            }
        }

        /// <summary>
        /// Rebuild the host-side List&lt;StaticSkillInfo&gt; from the ids the guest sent.
        /// Unknown ids are dropped rather than failing the whole order - a mod that adds a
        /// skill the host does not have must not block training.
        /// </summary>
        private static object BuildSkillList(int[] ids)
        {
            Type infoType = _skillInfoType ?? typeof(object);
            object list;
            try { list = Activator.CreateInstance(typeof(List<>).MakeGenericType(infoType)); }
            catch (Exception) { return null; }
            if (ids == null || ids.Length == 0) return list;

            object config = SquadsConfigInstance();
            object infos = config == null || _skillsForTraining == null
                ? null : _skillsForTraining.GetValue(config, null);
            IEnumerable all = infos as IEnumerable;
            if (all == null) return list;
            try
            {
                for (int i = 0; i < ids.Length; i++)
                {
                    foreach (object info in all)
                    {
                        if (info == null || _skillIdOf == null) continue;
                        object id = _skillIdOf.GetValue(info, null);
                        if (id == null || Convert.ToInt32(id) != ids[i]) continue;
                        ((IList)list).Add(info);
                        break;
                    }
                }
            }
            catch (Exception) { }
            return list;
        }

        private static object SquadsConfigInstance()
        {
            if (_squadsConfig != null) return _squadsConfig;
            if (_allConfigs == null || _squadsConfigType == null) return null;
            try
            {
                IEnumerable all = _allConfigs.Invoke(null, null) as IEnumerable;
                if (all == null) return null;
                foreach (object cfg in all)
                {
                    if (cfg != null && _squadsConfigType.IsInstanceOfType(cfg))
                    {
                        _squadsConfig = cfg;
                        break;
                    }
                }
            }
            catch (Exception) { }
            return _squadsConfig;
        }

        /// <summary>ResourceID by number when the panel chose one, else by name.</summary>
        private static object PickResource(int value, string fallbackName)
        {
            if (_resourceIdType == null) return null;
            try
            {
                if (value >= 0) return Enum.ToObject(_resourceIdType, value);
                return Enum.Parse(_resourceIdType, fallbackName);
            }
            catch (Exception) { return Activator.CreateInstance(_resourceIdType); }
        }

        private static object Controller()
        {
            return GameBridge.Resolve("Gameplay.Units.SquadCreatorController");
        }

        private static int CountRequests(object module)
        {
            try
            {
                object list = _requestsProp == null ? null : _requestsProp.GetValue(module, null);
                ICollection c = list as ICollection;
                return c == null ? 0 : c.Count;
            }
            catch (Exception) { return 0; }
        }

        /// <summary>Nearest structure that carries a squad creator module, within reach.</summary>
        private static object FindBarracksNear(float x, float z)
        {
            object best = null;
            float bestD = float.MaxValue;
            try
            {
                object controller = Controller();
                object list = _structuresProp == null ? null : _structuresProp.GetValue(controller, null);
                IEnumerable all = list as IEnumerable;
                if (all == null) return null;
                foreach (object structure in all)
                {
                    if (structure == null) continue;
                    float sx, sz;
                    if (!PositionOf(structure, out sx, out sz)) continue;
                    float d = (sx - x) * (sx - x) + (sz - z) * (sz - z);
                    if (d > 60f * 60f) continue;      // must be the one the player is standing at
                    if (d < bestD) { bestD = d; best = structure; }
                }
            }
            catch (Exception) { }
            return best;
        }

        private static bool PositionOf(object structure, out float x, out float z)
        {
            x = z = 0f;
            try
            {
                if (_buildingPosition != null)
                {
                    object v = _buildingPosition.GetValue(structure, null);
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

        /// <summary>
        /// Public member read that accepts either a property or a field: Unity exposes
        /// transform/position as properties, test doubles as plain fields.
        /// </summary>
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

        /// <summary>
        /// Postfix on SquadsCreator.CreateSquadFromRequest: __result is the Group the native
        /// code just built, __0 is the barracks it was trained at. Whoever owns that barracks
        /// owns the squad, so the guest's corps takes it instead of the host's.
        /// </summary>
        public static void CreatedPostfix(object __result, object __0)
        {
            try
            {
                if (__result == null || OnSquadReady == null || __0 == null) return;
                string owner = OwnerOf == null ? null : OwnerOf(__0);
                OnSquadReady(__result, owner);
                ModPackLog.Info("recruit finished at barracks, owner=" + (owner ?? "?"));
            }
            catch (Exception e) { ModPackLog.Warn("recruit created hook: " + e.Message); }
        }
    }
}
