using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using IFZ.ModPack;
using Newtonsoft.Json.Linq;

public static class NativeAdoptPersistenceRegressionTests
{
    private const BindingFlags Static = BindingFlags.Static | BindingFlags.NonPublic;

    public static void Run(Action<string, bool, string> check)
    {
        foreach (int mode in new[] { 0, 1, 2 })
        {
            int selected = mode;
            Case(check, "Native adoption save: " + Name(mode) + " resumes the original work and owner purse after native loading", delegate(Fixture f)
            {
                NativeBuilding before = f.Start(selected);
                string paper = f.Save();
                NativeBuilding restored = f.Load(paper, selected);
                NetAdopt.Tick(0f);
                IList claims = (IList)typeof(NetAdopt).GetField("Claims", Static).GetValue(null);
                NetAdopt.Claim claim = claims.Count == 1 ? (NetAdopt.Claim)claims[0] : null;
                NativeWork expected = selected == 2 ? restored.ExtraAdaptationWork : restored.BuildWork;
                return claim != null && ReferenceEquals(claim.Building, restored) && ReferenceEquals(claim.Work, expected)
                    && claim.Owner == "p2" && Math.Abs(expected.Progress - 0.43f) < 0.001f
                    && ReferenceEquals(expected.Purse, f.Rooms) && ReferenceEquals(restored.Purse, f.Rooms)
                    && ReferenceEquals(restored.StateMachine.State.Purse, f.Rooms)
                    && restored.StartCalls == 0 && NetCoop.OwnerOfStructure(restored) == "p2";
            });
        }
        Case(check, "Native adoption extra work: the native adapting state keeps an unfinished extension pending", delegate(Fixture f)
        {
            NativeBuilding building = f.Start(2);
            NetAdopt.Tick(0f);
            return !building.IsDone && !building.ExtraAdaptationWork.IsDone && NetAdopt.ClaimCount == 1;
        });
        Case(check, "Native adoption finish: a restored extension finishes only when its own work is done", delegate(Fixture f)
        {
            f.Start(2); string paper = f.Save(); NativeBuilding restored = f.Load(paper, 2);
            NetAdopt.Tick(0f); bool pending = NetAdopt.ClaimCount == 1;
            restored.ExtraAdaptationWork.Done = restored.Done = true;
            List<BuildingOp> finished = NetAdopt.Tick(0f);
            return pending && NetAdopt.ClaimCount == 0 && finished.Count == 1
                && finished[0].Key == "native-adoption" && NetCoop.StructureOwner("native-adoption") == "p2"
                && NetCoop.ExportStructureOwners().ContainsKey("native-adoption") && restored.StartCalls == 0;
        });
        Case(check, "Native adoption loading boundary: pending ownership waits for a complete native world", delegate(Fixture f)
        {
            f.Start(0); string paper = f.Save(); NativeBuilding restored = f.Load(paper, 0);
            Ifz.SaveHandler.LoadingData = true; NetAdopt.Tick(0f);
            bool held = NetAdopt.ClaimCount == 0 && restored.BuildWork.Purse == null;
            Ifz.SaveHandler.LoadingData = false; NetAdopt.Tick(0f);
            return held && NetAdopt.ClaimCount == 1 && ReferenceEquals(restored.BuildWork.Purse, f.Rooms);
        });
        Case(check, "Native adoption owner boundary: a changed owner cannot borrow the saved claimant purse", delegate(Fixture f)
        {
            f.Start(0); JObject paper = JObject.Parse(f.Save());
            paper["Structures"]["native-adoption"] = "p3";
            NativeBuilding restored = f.Load(paper.ToString(), 0); NetAdopt.Tick(0f);
            return NetAdopt.ClaimCount == 0 && restored.BuildWork.Purse == null
                && NetCoop.OwnerOfStructure(restored) == "p3";
        });
        Case(check, "Native adoption missing target: the saved claim never restarts on a replacement building", delegate(Fixture f)
        {
            f.Start(0); string paper = f.Save(); NativeBuilding restored = f.Load(paper, 0);
            restored.Id = "replacement"; NetAdopt.Tick(0f);
            return NetAdopt.ClaimCount == 0 && restored.StartCalls == 0 && restored.BuildWork.Purse == null;
        });
        foreach (int mode in new[] { 0, 1, 2 })
        {
            int selected = mode;
            Case(check, "Native adoption legacy save: stable ownership restores " + Name(mode) + " without restarting", delegate(Fixture f)
            {
                f.Start(selected); JObject paper = JObject.Parse(f.Save()); paper.Remove("Adoptions");
                NativeBuilding restored = f.Load(paper.ToString(), selected);
                Ifz.SaveHandler.LoadingData = true; NetAdopt.Tick(0f);
                bool held = NetAdopt.ClaimCount == 0;
                Ifz.SaveHandler.LoadingData = false; NetAdopt.Tick(0f);
                NativeWork expected = selected == 2 ? restored.ExtraAdaptationWork : restored.BuildWork;
                return held && NetAdopt.ClaimCount == 1 && ReferenceEquals(expected.Purse, f.Rooms)
                    && ReferenceEquals(restored.Purse, f.Rooms) && ReferenceEquals(restored.StateMachine.State.Purse, f.Rooms)
                    && restored.StartCalls == 0 && Math.Abs(expected.Progress - 0.43f) < 0.001f;
            });
        }
        foreach (string owner in new[] { "p0", "host", "" })
        {
            string selected = owner;
            Case(check, "Native adoption legacy ownership: " + (owner.Length == 0 ? "unowned" : owner) + " native construction keeps its scheduler", delegate(Fixture f)
            {
                f.Start(2); JObject paper = JObject.Parse(f.Save()); paper.Remove("Adoptions");
                paper["Structures"]["native-adoption"] = selected;
                NativeBuilding restored = f.Load(paper.ToString(), 2); NetAdopt.Tick(0f);
                return NetAdopt.ClaimCount == 0 && restored.ExtraAdaptationWork.Purse == null && restored.StartCalls == 0;
            });
        }
        Case(check, "Native adoption legacy completion: a finished owned building is not reopened", delegate(Fixture f)
        {
            f.Start(2); JObject paper = JObject.Parse(f.Save()); paper.Remove("Adoptions");
            NativeBuilding restored = f.Load(paper.ToString(), 2); restored.Done = true; NetAdopt.Tick(0f);
            return NetAdopt.ClaimCount == 0 && restored.StartCalls == 0 && restored.ExtraAdaptationWork.Purse == null;
        });
        Case(check, "Native adoption current save: an explicit empty claim list does not trigger legacy migration", delegate(Fixture f)
        {
            f.Start(2); JObject paper = JObject.Parse(f.Save()); paper["Adoptions"] = new JArray();
            NativeBuilding restored = f.Load(paper.ToString(), 2); NetAdopt.Tick(0f);
            return NetAdopt.ClaimCount == 0 && restored.StartCalls == 0 && restored.ExtraAdaptationWork.Purse == null;
        });
        Case(check, "Native adoption legacy resave: saving before the first update preserves pending migration", delegate(Fixture f)
        {
            f.Start(2); JObject paper = JObject.Parse(f.Save()); paper.Remove("Adoptions");
            f.Load(paper.ToString(), 2); string resaved = f.Save();
            NativeBuilding restored = f.Load(resaved, 2); NetAdopt.Tick(0f);
            return NetAdopt.ClaimCount == 1 && ReferenceEquals(restored.ExtraAdaptationWork.Purse, f.Rooms)
                && restored.StartCalls == 0 && Math.Abs(restored.ExtraAdaptationWork.Progress - 0.43f) < 0.001f;
        });
    }

