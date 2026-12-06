using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using IFZ.ModPack;

internal static class WarCaptureRegressionTests
{
    private const BindingFlags Static = BindingFlags.NonPublic | BindingFlags.Static;
    private const BindingFlags Instance = BindingFlags.NonPublic | BindingFlags.Instance;

    public static void Run(Action<string, bool, string> check)
    {
        Func<List<GroupState>> previousSnapshot = NetWar.Snapshot;
        Action<string, string, string, NetWar.CaptureTarget> previousCapture = NetWar.OnCapture;
        Action<string, int> previousScore = NetWar.OnScore;
        try
        {
            HeadquartersTransfer(check, false);
            HeadquartersTransfer(check, true);
            Defenders(check, false, false);
            Defenders(check, false, true);
            Defenders(check, true, false);
            Defenders(check, true, true);
            ChangingAttacker(check, false);
            ChangingAttacker(check, true);
            PeacefulWorkload(check);
            CaptureFeedback(check, false);
            CaptureFeedback(check, true);
        }
        finally
        {
            NetWar.Reset();
            NetBases.Reset();
            NetCoop.Reset();
            NetPact.Reset();
            NetPeerRegistry.Reset();
            NetWar.Snapshot = previousSnapshot;
            NetWar.OnCapture = previousCapture;
            NetWar.OnScore = previousScore;
        }
    }

    private static void Room()
    {
        NetWar.Reset();
        NetBases.Reset();
        NetCoop.Reset();
        NetPact.Reset();
        NetPeerRegistry.Reset();
        for (int i = 0; i < 4; i++) NetPeerRegistry.Join("war-player-" + i);
        NetWar.OnCapture = null;
        NetWar.OnScore = null;
        NetPact.SetTruce("p1", "p2", false);
        NetCoop.NoteSquadOwner(802, "p2");
        NetCoop.NoteSquadOwner(803, "p3");
        NetCoop.NoteSquadOwner(801, "p1");
    }

    private static GroupState Group(int handle)
    { return new GroupState { Handle = handle, Members = 4, X = 0f, Z = 0f }; }

    private static void HeadquartersTransfer(Action<string, bool, string> check, bool onlyWarehouse)
    {
        Room();
        var original = new WarehouseController();
        var destination = new WarehouseController();
        var structure = new Warehouse(original);
        original.Add(structure);
        if (!onlyWarehouse) original.Add(new object());
        NetBases.Register("war-hq", "p1", 0f, 0f, structure);
        string reportedOldOwner = null;
        int notices = 0, awards = 0;
        NetWar.OnCapture = delegate(string key, string owner, string previous, NetWar.CaptureTarget targetKind)
        { notices++; reportedOldOwner = previous; };
        NetWar.OnScore = delegate { awards++; };
        NetWar.Snapshot = delegate { return new List<GroupState> { Group(802) }; };
        using (var native = new NativePurses(original, destination))
        {
            int captured = NetWar.Tick(NetWar.CaptureSeconds);
            if (onlyWarehouse)
                check("总部争夺：原生拒绝转移唯一库房时保留属主和钱包且不记功",
                    captured == 0 && NetWar.Captures == 0 && NetWar.ScoreOf("p2") == 0
                    && notices == 0 && awards == 0 && NetBases.Find("war-hq").Owner == "p1"
                    && original.Contains(structure) && !destination.Contains(structure)
                    && structure.Consumer == original, "拒绝原生交接必须拒绝占领");
            else
                check("总部争夺：先交接真实仓库和消费者再改属主并准确通知旧主人",
                    captured == 1 && NetWar.Captures == 1 && NetWar.ScoreOf("p2") == 50
                    && notices == 1 && awards == 1 && reportedOldOwner == "p1"
                    && NetBases.Find("war-hq").Owner == "p2"
                    && !original.Contains(structure) && destination.Contains(structure)
                    && structure.Consumer == destination, "成功通知、战功和原生归属必须一致");
        }
    }

    private static void Defenders(Action<string, bool, string> check, bool controlled, bool ally)
    {
        Room();
        if (ally)
        {
            NetPact.TryOfferAlliance("p1", "p3");
            NetPact.TryAcceptAlliance("p3", "p1");
        }
        const string key = "war-defended";
        if (controlled) NetCoop.RegisterControlledStructure(key, "p1", 0f, 0f, null);
        else NetBases.Register(key, "p1", 0f, 0f, null);
        var groups = new List<GroupState> { Group(802) };
        NetWar.Snapshot = delegate { return groups; };
        NetWar.Tick(120f);
        bool pressureStarted = NetWar.PressureOn(key) == 120f;
        groups.Add(Group(ally ? 803 : 801));
        int captures = NetWar.Tick(30f);
        string owner = controlled ? NetCoop.StructureOwner(key) : NetBases.Find(key).Owner;
        check((controlled ? "普通建筑" : "总部") + (ally ? "：同盟援军在场会打断围攻" : "：守方小队在场会打断围攻"),
            pressureStarted && captures == 0 && owner == "p1"
            && NetWar.PressureOn(key) == 0f && NetWar.AttackerOn(key) == "",
            "有效守军清除占领压力和攻击者，不允许后续偷走建筑");
    }

