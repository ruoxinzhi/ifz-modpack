using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using HarmonyLib;
using UnityEngine;

namespace IFZ.ModPack
{
    /// <summary>Read-only native presentation; all gameplay mutations remain in the owning systems.</summary>
    public static class GameplayPresentation
    {
        private const string HarmonyId = "ifz.modpack.gameplaypresentation";
        private const int HistoryLimit = 40, PersonLimit = 64;
        internal const int MaxPendingDeployments = NetPeerRegistry.MaxPeers * 4;
        internal const int MaxWorldMarkers = MinefieldControl.MaxMines + MaxPendingDeployments + 1;
        private const float DeploymentArrivalMeters = 8f, DeploymentTimeoutSeconds = 120f;
        internal const int DeploymentNone = 0, DeploymentDecoy = 1, DeploymentMine = 2;
        private static readonly Harmony Harmony = new Harmony(HarmonyId);
        private static ModPackConfig _config;
        private static int _nextEvent;
        private static float _requestWindow;
        private static int _requestsInWindow;
        private static WeakReference _personTooltip, _tooltipPerson;
        private static readonly Vector3[] PersonCorners = new Vector3[4];
        private static readonly object[] PersonCornerArgs = { PersonCorners };
        private static Vector3 _nativePersonScale, _appliedPersonScale;
        private static float _personFit = 1f;
        private static float _tooltipRefreshedAt = -1f;
        private static bool _refreshingTooltip;
        public static Action<string, string> NotificationSink;
        public static Func<string, bool> RequestPerson;
        public static string LastActionResult { get; private set; }
        internal static Func<object, Vector3, string> DeploymentMove;
        internal static Func<object, string> DeploymentStop;

        private sealed class PendingDeployment
        {
            internal object Squad;
            internal string Owner;
            internal byte Action;
            internal Vector3 Position;
            internal float Elapsed, Timeout;
        }
        private static readonly List<PendingDeployment> PendingDeployments = new List<PendingDeployment>();

        internal const byte MineMarker = 1, DecoyMarker = 2,
            MineDeploymentMarker = 3, DecoyDeploymentMarker = 4;

        internal sealed class WorldMarker
        {
            internal string Key;
            internal byte Kind;
            internal Vector3 Position;
            internal float Remaining;
        }

        internal sealed class EventEntry
        {
            internal int Id, Day;
            internal float Until;
            internal string Title, Body;
            internal bool Notify = true;
        }
        internal sealed class ColonyView
        {
            internal readonly string[] Sections = new string[4];
            internal readonly List<EventEntry> History = new List<EventEntry>();
            internal readonly List<WorldMarker> Markers = new List<WorldMarker>();
            internal float ColdUntil, QuietUntil;
            internal string Solar;
            internal bool MineAvailable, DecoyAvailable, DecoyActive;
            internal int MinesRemaining, DecoyHandle;
            internal float MineCost, MineArm, DecoyCost, DecoyDuration, DecoyRadius, DecoyUntil, DecoyCooldown, Capacity;
            internal FactionSection Rules;
        }
        private sealed class PersonView
        {
            internal string Owner, Body;
            internal float RequestedAt, ReceivedAt = -1f;
            internal bool Submitted;
        }
        private static readonly Dictionary<string, List<EventEntry>> History = new Dictionary<string, List<EventEntry>>(StringComparer.Ordinal);
        private static readonly Dictionary<string, PersonView> People = new Dictionary<string, PersonView>(StringComparer.Ordinal);
        private sealed class WorkerTooltipView
        {
            internal WeakReference Tooltip, Person;
            internal NativeGameplayUi.Flow Flow;
            internal object Label;
            internal string Body;
            internal float Width, Height, Scale, ScreenWidth, AvailableHeight;
            internal readonly Vector3[] NativeCorners = new Vector3[4], DetailCorners = new Vector3[4];
        }
        private static readonly List<WorkerTooltipView> WorkerTooltips = new List<WorkerTooltipView>();
        private static readonly Dictionary<Type, MethodInfo> TooltipCornerMethods = new Dictionary<Type, MethodInfo>();
        private static readonly Dictionary<string, PropertyInfo> TooltipScreenProperties = new Dictionary<string, PropertyInfo>(StringComparer.Ordinal);
        private static ColonyView _remote;
        private static string _remoteOwner;

        public static int Apply(ModPackConfig config)
        {
            try { Harmony.UnpatchAll(HarmonyId); } catch (Exception) { }
            RetireWorkerTooltips();
            _config = config;
            if (config == null || !config.Enabled) { RemoveAll(); return 0; }
            DeploymentMove = delegate(object squad, Vector3 destination)
            {
                return NetWorld.MoveGround(squad, new NetOrders.GroundMove
                {
                    X = destination.x, Y = destination.y, Z = destination.z,
                    MouseX = destination.x, MouseY = destination.y, MouseZ = destination.z
                });
            };
            DeploymentStop = NetWorld.StopGroup;
            Type tooltip = ReflectionUtil.FindType("UI.Tooltips.SquadMemberTooltip");
            MethodInfo description = tooltip == null ? null : tooltip.GetMethod("GetSoldierDescription", BindingFlags.NonPublic | BindingFlags.Instance);
            int applied = 0;
            if (description != null)
            {
                var retire = new HarmonyMethod(typeof(GameplayPresentation).GetMethod(nameof(PersonTooltipRetiredPostfix)));
                if (TryPatch(description, null,
                    new HarmonyMethod(typeof(GameplayPresentation).GetMethod(nameof(PersonTooltipPostfix))),
                    "SquadMemberTooltip.GetSoldierDescription")) applied++;
                MethodInfo hide = tooltip.GetMethod("Hide", BindingFlags.Public | BindingFlags.Instance);
                if (hide != null && TryPatch(hide, null, retire, "SquadMemberTooltip.Hide")) applied++;
                MethodInfo text = tooltip.GetMethod("Show", BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(string) }, null);
                if (text != null && TryPatch(text, retire, null, "SquadMemberTooltip.Show(string)")) applied++;
            }
            Type worker = ReflectionUtil.FindType("UI.Tooltips.WorkerTooltip");
            Type character = ReflectionUtil.FindType("Gameplay.Units.Characters.Character");
            MethodInfo showWorker = worker == null || character == null ? null
                : worker.GetMethod("Show", BindingFlags.Public | BindingFlags.Instance, null, new[] { character }, null);
            if (showWorker != null)
            {
                if (TryPatch(showWorker, null,
                    new HarmonyMethod(typeof(GameplayPresentation).GetMethod(nameof(WorkerTooltipPostfix))),
                    "WorkerTooltip.Show")) applied++;
                MethodInfo hide = worker.GetMethod("Hide", BindingFlags.Public | BindingFlags.Instance);
                if (hide != null)
                {
                    if (TryPatch(hide, null,
                        new HarmonyMethod(typeof(GameplayPresentation).GetMethod(nameof(WorkerTooltipRetiredPostfix))),
                        "WorkerTooltip.Hide")) applied++;
                }
            }
            // Both native tooltips inherit the same cursor update from TooltipUI.
            Type cursor = showWorker != null ? worker : description != null ? tooltip : null;
            MethodInfo update = cursor?.GetMethod("Update", BindingFlags.Public | BindingFlags.Instance);
            if (update != null && TryPatch(update, null,
                new HarmonyMethod(typeof(GameplayPresentation).GetMethod(nameof(WorkerTooltipPositionPostfix))),
                "TooltipUI.Update")) applied++;
            return applied;
        }

        private static bool TryPatch(MethodInfo method, HarmonyMethod prefix, HarmonyMethod postfix, string label)
        {
            if (method == null) return false;
            // GetMethod on a derived tooltip returns inherited virtual methods with the
            // derived type as ReflectedType. Harmony must receive the implementation from
            // its declaring type (for example TooltipUI.Update), otherwise it rejects the
            // target before the rest of the startup UI can be installed.
            try
            {
                MethodInfo target = DeclaredImplementation(method);
                Harmony.Patch(target, prefix, postfix);
                return true;
            }
            catch (Exception e)
            {
                ModPackLog.Warn("gameplay presentation patch failed " + label + ": " + ModPackLog.Detail(e));
                return false;
            }
        }

        private static MethodInfo DeclaredImplementation(MethodInfo method)
        {
            if (method == null || method.DeclaringType == null || method.ReflectedType == method.DeclaringType)
                return method;
            Type[] parameters = Array.ConvertAll(method.GetParameters(), p => p.ParameterType);
            MethodInfo declared = method.DeclaringType.GetMethod(method.Name,
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static
                    | BindingFlags.DeclaredOnly, null, parameters, null);
            return declared ?? method.GetBaseDefinition();
        }

        public static void RemoveAll()
        {
            try { Harmony.UnpatchAll(HarmonyId); } catch (Exception) { }
            _config = null;
            DeploymentMove = null;
            DeploymentStop = null;
            RefreshPersonTooltip(null);
            ResetSession();
        }

        public static void ResetSession()
        {
            History.Clear(); _nextEvent = 0; LastActionResult = null;
            PendingDeployments.Clear();
            GameplayWorldMarkers.Reset();
            NetGameplay.Disconnect();
        }

        internal static void ClearRemote()
        {
            RetireWorkerTooltips();
            _remote = null; _remoteOwner = null; People.Clear();
            _requestWindow = 0f; _requestsInWindow = 0;
            ClearPersonTooltip();
        }

        public static void Tick(float deltaTime)
        {
            if (_config == null || !_config.Enabled) return;
            float now = Time.unscaledTime;
            TickDeployment(deltaTime);
            if (NetPatches.WorldAuthority)
                GameplayWorldMarkers.Sync(CaptureWorldMarkers(GameplayColonies.LocalOwner));
            DecoyMapHud.Tick();
            if (NetPatches.WorldAuthority && NetPatches.SessionActive) NetGameplay.TickDecoy();
            if (_tooltipRefreshedAt < 0f || now < _tooltipRefreshedAt || now - _tooltipRefreshedAt >= .5f)
            {
                _tooltipRefreshedAt = now;
                RefreshPersonTooltip(null);
                RefreshWorkerTooltips(null);
            }
            if (People.Count == 0) return;
            var expired = new List<string>();
            foreach (KeyValuePair<string, PersonView> person in People)
                if (now < person.Value.RequestedAt || now - person.Value.RequestedAt > 120f) expired.Add(person.Key);
            foreach (string id in expired) People.Remove(id);
        }

