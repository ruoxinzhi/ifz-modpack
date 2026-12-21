using System;
using System.Collections.Generic;
using System.Reflection;
using IFZ.ModPack;

internal static class FullAuditBaseLifecycleRegressionTests
{
    private const BindingFlags Hidden = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private sealed class Headquarters : UnityEngine.Object
    {
        internal bool Ruined, Demolished;
        internal int Reads;
        public bool IsRuined { get { Reads++; return Ruined; } }
        public bool IsDemolished { get { Reads++; return Demolished; } }
    }
    private sealed class CurrentHeadquarters : UnityEngine.Object
    {
        public int State;
        public bool IsRuined { get { return false; } }
        public bool IsDemolishedOrRubble { get { return State == 9 || State == 10; } }
    }

    internal static void Run(Action<string, bool, string> check)
    {
        var records = (List<NetBases.Base>)NetBases.All;
        var savedRecords = new List<NetBases.Base>(records);
        List<NetPeer> savedPeers = NetPeerRegistry.Snapshot();
        var saved = new Dictionary<FieldInfo, object>();
        foreach (Type type in new[] { typeof(NetBases), typeof(NetBasesPatches) })
            foreach (FieldInfo field in type.GetFields(Hidden))
                if (!field.IsInitOnly && !field.IsLiteral) saved[field] = field.GetValue(null);
        try
        {
            typeof(NetBasesPatches).GetField("_isRuined", Hidden).SetValue(null, typeof(Headquarters).GetProperty("IsRuined"));
            NetBasesPatches.Active = () => true; NetBasesPatches.CurrentDay = () => 31;
            NetBases.Reset();
            var last = new Headquarters { Ruined = true };
            NetBases.Base lastRecord = NetBases.Register("last-base", "p0", 0, 0, last);
            bool nativeEndingAllowed = NetBasesPatches.HandleHqFallenPrefix();
            check("Base lifecycle: the synchronous native last-HQ callback observes its ruined state before the frame watcher",
                nativeEndingAllowed && !lastRecord.Alive && lastRecord.FallenDay == 31 && NetBases.ShouldLose(),
                "nativeAllowed=" + nativeEndingAllowed + " alive=" + lastRecord.Alive);
            int revision = NetBases.Revision;
            check("Base lifecycle: repeated native loss callbacks do not record the same fall twice",
                NetBasesPatches.HandleHqFallenPrefix() && NetBasesPatches.Watch() == 0 && NetBases.Revision == revision,
                "revision=" + NetBases.Revision + " expected=" + revision);

            foreach (int state in new[] { 9, 10 })
            {
                NetBases.Reset();
                var current = new CurrentHeadquarters();
                NetBases.Base currentRecord = NetBases.Register("current-base-" + state, "p0", 0, 0, current);
                typeof(NetBasesPatches).GetField("_isRuined", Hidden).SetValue(null,
                    typeof(CurrentHeadquarters).GetProperty("IsRuined"));
                check("Current game HQ: a standing base survives the native state watcher",
                    NetBasesPatches.Watch() == 0 && currentRecord.Alive, "state=" + state);
                current.State = state;
                check("Current game HQ: living demolition/rubble state " + state + " records a fall once",
                    GameBridge.Alive(current) && NetBasesPatches.Watch() == 1 && !currentRecord.Alive
                        && currentRecord.FallenDay == 31 && NetBases.ShouldLose() && NetBasesPatches.Watch() == 0,
                    "alive=" + currentRecord.Alive);
            }
            typeof(NetBasesPatches).GetField("_isRuined", Hidden).SetValue(null, typeof(Headquarters).GetProperty("IsRuined"));

            NetBases.Reset();
            var legacyDemolition = new Headquarters { Demolished = true };
            NetBases.Base legacyRecord = NetBases.Register("legacy-demolition-base", "p0", 0, 0, legacyDemolition);
            check("Base lifecycle: a supported legacy demolition predicate still records a native base fall",
                NetBasesPatches.Watch() == 1 && !legacyRecord.Alive && legacyRecord.FallenDay == 31,
                "alive=" + legacyRecord.Alive);

            NetBases.Reset();
            var fallen = new Headquarters { Ruined = true }; var standing = new Headquarters();
            NetBases.Base one = NetBases.Register("one-fallen", "p0", 0, 0, fallen);
            NetBases.Base two = NetBases.Register("one-standing", "p1", 30, 30, standing);
            bool prematureEnd = NetBasesPatches.HandleHqFallenPrefix();
            check("Base lifecycle: a native HQ callback still preserves the other colony and its horde target",
                !prematureEnd && !one.Alive && two.Alive && NetBases.AliveCount == 1 && NetBases.TargetOwner(0) == "p1",
                "nativeAllowed=" + prematureEnd + " alive=" + NetBases.AliveCount);

            NetBases.Reset();
            var destroyed = new Headquarters();
            NetBases.Base ghost = NetBases.Register("destroyed-base", "p7", 5, 7, destroyed);
            UnityEngine.Object.Destroy(destroyed);
            int removed = NetBasesPatches.Watch();
            check("Base lifecycle: a destroyed Unity HQ cannot remain standing after its native state was cleared",
                removed == 1 && !ghost.Alive && ghost.Structure == null && ghost.FallenDay == 31
                    && NetBases.TargetOwner(0) == null && NetBases.ShouldLose() && destroyed.Reads == 0,
                "removed=" + removed + " alive=" + ghost.Alive + " nativeReads=" + destroyed.Reads);

            NetBases.Reset();
            NetBases.Base unbound = NetBases.Register("loading-base", "p3", 0, 0, null);
            check("Base lifecycle: a restored HQ awaiting native rebinding is not inferred dead from a null reference",
                NetBasesPatches.Watch() == 0 && unbound.Alive && unbound.FallenDay == -1, "alive=" + unbound.Alive);
            var off = new Headquarters { Demolished = true };
            NetBases.Base offRecord = NetBases.Register("offline-base", "p0", 0, 0, off);
            NetBasesPatches.Active = () => false;
            check("Base lifecycle: the inactive room leaves native endings and saved base records alone",
                NetBasesPatches.HandleHqFallenPrefix() && NetBasesPatches.Watch() == 0 && offRecord.Alive && off.Reads == 0,
                "alive=" + offRecord.Alive + " nativeReads=" + off.Reads);

            NetBases.Reset(); NetBases.Register("modern-seat-base", "p0", 0, 0, null);
            NetBases.Fallen("modern-seat-base", 31);
            string line = NetBases.Line();
            check("Base lifecycle: room status distinguishes real fallen headquarters from a room that never had one",
                line.Contains("全部失守") && !line.Equals("无基地"), line);
            NetBases.Reset();
            NetBases.Register("departed-seat-base", "p4", 0, 0, null); NetBases.Abandon("p4");
            check("Base lifecycle: an abandoned seat is not reported as a destroyed headquarters",
                NetBases.Line() == "无基地", NetBases.Line());
            NetBases.Reset();
            check("Base lifecycle: a genuinely empty room retains its no-headquarters status",
                NetBases.Line() == "无基地", NetBases.Line());

            NetPeerRegistry.Reset(); NetPeerRegistry.StartHost("host", "legacy-seat-test");
            NetBases.Import(new List<NetBases.SaveData>
            {
                new NetBases.SaveData { Key = "legacy-host-hq", Owner = NetBases.HostOwner, Alive = true, X = 12f, Z = 34f }
            });
            NetBases.Base legacyHost = NetBases.Find("legacy-host-hq");
            bool migrated = NetBases.MigrateLegacyHostSeat("p0");
            check("Base lifecycle: opening a modern p0 host migrates the saved legacy host base onto its live seat",
                migrated && legacyHost != null && legacyHost.Owner == "p0" && NetBases.Of("p0") == legacyHost
                    && NetBases.Of(NetBases.HostOwner) == null,
                legacyHost == null ? "base disappeared" : "owner=" + legacyHost.Owner);
        }
        finally
        {
            NetPeerRegistry.ApplyRoster(savedPeers);
            records.Clear(); records.AddRange(savedRecords);
            foreach (var field in saved) field.Key.SetValue(null, field.Value);
        }
    }
}
