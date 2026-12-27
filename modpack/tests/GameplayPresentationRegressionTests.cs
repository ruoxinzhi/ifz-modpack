using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using IFZ.ModPack;
using UnityEngine;
using static UiArtAuditRegressionTests;

internal static class GameplayPresentationRegressionTests
{
    private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

    private static object Call(Type type, string name, params object[] args)
    {
        if (type == null) return null;
        foreach (MethodInfo method in type.GetMethods(All))
            if (method.Name == name && method.GetParameters().Length == args.Length)
                return method.Invoke(null, args);
        return null;
    }

    public static void Run(Action<string, bool, string> check)
    {
        StartupHookContracts(check);
        SolarVisibility(check);
        FactionFacts(check);
        PersonDetails(check);
        ColonyHistory(check);
        ColonyWeatherDisabled(check);
        GuestSnapshots(check);
        GuestPendingPersonQuery(check);
        GuestTooltipLifecycle(check);
        PersonTooltipBounds(check);
        WorkerTooltipLifecycle(check);
        SquadFacts(check);
        ActionOutcomes(check);
        SquadDeployment(check);
        DecoyMapHudRegressionTests.Run(check);
        RepairOutcomes(check);
        EventDelivery(check);
        OutcomeNotifications(check);
        SessionLifecycle(check);
        HostPersonOwnership(check);
    }

    private static void StartupHookContracts(Action<string, bool, string> check)
    {
        Func<MethodBase, Exception> oldFailure = HarmonyLib.Harmony.PatchFailure;
        using (new NativeUiRectificationRegressionTests.Scope(typeof(ReflectionUtil)))
        {
            var types = (Dictionary<string, Type>)typeof(ReflectionUtil).GetField("Resolved", All).GetValue(null);
            types["UI.Tooltips.SquadMemberTooltip"] = null;
            types["UI.Tooltips.WorkerTooltip"] = typeof(WorkerTooltip);
            types["Gameplay.Units.Characters.Character"] = typeof(Gameplay.Units.Characters.Character);
            typeof(ReflectionUtil).GetField("_assemblyCount", All).SetValue(null, AppDomain.CurrentDomain.GetAssemblies().Length);
            var patched = new List<MethodBase>();
            try
            {
                // Harmony rejects a method reflected through a derived type, even when
                // the inherited implementation has a body on its declaring base type.
                HarmonyLib.Harmony.PatchFailure = method =>
                {
                    if (method.ReflectedType != method.DeclaringType)
                        return new ArgumentException("Patch the declared method instead");
                    patched.Add(method);
                    return null;
                };
                Exception escaped = null;
                int hooks = 0;
                try { hooks = GameplayPresentation.Apply(new ModPackConfig()); }
                catch (Exception e) { escaped = e; }
                check("UI startup: inherited worker cursor hook binds the declaring implementation",
                    escaped == null && hooks == 3
                        && patched.Any(method => method.Name == "Update" && method.ReflectedType == typeof(WorkerTooltipBase))
                        && patched.Any(method => method.Name == "Hide" && method.DeclaringType == typeof(WorkerTooltip)),
                    "hooks=" + hooks + " exception=" + (escaped == null ? "none" : escaped.Message));

                int logStart = UnityEngine.Debug.Messages.Count;
                patched.Clear();
                HarmonyLib.Harmony.PatchFailure = method =>
                {
                    if (method.Name == "Show") return new InvalidOperationException("native tooltip hook unavailable");
                    patched.Add(method);
                    return null;
                };
                escaped = null; hooks = 0;
                try { hooks = GameplayPresentation.Apply(new ModPackConfig()); }
                catch (Exception e) { escaped = e; }
                check("UI startup: one rejected tooltip hook preserves the other installed hooks",
                    escaped == null && hooks == 2 && HarmonyLib.Harmony.CountFor("ifz.modpack.gameplaypresentation") == 2
                        && patched.Any(method => method.Name == "Hide") && patched.Any(method => method.Name == "Update"),
                    "hooks=" + hooks + " exception=" + (escaped == null ? "none" : escaped.Message));
                check("UI startup: rejected tooltip hook reports its native target and cause",
                    UnityEngine.Debug.Messages.Skip(logStart).Any(line => line.Contains("WorkerTooltip.Show")
                        && line.Contains("native tooltip hook unavailable")),
                    "an optional presentation failure must remain diagnosable");
            }
            finally
            {
                HarmonyLib.Harmony.PatchFailure = oldFailure;
                GameplayPresentation.RemoveAll();
            }
        }
    }

    private static void SolarVisibility(Action<string, bool, string> check)
    {
        ModPackHud.RemoveAll();
        try
        {
            ModPackHud.Apply(new HudSection { ShowSolarTerm = false });
            ModPackHud.SetSolarTerm("立冬 | 农作物生长 80%");
            check("UI gameplay solar: hidden preference survives a later calendar refresh",
                Array.IndexOf(ModPackHud.ClockRows(), "立冬 | 农作物生长 80%") < 0
                    && !ModPackHud.Combine().Contains("立冬"), "final presentation must filter the latest simulation sample");
            ModPackHud.Apply(new HudSection { ShowSolarTerm = true });
            check("UI gameplay solar: re-enabling restores the retained current term",
                Array.IndexOf(ModPackHud.ClockRows(), "立冬 | 农作物生长 80%") >= 0,
                "a display toggle must not clear the simulation sample");
            ModPackHud.SetStatus("日常摘要");
            ModPackHud.SetDamageLine("破损 2 处");
            ModPackHud.SetMoraleLine("士气平稳");
            ModPackHud.SetDecoyLine("诱饵运作中");
            ModPackHud.SetNetLine("联机正常\n聊天通知");
            string addon = NativePanelInject.BuildAddon();
            check("UI gameplay clock: retains one summary and one priority alert without every subsystem row",
                addon.Split('\n').Length <= 3 && addon.Contains("破损 2 处"), addon);
        }
        finally { ModPackHud.RemoveAll(); ModPackHud.Apply(new HudSection()); }
    }

    private static void FactionFacts(Action<string, bool, string> check)
    {
        string body = Call(typeof(FactionControl), "DemandBody", Faction.Soldiers, 0.22f,
            new FactionSection(), 10, 0) as string ?? "";
        check("UI gameplay faction: demand names actual loyalty, cost and refusal rule",
            body.Contains("22%") && body.Contains("25") && body.Contains("弹药")
                && body.Contains("30%") && body.Contains("27.3%") && body.Contains("12%")
                && !body.Contains("见底") && !body.Contains("搬走") && !body.Contains("不出墙"), body);
        string compliant = FactionControl.DemandBody(Faction.Soldiers, 0.22f, new FactionSection(), 10, 12);
        string recovered = FactionControl.DemandBody(Faction.Soldiers, 0.30f, new FactionSection(), 10, 10);
        check("UI gameplay faction: protected or recovered soldiers are not warned about an active refusal risk",
            compliant.Contains("不会拒绝开火") && !compliant.Contains("27.3%") && compliant.Contains("2 天")
                && recovered.Contains("不会拒绝开火") && !recovered.Contains("24.5%"), compliant + " / " + recovered);
        using (new NativeUiRectificationRegressionTests.Scope(typeof(FactionPatches), typeof(FactionControl), typeof(RationingPatches), typeof(RationingState)))
        {
            typeof(FactionPatches).GetField("_applied", All).SetValue(null, false);
            string disabled = GameplayPresentation.ColonySection("ui-test-base", 2);
            check("UI gameplay faction: disabled resident requests do not imply active penalties",
                disabled.Contains("未启用") && !disabled.Contains("效率") && !disabled.Contains("拒射"), disabled);
            var settings = new FactionSection { StrikeThreshold = .43f, StrikeEfficiency = .65f, HighLoyaltyThreshold = .85f };
            typeof(FactionPatches).GetField("_applied", All).SetValue(null, true);
            typeof(FactionPatches).GetField("_s", All).SetValue(null, settings);
            FactionControl.OnDayFor("ui-test-base", 1, settings);
            string residents = GameplayPresentation.ColonySection("ui-test-base", 2);
            check("UI gameplay faction: household status explains whose requests matter and shows configured effects",
                residents.Contains("本基地") && residents.Contains("工人") && residents.Contains("士兵") && residents.Contains("老住户")
                    && residents.Contains("43%") && residents.Contains("65%") && residents.Contains("85%")
                    && residents.Contains("拒绝开火") && !residents.Contains("派系"), residents);
            typeof(RationingPatches).GetField("_applied", All).SetValue(null, true);
            RationingState.ApplyRemote("ui-test-base", 2, 1.5f, 12, 3);
            string food = GameplayPresentation.ColonySection("ui-test-base", 0);
            check("UI gameplay food: an emergency ration reports the real consumption and work tradeoff",
                food.Contains("1.5 天") && food.Contains("紧急配给") && food.Contains("40%") && food.Contains("75%")
                    && food.Contains("不足 3 天") && food.Contains("不足 6 天"), food);
        }
    }

    private static void PersonDetails(Action<string, bool, string> check)
    {
        Type presentation = typeof(NetGameplay).Assembly.GetType("IFZ.ModPack.GameplayPresentation");
        var person = new Gameplay.Units.Characters.Character("Player") { Id = "presentation-person" };
        InfectionControl.Reset(); VeterancyControl.Reset(); SpecControl.Reset();
        try
        {
            Call(presentation, "Apply", new ModPackConfig());
            InfectionControl.Infect(person.Health, person, 0.35f, GameBridge.Now, 0f,
                GameBridge.HourSeconds, new InfectionSection());
            VeteranState veteran = VeterancyControl.Ensure(person.Health, person);
            veteran.Kills = 9; veteran.Rank = 2; veteran.Stress = 40f;
            veteran.ShellShockUntil = GameBridge.Now + 10f;
            SpecControl.Ensure(person.Health, person).Role = (int)SpecRole.Anchor;
            string body = Call(presentation, "PersonSummary", person) as string ?? "";
            check("UI gameplay person: exposes infection, treatment, rank, stress and specialization",
                body.Contains("35%") && body.Contains("药品") && body.Contains("等级 2")
                    && body.Contains("压力 40") && body.Contains("休克") && body.Contains("坚守"), body);
            int before = VeterancyControl.Tracked;
            var untouched = new Gameplay.Units.Characters.Character("Player") { Id = "untracked-person" };
            Call(presentation, "PersonSummary", untouched);
            check("UI gameplay person: inspection does not add people to gameplay ledgers",
                VeterancyControl.Tracked == before && SpecControl.Tracked == 1 && InfectionControl.Count == 1,
                "read-only UI must not call Ensure or alter combat progression");
            string rejected = Call(presentation, "PersonSummary", new Gameplay.Units.Characters.Character("Enemy")) as string ?? "";
            check("UI gameplay person: native foreign tooltip reveals no private ledgers",
                rejected.Length == 0, rejected);
        }
        finally
        {
            Call(presentation, "RemoveAll"); InfectionControl.Reset(); VeterancyControl.Reset(); SpecControl.Reset();
        }
    }

    private static void ColonyHistory(Action<string, bool, string> check)
    {
        Type presentation = typeof(NetGameplay).Assembly.GetType("IFZ.ModPack.GameplayPresentation");
        Call(presentation, "Apply", new ModPackConfig());
        try
        {
            for (int i = 0; i < 45; i++) Call(presentation, "RecordEvent", "p0", "事件 " + i, "结果 " + i, 0f);
            string history = Call(presentation, "ColonySection", "p0", 4) as string ?? "";
            check("UI gameplay colony: recent history retains forty outcomes in newest-first order",
                history.Contains("事件 44") && history.Contains("事件 5") && !history.Contains("事件 4\n")
                    && history.IndexOf("事件 44", StringComparison.Ordinal) < history.IndexOf("事件 5", StringComparison.Ordinal), history);
            string food = Call(presentation, "ColonySection", "p0", 0) as string ?? "";
            check("UI gameplay colony: unavailable settlement remains explicit rather than pretending full food",
                food.Contains("尚未") || food.Contains("口粮"), food);
            NetMessage encoded = NetGameplay.Encode("p0");
            check("UI gameplay colony: authority view and history are carried in the owner packet",
                encoded.Payload.Length > 600, "versioned extension must include the actual recorded outcomes");
        }
        finally { Call(presentation, "RemoveAll"); }
    }