        public static void ShowNotice(string title, string body)
        {
            if (string.IsNullOrEmpty(body)) return;
            Action<string, string> sink = NotificationSink;
            if (sink != null)
            {
                try { sink(title ?? "基地", body); return; }
                catch (Exception e) { ModPackLog.VerboseInfo("gameplay notice: " + e.Message); }
            }
            ModPackHud.SetStatus((title ?? "基地") + "：" + body, 10f);
        }

        public static void RecordEvent(string owner, string title, string body, float until)
        {
            Record(owner, title, body, until, true);
        }

        internal static void RecordActionOutcome(string owner, string title, string body)
        {
            Record(owner, title, body, 0f, false);
            if (owner == GameplayColonies.LocalOwner) ShowNotice(title, body);
        }

        private static void Record(string owner, string title, string body, float until, bool notify)
        {
            if (!NetPatches.WorldAuthority || string.IsNullOrEmpty(title) || string.IsNullOrEmpty(body)) return;
            owner = owner ?? "";
            List<EventEntry> events;
            if (!History.TryGetValue(owner, out events)) History[owner] = events = new List<EventEntry>();
            var entry = new EventEntry { Id = ++_nextEvent, Day = Math.Max(0, GameBridge.Day), Until = Math.Max(0f, until),
                Title = Bound(title, 96), Body = Bound(body, 768), Notify = notify };
            events.Add(entry);
            if (events.Count > HistoryLimit) events.RemoveAt(0);
            if (notify && (owner.Length == 0 || owner == GameplayColonies.LocalOwner)) ShowNotice(entry.Title, entry.Body);
        }

        private static List<EventEntry> EventsFor(string owner)
        {
            var result = new List<EventEntry>(); List<EventEntry> events;
            if (History.TryGetValue("", out events)) result.AddRange(events);
            if (History.TryGetValue(owner, out events)) result.AddRange(events);
            result.Sort((a, b) => b.Id.CompareTo(a.Id));
            if (result.Count > HistoryLimit) result.RemoveRange(HistoryLimit, result.Count - HistoryLimit);
            return result;
        }

        public static string ColonySection(string owner, int section)
        {
            if (string.IsNullOrEmpty(owner) || section < 0 || section > 4) return "";
            ColonyView view;
            if (!NetPatches.WorldAuthority)
            {
                if (owner != NetPatches.CurrentSeat) return "仅可查看自己的基地状态。";
                if (_remote == null || _remoteOwner != owner) return "正在等待房主发送基地状态。";
                view = _remote;
            }
            else view = CaptureColony(owner);
            if (section == 4) return HistoryBody(view.History);
            string body = view.Sections[section] ?? "尚未取得状态。";
            if (section == 3)
            {
                if ((_config == null || _config.Hud == null || _config.Hud.ShowSolarTerm) && !string.IsNullOrEmpty(view.Solar))
                    body += "\n" + view.Solar;
                if (view.ColdUntil > GameBridge.Now) body += "\n寒潮" + Remaining(view.ColdUntil) + "。";
                if (view.QuietUntil > GameBridge.Now) body += "\n额外夜袭和增援已暂停，" + Remaining(view.QuietUntil) + "。";
            }
            return body;
        }

        private static ColonyView CaptureColony(string owner)
        {
            ModPackConfig cfg = _config ?? new ModPackConfig();
            var view = new ColonyView { Rules = FactionPatches.Settings ?? cfg.Faction ?? new FactionSection(),
                ColdUntil = ColonyEventDirector.ColdActive(GameBridge.Now) ? ColonyEventDirector.ColdUntil : 0f,
                QuietUntil = ThreatDirector.SuppressedUntil, Solar = SolarTermPatches.Display() };
            CaptureActions(view, owner, cfg);
            RationingState.Ledger ration = RationingState.For(owner);
            RationingSection r = cfg.Rationing ?? new RationingSection();
            bool rationing = RationingPatches.Applied;
            int level = ration == null ? 0 : ration.Level;
            float dailyFood = r.DailyFoodPerCitizen > 0f ? r.DailyFoodPerCitizen : 1f;
            view.Sections[0] = ration == null ? "尚未统计口粮和罐头能吃几天。"
                : "按正常饭量，口粮和罐头约够吃 " + ration.Days.ToString("0.0") + " 天。"
                    + "\n" + ration.Citizens + " 人，每人每天 " + dailyFood.ToString("0.##")
                    + " 份，合计 " + (Math.Max(1, ration.Citizens) * dailyFood).ToString("0.##") + " 份。";
            float stockRations = GameplayColonies.Resource(owner, "res_food_rations"), stockCans = GameplayColonies.Resource(owner, "res_cans");
            if (stockRations >= 0f && stockCans >= 0f) view.Sections[0] += "\n当前口粮 " + stockRations.ToString("0.##")
                + "，罐头 " + stockCans.ToString("0.##") + "。";
            if (!rationing) view.Sections[0] += "\n自动配给未启用。";
            else
            {
                if (ration != null)
                    view.Sections[0] += "\n\n" + (level == 0 ? "正常配给" : level == 1 ? "节省配给" : "紧急配给")
                        + "：耗粮为平时的 " + Percent(RationingMath.ConsumptionFactor(level, r))
                        + "，工作效率为平时的 " + Percent(RationingMath.EfficiencyFactor(level, r)) + "。";
                if (r.DaysForFullRations > Math.Max(0f, r.DaysForHalfRations))
                    view.Sections[0] += "\n储备不足 " + r.DaysForFullRations.ToString("0.##") + " 天时，自动节省口粮。";
                if (r.DaysForHalfRations > 0f)
                    view.Sections[0] += "\n储备不足 " + r.DaysForHalfRations.ToString("0.##") + " 天时，改为紧急配给。";
                view.Sections[0] += "\n补足储备后自动恢复。口粮法令更严格时，以法令为准。";
            }
            if (view.ColdUntil > 0f) view.Sections[0] += "\n寒潮期间耗粮再乘以 "
                + Percent(ColonyEventDirector.ColdConsumptionFactor(GameBridge.Now)) + "。";
            float? nativeConsumption = RationingPatches.ConsumptionFor(owner);
            view.Sections[0] += nativeConsumption.HasValue ? "\n当前实际耗粮为平时的 " + Percent(nativeConsumption.Value) + "。"
                : "\n当前实际耗粮尚未确认。";
            LogisticsState.Ledger supply = LogisticsState.For(owner);
            LogisticsSection s = cfg.Logistics ?? new LogisticsSection();
            bool heating = LogisticsPatches.Applied && cfg.Weather != null && cfg.Weather.Enabled;
            view.Sections[1] = (!heating ? "自动供暖未启用。" : (supply == null || supply.Checks == 0 ? "尚未统计供暖情况。"
                    : "最近一次满足了 " + Percent(supply.Coverage) + " 的供暖需求。"
                        + (supply.Coverage < .999f ? "请补充燃料或木材。" : "")
                        + "\n累计消耗燃料 " + supply.Fuel.ToString("0.##") + "、木材 " + supply.Wood.ToString("0.##")
                        + "。共检查 " + supply.Checks + " 次，供暖不足 " + supply.ShortChecks + " 次。")
                    + "\n低于 " + s.HeatingStartTemperature.ToString("0.#") + "°C 时优先烧燃料，不足时再烧木材。")
                + "\n\n易腐食物每日腐坏比例 " + Percent(heating && EnvironmentModel.Valid
                    ? LogisticsMath.SpoilageFractionPerDay(EnvironmentModel.Temperature, s) : 0f)
                + "；累计损失 " + (supply == null ? "0" : supply.Spoiled.ToString("0.##")) + "。罐头不会因此腐坏。";
            view.Sections[2] = FactionPatches.Applied ? ResidentStatus(FactionControl.CaptureFor(owner), view.Rules) : "居民诉求未启用。";
            view.Sections[3] = (view.ColdUntil > 0f ? "寒潮期间工作效率为平时的 " + Percent(ColonyEventDirector.ColdEfficiencyFactor(GameBridge.Now)) + "。" : "当前没有寒潮。")
                + "\n" + (DecoyControl.Active && DecoyControl.Owner == owner ? DecoyControl.StatusLine() : "本基地没有运作中的诱饵。")
                + "\n全地图还可布设 " + (MinefieldControl.MaxMines - MinefieldControl.Mines.Count) + " 枚地雷。";
            view.Markers.AddRange(CaptureWorldMarkers(owner));
            view.History.AddRange(EventsFor(owner));
            return view;
        }

        private static string ResidentStatus(FactionProgress factions, FactionSection rules)
        {
            var politics = new StringBuilder();
            if (factions.DemandFaction != 0)
            {
                var group = (Faction)factions.DemandFaction;
                politics.Append("待答复：").Append(FactionMath.FactionName(group)).Append("需要 ")
                    .Append(FactionMath.DemandCost(group, rules).ToString("0.##")).Append(" ").Append(FactionMath.DemandResourceName(group))
                    .Append("。截止第 ").Append(factions.DemandExpiresOnDay).Append(" 天，逾期视为拒绝。");
            }
            else politics.Append("目前没有需要答复的诉求。");
            politics.Append("\n本基地的工人、士兵和老住户各有诉求。忠诚度最低的一组会提出物资请求。\n");
            foreach (FactionProgressEntry entry in factions.Factions)
            {
                bool compliant = entry.ComplianceUntilDay > GameBridge.Day;
                politics.Append("\n").Append(FactionMath.FactionName((Faction)entry.Faction)).Append("：忠诚度 ").Append(Percent(entry.Loyalty))
                    .Append("，工作效率 ").Append(Percent(FactionMath.EfficiencyMultiplier(entry.Loyalty, compliant, rules)));
                if (compliant) politics.Append("，强制服从还剩 ").Append(entry.ComplianceUntilDay - GameBridge.Day).Append(" 天");
            }
            if (factions.Factions.Count == 0) politics.Append("\n尚未统计居民忠诚度。");
            politics.Append("\n\n满足诉求会提高忠诚度，拒绝则降低。")
                .Append("\n低于 ").Append(Percent(rules.StrikeThreshold)).Append(" 时，工作效率降至 ").Append(Percent(rules.StrikeEfficiency)).Append("。");
            if (rules.SoldierRefusalChance > 0f) politics.Append("部分士兵还会拒绝开火。");
            politics.Append("强制服从期间不受这些惩罚。")
                .Append("\n达到 ").Append(Percent(rules.HighLoyaltyThreshold)).Append(" 时，工作效率提高 ").Append(Percent(rules.HighLoyaltyBonus)).Append("。");
            return politics.ToString();
        }

