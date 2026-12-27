using System;
using System.Collections.Generic;

namespace IFZ.ModPack
{
    /// <summary>
    /// The room's live connections. Replaces the single <c>_session</c> field as the thing
    /// the host broadcasts through.
    ///
    /// Why this is safe to introduce under a working 1v1 build: broadcasting to "every
    /// guest" is the same operation as sending to "the guest" when there is exactly one.
    /// The old single-session field stays as the primary entry so every existing path keeps
    /// its behaviour; NetRoom adds the other seats beside it.
    ///
    /// Ownership: each guest connection carries the seat id from NetPeerRegistry, so a
    /// command arriving on a socket can be attributed to the colony that sent it instead
    /// of "the guest".
    /// </summary>
    public static class NetRoom
    {
        public sealed class Entry
        {
            public string Owner;
            public NetSession Session;
            public float JoinedAt;
        }

        private static readonly List<Entry> Guests = new List<Entry>();
        private static readonly object Gate = new object();

        public static int Count { get { lock (Gate) { return Guests.Count; } } }

        /// <summary>Snapshot for iteration; safe against a concurrent join/leave.</summary>
        public static List<Entry> Snapshot
        {
            get { lock (Gate) { return new List<Entry>(Guests); } }
        }

        public static List<string> Owners
        {
            get
            {
                lock (Gate)
                {
                    List<string> list = new List<string>();
                    for (int i = 0; i < Guests.Count; i++) list.Add(Guests[i].Owner);
                    return list;
                }
            }
        }

        /// <summary>Add or replace a guest connection. Same owner replaces in place.</summary>
        public static void Add(string owner, NetSession session)
        {
            if (string.IsNullOrEmpty(owner) || session == null) return;
            lock (Gate)
            {
                for (int i = 0; i < Guests.Count; i++)
                    if (Guests[i].Owner == owner)
                    {
                        Guests[i].Session = session;
                        Guests[i].JoinedAt = 0f;
                        return;
                    }
                Guests.Add(new Entry { Owner = owner, Session = session });
            }
            ModPackLog.Info("room: guest connection added for " + owner
                            + " (" + Count + " guests)");
        }

        public static void Remove(string owner)
        {
            if (string.IsNullOrEmpty(owner)) return;
            lock (Gate)
            {
                for (int i = 0; i < Guests.Count; i++)
                    if (Guests[i].Owner == owner)
                    {
                        Guests.RemoveAt(i);
                        break;
                    }
            }
        }

        public static NetSession SessionOf(string owner)
        {
            if (string.IsNullOrEmpty(owner)) return null;
            lock (Gate)
            {
                for (int i = 0; i < Guests.Count; i++)
                    if (Guests[i].Owner == owner) return Guests[i].Session;
                return null;
            }
        }

        public static string OwnerOf(NetSession session)
        {
            if (session == null) return null;
            lock (Gate)
            {
                for (int i = 0; i < Guests.Count; i++)
                    if (ReferenceEquals(Guests[i].Session, session)) return Guests[i].Owner;
                return null;
            }
        }

        /// <summary>
        /// Send one already-encoded message to every guest. Identical to "send to the guest"
        /// in a 1v1 room, which is why the existing paths can switch to it without a change
        /// in behaviour.
        /// </summary>
        public static void Broadcast(NetMessage msg)
        {
            if (msg == null) return;
            List<Entry> list = Snapshot;
            // Only the decoded input can be shared. Visibility, missing definitions
            // and the reliability decision are private to each session.
            var units = msg.Type == NetMsg.Units ? new NetVision.UnitBroadcast(msg) : null;
            for (int i = 0; i < list.Count; i++)
            {
                try
                {
                    if (units == null) list[i].Session.SendTo(msg);
                    else list[i].Session.SendUnits(units);
                }
                catch (Exception e) { ModPackLog.Warn("broadcast to " + list[i].Owner + ": " + e.Message); }
            }
        }

        /// <summary>Send to one owner. Returns false when that seat has no live connection.</summary>
        public static bool SendTo(string owner, NetMessage msg)
        {
            if (msg == null) return false;
            NetSession s = SessionOf(owner);
            if (s == null) return false;
            try { s.SendTo(msg); return true; }
            catch (Exception e)
            {
                ModPackLog.Warn("send to " + owner + ": " + e.Message);
                return false;
            }
        }

        /// <summary>
        /// Host: forward a command to the owner that should execute it. Today only the host
        /// executes; this exists so a future authoritative-guest path has one place to go.
        /// </summary>
        public static bool Forward(string owner, NetMessage msg)
        {
            return SendTo(owner, msg);
        }

        public static void Reset()
        {
            lock (Gate) { Guests.Clear(); }
        }

        /// <summary>One line for the HUD / self-check.</summary>
        public static string Line()
        {
            List<Entry> list = Snapshot;
            if (list.Count == 0) return "无客机连接";
            string s = "";
            for (int i = 0; i < list.Count; i++)
            {
                if (i > 0) s += " · ";
                float rtt = list[i].Session == null ? -1f : list[i].Session.RttMs;
                s += list[i].Owner + (rtt < 0f ? "(连接中)" : " " + rtt.ToString("0") + "ms");
            }
            return s;
        }
    }
}
