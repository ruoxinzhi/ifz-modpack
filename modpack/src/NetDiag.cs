using System;
using System.Collections.Generic;
using System.Text;

namespace IFZ.ModPack
{
    /// <summary>
    /// In-game self-check, opened from the room overview.
    ///
    /// Every layer of this mod hangs off a piece of the game found by reflection: the
    /// purse, the catalogue, the sites, the worker bridge, the structure sync, the
    /// adoption flow, the people stream, the squads, the wave hook, the native menu and
    /// the input guard. Any one of them can come up empty on a build we have never seen,
    /// and the failure is silent - the player just notices "nothing happens".
    ///
    /// So this page lists them all with the reason each one gives, marks the ones that
    /// matter for the current role, and puts a warning in the status bar while anything
    /// is wrong. One screenshot from a real machine then says exactly which link is dead.
    /// </summary>
    public static class NetDiag
    {
        private static readonly long VerdictCacheTicks = 2L * System.Diagnostics.Stopwatch.Frequency;
        private static string _hostVerdict = "", _guestVerdict = "";
        private static long _hostVerdictAt, _guestVerdictAt;

        public sealed class Item
        {
            public string Label;
            public string Detail;
            public bool Ok;

            /// <summary>True when this layer is not used by the current role.</summary>
            public bool NotNeeded;
            public bool Pending;
        }

        // ------------------------------------------------------------ collecting