        internal static bool DecoyVisibleTo(string observer)
        {
            return DecoyControl.Active && (NetVision.Shared(observer, DecoyControl.Owner)
                || NetVision.CanSee(observer, DecoyControl.Position.x, DecoyControl.Position.z));
        }

        private static List<WorldMarker> CaptureWorldMarkers(string observer)
        {
            var markers = new List<WorldMarker>();
            foreach (Mine mine in MinefieldControl.Mines)
                markers.Add(new WorldMarker
                {
                    Key = "mine:" + mine.Id,
                    Kind = MineMarker,
                    Position = mine.Pos,
                    Remaining = Math.Max(0f, mine.ArmedAt - GameBridge.Now)
                });
            if (DecoyVisibleTo(observer))
                markers.Add(new WorldMarker
                {
                    Key = "decoy",
                    Kind = DecoyMarker,
                    Position = DecoyControl.Position,
                    Remaining = DecoyControl.HoursLeft * GameBridge.HourSeconds
                });
            for (int i = 0; i < PendingDeployments.Count; i++)
            {
                PendingDeployment pending = PendingDeployments[i];
                // A planned destination is not yet a device that an opponent could observe.
                if (pending.Action == 0 && !NetVision.Shared(observer, pending.Owner)) continue;
                int handle;
                if (!NetHost.TryHandleOf(pending.Squad, out handle))
                    handle = NetPatches.WorldAuthority ? NetHost.HandleOf(pending.Squad)
                        : NetGroups.HandleOf(pending.Squad);
                float distance = 0f;
                object current = GameBridge.Member(pending.Squad, "Position");
                if (current is Vector3)
                    distance = Vector3.Distance((Vector3)current, pending.Position);
                markers.Add(new WorldMarker
                {
                    Key = "deployment:" + handle,
                    Kind = pending.Action == 1 ? MineDeploymentMarker : DecoyDeploymentMarker,
                    Position = pending.Position,
                    Remaining = Finite(distance) ? Math.Max(0f, distance) : 0f
                });
            }
            return markers;
        }

        private static string HistoryBody(List<EventEntry> events)
        {
            if (events.Count == 0) return "本局尚无已记录事件。";
            var body = new StringBuilder();
            foreach (EventEntry entry in events)
            {
                if (body.Length > 0) body.Append("\n\n");
                body.Append("第 ").Append(entry.Day).Append(" 天 · ").Append(entry.Title).Append('\n').Append(entry.Body);
                if (entry.Until > 0f) body.Append("\n有效时段：").Append(Remaining(entry.Until)).Append("。");
            }
            return body.ToString();
        }

        private static string Remaining(float until)
        {
            if (until <= 0f || until <= GameBridge.Now) return "当前无有效修正";
            return "还剩 " + ((until - GameBridge.Now) / Math.Max(0.01f, GameBridge.HourSeconds)).ToString("0.0") + " 游戏小时";
        }

        internal static void WriteColonyTail(NetWriter writer, string owner)
        {
            ColonyView view = CaptureColony(owner); FactionSection s = view.Rules;
            writer.U8(2).F32(s.ConcedeGain).F32(s.RefuseLoss).F32(s.SuppressLoss).F32(s.RecoveryPerDay)
                .F32(s.StrikeThreshold).F32(s.StrikeEfficiency).F32(s.HighLoyaltyThreshold).F32(s.HighLoyaltyBonus)
                .F32(s.SoldierRefusalChance).F32(view.ColdUntil).F32(view.QuietUntil);
            foreach (string section in view.Sections) writer.Text(Bound(section, 3072));
            writer.Text(Bound(view.Solar, 512));
            writer.Bool(view.MineAvailable).Bool(view.DecoyAvailable).Bool(view.DecoyActive).I32(view.MinesRemaining).I32(view.DecoyHandle)
                .F32(view.MineCost).F32(view.MineArm).F32(view.DecoyCost).F32(view.DecoyDuration).F32(view.DecoyRadius)
                .F32(view.DecoyUntil).F32(view.DecoyCooldown).F32(view.Capacity);
            writer.U8((byte)view.History.Count);
            foreach (EventEntry entry in view.History)
                writer.I32(entry.Id).I32(entry.Day).F32(entry.Until).Text(entry.Title).Text(entry.Body).Bool(entry.Notify);
            writer.U8((byte)view.Markers.Count);
            foreach (WorldMarker marker in view.Markers)
                writer.Text(marker.Key).U8(marker.Kind).F32(marker.Position.x).F32(marker.Position.y)
                    .F32(marker.Position.z).F32(marker.Remaining);
        }

        internal static bool ReadColonyTail(NetReader reader, FactionSection rules, out ColonyView view)
        {
            view = null;
            if (!reader.HasMore()) return true;
            byte schema = reader.U8();
            if (schema != 1 && schema != 2) return false;
            var candidate = new ColonyView { Rules = rules };
            rules.ConcedeGain = reader.F32(); rules.RefuseLoss = reader.F32(); rules.SuppressLoss = reader.F32();
            rules.RecoveryPerDay = reader.F32(); rules.StrikeThreshold = reader.F32(); rules.StrikeEfficiency = reader.F32();
            rules.HighLoyaltyThreshold = reader.F32(); rules.HighLoyaltyBonus = reader.F32(); rules.SoldierRefusalChance = reader.F32();
            candidate.ColdUntil = reader.F32(); candidate.QuietUntil = reader.F32();
            foreach (float value in new[] { rules.ConcedeGain, rules.RefuseLoss, rules.SuppressLoss, rules.RecoveryPerDay,
                rules.StrikeThreshold, rules.StrikeEfficiency, rules.HighLoyaltyThreshold, rules.HighLoyaltyBonus, rules.SoldierRefusalChance })
                if (!Finite(value) || value < 0f) return false;
            if (!Finite(candidate.ColdUntil) || !Finite(candidate.QuietUntil) || candidate.ColdUntil < 0f || candidate.QuietUntil < 0f) return false;
            for (int i = 0; i < 4; i++)
            {
                candidate.Sections[i] = reader.Text();
                if (candidate.Sections[i].Length > 3072) return false;
            }
            candidate.Solar = reader.Text();
            if (candidate.Solar.Length > 512) return false;
            candidate.MineAvailable = reader.Bool(); candidate.DecoyAvailable = reader.Bool(); candidate.DecoyActive = reader.Bool();
            candidate.MinesRemaining = reader.I32(); candidate.DecoyHandle = reader.I32();
            candidate.MineCost = reader.F32(); candidate.MineArm = reader.F32(); candidate.DecoyCost = reader.F32();
            candidate.DecoyDuration = reader.F32(); candidate.DecoyRadius = reader.F32(); candidate.DecoyUntil = reader.F32();
            candidate.DecoyCooldown = reader.F32(); candidate.Capacity = reader.F32();
            if (candidate.MinesRemaining < 0 || candidate.MinesRemaining > MinefieldControl.MaxMines || candidate.DecoyHandle < 0
                || candidate.Capacity > 500f) return false;
            foreach (float value in new[] { candidate.MineCost, candidate.MineArm, candidate.DecoyCost, candidate.DecoyDuration,
                candidate.DecoyRadius, candidate.DecoyUntil, candidate.DecoyCooldown, candidate.Capacity })
                if (!Finite(value) || value < 0f) return false;
            int count = reader.U8();
            if (count > HistoryLimit) return false;
            int previous = int.MaxValue;
            for (int i = 0; i < count; i++)
            {
                var entry = new EventEntry { Id = reader.I32(), Day = reader.I32(), Until = reader.F32(), Title = reader.Text(), Body = reader.Text(), Notify = reader.Bool() };
                if (entry.Id <= 0 || entry.Id >= previous || entry.Day < 0 || !Finite(entry.Until) || entry.Until < 0f
                    || entry.Title.Length == 0 || entry.Title.Length > 96 || entry.Body.Length == 0 || entry.Body.Length > 768) return false;
                candidate.History.Add(entry); previous = entry.Id;
            }
            if (schema >= 2)
            {
                int markers = reader.U8();
                if (markers > MaxWorldMarkers) return false;
                var keys = new HashSet<string>(System.StringComparer.Ordinal);
                for (int i = 0; i < markers; i++)
                {
                    var marker = new WorldMarker
                    {
                        Key = reader.Text(), Kind = reader.U8(),
                        Position = new Vector3(reader.F32(), reader.F32(), reader.F32()),
                        Remaining = reader.F32()
                    };
                    if (string.IsNullOrEmpty(marker.Key) || marker.Key.Length > 96 || !keys.Add(marker.Key)
                        || marker.Kind < MineMarker || marker.Kind > DecoyDeploymentMarker
                        || !Finite(marker.Position.x) || !Finite(marker.Position.y) || !Finite(marker.Position.z)
                        || !Finite(marker.Remaining) || marker.Remaining < 0f) return false;
                    candidate.Markers.Add(marker);
                }
            }
            view = candidate;
            return !reader.HasMore();
        }

        internal static void ApplyRemoteColony(string owner, ColonyView view)
        {
            int previous = _remote != null && _remoteOwner == owner ? (_remote.History.Count > 0 ? _remote.History[0].Id : 0) : -1;
            _remote = view; _remoteOwner = owner;
            GameplayWorldMarkers.Sync(view == null ? null : view.Markers);
            if (view == null || previous < 0) return;
            for (int i = view.History.Count - 1; i >= 0; i--)
                if (view.History[i].Id > previous && view.History[i].Notify) ShowNotice(view.History[i].Title, view.History[i].Body);
        }

        public static float? TradeCapacity(string owner)
        {
            if (string.IsNullOrEmpty(owner)) return null;
            if (NetPatches.WorldAuthority) return NetTrade.CapacityFor(owner);
            return _remote != null && _remoteOwner == owner && owner == NetPatches.CurrentSeat ? (float?)_remote.Capacity : null;
        }