    private static void ChangingAttacker(Action<string, bool, string> check, bool controlled)
    {
        Room();
        NetPact.SetTruce("p1", "p3", false);
        const string key = "war-changing";
        if (controlled) NetCoop.RegisterControlledStructure(key, "p1", 0f, 0f, null);
        else NetBases.Register(key, "p1", 0f, 0f, null);
        var groups = new List<GroupState> { Group(802) };
        NetWar.Snapshot = delegate { return groups; };
        NetWar.Tick(NetWar.CaptureSeconds - 1f);
        groups[0] = Group(803);
        int captures = NetWar.Tick(2f);
        string owner = controlled ? NetCoop.StructureOwner(key) : NetBases.Find(key).Owner;
        check((controlled ? "普通建筑" : "总部") + "：换一名围攻玩家必须重新累计占领时间",
            captures == 0 && owner == "p1" && NetWar.PressureOn(key) == 2f
            && NetWar.AttackerOn(key) == "p3", "新攻击者不能继承上一人的299秒进度");
    }

    private sealed class ControlledBuilding
    { public bool IsRuined { get; set; } }

    private static void CaptureFeedback(Action<string, bool, string> check, bool headquarters)
    {
        FieldInfo mySeat = typeof(NetPatches).GetField("_mySeat", Static);
        object savedSeat = mySeat.GetValue(null);
        try
        {
            Room();
            // Keep the actual production callback installed by Apply, while arranging a real siege.
            NetPatches.Apply(new ModPackConfig { Multiplayer = new MultiplayerSection { Enabled = true } });
            mySeat.SetValue(null, "p1");
            NetEvents.Reset();
            var original = new WarehouseController();
            var destination = new WarehouseController();
            var structure = new Warehouse(original);
            original.Add(structure); original.Add(new object());
            if (headquarters) NetBases.Register("feedback-hq", "p1", 0f, 0f, structure);
            else NetCoop.RegisterControlledStructure("feedback-workshop", "p1", 0f, 0f, null);
            NetWar.Snapshot = delegate { return new List<GroupState> { Group(802) }; };
            using (var purses = new NativePurses(original, destination))
            {
                int captured = NetWar.Tick(NetWar.CaptureSeconds);
                string notice = NetPatches.NoticeLine();
                string feed = NetEvents.Count > 0 ? NetEvents.Line(NetEvents.All[0]) : "";
                check(headquarters ? "Capture feedback: losing a headquarters reports the headquarters and recovery step"
                    : "Capture feedback: losing an ordinary building never reports a lost headquarters",
                    captured == 1 && NetEvents.Count == 1
                        && (headquarters ? notice.Contains("总部") && notice.Contains("认领") && feed.Contains("总部")
                            : notice.Contains("建筑") && !notice.Contains("总部") && !notice.Contains("认领")
                                && feed.Contains("建筑") && !feed.Contains("总部")),
                    "captures=" + captured + " notice=" + notice + " feed=" + feed);
                if (!headquarters && NetEvents.Count == 1)
                {
                    NetEvents.Item received = NetEvents.Decode(NetEvents.Encode(NetEvents.All[0]).Payload);
                    check("Capture feedback: guests receive the same ordinary-building event type",
                        NetEvents.Line(received).Contains("建筑") && !NetEvents.Line(received).Contains("总部"),
                        NetEvents.Line(received));
                }
            }
        }
        finally
        {
            NetPatches.RemoveAll();
            mySeat.SetValue(null, savedSeat);
        }
    }