        public static List<Item> Collect(bool hosting)
        {
            List<Item> items = new List<Item>();

            items.Add(new Item
            {
                Label = "会话",
                Ok = NetPatches.SessionActive,
                // A host waiting alone has no connection by design; that is not a fault.
                // A guest with no connection after loading a city is - so only the host
                // side is excused.
                NotNeeded = hosting && !NetPatches.SessionActive,
                Detail = NetPatches.SessionActive
                    ? (hosting ? "房主 · 对面 " : "客机 · 房主 ") + Safe(NetPatches.PeerName)
                    : (hosting ? "还没人进来（房间已开）" : "未连接")
            });

            // Host plus guests share the eight-seat cap; a full 8/8 room is healthy, not a warning.
            items.Add(new Item
            {
                Label = "房间人数",
                // Full is the healthy end of capacity, not a failure; an empty seat table
                // is the state worth flagging. Counts only, because the seat list already
                // says "无玩家" when the host is alone and the old line contradicted itself.
                Ok = NetPeerRegistry.ActiveCount > 0,
                Detail = "已就座 " + NetPeerRegistry.ActiveCount + "/" + NetPeerRegistry.MaxPeers
                         + "（含你）"
            });

            bool netReady = hosting ? NetServer.Running : NetPatches.SessionActive;
            items.Add(new Item
            {
                Label = "网络通道",
                Ok = netReady,
                Pending = hosting && NetServer.Running && NetPeerRegistry.ActiveCount <= 1,
                Detail = NetPatches.NetworkLine(hosting)
            });

            items.Add(GuestOnly(hosting, "世界时钟",
                NetClock.Bound,
                NetClock.Following ? Safe(NetClock.Line()) : "未跟随",
                Safe(NetClock.Unavailable)));

            items.Add(new Item
            {
                Label = "钱袋",
                Ok = NetTreasury.Native,
                Detail = NetTreasury.Native ? Safe(NetTreasury.Line()) : Safe(NetTreasury.Unavailable)
            });

            items.Add(new Item
            {
                Label = "建筑目录",
                Ok = NetCatalogue.Loaded && NetCatalogue.Count > 0,
                Detail = NetCatalogue.Loaded
                    ? NetCatalogue.Count + " 项"
                    : Safe(NetCatalogue.Unavailable)
            });

            items.Add(new Item
            {
                Label = "工地",
                Ok = NetBuild.Bound && NetTreasury.Native,
                Detail = NetBuild.Bound
                    ? (NetTreasury.Native
                        ? (NetBuild.SiteCount == 0 ? "空闲" : Safe(NetBuild.Line()))
                        : "钱包未就绪")
                    : Safe(NetBuild.Unavailable)
            });

            items.Add(HostOnly(hosting, "施工队",
                NetLabor.Bound,
                NetLabor.Count() + " 人",
                Safe(NetLabor.Unavailable)));

            items.Add(HostOnly(hosting, "建筑同步",
                NetSync.Bound,
                "已接管原版建造层",
                Safe(NetSync.Unavailable)));

            items.Add(new Item
            {
                Label = "建筑接管",
                Ok = NetAdopt.Bound,
                Detail = NetAdopt.Bound
                    ? (NetAdopt.ClaimCount == 0 ? "空闲" : "进行中 " + NetAdopt.ClaimCount + " 处")
                    : Safe(NetAdopt.Unavailable)
            });

            items.Add(GuestOnly(hosting, "人员镜像",
                NetUnits.Bound,
                Safe(NetUnits.Line()),
                Safe(NetUnits.Unavailable)));

            items.Add(new Item
            {
                Label = "队伍",
                Ok = NetGroups.Bound,
                Detail = NetGroups.Bound
                    ? Safe(NetGroups.Line())
                    : Safe(NetGroups.Unavailable)
            });

            if (!hosting)
            {
                bool healthy, pending; string detail;
                NetHorde.Diagnose(out healthy, out pending, out detail);
                items.Add(new Item
                {
                    Label = "尸潮", Ok = healthy, Pending = pending, Detail = detail
                });
            }
            else if (NetRoom.Count == 0)
                items.Add(new Item
                {
                    Label = "尸潮", Ok = false, Pending = true,
                    Detail = "客人加入后启用并验证尸潮转发"
                });
            else
                items.Add(new Item
                {
                    Label = "尸潮", Ok = NetHorde.HostHook,
                    Detail = NetHorde.HostHook ? "房主生成并转发尸潮"
                        : "房主尸潮转发钩子未接入"
                });

            items.Add(GuestOnly(hosting, "原生建造菜单",
                NetNative.Installed,
                NetNative.Installed
                    ? NetNative.HookCount + " 处钩子 · 已下单 " + NetNative.Routed
                        + (NetNative.Failed > 0 ? " · 失败 " + NetNative.Failed : "")
                    : Safe(NetNative.Unavailable),
                Safe(NetNative.Unavailable)));

            items.Add(GuestOnly(hosting, "输入守卫",
                NetInputGuard.Installed,
                NetInputGuard.Installed ? "已启" : "未启",
                "未启（客机可以本地改世界）"));

            items.Add(new Item
            {
                Label = "本地先执行",
                Ok = true,
                Detail = "已本地执行 " + NetPatches.LocalOrders + " 单 · 待确认 "
                         + NetPredict.PendingCount,
                NotNeeded = false
            });

            items.Add(GuestOnly(hosting, "库房镜像",
                NetMirror.Seen && NetMirror.LastReason == null, NetMirror.Line(),
                NetMirror.Seen ? Safe(NetMirror.LastReason) : "房主数据还没到"));

            // Two hooks: the native create-squad button (guest orders travel to the host)
            // and the finished-squad ownership. One of them missing means a player can
            // press the button and get nothing, which is exactly the silent failure this
            // page exists to name.
            items.Add(new Item
            {
                Label = "兵营训练",
                Ok = NetRecruit.HookCount >= 2,
                Detail = NetRecruit.HookCount >= 2
                    ? (hosting
                        ? "原生按钮 + 完工归属 · 已接管"
                        : "点自己的兵营 → 原生「创建小队」，武器/技能按你选的来")
                    : "只接管 " + NetRecruit.HookCount + " 处，招兵可能没反应"
            });

            bool hostBaseWaiting = hosting && NetRoom.Count == 0
                && NetBases.Of(NetPatches.CurrentSeat) != null;
            items.Add(new Item
            {
                Label = "双基地",
                Ok = hostBaseWaiting || BasesReady(hosting, NetPatches.CurrentSeat, NetPeerRegistry.ActiveOwners()),
                Pending = hostBaseWaiting,
                Detail = BaseDetail(hosting),
                NotNeeded = false
            });

            items.Add(HostOnly(hosting, "同步开销",
                true,
                NetPerf.Report() + "（" + NetPerf.Budget() + "）",
                "房主不测开销"));

            items.Add(GuestOnly(hosting, "本机时钟",
                !NetFreeze.Frozen,
                NetFreeze.Frozen
                    ? "时钟绑不上，本机世界已停（只能看）"
                    : (NetClock.Bound ? "跟随房主（世界在跑，判定以房主为准）"
                                      : "未跟随"),
                Safe(NetFreeze.Unavailable)));

            return items;
        }

