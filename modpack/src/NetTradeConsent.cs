using System;
using System.Collections.Generic;

namespace IFZ.ModPack
{
    /// <summary>Host-owned, temporary trade offers. No inventory or squad is reserved until acceptance.</summary>
    public static class NetTradeConsent
    {
        public const float OfferLifetime = 60f;
        public const int MaxPending = 32;
        public const int MaxPendingPerOwner = 4;
        public enum Decision : byte { Accept = 1, Reject = 2, Cancel = 3 }

        public sealed class OfferSnapshot
        {
            public string Id, Owner, Target, GiveResource, WantResource;
            public float GiveAmount, WantAmount, ExpiresAt;
            public int Escort;
        }

        internal sealed class Terms
        {
            internal readonly string Id, Owner, Target, GiveResource, WantResource;
            internal readonly float GiveAmount, WantAmount, ExpiresAt;
            internal readonly int Escort;
            internal Terms(string owner, string target, string giveResource, float giveAmount,
                           string wantResource, float wantAmount, int escort, float expiresAt)
            {
                Id = Guid.NewGuid().ToString("N"); Owner = owner; Target = target;
                GiveResource = giveResource; GiveAmount = giveAmount;
                WantResource = wantResource; WantAmount = wantAmount; Escort = escort; ExpiresAt = expiresAt;
            }
            internal OfferSnapshot Copy()
            {
                return new OfferSnapshot { Id = Id, Owner = Owner, Target = Target, GiveResource = GiveResource,
                    GiveAmount = GiveAmount, WantResource = WantResource, WantAmount = WantAmount,
                    Escort = Escort, ExpiresAt = ExpiresAt };
            }
        }

        private static readonly Dictionary<string, Terms> Pending = new Dictionary<string, Terms>(StringComparer.Ordinal);
        private static float _clock;
        private static int _generation;
        public static Func<string, bool> IsReady;
        public static Action OnChanged;
        public static int PendingCount { get { return Pending.Count; } }
        public static List<OfferSnapshot> All { get { return SnapshotFor(null); } }

        internal static bool Ready(string owner)
        {
            NetPeer peer = NetPeerRegistry.Of(owner);
            return peer != null && peer.Active && IsReady != null && IsReady(owner);
        }

        public static List<OfferSnapshot> SnapshotFor(string owner)
        {
            var result = new List<OfferSnapshot>();
            foreach (Terms offer in Pending.Values)
                if (owner == null || offer.Owner == owner || offer.Target == owner) result.Add(offer.Copy());
            result.Sort((a, b) => StringComparer.Ordinal.Compare(a.Id, b.Id));
            return result;
        }

        public static string Request(string owner, string target, string giveResource, float giveAmount,
                                     string wantResource, float wantAmount, int escort, out string offerId)
        {
            offerId = null;
            Tick(UnityEngine.Time.unscaledTime);
            if (!Ready(owner) || !Ready(target)) return "双方都需要在线并完成世界同步";
            string error = NetTrade.ValidateTerms(owner, target, giveResource, giveAmount, wantResource, wantAmount, escort);
            if (error != null) return error;
            int outgoing = 0;
            foreach (Terms offer in Pending.Values)
                if (offer.Owner == owner)
                {
                    outgoing++;
                    if (offer.Target == target) return "已向该玩家提出贸易，请等待答复或先取消";
                }
            if (Pending.Count >= MaxPending || outgoing >= MaxPendingPerOwner) return "待确认贸易已满，请先处理已有提案";
            var terms = new Terms(owner, target, NetTreasury.CanonicalId(giveResource), giveAmount,
                NetTreasury.CanonicalId(wantResource) ?? "", wantAmount, escort, _clock + OfferLifetime);
            Pending.Add(terms.Id, terms); offerId = terms.Id; Changed();
            return null;
        }

        public static string Decide(string owner, string offerId, Decision decision)
        {
            Tick(UnityEngine.Time.unscaledTime);
            Terms offer;
            if (offerId == null || !Pending.TryGetValue(offerId, out offer)) return "贸易提案已失效，请重新提出";
            if (decision != Decision.Accept && decision != Decision.Reject && decision != Decision.Cancel) return "贸易决定无效";
            if (decision == Decision.Cancel ? owner != offer.Owner : owner != offer.Target) return "只有提案对应的玩家能作出此决定";
            if (!Ready(owner)) return "玩家尚未完成世界同步";
            Pending.Remove(offerId);
            if (decision != Decision.Accept) { Changed(); return null; }
            int generation = _generation;
            string result;
            try { result = NetTrade.DispatchAccepted(offer); }
            finally { if (generation == _generation) Changed(); }
            return result;
        }

        public static void Tick(float now)
        {
            if (float.IsNaN(now) || float.IsInfinity(now) || now < 0f) return;
            if (now < _clock) { Reset(); }
            _clock = now;
            List<string> remove = null;
            foreach (Terms offer in Pending.Values)
                if (now >= offer.ExpiresAt || !Ready(offer.Owner) || !Ready(offer.Target))
                { if (remove == null) remove = new List<string>(); remove.Add(offer.Id); }
            if (remove != null) foreach (string id in remove) Pending.Remove(id);
            NetTrade.InvalidateUnavailableConsent();
            if (remove != null) Changed();
        }

        public static void Disconnect(string owner)
        {
            List<string> remove = null;
            foreach (Terms offer in Pending.Values)
                if (offer.Owner == owner || offer.Target == owner)
                { if (remove == null) remove = new List<string>(); remove.Add(offer.Id); }
            if (remove != null) foreach (string id in remove) Pending.Remove(id);
            NetTrade.InvalidateConsent(owner);
            if (remove != null) Changed();
        }

        /// <summary>New transport/world boundary; callbacks remain wired until the owner unhooks them.</summary>
        public static void Reset()
        {
            bool changed = Pending.Count > 0; Pending.Clear(); _generation++; _clock = UnityEngine.Time.unscaledTime;
            NetTrade.InvalidateConsent(null);
            if (changed) Changed();
        }

        private static void Changed()
        {
            Action action = OnChanged;
            if (action == null) return;
            try { action(); }
            catch (Exception error) { ModPackLog.Warn("trade proposal update: " + error.Message); }
        }
    }
}
