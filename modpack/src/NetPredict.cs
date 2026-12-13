using System;
using System.Collections.Generic;

namespace IFZ.ModPack
{
    /// <summary>
    /// Instant feedback for the guest's own orders.
    ///
    /// Today the guest asks the host to build something and waits for the round trip;
    /// until the answer arrives nothing happens on its screen, which reads as "the
    /// click did nothing". So the guest puts a local site down immediately, then the
    /// host's confirmation is adopted onto that same site instead of creating a second
    /// one. If the host refuses (or the answer never comes), the local site is removed.
    ///
    /// This is presentation only: the real building, its cost and its progress still
    /// live on the host (R1/R3). The pending site is a native construction site with
    /// the same blueprint, so what the player sees is the real thing, just early.
    /// </summary>
    public static class NetPredict
    {
        public sealed class Pending
        {
            public string DraftId;
            public float X, Z;
            public int Handle;
            public float Age;
            public bool Confirmed;
            public ushort Request;
            public bool RequestBound;
        }

        /// <summary>How far the host's site may land from our guess and still be "ours".</summary>
        public static float MatchRadius = 8f;

        /// <summary>Give up on an unconfirmed guess after this long (seconds).</summary>
        public static float ExpireAfter = 12f;

        private static readonly List<Pending> Waiting = new List<Pending>();
        private static string _why = "off";

        /// <summary>Diagnostics: guesses placed, adopted, expired.</summary>
        public static int Placed { get; private set; }
        public static int AdoptedCount { get; private set; }
        public static int Expired { get; private set; }
        /// <summary>Messages that were not a site creation and were ignored.</summary>
        public static int Ignored { get; private set; }

        public static int PendingCount { get { return Waiting.Count; } }
        public static string Unavailable { get { return _why; } }

        public static void Reset()
        {
            foreach (Pending pending in Waiting) NetBuild.DropReplica(pending.Handle);
            Waiting.Clear();
            Placed = AdoptedCount = Expired = Ignored = 0;
            _why = "off";
        }

        /// <summary>
        /// Show the order at once. Returns the local handle, or 0 when we cannot
        /// (no world yet) - never a fake handle.
        /// </summary>
        public static int Guess(string draftId, float x, float z)
        {
            if (string.IsNullOrEmpty(draftId)) return 0;
            int handle = NetBuild.SpawnReplica(draftId, x, z);
            if (handle == 0) { _why = "no local site"; return 0; }
            Waiting.Add(new Pending
            {
                DraftId = draftId,
                X = x,
                Z = z,
                Handle = handle,
                Age = 0f
            });
            Placed++;
            _why = "";
            return handle;
        }

        /// <summary>
        /// Remember a local site we did not create through Guess - the guest's own
        /// native placement (NetNative) already put a real structure in the world, so
        /// all that is left is to wait for the host's confirmation of that same site.
        /// </summary>
        public static void Remember(string draftId, float x, float z, int handle)
        {
            if (string.IsNullOrEmpty(draftId) || handle == 0) return;
            Waiting.Add(new Pending
            {
                DraftId = draftId,
                X = x,
                Z = z,
                Handle = handle,
                Age = 0f
            });
            Placed++;
            _why = "";
        }

        /// <summary>Associate a command with the exact native preview created on this click.</summary>
        public static bool BindRequest(ushort request, int handle)
        {
            if (handle == 0) return false;
            Pending pending = null;
            for (int i = 0; i < Waiting.Count; i++)
            {
                Pending item = Waiting[i];
                if (item.RequestBound && item.Request == request && item.Handle != handle) return false;
                if (item.Handle == handle) pending = item;
            }
            if (pending == null) return false;
            pending.Request = request;
            pending.RequestBound = true;
            return true;
        }

        /// <summary>The command ACK supplies the host identity; nearby players cannot confirm this preview.</summary>
        public static void OnResult(ushort request, bool ok, string buildingKey)
        {
            for (int i = 0; i < Waiting.Count; i++)
            {
                Pending pending = Waiting[i];
                if (!pending.RequestBound || pending.Request != request) continue;
                if (!ok)
                {
                    NetBuild.DropReplica(pending.Handle);
                    Waiting.RemoveAt(i);
                    _why = "order refused";
                    return;
                }
                // Older hosts do not return a stable key. Keep the preview pending
                // until timeout; proximity cannot prove which player's command succeeded.
                if (string.IsNullOrEmpty(buildingKey)) return;
                int authoritative = NetBuild.KeyedHandle(buildingKey);
                if (authoritative != 0 && authoritative != pending.Handle)
                    NetBuild.DropReplica(pending.Handle);
                else NetBuild.MapKey(buildingKey, pending.Handle);
                Waiting.RemoveAt(i);
                pending.Confirmed = true;
                AdoptedCount++;
                _why = "";
                return;
            }
        }

        /// <summary>
        /// The host confirmed a site. If it is the one we already drew, adopt it:
        /// bind the host's id to our handle so later progress/complete land on it.
        /// </summary>
        public static bool Adopt(BuildingOp op)
        {
            if (op == null || op.Op != BuildingOp.OpCreate)
            {
                Ignored++;
                return false;
            }
            if (string.IsNullOrEmpty(op.Key)) return false;
            int index = FindMatch(Waiting, op.DraftId, op.X, op.Z, MatchRadius);
            if (index < 0) return false;
            Pending pending = Waiting[index];
            Waiting.RemoveAt(index);
            pending.Confirmed = true;
            NetBuild.MapKey(op.Key, pending.Handle);
            AdoptedCount++;
            return true;
        }

        /// <summary>Drop guesses the host never confirmed, and age the rest.</summary>
        public static void Tick(float dt)
        {
            if (Waiting.Count == 0) return;
            for (int i = Waiting.Count - 1; i >= 0; i--)
            {
                Pending pending = Waiting[i];
                pending.Age += dt;
                if (pending.Age < ExpireAfter) continue;
                NetBuild.DropReplica(pending.Handle);
                Waiting.RemoveAt(i);
                Expired++;
                ModPackLog.Warn("order not confirmed, dropped the local site: " + pending.DraftId);
            }
        }

        /// <summary>
        /// Which waiting guess this confirmed site belongs to. Pure: same blueprint and
        /// within <paramref name="radius"/>, nearest wins.
        /// </summary>
        public static int FindMatch(List<Pending> waiting, string draftId, float x, float z,
                                    float radius)
        {
            if (waiting == null || waiting.Count == 0 || string.IsNullOrEmpty(draftId)) return -1;
            float limit = radius * radius;
            int best = -1;
            float bestDistance = limit;
            for (int i = 0; i < waiting.Count; i++)
            {
                Pending p = waiting[i];
                if (p == null || p.Confirmed || p.RequestBound) continue;
                if (!string.Equals(p.DraftId, draftId, StringComparison.Ordinal)) continue;
                float dx = p.X - x;
                float dz = p.Z - z;
                float distance = dx * dx + dz * dz;
                if (distance > bestDistance) continue;
                bestDistance = distance;
                best = i;
            }
            return best;
        }

        public static string Line()
        {
            if (Waiting.Count == 0) return "";
            return "待确认 " + Waiting.Count + " 处";
        }
    }
}
