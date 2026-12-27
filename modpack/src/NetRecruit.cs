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
        private static ParameterInfo[] _addRequestParams;
        private static Type _squadsCreatorType;
        private static MethodInfo _createSquad;        // SquadsCreator.CreateSquadFromRequest
        private static FieldInfo _moduleField;         // Structure.SquadCreatorModule
        private static PropertyInfo _requestsProp;     // module.Requests
        private static FieldInfo _structuresField;     // controller.StructuresWithSquadCreator
        private static PropertyInfo _buildingPosition;
        private static Type _squadsConfigType;         // Gameplay.Units.Player.SquadsConfig
        private static Type _skillInfoType;            // Gameplay.Units.Skills.StaticSkillInfo
        private static MethodInfo _allConfigs;         // JutsuGamesConfig.Runtime.Configs.GetConfigs
        private static PropertyInfo _skillsForTraining;// SquadsConfig.SkillsForTraining
        private static PropertyInfo _skillIdOf;        // StaticSkillInfo.SkillId
        private static object _squadsConfig;           // cached ScriptableObject
        private static int _hooks;
        [ThreadStatic] private static object _replayStructure;

        /// <summary>Which owner the barracks must belong to. Set by the facade.</summary>
        public static Func<object, string> OwnerOf;
        /// <summary>Called with the finished Group so the guest's corps can take it.</summary>
        public static Action<object, string> OnSquadReady;
        /// <summary>True while this machine is a guest in a live session.</summary>
        public static Func<bool> GuestMode;
        /// <summary>Sends a recruit order to the host: x, z, owner, weapon, gear, skills.</summary>
        public static Action<float, float, string, int, int, int[]> SendRecruit;
        /// <summary>
        /// Same, plus the panel's training flag (1 = skill-training confirm, 0 = basic create,
        /// -1 = unknown). Preferred over <see cref="SendRecruit"/> when set: 0.26.10 added
        /// AddCreationRequestAtStructure(.., bool duringTraining) and the host should replay
        /// exactly what the guest pressed.
        /// </summary>
        public static Action<float, float, string, int, int, int[], int> SendRecruitEx;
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
                _addRequest = ReflectionUtil.FindMethod(_controllerType, "AddCreationRequestAtStructure");
                _addRequestParams = _addRequest == null ? null : _addRequest.GetParameters();
                string unmapped = _addRequestParams == null ? null : RequestShapeProblem(_addRequestParams);
                if (unmapped != null)
                {
                    // Never call a native method whose arguments we would have to guess.
                    ModPackLog.Warn("recruit: AddCreationRequestAtStructure has a parameter the "
                                    + "mod cannot supply (" + unmapped + "); recruiting disabled");
                    _addRequest = null;
                    _addRequestParams = null;
                }
                _moduleField = _structureType.GetField("SquadCreatorModule",
                    BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Public);
                _requestsProp = _moduleType.GetProperty("Requests",
                    BindingFlags.Public | BindingFlags.Instance);
                _structuresField = _controllerType.GetField("StructuresWithSquadCreator",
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

                return _addRequest != null && _moduleField != null && _createSquad != null
                    && _structuresField != null && _requestsProp != null && _resourceIdType != null;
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
                Type panel = ReflectionUtil.FindType("UI.InfoPanels.NewStructurePanelInfo");
                Type queue = ReflectionUtil.FindType("UI.InfoPanels.NestedUIElements.SquadRequestsQueuePanel");
                applied += PatchClick(panel, "HandleCreateSquadClicked", nameof(PanelActionPrefix));
                applied += PatchClick(panel, "HandleSquadCreationConfirmClicked", nameof(PanelActionPrefix));
                applied += PatchClick(queue, "HandleBarClicked", nameof(QueueActionPrefix));
                applied += PatchClick(queue, "HandleBarDeleteClicked", nameof(QueueActionPrefix));
            }
            catch (Exception e) { ModPackLog.Warn("recruit patch failed: " + e.Message); }
            _hooks = applied;
            _applied = applied > 0;
            ModPackLog.Info("recruit layer armed | hooks=" + applied
                            + "（原生兵营按钮接管 + 完工归属，无快捷键）");
            return applied;
        }

        private static int PatchClick(Type panel, string method, string prefix)
        {
            MethodInfo click = panel?.GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic);
            if (click == null) return 0;
            Harmony.Patch(click, new HarmonyMethod(typeof(NetRecruit).GetMethod(prefix)), null);
            return 1;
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
        /// A native save blocks training. Single player retains the vanilla path.
        /// Guest: the barracks, the workers and the weapons all live in the host's world,
        /// so the same order travels there and this side queues nothing. The player
        /// pressed the game's own button, which is the whole point - no hotkey to learn.
        /// </summary>
        public static Func<bool> CanSend;

        public static bool AddRequestPrefix(object[] __args)
        {
            try
            {
                if (GameplayPersistence.NativeSaveInProgress)
                { Say("房主正在存档，暂时不能开始训练。"); return false; }
                bool guest = GuestMode != null && GuestMode();
                if (!guest && !NetPatches.Hosting) return true;
                if (guest && CanSend != null && !CanSend())
                { Say("联机世界尚未就绪，训练没有发出，请等待同步或重连。"); return false; }
                if (__args == null || __args.Length < 4)
                { Say("训练参数尚未就绪，请重新打开自己的兵营。"); return false; }
                object structure = __args[3];
                if (!GameBridge.Alive(structure)) { Say("请先选择自己的兵营。"); return false; }

                // Only the synchronous, authenticated RecruitAt call can borrow the
                // sender's seat. NetCoop.CurrentOwner alone has a non-host idle default.
                bool replay = !guest && ReferenceEquals(_replayStructure, structure);
                if (replay) _replayStructure = null;
                string owner = TrainingOwner(structure);
                string mine = replay ? NetCoop.CurrentOwner : MySeat == null ? null : MySeat();
                if (string.IsNullOrEmpty(owner) || owner != mine)
                {
                    // The fallback path hands over the first barracks in the world, which is
                    // normally the host's. Training there would spend the host's workers
                    // without the host asking for it.
                    Say("这个兵营不是你的，训练要在自己的兵营里");
                    return false;
                }
                if (!guest) return true;

                float x, z;
                if (!PositionOf(structure, out x, out z))
                {
                    Say("找不到这栋兵营的位置，训练没发出去");
                    return false;
                }

                int weapon = ArgInt(__args[1], -1);
                int gear = ArgInt(__args[2], -1);
                int[] skills = SkillIdsOf(__args[0]);
                // 0.26.10: the fifth argument says which button was pressed.
                int training = __args.Length > 4 && __args[4] is bool
                    ? ((bool)__args[4] ? 1 : 0) : -1;
                Action<float, float, string, int, int, int[], int> sendEx = SendRecruitEx;
                Action<float, float, string, int, int, int[]> send = SendRecruit;
                if (sendEx == null && send == null)
                {
                    Say("联机通道未就绪，训练没发出去");
                    return false;
                }
                if (sendEx != null) sendEx(x, z, owner, weapon, gear, skills, training);
                else send(x, z, owner, weapon, gear, skills);
                Say("训练请求已发送，等待房主确认。");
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

        private static string TrainingOwner(object structure)
        {
            if (!GameBridge.Alive(structure) || OwnerOf == null) return null;
            string owner = OwnerOf(structure);
            if (string.IsNullOrEmpty(owner)) return null;
            // The ownership index can outlive a native claim or demolition.
            if (Equals(GameBridge.Member(structure, "IsClaimedByPlayer"), false)
                || Equals(GameBridge.Member(structure, "IsNpcStructure"), true)
                || Equals(GameBridge.Member(structure, "IsDeconstructing"), true)
                || Equals(GameBridge.Member(structure, "IsRuined"), true)
                || GameBridge.IsDemolishedOrRubble(structure)) return null;
            if (Equals(GameBridge.Member(structure, "IsHq"), true))
            {
                NetBases.Base home = NetBases.Of(owner);
                if (home == null || home.Key != NetHeadquarters.Key(structure)) return null;
            }
            return owner;
        }

        private static bool LocalTrainingAllowed(object structure)
        {
            string owner = TrainingOwner(structure);
            return owner != null && MySeat != null && owner == MySeat();
        }

        public static bool PanelActionPrefix(object __instance)
        {
            if (!NetPatches.Hosting && (GuestMode == null || !GuestMode())) return true;
            object structure = GameBridge.Member(__instance, "_displayedStructure");
            return !Equals(GameBridge.Member(__instance, "IsPanelClose"), true)
                && LocalTrainingAllowed(structure);
        }

        public static bool QueueActionPrefix(object __instance, object __0)
        {
            if (!NetPatches.Hosting && (GuestMode == null || !GuestMode())) return true;
            if (GameplayPersistence.NativeSaveInProgress) return false;
            object structure = GameBridge.Member(__instance, "_structure");
            if (!LocalTrainingAllowed(structure)) return false;
            // Production bars are pooled. Their previous request may already have
            // completed or belong to a different building when the click runs.
            object request = GameBridge.Member(__0, "SquadCreationRequest");
            object module = GameBridge.Member(structure, "SquadCreatorModule");
            IList queue = GameBridge.Member(module, "Requests") as IList;
            return request != null && queue != null && queue.Contains(request);
        }

        internal static void RefreshPanel(object panel, object structure)
        {
            if (!NetPatches.Hosting && (GuestMode == null || !GuestMode())) return;
            if (!ReferenceEquals(GameBridge.Member(panel, "_displayedStructure"), structure)
                || !Equals(GameBridge.Member(GameBridge.Member(structure, "Draft"), "HasSquadCreationModule"), true)) return;
            bool allowed = LocalTrainingAllowed(structure);
            SetModule(GameBridge.Member(panel, "createSquadPanel"), structure, allowed, false);
            SetModule(GameBridge.Member(panel, "squadRequestsQueuePanel"), structure, allowed, false);
            if (!allowed) SetModule(GameBridge.Member(panel, "skillTrainingModule"), structure, false, true);
        }

        // Use the native lifecycle, including queue event unsubscription. Re-enabling
        // every refresh would repeatedly subscribe the queue to its building.
        private static void SetModule(object module, object structure, bool show, bool training)
        {
            object active = GameBridge.Member(GameBridge.Member(module, "gameObject"), "activeSelf");
            if (!(active is bool) || (bool)active == show) return;
            try
            {
                string method = show ? "Enable" : training ? "ClosePanel" : "Disable";
                module.GetType().GetMethod(method).Invoke(module, show ? new object[] { structure, true } : null);
            }
            catch (Exception e) { ModPackLog.Warn("recruit panel: " + (e.InnerException ?? e).Message); }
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
            return RecruitAt(x, z, owner, weapon, gear, skills, -1);
        }

        /// <summary>
        /// Same, with the panel's training flag: 1 = the skill-training confirm, 0 = the basic
        /// create button, -1 = unknown (an older guest): inferred from the choices instead.
        /// </summary>
        public static string RecruitAt(float x, float z, string owner,
                                       int weapon, int gear, int[] skills, int training)
        {
            if (GameplayPersistence.NativeSaveInProgress) return "房主正在存档，暂时不能开始训练。";
            if (_addRequest == null) return "招兵接口未就绪";
            object structure = FindBarracksNear(x, z);
            if (structure == null) return "这附近没有兵营（要先盖一个带训练模块的建筑）";
            string actualOwner = TrainingOwner(structure);
            if (string.IsNullOrEmpty(owner) || actualOwner != owner)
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
                bool duringTraining = training >= 0 ? training != 0
                    : InferTraining(selectedWeapon, selectedGear, skills);
                string problem;
                object[] args = BuildRequestArgs(_addRequestParams, skillList, selectedWeapon,
                                                 selectedGear, structure, duringTraining, out problem);
                if (args == null) return "招兵接口参数对不上：" + problem;
                object controller = Controller();
                _replayStructure = structure;
                try { _addRequest.Invoke(controller, args); }
                finally { _replayStructure = null; }

                int after = CountRequests(module);
                if (after <= queued)
                    return "没排上：确认这个兵营有可用的工人和武器";
                ModPackLog.Info("recruit queued at " + x.ToString("0") + "," + z.ToString("0")
                                + " owner=" + (actualOwner ?? "?")
                                + " skills=" + (skills == null ? 0 : skills.Length));
                return null;
            }
            catch (TargetInvocationException e)
            {
                return "招兵失败：" + (e.InnerException ?? e).Message;
            }
            catch (Exception e)
            {
                return "招兵失败：" + e.Message;
            }
        }

        // ------------------------------------------------------ argument mapping

        private enum Slot { Skills, Weapon, Gear, Structure, Training, Default, Unknown }

        /// <summary>
        /// What a parameter of AddCreationRequestAtStructure is for, decided by its type
        /// and name rather than its position - the game has already inserted a parameter
        /// once (0.26.10 duringTraining) and may again.
        /// </summary>
        private static Slot SlotOf(ParameterInfo p, int resourceIndex)
        {
            Type t = p.ParameterType;
            string n = (p.Name ?? "").ToLowerInvariant();
            if (t == typeof(bool)) return n.Contains("train") ? Slot.Training : Slot.Default;
            if (t.IsEnum && t.Name == "ResourceID")
            {
                if (n.Contains("weapon")) return Slot.Weapon;
                if (n.Contains("gear")) return Slot.Gear;
                return resourceIndex == 0 ? Slot.Weapon : resourceIndex == 1 ? Slot.Gear : Slot.Unknown;
            }
            if (t.Name == "Structure" || n == "structure"
                || (t.IsClass && t.FullName != null && t.FullName.StartsWith("Gameplay.Rebuilding.")))
                return Slot.Structure;
            if (typeof(IEnumerable).IsAssignableFrom(t) && t != typeof(string)) return Slot.Skills;
            if (p.IsOptional || t.IsValueType) return Slot.Default;
            return Slot.Unknown;
        }

        /// <summary>Null when every parameter has a meaning; otherwise the first one that does not.</summary>
        public static string RequestShapeProblem(ParameterInfo[] ps)
        {
            if (ps == null) return "no method";
            bool skills = false, weapon = false, gear = false, structure = false;
            int resources = 0;
            for (int i = 0; i < ps.Length; i++)
            {
                Slot s = SlotOf(ps[i], resources);
                if (ps[i].ParameterType.IsEnum && ps[i].ParameterType.Name == "ResourceID") resources++;
                switch (s)
                {
                    case Slot.Skills: skills = true; break;
                    case Slot.Weapon: weapon = true; break;
                    case Slot.Gear: gear = true; break;
                    case Slot.Structure: structure = true; break;
                    case Slot.Unknown: return ps[i].ParameterType.Name + " " + ps[i].Name;
                }
            }
            if (!skills) return "skill list";
            if (!weapon) return "weapon";
            if (!gear) return "gear";
            if (!structure) return "structure";
            return null;
        }

        /// <summary>
        /// Argument array for AddCreationRequestAtStructure, filled by meaning. Null (with
        /// the reason) when the method has a parameter we cannot honestly supply.
        /// </summary>
        public static object[] BuildRequestArgs(ParameterInfo[] ps, object skillList, object weapon,
                                                object gear, object structure, bool duringTraining,
                                                out string problem)
        {
            problem = RequestShapeProblem(ps);
            if (problem != null) return null;
            object[] args = new object[ps.Length];
            int resources = 0;
            for (int i = 0; i < ps.Length; i++)
            {
                Type t = ps[i].ParameterType;
                switch (SlotOf(ps[i], resources))
                {
                    case Slot.Skills: args[i] = skillList; break;
                    case Slot.Weapon: args[i] = weapon; break;
                    case Slot.Gear: args[i] = gear; break;
                    case Slot.Structure: args[i] = structure; break;
                    case Slot.Training: args[i] = duringTraining; break;
                    default:
                        args[i] = ps[i].HasDefaultValue && !(ps[i].DefaultValue is DBNull)
                                  && ps[i].DefaultValue != null
                            ? ps[i].DefaultValue
                            : (t.IsValueType ? Activator.CreateInstance(t) : null);
                        break;
                }
                if (t.IsEnum && t.Name == "ResourceID") resources++;
            }
            return args;
        }

        /// <summary>
        /// An older guest does not send the training flag. The basic create button always
        /// sends the default weapon/gear and no skills (NewStructurePanelInfo.
        /// HandleCreateSquadClicked), so anything else came from the training confirm.
        /// </summary>
        public static bool InferTraining(object weapon, object gear, int[] skills)
        {
            if (skills != null && skills.Length > 0) return true;
            string w = weapon == null ? "" : weapon.ToString();
            string g = gear == null ? "" : gear.ToString();
            bool basicWeapon = w.Length == 0 || w == "eq_basic_melee_weapon";
            bool basicGear = g.Length == 0 || g == "eq_wear_default";
            return !(basicWeapon && basicGear);
        }

        /// <summary>Null when this game's recruit entry point can be driven by the mod.</summary>
        public static string ProbeSurface()
        {
            Type controller = ReflectionUtil.FindType("Gameplay.Units.SquadCreatorController");
            if (controller == null) return "兵营控制器缺失";
            MethodInfo m = ReflectionUtil.FindMethod(controller, "AddCreationRequestAtStructure");
            if (m == null) return "AddCreationRequestAtStructure 不存在";
            string problem = RequestShapeProblem(m.GetParameters());
            return problem == null ? null : "无法提供参数 " + problem;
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
                object list = _structuresField == null ? null : _structuresField.GetValue(controller);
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