    private static void GuestSnapshots(Action<string, bool, string> check)
    {
        Type presentation = typeof(NetGameplay).Assembly.GetType("IFZ.ModPack.GameplayPresentation");
        FieldInfo guest = typeof(NetPatches).GetField("_guestReadySent", All);
        FieldInfo hosting = typeof(NetPatches).GetField("_hosting", All);
        FieldInfo seat = typeof(NetPatches).GetField("_mySeat", All);
        object oldGuest = guest.GetValue(null), oldHosting = hosting.GetValue(null), oldSeat = seat.GetValue(null);
        float oldTime = UnityEngine.Time.unscaledTime;
        FieldInfo requests = presentation == null ? null : presentation.GetField("RequestPerson", All);
        object oldRequests = requests == null ? null : requests.GetValue(null);
        try
        {
            hosting.SetValue(null, false); guest.SetValue(null, false); seat.SetValue(null, "p0");
            Call(presentation, "Apply", new ModPackConfig());
            RationingState.ApplyRemote("p0", 2, 1.5f, 12, 3);
            NetMessage good = NetGameplay.Encode("p0");
            guest.SetValue(null, true);
            bool applied = NetGameplay.Apply(good.Payload);
            byte[] broken = new byte[good.Payload.Length - 1]; Array.Copy(good.Payload, broken, broken.Length);
            broken[7] = 0;
            bool rejected = !NetGameplay.Apply(broken);
            check("UI gameplay colony: malformed extension cannot partially replace an accepted private snapshot",
                presentation != null && applied && rejected && RationingState.Level == 2 && RationingState.LastCitizens == 12,
                "truncated tail contains a different legacy ration level and must commit neither half");
            check("UI gameplay colony: guest view rejects another seat's private colony",
                ((string)Call(presentation, "ColonySection", "p1", 0) ?? "").Contains("自己的"),
                "view routing cannot expose another owner's economy");
            int sent = 0;
            if (requests != null) requests.SetValue(null, new Func<string, bool>(id => { sent++; return true; }));
            UnityEngine.Time.unscaledTime = 20f;
            var person = new Gameplay.Units.Characters.Character("Player") { Id = "guest-person" };
            string waiting = Call(presentation, "PersonSummary", person) as string ?? "";
            for (int i = 0; i < 5; i++) Call(presentation, "PersonSummary", person);
            byte[] answer = new NetWriter().U8(1).Text("p0").Text("guest-person").Text("感染严重度 64%；老兵等级 3").Build();
            bool accepted = (bool?)(Call(presentation, "ApplyPerson", answer)) ?? false;
            string details = Call(presentation, "PersonSummary", person) as string ?? "";
            check("UI gameplay person: guest waits for and displays authority rather than reading empty local combat ledgers",
                waiting.Contains("查询") && accepted && details.Contains("64%") && details.Contains("等级 3") && sent == 1,
                "repeated native tooltip refreshes share one bounded request");
            byte[] foreign = new NetWriter().U8(1).Text("p1").Text("guest-person").Text("foreign secret").Build();
            byte[] unsolicited = new NetWriter().U8(1).Text("p0").Text("not-requested").Text("secret").Build();
            bool foreignAccepted = (bool?)(Call(presentation, "ApplyPerson", foreign)) ?? false;
            bool unsolicitedAccepted = (bool?)(Call(presentation, "ApplyPerson", unsolicited)) ?? false;
            check("UI gameplay person: wrong-seat and unsolicited responses leave the accepted own-person detail intact",
                presentation != null && !foreignAccepted && !unsolicitedAccepted
                    && ((string)Call(presentation, "PersonSummary", person) ?? "").Contains("64%"), "private cache validates recipient and request identity");
            for (int i = 0; i < 100; i++) Call(presentation, "PersonSummary",
                new Gameplay.Units.Characters.Character("Player") { Id = "bounded-person-" + i });
            check("UI gameplay person: a burst of tooltip identities is capped at eight outbound requests per second",
                sent == 8, "sent=" + sent);
        }
        finally
        {
            Call(presentation, "RemoveAll");
            if (requests != null) requests.SetValue(null, oldRequests);
            guest.SetValue(null, oldGuest); hosting.SetValue(null, oldHosting); seat.SetValue(null, oldSeat);
            UnityEngine.Time.unscaledTime = oldTime; RationingState.Reset(); NetGameplay.Disconnect();
        }
    }

    private static void ColonyWeatherDisabled(Action<string, bool, string> check)
    {
        Type presentation = typeof(NetGameplay).Assembly.GetType("IFZ.ModPack.GameplayPresentation");
        var fields = new Dictionary<FieldInfo, object>();
        foreach (Type type in new[] { typeof(EnvironmentModel), typeof(LogisticsPatches) })
            foreach (FieldInfo field in type.GetFields(All))
                if (!field.IsInitOnly && !field.IsLiteral) fields[field] = field.GetValue(null);
        try
        {
            var config = new ModPackConfig { Weather = new WeatherSection { Enabled = false } };
            Call(presentation, "Apply", config);
            typeof(LogisticsPatches).GetField("_applied", All).SetValue(null, true);
            typeof(LogisticsPatches).GetField("_s", All).SetValue(null, config.Logistics);
            typeof(LogisticsPatches).GetField("_weatherEnabled", All).SetValue(null, false);
            var weather = new Controllers.Weather.WeatherController();
            weather.CurrentWeather.temperature = 30f;
            EnvironmentModel.Configure(null); EnvironmentModel.Capture(weather); EnvironmentModel.Refresh(true);
            int checks = LogisticsState.Checks;
            float spoiled = LogisticsState.Spoiled;
            LogisticsPatches.Check();
            string disabled = Call(presentation, "ColonySection", "p0", 1) as string ?? "";
            check("UI gameplay colony: independent warm calendar samples do not imply spoilage while weather gameplay is disabled",
                EnvironmentModel.Valid && LogisticsState.Checks == checks && LogisticsState.Spoiled == spoiled
                    && disabled.Contains("每日腐坏比例 0%"), disabled);
            config.Weather.Enabled = true;
            typeof(LogisticsPatches).GetField("_weatherEnabled", All).SetValue(null, true);
            string enabled = Call(presentation, "ColonySection", "p0", 1) as string ?? "";
            check("UI gameplay colony: active weather retains the actual six-percent daily spoilage cap at thirty degrees",
                enabled.Contains("每日腐坏比例 6%"), enabled);
        }
        finally
        {
            Call(presentation, "RemoveAll");
            foreach (KeyValuePair<FieldInfo, object> field in fields) field.Key.SetValue(null, field.Value);
        }
    }

