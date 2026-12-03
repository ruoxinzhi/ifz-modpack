using System;
using System.Collections.Generic;
using System.Reflection;
using IFZ.ModPack;
using UnityEngine;

internal static class HeadquartersHomeRegressionTests
{
    private sealed class NativeHq
    {
        private object _mainHq;
        private bool _hqWasSet, _firstHqWasSet;
        public int FirstStarts, Loaded;
        public static object MainHeadquarter { get; private set; }
        public object MainHq
        {
            get { return _mainHq; }
            set
            {
                if (value == null) return; // The native setter refuses null.
                _mainHq = MainHeadquarter = value;
                if (!_hqWasSet)
                {
                    _hqWasSet = true;
                    if (!_firstHqWasSet) { _firstHqWasSet = true; FirstStarts++; }
                    Loaded++;
                }
                BehaviorDesigner.Runtime.GlobalVariables.Instance.SetVariableValue("Hq", value);
            }
        }
        public bool Initialized { get { return _hqWasSet && _firstHqWasSet; } }
    }
    private sealed class SelectedBuilding
    {
        public string Id;
        public int Adaptations;
        public string GetId() { return Id; }
        public void AdaptImmediately() { if (NetHeadquarters.AdaptPrefix()) Adaptations++; }
    }
    private sealed class NativePicker
    {
        public object _selectedBuilding;
        public float _currPartialValue = 1f;
        public int Prepared, Started, Completed;
        public void HandleOnMapGenerated(object proposed) { Prepared++; }
        public void HandleGameStarted(object proposed) { Started++; }
        public bool CanBeHorizontallyAdapted(object building) { return false; }
        public void OnSelectionConfirmed()
        { Completed++; ((SelectedBuilding)_selectedBuilding).AdaptImmediately(); }
    }

    public static void Run(Action<string, bool, string> check)
    {
        MethodInfo sync = typeof(NetHeadquarters).GetMethod("SyncLocalHome",
            BindingFlags.NonPublic | BindingFlags.Static, null,
            new[] { typeof(object), typeof(string) }, null);
        Func<object, string, bool> run = (controller, seat) =>
            sync != null && (bool)sync.Invoke(null, new object[] { controller, seat });
        try
        {
            NetHeadquarters.Reset();
            NetBases.Reset();
            var native = new NativeHq();
            object startingHome = new object();
            native.MainHq = startingHome;
            int startingPopulationCalls = native.FirstStarts;
            check("原生总部：开局尚未登记多人基地时保留原生总部",
                run(native, "p0") && ReferenceEquals(native.MainHq, startingHome)
                && ReferenceEquals(NativeHq.MainHeadquarter, startingHome),
                "不能在原生异步创建开局居民的窗口清空总部");

            NetBases.Register("home-first", "p0", 0f, 0f, startingHome);
            bool firstBound = run(native, "p0");
            object capturedHome = new object();
            NetBases.Register("home-captured", "p0", 10f, 10f, capturedHome);
            check("原生总部：主机正式主基地变化同步返回总部目标且不重复开局人口",
                firstBound && run(native, "p0")
                && ReferenceEquals(native.MainHq, capturedHome)
                && ReferenceEquals(NativeHq.MainHeadquarter, capturedHome)
                && native.FirstStarts == startingPopulationCalls,
                "原生主基地引用必须跟随本机席位的新总部");

            NetBases.Fallen("home-captured", 1);
            bool cleared = run(native, "p0");
            check("原生总部：失去正式总部会清除实例静态和行为树目标",
                cleared && native.MainHq == null && NativeHq.MainHeadquarter == null
                && BehaviorDesigner.Runtime.GlobalVariables.Instance.GetVariableValue("Hq") == null
                && native.Initialized && native.FirstStarts == startingPopulationCalls,
                "不能调用拒绝null的原生setter假报清理成功或重置首次标记");

            native.MainHq = new object();
            check("原生总部：失去总部后原版自动选到别人的楼也会被再次清理",
                run(native, "p0") && native.MainHq == null
                && NativeHq.MainHeadquarter == null, "正式绑定历史保持到房间重置");

            NetHeadquarters.Reset();
            NetBases.Reset();
            var guest = new NativeHq();
            object mirroredHome = new object();
            NetBases.Register("home-mirror", "p1", 0f, 0f, mirroredHome);
            check("原生总部：权威已创建的镜像总部不再触发首次资源居民初始化",
                run(guest, "p1") && ReferenceEquals(guest.MainHq, mirroredHome)
                && guest.FirstStarts == 0 && guest.Loaded == 1 && guest.Initialized,
                "保留原生加载信号并抑制重复首次初始化");
            HostRebuild(run, check);
            HostReload(run, check);
            GuestRelocation(check);
        }
        finally
        {
            NetHeadquarters.Reset();
            NetBases.Reset();
            BehaviorDesigner.Runtime.GlobalVariables.Instance.Clear();
        }
    }