        /// <summary>
        /// A room is not ready merely because the host has a headquarters. Every active
        /// seat must have its own live base; otherwise the guest is still in the native
        /// HQ picker and all of its economy/ownership calls are still single-player.
        /// </summary>
        public static bool BasesReady(bool hosting, string currentSeat, IEnumerable<string> activeOwners)
        {
            if (string.IsNullOrEmpty(currentSeat) || NetBases.Of(currentSeat) == null) return false;
            if (activeOwners == null) return true;
            foreach (string owner in activeOwners)
                if (!string.IsNullOrEmpty(owner) && NetBases.Of(owner) == null) return false;
            return true;
        }

        private static string BaseDetail(bool hosting)
        {
            string mine = NetPatches.CurrentSeat;
            if (NetBases.Of(mine) == null)
            {
                if (!hosting && (NetHeadquarters.Selecting || NetHeadquarters.Pending))
                    return "正在选择并等待房主确认你的总部";
                return "你还没有确认自己的总部";
            }
            if (hosting && NetRoom.Count == 0)
                return NetBases.Line() + "（客人加入后检查第二基地）";
            List<string> owners = NetPeerRegistry.ActiveOwners();
            for (int i = 0; i < owners.Count; i++)
                if (NetBases.Of(owners[i]) == null)
                    return "还有玩家没有确认总部";
            return NetBases.Line() + (NetBasesPatches.Applied ? "（钩子已装）" : "（未装）");
        }

        /// <summary>A layer only the guest uses: on the host it is simply not needed.</summary>
        private static Item GuestOnly(bool hosting, string label, bool ok, string detail,
                                      string why)
        {
            if (!hosting)
                return new Item { Label = label, Ok = ok, Detail = ok ? detail : why };
            return new Item
            {
                Label = label,
                Ok = true,
                Detail = "房主不用",
                NotNeeded = true
            };
        }

        /// <summary>A layer only the host uses: on the guest it is simply not needed.</summary>
        private static Item HostOnly(bool hosting, string label, bool ok, string detail,
                                     string why)
        {
            if (hosting)
                return new Item { Label = label, Ok = ok, Detail = ok ? detail : why };
            return new Item
            {
                Label = label,
                Ok = true,
                Detail = "客机不用",
                NotNeeded = true
            };
        }

        // ---------------------------------------------------------- presentation

        /// <summary>How many layers that this role needs are not working.</summary>
        public static int Problems(bool hosting)
        {
            List<Item> items = Collect(hosting);
            int n = 0;
            for (int i = 0; i < items.Count; i++)
                // A row the current role does not need must not be counted as a fault:
                // "会话" is excused for a host waiting alone, and role-only layers are
                // already marked NotNeeded where they are built.
                if (!items[i].NotNeeded && !items[i].Pending && !items[i].Ok) n++;
            return n;
        }

