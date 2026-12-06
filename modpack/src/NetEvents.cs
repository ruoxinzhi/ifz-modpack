using System;
using System.Collections.Generic;

namespace IFZ.ModPack
{
    /// <summary>
    /// A room-wide event feed with names attached.
    ///
    /// Notifications that say "your convoy lost cargo" without saying who took it are
    /// worse than no notification: the player cannot decide what to do next. Every hostile
    /// act therefore carries actor, victim and a plain-language detail, and the same record
    /// is shown on every machine so nobody has to guess what happened while they were away.
    /// </summary>
    public static class NetEvents
    {
        public const byte Raid = 1;
        public const byte ConvoySent = 2;
        public const byte ConvoyDelivered = 3;
        public const byte Ambush = 4;
        public const byte WarDeclared = 5;
        public const byte Peace = 6;
        public const byte Capture = 7;
        public const byte OrderComplete = 8;
        public const byte Siege = 9;
        /// <summary>全房撑过一个里程碑，detail 已经是完整的一句话。</summary>
        public const byte Milestone = 10;
        /// <summary>车队被围，detail 是完整一句话（含坐标）。</summary>
        public const byte Besiege = 11;
        /// <summary>车队被友军救回来。</summary>
        public const byte Rescued = 12;
        public const byte BuildingCapture = 13;

        public sealed class Item
        {
            public byte Kind;
            public string Actor = "";
            public string Target = "";
            public string Detail = "";
            public int Hour;
            public int Index;
        }

        private static readonly List<Item> Items = new List<Item>();
        private static int _nextIndex = 1;
        private const int MaxItems = 60;

        /// <summary>Host sets this to NetRoom.Broadcast; guests leave it null.</summary>
        public static Action<NetMessage> Broadcast;
        public static Action<Item> OnItem;

        public static IReadOnlyList<Item> All { get { return Items; } }
        public static int Count { get { return Items.Count; } }

        public static void Reset()
        {
            Items.Clear();
            _nextIndex = 1;
            Broadcast = null;
        }

        /// <summary>Emit on the host; the item is stored here and sent to every guest.</summary>
        public static void Emit(byte kind, string actor, string target, string detail)
        {
            var item = new Item
            {
                Kind = kind,
                Actor = actor ?? "",
                Target = target ?? "",
                Detail = detail ?? "",
                Hour = GameBridge.Day * 24 + GameBridge.Hour,
                Index = _nextIndex++
            };
            Apply(item);
            Action<NetMessage> send = Broadcast;
            if (send != null) send(Encode(item));
        }

        public static void Apply(Item item)
        {
            if (item == null) return;
            if (item.Index >= _nextIndex) _nextIndex = item.Index + 1;
            Items.Insert(0, item);
            while (Items.Count > MaxItems) Items.RemoveAt(Items.Count - 1);
            Action<Item> h = OnItem;
            if (h != null)
            {
                try { h(item); } catch (Exception) { }
            }
        }

        public static void Apply(NetMessage msg)
        {
            if (msg == null) return;
            Apply(Decode(msg.Payload));
        }

        // -------------------------------------------------------------- wire

        public static NetMessage Encode(Item item)
        {
            NetWriter w = new NetWriter().U8(item.Kind).I32(item.Index).I32(item.Hour)
                .Text(item.Actor ?? "").Text(item.Target ?? "").Text(item.Detail ?? "");
            return new NetMessage(NetMsg.Event, w.Build());
        }

        public static Item Decode(byte[] payload)
        {
            var item = new Item();
            NetReader r = new NetReader(payload);
            item.Kind = r.U8();
            item.Index = r.I32();
            item.Hour = r.I32();
            item.Actor = r.Text();
            item.Target = r.Text();
            item.Detail = r.Text();
            return item;
        }

        // -------------------------------------------------------------- display

        public static string Name(string owner)
        {
            return string.IsNullOrEmpty(owner) ? "尸群" : NetPeerRegistry.NameOf(owner);
        }

        public static string Line(Item item)
        {
            if (item == null) return "";
            string who = Name(item.Actor);
            switch (item.Kind)
            {
                case Raid: return who + " 抢了 " + Name(item.Target) + "：" + item.Detail;
                case Ambush: return who + " 伏击了 " + Name(item.Target) + " 的车队：" + item.Detail;
                case Besiege: return item.Detail;
                case Rescued: return item.Detail;
                case ConvoySent: return Name(item.Actor) + " 派车队去 " + Name(item.Target);
                case ConvoyDelivered:
                    // The return leg delivers to the sender's own base; reusing the
                    // outbound wording told everyone the carts had gone to the buyer.
                    return item.Detail == "回程带货"
                        ? Name(item.Actor) + " 的车队回程了"
                        : Name(item.Actor) + " 的车队到了 " + Name(item.Target);
                case WarDeclared: return who + " 向 " + Name(item.Target) + " 宣战";
                case Peace: return who + " 与 " + Name(item.Target) + " 停战";
                case Capture: return who + " 夺下了 " + Name(item.Target) + " 的总部";
                case BuildingCapture: return who + " 占领了 " + Name(item.Target) + " 的建筑";
                case OrderComplete: return "全房任务完成：" + item.Detail;
                case Siege: return who + " 正在围攻 " + Name(item.Target) + "：" + item.Detail;
                default: return item.Detail;
            }
        }

        /// <summary>Last N lines for the panel; empty slots are simply not drawn.</summary>
        public static string Lines(int max)
        {
            int n = Items.Count < max ? Items.Count : max;
            string s = "";
            for (int i = 0; i < n; i++)
            {
                if (i > 0) s += "\n";
                s += Line(Items[i]);
            }
            return s;
        }

        /// <summary>Most recent siege line about this seat, for a persistent status row.</summary>
        public static string SiegeFor(string owner)
        {
            for (int i = 0; i < Items.Count; i++)
                if (Items[i].Kind == Siege && Items[i].Target == owner) return Line(Items[i]);
            return "";
        }
    }
}
