using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using IFZ.ModPack;

internal static class HordePressureRegressionTests
{
    private const BindingFlags Static = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
    public struct Range
    {
        public int x { get; private set; }
        public int y { get; private set; }
        public Range(int minimum, int maximum) { x = minimum; y = maximum; }
    }
    public sealed class GroupAmount
    {
        public object Draft, Weapon;
        public int VehicleType;
        public List<int> VehicleModifications;
        public Range Amount, Size;
        public bool ScaleByDifficulty;
    }

    public static void Run(Action<string, bool, string> check)
    {
        WaveParameters(check);
        CommandAndSave(check);
    }

    private static void WaveParameters(Action<string, bool, string> check)
    {
        var saved = new Dictionary<FieldInfo, object>();
        foreach (FieldInfo field in typeof(NetDifficulty).GetFields(Static))
            if (!field.IsInitOnly && !field.IsLiteral) saved[field] = field.GetValue(null);
        FieldInfo hosting = typeof(NetPatches).GetField("_hosting", Static);
        object oldHosting = hosting.GetValue(null);
        float oldTide = NetPact.Tide;
        var peers = NetPeerRegistry.Snapshot();
        var bases = NetBases.Export();
        try
        {
            NetPeerRegistry.Reset(); NetBases.Reset();
            NetPeerRegistry.Join("host", "pressure-host");
            NetBases.Register("pressure-host-base", "p0", 0f, 0f, new object());
            hosting.SetValue(null, true);
            NetDifficulty.PerExtraPlayer = 0.12f; NetDifficulty.MaxMultiplier = 2.2f;
            SetDifficulty("_amountField", typeof(GroupAmount).GetField("Amount"));
            SetDifficulty("_sizeField", typeof(GroupAmount).GetField("Size"));
            SetDifficulty("_draftField", typeof(GroupAmount).GetField("Draft"));
            SetDifficulty("_vecX", typeof(Range).GetProperty("x"));
            SetDifficulty("_vecY", typeof(Range).GetProperty("y"));
            SetDifficulty("_vecCtor", typeof(Range).GetConstructor(new[] { typeof(int), typeof(int) }));
            var original = new GroupAmount { Draft = new object(), Weapon = new object(),
                VehicleType = 2, VehicleModifications = new List<int> { 3, 7 }, ScaleByDifficulty = true,
                Amount = new Range(10, 20), Size = new Range(4, 8) };
            var source = new List<GroupAmount> { original };
            NetPact.SetTide(2f);
            GroupAmount higher = Apply(source);
            check("尸潮压力：房主独自开房的2倍压力真实增大原生生成数量",
                higher != null && higher.Amount.x == 20 && higher.Amount.y == 40
                && higher.Size.x == 4 && higher.Size.y == 8,
                "压力只乘一遍波次数量，不能只是HUD数字或在仅一人时失效");
            check("尸潮压力：调整保留原生蓝图装备载具且不污染下次生成定义",
                higher != null && !ReferenceEquals(higher, original)
                && ReferenceEquals(higher.Draft, original.Draft) && ReferenceEquals(higher.Weapon, original.Weapon)
                && higher.VehicleType == 2 && ReferenceEquals(higher.VehicleModifications, original.VehicleModifications)
                && higher.ScaleByDifficulty && original.Amount.x == 10 && original.Amount.y == 20
                && original.Size.x == 4 && original.Size.y == 8,
                "下一波必须重新读取未改变的原版定义");
            NetPact.SetTide(0.5f);
            GroupAmount lower = Apply(source);
            check("尸潮压力：0.5倍压力能够真实减少原生尸潮数量",
                lower != null && lower.Amount.x == 5 && lower.Amount.y == 10
                && lower.Size.x == 4 && lower.Size.y == 8,
                "不能只处理大于1的难度倍率");
            NetPeerRegistry.Join("guest", "pressure-guest");
            NetBases.Register("pressure-guest-base", "p1", 50f, 50f, new object());
            NetPact.SetTide(0.5f);
            GroupAmount shared = Apply(source);
            check("尸潮压力：多人基地分配和玩家压力只各生效一次",
                shared != null && shared.Amount.x == 11 && shared.Amount.y == 21
                && shared.Size.x == 4 && shared.Size.y == 9,
                "两人两基地的半压波次应为11至21组，每组4至9人");
            hosting.SetValue(null, false);
            NetPact.SetTide(2f);
            object[] solo = { source };
            NetDifficulty.CreateSwarmPrefix(solo);
            check("尸潮压力：离开联机后的原版单机生成不受残留房间人数和压力影响",
                ReferenceEquals(solo[0], source) && original.Amount.x == 10 && original.Amount.y == 20,
                "联机钩子安装着也必须遵守当前房主会话范围");
        }
        finally
        {
            foreach (var pair in saved) pair.Key.SetValue(null, pair.Value);
            hosting.SetValue(null, oldHosting);
            typeof(NetPact).GetField("_tide", Static).SetValue(null, oldTide);
            NetPeerRegistry.ApplyRoster(peers); NetBases.Import(bases);
        }
    }