        /// <summary>One line for the status bar; empty while everything that matters works.</summary>
        public static string Verdict(bool hosting)
        {
            // The status bar refreshes four times a second and Collect() builds every
            // layer row with its own reflection probe. The verdict only changes when a
            // layer's health changes, so it is recomputed at a slower cadence.
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (hosting)
            {
                if (now - _hostVerdictAt < VerdictCacheTicks) return _hostVerdict;
                _hostVerdictAt = now;
                _hostVerdict = BuildVerdict(true);
                return _hostVerdict;
            }
            if (now - _guestVerdictAt < VerdictCacheTicks) return _guestVerdict;
            _guestVerdictAt = now;
            _guestVerdict = BuildVerdict(false);
            return _guestVerdict;
        }

        private static string BuildVerdict(bool hosting)
        {
            int problems = Problems(hosting);
            if (problems == 0) return "";
            return "自检 " + problems + " 项异常（Esc → 基地与联机 → 概览 → 联机自检）";
        }

        /// <summary>
        /// The page shown from the room overview.
        ///
        /// It lists only what is broken. A healthy room used to print twenty rows of
        /// internals - "建筑目录 ✓ 工地 ✓ 施工队 ✓" - which reads as a checklist the
        /// player is somehow responsible for. Normal is now one line; details appear
        /// exactly when there is something to act on.
        /// </summary>
        public static string Page(bool hosting)
        {
            List<Item> items = Collect(hosting);
            List<Item> broken = new List<Item>();
            List<Item> pending = new List<Item>();
            int fine = 0;
            for (int i = 0; i < items.Count; i++)
            {
                Item item = items[i];
                if (item.NotNeeded) { fine++; continue; }
                if (item.Pending) { pending.Add(item); continue; }
                if (item.Ok) { fine++; continue; }
                broken.Add(item);
            }
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("联机自检　" + (hosting ? "房主" : "客机"));
            sb.AppendLine("联机自动同步，沿用本机画面设置。");
            if (hosting)
            {
                foreach (var guest in NetRoom.Snapshot)
                {
                    if (!guest.Session.Active) continue;
                    string queued = guest.Session.OrderQueueTimes?.Summary("房主等候处理来自" + NetPeerRegistry.NameOf(guest.Owner) + "的指令");
                    if (!string.IsNullOrEmpty(queued)) sb.AppendLine(queued);
                }
            }
            else if (NetPatches.SessionActive)
            {
                sb.AppendLine(NetPatches.NetworkLine(false));
                NetPatches.AppendGuestTimings(sb);
            }
            sb.AppendLine();
            if (broken.Count == 0 && pending.Count == 0)
            {
                sb.AppendLine("✓ 全部就绪，可以放心玩。");
                sb.AppendLine();
                sb.AppendLine("点击官方弹窗里的「知道了」关闭这一页。");
                return sb.ToString();
            }
            sb.AppendLine(broken.Count > 0 ? "！有 " + broken.Count + " 项没起来：" : "已接入的联机链路正常，部分项目等待游戏内样本：");
            sb.AppendLine();
            for (int i = 0; i < broken.Count; i++)
            {
                sb.Append("！ ");
                sb.Append(Pad(Safe(broken[i].Label), 7));
                sb.Append("　");
                sb.AppendLine(Safe(broken[i].Detail));
            }
            if (pending.Count > 0)
            {
                if (broken.Count > 0) sb.AppendLine();
                foreach (Item item in pending)
                    sb.AppendLine(Safe(item.Label) + "　" + Safe(item.Detail));
            }
            sb.AppendLine();
            sb.AppendLine("其余 " + fine + " 项正常。" + (broken.Count > 0 ? "把这一页发给我就能定位；" : "")
                          + "点击官方弹窗里的「知道了」关闭。");
            return sb.ToString();
        }

        private static string Safe(string text)
        {
            return string.IsNullOrEmpty(text) ? "—" : text;
        }

        /// <summary>Pad by display width: CJK counts as two columns.</summary>
        private static string Pad(string text, int width)
        {
            int used = 0;
            for (int i = 0; i < text.Length; i++)
                used += text[i] > 0x2E80 ? 2 : 1;
            if (used >= width) return text;
            return text + new string(' ', width - used);
        }
    }
}