        private static void CaptureActions(ColonyView view, string owner, ModPackConfig cfg)
        {
            DecoySection decoy = DecoyPatches.Settings ?? cfg.Decoy ?? new DecoySection();
            view.MineAvailable = MinefieldPatches.Applied; view.DecoyAvailable = DecoyPatches.Applied;
            view.MinesRemaining = Math.Max(0, MinefieldControl.MaxMines - MinefieldControl.Mines.Count);
            view.MineCost = Math.Max(0f, MinefieldControl.CostAmmo); view.MineArm = Math.Max(0f, MinefieldControl.ArmSeconds);
            view.DecoyCost = Math.Max(0f, decoy.AmmoPerHour); view.DecoyDuration = Math.Max(0f, decoy.DurationHours);
            view.DecoyRadius = Math.Max(0f, decoy.RadiusMeters); view.DecoyCooldown = DecoyControl.CooldownHoursRemaining;
            view.Capacity = NetTrade.CapacityFor(owner);
            view.DecoyActive = DecoyControl.Active && DecoyControl.Owner == owner;
            if (!view.DecoyActive) return;
            int handle;
            if (!NetHost.TryHandleOf(DecoyControl.Squad, out handle)) handle = NetGroups.HandleOf(DecoyControl.Squad);
            view.DecoyHandle = handle;
            view.DecoyUntil = GameBridge.Now + DecoyControl.HoursLeft * GameBridge.HourSeconds;
        }

        public static string SquadSummary(object target)
        { return DescribeSquad(target, false); }

        internal static string SquadPreview(object target)
        { return DescribeSquad(target, true); }

        internal static bool DecoyActiveFor(object target)
        {
            if (!GameBridge.Alive(target)) return false;
            string owner = NetPatches.SessionActive ? NetCoop.OwnerOfGroup(target) : GameplayColonies.LocalOwner;
            if (owner != GameplayColonies.LocalOwner) return false;
            if (NetPatches.WorldAuthority)
                return DecoyControl.Active && ReferenceEquals(DecoyControl.Squad, target)
                    && DecoyControl.Owner == owner;
            ColonyView view = _remote;
            if (view == null || _remoteOwner != owner || !view.DecoyActive) return false;
            int handle;
            if (!NetHost.TryHandleOf(target, out handle)) handle = NetGroups.HandleOf(target);
            return handle != 0 && handle == view.DecoyHandle;
        }

        private static string DescribeSquad(object target, bool compact)
        {
            if (!GameBridge.Alive(target)) return "小队已失效。";
            string owner = NetPatches.SessionActive ? NetCoop.OwnerOfGroup(target) : GameplayColonies.LocalOwner;
            if (owner != GameplayColonies.LocalOwner) return string.IsNullOrEmpty(owner) ? "小队归属尚未同步。" : "仅可操作自己的小队。";
            ColonyView view;
            if (NetPatches.WorldAuthority)
            {
                view = new ColonyView(); CaptureActions(view, owner, _config ?? new ModPackConfig());
            }
            else
            {
                if (_remote == null || _remoteOwner != owner) return "正在等待房主同步小队操作状态。";
                view = _remote;
            }
            int handle;
            if (!NetHost.TryHandleOf(target, out handle)) handle = NetGroups.HandleOf(target);
            bool thisDecoy = NetPatches.WorldAuthority ? DecoyActiveFor(target)
                : view.DecoyActive && handle != 0 && handle == view.DecoyHandle;
            if (compact)
            {
                string decoy = !view.DecoyAvailable ? "未启用" : thisDecoy ? "执行中，再按取消"
                    : view.DecoyActive ? "其他小队执行中" : view.DecoyCooldown > 0f ? "冷却 " + view.DecoyCooldown.ToString("0.0") + " 小时"
                    : view.DecoyCost.ToString("0.##") + " 弹药/小时";
                string mines = !view.MineAvailable ? "未启用" : view.MinesRemaining == 0 ? "已达上限"
                    : view.MineCost.ToString("0.##") + " 弹药，余 " + view.MinesRemaining + " 枚";
                string pending = DeploymentLine(target, view, handle);
                return "诱饵：" + decoy + "\n布雷：" + mines
                    + (pending.Length == 0 ? "" : "\n" + pending);
            }
            string decoyStatus = !view.DecoyAvailable ? "未启用" : thisDecoy ? "本队正在执行，" + Remaining(view.DecoyUntil)
                : view.DecoyActive ? "已有其他小队正在执行" : view.DecoyCooldown > 0f ? "冷却还剩 " + view.DecoyCooldown.ToString("0.0") + " 游戏小时" : "本队尚未执行";
            string deployment = DeploymentLine(target, view, handle);
            return TargetName(target) + "\n诱饵：" + decoyStatus + "。每游戏小时 " + view.DecoyCost.ToString("0.##")
                + " 弹药，最多 " + view.DecoyDuration.ToString("0.#") + " 游戏小时，作用半径 " + view.DecoyRadius.ToString("0.#")
                + " 米；开始时预付至多一小时，最后不足一小时按比例结算。\n布雷：" + (view.MineAvailable ? "可用" : "未启用")
                + "；每枚 " + view.MineCost.ToString("0.##") + " 弹药，布防需 " + view.MineArm.ToString("0.#")
                + " 游戏秒，地图选点放置。全局还可布置 " + view.MinesRemaining + " 枚。"
                + (deployment.Length == 0 ? "" : "\n" + deployment);
        }

        private static string DeploymentLine(object target, ColonyView view, int handle)
        {
            if (NetPatches.WorldAuthority)
            {
                PendingDeployment pending = FindPendingDeployment(target);
                if (pending == null) return "";
                float remaining = 0f;
                object current = GameBridge.Member(pending.Squad, "Position");
                if (current is Vector3)
                    remaining = Vector3.Distance((Vector3)current, pending.Position);
                return "正在前往" + (pending.Action == 1 ? "布雷" : "诱饵") + "点（"
                    + pending.Position.x.ToString("0.0") + ", " + pending.Position.z.ToString("0.0")
                    + "）" + (Finite(remaining) ? "，剩余 " + remaining.ToString("0")
                        + " 米" : "") + "；抵达前不扣弹药";
            }
            if (view == null || handle <= 0) return "";
            for (int i = 0; i < view.Markers.Count; i++)
            {
                WorldMarker marker = view.Markers[i];
                if ((marker.Kind != MineDeploymentMarker && marker.Kind != DecoyDeploymentMarker)
                    || marker.Key != "deployment:" + handle) continue;
                return "正在前往" + (marker.Kind == MineDeploymentMarker ? "布雷" : "诱饵") + "点（"
                    + marker.Position.x.ToString("0.0") + ", " + marker.Position.z.ToString("0.0")
                    + "）" + (marker.Remaining > 0f ? "，剩余 " + marker.Remaining.ToString("0")
                        + " 米" : "") + "；抵达前不扣弹药";
            }
            return "";
        }

        internal static int DeploymentState(object target)
        {
            if (target == null) return DeploymentNone;
            if (NetPatches.WorldAuthority)
            {
                PendingDeployment pending = FindPendingDeployment(target);
                if (pending == null) return DeploymentNone;
                return pending.Action == 1 ? DeploymentMine : DeploymentDecoy;
            }
            ColonyView view = _remote;
            if (view == null) return DeploymentNone;
            int handle = NetGroups.HandleOf(target);
            for (int i = 0; i < view.Markers.Count; i++)
            {
                WorldMarker marker = view.Markers[i];
                if (marker.Kind != MineDeploymentMarker && marker.Kind != DecoyDeploymentMarker) continue;
                if (handle > 0 && marker.Key == "deployment:" + handle)
                    return marker.Kind == MineDeploymentMarker ? DeploymentMine : DeploymentDecoy;
            }
            return DeploymentNone;
        }

        public static string PersonSummary(object person)
        {
            if (_config == null || !_config.Enabled || !GameBridge.Alive(person) || !GameBridge.IsPlayer(person)) return "";
            string owner = GameplayColonies.OwnerOf(person);
            if (owner != GameplayColonies.LocalOwner) return "";
            if (NetPatches.WorldAuthority) return BuildPerson(person);
            string id = GameplayPersistence.CharacterId(person);
            if (string.IsNullOrEmpty(id) || id.Length > 128) return "人物身份尚未同步。";
            float now = Time.unscaledTime; PersonView view;
            People.TryGetValue(id, out view);
            if (view == null || now < view.RequestedAt || now - view.RequestedAt >= 2f)
            {
                if (now < _requestWindow || now - _requestWindow >= 1f) { _requestWindow = now; _requestsInWindow = 0; }
                if (_requestsInWindow < 8 && RequestPerson != null)
                {
                    if (view == null)
                    {
                        if (People.Count >= PersonLimit) EvictPerson();
                        People[id] = view = new PersonView { Owner = owner };
                    }
                    view.RequestedAt = now; _requestsInWindow++;
                    try { view.Submitted = RequestPerson(id); }
                    catch (Exception e) { view.Submitted = false; ModPackLog.VerboseInfo("person query: " + e.Message); }
                }
            }
            if (view != null && view.Owner == owner && view.ReceivedAt >= 0f) return "房主状态\n" + view.Body;
            return view != null && view.Submitted ? "正在查询房主人物状态。" : "人物状态查询尚未提交，请稍后重试。";
        }

        private static void EvictPerson()
        {
            string oldest = null; float at = float.MaxValue;
            foreach (KeyValuePair<string, PersonView> person in People)
                if (person.Value.RequestedAt < at) { at = person.Value.RequestedAt; oldest = person.Key; }
            if (oldest != null) People.Remove(oldest);
        }

