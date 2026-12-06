using System;
using System.Collections.Generic;

namespace IFZ.ModPack
{
    /// <summary>Private, ordered trade state. Lifetimes are relative to each recipient's clock.</summary>
    public static class NetTradeProtocol
    {
        private static List<NetTradeConsent.OfferSnapshot> _received = new List<NetTradeConsent.OfferSnapshot>();
        private static string _owner;

        public static NetMessage Encode(string owner, string notice = null)
        {
            if (string.IsNullOrEmpty(owner)) throw new InvalidOperationException("trade recipient missing");
            var offers = NetTradeConsent.SnapshotFor(owner);
            var writer = new NetWriter().U8((byte)offers.Count);
            foreach (var offer in offers)
                writer.Text(offer.Id).Text(offer.Owner).Text(offer.Target).Text(offer.GiveResource).F32(offer.GiveAmount)
                    .Text(offer.WantResource).F32(offer.WantAmount).I32(offer.Escort)
                    .F32(Math.Max(0f, Math.Min(NetTradeConsent.OfferLifetime, offer.ExpiresAt - UnityEngine.Time.unscaledTime)));
            writer.Text(notice ?? "");
            return new NetMessage(NetMsg.TradeState, writer.Build());
        }

        public static string Receive(NetMessage message, string owner)
        {
            try
            {
                if (message == null || message.Type != NetMsg.TradeState || string.IsNullOrEmpty(owner))
                    throw new InvalidOperationException("invalid trade state recipient");
                var reader = new NetReader(message.Payload); int count = reader.U8();
                if (count > NetTradeConsent.MaxPending) throw new InvalidOperationException("too many trade offers");
                var next = new List<NetTradeConsent.OfferSnapshot>(count);
                var ids = new HashSet<string>(StringComparer.Ordinal);
                for (int i = 0; i < count; i++)
                {
                    var offer = new NetTradeConsent.OfferSnapshot { Id = reader.Text(), Owner = reader.Text(), Target = reader.Text(),
                        GiveResource = reader.Text(), GiveAmount = reader.F32(), WantResource = reader.Text(),
                        WantAmount = reader.F32(), Escort = reader.I32() };
                    float remaining = reader.F32(); Guid id;
                    if (!Guid.TryParseExact(offer.Id, "N", out id) || !ids.Add(offer.Id)
                        || string.IsNullOrEmpty(offer.Owner) || offer.Owner.Length > 64
                        || string.IsNullOrEmpty(offer.Target) || offer.Target.Length > 64
                        || offer.Owner == offer.Target || (offer.Owner != owner && offer.Target != owner)
                        || !Resource(offer.GiveResource) || !Amount(offer.GiveAmount, false)
                        || !Amount(offer.WantAmount, true) || (offer.WantAmount == 0f ? !string.IsNullOrEmpty(offer.WantResource) : !Resource(offer.WantResource))
                        || offer.Escort < 0 || float.IsNaN(remaining) || float.IsInfinity(remaining)
                        || remaining < 0f || remaining > NetTradeConsent.OfferLifetime)
                        throw new InvalidOperationException("invalid trade offer");
                    offer.ExpiresAt = UnityEngine.Time.unscaledTime + remaining; next.Add(offer);
                }
                string notice = reader.Text();
                if (notice.Length > 1024 || reader.HasMore()) throw new InvalidOperationException("invalid trade feedback");
                _received = next; _owner = owner;
                return notice;
            }
            catch (InvalidOperationException) { throw; }
            catch (Exception error) { throw new InvalidOperationException("invalid trade state", error); }
        }

        private static bool Resource(string value)
        { return !string.IsNullOrEmpty(value) && value.Length <= 64 && value.StartsWith("res_", StringComparison.Ordinal); }
        private static bool Amount(float value, bool zero)
        { return !float.IsNaN(value) && !float.IsInfinity(value) && value <= NetTrade.MaxCargo && (zero ? value >= 0f : value > 0f); }

        public static List<NetTradeConsent.OfferSnapshot> Snapshot(string owner, bool hosting)
        {
            if (hosting) return string.IsNullOrEmpty(owner) ? new List<NetTradeConsent.OfferSnapshot>() : NetTradeConsent.SnapshotFor(owner);
            var result = new List<NetTradeConsent.OfferSnapshot>();
            if (owner != _owner) return result;
            foreach (var offer in _received)
                if (offer.ExpiresAt > UnityEngine.Time.unscaledTime)
                    result.Add(new NetTradeConsent.OfferSnapshot { Id = offer.Id, Owner = offer.Owner, Target = offer.Target,
                        GiveResource = offer.GiveResource, GiveAmount = offer.GiveAmount, WantResource = offer.WantResource,
                        WantAmount = offer.WantAmount, Escort = offer.Escort, ExpiresAt = offer.ExpiresAt });
            return result;
        }

        public static void Reset() { _received.Clear(); _owner = null; }
    }
}
