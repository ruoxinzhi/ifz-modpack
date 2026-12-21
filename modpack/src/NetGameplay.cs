using System;
using System.Collections.Generic;

namespace IFZ.ModPack
{
    /// <summary>Private colony gameplay state; decisions remain host-authoritative.</summary>
    public static class NetGameplay
    {
        private const string DecisionPrefix = "net_faction_";
        private sealed class Sent
        { internal byte[] Payload; internal float PolledAt, SentAt; }
        private static readonly Dictionary<string, Sent> Last = new Dictionary<string, Sent>(StringComparer.Ordinal);
        public static Func<byte, int, byte, bool> SubmitFaction;
        private static string _displayed, _submitted, _expired;
        private static int _generation;
        private static string _remoteOwner;
        private static FactionProgress _remoteFaction;
        private static FactionSection _remoteSettings;
        private static bool _factionEnabled;

        public static void Disconnect()
        {
            unchecked { _generation++; }
            _displayed = _submitted = _expired = null;
            _remoteOwner = null; _remoteFaction = null; _remoteSettings = null;
            _factionEnabled = false; Last.Clear();
            if (!NetPatches.WorldAuthority) GameplayWorldMarkers.Sync(null);
            GameplayPresentation.ClearRemote();
            DecisionPanel.RemoveByIdPrefix(DecisionPrefix);
        }

        public static NetMessage Encode(string owner)
        {
            RationingState.Ledger ration = RationingState.For(owner);
            LogisticsState.Ledger supply = LogisticsState.For(owner);
            FactionProgress politics = FactionControl.CaptureFor(owner);
            FactionSection settings = FactionPatches.Settings ?? new FactionSection();
            var w = new NetWriter().Text(owner).Bool(FactionPatches.Applied)
                .U8((byte)(ration == null ? 0 : ration.Level)).F32(ration == null ? 0f : ration.Days)
                .I32(ration == null ? 0 : ration.Citizens).I32(ration == null ? 0 : ration.Changes)
                .F32(supply == null ? 0f : supply.Coverage).F32(supply == null ? 0f : supply.Fuel)
                .F32(supply == null ? 0f : supply.Wood).F32(supply == null ? 0f : supply.Spoiled)
                .I32(supply == null ? 0 : supply.Checks).I32(supply == null ? 0 : supply.ShortChecks)
                .I32(politics.LastDay).I32(politics.LastDemandDay).U8((byte)politics.DemandFaction)
                .I32(politics.DemandExpiresOnDay).I32(politics.Conceded).I32(politics.Refused)
                .I32(politics.Suppressed).I32(politics.StrikeDays).U8((byte)politics.Factions.Count);
            foreach (FactionProgressEntry entry in politics.Factions)
                w.U8((byte)entry.Faction).F32(entry.Loyalty).I32(entry.ComplianceUntilDay);
            w.F32(settings.WorkerFoodCost).F32(settings.SoldierAmmoCost).F32(settings.OldTimerFuelCost)
                .I32(settings.SuppressComplianceDays);
            GameplayPresentation.WriteColonyTail(w, owner);
            return new NetMessage(NetMsg.GameplayState, w.Build());
        }

        internal static void Send(NetSession session, string owner, bool force)
        {
            if (session == null || !session.Active || string.IsNullOrEmpty(owner)) return;
            float now = UnityEngine.Time.unscaledTime; Sent previous;
            Last.TryGetValue(owner, out previous);
            if (!force && previous != null && now >= previous.PolledAt && now - previous.PolledAt < 1f) return;
            NetMessage message = Encode(owner);
            bool changed = previous == null || !Same(previous.Payload, message.Payload);
            if (previous == null) Last[owner] = previous = new Sent();
            previous.PolledAt = now;
            if (!force && !changed && now >= previous.SentAt && now - previous.SentAt < 5f) return;
            previous.Payload = message.Payload; previous.SentAt = now;
            session.SendTo(message);
        }

        private static bool Same(byte[] left, byte[] right)
        {
            if (left == null || left.Length != right.Length) return false;
            for (int i = 0; i < left.Length; i++) if (left[i] != right[i]) return false;
            return true;
        }

