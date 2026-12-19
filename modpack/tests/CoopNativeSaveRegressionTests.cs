using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using IFZ.ModPack;

internal static class CoopNativeSaveRegressionTests
{
    private const BindingFlags Private = BindingFlags.Static | BindingFlags.NonPublic;

    private static object Persistence(string name, params object[] arguments)
    {
        if (name == "NativeSavedPostfix" && arguments.Length == 2 && object.Equals(arguments[0], true))
            CommitNativeSave((string)arguments[1]);
        return typeof(GameplayPersistence).GetMethod(name,
            BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic).Invoke(null, arguments);
    }

    private static void CommitNativeSave(string native)
    {
        string temporary = Path.Combine(UnityEngine.Application.persistentDataPath, "TempSaves", Path.GetFileName(native));
        if (Directory.Exists(temporary)) Directory.Delete(temporary, true);
        Directory.CreateDirectory(temporary);
        File.WriteAllText(Path.Combine(temporary, "info.json"), "{}");
        if (File.Exists(Path.Combine(native, "data.json")))
            File.Copy(Path.Combine(native, "data.json"), Path.Combine(temporary, "data.json"));
        GameplayPersistence.NativeSnapshotPreparedPostfix(temporary);
        if (Directory.Exists(native) && GameplayPersistence.NativeSnapshotDeletePrefix(native)) Directory.Delete(native, true);
        Directory.CreateDirectory(Path.GetDirectoryName(native));
        if (GameplayPersistence.NativeSnapshotMovePrefix(temporary, native)) Directory.Move(temporary, native);
    }

    private static void Seed(float wood, string headquarters)
    {
        NetCoop.Reset(); NetCoop.Arm(); NetBases.Reset();
        NetCoop.Enter("p2"); NetTreasury.Set("res_wood", wood);
        NetBases.Register(headquarters, "p2", 15f, 25f, null);
    }

    private static bool Restore(string directory, float wood, string headquarters)
    {
        NetCoop.Load(directory); NetCoop.Enter("p2");
        NetBases.Base home = NetBases.Find(headquarters);
        return Math.Abs(NetTreasury.Get("res_wood") - wood) < 0.001f
            && home != null && home.Owner == "p2";
    }

    private static Dictionary<string, string> Files(string directory)
    {
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        if (Directory.Exists(directory))
            foreach (string path in Directory.GetFiles(directory)) files[Path.GetFileName(path)] = File.ReadAllText(path);
        return files;
    }

    private static bool EqualFiles(Dictionary<string, string> expected, string directory)
    {
        Dictionary<string, string> actual = Files(directory);
        if (expected.Count != actual.Count) return false;
        foreach (KeyValuePair<string, string> file in expected)
        {
            string text;
            if (!actual.TryGetValue(file.Key, out text) || text != file.Value) return false;
        }
        return true;
    }

