using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;

namespace IFZ.ModPack
{
    /// <summary>
    /// Physical trade: goods leave your stockroom, ride a squad across the map, and only
    /// arrive if that squad survives the trip.
    ///
    /// Why not a menu transfer: the menu transfer already exists (gifts) and it is boring
    /// and safe. A convoy gives the map a meaning - the road between two bases becomes a
    /// thing worth watching, worth escorting, and worth ambushing. That is the whole point
    /// of a multiplayer survival game: the other players' decisions have to be able to hurt
    /// you, and yours to pay off.
    ///
    /// Rules:
    ///  - You can only send what you actually hold; it leaves your purse at dispatch.
    ///  - Both players must be online, and the recipient accepts the exact terms before dispatch.
    ///  - Arrival exchanges the agreed intact cargo; a failed exchange brings the original cargo home.
    ///  - Any group that is not yours and not at peace with you can hit the convoy: rival
    ///    seats and the horde alike. A hit costs 30% of what is being carried.
    ///  - If the carrying squad is wiped out, the cargo is gone.
    /// </summary>
    public static class NetTrade
    {
        public const float ArriveRadius = 45f;
        public const float AmbushRadius = 90f;
        public const float AmbushShare = 0.30f;
        public const float AmbushCooldown = 30f;
        public const float MaxCargo = 500f;
        /// <summary>
        /// 被围之后撑多久货物才开始流失。原来是一见面就扣货——玩家看到提示时
        /// 已经晚了，只能事后骂一句。给这 45 秒，才有「带人回去救」这回事。
        /// </summary>
        public const float RescueWindow = 45f;
        /// <summary>自己的或接货方的小队进到这个距离就算破围。</summary>
        public const float RescueRadius = 90f;
        /// <summary>没有车时一趟能搬多少。有车才谈得上整车运。</summary>
        public const float FootCapacity = 150f;
        /// <summary>基地周围多大范围内的车算「你的运力」。</summary>
        public const float GarageRadius = 150f;

        public sealed class Convoy
        {
            public int Id;
            public string Owner;
            public string Target;
            public int Handle;
            public string CarrierId;
            /// <summary>Handle of the squad chosen as escort (0 = auto).</summary>
            public int Escort;
            /// <summary>What is in the carts right now.</summary>
            public Dictionary<string, float> Cargo = new Dictionary<string, float>();
            /// <summary>What the sender asked for on the way back ("" = one-way gift).</summary>
            public string WantResource = "";
            public float WantAmount;
            public float ToX, ToZ;
            /// <summary>0 = outbound, 1 = homeward.</summary>
            public byte Leg;
            /// <summary>0 moving, 1 done, 2 lost.</summary>
            public byte State;
            public float BornAt;
            public float AmbushAt = -999f;
            public int Raids;
            /// <summary>Who attacked us last; the notice needs a name, not just "somebody".</summary>
            public string RaiderOwner = "";
            /// <summary>被围开始的时刻；-999 表示没被围。</summary>
            public float BesiegedAt = -999f;
            /// <summary>此刻堵路的人（"" = 尸群/野兽）。</summary>
            public string Besieger = "";
            /// <summary>保留字段（旧存档兼容），新逻辑不再用它参与结算。</summary>
            public bool EscortGuard;
            /// <summary>被友军救回来过几次。</summary>
            public int Rescued;
            /// <summary>车队此刻的位置，用来告诉队友「去哪儿救」。</summary>
            public float AtX, AtZ;
            public string ConsentId = "";
            public bool ConsentValid;
            public string GiveResource = "";
            public float GiveAmount;
            // A payment awaiting either the outbound commit or an exact refund.
            public string PaymentResource = "";
            public float PaymentAmount;
            public int RefundAttempts;
            public bool RefundStopped;
            [Newtonsoft.Json.JsonIgnore] internal bool Settling;
        }

        private static readonly List<Convoy> Convoys = new List<Convoy>();
        private static int _nextId = 1;
        private static float _clock = -1f;
        private static int _generation;

        /// <summary>Where group states come from; host scan or guest mirror.</summary>
        public static Func<List<GroupState>> Snapshot;
        /// <summary>Order a squad to walk somewhere (handle, x, z).</summary>
        public static Action<int, float, float> OrderMove;
        /// <summary>"sent" / "delivered" / "deal" / "returned" / "raided" / "lost".</summary>
        public static Action<string, Convoy> OnEvent;

        public static int Count { get { return Convoys.Count; } }
        public static IReadOnlyList<Convoy> All { get { return Convoys; } }
        public static int Delivered { get; private set; }
        public static int Raided { get; private set; }
        public static int Lost { get; private set; }