        private static string BuildPerson(object person)
        {
            ModPackConfig cfg = _config ?? new ModPackConfig();
            object health = GameBridge.HealthOf(person); float now = GameBridge.Now, hour = Math.Max(0.01f, GameBridge.HourSeconds);
            var body = new StringBuilder();
            InfectionSection infection = cfg.Infection;
            if (infection != null && infection.Enabled)
            {
                InfectionCase state = InfectionControl.Get(health);
                body.Append("感染：");
                if (state == null) body.Append("无咬伤感染记录。");
                else
                {
                    body.Append(state.Symptomatic(now) ? "已发病" : "潜伏期").Append("，严重度 ").Append(Percent(state.Severity))
                        .Append("，工作效率 ").Append(Percent(InfectionControl.EfficiencyFor(health, now, infection))).Append("。");
                    if (!state.Symptomatic(now)) body.Append(" 距发病 ").Append(((state.SymptomaticAt - now) / hour).ToString("0.0")).Append(" 游戏小时。");
                    if (infection.DrugsCure) body.Append("\n治疗：发病后每 ").Append(Math.Max(0.5f, infection.DrugCheckHours).ToString("0.#"))
                        .Append(" 游戏小时尝试消耗所属基地 1 份药品，严重度减少 ").Append(Percent(infection.DrugCureSeverity))
                        .Append("；下次检查还剩 ").Append((Math.Max(0f, state.NextDrugCheck - now) / hour).ToString("0.0")).Append(" 游戏小时。");
                    else body.Append("\n药品治疗未启用。");
                    body.Append(" 严重度低于 60% 时每游戏小时自然恢复概率 ").Append(Percent(infection.NaturalRecoveryChancePerHour)).Append("。");
                }
            }
            VeterancySection veteran = cfg.Veterancy;
            if (veteran != null && veteran.Enabled)
            {
                VeteranState state = VeterancyControl.Get(health);
                int rank = state == null ? 0 : state.Rank, kills = state == null ? 0 : state.Kills;
                float stress = state == null ? 0f : state.Stress;
                body.Append("\n老兵：等级 ").Append(rank).Append("，击杀 ").Append(kills).Append("；压力 ").Append(stress.ToString("0.#"))
                    .Append("/").Append(veteran.MaxStress.ToString("0.#")).Append("。伤害系数 ")
                    .Append(Percent(VeterancyMath.DamageMultiplier(rank, stress, veteran))).Append("，工作效率 ")
                    .Append(Percent(VeterancyMath.EfficiencyMultiplier(stress, veteran))).Append("。");
                if (state != null && state.ShellShockUntil > now) body.Append("\n休克：暂时无法射击，还剩 ")
                    .Append((state.ShellShockUntil - now).ToString("0.#")).Append(" 游戏秒。");
                body.Append("\n恢复：每游戏小时压力减少 ").Append(veteran.StressDecayPerHour.ToString("0.#"))
                    .Append("；受伤会累积压力，达到 ").Append(veteran.ShellShockAt.ToString("0.#")).Append(" 时触发休克。");
            }
            SpecializationSection spec = cfg.Specialization;
            if (spec != null && spec.Enabled)
            {
                SpecState state = SpecControl.Get(health); int role = state == null ? 0 : state.Role;
                body.Append("\n专精：").Append(role == 1 ? "神射手" : role == 2 ? "突击手" : role == 3 ? "坚守者" : "尚未形成").Append("。");
                if (role == 1) body.Append(" 远程距离至少 ").Append(spec.LongRangeMeters).Append(" 米时伤害 +").Append(Percent(spec.LongRangeBonus))
                    .Append("；至多 ").Append(spec.CloseRangeMeters).Append(" 米时伤害 -").Append(Percent(spec.CloseRangePenalty)).Append("。");
                else if (role == 2) body.Append(" 近战伤害 +").Append(Percent(spec.BreacherMeleeBonus)).Append("，承伤 -").Append(Percent(spec.BreacherIncomingReduction)).Append("。");
                else if (role == 3) body.Append(" 承伤 -").Append(Percent(spec.AnchorIncomingReduction)).Append("。");
                else body.Append(" 远程或近战击杀达到 ").Append(spec.KillsToSpecialise).Append(" 次，或受伤达到 ").Append(spec.HitsToAnchor).Append(" 次（实际掉血，护甲完全挡住不计）时形成专精。");
                body.Append(" 同队每多一种专精伤害增加 ").Append(Percent(spec.SquadSynergyBonus)).Append("，最多计 ").Append(spec.SquadSynergyMaxRoles).Append(" 种。");
            }
            return body.ToString().Trim();
        }

        public static void PersonTooltipPostfix(object __instance, object soldier, ref string __result)
        {
            try
            {
                string addon = PersonSummary(soldier);
                if (string.IsNullOrEmpty(addon)) { PersonTooltipRetiredPostfix(__instance); return; }
                __result = (__result ?? "") + "\n\n" + addon;
                if (__instance != null && (_personTooltip == null || !ReferenceEquals(_personTooltip.Target, __instance)
                    || _tooltipPerson == null || !ReferenceEquals(_tooltipPerson.Target, soldier)))
                {
                    ClearPersonTooltip();
                    _personTooltip = new WeakReference(__instance); _tooltipPerson = new WeakReference(soldier);
                }
            }
            catch (Exception e) { ModPackLog.VerboseInfo("person tooltip: " + e.Message); }
        }

        public static void PersonTooltipRetiredPostfix(object __instance)
        {
            if (_personTooltip != null && ReferenceEquals(_personTooltip.Target, __instance)) ClearPersonTooltip();
        }

        private static void ClearPersonTooltip()
        {
            if (_personFit != 1f)
            {
                object rect = GameBridge.Member(GameBridge.Member(_personTooltip?.Target, "gameObject"), "transform");
                if (GameBridge.Alive(rect) && _appliedPersonScale.Equals(GameBridge.Member(rect, "localScale")))
                    NativeSkin.Set(rect, "localScale", _nativePersonScale);
                _personFit = 1f;
            }
            _personTooltip = _tooltipPerson = null;
            _tooltipRefreshedAt = -1f;
        }

        private static void RefreshPersonTooltip(string id)
        {
            if (_refreshingTooltip || _personTooltip == null) return;
            object tooltip = _personTooltip.Target, person = _tooltipPerson == null ? null : _tooltipPerson.Target;
            if (!GameBridge.Alive(tooltip) || !GameplayPersistence.LiveCharacter(person, GameBridge.HealthOf(person))
                || !Equals(GameBridge.Member(tooltip, "Shown"), true)
                || !ReferenceEquals(GameBridge.Member(tooltip, "_soldier"), person)
                || !GameBridge.IsPlayer(person) || GameplayColonies.OwnerOf(person) != GameplayColonies.LocalOwner)
            { ClearPersonTooltip(); return; }
            if (id != null && GameplayPersistence.CharacterId(person) != id) return;
            MethodInfo update = RefCache.Method(tooltip.GetType(), "UpdateDescription", 0, false);
            if (update == null) { ClearPersonTooltip(); return; }
            try
            {
                _refreshingTooltip = true;
                _tooltipRefreshedAt = Time.unscaledTime;
                update.Invoke(tooltip, null);
            }
            catch (Exception e) { ClearPersonTooltip(); ModPackLog.VerboseInfo("person tooltip refresh: " + e.Message); }
            finally { _refreshingTooltip = false; }
        }

        public static void WorkerTooltipPostfix(object __instance, object worker)
        {
            try
            {
                WorkerTooltipRetiredPostfix(__instance);
                var view = new WorkerTooltipView { Tooltip = new WeakReference(__instance), Person = new WeakReference(worker) };
                if (!CurrentWorkerTooltip(view)) return;
                WorkerTooltips.Add(view);
                RenderWorkerTooltip(view);
            }
            catch (Exception e)
            {
                try { WorkerTooltipRetiredPostfix(__instance); }
                catch (Exception cleanup) { ModPackLog.VerboseInfo("worker tooltip cleanup: " + cleanup.Message); }
                ModPackLog.VerboseInfo("worker tooltip: " + e.Message);
            }
        }

        public static void WorkerTooltipRetiredPostfix(object __instance)
        {
            for (int i = WorkerTooltips.Count - 1; i >= 0; i--)
                if (ReferenceEquals(WorkerTooltips[i].Tooltip.Target, __instance))
                    try { RetireWorkerTooltip(i); }
                    catch (Exception e) { ModPackLog.VerboseInfo("worker tooltip retire: " + e.Message); }
        }

        private static bool CurrentWorkerTooltip(WorkerTooltipView view)
        {
            object tooltip = view.Tooltip.Target, person = view.Person.Target;
            if (_config == null || !_config.Enabled || !GameBridge.Alive(tooltip)
                || !GameplayPersistence.LiveCharacter(person, GameBridge.HealthOf(person)) || !GameBridge.IsPlayer(person)
                || GameplayColonies.OwnerOf(person) != GameplayColonies.LocalOwner || !Equals(GameBridge.Member(person, "IsWorker"), true)
                || !Equals(GameBridge.Member(tooltip, "Shown"), true)
                || Equals(GameBridge.Member(GameBridge.Member(tooltip, "gameObject"), "activeInHierarchy"), false)
                || !ReferenceEquals(GameBridge.Member(tooltip, "_workersHealth"), GameBridge.HealthOf(person))) return false;
            MethodInfo inside = RefCache.Method(person.GetType(), "IsInsideEnterable", 0, false);
            return inside != null && !Equals(inside.Invoke(person, null), true);
        }

        private static void RefreshWorkerTooltips(string id)
        {
            for (int i = WorkerTooltips.Count - 1; i >= 0; i--)
            {
                WorkerTooltipView view = WorkerTooltips[i];
                try
                {
                    if (!CurrentWorkerTooltip(view)) { RetireWorkerTooltip(i); continue; }
                    if (id == null || GameplayPersistence.CharacterId(view.Person.Target) == id) RenderWorkerTooltip(view);
                }
                catch (Exception e) { RetireWorkerTooltip(i); ModPackLog.VerboseInfo("worker tooltip refresh: " + e.Message); }
            }
        }