        public static bool Apply(byte[] payload)
        {
            if (NetPatches.WorldAuthority || payload == null) return false;
            try
            {
                var r = new NetReader(payload); string owner = r.Text();
                if (string.IsNullOrEmpty(owner) || owner != NetPatches.CurrentSeat) return false;
                bool enabled = r.Bool(); int level = r.U8(); float days = r.F32();
                int citizens = r.I32(), changes = r.I32();
                float coverage = r.F32(), fuel = r.F32(), wood = r.F32(), spoiled = r.F32();
                int checks = r.I32(), shortChecks = r.I32();
                var politics = new FactionProgress
                {
                    LastDay = r.I32(), LastDemandDay = r.I32(), DemandFaction = r.U8(), DemandExpiresOnDay = r.I32(),
                    Conceded = r.I32(), Refused = r.I32(), Suppressed = r.I32(), StrikeDays = r.I32()
                };
                int count = r.U8();
                if (count > 3) return false;
                var seen = new HashSet<int>();
                for (int i = 0; i < count; i++)
                {
                    var entry = new FactionProgressEntry { Faction = r.U8(), Loyalty = r.F32(), ComplianceUntilDay = r.I32() };
                    if (entry.Faction < 1 || entry.Faction > 3 || !seen.Add(entry.Faction)
                        || !Unit(entry.Loyalty) || entry.ComplianceUntilDay < 0) return false;
                    politics.Factions.Add(entry);
                }
                var settings = new FactionSection
                { WorkerFoodCost = r.F32(), SoldierAmmoCost = r.F32(), OldTimerFuelCost = r.F32(), SuppressComplianceDays = r.I32() };
                GameplayPresentation.ColonyView presentation;
                if (!GameplayPresentation.ReadColonyTail(r, settings, out presentation)
                    || r.HasMore() || level > 2 || !Nonnegative(days) || citizens < 0 || changes < 0
                    || !Unit(coverage) || !Nonnegative(fuel) || !Nonnegative(wood) || !Nonnegative(spoiled)
                    || checks < 0 || shortChecks < 0 || shortChecks > checks
                    || politics.LastDay < -1 || politics.LastDemandDay < -1 || politics.DemandFaction > 3
                    || politics.DemandExpiresOnDay < -1 || politics.Conceded < 0 || politics.Refused < 0
                    || politics.Suppressed < 0 || politics.StrikeDays < 0
                    || politics.DemandFaction != 0 && (politics.LastDemandDay < 0 || politics.DemandExpiresOnDay < politics.LastDemandDay
                        || !seen.Contains(politics.DemandFaction))
                    || !Nonnegative(settings.WorkerFoodCost) || !Nonnegative(settings.SoldierAmmoCost)
                    || !Nonnegative(settings.OldTimerFuelCost) || settings.SuppressComplianceDays < 0) return false;

                // Commit only after the entire packet passes validation.
                RationingState.ApplyRemote(owner, level, days, citizens, changes);
                LogisticsState.ApplyRemote(owner, coverage, fuel, wood, spoiled, checks, shortChecks);
                FactionControl.ApplyRemote(owner, politics);
                _remoteOwner = owner; _remoteFaction = politics; _remoteSettings = settings; _factionEnabled = enabled;
                GameplayPresentation.ApplyRemoteColony(owner, presentation);
                Present();
                return true;
            }
            catch (Exception e)
            { ModPackLog.VerboseInfo("gameplay state rejected: " + e.Message); return false; }
        }

        private static bool Nonnegative(float value)
        { return !float.IsNaN(value) && !float.IsInfinity(value) && value >= 0f; }
        private static bool Unit(float value) { return Nonnegative(value) && value <= 1f; }

        private static void Present()
        {
            string key = _factionEnabled && _remoteFaction != null && _remoteFaction.DemandFaction != 0
                && GameBridge.Day <= _remoteFaction.DemandExpiresOnDay
                ? _remoteOwner + "_" + _remoteFaction.DemandFaction + "_" + _remoteFaction.LastDemandDay : null;
            if (_displayed != key)
            { DecisionPanel.RemoveByIdPrefix(DecisionPrefix); _displayed = null; }
            if (key == null || key == _displayed || key == _submitted || key == _expired) return;
            int generation = _generation, issued = _remoteFaction.LastDemandDay;
            string owner = _remoteOwner; Faction faction = (Faction)_remoteFaction.DemandFaction;
            FactionSection settings = _remoteSettings;
            var card = new Decision
            {
                Id = DecisionPrefix + key, Title = FactionMath.FactionName(faction) + "提出诉求",
                Body = FactionControl.DemandBody(faction, LoyaltyOf(_remoteFaction, faction), settings,
                    GameBridge.Day, ComplianceOf(_remoteFaction, faction)), ExpiresOnDay = _remoteFaction.DemandExpiresOnDay,
                Hint = "答复由房主确认；逾期视为拒绝。",
                OnExpire = delegate { if (generation == _generation) { _expired = key; _displayed = null; } },
                OnCancel = delegate { if (generation == _generation) _displayed = null; }
            };
            string[] labels = { "让步", "拒绝", "压下" };
            string[] details =
            {
                "交付 " + FactionMath.DemandCost(faction, settings).ToString("0.##") + " "
                    + FactionMath.DemandResourceName(faction) + "，提高忠诚度。库存不足时视为拒绝。",
                "保留物资，忠诚度下降。",
                "暂保 " + settings.SuppressComplianceDays + " 天服从，忠诚度降幅更大。"
            };
            for (byte choice = 0; choice < 3; choice++)
            {
                byte answer = choice;
                card.Options.Add(new DecisionOption
                {
                    Label = labels[choice], Detail = details[choice], Resolve = delegate
                    {
                        if (generation != _generation || NetPatches.WorldAuthority || owner != NetPatches.CurrentSeat) return;
                        _displayed = null;
                        Func<byte, int, byte, bool> send = SubmitFaction;
                        if (send != null && send((byte)faction, issued, answer)) _submitted = key;
                    }
                });
            }
            _displayed = key; DecisionPanel.Push(card);
        }

        internal static void CommandResult(bool accepted)
        {
            if (accepted) return;
            _submitted = null;
            Present();
        }

        private static float LoyaltyOf(FactionProgress data, Faction faction)
        {
            foreach (FactionProgressEntry entry in data.Factions) if (entry.Faction == (int)faction) return entry.Loyalty;
            return 0f;
        }

        private static int ComplianceOf(FactionProgress data, Faction faction)
        {
            foreach (FactionProgressEntry entry in data.Factions) if (entry.Faction == (int)faction) return entry.ComplianceUntilDay;
            return 0;
        }

        public static NetMessage EncodePerson(string owner, string id) { return GameplayPresentation.EncodePerson(owner, id); }
        public static bool ApplyPerson(byte[] payload) { return GameplayPresentation.ApplyPerson(payload); }
    }
}