        public static void Reset()
        {
            _generation++;
            NetTradeConsent.Reset();
            Convoys.Clear();
            _nextId = 1;
            _clock = -1f;
            Delivered = 0;
            Raided = 0;
            Lost = 0;
        }

        // ---------------------------------------------------------------- 运力

        /// <summary>
        /// 基地附近有多少辆能用的车。废弃车（Owner == null）不算——那正是玩家还没
        /// 抢回来的那几辆。
        ///
        /// 用「基地周围的车」近似「你的车」：联机下每个座位有自己的基地，不必把
        /// Group 反查回座位。返回 -1 = 读不到（反射失败或车辆层没加载）。
        /// </summary>
        public static int VehiclesNear(float x, float z, float radius)
        {
            return VehiclesNear(x, z, radius, null);
        }

        public static int VehiclesNear(float x, float z, float radius, string owner)
        {
            try
            {
                object controller = GameBridge.Resolve("Controllers.VehiclesController");
                IList list = GameBridge.Member(controller, "Vehicles") as IList;
                if (list == null) return -1;
                float r2 = radius * radius;
                int n = 0;
                for (int i = 0; i < list.Count; i++)
                {
                    object v = list[i];
                    if (!GameBridge.Alive(v) || GameBridge.Member(v, "Owner") == null) continue;
                    if (!string.IsNullOrEmpty(owner)
                        && !string.Equals(NetVehicleRepairs.OwnerOf(v), owner, StringComparison.Ordinal)) continue;
                    object position = GameBridge.Member(v, "Position");
                    if (!(position is UnityEngine.Vector3)) return -1;
                    UnityEngine.Vector3 pos = (UnityEngine.Vector3)position;
                    float dx = pos.x - x, dz = pos.z - z;
                    if (dx * dx + dz * dz <= r2) n++;
                }
                return n;
            }
            catch (Exception) { return -1; }
        }

        /// <summary>
        /// 这个座位一趟能拉多少。读不到车库就按整车放行——一个读不到的数字不该
        /// 把所有人的贸易砍成徒步。
        /// </summary>
        public static float CapacityFor(string owner)
        {
            NetBases.Base home = NetBases.Of(owner);
            if (home == null) return MaxCargo;
            int cars = VehiclesNear(home.X, home.Z, GarageRadius, owner);
            if (cars < 0) return MaxCargo;
            return cars > 0 ? MaxCargo : FootCapacity;
        }

        // ------------------------------------------------------------- dispatch

        /// <summary>
        /// Legacy entry point cannot authorize the other player's inventory. Use a consent proposal.
        /// </summary>
        public static string Dispatch(string owner, string target,
                                       string giveResource, float giveAmount,
                                       string wantResource, float wantAmount)
        {
            return Dispatch(owner, target, giveResource, giveAmount,
                            wantResource, wantAmount, 0);
        }

        /// <summary>
        /// Kept as a rejecting boundary for old callers; accepted terms have a separate internal path.
        /// </summary>
        public static string Dispatch(string owner, string target,
                                       string giveResource, float giveAmount,
                                       string wantResource, float wantAmount, int escort)
        {
            return "需要收件人明确接受贸易提案后才能派车";
        }

        internal static string ValidateTerms(string owner, string target, string giveResource, float giveAmount,
                                             string wantResource, float wantAmount, int escort)
        {
            NetBases.Base destination; GroupState carrier;
            return Prepare(owner, target, giveResource, giveAmount, wantResource, wantAmount, escort, out destination, out carrier);
        }