        private static void RenderWorkerTooltip(WorkerTooltipView view)
        {
            string body = PersonSummary(view.Person.Target);
            if (string.IsNullOrEmpty(body)) { WorkerTooltipRetiredPostfix(view.Tooltip.Target); return; }
            object tooltip = view.Tooltip.Target, native = GameBridge.Member(tooltip, "gameObject");
            if (view.Flow == null)
            {
                // WorkerTooltip owns fixed portrait/job geometry, so the extra facts use a
                // separate child rather than growing or overwriting its native text slots.
                view.Flow = NativeGameplayUi.Floating(GameBridge.Member(native, "transform"), GameBridge.Member(tooltip, "workerJob"),
                    "IFZ.ModPack.WorkerState", 520f, 40f);
                if (view.Flow == null) throw new InvalidOperationException("worker detail surface is unavailable");
                object image = NativeSkin.ComponentOf(view.Flow.Root, "UnityEngine.UI.Image");
                // The tooltip root is the bright outer frame. Its text sits on the Background child.
                object background = GameBridge.Member(NativeSkin.ChildImage(native, "Background"), "gameObject");
                if (!NativeSkin.SkinLocalPanel(image, background) && !NativeSkin.SkinPanelImage(image))
                    NativeSkin.Set(image, "color", new Color(.1f, .11f, .12f, .98f));
                NativeSkin.Set(image, "raycastTarget", false);
                object blocker = NativeSkin.ComponentOf(view.Flow.Root, "CameraMovementBlockerUI");
                if (blocker != null) NativeSkin.Set(blocker, "enabled", false);
                view.Label = view.Flow.Label("", 14, 40f);
                NativeSkin.SetEnum(view.Label, "overflowMode", "Overflow");
                object rect = GameBridge.Member(view.Flow.Root, "transform");
                NativeSkin.Set(rect, "anchorMin", new Vector2(0f, 0f)); NativeSkin.Set(rect, "anchorMax", new Vector2(0f, 0f));
                NativeSkin.Set(rect, "pivot", new Vector2(0f, 1f)); NativeSkin.Set(rect, "anchoredPosition", new Vector2(0f, -4f));
                object layout = NativeSkin.ComponentOf(view.Flow.Root, "UnityEngine.UI.VerticalLayoutGroup");
                Type padding = ReflectionUtil.FindType("UnityEngine.RectOffset");
                if (padding != null) NativeSkin.Set(layout, "padding", Activator.CreateInstance(padding, new object[] { 8, 8, 6, 6 }));
            }
            float scale = Math.Abs(NativeTypography.Number(GameBridge.Member(GameBridge.Member(GameBridge.Member(native, "transform"), "lossyScale"), "x")));
            if (scale < .01f) scale = 1f;
            float screen = ScreenDimension("width"), screenHeight = ScreenDimension("height");
            float width = Math.Min(616f, screen > 24f ? screen - 24f : 616f * scale) / scale;
            float maxWidth = Math.Max(width, Math.Min(616f, screen > 24f ? screen - 16f : 616f * scale) / scale);
            float nativeHeight = NativeTypography.Number(GameBridge.Member(GameBridge.Member(GameBridge.Member(native, "transform"), "rect"), "height"));
            float availableHeight = screenHeight > 24f ? Math.Max(32f, (screenHeight - 16f) / scale - nativeHeight - 16f) : 394f;
            if (view.Body != body || Math.Abs(width - view.Width) > .1f
                || Math.Abs(scale - view.Scale) > .001f || Math.Abs(screen - view.ScreenWidth) > .1f
                || Math.Abs(availableHeight - view.AvailableHeight) > .1f)
            {
                float localFont = 12f / scale;
                float fittedWidth = maxWidth;
                bool fits = false;
                for (int physicalFont = 14; physicalFont >= 12 && !fits; physicalFont--)
                {
                    localFont = physicalFont / scale;
                    NativeSkin.Set(view.Label, "fontSize", localFont);
                    if (NativeTypography.Fits(view.Label, body, width - 16f, availableHeight, localFont))
                    { fittedWidth = width; fits = true; break; }
                    if (maxWidth > width && NativeTypography.Fits(view.Label, body, maxWidth - 16f, availableHeight, localFont))
                    { fittedWidth = maxWidth; fits = true; }
                }
                if (!fits)
                {
                    fittedWidth = maxWidth;
                    localFont = 12f / scale;
                    NativeSkin.Set(view.Label, "fontSize", localFont);
                }
                string visibleBody = fits ? body : NativeTypography.Cap(view.Label, body, fittedWidth - 16f, availableHeight, 12);
                float low = 24f, high = availableHeight;
                for (int attempt = 0; attempt < 16 && high - low > 1f; attempt++)
                {
                    float mid = (low + high) * .5f;
                    if (NativeTypography.Fits(view.Label, visibleBody, fittedWidth - 16f, mid, localFont)) high = mid;
                    else low = mid;
                }
                float height = Math.Max(24f, high);
                view.Body = body; view.Width = width; view.Height = height + 12f;
                view.Scale = scale; view.ScreenWidth = screen; view.AvailableHeight = availableHeight;
                NativeSkin.Set(view.Label, "text", visibleBody);
                NativeSkin.Set(GameBridge.Member(view.Flow.Root, "transform"), "sizeDelta", new Vector2(fittedWidth, view.Height));
                object element = NativeSkin.ComponentOf(GameBridge.Member(view.Label, "gameObject"), "UnityEngine.UI.LayoutElement");
                NativeSkin.Set(element, "minHeight", height); NativeSkin.Set(element, "preferredHeight", height);
                NativeGameplayUi.Rebuild(null, view.Flow.Root);
            }
            WorkerTooltipPositionPostfix(tooltip);
        }

        private static float ScreenDimension(string name)
        {
            Type screen = ReflectionUtil.FindType("UnityEngine.Screen");
            if (screen == null) return 0f;
            PropertyInfo property;
            if (!TooltipScreenProperties.TryGetValue(name, out property))
            {
                property = screen.GetProperty(name, BindingFlags.Public | BindingFlags.Static);
                TooltipScreenProperties[name] = property;
            }
            return NativeTypography.Number(property == null ? null : property.GetValue(null, null));
        }

        public static void WorkerTooltipPositionPostfix(object __instance)
        {
            try
            {
                // TooltipUI.Show calls Update after its layout pass but before setting Shown.
                if (_personTooltip != null && ReferenceEquals(_personTooltip.Target, __instance))
                {
                    PositionPersonTooltip(__instance);
                    return;
                }
                WorkerTooltipView view = null;
                foreach (WorkerTooltipView current in WorkerTooltips)
                    if (ReferenceEquals(current.Tooltip.Target, __instance)) { view = current; break; }
                if (view == null || view.Flow == null || !GameBridge.Alive(__instance)) return;
                object rect = GameBridge.Member(GameBridge.Member(__instance, "gameObject"), "transform");
                object detail = GameBridge.Member(view.Flow.Root, "transform");
                MethodInfo nativeCorners = TooltipCornerMethod(rect == null ? null : rect.GetType());
                MethodInfo detailCorners = TooltipCornerMethod(detail == null ? null : detail.GetType());
                if (nativeCorners == null || detailCorners == null) return;
                nativeCorners.Invoke(rect, new object[] { view.NativeCorners }); detailCorners.Invoke(detail, new object[] { view.DetailCorners });
                float width = ScreenDimension("width"), height = ScreenDimension("height");
                if (width <= 24f || height <= 24f) return;
                float left = Math.Min(view.NativeCorners[0].x, view.DetailCorners[0].x), bottom = Math.Min(view.NativeCorners[0].y, view.DetailCorners[0].y);
                float right = Math.Max(view.NativeCorners[2].x, view.DetailCorners[2].x), top = Math.Max(view.NativeCorners[2].y, view.DetailCorners[2].y);
                ClampTooltip(rect, width, height, left, bottom, right, top);
            }
            catch (Exception e) { ModPackLog.VerboseInfo("native tooltip position: " + e.Message); }
        }

        private static void PositionPersonTooltip(object tooltip)
        {
            object rect = GameBridge.Member(GameBridge.Member(tooltip, "gameObject"), "transform");
            MethodInfo corners = TooltipCornerMethod(rect?.GetType());
            if (corners == null || !GameBridge.Alive(rect)) return;
            float width = ScreenDimension("width"), height = ScreenDimension("height");
            if (width <= 24f || height <= 24f) return;
            corners.Invoke(rect, PersonCornerArgs);
            float w = PersonCorners[2].x - PersonCorners[0].x, h = PersonCorners[2].y - PersonCorners[0].y;
            if (w <= 0f || h <= 0f) return;
            if (_personFit != 1f || w > width - 16f || h > height - 16f)
            {
                // Reconstruct the unscaled bounds after content, canvas or resolution changes.
                Vector3 current = (Vector3)GameBridge.Member(rect, "localScale");
                if (_personFit == 1f || !_appliedPersonScale.Equals(current))
                {
                    _nativePersonScale = current;
                    _personFit = 1f;
                }
                float fit = Math.Min(1f, _personFit * Math.Min((width - 16f) / w, (height - 16f) / h));
                if (Math.Abs(fit - _personFit) > .00001f || (fit == 1f && _personFit != 1f))
                {
                    var scale = new Vector3(_nativePersonScale.x * fit, _nativePersonScale.y * fit, _nativePersonScale.z);
                    if (NativeSkin.Set(rect, "localScale", scale))
                    {
                        _personFit = fit;
                        _appliedPersonScale = scale;
                        corners.Invoke(rect, PersonCornerArgs);
                    }
                }
            }
            ClampTooltip(rect, width, height, PersonCorners[0].x, PersonCorners[0].y, PersonCorners[2].x, PersonCorners[2].y);
        }

        private static void ClampTooltip(object rect, float width, float height, float left, float bottom, float right, float top)
        {
            float x = right > width - 8f ? width - 8f - right : left < 8f ? 8f - left : 0f;
            float y = bottom < 8f ? 8f - bottom : top > height - 8f ? height - 8f - top : 0f;
            if (x == 0f && y == 0f) return;
            Vector3 position = (Vector3)GameBridge.Member(rect, "position");
            NativeSkin.Set(rect, "position", new Vector3(position.x + x, position.y + y, position.z));
        }

        private static MethodInfo TooltipCornerMethod(Type type)
        {
            if (type == null) return null;
            MethodInfo method;
            if (!TooltipCornerMethods.TryGetValue(type, out method))
            {
                method = type.GetMethod("GetWorldCorners", new[] { typeof(Vector3[]) });
                TooltipCornerMethods[type] = method;
            }
            return method;
        }

        private static void RetireWorkerTooltip(int index)
        {
            WorkerTooltipView view = WorkerTooltips[index]; WorkerTooltips.RemoveAt(index);
            if (view.Flow != null)
                try { view.Flow.Dispose(); }
                catch (Exception e) { ModPackLog.VerboseInfo("worker tooltip surface release: " + e.Message); }
            object tooltip = view.Tooltip.Target;
            if (GameBridge.Alive(tooltip) && Equals(GameBridge.Member(tooltip, "Shown"), true))
                try { RefCache.Method(tooltip.GetType(), "Update", 0, false)?.Invoke(tooltip, null); }
                catch (Exception e) { ModPackLog.VerboseInfo("worker tooltip native restore: " + e.Message); }
        }

        private static void RetireWorkerTooltips()
        { while (WorkerTooltips.Count > 0) RetireWorkerTooltip(WorkerTooltips.Count - 1); }