    private static string Name(int mode) { return mode == 0 ? "full adaptation" : mode == 1 ? "partial adaptation" : "extra adaptation"; }
    private static void Case(Action<string, bool, string> check, string name, Func<Fixture, bool> test)
    {
        bool passed = false; string error = "";
        try { using (var fixture = new Fixture()) passed = test(fixture); }
        catch (Exception e) { error = e.GetBaseException().Message; }
        check(name, passed, error);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly Dictionary<FieldInfo, object> fields = new Dictionary<FieldInfo, object>();
        private readonly Dictionary<Type, object> resolved = new Dictionary<Type, object>();
        private readonly Dictionary<Type, object> resolvedAt = new Dictionary<Type, object>();
        private readonly string previousPath = UnityEngine.Application.persistentDataPath;
        private readonly string previousSave = Ifz.SaveHandler.LastMapPlayed;
        private readonly bool previousMarked = Ifz.SaveHandler.MarkedToLoadSave;
        private readonly bool previousLoading = Ifz.SaveHandler.LoadingData;
        private readonly bool previousStarted = ZenjectExtensions.Installers.GameInitializer.IsGameStarted;
        private readonly string root = Path.Combine(Path.GetTempPath(), "ifz-adoption-save-" + Guid.NewGuid().ToString("N"));
        private readonly Controllers.BuildingsController buildings = new Controllers.BuildingsController();
        public readonly NativeRooms Rooms = new NativeRooms();

        public Fixture()
        {
            NetCoop.Reset(); NetCoop.Arm(); NetBases.Reset(); NetCoop.Enter("p2");
            UnityEngine.Application.persistentDataPath = root;
            Ifz.SaveHandler.LastMapPlayed = "adoption-save"; Ifz.SaveHandler.MarkedToLoadSave = false;
            Ifz.SaveHandler.LoadingData = false; ZenjectExtensions.Installers.GameInitializer.IsGameStarted = true;
            Set(typeof(NetPatches), "_hosting", true); Set(typeof(NetPatches), "_session", null);
            GameplayPersistence.Apply(new ModPackConfig { Enabled = true });
            Set(typeof(NetAdopt), "_bound", true); Set(typeof(NetAdopt), "_partialBound", true);
            Set(typeof(NetAdopt), "_buildingType", typeof(NativeBuilding));
            Set(typeof(NetAdopt), "_buildings", typeof(Controllers.BuildingsController).GetProperty("Buildings"));
            foreach (string pair in new[] { "_isClaimed:IsClaimedByPlayer", "_canAdapt:CanAdapt", "_draft:Draft", "_buildWork:BuildWork", "_partialProp:PartialBuildingHandler" })
            { string[] parts = pair.Split(':'); Set(typeof(NetAdopt), parts[0], typeof(NativeBuilding).GetProperty(parts[1])); }
            Set(typeof(NetAdopt), "_isDone", typeof(NativeBuilding).GetProperty("IsDone").GetGetMethod());
            Set(typeof(NetAdopt), "_isStanding", typeof(NativeBuilding).GetMethod("IsStanding"));
            Set(typeof(NetAdopt), "_getId", typeof(NativeBuilding).GetMethod("GetId"));
            Set(typeof(NetAdopt), "_markClaimed", typeof(NativeBuilding).GetMethod("MarkAsClaimedByPlayer"));
            Set(typeof(NetAdopt), "_canBeFullyAdapted", typeof(Controllers.AdaptController).GetMethod("CanBeFullyAdapted"));
            Set(typeof(NetAdopt), "_startFullAdapt", typeof(Controllers.AdaptController).GetMethod("StartFullAdapt"));
            Set(typeof(NetAdopt), "_startAdapt", typeof(NativeBuilding).GetMethod("StartAdapt"));
            Set(typeof(NetAdopt), "_startExtraAdapt", typeof(NativeBuilding).GetMethod("StartExtraAdapt"));
            Set(typeof(NetAdopt), "_materialField", typeof(NativeBuilding).GetField("BuildingMaterialChanger"));
            Set(typeof(NetAdopt), "_setStyle", typeof(NativeMaterial).GetMethod("SetAdaptationStyle"));
            Set(typeof(NetAdopt), "_setTarget", typeof(NativePartial).GetMethod("SetTargetValue"));
            Set(typeof(NetAdopt), "_setProgress", null); Set(typeof(NetAdopt), "_setCompleted", null);
            Set(typeof(NetAdopt), "_transform", typeof(UnityEngine.Component).GetProperty("transform"));
            Set(typeof(NetAdopt), "_position", typeof(UnityEngine.Transform).GetProperty("position"));
            Set(typeof(NetBuild), "_stateMachine", typeof(NativeBuilding).GetField("StateMachine"));
            Set(typeof(NetBuild), "_structureType", typeof(NativeBuilding));
            Set(typeof(NetBuild), "_constructingState", typeof(NativeState));
            Set(typeof(NetBuild), "_isDone", typeof(NativeWork).GetProperty("IsDone"));
            Set(typeof(NetTreasury), "_typesResolved", false); Set(typeof(NetTreasury), "_resourceIdType", null);
            Set(typeof(NetTreasury), "_tryAddStockroom", typeof(NativeRooms).GetMethod("TryAddStockroom"));
            Cache(typeof(Controllers.BuildingsController), buildings); Cache(typeof(Controllers.AdaptController), new Controllers.AdaptController());
            Wallet();
        }

        private void Set(Type owner, string name, object value)
        {
            FieldInfo field = owner.GetField(name, Static);
            if (!fields.ContainsKey(field)) fields[field] = field.GetValue(null); field.SetValue(null, value);
        }
        private void Cache(Type type, object value)
        {
            var values = (IDictionary)typeof(GameBridge).GetField("Resolved", Static).GetValue(null);
            var times = (IDictionary)typeof(GameBridge).GetField("ResolvedAt", Static).GetValue(null);
            if (!resolved.ContainsKey(type)) { resolved[type] = values.Contains(type) ? values[type] : null; resolvedAt[type] = times.Contains(type) ? times[type] : null; }
            values[type] = value; times[type] = UnityEngine.Time.unscaledTime;
        }
        private void Wallet()
        {
            NetCoop.Enter("p2"); NetTreasury.Get("res_wood");
            object seat = ((IDictionary)typeof(NetTreasury).GetField("Purses", Static).GetValue(null))["p2"];
            seat.GetType().GetField("Native").SetValue(seat, true); seat.GetType().GetField("Controller").SetValue(seat, Rooms);
            seat.GetType().GetField("Container").SetValue(seat, Rooms.Container);
            Set(typeof(NetTreasury), "_resourceIdType", typeof(Gameplay.GameResources.ResourceID));
            Set(typeof(NetTreasury), "_getQuantity", Rooms.Container.GetType().GetMethod("GetResourceQuantity"));
        }
        public NativeBuilding Start(int mode)
        {
            var building = new NativeBuilding { Done = mode == 2, Claimed = mode == 2 };
            building.transform.position = new UnityEngine.Vector3(12f, 0f, 30f); buildings.Buildings = new[] { building };
            if (mode == 2) NetCoop.BindStructure(building, "p2");
            int handle; string error = mode == 0 ? NetAdopt.Start("factory", 12f, 30f, out handle)
                : NetAdopt.StartPartial(building.Id, "factory", false, 0.6f, mode == 2);
            if (error != null || NetAdopt.ClaimCount != 1) throw new InvalidOperationException("real native adoption did not start: " + error);
            return building;
        }
        public string Save()
        {
            GameplayPersistence.NativeSavePrefix();
            string native = Path.Combine(root, "Saves", "adoption-save");
            string temporary = Path.Combine(root, "TempSaves", "adoption-save");
            if (Directory.Exists(temporary)) Directory.Delete(temporary, true);
            Directory.CreateDirectory(temporary);
            GameplayPersistence.NativeSnapshotPreparedPostfix(temporary);
            if (Directory.Exists(native) && GameplayPersistence.NativeSnapshotDeletePrefix(native)) Directory.Delete(native, true);
            Directory.CreateDirectory(Path.GetDirectoryName(native));
            if (GameplayPersistence.NativeSnapshotMovePrefix(temporary, native)) Directory.Move(temporary, native);
            GameplayPersistence.NativeSavedPostfix(true, native);
            return File.ReadAllText(Path.Combine(root, "IFZ.ModPack", "Saves", "adoption-save", "coop.json"));
        }
        public NativeBuilding Load(string paper, int mode)
        {
            NetCoop.WriteSaveSnapshot(Path.Combine(root, "IFZ.ModPack", "Saves", "adoption-save"), paper);
            Ifz.SaveHandler.MarkedToLoadSave = true; GameplayPersistence.NativeInitPostfix();
            var building = new NativeBuilding { Claimed = mode == 2, Extra = mode == 2 };
            building.transform.position = new UnityEngine.Vector3(12f, 0f, 30f);
            (mode == 2 ? building.ExtraAdaptationWork : building.BuildWork).Progress = 0.43f;
            buildings.Buildings = new[] { building }; Cache(typeof(Controllers.BuildingsController), buildings);
            Cache(typeof(Controllers.AdaptController), new Controllers.AdaptController());
            GameplayPersistence.NativeLoadedPostfix(true); Wallet();
            return building;
        }
        public void Dispose()
        {
            GameplayPersistence.RemoveAll(); NetCoop.Reset(); NetBases.Reset();
            foreach (var pair in fields) pair.Key.SetValue(null, pair.Value);
            var values = (IDictionary)typeof(GameBridge).GetField("Resolved", Static).GetValue(null);
            var times = (IDictionary)typeof(GameBridge).GetField("ResolvedAt", Static).GetValue(null);
            foreach (var pair in resolved) { if (pair.Value == null) values.Remove(pair.Key); else values[pair.Key] = pair.Value; }
            foreach (var pair in resolvedAt) { if (pair.Value == null) times.Remove(pair.Key); else times[pair.Key] = pair.Value; }
            UnityEngine.Application.persistentDataPath = previousPath; Ifz.SaveHandler.LastMapPlayed = previousSave;
            Ifz.SaveHandler.MarkedToLoadSave = previousMarked; Ifz.SaveHandler.LoadingData = previousLoading;
            ZenjectExtensions.Installers.GameInitializer.IsGameStarted = previousStarted;
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    public sealed class NativeRooms : Controllers.StockroomsController
    {
        public readonly HashSet<object> Stockrooms = new HashSet<object>();
        public int RemovedStockrooms;
        public void TryAddStockroom(object building) { }
        private void RemoveStockroom(object structure)
        {
            if (Stockrooms.Remove(structure)) RemovedStockrooms++;
        }
    }
    public sealed class NativeState { public NativeRooms Purse; }
    public sealed class NativeMachine
    {
        private readonly Dictionary<int, NativeState> _structureStates = new Dictionary<int, NativeState> { { 1, new NativeState() } };
        public NativeState State { get { return _structureStates[1]; } }
    }
    public sealed class NativeWork { public NativeRooms Purse; public float Progress; public bool Done; public bool IsDone { get { return Done; } } }
    public enum AdaptationStyle { Vertical, Horizontal }
    public sealed class NativeMaterial { public void SetAdaptationStyle(AdaptationStyle style) { } }
    public sealed class NativePartial
    {
        public float CurrentPartialValue { get; set; } = 0.2f;
        public void SetTargetValue(float value) { }
    }
    public sealed class NativeDraft { public string Id = "factory"; }
    public sealed class NativeBuilding : UnityEngine.MonoBehaviour
    {
        public string Id = "native-adoption"; public bool Done, Claimed, Extra; public int StartCalls;
        public float Volume { get; } = 1000f;
        public NativeRooms Purse; public NativeWork ProductionWork; public NativeMachine StateMachine = new NativeMachine();
        public NativeMaterial BuildingMaterialChanger = new NativeMaterial();
        public NativePartial PartialBuildingHandler { get; } = new NativePartial();
        public NativeWork BuildWork { get; } = new NativeWork();
        public NativeWork ExtraAdaptationWork { get; } = new NativeWork();
        public NativeDraft Draft { get; } = new NativeDraft();
        public bool IsDone { get { return Done; } }
        public bool IsClaimedByPlayer { get { return Claimed; } }
        public bool IsConstructing { get { return !Done && !Extra; } }
        public bool IsExtraAdapting { get { return !Done && Extra; } }
        public bool CanAdapt { get { return true; } } public bool CanExtraAdapt { get { return true; } }
        public bool IsStanding() { return true; } public string GetId() { return Id; }
        public void MarkAsClaimedByPlayer() { Claimed = true; }
        public void StartAdapt(object draft) { StartCalls++; Done = false; }
        public void StartExtraAdapt() { StartCalls++; Done = false; Extra = true; }
    }
}

namespace Controllers
{
    public sealed class AdaptController
    {
        public sealed class NativeAdaptConfig
        {
            public float MinimalRatioDiffForExtraAdapt { get; set; } = 0.075f;
            public int MinVolumeForPartialAdapt { get; set; }
        }
        public NativeAdaptConfig _adaptConfig = new NativeAdaptConfig();
        public bool CanBeFullyAdapted(object building) { return true; }
        public void StartFullAdapt(object building, object draft)
        { building.GetType().GetMethod("StartAdapt").Invoke(building, new[] { draft }); }
    }
}