        private static string Prepare(string owner, string target, string giveResource, float giveAmount,
                                      string wantResource, float wantAmount, int escort,
                                      out NetBases.Base dest, out GroupState carrier)
        {
            dest = null; carrier = null;
            if (string.IsNullOrEmpty(owner)) return "没有座位";
            if (string.IsNullOrEmpty(target) || target == owner) return "要选一个别的玩家";
            if (!IsResource(giveResource)) return "要送的东西不对";
            if (giveAmount <= 0f || giveAmount > MaxCargo || float.IsNaN(giveAmount)
                || float.IsInfinity(giveAmount)) return "数量超出范围";
            if (!string.IsNullOrEmpty(wantResource) && !IsResource(wantResource)) return "要换的东西不对";

            if (wantAmount < 0f || wantAmount > MaxCargo || float.IsNaN(wantAmount)
                || float.IsInfinity(wantAmount)) return "换的数量超出范围";
            if (string.IsNullOrEmpty(wantResource) != (wantAmount == 0f)) return "换取物资和数量必须同时填写，赠送时都应留空";
            if (escort < 0) return "护送小队无效";
            if (OrderMove == null) return "运输指令尚未就绪，请稍后重试";

            dest = NetBases.Of(target);
            if (dest == null) return "对方还没有基地，货没处送";
            NetBases.Base home = NetBases.Of(owner);
            if (home == null) return "你还没有基地，先认领一栋楼";

            List<GroupState> groups = Groups();
            int handle = 0;
            float best = float.MaxValue;
            for (int i = 0; i < groups.Count; i++)
            {
                if (groups[i] == null || groups[i].Members <= 0 || Carrying(groups[i].Handle, groups[i].Id)) continue;
                if (!string.Equals(NetCoop.OwnerOfSquad(groups[i].Handle), owner, StringComparison.Ordinal))
                    continue;
                if (escort != 0 && groups[i].Handle != escort) continue;
                float dx = groups[i].X - home.X;
                float dz = groups[i].Z - home.Z;
                float d = dx * dx + dz * dz;
                if (d < best) { best = d; handle = groups[i].Handle; carrier = groups[i]; }
            }
            if (handle == 0)
            {
                if (escort != 0 && Carrying(escort)) return "选定的小队正在运输，请等它送达或改选其他小队";
                if (escort != 0) return "选定的护送小队不在你的控制下或已经不在了";
                return "没有空闲的小队：等待运输完成，或在兵营训练另一队";
            }
            // 运力放在「有没有基地/小队」之后：先告诉玩家更根本的缺什么，
            // 否则一个还没认领基地的人会先被告知「没有车」。
            float capacity = CapacityFor(owner);
            if (giveAmount > capacity)
                return capacity < MaxCargo
                    ? "没有可用的车，一趟最多搬 " + (int)capacity + "；造一辆车，或者分两趟"
                    : "一辆车最多拉 " + (int)capacity;
            if (!string.IsNullOrEmpty(wantResource) && wantAmount > capacity)
                return "返程也受运力限制，一趟最多带回 " + (int)capacity + "；请减少换取数量或准备车辆";

            if (NetCoop.Holdings(owner, giveResource) + 0.001f < giveAmount)
                return "你的" + Friendly(giveResource) + "不够";
            if (wantAmount > 0f && NetCoop.Holdings(target, wantResource) + 0.001f < wantAmount)
                return "对方的" + Friendly(wantResource) + "不够";
            return null;
        }

        internal static string DispatchAccepted(NetTradeConsent.Terms offer)
        {
            if (!NetTradeConsent.Ready(offer.Owner) || !NetTradeConsent.Ready(offer.Target))
                return "双方都需要在线并完成世界同步";
            NetBases.Base dest; GroupState carrier;
            string error = Prepare(offer.Owner, offer.Target, offer.GiveResource, offer.GiveAmount,
                offer.WantResource, offer.WantAmount, offer.Escort, out dest, out carrier);
            if (error != null) return error;

            var convoy = new Convoy
            {
                Id = _nextId++,
                Owner = offer.Owner, Target = offer.Target,
                Handle = carrier.Handle, CarrierId = carrier.Id, Escort = offer.Escort,
                ConsentId = offer.Id, ConsentValid = true,
                GiveResource = offer.GiveResource, GiveAmount = offer.GiveAmount,
                WantResource = offer.WantResource, WantAmount = offer.WantAmount,
                ToX = dest.X,
                ToZ = dest.Z,
                BornAt = _clock < 0f ? 0f : _clock, Settling = true
            };
            if (!NetCoop.MoveExact(offer.Owner, null, offer.GiveResource, offer.GiveAmount, delegate
            {
                convoy.Cargo[offer.GiveResource] = offer.GiveAmount; Convoys.Add(convoy); NetCoop.MarkDirty();
            })) return "物资没能装车";
            convoy.Settling = false;
            if (!ReferenceEquals(Find(convoy.Id), convoy)) return "房间已变化，贸易已中止";
            if (!convoy.ConsentValid || !NetTradeConsent.Ready(offer.Owner) || !NetTradeConsent.Ready(offer.Target))
            { ReturnHome(convoy); return "玩家已离线，原货将返回"; }

            if (!Move(convoy, dest.X, dest.Z))
            {
                string keep = NetCoop.CurrentOwner;
                convoy.Settling = true;
                try
                {
                    NetCoop.Enter(offer.Owner);
                    if (!NetTreasury.ForceGain(offer.GiveResource, offer.GiveAmount, delegate
                    { convoy.Cargo.Clear(); Convoys.Remove(convoy); NetCoop.MarkDirty(); }))
                    {
                        convoy.ConsentValid = false; convoy.Leg = 1;
                        NetBases.Base home = NetBases.Of(offer.Owner);
                        if (home != null) { convoy.ToX = home.X; convoy.ToZ = home.Z; }
                        NetCoop.MarkDirty();
                        return "运输和退款暂未完成，原货已保留在返程车队，请召回后重试卸货";
                    }
                }
                finally { convoy.Settling = false; NetCoop.Enter(keep); }
                return "运输指令未能执行，物资已退回，请稍后重试";
            }
            if (!ReferenceEquals(Find(convoy.Id), convoy)) return "房间已变化，贸易已中止";
            Report("sent", convoy);
            ModPackLog.Info("convoy " + convoy.Id + " " + offer.Owner + "->" + offer.Target
                            + " " + offer.GiveResource + "x" + offer.GiveAmount);
            return null;
        }

