using System;
using System.Collections.Generic;
using IFZ.ModPack;
using UnityEngine;

public static class StructureControlRegressionTests
{
    private sealed class FakeStructure
    {
        public bool IsClaimedByPlayer { get; set; }
        public bool IsDone { get; set; }
        public bool IsRuined { get; set; }
        public bool IsDeconstructing { get; set; }
        public bool IsDemolished { get; set; }
        public bool IsHq { get; set; }
        public Vector3 Position { get; set; }
        private readonly string _id;
        public FakeStructure(string id) { _id = id; }
        public string GetId() { return _id; }
    }

    private class CurrentStructure
    {
        public int State;
        public bool IsClaimedByPlayer { get { return true; } }
        public bool IsDone { get { return State == 0; } }
        public bool IsRuined { get { return false; } }
        public bool IsDeconstructing { get { return false; } }
        public bool IsHq { get { return false; } }
        public bool IsDemolishedOrRubble { get { return State == 9 || State == 10; } }
        public Vector3 Position { get { return new Vector3(12f, 0f, 20f); } }
        private readonly string _id;
        public CurrentStructure(string id) { _id = id; }
        public string GetId() { return _id; }
    }

    private sealed class BothNamesStructure : CurrentStructure
    {
        public bool IsDemolished { get { return true; } }
        public BothNamesStructure(string id) : base(id) { }
    }

    public static void Run(Action<string, bool, string> check)
    {
        NetCoop.Reset();
        NetBases.Reset();
        try
        {
            FakeStructure complete = New("ordinary-complete", true, true);
            bool registered = NetCoop.TryRegisterCompletedStructure(complete, "p0");
            check("地盘登记：完工且已认领的普通建筑进入控制索引",
                registered && NetCoop.StructureOwner("ordinary-complete") == "p0"
                && Contains("ordinary-complete"),
                "registered=" + registered + " owner=" + NetCoop.StructureOwner("ordinary-complete"));

            check("地盘登记：施工中的建筑不会进入控制索引",
                !NetCoop.TryRegisterCompletedStructure(New("under-construction", true, false), "p0")
                && NetCoop.StructureOwner("under-construction") == null,
                "施工建筑必须等待原生完成状态");

            FakeStructure hq = New("ordinary-hq", true, true);
            hq.IsHq = true;
            check("地盘登记：总部只走总部控制链，不进入普通建筑索引",
                !NetCoop.TryRegisterCompletedStructure(hq, "p0")
                && NetCoop.StructureOwner("ordinary-hq") == null,
                "HQ must be excluded from ordinary control");

            check("地盘登记：客机不能写入权威普通建筑索引",
                !NetCoop.TryRegisterCompletedStructure(New("guest-forbidden", true, true), "p1", false)
                && NetCoop.StructureOwner("guest-forbidden") == null,
                "guest registration must be rejected");

            check("地盘登记：已有异主索引不会被覆盖",
                !NetCoop.RegisterControlledStructure("ordinary-complete", "p1", 1f, 2f, complete)
                && NetCoop.StructureOwner("ordinary-complete") == "p0",
                "existing owner must win");

            FakeStructure invalid = New("destroyed-control", true, true);
            invalid.IsDemolished = true;
            NetCoop.RegisterControlledStructure("destroyed-control", "p0", 3f, 4f, invalid);
            IReadOnlyList<NetCoop.ControlledStructureView> afterPrune = NetCoop.ControlledStructures;
            check("地盘登记：已拆除建筑会从两个索引一起清理",
                !Contains(afterPrune, "destroyed-control")
                && NetCoop.StructureOwner("destroyed-control") == null,
                "destroyed entry must be removed");

            foreach (int state in new[] { 9, 10 })
            {
                string key = "current-structure-" + state;
                var current = new CurrentStructure(key);
                bool currentRegistered = NetCoop.TryRegisterCompletedStructure(current, "p0");
                check("Current game: a completed native building can be controlled before state " + state,
                    currentRegistered && NetCoop.StructureOwner(key) == "p0", "owner=" + NetCoop.StructureOwner(key));
                current.State = state;
                check("Current game: a living building in demolition/rubble state " + state + " loses both control indexes",
                    GameBridge.Alive(current) && !Contains(key) && NetCoop.StructureOwner(key) == null,
                    "owner=" + NetCoop.StructureOwner(key));
            }
            var bothNames = new BothNamesStructure("current-name-wins");
            check("Current game: a false current predicate takes precedence over the legacy name",
                NetCoop.TryRegisterCompletedStructure(bothNames, "p0") && Contains("current-name-wins"),
                "owner=" + NetCoop.StructureOwner("current-name-wins"));
            check("Structure state: a missing native object or predicate is not evidence of demolition",
                !GameBridge.IsDemolishedOrRubble(null) && !GameBridge.IsDemolishedOrRubble(new object()),
                "missing APIs are rejected by the compatibility gate rather than declaring a base fallen");
        }
        finally
        {
            NetCoop.Reset();
            NetBases.Reset();
        }
    }

    private static FakeStructure New(string id, bool claimed, bool done)
    {
        return new FakeStructure(id)
        { IsClaimedByPlayer = claimed, IsDone = done, Position = new Vector3(12f, 0f, 20f) };
    }

    private static bool Contains(string key)
    {
        return Contains(NetCoop.ControlledStructures, key);
    }

    private static bool Contains(IReadOnlyList<NetCoop.ControlledStructureView> list, string key)
    {
        for (int i = 0; i < list.Count; i++)
            if (list[i] != null && list[i].Key == key) return true;
        return false;
    }
}