        internal static NetMessage EncodePerson(string owner, string id)
        {
            if (!NetPatches.WorldAuthority || string.IsNullOrEmpty(owner) || string.IsNullOrEmpty(id) || id.Length > 128) return null;
            object person = NetUnits.Find(id);
            if (!GameplayPersistence.LiveCharacter(person, GameBridge.HealthOf(person))
                || !GameBridge.IsPlayer(person) || GameplayColonies.OwnerOf(person) != owner) return null;
            return new NetMessage(NetMsg.PersonState, new NetWriter().U8(1).Text(owner).Text(id).Text(Bound(BuildPerson(person), 3072)).Build());
        }

        internal static bool ApplyPerson(byte[] payload)
        {
            if (NetPatches.WorldAuthority || payload == null || payload.Length > 13000) return false;
            try
            {
                var reader = new NetReader(payload);
                if (reader.U8() != 1) return false;
                string owner = reader.Text(), id = reader.Text(), body = reader.Text(); PersonView view;
                if (reader.HasMore() || owner != NetPatches.CurrentSeat || id.Length == 0 || id.Length > 128 || body.Length > 3072
                    || !People.TryGetValue(id, out view) || view.Owner != owner) return false;
                view.Body = body; view.ReceivedAt = Time.unscaledTime;
                RefreshPersonTooltip(id);
                RefreshWorkerTooltips(id);
                return true;
            }
            catch (Exception) { return false; }
        }

        public static string ExecuteSquad(string owner, object target, byte action)
        {
            if (GameplayPersistence.NativeSaveInProgress)
            {
                const string saveRefusal = "房主正在存档，暂时不能改变世界状态。";
                NetMenus.ActionFailed = true;
                ModPackHud.SetStatus(saveRefusal, 8f);
                return saveRefusal;
            }
            LastActionResult = null;
            string refusal = null;
            if (!NetPatches.WorldAuthority || _config == null || !_config.Enabled) refusal = "操作系统当前不可用。";
            else if (!GameBridge.Alive(target) || EmptySquad(target)) refusal = "小队已失效或已无成员。";
            else if (NetPatches.SessionActive && NetCoop.OwnerOfGroup(target) != owner) refusal = "只能操作自己当前拥有的小队。";
            else if (action == 1)
            {
                if (!MinefieldPatches.Applied) refusal = "布雷未启用。";
                else
                {
                    object position = GameBridge.Member(target, "Position");
                    if (!(position is Vector3)) refusal = "无法取得当前小队位置。";
                    else refusal = MinefieldControl.TryPlace((Vector3)position, GameBridge.Now,
                        amount => GameplayColonies.Consume(owner, "res_ammo", amount));
                    if (refusal == null) LastActionResult = TargetName(target) + "已布置 1 枚地雷；消耗 " + MinefieldControl.CostAmmo.ToString("0.##")
                        + " 弹药，" + MinefieldControl.ArmSeconds.ToString("0.#") + " 游戏秒后完成布防。全局还可布置 "
                        + (MinefieldControl.MaxMines - MinefieldControl.Mines.Count) + " 枚。";
                }
            }
            else if (action == 0)
            {
                DecoySection settings = DecoyPatches.Settings;
                if (!DecoyPatches.CanUse(settings)) refusal = "诱饵当前不可用。";
                // Placement has its own command. A late cancellation must never start a new decoy.
                else if (!DecoyControl.Active) refusal = "诱饵已结束，无需取消。";
                else if (!ReferenceEquals(DecoyControl.Squad, target) || DecoyControl.Owner != owner)
                    refusal = "已有其他小队正在执行诱饵任务。";
                else { DecoyControl.Stop("手动取消", GameBridge.Now, settings); LastActionResult = TargetName(target) + "的诱饵任务已撤销。"; }
            }
            else refusal = "未知的小队操作。";
            FinishAction(owner, action == 1 ? "布雷结果" : "诱饵结果", refusal);
            return refusal;
        }

        public static string ExecuteSquadPlacement(string owner, object target, byte action, Vector3 position)
        {
            if (GameplayPersistence.NativeSaveInProgress)
            {
                const string saveRefusal = "房主正在存档，暂时不能改变世界状态。";
                NetMenus.ActionFailed = true;
                ModPackHud.SetStatus(saveRefusal, 8f);
                return saveRefusal;
            }
            LastActionResult = null;
            string refusal = null;
            if (!NetPatches.WorldAuthority || _config == null || !_config.Enabled)
                refusal = "操作系统当前不可用。";
            else if (!GameBridge.Alive(target) || EmptySquad(target))
                refusal = "小队已失效或已无成员。";
            else if (NetPatches.SessionActive && NetCoop.OwnerOfGroup(target) != owner)
                refusal = "只能操作自己当前拥有的小队。";
            else if (!GameplayPlacementMap.Contains(position))
                refusal = "放置位置超出地图范围。";
            else if (action > 1) refusal = "未知的地图放置操作。";
            else if (FindPendingDeployment(target) != null) refusal = "本小队已有正在前往的放置任务，请先取消或等待抵达。";
            else if (PendingDeployments.Count >= MaxPendingDeployments) refusal = "同时进行的放置任务过多，请先等待部分小队抵达。";
            else refusal = ValidateDeployment(owner, target, action);
            if (refusal != null)
            {
                FinishAction(owner, action == 1 ? "布雷结果" : "诱饵结果", refusal);
                return refusal;
            }

            object currentPosition = GameBridge.Member(target, "Position");
            if (!(currentPosition is Vector3))
            {
                refusal = "无法取得小队当前位置，放置未执行。";
                FinishAction(owner, action == 1 ? "布雷结果" : "诱饵结果", refusal);
                return refusal;
            }

            Vector3 from = (Vector3)currentPosition;
            float distance = Vector3.Distance(from, position);
            if (distance <= DeploymentArrivalMeters)
                return CompleteDeployment(owner, target, action, position);

            Func<object, Vector3, string> move = DeploymentMove;
            if (move == null)
                refusal = "小队移动接口尚未就绪，放置未执行。";
            else
            {
                try { refusal = move(target, position); }
                catch (Exception e) { refusal = "小队移动失败：" + (e.InnerException ?? e).Message; }
            }
            if (!string.IsNullOrEmpty(refusal))
            {
                FinishAction(owner, action == 1 ? "布雷结果" : "诱饵结果", refusal);
                return refusal;
            }

            PendingDeployments.Add(new PendingDeployment
            {
                Squad = target,
                Owner = owner,
                Action = action,
                Position = position,
                Timeout = Math.Min(600f, DeploymentTimeoutSeconds + distance / 1.5f)
            });
            LastActionResult = TargetName(target) + "正在前往放置点（"
                + position.x.ToString("0.0") + ", " + position.z.ToString("0.0")
                + "）；抵达后自动" + (action == 1 ? "布雷。" : "布置诱饵。");
            FinishAction(owner, action == 1 ? "布雷结果" : "诱饵结果", null);
            return null;
        }

        internal static string CancelSquadPlacement(string owner, object target)
        {
            if (GameplayPersistence.NativeSaveInProgress)
            {
                const string saveRefusal = "房主正在存档，暂时不能改变世界状态。";
                NetMenus.ActionFailed = true;
                ModPackHud.SetStatus(saveRefusal, 8f);
                return saveRefusal;
            }
            PendingDeployment pending = FindPendingDeployment(target);
            if (pending == null)
            {
                const string missing = "当前没有正在前往的放置任务。";
                LastActionResult = missing;
                FinishAction(owner, "放置结果", missing);
                return missing;
            }
            if (pending.Owner != owner || !ReferenceEquals(pending.Squad, target))
            {
                const string other = "这项放置任务属于另一支小队，不能从这里取消。";
                LastActionResult = other;
                FinishAction(owner, "放置结果", other);
                return other;
            }
            if (!GameBridge.Alive(target) || EmptySquad(target))
            {
                PendingDeployments.Remove(pending);
                const string gone = "小队已失效或已无成员，放置已取消。";
                LastActionResult = gone;
                FinishAction(owner, pending.Action == 1 ? "布雷结果" : "诱饵结果", gone);
                return gone;
            }

            Func<object, string> stop = DeploymentStop;
            string refusal;
            try { refusal = stop == null ? "小队停止接口尚未就绪，暂时不能取消。" : stop(target); }
            catch (Exception e) { refusal = "小队停止失败：" + (e.InnerException ?? e).Message; }
            if (!string.IsNullOrEmpty(refusal))
            {
                LastActionResult = refusal;
                FinishAction(owner, pending.Action == 1 ? "布雷结果" : "诱饵结果", refusal);
                return refusal;
            }

            PendingDeployments.Remove(pending);
            LastActionResult = TargetName(target) + "已取消前往"
                + (pending.Action == 1 ? "布雷" : "诱饵") + "点，未消耗弹药。";
            FinishAction(owner, pending.Action == 1 ? "布雷结果" : "诱饵结果", null);
            return null;
        }

        internal static void ReplacementOrderGiven(object target)
        {
            PendingDeployment pending = FindPendingDeployment(target);
            if (!NetPatches.WorldAuthority || pending == null) return;
            PendingDeployments.Remove(pending);
            string reason = TargetName(target) + "接到了新的小队指令，已自动取消前往"
                + (pending.Action == 1 ? "布雷" : "诱饵") + "点，未消耗弹药。";
            LastActionResult = reason;
            Record(pending.Owner, pending.Action == 1 ? "布雷结果" : "诱饵结果", reason, 0f, true);
        }

        internal static List<SquadDeploymentProgress> CaptureDeployments()
        {
            var saved = new List<SquadDeploymentProgress>();
            for (int i = 0; i < PendingDeployments.Count; i++)
            {
                PendingDeployment pending = PendingDeployments[i];
                if (!GameBridge.Alive(pending.Squad) || EmptySquad(pending.Squad)
                    || pending.Elapsed >= pending.Timeout) continue;
                var entry = new SquadDeploymentProgress
                {
                    Owner = pending.Owner,
                    SquadId = GameBridge.Member(pending.Squad, "Id") as string,
                    Action = pending.Action,
                    X = pending.Position.x,
                    Y = pending.Position.y,
                    Z = pending.Position.z,
                    Elapsed = pending.Elapsed,
                    Timeout = pending.Timeout
                };
                var memberIds = new List<string>();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                IEnumerable members = GameBridge.Member(pending.Squad, "Characters") as IEnumerable;
                if (members != null)
                {
                    foreach (object person in members)
                    {
                        string id = GameplayPersistence.CharacterId(person);
                        if (id != null && seen.Add(id)) memberIds.Add(id);
                    }
                }
                entry.MemberIds = memberIds.ToArray();
                if (string.IsNullOrEmpty(entry.SquadId) && entry.MemberIds.Length == 0) continue;
                saved.Add(entry);
            }
            return saved;
        }