        /// <summary>Recall: whatever is still in the carts turns around.</summary>
        public static bool Cancel(string owner, int id)
        {
            Convoy c = Find(id);
            if (c == null || c.State != 0 || c.Settling) return false;
            if (!string.Equals(c.Owner, owner, StringComparison.Ordinal) && c.Target != owner) return false;
            c.ConsentValid = false; c.RefundAttempts = 0; c.RefundStopped = false;
            if (c.PaymentAmount > 0f && !RefundPayment(c)) return false;
            if (!ReferenceEquals(Find(c.Id), c)) return false;
            NetBases.Base home = NetBases.Of(c.Owner);
            if (home == null) return false;
            GroupState carrier = FindGroup(Groups(), c.Handle, c.CarrierId);
            if (carrier == null || carrier.Members <= 0
                || NetCoop.OwnerOfSquad(carrier.Handle) != c.Owner) return false;
            c.Handle = carrier.Handle;
            if (!Move(c, home.X, home.Z)) return false;
            if (!ReferenceEquals(Find(c.Id), c)) return false;
            c.Leg = 1;
            c.ToX = home.X;
            c.ToZ = home.Z;
            NetCoop.MarkDirty();
            return true;
        }

        internal static void InvalidateConsent(string owner)
        {
            bool changed = false;
            foreach (Convoy c in Convoys)
                if (c.State == 0 && c.Leg == 0 && c.ConsentValid
                    && (owner == null || c.Owner == owner || c.Target == owner))
                { c.ConsentValid = false; changed = true; }
            if (changed) NetCoop.MarkDirty();
        }

        internal static void InvalidateUnavailableConsent()
        {
            bool changed = false;
            foreach (Convoy c in Convoys)
                if (c.State == 0 && c.Leg == 0 && c.ConsentValid
                    && (!NetTradeConsent.Ready(c.Owner) || !NetTradeConsent.Ready(c.Target)))
                { c.ConsentValid = false; changed = true; }
            if (changed) NetCoop.MarkDirty();
        }

        private static bool Carrying(int handle, string id = null)
        {
            for (int i = 0; i < Convoys.Count; i++)
            {
                Convoy convoy = Convoys[i];
                if (convoy.State != 0) continue;
                if (!string.IsNullOrEmpty(id) && !string.IsNullOrEmpty(convoy.CarrierId))
                { if (id == convoy.CarrierId) return true; }
                else if (convoy.Handle == handle) return true;
            }
            return false;
        }

        private static bool Move(Convoy convoy, float x, float z)
        {
            Action<int, float, float> move = OrderMove;
            if (move == null) return false;
            try { move(convoy.Handle, x, z); return true; }
            catch (Exception error)
            {
                ModPackLog.Warn("convoy movement refused: " + ModPackLog.Detail(error));
                return false;
            }
        }

        public static Convoy Find(int id)
        {
            for (int i = 0; i < Convoys.Count; i++)
                if (Convoys[i].Id == id) return Convoys[i];
            return null;
        }

        // ----------------------------------------------------------------- tick