    private static void HostRebuild(Func<object, string, bool> sync, Action<string, bool, string> check)
    {
        Func<bool> oldGuest = NetHeadquarters.GuestMode;
        Func<string> oldSeat = NetHeadquarters.MySeat;
        var oldClaim = NetHeadquarters.SendClaim;
        FieldInfo hostMode = typeof(NetHeadquarters).GetField("HostMode", BindingFlags.Public | BindingFlags.Static);
        object oldHost = hostMode == null ? null : hostMode.GetValue(null);
        try
        {
            NetHeadquarters.Reset(); NetBases.Reset();
            NetHeadquarters.GuestMode = () => false;
            NetHeadquarters.MySeat = () => "p0";
            if (hostMode != null) hostMode.SetValue(null, (Func<bool>)(() => true));
            var picker = new NativePicker();
            typeof(NetHeadquarters).GetField("_controller", BindingFlags.Static | BindingFlags.NonPublic)
                .SetValue(null, picker);
            check("原生总部：房主开局初始化期间不会进入多人重建入口",
                !NetHeadquarters.BeginSelection() && picker.Started == 0,
                "首次总部必须由原生开局流程完成");

            var native = new NativeHq();
            object first = new object(); native.MainHq = first;
            int startingCalls = native.FirstStarts;
            NetBases.Register("rebuild-first", "p0", 0f, 0f, first);
            sync(native, "p0");
            NetBases.Fallen("rebuild-first", 2); sync(native, "p0");
            bool opened = NetHeadquarters.BeginSelection();
            check("原生总部：房主失去总部后能打开正式原生选择流程",
                opened && NetHeadquarters.Selecting && picker.Prepared == 1 && picker.Started == 1,
                "开局之后失去总部必须仍可重建");

            var rebuilt = new SelectedBuilding { Id = "rebuild-second" };
            picker._selectedBuilding = rebuilt;
            int claims = 0;
            NetHeadquarters.SendClaim = delegate(object building, float partial, bool horizontal)
            {
                claims++; rebuilt.Adaptations++;
                NetBases.Register(rebuilt.Id, "p0", 10f, 20f, rebuilt);
                return 73;
            };
            bool vanilla = NetHeadquarters.ConfirmPrefix(picker);
            if (vanilla) picker.OnSelectionConfirmed();
            NetHeadquarters.Tick();
            check("原生总部：房主重建只经权威认领一次并完成原生界面清理",
                !vanilla && claims == 1 && picker.Completed == 1 && rebuilt.Adaptations == 1
                && !NetHeadquarters.Selecting && !NetHeadquarters.Pending
                && NetBases.Of("p0") != null && NetBases.Of("p0").Key == rebuilt.Id,
                "不能跳过权威登记或重复调用原生改造");
            bool bound = sync(native, "p0");
            bool reopened = NetHeadquarters.BeginSelection();
            check("原生总部：重建不再触发开局人口资源且有总部时拒绝重复领建",
                bound && ReferenceEquals(native.MainHq, rebuilt) && native.FirstStarts == startingCalls
                && !reopened && claims == 1, "恢复总部不能变成反复领取开局人口物资");
            NetBases.Fallen(rebuilt.Id, 3); sync(native, "p0");
            bool selectingAgain = NetHeadquarters.BeginSelection();
            var won = new SelectedBuilding { Id = "rebuild-captured" };
            NetBases.Register(won.Id, "p0", 40f, 50f, won);
            NetHeadquarters.Tick();
            check("原生总部：选址期间得到权威总部会退出旧选择而不重复认领",
                selectingAgain && !NetHeadquarters.Selecting && !NetHeadquarters.Pending
                && claims == 1 && NetBases.Of("p0").Key == won.Id,
                "占领恢复总部时不能卡在已打开的选择界面");
        }
        finally
        {
            NetHeadquarters.Reset(); NetBases.Reset();
            NetHeadquarters.GuestMode = oldGuest; NetHeadquarters.MySeat = oldSeat;
            NetHeadquarters.SendClaim = oldClaim;
            if (hostMode != null) hostMode.SetValue(null, oldHost);
        }
    }

