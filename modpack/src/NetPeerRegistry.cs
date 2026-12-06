using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace IFZ.ModPack
{
    /// <summary>One connected player seat.</summary>
    public sealed class NetPeer
    {
        /// <summary>Stable owner id ("p0", "p1", ...). Never reused while the seat exists.</summary>
        public string Owner;
        public string Name;
        /// <summary>
        /// Legacy migration hint. Never sufficient to restore a colony over the network.
        /// </summary>
        public string Key;
        public int AuthVersion;
        public string PublicKey;
        public string SteamId;
        public bool RecoverySource;
        public bool Active;
        public float JoinedAt;
        public int Drops;
    }

    /// <summary>
    /// The seat table for a multiplayer room. Replaces the host/guest pair with N seats.
    ///
    /// Why a cap: every extra player is a full colony simulation broadcast to every other
    /// player (see docs/MULTIPLAYER-SCALE.md). The cap is a documented product decision,
    /// not an implementation accident - raising it needs batched sampling first, or the
    /// host loses frames.
    ///
    /// Slots are stable: a player who drops keeps their owner id so their base and ledger
    /// still belong to them when they reconnect. A new player receives a fresh owner id.
    /// </summary>
    public static class NetPeerRegistry
    {
        /// <summary>Room admission cap, including the host: one host plus up to seven guests.</summary>
        public const int MaxPeers = 8;

        private static readonly List<NetPeer> Seats = new List<NetPeer>();
        // The accept loop runs on a background thread and asks whether the room is full
        // while the main thread seats and drops players. Every read and write of Seats
        // takes this lock; without it a List observed mid-Add throws and kills the
        // listener.
        private static readonly object Gate = new object();
        private static float _clock;
        private static int _nextSlot;
        public const int MaxHistoricalPeers = 16384;

        /// <summary>Snapshot: safe to enumerate from any thread.</summary>
        public static IReadOnlyList<NetPeer> Peers
        {
            get { lock (Gate) { return Seats.ToArray(); } }
        }

        public static int Count { get { lock (Gate) { return Seats.Count; } } }

        public static int ActiveCount
        {
            get
            {
                lock (Gate)
                {
                    int n = 0;
                    for (int i = 0; i < Seats.Count; i++) if (Seats[i].Active) n++;
                    return n;
                }
            }
        }

        public static bool Full { get { return ActiveCount >= MaxPeers; } }

        public static void Reset()
        {
            lock (Gate)
            {
                Seats.Clear();
                _clock = 0f;
                _nextSlot = 0;
            }
        }

        public static void DeactivateAll()
        {
            lock (Gate) { foreach (NetPeer peer in Seats) peer.Active = false; }
        }

        public static List<string> UnlinkedColonies()
        {
            lock (Gate)
            {
                var owners = new List<string>();
                HashSet<string> assets = null;
                foreach (NetPeer peer in Seats)
                    if (peer.Owner != "p0" && !peer.Active)
                    {
                        if (peer.RecoverySource)
                        {
                            if (assets == null) assets = NetCoop.RecoveryAssetOwners();
                            if (!assets.Contains(peer.Owner)) continue;
                        }
                        owners.Add(peer.Owner);
                    }
                return owners;
            }
        }

        /// <summary>Host-confirmed migration for saves that predate stable identities.</summary>
        public static string RestoreLegacyIdentity(string owner, string recipient)
        {
            lock (Gate)
            {
                NetPeer old = OfLocked(owner), current = OfLocked(recipient);
                if (old == null || owner == "p0" || old.Active || owner == recipient)
                    return "该殖民地正在使用或不可交还，请重新选择。";
                if (current == null || recipient == "p0" || !current.Active
                    || current.AuthVersion != 1 || !NetIdentity.IsPublicKey(current.PublicKey))
                    return "接收玩家已离房或身份不可用，请重新选择。";
                old.Key = ""; old.Name = current.Name;
                old.AuthVersion = 1; old.PublicKey = current.PublicKey; old.SteamId = current.SteamId;
                old.RecoverySource = false; current.RecoverySource = true;
                current.Key = current.PublicKey = current.SteamId = ""; current.AuthVersion = 0; current.Active = false;
                NetCoop.MarkDirty();
                return null;
            }
        }

        /// <summary>The native host colony remains p0; guest identities survive reopening.</summary>
        public static NetPeer StartHost(string name, string key)
        {
            lock (Gate)
            {
                foreach (NetPeer peer in Seats) peer.Active = false;
                NetPeer host = OfLocked("p0");
                if (host == null)
                {
                    host = new NetPeer { Owner = "p0" };
                    Seats.Insert(0, host);
                }
                host.Name = string.IsNullOrWhiteSpace(name) ? "房主" : NormalizeName(name);
                host.Key = key ?? ""; host.Active = true;
                _nextSlot = Math.Max(1, _nextSlot);
                NetCoop.MarkDirty();
                return host;
            }
        }

        /// <summary>Restore ownership history, never live connections from a save.</summary>
        public static void RestoreHistory(List<NetPeer> peers, IEnumerable<string> reservedOwners)
        {
            Reset();
            lock (Gate)
            {
                var owners = new HashSet<string>(StringComparer.Ordinal);
                var keys = new HashSet<string>(StringComparer.Ordinal);
                var publicKeys = new HashSet<string>(StringComparer.Ordinal);
                if (peers != null)
                    foreach (NetPeer peer in peers)
                    {
                        if (peer == null || ParseSlot(peer.Owner) < 0 || !owners.Add(peer.Owner)) continue;
                        if (Seats.Count >= MaxHistoricalPeers) throw new InvalidDataException("too many saved player identities");
                        string key = peer.Key ?? "";
                        if (key.Length > 0 && !keys.Add(key)) throw new InvalidDataException("duplicate saved player identity");
                        if (peer.AuthVersion != 0 && peer.AuthVersion != 1) throw new InvalidDataException("unsupported player identity version");
                        if (peer.AuthVersion == 1 && (!NetIdentity.IsPublicKey(peer.PublicKey) || !publicKeys.Add(peer.PublicKey)))
                            throw new InvalidDataException("invalid saved player authentication");
                        if (peer.AuthVersion == 0 && !string.IsNullOrEmpty(peer.PublicKey))
                            throw new InvalidDataException("invalid legacy player authentication");
                        Seats.Add(new NetPeer { Owner = peer.Owner, Name = NormalizeName(peer.Name), Key = key, Drops = peer.Drops,
                            AuthVersion = peer.AuthVersion, PublicKey = peer.PublicKey ?? "", SteamId = peer.SteamId ?? "",
                            RecoverySource = peer.RecoverySource });
                        _nextSlot = Math.Max(_nextSlot, ParseSlot(peer.Owner) + 1);
                    }
                // Old saves contain colony owners but no identity table. Reserve those
                // owners instead of handing their assets to the next stranger to join.
                if (reservedOwners != null)
                    foreach (string owner in reservedOwners)
                    {
                        int slot = ParseSlot(owner);
                        if (slot < 0 || !owners.Add(owner)) continue;
                        if (Seats.Count >= MaxHistoricalPeers) throw new InvalidDataException("too many saved colony owners");
                        Seats.Add(new NetPeer { Owner = owner, Name = "已保存殖民地", Key = "" });
                        _nextSlot = Math.Max(_nextSlot, slot + 1);
                    }
            }
        }

        /// <summary>Advance the join clock. Called from the host tick.</summary>
        public static void Tick(float dt)
        {
            if (dt <= 0f) return;      // F-008: never move backwards on a load
            _clock += dt;
        }

        /// <summary>
        /// Seat a new player. Returns null when the room is full. A rejoining name takes
        /// its old seat back rather than consuming a second one.
        /// </summary>
        public static NetPeer Join(string name)
        {
            lock (Gate)
            {
                return JoinLocked(name, null);
            }
        }

        /// <summary>
        /// Seat a player, reclaiming the old seat by identity rather than by name.
        /// </summary>
        public static NetPeer Join(string name, string key)
        {
            lock (Gate)
            {
                return JoinLocked(name, key);
            }
        }

        /// <summary>Only called after the session has verified possession of this public key.</summary>
        public static NetPeer JoinAuthenticated(string name, string legacyHint, string publicKey, string steamRemote)
        {
            if (!NetIdentity.IsPublicKey(publicKey)) return null;
            lock (Gate)
            {
                string clean = NormalizeName(name);
                foreach (NetPeer peer in Seats)
                    if (peer.AuthVersion == 1 && peer.PublicKey == publicKey)
                    {
                        if (peer.Owner == "p0" || !peer.Active && Full) return null;
                        if (!string.IsNullOrEmpty(steamRemote) && !string.IsNullOrEmpty(peer.SteamId) && peer.SteamId != steamRemote) return null;
                        peer.Active = true;
                        if (peer.Name != clean) { peer.Name = clean; NetCoop.MarkDirty(); }
                        return peer;
                    }
                // A real Steam transport can establish a legacy binding. A TCP payload
                // claiming the same public Steam id cannot take this branch. Existing
                // proved keys are changed only by the explicit host recovery action.
                if (!string.IsNullOrEmpty(steamRemote) && steamRemote == legacyHint)
                    foreach (NetPeer peer in Seats)
                        if (peer.Owner != "p0" && peer.AuthVersion == 0 && peer.Key == steamRemote)
                        {
                            if (!peer.Active && Full) return null;
                            peer.AuthVersion = 1; peer.PublicKey = publicKey; peer.SteamId = steamRemote;
                            peer.Active = true; peer.Name = clean; NetCoop.MarkDirty(); return peer;
                        }
                NetPeer created = CreateLocked(clean, "");
                if (created == null || created.Owner == "p0") return null;
                created.AuthVersion = 1; created.PublicKey = publicKey; created.SteamId = steamRemote ?? "";
                NetCoop.MarkDirty(); return created;
            }
        }

        private static NetPeer JoinLocked(string name, string key)
        {
            string clean = NormalizeName(name);
            string id = string.IsNullOrEmpty(key) ? "" : key.Trim();
            // 1. Same identity = same person: take the old seat back, even after a
            //    rename. This is the only path allowed to reclaim an occupied seat, so
            //    a newcomer who happens to share a name can never inherit a colony.
            if (id.Length > 0)
            {
                for (int i = 0; i < Seats.Count; i++)
                    if (Seats[i].Key == id)
                    {
                        if (!Seats[i].Active && Full) return null;
                        Seats[i].Active = true;
                        if (Seats[i].Name != clean) NetCoop.MarkDirty();
                        Seats[i].Name = clean;
                        return Seats[i];
                    }
            }
            // 2. Fallback for a peer that presented no identity at all: reuse an
            //    OFFLINE seat, by name, and only when that seat is ownerless too. An
            //    owned seat stays reserved for its owner even while they are away.
            if (id.Length == 0)
            {
                for (int i = 0; i < Seats.Count; i++)
                    if (!Seats[i].Active && Seats[i].Name == clean
                        && string.IsNullOrEmpty(Seats[i].Key))
                    {
                        if (Full) return null;
                        Seats[i].Active = true;
                        return Seats[i];
                    }
            }
            return CreateLocked(clean, id);
        }

        private static NetPeer CreateLocked(string clean, string id)
        {
            if (Full || Seats.Count >= MaxHistoricalPeers || _nextSlot == int.MaxValue) return null;
            int slot = _nextSlot++;
            NetPeer peer = new NetPeer
            {
                Owner = "p" + slot,
                Name = clean,
                Key = id,
                Active = true,
                JoinedAt = _clock
            };
            Seats.Add(peer);
            NetCoop.MarkDirty();
            ModPackLog.Info("peer joined: " + peer.Owner + " " + clean
                            + " (" + ActiveCount + "/" + MaxPeers + ")");
            return peer;
        }

        /// <summary>Mark a seat inactive. The owner id and everything it owns stay put.</summary>
        public static bool Leave(string owner)
        {
            lock (Gate)
            {
                return LeaveLocked(owner);
            }
        }

        private static bool LeaveLocked(string owner)
        {
            NetPeer peer = OfLocked(owner);
            if (peer == null || !peer.Active) return false;
            peer.Active = false;
            peer.Drops++;
            ModPackLog.Info("peer left: " + peer.Owner + " " + peer.Name
                            + " (" + ActiveCount + "/" + MaxPeers + ")");
            return true;
        }

        public static NetPeer Of(string owner)
        {
            lock (Gate) { return OfLocked(owner); }
        }

        private static NetPeer OfLocked(string owner)
        {
            if (string.IsNullOrEmpty(owner)) return null;
            for (int i = 0; i < Seats.Count; i++)
                if (Seats[i].Owner == owner) return Seats[i];
            return null;
        }

        public static NetPeer ByName(string name)
        {
            lock (Gate)
            {
                if (string.IsNullOrEmpty(name)) return null;
                for (int i = 0; i < Seats.Count; i++)
                    if (Seats[i].Name == name) return Seats[i];
                return null;
            }
        }

        /// <summary>The host always owns seat p0; hosts never count against the guest cap.</summary>
        public static NetPeer Host
        {
            get { lock (Gate) { return OfLocked("p0"); } }
        }

        /// <summary>Every active owner, host first.</summary>
        public static List<string> ActiveOwners()
        {
            lock (Gate)
            {
                List<string> list = new List<string>();
                for (int i = Seats.Count - 1; i >= 0; i--)
                    if (Seats[i].Active) list.Add(Seats[i].Owner);
                return list;
            }
        }

        /// <summary>
        /// Wire identity plus one, 0 meaning "no owner". Variable-width encoding keeps
        /// common rooms small without recycling offline owners after 255 visitors.
        /// </summary>
        public static uint SlotOf(string owner)
        {
            if (string.IsNullOrEmpty(owner)) return 0;
            lock (Gate)
            {
                for (int i = 0; i < Seats.Count; i++)
                    if (Seats[i].Owner == owner)
                    {
                        int slot = ParseSlot(Seats[i].Owner);
                        if (slot >= 0) return (uint)slot + 1;
                    }
            }
            return 0;
        }

        /// <summary>Owner for a wire identity; null for 0 or an unknown identity.</summary>
        public static string OwnerAtSlot(uint slot)
        {
            if (slot == 0) return null;
            string owner = "p" + (slot - 1);
            lock (Gate)
            {
                for (int i = 0; i < Seats.Count; i++)
                    if (Seats[i].Owner == owner) return owner;
            }
            return null;
        }

        private static int ParseSlot(string owner)
        {
            if (string.IsNullOrEmpty(owner) || owner.Length < 2) return -1;
            int n = 0;
            for (int i = 1; i < owner.Length; i++)
            {
                char c = owner[i];
                if (c < '0' || c > '9') return -1;
                if (n > (int.MaxValue - 1 - (c - '0')) / 10) return -1;
                n = n * 10 + (c - '0');
            }
            return n;
        }

        /// <summary>Display name for a seat, falling back to the raw owner id.</summary>
        internal static string NormalizeName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "玩家";
            string trimmed = name.Trim();
            int limit = Math.Min(trimmed.Length, 64);
            if (limit < trimmed.Length && char.IsHighSurrogate(trimmed[limit - 1])) limit--;
            var clean = new StringBuilder(limit);
            for (int i = 0; i < limit; i++)
            {
                char c = trimmed[i];
                if (char.IsControl(c))
                {
                    if (clean.Length > 0 && clean[clean.Length - 1] != ' ') clean.Append(' ');
                }
                else clean.Append(c);
            }
            string result = clean.ToString().Trim();
            return result.Length == 0 ? "玩家" : result;
        }

        /// <summary>Display name for a seat, falling back to the raw owner id.</summary>
        public static string NameOf(string owner)
        {
            return DisplayNameOf(owner, Of(owner));
        }

        /// <summary>Format a known seat without repeating the registry lookup.</summary>
        internal static string DisplayNameOf(string owner, NetPeer peer)
        {
            string name = peer == null || string.IsNullOrEmpty(peer.Name) ? (owner ?? "?") : peer.Name;
            if (string.IsNullOrEmpty(name)) return "?";

            // Player names arrive over the network and are displayed by TMP. Do not let
            // control characters create extra rows or angle-bracket tags alter the UI.
            StringBuilder safe = new StringBuilder(Math.Min(name.Length, 64));
            int limit = Math.Min(name.Length, 64);
            for (int i = 0; i < limit; i++)
            {
                char c = name[i];
                if (char.IsControl(c))
                {
                    if (safe.Length > 0 && safe[safe.Length - 1] != ' ') safe.Append(' ');
                    continue;
                }
                if (c == '<') safe.Append('＜');
                else if (c == '>') safe.Append('＞');
                else safe.Append(c);
            }
            string display = safe.ToString().Trim();
            return display.Length == 0 ? "玩家" : UiText.Clip(display, 24f);
        }

        /// <summary>Copy of the table for the wire (host side).</summary>
        public static List<NetPeer> Snapshot()
        {
            List<NetPeer> list = new List<NetPeer>();
            lock (Gate)
            {
                for (int i = 0; i < Seats.Count; i++)
                    list.Add(new NetPeer
                    {
                        Owner = Seats[i].Owner,
                        Name = Seats[i].Name,
                        Key = Seats[i].Key,
                        AuthVersion = Seats[i].AuthVersion,
                        PublicKey = Seats[i].PublicKey,
                        SteamId = Seats[i].SteamId,
                        RecoverySource = Seats[i].RecoverySource,
                        Active = Seats[i].Active,
                        JoinedAt = Seats[i].JoinedAt,
                        Drops = Seats[i].Drops
                    });
            }
            return list;
        }

        /// <summary>
        /// Install the host's table on a guest. The guest never seats anybody itself, so its
        /// local table is a mirror: without it a guest cannot name other players, cannot
        /// tell whose squad is whose, and cannot express a truce with a third seat.
        /// </summary>
        public static void ApplyRoster(List<NetPeer> peers)
        {
            if (peers == null) return;
            lock (Gate)
            {
                Seats.Clear();
                _nextSlot = 0;
                for (int i = 0; i < peers.Count; i++)
                {
                    NetPeer p = peers[i];
                    if (p == null || string.IsNullOrEmpty(p.Owner)) continue;
                    Seats.Add(p);
                    int slot = ParseSlot(p.Owner);
                    if (slot >= 0) _nextSlot = Math.Max(_nextSlot, slot + 1);
                }
            }
        }

        /// <summary>One line for the HUD / self-check: who is in the room.</summary>
        public static string Line()
        {
            lock (Gate)
            {
                if (Seats.Count == 0) return "无玩家";
                string s = "";
                int active = 0;
                for (int i = 0; i < Seats.Count; i++)
                {
                    if (i > 0) s += " · ";
                    s += Seats[i].Name + (Seats[i].Active ? "" : "(离线)");
                    if (Seats[i].Active) active++;
                }
                return s + " " + active + "/" + MaxPeers;
            }
        }
    }
}