        /// <summary>
        /// One pass: move, arrive, ambush. Called once a second by the host. Returns how
        /// many events it produced, so the caller can tell whether to redraw anything.
        /// </summary>
        public static int Tick(float now)
        {
            int generation = _generation;
            InvalidateUnavailableConsent();
            if (Convoys.Count == 0) return 0;
            if (now <= 0f) { _clock = now; return 0; }
            if (_clock < 0f) { _clock = now; return 0; }
            if (now < _clock) { _clock = now; return 0; }        // F-008: a load rewinds the clock
            _clock = now;

            List<GroupState> groups = Groups();
            int events = 0;
            for (int i = Convoys.Count - 1; i >= 0 && generation == _generation; i--)
            {
                Convoy c = Convoys[i];
                if (c.State != 0 || c.Settling) continue;
                if (c.PaymentAmount > 0f)
                {
                    if (!RefundPayment(c)) continue;
                    if (generation != _generation) return events;
                    c.ConsentValid = false;
                }
                GroupState mine = FindGroup(groups, c.Handle, c.CarrierId);
                if (mine == null || mine.Members <= 0)
                {
                    c.State = 2;
                    Lost++;
                    Report("lost", c);
                    events++;
                    continue;
                }
                string carrierOwner = NetCoop.OwnerOfSquad(mine.Handle);
                if (carrierOwner == null) continue;
                if (carrierOwner != c.Owner)
                {
                    c.State = 2; Lost++; Report("lost", c); events++; continue;
                }
                if (c.Handle != mine.Handle) { c.Handle = mine.Handle; NetCoop.MarkDirty(); }
                c.AtX = mine.X;
                c.AtZ = mine.Z;
                if (c.Leg == 0 && (!c.ConsentValid || !IntactCargo(c) || NetBases.Of(c.Target) == null))
                {
                    if (!ReturnHome(c)) continue;
                    events++;
                }
                if (generation != _generation) return events;
                events += UpdateSiege(groups, c, mine, now);
                if (generation != _generation) return events;
                if (c.State != 0) continue;

                NetBases.Base destination = NetBases.Of(c.Leg == 0 ? c.Target : c.Owner);
                if (destination == null) continue;
                if (c.ToX != destination.X || c.ToZ != destination.Z)
                {
                    if (!Move(c, destination.X, destination.Z)) continue;
                    if (generation != _generation) return events;
                    c.ToX = destination.X; c.ToZ = destination.Z;
                }

                float dx = mine.X - c.ToX;
                float dz = mine.Z - c.ToZ;
                if (dx * dx + dz * dz > ArriveRadius * ArriveRadius) continue;

                if (c.Leg == 0) events += ArriveOutbound(c);
                else events += ArriveHome(c);
            }
            if (generation != _generation) return events;
            // Finished convoys stay as history for a while, then fall off the list.
            for (int i = Convoys.Count - 1; i >= 0; i--)
                if (Convoys[i].State != 0 && now - Convoys[i].BornAt > 600f) Convoys.RemoveAt(i);
            return events;
        }

        private static int ArriveOutbound(Convoy c)
        {
            if (!c.ConsentValid || !IntactCargo(c) || !NetTradeConsent.Ready(c.Owner) || !NetTradeConsent.Ready(c.Target))
                return ReturnHome(c) ? 1 : 0;
            NetBases.Base home = NetBases.Of(c.Owner);
            if (home == null || NetBases.Of(c.Target) == null) return ReturnHome(c) ? 1 : 0;
            if (c.WantAmount > 0f && NetCoop.Holdings(c.Target, c.WantResource) + 0.001f < c.WantAmount)
                return ReturnHome(c) ? 1 : 0;
            if (c.WantAmount > 0f && !Move(c, home.X, home.Z)) return ReturnHome(c) ? 1 : 0;
            if (!ReferenceEquals(Find(c.Id), c)) return 0;
            string keep = NetCoop.CurrentOwner;
            c.Settling = true;
            try
            {
                if (c.WantAmount > 0f && !NetCoop.MoveExact(c.Target, null, c.WantResource, c.WantAmount, delegate
                { c.PaymentResource = c.WantResource; c.PaymentAmount = c.WantAmount; NetCoop.MarkDirty(); }))
                    return ReturnHome(c) ? 1 : 0;
                if (!ReferenceEquals(Find(c.Id), c)) return 0;
                if (!c.ConsentValid || !NetTradeConsent.Ready(c.Owner) || !NetTradeConsent.Ready(c.Target))
                {
                    if (c.PaymentAmount > 0f && !RefundPayment(c)) return 0;
                    return ReturnHome(c) ? 1 : 0;
                }
                NetCoop.Enter(c.Target);
                bool delivered = NetTreasury.Gain(c.GiveResource, c.GiveAmount, delegate
                {
                    c.Cargo.Clear();
                    if (c.PaymentAmount > 0f)
                    {
                        c.Cargo[c.PaymentResource] = c.PaymentAmount; c.Leg = 1;
                        c.ToX = home.X; c.ToZ = home.Z;
                    }
                    else { c.State = 1; Delivered++; }
                    c.PaymentAmount = 0f; c.PaymentResource = ""; c.ConsentValid = false; NetCoop.MarkDirty();
                });
                if (!ReferenceEquals(Find(c.Id), c)) return 0;
                if (!delivered)
                {
                    c.ConsentValid = false;
                    if (c.PaymentAmount > 0f && !RefundPayment(c)) return 0;
                    return ReturnHome(c) ? 1 : 0;
                }
                Report(c.Leg == 1 ? "deal" : "delivered", c);
                return 1;
            }
            finally { c.Settling = false; NetCoop.Enter(keep); }
        }

