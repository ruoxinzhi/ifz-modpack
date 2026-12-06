using System;
using System.Collections.Generic;

namespace IFZ.ModPack
{
    internal static class GameplayColonies
    {
        internal static string HostOwner { get { return NetBases.HostSeat ?? "p0"; } }
        internal static string LocalOwner
        { get { return NetPatches.WorldAuthority ? HostOwner : NetPatches.CurrentSeat ?? HostOwner; } }

        internal static string OwnerOf(object person)
        { return NetPopulation.OwnerOf(person) ?? HostOwner; }

        internal static Dictionary<string, int> Population()
        {
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (object person in GameBridge.PlayerCitizens())
            {
                if (GameBridge.CharacterTypeOf(person) != 0) continue;
                string owner = OwnerOf(person); int count;
                counts.TryGetValue(owner, out count); counts[owner] = count + 1;
            }
            return counts;
        }

        internal static List<string> Owners()
        {
            var owners = new HashSet<string>(Population().Keys, StringComparer.Ordinal) { HostOwner };
            foreach (NetBases.Base home in NetBases.All)
                if (home.Alive && !string.IsNullOrEmpty(home.Owner)) owners.Add(home.Owner);
            return new List<string>(owners);
        }

        internal static float Resource(string owner, string resource)
        {
            if (owner == HostOwner) return GameBridge.ResourceQuantity(resource);
            string keep = NetTreasury.CurrentOwner;
            try
            {
                NetTreasury.Enter(owner); float amount;
                return NetTreasury.TryGet(resource, out amount) ? amount : -1f;
            }
            finally { NetTreasury.Enter(keep); }
        }

        internal static bool Consume(string owner, string resource, float amount)
        {
            if (owner == HostOwner) return GameBridge.ConsumeResource(resource, amount);
            string keep = NetTreasury.CurrentOwner;
            try { NetTreasury.Enter(owner); return NetTreasury.TrySpend(resource, amount); }
            finally { NetTreasury.Enter(keep); }
        }
    }
}