    private static void HostReload(Func<object, string, bool> sync, Action<string, bool, string> check)
    {
        Func<bool> oldGuest = NetHeadquarters.GuestMode, oldHost = NetHeadquarters.HostMode;
        Func<string> oldSeat = NetHeadquarters.MySeat;
        try
        {
            NetHeadquarters.Reset(); NetBases.Reset();
            NetHeadquarters.GuestMode = () => false; NetHeadquarters.HostMode = () => true;
            NetHeadquarters.MySeat = () => "p0";
            var opening = new NativeHq();
            object openingHome = new object(); opening.MainHq = openingHome;
            object foreign = new object();
            NetBases.Register("reload-foreign", "p1", 20f, 20f, foreign);
            check("原生总部：未登记的原生开局总部不会因其他基地记录而清空",
                sync(opening, "p0") && ReferenceEquals(opening.MainHq, openingHome),
                "原版异步生成居民期间不能把新总部判成已丢失");

            // A loaded defeated host may be auto-bound by native code to a surviving guest HQ.
            NetHeadquarters.Reset();
            var loaded = new NativeHq(); loaded.MainHq = foreign;
            int originalStarts = loaded.FirstStarts;
            var picker = new NativePicker();
            typeof(NetHeadquarters).GetField("_controller", BindingFlags.Static | BindingFlags.NonPublic)
                .SetValue(null, picker);
            bool cleared = sync(loaded, "p0");
            bool started = NetHeadquarters.BeginSelection();
            check("原生总部：退房重开后无自己总部的房主仍能重建",
                cleared && loaded.MainHq == null && NativeHq.MainHeadquarter == null
                && started && NetHeadquarters.Selecting && picker.Started == 1
                && loaded.FirstStarts == originalStarts,
                "重建资格从已初始化的权威世界恢复，不能只依赖会话内临时绑定历史");
        }
        finally
        {
            NetHeadquarters.Reset(); NetBases.Reset();
            NetHeadquarters.GuestMode = oldGuest; NetHeadquarters.HostMode = oldHost;
            NetHeadquarters.MySeat = oldSeat;
        }
    }

    private static void GuestRelocation(Action<string, bool, string> check)
    {
        Func<bool> oldGuest = NetHeadquarters.GuestMode, oldHost = NetHeadquarters.HostMode;
        Func<string> oldSeat = NetHeadquarters.MySeat;
        var oldClaim = NetHeadquarters.SendClaim;
        try
        {
            NetHeadquarters.Reset(); NetBases.Reset();
            NetHeadquarters.GuestMode = () => true; NetHeadquarters.HostMode = () => false;
            NetHeadquarters.MySeat = () => "p1";
            var oldHome = new SelectedBuilding { Id = "relocate-old" };
            var newHome = new SelectedBuilding { Id = "relocate-new" };
            NetBases.Register(oldHome.Id, "p1", 0f, 0f, oldHome);
            var picker = new NativePicker { _selectedBuilding = newHome };
            typeof(NetHeadquarters).GetField("_controller", BindingFlags.Static | BindingFlags.NonPublic)
                .SetValue(null, picker);
            NetHeadquarters.WorldReady(); NetHeadquarters.RosterReceived();
            int claims = 0;
            NetHeadquarters.SendClaim = delegate(object building, float partial, bool horizontal)
            { claims++; return (ushort)(90 + claims); };
            bool started = NetHeadquarters.BeginSelection();
            NetHeadquarters.Tick();
            bool oldKept = started && NetHeadquarters.Selecting && claims == 0 && picker.Completed == 0;
            bool vanilla = NetHeadquarters.ConfirmPrefix(picker);
            NetHeadquarters.OnResult(91, false, "occupied");
            typeof(NetHeadquarters).GetMethod("RetrySetup", BindingFlags.Static | BindingFlags.NonPublic)
                .Invoke(null, null);
            bool retryOpened = NetHeadquarters.Selecting && picker.Started == 2 && claims == 1;
            NetHeadquarters.ConfirmPrefix(picker);
            NetBases.Register(newHome.Id, "p1", 10f, 20f, newHome);
            NetHeadquarters.Tick();
            bool waiting = !vanilla && claims == 2 && NetHeadquarters.Pending && picker.Completed == 0;
            NetHeadquarters.OnResult(92, true, "claimed");
            NetHeadquarters.RosterReceived();
            NetHeadquarters.Tick();
            check("原生总部：客人更换总部保留旧记录直至新请求与回执齐备",
                oldKept && retryOpened && waiting && claims == 2 && picker.Completed == 1
                && !NetHeadquarters.Selecting && !NetHeadquarters.Pending
                && NetBases.Of("p1").Key == newHome.Id,
                "已有总部是更换起点，不能当成新的权威确认或禁止已支持的更换流程");
        }
        finally
        {
            NetHeadquarters.Reset(); NetBases.Reset();
            NetHeadquarters.GuestMode = oldGuest; NetHeadquarters.HostMode = oldHost;
            NetHeadquarters.MySeat = oldSeat; NetHeadquarters.SendClaim = oldClaim;
        }
    }
}

namespace BehaviorDesigner.Runtime
{
    public sealed class GlobalVariables
    {
        private readonly Dictionary<string, object> _values = new Dictionary<string, object>();
        public static GlobalVariables Instance { get; } = new GlobalVariables();
        public void SetVariableValue(string name, object value) { _values[name] = value; }
        public object GetVariableValue(string name)
        { object value; return _values.TryGetValue(name, out value) ? value : null; }
        public void Clear() { _values.Clear(); }
    }
}