    private static void PeacefulWorkload(Action<string, bool, string> check)
    {
        Room();
        NetPact.SetTruce("p1", "p2", true);
        const string key = "peaceful-building";
        NetCoop.RegisterControlledStructure(key, "p1", 0f, 0f, null);
        int snapshots = 0;
        NetWar.Snapshot = delegate { snapshots++; return new List<GroupState> { Group(802) }; };
        NetWar.Tick(1f);
        check("Siege workload: a peaceful room never forces a group snapshot",
            snapshots == 0 && NetWar.PressureOn(key) == 0f, "snapshots=" + snapshots);

        NetPact.SetTruce("p1", "p2", false); snapshots = 0;
        NetWar.Tick(120f);
        check("Siege workload: declared war still advances the normal siege",
            snapshots == 1 && NetWar.PressureOn(key) == 120f && NetWar.AttackerOn(key) == "p2",
            "snapshots=" + snapshots + " pressure=" + NetWar.PressureOn(key));
        NetWar.Tick(0f);
        check("Siege workload: pause does not sample or advance a siege",
            snapshots == 1 && NetWar.PressureOn(key) == 120f, "the gameplay clock remains authoritative");

        NetWar.Award("p2", 7);
        NetPact.SetTruce("p1", "p2", true); snapshots = 0;
        var ruined = new ControlledBuilding();
        NetCoop.RegisterControlledStructure("peaceful-ruin", "p1", 500f, 500f, ruined);
        int revision = NetCoop.OwnershipRevision;
        typeof(NetCoop).GetField("_worldDirty", Static).SetValue(null, false);
        ruined.IsRuined = true;
        NetWar.Tick(1f);
        check("Siege workload: ceasefire clears pressure without collecting groups",
            snapshots == 0 && NetWar.PressureOn(key) == 0f && NetWar.AttackerOn(key) == ""
                && NetWar.ScoreOf("p2") == 7, "snapshots=" + snapshots + "; war score is retained");
        check("Siege workload: peaceful ticks still prune ruined ownership and mark the world dirty",
            !NetCoop.ExportStructureOwners().ContainsKey("peaceful-ruin")
                && NetCoop.OwnershipRevision == revision + 1
                && (bool)typeof(NetCoop).GetField("_worldDirty", Static).GetValue(null),
            "ownership replication and persistence cannot retain the demolished building");

        NetPact.SetTruce("p1", "p2", false);
        NetWar.Tick(299f);
        bool stillOwned = NetCoop.StructureOwner(key) == "p1" && NetWar.PressureOn(key) == 299f;
        int captured = NetWar.Tick(1f);
        check("Siege workload: renewed war requires all 300 game seconds before capture",
            stillOwned && captured == 1 && NetCoop.StructureOwner(key) == "p2"
                && NetWar.Captures == 1 && NetWar.ScoreOf("p2") == 57,
            "the new war cannot inherit pressure from before the ceasefire");

        Room();
        NetPact.TryOfferAlliance("p2", "p3"); NetPact.TryAcceptAlliance("p3", "p2");
        NetCoop.RegisterControlledStructure("coalition-building", "p1", 0f, 0f, null); snapshots = 0;
        NetWar.Snapshot = delegate { snapshots++; return new List<GroupState> { Group(803) }; };
        int alliedCapture = NetWar.Tick(300f);
        check("Siege workload: an allied attacker still captures through a coalition war",
            snapshots == 1 && alliedCapture == 1 && NetCoop.StructureOwner("coalition-building") == "p3",
            "room peace is derived from the complete war table");
    }

    private sealed class WarehouseDraft
    {
        public bool HasStorageModule { get { return true; } }
        public bool IsStockroom { get { return true; } }
        public bool IsPrivateStockroom { get { return false; } }
    }

    private sealed class Warehouse
    {
        private WarehouseController _stockroomsController;
        public Warehouse(WarehouseController controller) { _stockroomsController = controller; }
        public WarehouseDraft Draft { get; } = new WarehouseDraft();
        public WarehouseController Consumer { get { return _stockroomsController; } }
    }

    private sealed class WarehouseController
    {
        private readonly HashSet<object> _stockrooms = new HashSet<object>();
        public void Add(object structure) { _stockrooms.Add(structure); }
        public bool Contains(object structure) { return _stockrooms.Contains(structure); }
        private void TryAddStockroom(object structure) { _stockrooms.Add(structure); }
        private void RemoveStockroom(object structure)
        { if (_stockrooms.Count != 1) _stockrooms.Remove(structure); }
    }

    private sealed class NativePurses : IDisposable
    {
        private readonly Dictionary<FieldInfo, object> _fields = new Dictionary<FieldInfo, object>();
        private readonly IDictionary _purses;
        private readonly Dictionary<object, object> _previous = new Dictionary<object, object>();
        private readonly string _owner;

        public NativePurses(WarehouseController original, WarehouseController destination)
        {
            _owner = NetTreasury.CurrentOwner;
            _purses = (IDictionary)typeof(NetTreasury).GetField("Purses", Static).GetValue(null);
            foreach (DictionaryEntry entry in _purses) _previous[entry.Key] = entry.Value;
            _purses.Clear();
            Set("_typesResolved", true);
            Set("_stockroomsType", typeof(WarehouseController));
            Set("_tryAddStockroom", typeof(WarehouseController).GetMethod("TryAddStockroom", Instance));
            Set("_removeStockroom", typeof(WarehouseController).GetMethod("RemoveStockroom", Instance));
            Set("_stockrooms", typeof(WarehouseController).GetField("_stockrooms", Instance));
            _purses["p1"] = Seat(original);
            _purses["p2"] = Seat(destination);
        }

        private void Set(string name, object value)
        {
            FieldInfo field = typeof(NetTreasury).GetField(name, Static);
            _fields[field] = field.GetValue(null);
            field.SetValue(null, value);
        }

        private static object Seat(object controller)
        {
            Type type = typeof(NetTreasury).GetNestedType("Seat", BindingFlags.NonPublic);
            object seat = Activator.CreateInstance(type, true);
            type.GetField("Native").SetValue(seat, true);
            type.GetField("Controller").SetValue(seat, controller);
            return seat;
        }

        public void Dispose()
        {
            foreach (var field in _fields) field.Key.SetValue(null, field.Value);
            _purses.Clear();
            foreach (var pair in _previous) _purses[pair.Key] = pair.Value;
            NetTreasury.Enter(_owner);
        }
    }
}