    private static GroupAmount Apply(List<GroupAmount> source)
    {
        object[] arguments = { source };
        NetDifficulty.CreateSwarmPrefix(arguments);
        IList result = arguments[0] as IList;
        return result != null && result.Count == 1 ? result[0] as GroupAmount : null;
    }

    private static void CommandAndSave(Action<string, bool, string> check)
    {
        FieldInfo dirty = typeof(NetCoop).GetField("_worldDirty", Static);
        bool oldDirty = (bool)dirty.GetValue(null);
        float oldTide = NetPact.Tide;
        string directory = Path.Combine(Path.GetTempPath(), "ifz-pressure-save-" + Guid.NewGuid().ToString("N"));
        try
        {
            int applied = 0;
            var env = new NetCmd.Env { HostAuthority = true, SetTide = delegate(float pressure) { applied++; NetPact.SetTide(pressure); } };
            NetPact.SetTide(1f); dirty.SetValue(null, false);
            bool refused = true;
            foreach (float invalid in new[] { float.NaN, float.PositiveInfinity, float.NegativeInfinity, 0.25f, 4f })
            {
                NetMessage response = NetCmd.Execute(NetCmd.EncTide(invalid, 7), env);
                var reader = new NetReader(response.Payload); reader.U16();
                refused &= !reader.Bool();
            }
            check("尸潮压力：非法倍率在指令边界拒绝且不污染世界状态",
                refused && applied == 0 && NetPact.Tide == 1f && !(bool)dirty.GetValue(null),
                "NaN和无穷不能绕过范围判断");
            NetMessage missing = NetCmd.Execute(NetCmd.EncTide(2f, 8), new NetCmd.Env { HostAuthority = true });
            var missingReader = new NetReader(missing.Payload); missingReader.U16();
            check("尸潮压力：房主控制器不可用时明确拒绝而不是显示成功",
                !missingReader.Bool() && NetPact.Tide == 1f && !(bool)dirty.GetValue(null),
                "成功回执必须对应真实执行");
            NetPact.SetTide(2.5f);
            bool changed = (bool)dirty.GetValue(null); dirty.SetValue(null, false);
            NetPact.SetTide(2.5f);
            bool unchanged = !(bool)dirty.GetValue(null);
            NetPact.SetTide(float.NaN);
            check("尸潮压力：真实改动标记保存，重复值和无效输入不产生变更",
                changed && unchanged && !(bool)dirty.GetValue(null) && NetPact.Tide == 2.5f,
                "自动保存必须能发现实际压力变更");
            NetCoop.Reset(); NetCoop.Arm();
            NetPact.SetTide(2.5f);
            string frozen = NetCoop.CaptureSaveSnapshot();
            NetPact.SetTide(0.5f);
            NetCoop.WriteSaveSnapshot(directory, frozen);
            NetCoop.Load(directory);
            check("尸潮压力：原生存档冻结快照保留当时倍率并无脏恢复",
                NetPact.Tide == 2.5f && !NetCoop.Dirty,
                "写盘完成前的后续按钮操作不能改写已冻结存档");
            File.WriteAllText(Path.Combine(directory, "coop.json"), "{\"Seats\":{}}");
            NetCoop.Load(directory);
            check("尸潮压力：旧档缺少倍率时使用1倍而非上一局残值",
                NetPact.Tide == 1f && !NetCoop.Dirty,
                "旧版存档升级要保留原始难度");
            NetPact.SetTide(2f);
            NetCoop.Load(Path.Combine(directory, "no-sidecar"));
            check("尸潮压力：切换无多人伴随存档的世界时清除上一局倍率",
                NetPact.Tide == 1f && !NetCoop.Dirty,
                "其他存档不能继承上一世界的尸潮压力");
        }
        finally
        {
            NetCoop.Reset();
            typeof(NetPact).GetField("_tide", Static).SetValue(null, oldTide);
            dirty.SetValue(null, oldDirty);
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }

    private static void SetDifficulty(string name, object value)
    { typeof(NetDifficulty).GetField(name, Static).SetValue(null, value); }
}