        private static bool IntactCargo(Convoy c)
        {
            float amount;
            return !string.IsNullOrEmpty(c.ConsentId) && c.Cargo.Count == 1
                && c.Cargo.TryGetValue(c.GiveResource ?? "", out amount) && amount == c.GiveAmount;
        }

        private static bool ReturnHome(Convoy c)
        {
            if (!ReferenceEquals(Find(c.Id), c)) return false;
            c.ConsentValid = false; NetCoop.MarkDirty();
            NetBases.Base home = NetBases.Of(c.Owner);
            if (home == null || !Move(c, home.X, home.Z)) return false;
            if (!ReferenceEquals(Find(c.Id), c)) return false;
            c.Leg = 1; c.ToX = home.X; c.ToZ = home.Z; NetCoop.MarkDirty();
            Report("recalled", c);
            return true;
        }

        private static bool RefundPayment(Convoy c)
        {
            if (c.PaymentAmount <= 0f) return true;
            if (c.RefundStopped) return false;
            string keep = NetCoop.CurrentOwner;
            bool settling = c.Settling; c.Settling = true;
            try
            {
                NetCoop.Enter(c.Target); c.RefundAttempts++; NetCoop.MarkDirty();
                bool refunded = NetTreasury.ForceGain(c.PaymentResource, c.PaymentAmount, delegate
                { c.PaymentAmount = 0f; c.PaymentResource = ""; c.RefundAttempts = 0; NetCoop.MarkDirty(); });
                if (!refunded)
                {
                    c.RefundStopped = c.RefundAttempts >= 5; NetCoop.MarkDirty();
                    if (c.RefundStopped) Report("refundblocked", c);
                    ModPackLog.Warn("convoy payment refund retained: " + c.Id + " attempt=" + c.RefundAttempts);
                }
                return refunded;
            }
            finally { c.Settling = settling; NetCoop.Enter(keep); }
        }

        private static int ArriveHome(Convoy c)
        {
            c.Settling = true;
            try
            {
                if (!Deliver(c, c.Owner) || !ReferenceEquals(Find(c.Id), c)) return 0;
                c.State = 1; Delivered++; NetCoop.MarkDirty();
                Report("returned", c); return 1;
            }
            finally { c.Settling = false; }
        }

        private static bool Deliver(Convoy convoy, string owner)
        {
            Dictionary<string, float> cargo = convoy.Cargo;
            if (cargo == null || string.IsNullOrEmpty(owner)) return false;
            string keep = NetCoop.CurrentOwner;
            try
            {
                NetCoop.Enter(owner);
                foreach (string resource in new List<string>(cargo.Keys))
                {
                    float amount = cargo[resource];
                    if (amount == 0f) cargo.Remove(resource);
                    else NetTreasury.Gain(resource, amount, delegate { cargo.Remove(resource); NetCoop.MarkDirty(); });
                    if (!ReferenceEquals(Find(convoy.Id), convoy)) return false;
                }
                return cargo.Count == 0;
            }
            finally { NetCoop.Enter(keep); }
        }

        /// <summary>
        /// 一段车队在路上只会经历两种状态：没被围，和被围。
        ///
        /// 没被围时看路上有没有敌对小队，有就开围（只提示，不动货）。
        /// 被围时先看有没有友军赶到——赶到就破围保货；没人来，撑过 RescueWindow
        /// 才真扣货。原来一见面就扣，玩家除了事后清路没有任何选择。
        /// </summary>
        private static int UpdateSiege(List<GroupState> groups, Convoy c, GroupState mine, float now)
        {
            if (c.BesiegedAt > -900f)
            {
                // 围的人走开了，围就不成立。少了这一步，一支被打散的队伍路过一秒
                // 就能让车队在 45 秒后凭空丢货——玩家看着空地被打劫。
                if (!HostileNearby(groups, c, mine))
                {
                    c.BesiegedAt = -999f;
                    Report("lifted", c);
                    return 1;
                }
                if (TryRescue(groups, c, mine))
                {
                    c.BesiegedAt = -999f;
                    // Besieger 留着不清：紧接着的 rescued 事件要靠它说清「赶走了谁」。
                    // 下次被围时 StartSiege 会覆盖它。
                    c.Rescued++;
                    NetWar.Award(c.Owner, 6);
                    Report("rescued", c);
                    return 1;
                }
                if (now - c.BesiegedAt < RescueWindow) return 0;
                c.BesiegedAt = -999f;
                return Seize(c, now);
            }
            return StartSiege(groups, c, mine, now);
        }

