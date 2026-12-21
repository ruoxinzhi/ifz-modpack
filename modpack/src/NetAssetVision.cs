using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace IFZ.ModPack
{
    internal static class NetAssetVision
    {
        private const int PerPeerBudget = 128, MaximumRevocations = 128;
        private const byte Withdraw = 1, Begin = 2, End = 3;
        private const BindingFlags Instance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

        internal sealed class Entry
        {
            public byte Channel;
            public string Key, Owner;
            public int Generation, Revision;
            public bool Terminal;
            public Vector3[] Positions;
            public NetMessage Message;
            internal int Index;
        }
        private struct Id : IEquatable<Id>
        {
            internal byte Channel;
            internal string Key;
            internal Id(byte channel, string key) { Channel = channel; Key = key; }
            public bool Equals(Id other) { return Channel == other.Channel && Key == other.Key; }
            public override bool Equals(object value) { return value is Id && Equals((Id)value); }
            public override int GetHashCode() { return (Key == null ? 0 : Key.GetHashCode()) * 397 ^ Channel; }
        }
        private sealed class Peer
        {
            internal NetSession Session;
            internal int Cursor;
            internal readonly HashSet<Id> Known = new HashSet<Id>();
            internal readonly HashSet<Id> Visible = new HashSet<Id>();
            internal readonly HashSet<Id> Withdrawals = new HashSet<Id>();
        }

        private static readonly Dictionary<Id, Entry> Latest = new Dictionary<Id, Entry>();
        private static readonly List<Id> Order = new List<Id>();
        private static readonly Dictionary<string, Peer> Peers = new Dictionary<string, Peer>(StringComparer.Ordinal);
        private static readonly Vector3[] NoPositions = new Vector3[0];
        private static float _nextTick;

        internal static bool VehicleVisibleToPeer(string key)
        {
            var id = new Id(NetMsg.VehicleState, key);
            foreach (Peer peer in Peers.Values)
                if (peer.Visible.Contains(id)) return true;
            return false;
        }

        private static Peer For(string owner)
        {
            NetSession session = NetRoom.SessionOf(owner);
            Peer peer;
            if (!Peers.TryGetValue(owner, out peer) || !ReferenceEquals(peer.Session, session))
                Peers[owner] = peer = new Peer { Session = session };
            return peer;
        }
        private static bool Shared(string observer, string owner)
        { return !string.IsNullOrEmpty(owner) && (observer == owner || NetPact.AreAllied(observer, owner)); }
        private static bool Visible(string observer, Entry entry)
        {
            if (Shared(observer, entry.Owner)) return true;
            if (entry.Channel == NetMsg.ConstructionState) return NetVision.CanSeeStructure(observer, entry.Key);
            foreach (Vector3 position in entry.Positions ?? NoPositions)
                if (NetVision.CanSee(observer, position.x, position.z)) return true;
            return false;
        }
        private static bool Exists(Id id)
        {
            if (id.Channel == NetMsg.ConstructionState) return NetConstructionOrders.VisionExists(id.Key);
            if (id.Channel == NetMsg.VehicleState) return NetVehicleRepairs.VisionExists(id.Key);
            return NetAreaWorks.VisionExists(id.Key);
        }
        private static void Remove(Id id)
        {
            Entry entry;
            if (!Latest.TryGetValue(id, out entry)) return;
            int last = Order.Count - 1;
            if (entry.Index != last)
            {
                Id moved = Order[last]; Order[entry.Index] = moved; Latest[moved].Index = entry.Index;
            }
            Order.RemoveAt(last); Latest.Remove(id);
        }
        private static bool Older(Entry incoming, Entry current)
        {
            return incoming.Generation > 0 && current.Generation > 0
                && (incoming.Generation < current.Generation || incoming.Generation == current.Generation
                    && incoming.Revision > 0 && current.Revision > incoming.Revision);
        }
        private static bool Include(string owner, Peer peer, Entry entry)
        {
            var id = new Id(entry.Channel, entry.Key);
            Entry previous;
            bool exists = Latest.TryGetValue(id, out previous);
            if (exists && Older(entry, previous)) return false;
            if (entry.Terminal)
            {
                Remove(id);
                bool known = peer.Known.Remove(id);
                peer.Visible.Remove(id); peer.Withdrawals.Remove(id);
                return known;
            }
            // A slow baseline can follow a real terminal with an older live
            // snapshot. Only the authoritative module can attest it still exists.
            if (!Exists(id)) return false;
            entry.Index = exists ? previous.Index : Order.Count;
            if (!exists) Order.Add(id);
            Latest[id] = entry;
            if (Visible(owner, entry))
            { peer.Known.Add(id); peer.Visible.Add(id); peer.Withdrawals.Remove(id); return true; }
            if (peer.Visible.Remove(id)) peer.Withdrawals.Add(id);
            return false;
        }

        public static NetMessage FilterFor(string owner, NetMessage message)
        {
            if (message == null) return null;
            byte channel = message.Type;
            if (channel != NetMsg.AreaWorkState && channel != NetMsg.VehicleState && channel != NetMsg.ConstructionState)
                return message;
            if (string.IsNullOrEmpty(owner)) return null;
            Peer peer = For(owner);
            if (message.Payload != null && message.Payload.Length == 1)
            {
                byte marker = message.Payload[0];
                bool begin = channel == NetMsg.AreaWorkState ? marker == 3 : marker == 0;
                bool end = channel == NetMsg.AreaWorkState ? marker == 4 : marker == 2;
                if (begin || end)
                {
                    if (begin)
                    {
                        peer.Visible.RemoveWhere(id => id.Channel == channel);
                        peer.Withdrawals.RemoveWhere(id => id.Channel == channel);
                    }
                    return new NetMessage(NetMsg.AssetSight, new NetWriter().U8(begin ? Begin : End).U8(channel).Build());
                }
            }
            Func<Entry, bool> include = entry => Include(owner, peer, entry);
            if (channel == NetMsg.AreaWorkState) return NetAreaWorks.FilterVision(message, include);
            if (channel == NetMsg.VehicleState) return NetVehicleRepairs.FilterVision(message, include);
            return NetConstructionOrders.FilterVision(message, include);
        }

        public static void Tick()
        {
            if (!NetVision.Active || Time.unscaledTime < _nextTick) return;
            _nextTick = Time.unscaledTime + .1f;
            var connected = new HashSet<string>(StringComparer.Ordinal);
            foreach (NetRoom.Entry connection in NetRoom.Snapshot)
            {
                NetSession session = connection.Session;
                if (session == null || !session.Active) continue;
                string owner = connection.Owner; connected.Add(owner);
                Peer peer = For(owner);
                if (!session.WorldSynchronized) continue;
                int budget = Math.Min(PerPeerBudget, Order.Count);
                while (budget-- > 0 && Order.Count > 0)
                {
                    if (peer.Cursor >= Order.Count) peer.Cursor = 0;
                    Id id = Order[peer.Cursor++]; Entry entry = Latest[id];
                    if (!Exists(id))
                    {
                        Remove(id);
                        foreach (Peer known in Peers.Values)
                        { if (known.Visible.Remove(id)) known.Withdrawals.Add(id); }
                        continue;
                    }
                    if (Visible(owner, entry))
                    {
                        peer.Withdrawals.Remove(id);
                        if (!peer.Visible.Contains(id)) session.SendTo(entry.Message);
                    }
                    else if (peer.Visible.Remove(id)) peer.Withdrawals.Add(id);
                }
                Flush(session, peer);
            }
            var left = new List<string>();
            foreach (string owner in Peers.Keys) if (!connected.Contains(owner)) left.Add(owner);
            foreach (string owner in left) Peers.Remove(owner);
        }
        private static void Flush(NetSession session, Peer peer)
        {
            if (peer.Withdrawals.Count == 0) return;
            var ids = new List<Id>();
            foreach (Id id in peer.Withdrawals) { ids.Add(id); if (ids.Count == MaximumRevocations) break; }
            var writer = new NetWriter().U8(Withdraw).U16((ushort)ids.Count);
            foreach (Id id in ids) writer.U8(id.Channel).Text(id.Key);
            session.SendTo(new NetMessage(NetMsg.AssetSight, writer.Build()));
            foreach (Id id in ids) peer.Withdrawals.Remove(id);
        }
        private static void Channel(byte value)
        {
            if (value != NetMsg.AreaWorkState && value != NetMsg.VehicleState && value != NetMsg.ConstructionState)
                throw new InvalidOperationException("Unknown asset visibility channel");
        }
        private static void Hide(Id id)
        {
            if (id.Channel == NetMsg.AreaWorkState) NetAreaWorks.HideForVision(id.Key);
            else if (id.Channel == NetMsg.VehicleState) NetVehicleRepairs.HideForVision(id.Key);
            else NetConstructionOrders.HideForVision(id.Key);
        }
        public static void ReceiveSight(NetMessage message)
        {
            if (message == null || message.Type != NetMsg.AssetSight) return;
            var reader = new NetReader(message.Payload); byte action = reader.U8();
            if (action == Withdraw)
            {
                int count = reader.U16();
                if (count == 0 || count > MaximumRevocations) throw new InvalidOperationException("Invalid asset visibility batch");
                var ids = new List<Id>(); var seen = new HashSet<Id>();
                for (int i = 0; i < count; i++)
                {
                    byte channel = reader.U8(); Channel(channel); string key = reader.Text();
                    var id = new Id(channel, key);
                    if (string.IsNullOrEmpty(key) || key.Length > 512 || !seen.Add(id))
                        throw new InvalidOperationException("Invalid asset visibility identity");
                    ids.Add(id);
                }
                if (reader.HasMore()) throw new InvalidOperationException("Asset visibility batch has trailing data");
                foreach (Id id in ids) Hide(id);
                return;
            }
            if (action != Begin && action != End) throw new InvalidOperationException("Unknown asset visibility action");
            byte scoped = reader.U8(); Channel(scoped);
            if (reader.HasMore()) throw new InvalidOperationException("Asset visibility marker has trailing data");
            if (scoped == NetMsg.AreaWorkState)
            { if (action == Begin) NetAreaWorks.BeginVisionBaseline(); else NetAreaWorks.EndVisionBaseline(); }
            else if (scoped == NetMsg.VehicleState)
            { if (action == Begin) NetVehicleRepairs.BeginVisionBaseline(); else NetVehicleRepairs.EndVisionBaseline(); }
            else
            { if (action == Begin) NetConstructionOrders.BeginVisionBaseline(); else NetConstructionOrders.EndVisionBaseline(); }
        }

        internal static void ClosePanels(object controller, object subject, object work)
        {
            if (controller == null) return;
            foreach (string slot in new[] { "CurrentDisplayedPanel", "CurrentSecondDisplayedPanel" })
            {
                object panel = GameBridge.Member(controller, slot); if (panel == null) continue;
                bool matches = false;
                foreach (string member in new[] { "Structure", "WorkBase", "_areaWork", "_displayedWork", "_work", "_vehicle", "_displayedVehicle" })
                {
                    object value = GameBridge.Member(panel, member);
                    if (value != null && (ReferenceEquals(value, subject) || ReferenceEquals(value, work))) { matches = true; break; }
                }
                if (!matches)
                {
                    MethodInfo get = Method(panel, "GetCurrentVehicle", 0);
                    matches = get != null && subject != null && ReferenceEquals(get.Invoke(panel, null), subject);
                }
                if (!matches) continue;
                MethodInfo close = Method(panel, "ClosePanel", 0);
                if (close == null) throw new MissingMethodException("SpecificPanelInfo.ClosePanel");
                // Closing through the controller's primary path also closes its
                // unrelated secondary panel. The panel owns its exact slot.
                close.Invoke(panel, null);
                if (ReferenceEquals(GameBridge.Member(controller, slot), panel))
                {
                    MethodInfo clear = Method(controller, "ClearCurrentPanel", 1);
                    if (clear == null) throw new MissingMethodException("InfoPanelController.ClearCurrentPanel");
                    clear.Invoke(controller, new object[] { slot == "CurrentSecondDisplayedPanel" });
                }
            }
        }
        private static MethodInfo Method(object target, string name, int count)
        {
            if (target != null) foreach (MethodInfo method in target.GetType().GetMethods(Instance))
                if (method.Name == name && method.GetParameters().Length == count) return method;
            return null;
        }

        public static void Reset()
        {
            try
            {
                NetAreaWorks.ResetVision();
                NetVehicleRepairs.ResetVision();
                NetConstructionOrders.ResetVision();
            }
            finally { Latest.Clear(); Order.Clear(); Peers.Clear(); _nextTick = 0f; }
        }
    }
}