    private static void GuestPendingPersonQuery(Action<string, bool, string> check)
    {
        var saved = new Dictionary<FieldInfo, object>();
        foreach (Type type in new[] { typeof(NetPatches), typeof(GameplayPresentation), typeof(NetMenus), typeof(NativeMessageEntry) })
            foreach (FieldInfo field in type.GetFields(All))
                if (!field.IsLiteral && !field.IsInitOnly) saved[field] = field.GetValue(null);
        var pending = (IDictionary)typeof(NetPatches).GetField("_pendingOrders", All).GetValue(null);
        var people = (IDictionary)typeof(GameplayPresentation).GetField("People", All).GetValue(null);
        var messages = (IList)typeof(NetMenus).GetField("Messages", All).GetValue(null);
        var oldPending = new List<DictionaryEntry>();
        var oldPeople = new List<DictionaryEntry>();
        foreach (DictionaryEntry entry in pending) oldPending.Add(entry);
        foreach (DictionaryEntry entry in people) oldPeople.Add(entry);
        var oldMessages = messages.Cast<object>().ToArray();
        float oldTime = UnityEngine.Time.unscaledTime;
        var link = new ConnectionJourneyRegressionTests.Link();
        var guest = new NetSession(NetRole.Client, "person-delay") { Diagnostic = true };
        Action<string, object> set = (name, value) => typeof(NetPatches).GetField(name, All).SetValue(null, value);
        try
        {
            pending.Clear(); people.Clear(); messages.Clear();
            guest.JoinOn(link, 42);
            typeof(NetSession).GetField("_phase", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(guest, NetPhase.Active);
            typeof(NetSession).GetProperty("WorldSynchronized").SetValue(guest, true);
            set("_session", guest); set("_hosting", false); set("_guestRecovery", false);
            set("_guestReadySent", true); set("_mySeat", "p0"); set("_notice", ""); set("_noticeUntil", 0f);
            typeof(GameplayPresentation).GetField("_config", All).SetValue(null, new ModPackConfig { Enabled = true });
            typeof(GameplayPresentation).GetField("_requestWindow", All).SetValue(null, 0f);
            typeof(GameplayPresentation).GetField("_requestsInWindow", All).SetValue(null, 0);
            typeof(NetMenus).GetField("_noticeLabel", All).SetValue(null, null);
            typeof(NetMenus).GetField("_messagesButtonLabel", All).SetValue(null, null);
            GameplayPresentation.RequestPerson = NetPatches.RequestPersonDetails;
            NetMenus.ActionFailed = false;
            UnityEngine.Time.unscaledTime = 100f;
            var person = new Gameplay.Units.Characters.Character("Player") { Id = "pending-person-delay" };
            string first = GameplayPresentation.PersonSummary(person);
            UnityEngine.Time.unscaledTime = 102f;
            string delayed = GameplayPresentation.PersonSummary(person);
            int queries = link.Sent.Count(message => message.Type == NetMsg.Command && NetCmd.KindOf(message.Payload) == NetCmd.InspectPerson);
            check("UI gameplay person: a delayed real query remains submitted across tooltip refreshes",
                first.Contains("正在查询") && delayed.Contains("正在查询") && queries == 1,
                "queries=" + queries + " first=" + first + " delayed=" + delayed);
            check("UI gameplay person: sharing an in-flight query produces no refusal or notification",
                !NetMenus.ActionFailed && NetPatches.NoticeLine().Length == 0 && messages.Count == 0,
                "notice=" + NetPatches.NoticeLine() + " messages=" + messages.Count);
            UnityEngine.Time.unscaledTime = 104f;
            for (int i = 0; i < 9; i++)
                GameplayPresentation.PersonSummary(new Gameplay.Units.Characters.Character("Player") { Id = "pending-person-burst-" + i });
            int afterBurst = link.Sent.Count(message => message.Type == NetMsg.Command && NetCmd.KindOf(message.Payload) == NetCmd.InspectPerson);
            check("UI gameplay person: distinct real queries still respect the eight-per-second limit",
                afterBurst - queries == 8, "new queries=" + (afterBurst - queries));
            bool sent = (bool)Call(typeof(NetPatches), "IssueWithFeedback", NetCmd.EncContribute(10f, 40001), "contribution", false);
            bool duplicate = (bool)Call(typeof(NetPatches), "IssueWithFeedback", NetCmd.EncContribute(10f, 40002), "contribution", false);
            check("UI gameplay person: query sharing does not allow duplicate spending commands",
                sent && !duplicate && link.Sent.Count(message => message.Type == NetMsg.Command && NetCmd.KindOf(message.Payload) == NetCmd.Contribute) == 1,
                "the same contribution remains rejected while its first request is pending");
        }
        finally
        {
            guest.Dispose();
            pending.Clear(); foreach (DictionaryEntry entry in oldPending) pending.Add(entry.Key, entry.Value);
            people.Clear(); foreach (DictionaryEntry entry in oldPeople) people.Add(entry.Key, entry.Value);
            messages.Clear(); foreach (object message in oldMessages) messages.Add(message);
            foreach (var entry in saved) entry.Key.SetValue(null, entry.Value);
            UnityEngine.Time.unscaledTime = oldTime;
        }
    }

    private sealed class PersonTooltip : WorkerTooltipBase
    {
        private object _soldier;
        public UiGo gameObject { get; set; }
        public bool Shown { get; set; }
        internal string Description;

        internal void Show(object person)
        {
            _soldier = person;
            UpdateDescription();
            if (gameObject != null) GameplayPresentation.WorkerTooltipPositionPostfix(this);
            Shown = true;
        }

        public void UpdateDescription()
        {
            if (_soldier == null) return;
            string body = "native person " + GameBridge.Member(_soldier, "Id");
            MethodInfo postfix = typeof(GameplayPresentation).GetMethod("PersonTooltipPostfix", All);
            ParameterInfo[] parameters = postfix.GetParameters();
            var arguments = new object[parameters.Length];
            int result = -1;
            for (int i = 0; i < parameters.Length; i++)
            {
                if (parameters[i].Name == "__instance") arguments[i] = this;
                else if (parameters[i].Name == "soldier") arguments[i] = _soldier;
                else if (parameters[i].ParameterType.IsByRef) { arguments[i] = body; result = i; }
            }
            postfix.Invoke(null, arguments);
            Description = (string)arguments[result];
        }

        internal void ShowText(string body)
        {
            Call(typeof(GameplayPresentation), "PersonTooltipRetiredPostfix", this);
            Description = body; Shown = true;
        }
    }

    private static void GuestTooltipLifecycle(Action<string, bool, string> check)
    {
        FieldInfo guest = typeof(NetPatches).GetField("_guestReadySent", All), hosting = typeof(NetPatches).GetField("_hosting", All),
            seat = typeof(NetPatches).GetField("_mySeat", All);
        object oldGuest = guest.GetValue(null), oldHosting = hosting.GetValue(null), oldSeat = seat.GetValue(null);
        Func<string, bool> oldRequest = GameplayPresentation.RequestPerson;
        float oldTime = UnityEngine.Time.unscaledTime;
        try
        {
            hosting.SetValue(null, false); guest.SetValue(null, true); seat.SetValue(null, "p0");
            GameplayPresentation.Apply(new ModPackConfig());
            int sent = 0;
            GameplayPresentation.RequestPerson = id => { sent++; return true; };
            UnityEngine.Time.unscaledTime = 50f;
            var first = new Gameplay.Units.Characters.Character("Player") { Id = "tooltip-person-a" };
            var second = new Gameplay.Units.Characters.Character("Player") { Id = "tooltip-person-b" };
            var tooltip = new PersonTooltip();
            Func<string, string, byte[]> answer = (id, body) => new NetWriter().U8(1).Text("p0").Text(id).Text(body).Build();
            tooltip.Show(first);
            bool waiting = tooltip.Description.Contains("正在查询");
            bool received = NetGameplay.ApplyPerson(answer(first.Id, "authority severity 37%"));
            GameplayPresentation.Tick(0f);
            check("UI gameplay tooltip: a visible own-person tooltip replaces its first waiting text when authority data arrives",
                waiting && received && tooltip.Description.Contains("authority severity 37%") && sent == 1,
                tooltip.Description + "; requests=" + sent);
            UnityEngine.Time.unscaledTime = 52.1f;
            GameplayPresentation.Tick(0f);
            check("UI gameplay tooltip: a retained visible tooltip refreshes its owned identity through the bounded query path",
                sent == 2 && tooltip.Description.Contains("authority severity 37%"), "requests=" + sent);
            tooltip.Show(second);
            NetGameplay.ApplyPerson(answer(first.Id, "stale first-person response"));
            check("UI gameplay tooltip: a delayed response for the previous target cannot replace the currently shown person",
                tooltip.Description.Contains("tooltip-person-b") && !tooltip.Description.Contains("stale first-person response"), tooltip.Description);
            NetGameplay.ApplyPerson(answer(second.Id, "authority second-person rank 4"));
            check("UI gameplay tooltip: the replacement target receives its own authority detail without another hover",
                tooltip.Description.Contains("authority second-person rank 4"), tooltip.Description);
            tooltip.Shown = false;
            string hidden = tooltip.Description; int before = sent;
            NetGameplay.ApplyPerson(answer(second.Id, "hidden response"));
            UnityEngine.Time.unscaledTime = 55f; GameplayPresentation.Tick(0f);
            check("UI gameplay tooltip: hidden native tooltips receive neither presentation writes nor new person queries",
                tooltip.Description == hidden && sent == before, tooltip.Description + "; requests=" + sent);
            tooltip.Show(first); tooltip.ShowText("native generic tooltip");
            NetGameplay.ApplyPerson(answer(first.Id, "outdated person after generic tooltip"));
            UnityEngine.Time.unscaledTime = 57.1f; GameplayPresentation.Tick(0f);
            check("UI gameplay tooltip: a generic native tooltip retires the prior person binding",
                tooltip.Description == "native generic tooltip", tooltip.Description);
            tooltip.Show(first); before = sent;
            GameplayPresentation.ResetSession();
            bool stale = NetGameplay.ApplyPerson(answer(first.Id, "previous world response"));
            UnityEngine.Time.unscaledTime = 60f; GameplayPresentation.Tick(0f);
            check("UI gameplay tooltip: a world reset retires the visible prior-world query binding",
                !stale && sent == before && !tooltip.Description.Contains("previous world response"), tooltip.Description + "; requests=" + sent);
            tooltip.Show(first);
            GameplayPresentation.RemoveAll(); before = sent;
            bool removed = NetGameplay.ApplyPerson(answer(first.Id, "response after unload"));
            UnityEngine.Time.unscaledTime = 63f; GameplayPresentation.Tick(0f);
            check("UI gameplay tooltip: unloading restores visible native text and rejects late details without more queries",
                !removed && sent == before && tooltip.Description == "native person tooltip-person-a", tooltip.Description + "; requests=" + sent);
        }
        finally
        {
            GameplayPresentation.RemoveAll(); GameplayPresentation.RequestPerson = oldRequest;
            guest.SetValue(null, oldGuest); hosting.SetValue(null, oldHosting); seat.SetValue(null, oldSeat);
            UnityEngine.Time.unscaledTime = oldTime;
        }
    }

    private sealed class Worker : Gameplay.Units.Characters.Character
    {
        public bool IsWorker { get; set; } = true;
        public bool Inside, FailInside;
        public bool IsInsideEnterable()
        { if (FailInside) throw new InvalidOperationException("worker is retiring"); return Inside; }
        internal Worker(string id, string fraction = "Player") : base(fraction) { Id = id; }
    }

    private class WorkerTooltipBase : UnityEngine.Object
    {
        public bool FailUpdate;
        public virtual void Update()
        { if (FailUpdate) throw new InvalidOperationException("native cursor surface is retiring"); }
    }

    private sealed class WorkerTooltip : WorkerTooltipBase
    {
        private object _workersHealth;
        private readonly Label workerName, workerJob;
        public UiGo gameObject { get; }
        public UiTransform transform { get { return gameObject.transform; } }
        public bool Shown { get; private set; }
        internal string NativeJob { get { return workerJob.text; } }
        internal readonly Tint Background = new Tint { r = .059f, g = .082f, b = .082f };
        internal UiRect WorkerStateRect
        {
            get { return UiGo.All.Where(go => go.name == "IFZ.ModPack.WorkerState" && go.activeInHierarchy).Select(go => go.transform as UiRect).FirstOrDefault(); }
        }
        internal Label WorkerStateLabel
        {
            get { return WorkerStateRect == null ? null : WorkerStateRect.gameObject.GetComponentsInChildren(typeof(Label), true).Cast<Label>().FirstOrDefault(); }
        }
        internal Image WorkerStateImage { get { return WorkerStateRect == null ? null : (Image)WorkerStateRect.gameObject.GetComponent(typeof(Image)); } }
        internal WorkerBlocker WorkerStateBlocker { get { return WorkerStateRect == null ? null : (WorkerBlocker)WorkerStateRect.gameObject.GetComponent(typeof(WorkerBlocker)); } }

        internal WorkerTooltip()
        {
            gameObject = new UiGo("Native WorkerTooltip", new[] { typeof(UiRect) });
            ((UiRect)transform).sizeDelta = new UnityEngine.Vector2(310, 70);
            ((UiRect)transform).pivot = new UnityEngine.Vector2(0f, 1f);
            transform.localScale = new UnityEngine.Vector3(.385f, .385f, 1f);
            ((Image)gameObject.AddComponent(typeof(Image))).color = new Tint { g = .65f, b = 1f };
            var background = new UiGo("Background", new[] { typeof(UiRect) }); background.transform.parent = transform;
            ((Image)background.AddComponent(typeof(Image))).color = Background;
            var name = new UiGo("WorkerNameText", new[] { typeof(UiRect) }); name.transform.parent = transform;
            workerName = (Label)name.AddComponent(typeof(Label)); workerName.fontSize = 16;
            ((UiRect)name.transform).sizeDelta = new UnityEngine.Vector2(209, 24);
            var job = new UiGo("WorkText", new[] { typeof(UiRect) }); job.transform.parent = transform;
            workerJob = (Label)job.AddComponent(typeof(Label)); workerJob.fontSize = 14;
            ((UiRect)job.transform).sizeDelta = new UnityEngine.Vector2(195, 43);
            gameObject.SetActive(false);
        }

        public void Show(Gameplay.Units.Characters.Character worker)
        {
            _workersHealth = worker.Health;
            workerName.text = worker.Id; workerJob.text = "native employment " + worker.Id;
            Shown = true; gameObject.SetActive(true);
            Call(typeof(GameplayPresentation), "WorkerTooltipPostfix", this, worker);
        }

        public void Hide(bool canShowLog = true)
        {
            _workersHealth = null; Shown = false; gameObject.SetActive(false);
            Call(typeof(GameplayPresentation), "WorkerTooltipRetiredPostfix", this);
        }

        internal string AddedText()
        {
            return string.Join("\n", gameObject.GetComponentsInChildren(typeof(Label), false).Cast<Label>()
                .Where(label => !ReferenceEquals(label, workerName) && !ReferenceEquals(label, workerJob)).Select(label => label.text));
        }

        internal int AddedLabels()
        {
            return gameObject.GetComponentsInChildren(typeof(Label), true).Cast<Label>()
                .Count(label => !ReferenceEquals(label, workerName) && !ReferenceEquals(label, workerJob)
                    && label.gameObject.activeInHierarchy);
        }
    }

    private sealed class WorkerBlocker : Part { public bool enabled = true; }
    private sealed class WorkerScreen
    {
        public static int width { get; set; } = 640;
        public static int height { get; set; } = 480;
    }

    private static void PersonTooltipBounds(Action<string, bool, string> check)
    {
        UiGo[] oldObjects = UiGo.All.ToArray();
        using (new NativeUiRectificationRegressionTests.Scope(typeof(ReflectionUtil)))
        {
            var types = (Dictionary<string, Type>)typeof(ReflectionUtil).GetField("Resolved", All).GetValue(null);
            types["UnityEngine.Screen"] = typeof(WorkerScreen);
            typeof(ReflectionUtil).GetField("_assemblyCount", All).SetValue(null, AppDomain.CurrentDomain.GetAssemblies().Length);
            try
            {
                GameplayPresentation.Apply(new ModPackConfig());
                var person = new Gameplay.Units.Characters.Character("Player") { Id = "tooltip-edges" };
                var tooltip = new PersonTooltip { gameObject = new UiGo("SquadMemberTooltip", new[] { typeof(UiRect) }) };
                var rect = (UiRect)tooltip.gameObject.transform;
                var scale = new UnityEngine.Vector3(1.25f, 1.25f, 1f);
                rect.localScale = scale;
                rect.pivot = new UnityEngine.Vector2(1, 1);
                rect.sizeDelta = new UnityEngine.Vector2(300, 310);
                var corners = new UnityEngine.Vector3[4];
                Func<bool> inside = () => {
                    rect.GetWorldCorners(corners);
                    return corners.All(c => c.x >= 7.99f && c.x <= WorkerScreen.width - 7.99f
                        && c.y >= 7.99f && c.y <= WorkerScreen.height - 7.99f && c.z == 5f);
                };
                rect.position = new UnityEngine.Vector3(1, 2, 5);
                tooltip.Show(person);
                bool firstFrame = inside();
                rect.position = new UnityEngine.Vector3(640, 480, 5);
                GameplayPresentation.WorkerTooltipPositionPostfix(tooltip);
                check("UI gameplay tooltip: squad and treatment details fit both screen corners from the first native Show",
                    firstFrame && inside() && rect.localScale.Equals(scale), "the native right-top pivot follows the cursor before Shown is set");

                rect.sizeDelta = new UnityEngine.Vector2(300, 800);
                GameplayPresentation.WorkerTooltipPositionPostfix(tooltip);
                UnityEngine.Vector3 fitted = rect.localScale;
                rect.position = new UnityEngine.Vector3(4, 8, 5);
                GameplayPresentation.WorkerTooltipPositionPostfix(tooltip);
                check("UI gameplay tooltip: long details fit without accumulating scale on cursor updates",
                    inside() && Math.Abs(fitted.y * 800 - (WorkerScreen.height - 16)) < .01f && fitted.x == fitted.y
                        && fitted.z == 1f && fitted.Equals(rect.localScale), "fit only while the native content exceeds the viewport");

                rect.sizeDelta = new UnityEngine.Vector2(300, 240);
                GameplayPresentation.WorkerTooltipPositionPostfix(tooltip);
                bool shortened = inside() && rect.localScale.Equals(scale);
                rect.sizeDelta = new UnityEngine.Vector2(300, 800);
                GameplayPresentation.WorkerTooltipPositionPostfix(tooltip);
                tooltip.ShowText("native bed tooltip");
                rect.position = new UnityEngine.Vector3(5, 5, 5);
                GameplayPresentation.WorkerTooltipPositionPostfix(tooltip);
                check("UI gameplay tooltip: shorter content and native bed text restore the original scale and cursor ownership",
                    shortened && rect.localScale.Equals(scale) && rect.position.x == 5 && rect.position.y == 5,
                    "a reused native tooltip must not inherit the previous soldier fit");
                tooltip.Show(person);
                GameplayPresentation.RemoveAll();
                check("UI gameplay tooltip: unloading preserves the game's original person tooltip scale",
                    rect.localScale.Equals(scale), "restores the native scale even when the last displayed entry was oversized");
            }
            finally
            {
                GameplayPresentation.RemoveAll();
                UiGo.All.Clear(); UiGo.All.AddRange(oldObjects);
            }
        }
    }

    private static void WorkerTooltipLifecycle(Action<string, bool, string> check)
    {
        UiGo[] oldObjects = UiGo.All.ToArray();
        float oldTime = UnityEngine.Time.unscaledTime;
        int oldScreenWidth = WorkerScreen.width, oldScreenHeight = WorkerScreen.height;
        Func<string, bool> oldRequest = GameplayPresentation.RequestPerson;
        using (new NativeUiRectificationRegressionTests.Scope(typeof(ReflectionUtil), typeof(NativeSkin), typeof(NetPatches),
            typeof(NetPopulation), typeof(GameBridge), typeof(InfectionControl)))
        {
            var types = (Dictionary<string, Type>)typeof(ReflectionUtil).GetField("Resolved", All).GetValue(null);
            types["UnityEngine.GameObject"] = typeof(UiGo); types["UnityEngine.RectTransform"] = typeof(UiRect);
            types["UnityEngine.UI.Image"] = typeof(Image); types["TMPro.TextMeshProUGUI"] = typeof(Label);
            types["UnityEngine.UI.VerticalLayoutGroup"] = typeof(NativeGameplayModuleRegressionTests.Layout);
            types["UnityEngine.UI.HorizontalLayoutGroup"] = typeof(NativeGameplayModuleRegressionTests.Layout);
            types["UnityEngine.UI.LayoutElement"] = typeof(NativeGameplayModuleRegressionTests.Element);
            types["UI.Tooltips.WorkerTooltip"] = typeof(WorkerTooltip);
            types["UnityEngine.Screen"] = typeof(WorkerScreen);
            types["CameraMovementBlockerUI"] = typeof(WorkerBlocker);
            typeof(ReflectionUtil).GetField("_assemblyCount", All).SetValue(null, AppDomain.CurrentDomain.GetAssemblies().Length);
            FieldInfo hosting = typeof(NetPatches).GetField("_hosting", All), guest = typeof(NetPatches).GetField("_guestReadySent", All),
                seat = typeof(NetPatches).GetField("_mySeat", All);
            IDictionary owners = (IDictionary)typeof(NetPopulation).GetField("People", All).GetValue(null);
            try
            {
                hosting.SetValue(null, true); guest.SetValue(null, false); seat.SetValue(null, "p0");
                GameplayPresentation.Apply(new ModPackConfig());
                Worker first = new Worker("worker-one"), second = new Worker("worker-two");
                owners[first.Id] = owners[second.Id] = "p0";
                InfectionControl.Infect(first.Health, first, .37f, GameBridge.Now, 0f, GameBridge.HourSeconds, new InfectionSection());
                var tooltip = new WorkerTooltip(); tooltip.transform.position = new UnityEngine.Vector3(630f, 30f, 0f); tooltip.Show(first);
                check("UI gameplay worker: native outdoor worker hover presents its infection and treatment beside the original employment",
                    tooltip.AddedText().Contains("37%") && tooltip.AddedText().Contains("治疗")
                        && tooltip.NativeJob == "native employment worker-one", tooltip.AddedText());
                UiRect initialState = tooltip.WorkerStateRect;
                check("UI gameplay worker: detail text uses the tooltip's inner background and leaves its bright frame intact",
                    ReferenceEquals(tooltip.WorkerStateImage?.color, tooltip.Background), "WorkerTooltip/Background has a tint and no sprite");
                float initialScale = tooltip.transform.lossyScale.x;
                float stateWidthPixels = initialState == null ? 0f : initialState.sizeDelta.x * initialScale;
                check("UI gameplay worker: native canvas scale preserves readable screen-size text and a useful information width",
                    initialState != null && tooltip.WorkerStateLabel != null
                        && tooltip.WorkerStateLabel.fontSize * initialScale >= 11.9f
                        && tooltip.WorkerStateLabel.fontSize * initialScale <= 14.1f
                        && stateWidthPixels >= 580f && stateWidthPixels <= 616.1f,
                    "logical width=" + (initialState == null ? 0 : initialState.sizeDelta.x) + " physical=" + stateWidthPixels
                        + " font=" + (tooltip.WorkerStateLabel == null ? 0 : tooltip.WorkerStateLabel.fontSize * initialScale));
                check("UI gameplay worker: the passive details surface does not block the native hover or camera input",
                    tooltip.WorkerStateImage != null && !tooltip.WorkerStateImage.raycastTarget
                        && tooltip.WorkerStateBlocker != null && !tooltip.WorkerStateBlocker.enabled,
                    "image blocks=" + (tooltip.WorkerStateImage == null || tooltip.WorkerStateImage.raycastTarget)
                        + " blocker enabled=" + (tooltip.WorkerStateBlocker != null && tooltip.WorkerStateBlocker.enabled));
                UnityEngine.Vector3[] nativeCorners = new UnityEngine.Vector3[4], stateCorners = new UnityEngine.Vector3[4];
                ((UiRect)tooltip.transform).GetWorldCorners(nativeCorners); initialState.GetWorldCorners(stateCorners);
                check("UI gameplay worker: the compact native tooltip and added details stay inside a 640x480 viewport at its lower-right edge",
                    Math.Min(nativeCorners[0].x, stateCorners[0].x) >= 7.9f
                        && Math.Max(nativeCorners[2].x, stateCorners[2].x) <= 632.1f
                        && Math.Min(nativeCorners[0].y, stateCorners[0].y) >= 7.9f
                        && Math.Max(nativeCorners[2].y, stateCorners[2].y) <= 472.1f,
                    "left=" + Math.Min(nativeCorners[0].x, stateCorners[0].x) + " right=" + Math.Max(nativeCorners[2].x, stateCorners[2].x)
                        + " bottom=" + Math.Min(nativeCorners[0].y, stateCorners[0].y) + " top=" + Math.Max(nativeCorners[2].y, stateCorners[2].y));
                for (int tick = 0; tick < 3; tick++) { UnityEngine.Time.unscaledTime += .6f; GameplayPresentation.Tick(0f); }
                check("UI gameplay worker: repeated refresh keeps one owned detail label and the native compact heading geometry",
                    tooltip.AddedLabels() == 1 && ((UiRect)tooltip.transform).sizeDelta.y == 70
                        && tooltip.NativeJob == "native employment worker-one", "labels=" + tooltip.AddedLabels());
                tooltip.Show(second);
                check("UI gameplay worker: replacing the hovered worker removes the prior person's facts",
                    tooltip.AddedText().Contains("无咬伤感染记录") && !tooltip.AddedText().Contains("37%") && tooltip.AddedLabels() == 1,
                    tooltip.AddedText());
                var outsider = new Worker("worker-foreign"); owners[outsider.Id] = "p1";
                tooltip.Show(outsider);
                check("UI gameplay worker: another colony's worker retains native facts without private status",
                    tooltip.AddedText().Length == 0 && tooltip.NativeJob == "native employment worker-foreign", tooltip.AddedText());

                first.FailInside = true; bool showProtected = true;
                try { tooltip.Show(first); } catch (Exception) { showProtected = false; }
                check("UI gameplay worker: an unavailable worker state cannot break the native hover",
                    showProtected && tooltip.NativeJob == "native employment worker-one" && tooltip.AddedLabels() == 0,
                    "native hover completed=" + showProtected);
                first.FailInside = false; tooltip.Show(first); first.FailInside = true;
                bool positionProtected = true;
                try { GameplayPresentation.WorkerTooltipPositionPostfix(tooltip); } catch (Exception) { positionProtected = false; }
                check("UI gameplay worker: a retiring worker cannot throw through the shared native tooltip update",
                    positionProtected, "position update completed=" + positionProtected);
                first.FailInside = false; tooltip.Show(first); tooltip.FailUpdate = true;
                bool cleanupProtected = true;
                try { GameplayPresentation.ClearRemote(); } catch (Exception) { cleanupProtected = false; }
                check("UI gameplay worker: native cursor restore failure cannot interrupt world cleanup",
                    cleanupProtected && tooltip.AddedLabels() == 0 && tooltip.NativeJob == "native employment worker-one",
                    "world cleanup completed=" + cleanupProtected);
                tooltip.FailUpdate = false;

                hosting.SetValue(null, false); guest.SetValue(null, true);
                GameplayPresentation.ClearRemote();
                int sent = 0; GameplayPresentation.RequestPerson = id => { sent++; return true; };
                UnityEngine.Time.unscaledTime = 70f;
                Func<string, string, byte[]> answer = (id, body) => new NetWriter().U8(1).Text("p0").Text(id).Text(body).Build();
                tooltip.Show(first);
                bool waiting = tooltip.AddedText().Contains("正在查询");
                bool received = NetGameplay.ApplyPerson(answer(first.Id, "authority worker infection 61%"));
                check("UI gameplay worker: guest hover queries authority and refreshes accepted detail without replacing the native subscription",
                    waiting && received && sent == 1 && tooltip.AddedText().Contains("authority worker infection 61%")
                        && tooltip.NativeJob == "native employment worker-one", tooltip.AddedText() + "; requests=" + sent);
                tooltip.Show(second); NetGameplay.ApplyPerson(answer(first.Id, "late old worker"));
                check("UI gameplay worker: a delayed prior-person reply cannot replace the newly hovered worker",
                    !tooltip.AddedText().Contains("late old worker") && tooltip.NativeJob == "native employment worker-two", tooltip.AddedText());
                NetGameplay.ApplyPerson(answer(second.Id, "authority current worker"));
                check("UI gameplay worker: the current worker receives its own on-demand response",
                    tooltip.AddedText().Contains("authority current worker"), tooltip.AddedText());
                string longSupportedDetail = new string('国', 900);
                bool longDetailAccepted = NetGameplay.ApplyPerson(answer(second.Id, longSupportedDetail));
                UiRect longDetailRect = tooltip.WorkerStateRect;
                tooltip.transform.position = new UnityEngine.Vector3(630f, 30f, 0f);
                GameplayPresentation.WorkerTooltipPositionPostfix(tooltip);
                ((UiRect)tooltip.transform).GetWorldCorners(nativeCorners); longDetailRect.GetWorldCorners(stateCorners);
                check("UI gameplay worker: long host-approved person details remain complete without overflowing a small screen",
                    longDetailAccepted && tooltip.AddedText().Contains(longSupportedDetail)
                        && Math.Min(nativeCorners[0].x, stateCorners[0].x) >= 7.9f
                        && Math.Max(nativeCorners[2].x, stateCorners[2].x) <= 632.1f
                        && Math.Min(nativeCorners[0].y, stateCorners[0].y) >= 7.9f
                        && Math.Max(nativeCorners[2].y, stateCorners[2].y) <= 472.1f,
                    "accepted=" + longDetailAccepted + " detail length=" + tooltip.AddedText().Length
                        + " bottom=" + Math.Min(nativeCorners[0].y, stateCorners[0].y)
                        + " top=" + Math.Max(nativeCorners[2].y, stateCorners[2].y));
                string tooLongDetail = new string('界', 3072);
                bool tooLongAccepted = NetGameplay.ApplyPerson(answer(second.Id, tooLongDetail));
                UiRect cappedDetailRect = tooltip.WorkerStateRect;
                Label cappedDetailLabel = tooltip.WorkerStateLabel;
                check("UI gameplay worker: an oversized approved detail keeps a readable capped panel instead of collapsing to one line",
                    tooLongAccepted && cappedDetailLabel != null && cappedDetailLabel.text.EndsWith("…", StringComparison.Ordinal)
                        && cappedDetailRect != null && cappedDetailRect.sizeDelta.y > 48f
                        && cappedDetailRect.sizeDelta.y <= 1150f,
                    "accepted=" + tooLongAccepted + " text=" + (cappedDetailLabel == null ? 0 : cappedDetailLabel.text.Length)
                        + " height=" + (cappedDetailRect == null ? 0 : cappedDetailRect.sizeDelta.y));
                WorkerScreen.height = 600;
                tooltip.transform.localScale = new UnityEngine.Vector3(.667f, .667f, 1f);
                UnityEngine.Time.unscaledTime += 1f; GameplayPresentation.Tick(0f);
                UiRect resizedState = tooltip.WorkerStateRect;
                float resizedWidthPixels = resizedState == null ? 0f : resizedState.sizeDelta.x * tooltip.transform.lossyScale.x;
                float resizedFontPixels = tooltip.WorkerStateLabel == null ? 0f : tooltip.WorkerStateLabel.fontSize * tooltip.transform.lossyScale.x;
                check("UI gameplay worker: a visible tooltip remeasures its width and readable font when native scale and viewport height change",
                    resizedState != null && resizedWidthPixels >= 580f && resizedWidthPixels <= 616.1f
                        && resizedFontPixels >= 11.9f && resizedFontPixels <= 14.1f,
                    "physical width=" + resizedWidthPixels + " font=" + resizedFontPixels);
                tooltip.Hide(); int before = sent;
                NetGameplay.ApplyPerson(answer(second.Id, "reply after Hide"));
                UnityEngine.Time.unscaledTime += 3; GameplayPresentation.Tick(0f);
                check("UI gameplay worker: Hide retires owned content and further authority polling",
                    tooltip.AddedLabels() == 0 && sent == before && tooltip.NativeJob == "native employment worker-two", "requests=" + sent);
                tooltip.Show(first); first.Inside = true;
                UnityEngine.Time.unscaledTime += 3; GameplayPresentation.Tick(0f); before = sent;
                check("UI gameplay worker: entering a building retires the outdoor hover binding",
                    tooltip.AddedLabels() == 0, tooltip.AddedText());
                first.Inside = false; tooltip.Show(first); first.Health.SetHp(0); before = sent;
                UnityEngine.Time.unscaledTime += 3; GameplayPresentation.Tick(0f);
                check("UI gameplay worker: a dead worker cannot keep private live status or continue polling",
                    tooltip.AddedLabels() == 0 && sent == before, "labels=" + tooltip.AddedLabels() + "; requests=" + sent);
                var doomed = new WorkerTooltip(); doomed.Show(second);
                UnityEngine.Object.Destroy(doomed); UnityEngine.Object.Destroy(doomed.gameObject);
                UnityEngine.Time.unscaledTime += 3; before = sent; GameplayPresentation.Tick(0f);
                check("UI gameplay worker: destroying the native tooltip retires the wrapper and its owned content",
                    sent == before && doomed.AddedLabels() == 0, "requests=" + sent);
                tooltip.Show(second); GameplayPresentation.RemoveAll(); before = sent;
                bool stale = NetGameplay.ApplyPerson(answer(second.Id, "reply after unload"));
                UnityEngine.Time.unscaledTime += 3; GameplayPresentation.Tick(0f);
                check("UI gameplay worker: unload restores native-only content and rejects late private responses",
                    !stale && tooltip.AddedLabels() == 0 && tooltip.NativeJob == "native employment worker-two" && sent == before,
                    "labels=" + tooltip.AddedLabels() + "; requests=" + sent);
            }
            finally
            {
                GameplayPresentation.RemoveAll(); GameplayPresentation.RequestPerson = oldRequest;
                UiGo.All.Clear(); UiGo.All.AddRange(oldObjects); UnityEngine.Time.unscaledTime = oldTime;
                WorkerScreen.width = oldScreenWidth; WorkerScreen.height = oldScreenHeight;
            }
        }
    }

    private static void EventDelivery(Action<string, bool, string> check)
    {
        Type presentation = typeof(NetGameplay).Assembly.GetType("IFZ.ModPack.GameplayPresentation");
        FieldInfo sink = presentation == null ? null : presentation.GetField("NotificationSink", All);
        object oldSink = sink == null ? null : sink.GetValue(null);
        try
        {
            Call(presentation, "Apply", new ModPackConfig());
            int notifications = 0;
            if (sink != null) sink.SetValue(null, new Action<string, string>((title, body) => notifications++));
            ColonyEventDirector.Arm(new EventSection(), GameBridge.Day);
            ColonyEventDirector.OnDefenceSuccess(GameBridge.Now);
            string history = Call(presentation, "ColonySection", "p0", 4) as string ?? "";
            check("UI gameplay event: defence reprieve has a nonblocking notice and retained effective duration",
                notifications == 1 && history.Contains("防守成功") && history.Contains("2") && history.Contains("有效时段"), history);
        }
        finally
        {
            ColonyEventDirector.Disarm(); ThreatDirector.Reset(); Call(presentation, "RemoveAll");
            if (sink != null) sink.SetValue(null, oldSink);
        }
    }

    private static void SquadFacts(Action<string, bool, string> check)
    {
        Type presentation = typeof(NetGameplay).Assembly.GetType("IFZ.ModPack.GameplayPresentation");
        Call(presentation, "Apply", new ModPackConfig());
        try
        {
            string body = Call(presentation, "SquadSummary", new Gameplay.Units.Group { Id = "squad-facts" }) as string ?? "";
            check("UI gameplay squad: native actions describe real ammo cost, arming delay and shared capacity",
                body.Contains("6") && body.Contains("1.5") && body.Contains("8") && body.Contains("弹药") && body.Contains("诱饵"), body);
            string refusal = Call(presentation, "ExecuteSquad", "p0", null, (byte)1) as string;
            check("UI gameplay squad: a vanished target returns a visible reason before charging resources",
                refusal != null && refusal.Contains("小队") && MinefieldControl.Mines.Count == 0, refusal);
        }
        finally { Call(presentation, "RemoveAll"); }
    }

    private static void ActionOutcomes(Action<string, bool, string> check)
    {
        Type presentation = typeof(NetGameplay).Assembly.GetType("IFZ.ModPack.GameplayPresentation");
        FieldInfo enabled = typeof(MinefieldPatches).GetField("<Applied>k__BackingField", All);
        bool priorEnabled = (bool)enabled.GetValue(null);
        MinefieldProgress mines = MinefieldControl.Capture(GameBridge.Now);
        var bridge = new Dictionary<FieldInfo, object>();
        foreach (FieldInfo field in typeof(GameBridge).GetFields(All))
            if (!field.IsInitOnly && !field.IsLiteral) bridge[field] = field.GetValue(null);
        try
        {
            Call(presentation, "Apply", new ModPackConfig());
            enabled.SetValue(null, true); MinefieldControl.ResetSession();
            var stockroom = new Controllers.StockroomsController();
            stockroom.Container.Resources[Gameplay.GameResources.ResourceID.res_ammo] = 20f;
            typeof(GameBridge).GetField("_pContainer", All).SetValue(null, null);
            GameBridge.CaptureStockrooms(stockroom);
            string placed = Call(presentation, "ExecuteSquad", "p0", new Gameplay.Units.Group { Id = "mine-live" }, (byte)1) as string;
            check("UI gameplay mine: the explicit target creates one mine and pays the existing six-ammo cost once",
                placed == null && MinefieldControl.Mines.Count == 1
                    && stockroom.Container.GetResourceQuantity(Gameplay.GameResources.ResourceID.res_ammo) == 14f,
                placed ?? "actual mine count=" + MinefieldControl.Mines.Count);
            string empty = Call(presentation, "ExecuteSquad", "p0", new Gameplay.Units.Group { Id = "mine-empty", StubEmpty = true }, (byte)1) as string;
            check("UI gameplay mine: a squad emptied after its native panel opened is rejected without spending",
                empty != null && empty.Contains("小队") && MinefieldControl.Mines.Count == 1
                    && stockroom.Container.GetResourceQuantity(Gameplay.GameResources.ResourceID.res_ammo) == 14f,
                empty ?? "an empty but still live native group was accepted");
            stockroom.Container.Resources[Gameplay.GameResources.ResourceID.res_ammo] = 0f;
            int count = MinefieldControl.Mines.Count;
            string unpaid = Call(presentation, "ExecuteSquad", "p0", new Gameplay.Units.Group { Id = "mine-unpaid" }, (byte)1) as string;
            check("UI gameplay mine: inventory refusal remains visible and does not create a free mine",
                unpaid != null && unpaid.Contains("弹药") && MinefieldControl.Mines.Count == count, unpaid);

            FieldInfo saveConfig = typeof(GameplayPersistence).GetField("_config", All);
            object previousSaveConfig = saveConfig.GetValue(null);
            try
            {
                saveConfig.SetValue(null, new ModPackConfig { Enabled = true });
                GameplayPersistence.NativeSavePrefix();
                check("UI gameplay save: native save admission keeps the mutation barrier active",
                    GameplayPersistence.NativeSaveInProgress, "saveActive=" + GameplayPersistence.NativeSaveInProgress);
                DecisionPanel.Reset();
                int decisionsApplied = 0;
                DecisionPanel.Push(new Decision
                {
                    Id = "save-window-choice",
                    Options = new List<DecisionOption> { new DecisionOption { Label = "apply", Resolve = delegate { decisionsApplied++; } } }
                });
                DecisionPanel.Tick();
                bool choiceApplied = DecisionPanel.Choose(0);
                check("UI gameplay save: direct decision choices remain pending until native save completes",
                    !choiceApplied && decisionsApplied == 0 && DecisionPanel.Current != null
                        && DecisionPanel.Current.Id == "save-window-choice",
                    "choiceApplied=" + choiceApplied + " decisionsApplied=" + decisionsApplied);

                DecisionPanel.Reset();
                DecisionPanel.Push(new Decision
                {
                    Id = "save-window-expiry",
                    ExpiresOnDay = 1,
                    OnExpire = delegate { decisionsApplied++; }
                });
                DecisionPanel.Tick();
                bool expired = DecisionPanel.Expire(int.MaxValue);
                check("UI gameplay save: automatic decision expiry is deferred until native save completes",
                    !expired && decisionsApplied == 0 && DecisionPanel.Current != null
                        && DecisionPanel.Current.Id == "save-window-expiry",
                    "expired=" + expired + " decisionsApplied=" + decisionsApplied);

                stockroom.Container.Resources[Gameplay.GameResources.ResourceID.res_ammo] = 20f;
                int beforeSaveMines = MinefieldControl.Mines.Count;
                float beforeSaveAmmo = stockroom.Container.GetResourceQuantity(Gameplay.GameResources.ResourceID.res_ammo);
                string duringSave = Call(presentation, "ExecuteSquad", "p0",
                    new Gameplay.Units.Group { Id = "mine-during-save" }, (byte)1) as string;
                check("UI gameplay action: a direct squad action cannot change native or sidecar state during save",
                    GameplayPersistence.NativeSaveInProgress && duringSave != null
                        && MinefieldControl.Mines.Count == beforeSaveMines
                        && stockroom.Container.GetResourceQuantity(Gameplay.GameResources.ResourceID.res_ammo) == beforeSaveAmmo,
                    "saveActive=" + GameplayPersistence.NativeSaveInProgress + "; result=" + (duringSave ?? "accepted"));
                GameplayPersistence.NativeSavedPostfix(false, null);
                bool expiredAfterSave = DecisionPanel.Expire(int.MaxValue);
                check("UI gameplay save: deferred expiry settles once after native save completes",
                    expiredAfterSave && decisionsApplied == 1 && DecisionPanel.Current == null,
                    "expiredAfterSave=" + expiredAfterSave + " decisionsApplied=" + decisionsApplied);
            }
            finally
            {
                if (GameplayPersistence.NativeSaveInProgress) GameplayPersistence.NativeSavedPostfix(false, null);
                saveConfig.SetValue(null, previousSaveConfig);
            }
        }
        finally
        {
            MinefieldControl.Restore(mines, GameBridge.Now); enabled.SetValue(null, priorEnabled);
            foreach (KeyValuePair<FieldInfo, object> field in bridge) field.Key.SetValue(null, field.Value);
            Call(presentation, "RemoveAll");
        }
    }

    private static void SquadDeployment(Action<string, bool, string> check)
    {
        Type presentation = typeof(NetGameplay).Assembly.GetType("IFZ.ModPack.GameplayPresentation");
        FieldInfo moveField = presentation == null ? null : presentation.GetField("DeploymentMove", All);
        FieldInfo stopField = presentation == null ? null : presentation.GetField("DeploymentStop", All);
        FieldInfo worldHost = typeof(NetPatches).GetField("_hosting", All);
        FieldInfo mySeat = typeof(NetPatches).GetField("_mySeat", All);
        FieldInfo mineApplied = typeof(MinefieldPatches).GetField("<Applied>k__BackingField", All);
        FieldInfo decoyApplied = typeof(DecoyPatches).GetField("_applied", All);
        FieldInfo decoySettings = typeof(DecoyPatches).GetField("_s", All);
        FieldInfo targetFactory = typeof(DecoyPatches).GetField("GroundTargetFactory", All);
        FieldInfo targetDestroyer = typeof(DecoyPatches).GetField("GroundTargetDestroyer", All);
        if (moveField == null || stopField == null || presentation == null)
        {
            check("UI gameplay deployment: selected destination routes the squad through its native movement order",
                false, "the deployment move boundary is not implemented");
            return;
        }

        var netFields = new Dictionary<FieldInfo, object>();
        foreach (FieldInfo field in typeof(NetPatches).GetFields(All))
            if (!field.IsLiteral && !field.IsInitOnly) netFields[field] = field.GetValue(null);
        string oldCoopOwner = NetCoop.CurrentOwner;
        object oldMineApplied = mineApplied.GetValue(null), oldDecoyApplied = decoyApplied.GetValue(null);
        object oldDecoySettings = decoySettings.GetValue(null), oldFactory = targetFactory.GetValue(null);
        object oldDestroyer = targetDestroyer.GetValue(null), oldMove = moveField.GetValue(null);
        object oldStop = stopField.GetValue(null);
        Action<object> oldOrderGiven = NetOrders.PlayerOrderGiven;
        MethodInfo replacement = presentation.GetMethod("ReplacementOrderGiven", All);
        FieldInfo notificationSink = typeof(NetGameplay).Assembly.GetType("IFZ.ModPack.GameplayPresentation")
            .GetField("NotificationSink", All);
        object oldNotificationSink = notificationSink.GetValue(null);
        var oldPeers = NetPeerRegistry.Snapshot();
        var oldRoom = NetRoom.Snapshot;
        var nativeWorld = new Dictionary<FieldInfo, object>();
        foreach (FieldInfo field in typeof(NetWorld).GetFields(All))
            if (!field.IsLiteral && !field.IsInitOnly) nativeWorld[field] = field.GetValue(null);
        var bridge = new Dictionary<FieldInfo, object>();
        foreach (FieldInfo field in typeof(GameBridge).GetFields(All))
            if (!field.IsInitOnly && !field.IsLiteral) bridge[field] = field.GetValue(null);
        MinefieldProgress oldMines = MinefieldControl.Capture(GameBridge.Now);
        Rect oldBounds = MapEssentials.Map.RawBound;
        var oldMarkers = new List<GameplayPresentation.WorldMarker>();
        PropertyInfo markerSnapshot = typeof(GameplayWorldMarkers).GetProperty("Current", All);
        if (markerSnapshot != null)
            foreach (GameplayWorldMarkers.Marker marker in (IEnumerable)markerSnapshot.GetValue(null, null))
                oldMarkers.Add(new GameplayPresentation.WorldMarker
                {
                    Key = marker.Key, Kind = marker.Kind, Position = marker.Position, Remaining = marker.Remaining
                });

        try
        {
            typeof(NetPatches).GetField("_hosting", All).SetValue(null, false);
            typeof(NetPatches).GetField("_guestRecovery", All).SetValue(null, false);
            typeof(NetPatches).GetField("_guestReadySent", All).SetValue(null, false);
            typeof(NetPatches).GetField("_session", All).SetValue(null, null);
            typeof(NetPatches).GetField("_mySeat", All).SetValue(null, "p0");
            NetPeerRegistry.Reset(); NetPeerRegistry.StartHost("host", "deployment-test-host");
            NetRoom.Reset();
            NetWorld.Bind();
            mineApplied.SetValue(null, true);
            decoyApplied.SetValue(null, true);
            var cfg = new ModPackConfig();
            decoySettings.SetValue(null, cfg.Decoy);
            targetFactory.SetValue(null, new System.Func<Vector3, object>(position => new object()));
            targetDestroyer.SetValue(null, new Action<object>(delegate { }));
            MinefieldControl.ResetSession();
            DecoyControl.Reset();
            MapEssentials.Map.RawBound = new Rect(-200f, -200f, 400f, 400f);
            var stockroom = new Controllers.StockroomsController();
            stockroom.Container.Resources[Gameplay.GameResources.ResourceID.res_ammo] = 30f;
            typeof(GameBridge).GetField("_pContainer", All).SetValue(null, null);
            GameBridge.CaptureStockrooms(stockroom);
            Call(presentation, "Apply", cfg);
            NetOrders.PlayerOrderGiven = (Action<object>)Delegate.CreateDelegate(
                typeof(Action<object>), replacement);

            var squad = new Gameplay.Units.Group { Id = "mine-deployment", StubPos = Vector3.zero };
            Vector3 mineSite = new Vector3(90f, 0f, -45f);
            string queued = Call(presentation, "ExecuteSquadPlacement", "p0", squad, (byte)1, mineSite) as string;
            float afterQueue = stockroom.Container.GetResourceQuantity(Gameplay.GameResources.ResourceID.res_ammo);
            Gameplay.Units.Orders.MoveOrder mineMove = squad.OrdersHandlers.LastOrder;
            check("UI gameplay deployment: mine orders move first and defer the mine and ammo charge until arrival",
                queued == null && mineMove != null && mineMove.Target.x == mineSite.x && mineMove.Target.z == mineSite.z
                    && MinefieldControl.Mines.Count == 0 && afterQueue == 30f
                    && (presentation.GetProperty("LastActionResult", All).GetValue(null) as string ?? "").Contains("前往"),
                "result=" + (queued ?? "accepted") + " order=" + (mineMove == null ? "none" : mineMove.Target.x + "," + mineMove.Target.z)
                    + " mines=" + MinefieldControl.Mines.Count + " ammo=" + afterQueue);
            Call(presentation, "Tick", 0.1f);
            bool notEarly = MinefieldControl.Mines.Count == 0;
            squad.StubPos = mineSite;
            Call(presentation, "Tick", 0.1f);
            Mine mine = MinefieldControl.Mines.Count == 0 ? null : MinefieldControl.Mines[0];
            check("UI gameplay deployment: mine is planted at the selected point only after the squad arrives",
                notEarly && mine != null && mine.Pos.x == mineSite.x && mine.Pos.z == mineSite.z
                    && stockroom.Container.GetResourceQuantity(Gameplay.GameResources.ResourceID.res_ammo) == 24f,
                "mine=" + (mine == null ? "none" : mine.Pos.x + "," + mine.Pos.z));

            var cancelSquad = new Gameplay.Units.Group { Id = "cancel-deployment", StubPos = Vector3.zero };
            var otherSquad = new Gameplay.Units.Group { Id = "other-deployment", StubPos = Vector3.zero };
            string cancelQueue = Call(presentation, "ExecuteSquadPlacement", "p0", cancelSquad, (byte)1,
                new Vector3(50f, 0f, 50f)) as string;
            string otherQueue = Call(presentation, "ExecuteSquadPlacement", "p0", otherSquad, (byte)1,
                new Vector3(-50f, 0f, 50f)) as string;
            int mineState = Convert.ToInt32(Call(presentation, "DeploymentState", cancelSquad));
            int otherState = Convert.ToInt32(Call(presentation, "DeploymentState", otherSquad));
            var deploymentMarkers = Call(presentation, "CaptureWorldMarkers", "p0") as IEnumerable;
            int pendingMarkerCount = 0;
            if (deploymentMarkers != null)
                foreach (GameplayPresentation.WorldMarker marker in deploymentMarkers)
                    if (marker.Kind == GameplayPresentation.MineDeploymentMarker
                        || marker.Kind == GameplayPresentation.DecoyDeploymentMarker) pendingMarkerCount++;
            string cancelResult = Call(presentation, "CancelSquadPlacement", "p0", cancelSquad) as string;
            int otherAfterCancel = Convert.ToInt32(Call(presentation, "DeploymentState", otherSquad));
            string otherCleanup = Call(presentation, "CancelSquadPlacement", "p0", otherSquad) as string;
            check("UI gameplay deployment: squads keep independent travelling orders and markers",
                cancelQueue == null && otherQueue == null && mineState == 2 && otherState == 2
                    && pendingMarkerCount == 2 && cancelResult == null && otherAfterCancel == 2
                    && otherCleanup == null
                    && Convert.ToInt32(Call(presentation, "DeploymentState", cancelSquad)) == 0
                    && Convert.ToInt32(Call(presentation, "DeploymentState", otherSquad)) == 0
                    && cancelSquad.OrdersHandlers.ClearCalls == 1
                    && stockroom.Container.GetResourceQuantity(Gameplay.GameResources.ResourceID.res_ammo) == 24f
                    && (presentation.GetProperty("LastActionResult", All).GetValue(null) as string ?? "").Contains("未消耗弹药"),
                "queues=" + (cancelQueue ?? "accepted") + "/" + (otherQueue ?? "accepted")
                    + " states=" + mineState + "/" + otherState + " markers=" + pendingMarkerCount
                    + " clear=" + cancelSquad.OrdersHandlers.ClearCalls + " result=" + (cancelResult ?? "ok"));

            var redirectSquad = new Gameplay.Units.Group { Id = "redirect-deployment", StubPos = Vector3.zero };
            string redirectQueue = Call(presentation, "ExecuteSquadPlacement", "p0", redirectSquad, (byte)1,
                new Vector3(60f, 0f, -60f)) as string;
            string redirect = NetWorld.MoveGround(redirectSquad, new NetOrders.GroundMove
            {
                X = 15f, Y = 0f, Z = 25f, MouseX = 15f, MouseY = 0f, MouseZ = 25f
            });
            check("UI gameplay deployment: a new native move order cancels the pending site and reports why",
                redirectQueue == null && redirect == null
                    && Convert.ToInt32(Call(presentation, "DeploymentState", redirectSquad)) == 0
                    && MinefieldControl.Mines.Count == 1
                    && stockroom.Container.GetResourceQuantity(Gameplay.GameResources.ResourceID.res_ammo) == 24f
                    && (presentation.GetProperty("LastActionResult", All).GetValue(null) as string ?? "").Contains("新的小队指令"),
                "order=" + (redirect ?? "ok") + " result="
                    + presentation.GetProperty("LastActionResult", All).GetValue(null));

            var baitSquad = new Gameplay.Units.Group { Id = "decoy-deployment", StubPos = Vector3.zero };
            Vector3 baitSite = new Vector3(-75f, 0f, 110f);
            string baitQueue = Call(presentation, "ExecuteSquadPlacement", "p0", baitSquad, (byte)0, baitSite) as string;
            Gameplay.Units.Orders.MoveOrder baitMove = baitSquad.OrdersHandlers.LastOrder;
            bool baitNotEarly = !DecoyControl.Active;
            var ownRoute = (GameplayPresentation.ColonyView)Call(presentation, "CaptureColony", "p0");
            var foreignRoute = (GameplayPresentation.ColonyView)Call(presentation, "CaptureColony", "p3");
            check("UI gameplay deployment: another player's future decoy site stays private even on visible ground",
                ownRoute.Markers.Exists(m => m.Kind == GameplayPresentation.DecoyDeploymentMarker)
                && !foreignRoute.Markers.Exists(m => m.Kind == GameplayPresentation.DecoyDeploymentMarker)
                && foreignRoute.Markers.Exists(m => m.Kind == GameplayPresentation.MineMarker),
                "own=" + ownRoute.Markers.Count + " other=" + foreignRoute.Markers.Count);
            using (var observer = new NetSession(NetRole.Host, "decoy-arrival") { Diagnostic = true })
            {
                var link = new ConnectionJourneyRegressionTests.Link();
                observer.HostOn(link, 0);
                typeof(NetSession).GetField("_phase", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(observer, NetPhase.Active);
                typeof(NetSession).GetProperty("WorldSynchronized").SetValue(observer, true);
                NetRoom.Add("p3", observer);
                NetCoop.BindSquad(NetHost.HandleOf(baitSquad), "p0");
                worldHost.SetValue(null, true);
                try
                {
                    NetGameplay.Send(observer, "p3", true);
                    link.Sent.Clear();
                    baitSquad.StubPos = baitSite;
                    Call(presentation, "Tick", 0.1f);
                    var arrived = link.Sent.Find(m => m.Type == NetMsg.GameplayState);
                    check("UI gameplay deployment: a travelling squad's arrival sends the observer its exact updated map on that frame",
                        arrived != null && arrived.Payload.SequenceEqual(NetGameplay.Encode("p3").Payload)
                        && link.Sent.Count(m => m.Type == NetMsg.GameplayState) == 1,
                        "packets=" + link.Sent.Count);
                }
                finally { worldHost.SetValue(null, false); NetRoom.Remove("p3"); }
            }
            check("UI gameplay deployment: decoy activation waits for the selected squad to reach its site",
                baitQueue == null && baitMove != null && baitMove.Target.x == baitSite.x && baitMove.Target.z == baitSite.z
                    && baitNotEarly && DecoyControl.Active && DecoyControl.Position.x == baitSite.x
                    && DecoyControl.Position.z == baitSite.z
                    && stockroom.Container.GetResourceQuantity(Gameplay.GameResources.ResourceID.res_ammo) == 16f,
                "result=" + (baitQueue ?? "accepted") + " active=" + DecoyControl.Active
                    + " position=" + DecoyControl.Position.x + "," + DecoyControl.Position.z);
            var saveSquad = new Gameplay.Units.Group { Id = "save-deployment", StubPos = Vector3.zero };
            Vector3 saveSite = new Vector3(120f, 0f, 80f);
            string saveQueue = Call(presentation, "ExecuteSquadPlacement", "p0", saveSquad, (byte)1, saveSite) as string;
            int minesBeforeSave = MinefieldControl.Mines.Count;
            float ammoBeforeSave = stockroom.Container.GetResourceQuantity(Gameplay.GameResources.ResourceID.res_ammo);
            FieldInfo saveConfig = typeof(GameplayPersistence).GetField("_config", All);
            object oldSaveConfig = saveConfig.GetValue(null);
            bool saveHeldArrival = false, saveCompletedAfter = false;
            try
            {
                saveConfig.SetValue(null, new ModPackConfig { Enabled = true });
                GameplayPersistence.NativeSavePrefix();
                saveSquad.StubPos = saveSite;
                Call(presentation, "Tick", 0.1f);
                saveHeldArrival = MinefieldControl.Mines.Count == minesBeforeSave
                    && stockroom.Container.GetResourceQuantity(Gameplay.GameResources.ResourceID.res_ammo) == ammoBeforeSave;
                GameplayPersistence.NativeSavedPostfix(false, null);
                Call(presentation, "Tick", 0.1f);
                saveCompletedAfter = MinefieldControl.Mines.Count == minesBeforeSave + 1
                    && stockroom.Container.GetResourceQuantity(Gameplay.GameResources.ResourceID.res_ammo)
                        == ammoBeforeSave - MinefieldControl.CostAmmo;
            }
            finally
            {
                if (GameplayPersistence.NativeSaveInProgress) GameplayPersistence.NativeSavedPostfix(false, null);
                saveConfig.SetValue(null, oldSaveConfig);
            }
            check("UI gameplay deployment: a pending arrival waits for an in-flight native save",
                saveQueue == null && saveHeldArrival && saveCompletedAfter,
                "queued=" + (saveQueue ?? "ok") + " held=" + saveHeldArrival + " completed=" + saveCompletedAfter);
            List<GameplayWorldMarkers.Marker> current = GameplayWorldMarkers.Current;
            check("UI gameplay deployment: the live 3D decoy marker uses its map position and has a model",
                current.Exists(marker => marker.Key == "decoy" && marker.Position.x == baitSite.x
                    && marker.Position.z == baitSite.z && marker.Root != null && marker.Parts.Count >= 5),
                "markers=" + current.Count + " parts="
                    + (current.Find(marker => marker.Key == "decoy")?.Parts.Count ?? 0));
            check("UI gameplay deployment: the armed mine remains visibly marked at its exact selected point",
                current.Exists(marker => marker.Key.StartsWith("mine:", StringComparison.Ordinal)
                    && marker.Kind == GameplayPresentation.MineMarker && marker.Position.x == mineSite.x
                    && marker.Position.z == mineSite.z && marker.Parts.Count >= 5),
                "markers=" + current.Count);
            NetMessage state = NetGameplay.Encode("p0");
            typeof(NetPatches).GetField("_hosting", All).SetValue(null, false);
            typeof(NetPatches).GetField("_guestReadySent", All).SetValue(null, true);
            bool applied = NetGameplay.Apply(state.Payload);
            List<GameplayWorldMarkers.Marker> remoteMarkers = GameplayWorldMarkers.Current;
            check("UI gameplay deployment: authoritative mine and decoy markers reach the joining player's map",
                applied && remoteMarkers.Exists(marker => marker.Key == "decoy")
                    && remoteMarkers.Exists(marker => marker.Key.StartsWith("mine:", StringComparison.Ordinal)),
                "applied=" + applied + " markers=" + remoteMarkers.Count);
            NetGameplay.Disconnect();
            check("UI gameplay deployment: leaving a room removes the previous host's world markers",
                GameplayWorldMarkers.Current.Count == 0,
                "markers remaining after disconnect=" + GameplayWorldMarkers.Current.Count);
            typeof(NetPatches).GetField("_hosting", All).SetValue(null, false);
            typeof(NetPatches).GetField("_guestReadySent", All).SetValue(null, false);
            typeof(NetPatches).GetField("_session", All).SetValue(null, null);
            typeof(NetPatches).GetField("_guestRecovery", All).SetValue(null, false);
            typeof(NetPatches).GetField("_mySeat", All).SetValue(null, "p0");
            int baitHandle = NetHost.HandleOf(baitSquad);
            try
            {
                NetCoop.BindSquad(baitHandle, "p0");
                NetCoop.Enter("p0");
                cfg.Decoy.CooldownHours = 0f;
                var env = (NetCmd.Env)Call(typeof(NetPatches), "BuildEnv", false);
                var before = stockroom.Container.GetResourceQuantity(Gameplay.GameResources.ResourceID.res_ammo);
                var first = new NetReader(NetCmd.Execute(NetCmd.EncGameplayAction(0, baitHandle, 331), env).Payload);
                bool cancelled = first.U16() == 331 && first.Bool() && !DecoyControl.Active;
                var repeat = new NetReader(NetCmd.Execute(NetCmd.EncGameplayAction(0, baitHandle, 332), env).Payload);
                bool rejected = repeat.U16() == 332 && !repeat.Bool() && !string.IsNullOrEmpty(repeat.Text());
                var after = stockroom.Container.GetResourceQuantity(Gameplay.GameResources.ResourceID.res_ammo);
                check("UI gameplay deployment: a repeated cancel cannot restart a decoy or charge more ammunition",
                    cancelled && rejected && !DecoyControl.Active && before >= cfg.Decoy.AmmoPerHour && after == before,
                    "cancelled=" + cancelled + " rejected=" + rejected + " active=" + DecoyControl.Active
                    + " ammo=" + before + " -> " + after);
            }
            finally { NetHost.ForgetGroup(baitSquad); }
            var timeoutSquad = new Gameplay.Units.Group { Id = "timeout-deployment", StubPos = Vector3.zero };
            int timeoutStops = 0;
            stopField.SetValue(null, new System.Func<object, string>(delegate(object target)
            {
                if (ReferenceEquals(target, timeoutSquad)) timeoutStops++;
                return null;
            }));
            string timeoutQueue = Call(presentation, "ExecuteSquadPlacement", "p0", timeoutSquad, (byte)1,
                new Vector3(130f, 0f, 130f)) as string;
            float ammoBeforeTimeout = stockroom.Container.GetResourceQuantity(Gameplay.GameResources.ResourceID.res_ammo);
            int minesBeforeTimeout = MinefieldControl.Mines.Count;
            Call(presentation, "TickDeployment", 1000f);
            check("UI gameplay deployment: a timed-out site cancels the native move instead of leaving the squad walking",
                timeoutQueue == null && timeoutStops == 1
                    && Convert.ToInt32(Call(presentation, "DeploymentState", timeoutSquad)) == 0
                    && MinefieldControl.Mines.Count == minesBeforeTimeout
                    && stockroom.Container.GetResourceQuantity(Gameplay.GameResources.ResourceID.res_ammo) == ammoBeforeTimeout
                    && (presentation.GetProperty("LastActionResult", All).GetValue(null) as string ?? "").Contains("放置已取消"),
                "queued=" + (timeoutQueue ?? "ok") + " stops=" + timeoutStops
                    + " result=" + presentation.GetProperty("LastActionResult", All).GetValue(null));
            int notices = 0;
            notificationSink.SetValue(null, new Action<string, string>((title, body) => notices++));
            var inFlightSquad = new Gameplay.Units.Group { Id = "cancelled-deployment", StubPos = Vector3.zero };
            string inFlight = Call(presentation, "ExecuteSquadPlacement", "p0", inFlightSquad, (byte)1,
                new Vector3(130f, 0f, 130f)) as string;
            inFlightSquad.StubEmpty = true;
            Call(presentation, "Tick", 0.1f);
            check("UI gameplay deployment: a cancelled travelling squad sends its refusal to the owner only",
                inFlight == null && notices > 0
                    && (presentation.GetProperty("LastActionResult", All).GetValue(null) as string ?? "").Contains("放置已取消"),
                "notices=" + notices + " result=" + presentation.GetProperty("LastActionResult", All).GetValue(null));
        }
        finally
        {
            Call(presentation, "RemoveAll");
            DecoyControl.Reset();
            MinefieldControl.Restore(oldMines, GameBridge.Now);
            mineApplied.SetValue(null, oldMineApplied); decoyApplied.SetValue(null, oldDecoyApplied);
            decoySettings.SetValue(null, oldDecoySettings); targetFactory.SetValue(null, oldFactory);
            targetDestroyer.SetValue(null, oldDestroyer); moveField.SetValue(null, oldMove);
            stopField.SetValue(null, oldStop);
            MapEssentials.Map.RawBound = oldBounds;
            foreach (KeyValuePair<FieldInfo, object> field in bridge) field.Key.SetValue(null, field.Value);
            NetWorld.Unbind();
            NetRoom.Reset();
            foreach (NetRoom.Entry entry in oldRoom) NetRoom.Add(entry.Owner, entry.Session);
            NetPeerRegistry.ApplyRoster(oldPeers);
            NetCoop.Enter(oldCoopOwner);
            foreach (KeyValuePair<FieldInfo, object> field in nativeWorld) field.Key.SetValue(null, field.Value);
            foreach (KeyValuePair<FieldInfo, object> field in netFields) field.Key.SetValue(null, field.Value);
            notificationSink.SetValue(null, oldNotificationSink);
            NetOrders.PlayerOrderGiven = oldOrderGiven;
            GameplayWorldMarkers.Sync(oldMarkers);
        }
    }

    private static void OutcomeNotifications(Action<string, bool, string> check)
    {
        Type presentation = typeof(NetGameplay).Assembly.GetType("IFZ.ModPack.GameplayPresentation");
        FieldInfo guest = typeof(NetPatches).GetField("_guestReadySent", All), hosting = typeof(NetPatches).GetField("_hosting", All),
            seat = typeof(NetPatches).GetField("_mySeat", All), sink = presentation.GetField("NotificationSink", All);
        object priorGuest = guest.GetValue(null), priorHosting = hosting.GetValue(null), priorSeat = seat.GetValue(null), priorSink = sink.GetValue(null);
        try
        {
            hosting.SetValue(null, false); guest.SetValue(null, false); seat.SetValue(null, "p1");
            Call(presentation, "Apply", new ModPackConfig());
            int notifications = 0;
            sink.SetValue(null, new Action<string, string>((title, body) => notifications++));
            NetMessage baseline = NetGameplay.Encode("p1"); guest.SetValue(null, true); NetGameplay.Apply(baseline.Payload);
            guest.SetValue(null, false);
            Call(presentation, "RecordActionOutcome", "p1", "布雷结果", "remote outcome");
            NetMessage action = NetGameplay.Encode("p1"); guest.SetValue(null, true); NetGameplay.Apply(action.Payload);
            string history = Call(presentation, "ColonySection", "p1", 4) as string ?? "";
            check("UI gameplay receipt: remote action history is retained without duplicating its command acknowledgement notice",
                history.Contains("remote outcome") && notifications == 0, history + "; notices=" + notifications);
            guest.SetValue(null, false); Call(presentation, "RecordEvent", null, "世界变化", "world outcome", 0f);
            notifications = 0;
            NetMessage world = NetGameplay.Encode("p1"); guest.SetValue(null, true); NetGameplay.Apply(world.Payload);
            check("UI gameplay receipt: first real world event after an empty baseline still notifies once",
                notifications == 1, "notices=" + notifications);
            guest.SetValue(null, false);
            sink.SetValue(null, new Action<string, string>((title, body) => { throw new InvalidOperationException("notification surface unavailable"); }));
            bool escaped = false;
            try { Call(presentation, "RecordEvent", null, "通知回退", "persistent outcome", 0f); }
            catch (TargetInvocationException) { escaped = true; }
            check("UI gameplay notice: presentation failure does not abort the gameplay event that produced it",
                !escaped && ((string)Call(presentation, "ColonySection", "p0", 4) ?? "").Contains("persistent outcome"),
                "a destroyed native notification surface must leave the retained outcome and clock fallback");
        }
        finally
        {
            guest.SetValue(null, priorGuest); hosting.SetValue(null, priorHosting); seat.SetValue(null, priorSeat); sink.SetValue(null, priorSink);
            Call(presentation, "RemoveAll"); NetGameplay.Disconnect();
        }
    }

    private sealed class RepairCandidate
    {
        internal bool Accept, Throws;
        public bool IsRepairing { get; private set; }
        internal void Start()
        {
            if (Throws) throw new InvalidOperationException("native repair unavailable");
            IsRepairing = Accept;
        }
    }

    private static void RepairOutcomes(Action<string, bool, string> check)
    {
        Type presentation = typeof(NetGameplay).Assembly.GetType("IFZ.ModPack.GameplayPresentation");
        var fields = new Dictionary<FieldInfo, object>();
        foreach (Type type in new[] { typeof(BaseDamageControl), typeof(BaseDamagePatches) })
            foreach (FieldInfo field in type.GetFields(All))
                if (!field.IsInitOnly && !field.IsLiteral) fields[field] = field.GetValue(null);
        var damaged = new List<StructureDamage>(BaseDamageControl.Damaged);
        FieldInfo enabled = typeof(BaseDamagePatches).GetField("<Applied>k__BackingField", All);
        var cooldown = (Dictionary<string, float>)typeof(BaseDamagePatches).GetField("RepairUntilByOwner", All).GetValue(null);
        var oldCooldown = new Dictionary<string, float>(cooldown);
        try
        {
            Call(presentation, "Apply", new ModPackConfig());
            enabled.SetValue(null, true);
            var target = new RepairCandidate();
            object[] targets = { target };
            BaseDamageControl.Structures = () => targets;
            BaseDamageControl.IsRepairable = value => true;
            BaseDamageControl.HealthRatio = value => .5f;
            BaseDamageControl.LabelOf = value => "围墙";
            BaseDamageControl.Repair = value => ((RepairCandidate)value).Start();
            cooldown.Clear();
            string declined = Call(presentation, "ExecuteRepair", "p0") as string;
            check("UI gameplay repair: a damaged target whose native repair did not start is refused visibly",
                declined != null && BaseDamagePatches.LastRepairBatch == 0
                    && !(presentation.GetProperty("LastActionResult").GetValue(null) as string ?? "").Contains("没有可发起维修"),
                declined ?? "a damaged target was reported as absent");
            target.Throws = true; cooldown.Clear();
            string threw = Call(presentation, "ExecuteRepair", "p0") as string;
            check("UI gameplay repair: native start exceptions cannot be acknowledged as an empty successful scan",
                threw != null && BaseDamagePatches.LastRepairBatch == 0, threw ?? "native failure became success");
            targets = new object[0]; cooldown.Clear();
            string empty = Call(presentation, "ExecuteRepair", "p0") as string;
            check("UI gameplay repair: an actual empty scan remains a visible no-work outcome",
                empty == null && (presentation.GetProperty("LastActionResult").GetValue(null) as string ?? "").Contains("没有可发起维修"),
                empty ?? "no targets should not be reported as a failed native start");
            target.Throws = false; target.Accept = true; targets = new object[] { target }; cooldown.Clear();
            string started = Call(presentation, "ExecuteRepair", "p0") as string;
            check("UI gameplay repair: a successful native start reports its actual building count",
                started == null && target.IsRepairing && BaseDamagePatches.LastRepairBatch == 1,
                started ?? "started=" + BaseDamagePatches.LastRepairBatch);
            string repeated = Call(presentation, "ExecuteRepair", "p0") as string;
            check("UI gameplay repair: the same colony cannot bypass its repair cooldown",
                repeated != null && BaseDamagePatches.LastRepairBatch == 0,
                repeated ?? "a repeated repair must remain rate limited");
            cooldown.Clear();
            string ongoing = Call(presentation, "ExecuteRepair", "p0") as string;
            string ongoingSummary = BaseDamageControl.Summary();
            string ongoingResult = presentation.GetProperty("LastActionResult", All).GetValue(null) as string ?? "";
            check("UI gameplay repair: an already-running repair is acknowledged instead of reported as a native failure",
                ongoing == null && BaseDamagePatches.LastRepairBatch == 0
                    && BaseDamagePatches.LastRepairWaiting == 1
                    && ongoingResult.Contains("正在维修") && !ongoingResult.Contains("未能启动")
                    && ongoingSummary.Contains("1 处维修中"),
                "result=" + ongoingResult + "; summary=" + ongoingSummary);
            target = new RepairCandidate { Accept = true }; targets = new object[] { target };
            string otherColony = Call(presentation, "ExecuteRepair", "p1") as string;
            check("UI gameplay repair: one colony's repair cooldown cannot block another colony's damaged building",
                otherColony == null && target.IsRepairing && BaseDamagePatches.LastRepairBatch == 1,
                otherColony ?? "started=" + BaseDamagePatches.LastRepairBatch);
            string otherRepeated = Call(presentation, "ExecuteRepair", "p1") as string;
            check("UI gameplay repair: each colony retains its own cooldown after an independent repair",
                otherRepeated != null && BaseDamagePatches.LastRepairBatch == 0,
                otherRepeated ?? "the second colony must also be rate limited");
            FieldInfo saveConfig = typeof(GameplayPersistence).GetField("_config", All);
            object previousSaveConfig = saveConfig.GetValue(null);
            try
            {
                saveConfig.SetValue(null, new ModPackConfig { Enabled = true });
                target = new RepairCandidate { Accept = true };
                targets = new object[] { target };
                cooldown.Clear();
                GameplayPersistence.NativeSavePrefix();
                string duringSave = Call(presentation, "ExecuteRepair", "p0") as string;
                check("UI gameplay repair: a direct native repair cannot start during save",
                    GameplayPersistence.NativeSaveInProgress && duringSave != null
                        && !target.IsRepairing && BaseDamagePatches.LastRepairBatch == 0,
                    duringSave ?? "native repair started while the save remained in flight");
                GameplayPersistence.NativeSavedPostfix(false, null);
            }
            finally
            {
                if (GameplayPersistence.NativeSaveInProgress) GameplayPersistence.NativeSavedPostfix(false, null);
                saveConfig.SetValue(null, previousSaveConfig);
            }
            target = null;
            targets = Enumerable.Range(0, 30)
                .Select(index => (object)new RepairCandidate { Accept = true }).ToArray();
            cooldown.Clear();
            string batch = Call(presentation, "ExecuteRepair", "p0") as string;
            string batchResult = presentation.GetProperty("LastActionResult", All).GetValue(null) as string ?? "";
            check("UI gameplay repair: a capped batch reports deferred work without blaming missing resources",
                batch == null && BaseDamagePatches.LastRepairBatch == 24
                    && BaseDamagePatches.LastRepairRemaining == 6
                    && batchResult.Contains("稍后再次维修")
                    && !batchResult.Contains("请检查材料与劳工"),
                "batch=" + BaseDamagePatches.LastRepairBatch + " remaining=" + BaseDamagePatches.LastRepairRemaining
                    + " result=" + batchResult);
        }
        finally
        {
            Call(presentation, "RemoveAll");
            BaseDamageControl.Damaged.Clear(); BaseDamageControl.Damaged.AddRange(damaged);
            cooldown.Clear(); foreach (var entry in oldCooldown) cooldown.Add(entry.Key, entry.Value);
            foreach (KeyValuePair<FieldInfo, object> field in fields) field.Key.SetValue(null, field.Value);
        }
    }

    private static void SessionLifecycle(Action<string, bool, string> check)
    {
        Type presentation = typeof(NetGameplay).Assembly.GetType("IFZ.ModPack.GameplayPresentation");
        Call(presentation, "Apply", new ModPackConfig());
        int pending = DecisionPanel.Pending;
        try
        {
            DecisionPanel.Push(new Decision { Id = "net_faction_old_world", Title = "old colony", Body = "old demand" });
            DecisionPanel.Push(new Decision { Id = "presentation_lifecycle_other", Title = "unrelated", Body = "other system" });
            Call(presentation, "RecordEvent", "p0", "previous world", "previous result", 0f);
            Call(presentation, "ResetSession");
            check("UI gameplay lifecycle: a world reset removes old remote faction prompts and preserves unrelated decisions",
                DecisionPanel.Pending == pending + 1 && !(DecisionPanel.Current != null && DecisionPanel.Current.Id == "net_faction_old_world"),
                "pending=" + DecisionPanel.Pending + "; expected=" + (pending + 1));
            check("UI gameplay lifecycle: a new world has no previous colony history",
                !((string)Call(presentation, "ColonySection", "p0", 4) ?? "").Contains("previous result"), "session data is separate from enabled hooks");
        }
        finally { DecisionPanel.RemoveByIdPrefix("presentation_lifecycle_"); DecisionPanel.RemoveByIdPrefix("net_faction_old_world"); Call(presentation, "RemoveAll"); }
    }

    private static void HostPersonOwnership(Action<string, bool, string> check)
    {
        Type presentation = typeof(NetGameplay).Assembly.GetType("IFZ.ModPack.GameplayPresentation");
        FieldInfo bound = typeof(NetUnits).GetField("_bound", All); object priorBound = bound.GetValue(null);
        IDictionary index = (IDictionary)typeof(NetUnits).GetField("Index", All).GetValue(null);
        IDictionary owners = (IDictionary)typeof(NetPopulation).GetField("People", All).GetValue(null);
        var priorIndex = new Dictionary<object, object>(); foreach (DictionaryEntry entry in index) priorIndex[entry.Key] = entry.Value;
        var priorOwners = new Dictionary<object, object>(); foreach (DictionaryEntry entry in owners) priorOwners[entry.Key] = entry.Value;
        try
        {
            Call(presentation, "Apply", new ModPackConfig()); bound.SetValue(null, true);
            var own = new Gameplay.Units.Characters.Character("Player") { Id = "private-host-person" };
            index[own.Id] = own; owners[own.Id] = "p0";
            object accepted = Call(presentation, "EncodePerson", "p0", own.Id);
            object foreign = Call(presentation, "EncodePerson", "p1", own.Id);
            check("UI gameplay person: authority encodes an owned stable identity and refuses another seat",
                accepted is NetMessage && foreign == null, "permission is checked at the actual response encoder");
            own.Health.SetHp(0f);
            check("UI gameplay person: a dead resident awaiting native disposal cannot return private live status",
                Call(presentation, "EncodePerson", "p0", own.Id) == null, "native reference lifetime is longer than living-resident eligibility");
        }
        finally
        {
            index.Clear(); foreach (var entry in priorIndex) index[entry.Key] = entry.Value;
            owners.Clear(); foreach (var entry in priorOwners) owners[entry.Key] = entry.Value;
            bound.SetValue(null, priorBound); Call(presentation, "RemoveAll");
        }
    }
}