        /// <summary>此刻还堵在路上的人（或尸群）在不在。判定口径与 StartSiege 一致。</summary>
        private static bool HostileNearby(List<GroupState> groups, Convoy c, GroupState mine)
        {
            for (int i = 0; i < groups.Count; i++)
            {
                GroupState other = groups[i];
                if (other.Handle == c.Handle || other.Members <= 0) continue;
                float dx = other.X - mine.X;
                float dz = other.Z - mine.Z;
                if (dx * dx + dz * dz > AmbushRadius * AmbushRadius) continue;
                if (IsThreat(other.Handle, c)) return true;
            }
            return false;
        }

        /// <summary>看路上有没有人堵着。只开围，不动货。</summary>
        private static int StartSiege(List<GroupState> groups, Convoy c, GroupState mine, float now)
        {
            if (now - c.AmbushAt < AmbushCooldown) return 0;
            for (int i = 0; i < groups.Count; i++)
            {
                GroupState other = groups[i];
                if (other.Handle == c.Handle) continue;
                if (other.Members <= 0) continue;
                float dx = other.X - mine.X;
                float dz = other.Z - mine.Z;
                if (dx * dx + dz * dz > AmbushRadius * AmbushRadius) continue;
                string who = NetCoop.OwnerOfSquad(other.Handle);
                if (!IsThreat(other.Handle, c)) continue;

                c.BesiegedAt = now;
                c.Besieger = who ?? "";
                c.AmbushAt = now;
                Report("siege", c);
                ModPackLog.Info("convoy " + c.Id + " besieged by "
                                + (who ?? "the horde") + " escort=" + c.Escort);
                return 1;
            }
            return 0;
        }

        private static bool IsThreat(int handle, Convoy convoy)
        {
            string owner = NetCoop.OwnerOfSquad(handle);
            if (owner != null)
                return owner != convoy.Owner && owner != convoy.Target
                    && NetPact.CanFight(convoy.Owner, owner);

            // Enemy.GroupsController also contains neutral immigrants and friendly armies.
            // Only the living group's native relationship can authorize a non-player siege.
            object group = NetHost.GroupByHandle(handle);
            if (!GameBridge.Alive(group)) return false;
            object provider = GameBridge.Member(group, "AffiliationProvider");
            if (provider == null) return false;
            MethodInfo get = RefCache.Method(provider.GetType(), "Get", 1, false);
            if (get == null) return false;
            Type fraction = get.GetParameters()[0].ParameterType;
            if (!fraction.IsEnum || !Enum.IsDefined(fraction, "Player")) return false;
            try
            {
                object affiliation = get.Invoke(provider, new[] { Enum.Parse(fraction, "Player") });
                return affiliation != null && affiliation.ToString() == "Hostile";
            }
            catch (Exception) { return false; }
        }

        /// <summary>
        /// 自己的或接货方的小队靠近到救援半径，就算破围。
        ///
        /// 车队自己不算；护送队就是运输队本身，不需要再排除一次。
        /// </summary>
        private static bool TryRescue(List<GroupState> groups, Convoy c, GroupState mine)
        {
            for (int i = 0; i < groups.Count; i++)
            {
                GroupState g = groups[i];
                if (g.Handle == c.Handle || g.Members <= 0) continue;
                string who = NetCoop.OwnerOfSquad(g.Handle);
                if (who == null) continue;
                bool friendly = string.Equals(who, c.Owner, StringComparison.Ordinal)
                                || string.Equals(who, c.Target, StringComparison.Ordinal);
                if (!friendly) continue;
                float dx = g.X - mine.X;
                float dz = g.Z - mine.Z;
                if (dx * dx + dz * dz <= RescueRadius * RescueRadius) return true;
            }
            return false;
        }