    public static void Run(Action<string, bool, string> check)
    {
        RegressionLifecycle.OpenNetworkWork();
        string root = Path.Combine(Path.GetTempPath(), "ifz-coop-native-save-" + Guid.NewGuid().ToString("N"));
        string previousRoot = UnityEngine.Application.persistentDataPath;
        string previousData = UnityEngine.Application.dataPath;
        string previousSave = Ifz.SaveHandler.LastMapPlayed;
        bool previousNewGame = Ifz.SaveHandler.NewGameNoSave;
        bool previousMarked = Ifz.SaveHandler.MarkedToLoadSave;
        bool previousStarted = ZenjectExtensions.Installers.GameInitializer.IsGameStarted;
        FieldInfo hosting = typeof(NetPatches).GetField("_hosting", Private);
        FieldInfo tracked = typeof(NetPatches).GetField("_coopSaveSessionTracked", Private);
        FieldInfo session = typeof(NetPatches).GetField("_session", Private);
        FieldInfo types = typeof(NetTreasury).GetField("_typesResolved", Private);
        object previousHosting = hosting.GetValue(null), previousTypes = types.GetValue(null);
        object previousTracked = tracked.GetValue(null);
        object previousSession = session.GetValue(null);
        string nativeA = Path.Combine(root, "Saves", "save-A");
        string nativeB = Path.Combine(root, "Saves", "save-B");
        string sidecarA = Path.Combine(root, "IFZ.ModPack", "Saves", "save-A");
        string sidecarB = Path.Combine(root, "IFZ.ModPack", "Saves", "save-B");
        var config = new ModPackConfig { Enabled = true, Multiplayer = new MultiplayerSection { Enabled = true } };
        try
        {
            UnityEngine.Application.persistentDataPath = root;
            UnityEngine.Application.dataPath = Path.Combine(root, "GameData");
            ZenjectExtensions.Installers.GameInitializer.IsGameStarted = true;
            Ifz.SaveHandler.LastMapPlayed = "save-A";
            Ifz.SaveHandler.NewGameNoSave = false; Ifz.SaveHandler.MarkedToLoadSave = false;
            types.SetValue(null, false); hosting.SetValue(null, true); tracked.SetValue(null, false); session.SetValue(null, null);
            Persistence("Apply", config);
            SaveAnnouncements(check, nativeA);

            Seed(271f, "saved-A-home");
            NetTrade.Import(new List<NetTrade.Convoy>
            {
                new NetTrade.Convoy { Id = 77, Owner = "p2", Target = "p0", Leg = 1, State = 0,
                    Cargo = new Dictionary<string, float> { { "res_wood", 19f } } }
            });
            Persistence("NativeSavePrefix");
            Seed(12f, "later-home");
            Persistence("NativeSavedPostfix", true, nativeA);
            bool frozen = Restore(sidecarA, 271f, "saved-A-home");
            check("Coop native save: successful game save commits the frozen colony and purse",
                frozen && NetBases.Find("later-home") == null,
                "the completed native save must not contain the later world or later purse balance");
            check("Coop native save: convoys retain their frozen owner route leg and cargo on reload",
                NetTrade.Count == 1 && NetTrade.All[0].Id == 77
                    && NetTrade.All[0].Owner == "p2" && NetTrade.All[0].Target == "p0"
                    && NetTrade.All[0].Leg == 1 && NetTrade.All[0].Cargo.Count == 1
                    && NetTrade.All[0].Cargo["res_wood"] == 19f,
                "native completion must restore the convoy frozen at save start after the live trade state has changed");

            Seed(271f, "saved-A-home"); NetCoop.Save(sidecarA);
            Dictionary<string, string> goodFiles = Files(sidecarA);
            Seed(19f, "failed-home");
            Persistence("NativeSavePrefix"); Persistence("NativeSavedPostfix", false, nativeA);
            check("Coop native save: failed game save preserves every previous sidecar byte",
                EqualFiles(goodFiles, sidecarA),
                "a failed or cancelled native save must not commit colony or purse changes");

            Seed(314f, "overwrite-home");
            Ifz.SaveHandler.NewGameNoSave = true;
            Persistence("NativeSavePrefix");
            Ifz.SaveHandler.NewGameNoSave = false;
            Persistence("NativeSavedPostfix", true, nativeA);
            check("Coop native save: new game may overwrite the previously selected native save",
                Restore(sidecarA, 314f, "overwrite-home"),
                "the successful native target is authoritative even when its ID equals the previous world's ID");

            Seed(311f, "async-A-home"); Persistence("NativeSavePrefix");
            var releaseFirst = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Task first = Task.Run(async delegate
            {
                await releaseFirst.Task; Persistence("NativeSavedPostfix", true, nativeA);
            });
            Persistence("NativeSaveScopedPostfix", new object[] { null });
            Seed(622f, "async-B-home"); Persistence("NativeSavePrefix");
            Task second = Task.Run(delegate { Persistence("NativeSavedPostfix", true, nativeB); });
            Persistence("NativeSaveScopedPostfix", new object[] { null });
            second.GetAwaiter().GetResult();
            releaseFirst.SetResult(true); first.GetAwaiter().GetResult();
            bool restoredA = Restore(sidecarA, 311f, "async-A-home");
            bool restoredB = Restore(sidecarB, 622f, "async-B-home");
            check("Coop native save: reversed asynchronous completions retain their own colony and purses",
                restoredA && restoredB,
                "save A finishes after save B; neither its colony nor purse may be reassigned by completion order");

            Seed(271f, "saved-A-home"); NetCoop.Save(sidecarA); goodFiles = Files(sidecarA);
            Seed(7f, "unsaved-home");
            Ifz.SaveHandler.LastMapPlayed = "save-A";
            hosting.SetValue(null, true); tracked.SetValue(null, false);
            typeof(NetPatches).GetMethod("Leave", Private).Invoke(null,
                new object[] { "left by player", true, false });
            check("Coop native save: leaving without saving cannot overwrite the last native snapshot",
                EqualFiles(goodFiles, sidecarA) && Restore(sidecarA, 271f, "saved-A-home"),
                "the original game remains at A, so unsaved future ownership and resources must not replace A's sidecar");

            Ifz.SaveHandler.MarkedToLoadSave = true;
            Persistence("NativeInitPostfix");
            bool clearedBeforeLoad = !NetCoop.HasSaveState && NetBases.Count == 0;
            Persistence("NativeLoadedPostfix", true);
            NetCoop.Enter("p2");
            bool nativeRestored = Math.Abs(NetTreasury.Get("res_wood") - 271f) < 0.001f
                && NetBases.Find("saved-A-home") != null;
            NetTreasury.Set("res_wood", 99f);
            Persistence("NativeLoadedPostfix", true); Persistence("Tick");
            check("Coop native load: world initialization clears old state and successful loading restores exactly once",
                clearedBeforeLoad && nativeRestored && Math.Abs(NetTreasury.Get("res_wood") - 99f) < 0.001f,
                "a repeated completion or the next update must not roll the live colony back to disk");

            config.Multiplayer.Enabled = false; Persistence("Apply", config);
            string nativeC = Path.Combine(root, "Saves", "save-C");
            string sidecarC = Path.Combine(root, "IFZ.ModPack", "Saves", "save-C");
            Persistence("NativeSavePrefix"); Persistence("NativeSavedPostfix", true, nativeC);
            check("Coop native save: a retained colony follows later game saves with multiplayer disabled",
                Restore(sidecarC, 99f, "saved-A-home"),
                "configuration toggles and closing the room do not change the native world's persistence identity");

            Ifz.SaveHandler.MarkedToLoadSave = false;
            Persistence("NativeInitPostfix");
            NetCoop.Arm();
            string freshNative = Path.Combine(root, "Saves", "fresh-world");
            Persistence("NativeSavePrefix"); Persistence("NativeSavedPostfix", true, freshNative);
            check("Coop native save: a fresh single-player world cannot inherit the previous colony",
                !NetCoop.HasSaveState && NetBases.Count == 0
                    && !File.Exists(Path.Combine(root, "IFZ.ModPack", "Saves", "fresh-world", "coop.json")),
                "arming empty multiplayer hooks is not evidence of a real cooperative colony");

            Persistence("NativeSavePrefix"); Persistence("NativeSavedPostfix", true, nativeA);
            NetCoop.Load(sidecarA);
            check("Coop native save: overwriting an old cooperative save with a fresh world clears the old colony",
                !NetCoop.HasSaveState && NetBases.Count == 0,
                "a successful native overwrite must not resurrect the replaced world's bases or purses on reload");

            Seed(271f, "saved-A-home"); NetCoop.Save(sidecarA);
            Seed(418f, "isolated-coop-home");
            using (FileStream held = File.Open(Path.Combine(sidecarA, "gameplay.json"), FileMode.Open, FileAccess.Read, FileShare.None))
            {
                Persistence("NativeSavePrefix"); Persistence("NativeSavedPostfix", true, nativeA);
            }
            check("Coop native save: a gameplay sidecar write failure cannot prevent the cooperative snapshot commit",
                Restore(sidecarA, 418f, "isolated-coop-home"),
                "the successful native save must still retain authoritative ownership and resources when gameplay.json is locked");

            Dictionary<string, string> authorityFiles = Files(sidecarA);
            Seed(733f, "guest-mirror");
            var guest = new NetSession(NetRole.Client, ModPackInfo.Version);
            typeof(NetSession).GetField("_phase", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(guest, NetPhase.Active);
            session.SetValue(null, guest);
            string guestNative = Path.Combine(root, "Saves", "guest-world");
            Persistence("NativeSavePrefix"); Persistence("NativeSavedPostfix", true, guestNative);
            Persistence("NativeSavePrefix"); Persistence("NativeSavedPostfix", true, nativeA);
            session.SetValue(null, null); guest.Dispose();
            check("Coop native save: an active guest cannot persist its shadow world as authority",
                !File.Exists(Path.Combine(root, "IFZ.ModPack", "Saves", "guest-world", "coop.json")),
                "only the authoritative world may commit cooperative ownership and purses");
            check("Coop native save: an active guest cannot replace an existing authoritative colony",
                authorityFiles["coop.json"] == File.ReadAllText(Path.Combine(sidecarA, "coop.json")),
                "guest completion must neither write nor delete the previous authoritative cooperative snapshot");

            MultiplayerToggle(check, config);
            WorldBoundary(check);
            WarPersistence(check, root);

            Seed(271f, "saved-A-home"); NetCoop.Save(sidecarA); goodFiles = Files(sidecarA);
            Seed(2f, "failed-write-home");
            string snapshot = NetCoop.CaptureSaveSnapshot();
            bool rejected = false;
            using (FileStream held = File.Open(Path.Combine(sidecarA, "coop.json"), FileMode.Open, FileAccess.Read, FileShare.None))
            {
                try { NetCoop.WriteSaveSnapshot(sidecarA, snapshot); }
                catch (IOException) { rejected = true; }
                catch (UnauthorizedAccessException) { rejected = true; }
            }
            check("Coop native save: a failed atomic commit retains the complete previous colony and purse",
                rejected && EqualFiles(goodFiles, sidecarA) && Directory.GetFiles(sidecarA, "*.tmp").Length == 0,
                "a locked save must report failure without truncating a valid snapshot or leaving temporary files");
            CheckpointIsolation(check, root);
        }
        finally
        {
            Persistence("RemoveAll"); NetCoop.Reset(); NetBases.Reset();
            types.SetValue(null, previousTypes); hosting.SetValue(null, previousHosting); tracked.SetValue(null, previousTracked);
            session.SetValue(null, previousSession);
            UnityEngine.Application.persistentDataPath = previousRoot; UnityEngine.Application.dataPath = previousData;
            Ifz.SaveHandler.LastMapPlayed = previousSave; Ifz.SaveHandler.NewGameNoSave = previousNewGame;
            Ifz.SaveHandler.MarkedToLoadSave = previousMarked;
            ZenjectExtensions.Installers.GameInitializer.IsGameStarted = previousStarted;
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
        GuestSaveAuthorityRegressionTests.Run(check);
    }

    private static void CheckpointIsolation(Action<string, bool, string> check, string root)
    {
        string native = Path.Combine(root, "Saves", "checkpoint");
        string directory = Path.Combine(root, "IFZ.ModPack", "Saves", "checkpoint");
        string marker = Path.Combine(native, "IFZ.ModPack.snapshot");
        const string first = "11111111111111111111111111111111";
        const string second = "22222222222222222222222222222222";
        Directory.CreateDirectory(native);
        File.WriteAllText(marker, first);
        Seed(407f, "checkpoint-old-home");
        var bound = Newtonsoft.Json.Linq.JObject.Parse(NetCoop.CaptureSaveSnapshot());
        bound["NativeSnapshotId"] = first;
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "coop.json");
        File.WriteAllText(path, bound.ToString());
        check("Coop checkpoint: matching native generation restores the colony and purse",
            Restore(directory, 407f, "checkpoint-old-home"), "the native marker and sidecar describe one save");

        File.WriteAllText(marker, second);
        NetCoop.Load(directory);
        check("Coop checkpoint: replaced native generation refuses stale ownership and resources",
            !NetCoop.HasSaveState && NetBases.Count == 0,
            "an older cooperative sidecar cannot override a newer native save");
        File.Delete(marker);
        NetCoop.Load(directory);
        check("Coop checkpoint: missing native marker refuses a previously bound snapshot",
            !NetCoop.HasSaveState && NetBases.Count == 0,
            "a failed marker write after native replacement cannot revive a previous colony");

        bound.Remove("NativeSnapshotId"); File.WriteAllText(path, bound.ToString());
        check("Coop checkpoint: legacy unbound saves retain their colony before migration",
            Restore(directory, 407f, "checkpoint-old-home"), "neither file has a checkpoint marker");
        File.WriteAllText(marker, second);
        NetCoop.Load(directory);
        check("Coop checkpoint: a new native checkpoint rejects an unbound legacy sidecar",
            !NetCoop.HasSaveState && NetBases.Count == 0,
            "the first upgraded save must not accept a retained legacy purse after I/O failure");

        Seed(411f, "checkpoint-before-write");
        Persistence("NativeSavePrefix"); Persistence("NativeSavedPostfix", true, native);
        string prior = File.ReadAllText(path);
        Seed(23f, "checkpoint-current-native");
        Persistence("NativeSavePrefix");
        Directory.Delete(native, true); Directory.CreateDirectory(native);
        File.WriteAllText(Path.Combine(native, "data.json"), "{\"wood\":23}");
        using (FileStream held = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
            Persistence("NativeSavedPostfix", true, native);
        bool retained = File.ReadAllText(path) == prior;
        NetCoop.Load(directory);
        check("Coop checkpoint: native success followed by a locked cooperative sidecar cannot replay the old purse",
            retained && !NetCoop.HasSaveState && NetBases.Count == 0
                && (int)Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(Path.Combine(native, "data.json")))["wood"] == 23,
            "the native directory was replaced and coop.json could not be replaced");

        Seed(59f, "checkpoint-recovered-home");
        Persistence("NativeSavePrefix"); Persistence("NativeSavedPostfix", true, native);
        check("Coop checkpoint: a later successful commit restores normal colony saving",
            Restore(directory, 59f, "checkpoint-recovered-home"), "the failed write does not poison the next checkpoint");
            PrivatePurseSnapshotRegressionTests.Run(check);
    }

    private static void MultiplayerToggle(Action<string, bool, string> check, ModPackConfig config)
    {
        Seed(271f, "toggle-home");
        NetPact.SetTruce("p1", "p2", false);
        NetTrade.Import(new List<NetTrade.Convoy>
        {
            new NetTrade.Convoy { Id = 73, Owner = "p1", Target = "p2",
                Cargo = new Dictionary<string, float> { { "res_wood", 19f } } }
        });
        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
        FieldInfo quantity = typeof(NetTreasury).GetField("_getQuantity", flags);
        FieldInfo resource = typeof(NetTreasury).GetField("_resourceIdType", flags);
        object oldQuantity = quantity.GetValue(null), oldResource = resource.GetValue(null);
        var purses = (System.Collections.IDictionary)typeof(NetTreasury).GetField("Purses", flags).GetValue(null);
        object seat = purses["p2"]; Type seatType = seat.GetType();
        var container = new ToggleContainer { Amount = 271f };
        object controller = new object();
        seatType.GetField("Native").SetValue(seat, true);
        seatType.GetField("Controller").SetValue(seat, controller);
        seatType.GetField("Container").SetValue(seat, container);
        quantity.SetValue(null, typeof(ToggleContainer).GetMethod("GetResourceQuantity"));
        resource.SetValue(null, typeof(ToggleResource));
        try
        {
            config.Multiplayer.Enabled = false; NetPatches.Apply(config);
            container.Amount = 418f;
            bool stoppedRetained = NetBases.Find("toggle-home") != null && NetTrade.Count == 1
                && !NetPact.TruceBetween("p1", "p2");
            config.Multiplayer.Enabled = true; NetPatches.Apply(config);
            NetCoop.Enter("p2");
            check("Coop settings: disabling and enabling multiplayer retains the live world's bases trade and diplomacy",
                stoppedRetained && NetBases.Find("toggle-home") != null && NetTrade.Count == 1
                    && NetTrade.All[0].Cargo["res_wood"] == 19f && !NetPact.TruceBetween("p1", "p2"),
                "network configuration changes must not erase authoritative world progress");
            check("Coop settings: native consumers keep the same purse while multiplayer is disabled and reopened",
                NetTreasury.Native && ReferenceEquals(NetTreasury.Purse, controller)
                    && Math.Abs(NetTreasury.Get("res_wood") - 418f) < 0.001f,
                "existing native work continues using the same controller; replacing it with a ledger snapshot forks the economy");
        }
        finally
        {
            quantity.SetValue(null, oldQuantity); resource.SetValue(null, oldResource);
            seatType.GetField("Native").SetValue(seat, false);
            seatType.GetField("Controller").SetValue(seat, null);
            seatType.GetField("Container").SetValue(seat, null);
            NetPatches.RemoveAll();
        }
    }

    private sealed class SaveNoticeLink : INetLink
    {
        public readonly List<bool> Notices = new List<bool>();
        public readonly List<int> Threads = new List<int>();
        public bool Connected { get { return true; } }
        public bool HasPendingMessages { get { return false; } }
        public float RttMs { get { return 0f; } }
        public event Action<string> OnDropped { add { } remove { } }
        public void Send(NetMessage message)
        {
            if (message.Type != NetMsg.SaveNotice) return;
            Notices.Add(new NetReader(message.Payload).Bool());
            Threads.Add(Thread.CurrentThread.ManagedThreadId);
        }
        public bool TryReceive(out NetMessage message) { message = null; return false; }
        public void Tick(float dt) { }
        public void OnPong(ushort id) { }
        public void Dispose() { }
    }

    private static void SaveAnnouncements(Action<string, bool, string> check, string nativeDirectory)
    {
        FieldInfo hosting = typeof(NetPatches).GetField("_hosting", Private);
        object previousHosting = hosting.GetValue(null);
        List<NetRoom.Entry> previousRoom = NetRoom.Snapshot;
        var firstLink = new SaveNoticeLink(); var secondLink = new SaveNoticeLink();
        var first = new NetSession(NetRole.Host, ModPackInfo.Version);
        var second = new NetSession(NetRole.Host, ModPackInfo.Version);
        int mainThread = Thread.CurrentThread.ManagedThreadId;
        MethodInfo drain = typeof(NetPatches).GetMethod("DrainMainThreadWork", Private);
        MethodInfo taskCompleted = typeof(GameplayPersistence).GetMethod("NativeSaveTaskPostfix");
        try
        {
            NetRoom.Reset(); hosting.SetValue(null, true);
            first.HostOn(firstLink, 42); second.HostOn(secondLink, 42);
            NetRoom.Add("p1", first); NetRoom.Add("p2", second);
            Persistence("NativeSavePrefix");
            check("Coop native save notices: saving begins on every guest before native work",
                firstLink.Notices.Count == 1 && firstLink.Notices[0]
                    && secondLink.Notices.Count == 1 && secondLink.Notices[0]
                    && firstLink.Threads[0] == mainThread && secondLink.Threads[0] == mainThread,
                "the native save boundary must broadcast begin to the whole room on the main thread");
            Task.Run(delegate { Persistence("NativeSavedPostfix", true, nativeDirectory); }).GetAwaiter().GetResult();
            bool workerDidNotSend = firstLink.Notices.Count == 1 && secondLink.Notices.Count == 1;
            Persistence("NativeSaveScopedPostfix", new object[] { null });
            drain.Invoke(null, null);
            check("Coop native save notices: asynchronous success ends on the next main-thread drain",
                workerDidNotSend && firstLink.Notices.Count == 2 && !firstLink.Notices[1]
                    && secondLink.Notices.Count == 2 && !secondLink.Notices[1]
                    && firstLink.Threads[1] == mainThread && secondLink.Threads[1] == mainThread,
                "native completion may run on a worker; it must only enqueue and cannot send through live sessions there");

            firstLink.Notices.Clear(); secondLink.Notices.Clear();
            Persistence("NativeSavePrefix");
            var releaseFirst = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Task firstSave = Task.Run(async delegate
            {
                await releaseFirst.Task; Persistence("NativeSavedPostfix", false, null);
            });
            Persistence("NativeSaveScopedPostfix", new object[] { null });
            Persistence("NativeSavePrefix");
            Task<bool> secondSave = Task.Run(delegate { Persistence("NativeSavedPostfix", true, nativeDirectory); return true; });
            secondSave.GetAwaiter().GetResult();
            if (taskCompleted != null) taskCompleted.Invoke(null, new object[] { null, secondSave });
            else Persistence("NativeSaveScopedPostfix", new object[] { null });
            drain.Invoke(null, null);
            check("Coop native save notices: overlapping saves announce once and remain active after the later save finishes first",
                firstLink.Notices.Count == 1 && firstLink.Notices[0]
                    && secondLink.Notices.Count == 1 && secondLink.Notices[0],
                "finishing save B cannot end the notification while earlier save A is still running");
            releaseFirst.SetResult(true); firstSave.GetAwaiter().GetResult(); drain.Invoke(null, null);
            check("Coop native save notices: the last overlapping completion ends the shared notification once",
                firstLink.Notices.Count == 2 && !firstLink.Notices[1]
                    && secondLink.Notices.Count == 2 && !secondLink.Notices[1],
                "a failed earlier save still releases its pending count after a successful later save");

            firstLink.Notices.Clear(); secondLink.Notices.Clear();
            Persistence("NativeSavePrefix");
            Task.Run(delegate
            {
                Persistence("NativeSavedPostfix", false, null);
                Persistence("NativeSavedPostfix", false, null);
            }).GetAwaiter().GetResult();
            Persistence("NativeSaveScopedPostfix", new object[] { null });
            drain.Invoke(null, null);
            check("Coop native save notices: failure without a target ends exactly once",
                firstLink.Notices.Count == 2 && firstLink.Notices[0] && !firstLink.Notices[1]
                    && secondLink.Notices.Count == 2 && secondLink.Notices[0] && !secondLink.Notices[1],
                "failed and cancelled saves still finish their notification and duplicate completion cannot send twice");

            firstLink.Notices.Clear(); secondLink.Notices.Clear();
            Persistence("NativeSavePrefix");
            var faulted = new TaskCompletionSource<bool>();
            var failure = new IOException("native cleanup failure before OnSavedSignal");
            if (taskCompleted != null) taskCompleted.Invoke(null, new object[] { null, faulted.Task });
            Task.Run(delegate { faulted.SetException(failure); }).GetAwaiter().GetResult();
            bool faultDidNotSend = firstLink.Notices.Count == 1 && secondLink.Notices.Count == 1;
            drain.Invoke(null, null);
            check("Coop native save notices: a faulted native task without a saved signal still ends on the main thread",
                taskCompleted != null && faultDidNotSend
                    && firstLink.Notices.Count == 2 && !firstLink.Notices[1]
                    && secondLink.Notices.Count == 2 && !secondLink.Notices[1]
                    && faulted.Task.IsFaulted && ReferenceEquals(faulted.Task.Exception.InnerException, failure)
                    && firstLink.Threads[firstLink.Threads.Count - 1] == mainThread,
                "native failure before its signal must release the notice without swallowing or replacing the original exception");
            Persistence("NativeSaveScopedPostfix", new object[] { null });

            firstLink.Notices.Clear(); secondLink.Notices.Clear();
            Persistence("NativeSavePrefix");
            if (taskCompleted != null) taskCompleted.Invoke(null, new object[] { null, Task.FromResult(true) });
            bool immediateDidNotSend = firstLink.Notices.Count == 1 && secondLink.Notices.Count == 1;
            drain.Invoke(null, null);
            check("Coop native save notices: immediate task success without a saved signal still releases its notification",
                taskCompleted != null && immediateDidNotSend
                    && firstLink.Notices.Count == 2 && !firstLink.Notices[1]
                    && secondLink.Notices.Count == 2 && !secondLink.Notices[1],
                "already completed native tasks use the same queued completion path even when no signal was constructed");
            Persistence("NativeSaveScopedPostfix", new object[] { null });
            firstLink.Notices.Clear(); secondLink.Notices.Clear();
            if (taskCompleted != null) taskCompleted.Invoke(null, new object[] { null, Task.FromResult(true) });
            drain.Invoke(null, null);
            check("Coop native save notices: task observation without a pending save cannot send a notification",
                taskCompleted != null && firstLink.Notices.Count == 0 && secondLink.Notices.Count == 0,
                "missing save scope must remain a no-op rather than ending an unrelated native save");

            firstLink.Notices.Clear(); secondLink.Notices.Clear();
            Persistence("NativeSavePrefix");
            var cancelled = new TaskCompletionSource<bool>();
            if (taskCompleted != null) taskCompleted.Invoke(null, new object[] { null, cancelled.Task });
            Task.Run(delegate { cancelled.SetCanceled(); }).GetAwaiter().GetResult();
            bool cancelDidNotSend = firstLink.Notices.Count == 1 && secondLink.Notices.Count == 1;
            drain.Invoke(null, null);
            check("Coop native save notices: a cancelled native task without a saved signal still ends on the main thread",
                taskCompleted != null && cancelDidNotSend && cancelled.Task.IsCanceled
                    && firstLink.Notices.Count == 2 && !firstLink.Notices[1]
                    && secondLink.Notices.Count == 2 && !secondLink.Notices[1],
                "native cancellation is preserved while its outstanding save notification is released");
            Persistence("NativeSaveScopedPostfix", new object[] { null });

            firstLink.Notices.Clear(); secondLink.Notices.Clear();
            Persistence("NativeSavePrefix");
            Task.Run(delegate { Persistence("NativeSavedPostfix", false, null); }).GetAwaiter().GetResult();
            Persistence("NativeSaveScopedPostfix", new object[] { null });
            typeof(NetPatches).GetMethod("Leave", Private).Invoke(null,
                new object[] { "left by player", true, false });
            hosting.SetValue(null, true);
            NetRoom.Add("p2", second);
            drain.Invoke(null, null);
            check("Coop native save notices: a queued completion from a closed room cannot enter a new room",
                secondLink.Notices.Count == 1 && secondLink.Notices[0],
                "returning to a host role with a new room must invalidate old asynchronous save notifications");

            firstLink.Notices.Clear(); secondLink.Notices.Clear();
            hosting.SetValue(null, false);
            Persistence("NativeSavePrefix"); Persistence("NativeSavedPostfix", false, null);
            drain.Invoke(null, null);
            check("Coop native save notices: a non-host never broadcasts save activity",
                firstLink.Notices.Count == 0 && secondLink.Notices.Count == 0,
                "single-player and guest saves must not pose as an authoritative room save");
        }
        finally
        {
            Persistence("NativeSaveScopedPostfix", new object[] { null });
            drain.Invoke(null, null); NetRoom.Reset();
            foreach (NetRoom.Entry entry in previousRoom) NetRoom.Add(entry.Owner, entry.Session);
            hosting.SetValue(null, previousHosting);
            first.Dispose(); second.Dispose();
        }
    }

    private enum ToggleResource { res_wood }
    private sealed class ToggleContainer
    {
        public float Amount;
        public float GetResourceQuantity(ToggleResource resource) { return Amount; }
    }

    private static void WorldBoundary(Action<string, bool, string> check)
    {
        Action<NetMessage> previous = NetEvents.Broadcast; int sent = 0;
        try
        {
            NetObjective.Begin(10, 2, 0); NetWar.Award("p2", 5);
            NetEvents.Reset(); NetEvents.Broadcast = delegate { sent++; };
            NetEvents.Emit(NetEvents.Raid, "p2", "p3", "previous world");
            NetCoop.ResetSaveState();
            bool cleared = NetObjective.Current == null && NetObjective.Completed == 0
                && NetWar.ScoreOf("p2") == 0 && NetEvents.Count == 0;
            NetEvents.Emit(NetEvents.Peace, "p2", "p3", "current world");
            check("Coop world boundary: changing the native world clears objectives war and event history while retaining the broadcaster",
                cleared && NetEvents.Count == 1 && sent == 2,
                "old world progress must not bleed across saves, and an already installed session event sink must keep receiving new events");
        }
        finally { NetEvents.Reset(); NetEvents.Broadcast = previous; }
    }

    private static void WarPersistence(Action<string, bool, string> check, string root)
    {
        Func<List<GroupState>> snapshot = NetWar.Snapshot;
        Action<string, string, string, NetWar.CaptureTarget> capture = NetWar.OnCapture;
        Action<string, int> score = NetWar.OnScore;
        string directory = Path.Combine(root, "IFZ.ModPack", "Saves", "war-save");
        try
        {
            NetCoop.ResetSaveState(); NetCoop.Arm(); NetPeerRegistry.Reset();
            for (int i = 0; i < 3; i++) NetPeerRegistry.Join("war-save-player-" + i);
            NetWar.OnCapture = null; NetWar.OnScore = null;
            NetCoop.Enter("p1"); NetTreasury.Set("res_wood", 100f);
            NetCoop.Enter("p2"); NetTreasury.Set("res_wood", 10f);
            bool paid = NetCoop.MoveExact("p1", "p2", "res_wood", 20f);
            if (paid) NetWar.Award("p2", 6);
            NetWar.Award("p0", 8);
            NetPact.SetTruce("p1", "p2", false);
            NetCoop.RegisterControlledStructure("saved-war-building", "p1", 0f, 0f, null);
            NetCoop.NoteSquadOwner(902, "p2");
            NetWar.Snapshot = delegate { return new List<GroupState> { new GroupState { Handle = 902, Members = 4 } }; };
            int captures = NetWar.Tick(NetWar.CaptureSeconds);
            NetEnding.Track(12, 3);
            Persistence("NativeSavePrefix");
            NetWar.Award("p0", 9); NetWar.Award("p2", 11);
            NetCoop.RegisterControlledStructure("later-war-building", "p1", 0f, 0f, null);
            NetWar.Tick(NetWar.CaptureSeconds);
            Persistence("NativeSavedPostfix", true, Path.Combine(root, "Saves", "war-save"));
            string paper = File.ReadAllText(Path.Combine(directory, "coop.json"));
            int notices = 0; NetWar.OnScore = delegate { notices++; };
            NetCoop.ResetSaveState(); NetCoop.Load(directory);
            check("Coop war save: native saving freezes paid raid points both players and capture totals together",
                paid && captures == 1 && NetWar.ScoreOf("p0") == 8 && NetWar.ScoreOf("p2") == 56
                    && NetWar.Captures == 1 && notices == 0
                    && NetCoop.Holdings("p1", "res_wood") == 80f && NetCoop.Holdings("p2", "res_wood") == 30f
                    && NetCoop.StructureOwner("saved-war-building") == "p2"
                    && NetCoop.StructureOwner("later-war-building") == null,
                "earned points and actual resource transfers must share the successful native snapshot rather than later live state");
            NetEnding.Track(12, 3);
            check("Coop war save: tracking the restored ending retains the host score",
                NetEnding.Current.Score == 8 && NetWar.Captures == 1 && notices == 0,
                "the next host tick must not erase the saved scoreboard or re-award points");

            var legacy = Newtonsoft.Json.Linq.JObject.Parse(paper); legacy.Remove("War");
            NetWar.Award("p2", 17); NetCoop.WriteSaveSnapshot(directory, legacy.ToString()); NetCoop.Load(directory);
            check("Coop war legacy save: an absent war record migrates only the recorded host ending score",
                NetWar.ScoreOf("p0") == 8 && NetWar.ScoreOf("p2") == 0 && NetWar.Captures == 0,
                "older sidecars retain the host total in Ending, but cannot invent missing guest points or capture totals");
            legacy["War"] = new Newtonsoft.Json.Linq.JObject
            {
                ["Scores"] = new Newtonsoft.Json.Linq.JObject(), ["Captures"] = 0
            };
            NetCoop.WriteSaveSnapshot(directory, legacy.ToString()); NetCoop.Load(directory);
            check("Coop war current save: an explicit empty war record does not restore an obsolete ending score",
                NetWar.ScoreOf("p0") == 0 && NetWar.Captures == 0,
                "only an absent historical record enables ending migration; an explicit empty record is authoritative");

            NetCoop.ResetSaveState(); NetCoop.Arm(); NetWar.Award("p2", 9);
            check("Coop war save: earned points alone count as persistent cooperative progress",
                NetCoop.HasSaveState, "the native save gate must not discard progress after the last base or job is gone");
        }
        finally
        {
            NetCoop.ResetSaveState(); NetPeerRegistry.Reset();
            NetWar.Snapshot = snapshot; NetWar.OnCapture = capture; NetWar.OnScore = score;
        }
    }
}