        internal static void RestoreDeployments(List<SquadDeploymentProgress> saved,
            Dictionary<string, object> people, ModPackConfig config)
        {
            PendingDeployments.Clear();
            if (saved == null) return;
            foreach (SquadDeploymentProgress entry in saved)
            {
                if (entry == null || entry.Elapsed >= entry.Timeout) continue;
                if (entry.Action == 1)
                {
                    if (config == null || config.Minefield == null || !config.Minefield.Enabled
                        || MinefieldControl.Mines.Count >= MinefieldControl.MaxMines) continue;
                }
                else if (config == null || config.Decoy == null || !config.Decoy.Enabled
                    || DecoyControl.Active)
                    continue;

                object squad = GameplayPersistence.ResolveSavedSquad(
                    entry.SquadId, entry.MemberIds, people);
                if (!GameBridge.Alive(squad) || EmptySquad(squad)) continue;
                bool duplicate = false;
                for (int i = 0; i < PendingDeployments.Count; i++)
                    if (ReferenceEquals(PendingDeployments[i].Squad, squad)) { duplicate = true; break; }
                if (duplicate) continue;
                string actualOwner = NetCoop.OwnerOfGroup(squad);
                if (!string.IsNullOrEmpty(actualOwner) && actualOwner != entry.Owner) continue;

                PendingDeployments.Add(new PendingDeployment
                {
                    Squad = squad,
                    Owner = entry.Owner,
                    Action = entry.Action,
                    Position = new Vector3(entry.X, entry.Y, entry.Z),
                    Elapsed = entry.Elapsed,
                    Timeout = entry.Timeout
                });
            }
        }

        private static string ValidateDeployment(string owner, object target, byte action)
        {
            float ammo = GameplayColonies.Resource(owner, "res_ammo");
            if (ammo < 0f) return "无法读取基地弹药库存，放置未执行。";
            if (action == 1)
            {
                if (!MinefieldPatches.Applied) return "布雷未启用。";
                if (MinefieldControl.Mines.Count >= MinefieldControl.MaxMines) return "地雷已经布满了。";
                if (ammo < MinefieldControl.CostAmmo) return "弹药不够布雷。";
                return null;
            }

            DecoySection settings = DecoyPatches.Settings;
            if (!DecoyPatches.CanUse(settings)) return "诱饵当前不可用。";
            if (DecoyControl.Active) return "已有一个诱饵在运作，请先取消当前诱饵。";
            if (DecoyControl.CooldownHoursRemaining > 0f) return "诱饵仍在冷却，暂时不能开始。";
            float prepaid = Math.Min(1f, settings.DurationHours) * Math.Max(0f, settings.AmmoPerHour);
            if (settings.DurationHours <= 0f || !Finite(prepaid) || ammo < prepaid) return "弹药不足，无法启用诱饵。";
            return null;
        }

        private static string CompleteDeployment(string owner, object target, byte action, Vector3 position)
        {
            string refusal;
            if (!GameBridge.Alive(target) || EmptySquad(target))
                refusal = "小队已失效或已无成员，放置已取消。";
            else if (NetPatches.SessionActive && NetCoop.OwnerOfGroup(target) != owner)
                refusal = "小队控制权已变化，放置已取消。";
            else
            {
                refusal = ValidateDeployment(owner, target, action);
                if (refusal == null && action == 1)
                {
                    refusal = MinefieldControl.TryPlace(position, GameBridge.Now,
                        amount => GameplayColonies.Consume(owner, "res_ammo", amount));
                    if (refusal == null)
                        LastActionResult = TargetName(target) + "已在放置点布置地雷；消耗 "
                            + MinefieldControl.CostAmmo.ToString("0.##") + " 弹药，"
                            + MinefieldControl.ArmSeconds.ToString("0.#") + " 游戏秒后完成布防。";
                }
                else if (refusal == null)
                {
                    DecoySection settings = DecoyPatches.Settings;
                    refusal = DecoyPatches.TryStartAt(target, owner, position, settings, GameBridge.Now,
                        GameplayColonies.Resource(owner, "res_ammo"),
                        amount => GameplayColonies.Consume(owner, "res_ammo", amount));
                    if (refusal == null)
                        LastActionResult = "小队已抵达放置点，诱饵已启用，最多持续 "
                            + DecoyControl.HoursLeft.ToString("0.#") + " 游戏小时。";
                }
            }
            if (refusal != null)
            {
                FinishAction(owner, action == 1 ? "布雷结果" : "诱饵结果", refusal);
                return refusal;
            }
            Record(owner, action == 1 ? "布雷完成" : "诱饵完成", LastActionResult, 0f, true);
            return null;
        }

        private static void TickDeployment(float deltaTime)
        {
            if (!NetPatches.WorldAuthority)
            {
                PendingDeployments.Clear();
                return;
            }
            if (GameplayPersistence.NativeSaveInProgress) return;
            for (int i = PendingDeployments.Count - 1; i >= 0; i--)
            {
                PendingDeployment pending = PendingDeployments[i];
                pending.Elapsed += GameBridge.Paused ? 0f : Math.Max(0f, deltaTime);
                if (!GameBridge.Alive(pending.Squad) || EmptySquad(pending.Squad))
                {
                    PendingDeployments.RemoveAt(i);
                    FailDeployment(pending, "小队已失效或已无成员，放置已取消。");
                    continue;
                }
                object current = GameBridge.Member(pending.Squad, "Position");
                if (current is Vector3 && Vector3.Distance((Vector3)current, pending.Position) <= DeploymentArrivalMeters)
                {
                    PendingDeployments.RemoveAt(i);
                    CompleteDeployment(pending.Owner, pending.Squad, pending.Action, pending.Position);
                    continue;
                }
                if (pending.Elapsed >= pending.Timeout)
                {
                    PendingDeployments.RemoveAt(i);
                    string reason = "小队未能抵达放置点，放置已取消，未消耗弹药。";
                    Func<object, string> stop = DeploymentStop;
                    try
                    {
                        string stopError = stop == null ? "小队停止接口尚未就绪。"
                            : stop(pending.Squad);
                        if (!string.IsNullOrEmpty(stopError))
                            reason += " " + stopError + " 小队仍在沿原路线移动。";
                    }
                    catch (Exception e)
                    {
                        reason += " 停止小队失败：" + (e.InnerException ?? e).Message
                            + "。小队仍在沿原路线移动。";
                    }
                    FailDeployment(pending, reason);
                }
            }
        }

        private static PendingDeployment FindPendingDeployment(object target)
        {
            for (int i = 0; i < PendingDeployments.Count; i++)
                if (ReferenceEquals(PendingDeployments[i].Squad, target)) return PendingDeployments[i];
            return null;
        }

        private static void FailDeployment(PendingDeployment pending, string reason)
        {
            LastActionResult = reason;
            string title = pending.Action == 1 ? "布雷结果" : "诱饵结果";
            Record(pending.Owner, title, reason, 0f, true);
            if (pending.Owner == GameplayColonies.LocalOwner)
                ModPackHud.SetStatus(title + "：" + reason, 8f);
        }

        public static string ExecuteRepair(string owner)
        {
            if (GameplayPersistence.NativeSaveInProgress)
            {
                const string saveRefusal = "房主正在存档，暂时不能改变世界状态。";
                ModPackHud.SetStatus(saveRefusal, 8f);
                return saveRefusal;
            }
            LastActionResult = null;
            string refusal = BaseDamagePatches.RepairFor(owner);
            if (refusal == null)
            {
                if (BaseDamagePatches.LastRepairBatch > 0)
                {
                    LastActionResult = "已向 " + BaseDamagePatches.LastRepairBatch
                        + " 处建筑发起原生维修。材料与劳工由原生施工系统处理。";
                    if (BaseDamagePatches.LastRepairWaiting > 0)
                        LastActionResult += "另有 " + BaseDamagePatches.LastRepairWaiting + " 处正在维修。";
                    if (BaseDamagePatches.LastRepairRemaining > 0)
                        LastActionResult += "仍有 " + BaseDamagePatches.LastRepairRemaining
                            + " 处暂未启动，可稍后再次维修。";
                }
                else if (BaseDamagePatches.LastRepairWaiting > 0)
                    LastActionResult = "已有 " + BaseDamagePatches.LastRepairWaiting
                        + " 处建筑正在维修。材料与劳工由原生施工系统处理。";
                else LastActionResult = "已检查本基地，没有可发起维修的受损建筑。";
            }
            FinishAction(owner, "维修结果", refusal);
            return refusal;
        }

        private static void FinishAction(string owner, string title, string refusal)
        {
            if (refusal != null) LastActionResult = refusal;
            RecordActionOutcome(owner, title, LastActionResult);
            if (owner == GameplayColonies.LocalOwner)
                ModPackHud.SetStatus(title + "：" + LastActionResult, 8f);
        }

        internal static string TargetName(object target)
        {
            string name = GameBridge.Member(target, "GroupName") as string;
            if (string.IsNullOrWhiteSpace(name)) name = GameBridge.Member(target, "Name") as string;
            name = UiText.StripTags(name ?? "").Trim();
            if (name.Length > 0) return Bound(name, 80);
            int handle;
            if (!NetHost.TryHandleOf(target, out handle)) handle = NetGroups.HandleOf(target);
            return handle > 0 ? "小队 " + handle.ToString(System.Globalization.CultureInfo.InvariantCulture) : "所选小队";
        }
        private static bool EmptySquad(object target)
        {
            try
            {
                MethodInfo method = RefCache.Method(target.GetType(), "IsEmpty", 0, false);
                return method != null && Equals(method.Invoke(target, null), true);
            }
            catch (Exception) { return true; }
        }
        private static string Percent(float value) { return (value * 100f).ToString("0.#") + "%"; }
        private static string Bound(string text, int limit) { return text == null ? "" : text.Length <= limit ? text : text.Substring(0, limit); }
        private static bool Finite(float value) { return !float.IsNaN(value) && !float.IsInfinity(value); }
    }
}