        /// <summary>撑过救援窗口，劫匪按比例拿货。有护卫在场时拿得少。</summary>
        private static int Seize(Convoy c, float now)
        {
            string who = string.IsNullOrEmpty(c.Besieger) ? null : c.Besieger;
            c.Raids++;
            c.RaiderOwner = who ?? "";
            Raided++;
            // 保护来自「另派一队去接应」，不是来自某个减免系数：
            // 没人来救就是实打实的三成。
            float share = AmbushShare;
            int lost = 0;
            List<string> keys = new List<string>(c.Cargo.Keys);
            for (int k = 0; k < keys.Count; k++)
            {
                string id = keys[k];
                float have = c.Cargo[id];
                float take = (float)Math.Floor(have * share);
                if (take < 1f && have > 1f) take = 1f;
                if (take <= 0f) continue;
                c.Cargo[id] = have - take;
                lost += (int)take;
            }
            // An ambush is a hostile act worth war score. The horde does not get any.
            if (who != null) NetWar.Award(who, 8);
            Report("raided", c);
            ModPackLog.Info("convoy " + c.Id + " seized by " + (who ?? "the horde")
                            + " lost=" + lost + " share=" + share);
            if (TotalCargo(c) <= 0.01f)
            {
                c.State = 2;
                Lost++;
                Report("lost", c);
            }
            return 1;
        }

        private static float TotalCargo(Convoy c)
        {
            float n = 0f;
            foreach (KeyValuePair<string, float> kv in c.Cargo) n += kv.Value;
            return n;
        }

        private static GroupState FindGroup(List<GroupState> groups, int handle, string id = null)
        {
            for (int i = 0; i < groups.Count; i++)
                if (groups[i] != null && (string.IsNullOrEmpty(id)
                    ? groups[i].Handle == handle : groups[i].Id == id)) return groups[i];
            return null;
        }

        private static List<GroupState> Groups()
        {
            Func<List<GroupState>> f = Snapshot;
            List<GroupState> list = f == null ? null : f();
            return list ?? new List<GroupState>();
        }

        private static void Report(string kind, Convoy c)
        {
            Action<string, Convoy> h = OnEvent;
            if (h == null) return;
            try { h(kind, c); }
            catch (Exception e) { ModPackLog.Warn("trade notice: " + e.Message); }
        }

        private static bool IsResource(string id)
        {
            return !string.IsNullOrEmpty(id) && id.Length <= 64
                   && id.StartsWith("res_", StringComparison.Ordinal);
        }

        private static string Friendly(string id)
        {
            // One canonical name table for every player-facing panel - the old substring
            // matching called res_canned_food "口粮" here and "罐头" in the stockroom.
            return NetTreasury.Word(id);
        }

        // ------------------------------------------------------------ persistence

        public static List<Convoy> Export()
        {
            var list = new List<Convoy>();
            for (int i = 0; i < Convoys.Count; i++)
            {
                Convoy c = Convoys[i];
                var copy = new Convoy
                {
                    Id = c.Id, Owner = c.Owner, Target = c.Target, Handle = c.Handle, CarrierId = c.CarrierId,
                    Escort = c.Escort,
                    WantResource = c.WantResource, WantAmount = c.WantAmount,
                    ToX = c.ToX, ToZ = c.ToZ, Leg = c.Leg, State = c.State,
                    BornAt = c.BornAt, AmbushAt = c.AmbushAt, Raids = c.Raids,
                    RaiderOwner = c.RaiderOwner,
                    // 被围状态要跟着存档走：读档回来时如果还在救援窗口里，
                    // 玩家应该还有机会赶过去，而不是凭空变成「已扣货」。
                    BesiegedAt = c.BesiegedAt, Besieger = c.Besieger,
                    EscortGuard = c.EscortGuard, Rescued = c.Rescued,
                    AtX = c.AtX, AtZ = c.AtZ,
                    ConsentId = c.ConsentId, ConsentValid = c.ConsentValid,
                    GiveResource = c.GiveResource, GiveAmount = c.GiveAmount,
                    PaymentResource = c.PaymentResource, PaymentAmount = c.PaymentAmount,
                    RefundAttempts = c.RefundAttempts, RefundStopped = c.RefundStopped,
                    Cargo = new Dictionary<string, float>(c.Cargo)
                };
                list.Add(copy);
            }
            return list;
        }

        public static void Import(List<Convoy> list)
        {
            _generation++;
            NetTradeConsent.Reset();
            Convoys.Clear();
            _clock = -1f;
            _nextId = 1;
            if (list == null) return;
            for (int i = 0; i < list.Count; i++)
            {
                Convoy c = list[i];
                if (c == null || c.Owner == null || c.Target == null) continue;
                if (c.Cargo == null) c.Cargo = new Dictionary<string, float>();
                // Transport consent cannot survive a save/load or a room boundary. Paid return cargo does.
                c.ConsentValid = false; c.Settling = false;
                Convoys.Add(c);
                if (c.Id >= _nextId) _nextId = c.Id + 1;
            }
        }
    }
}
