using System;
using System.Collections.Generic;
using System.Reflection;
using IFZ.ModPack;

internal static class FogHandshakeRegressionTests
{
    public sealed class Poller
    { public int Calls; public void CustomUpdate() { Calls++; } }

    public static void Run(Action<string, bool, string> check)
    {
        int oldFrame = UnityEngine.Time.frameCount;
        try
        {
            var section = new PerformanceSection
            {
                Enabled = true, LegacyTuning = true, AdaptiveFrameBudget = false, MinRepathIntervalGts = 0f,
                FrameSkips = new List<FrameSkipRule>
                {
                    // A pre-upgrade player configuration must be rejected at the hook entry.
                    new FrameSkipRule { Type = "Gameplay.FogOfWar.FogOfWarDetectable",
                        Method = "CustomUpdate", Interval = 3, Priority = 1 },
                    new FrameSkipRule { Type = typeof(Poller).FullName, Method = "CustomUpdate",
                        Interval = 4, Priority = 2 }
                }
            };
            PerformanceHooks.Apply(section);
            MethodInfo fogUpdate = typeof(Gameplay.FogOfWar.FogOfWarDetectable).GetMethod("CustomUpdate");
            MethodInfo pollUpdate = typeof(Poller).GetMethod("CustomUpdate");
            var finder = new Gameplay.FogOfWar.FogFinderFixture();
            var group = new Gameplay.FogOfWar.FogOfWarDetectable(finder);
            var poller = new Poller();
            int shownAt = -1;
            for (int frame = 0; frame < 10; frame++)
            {
                UnityEngine.Time.frameCount = frame;
                if (PerformanceHooks.FrameSkipPrefix(fogUpdate, group)) group.CustomUpdate();
                if (PerformanceHooks.FrameSkipPrefix(pollUpdate, poller)) poller.CustomUpdate();
                if (shownAt < 0 && group.Visible) shownAt = frame;
                finder.LateTick();
            }
            check("迷雾握手：旧配置中的3帧节流不再错过原生结果窗口并永久隐藏感染者",
                shownAt == 2 && group.Visible && group.ObserversCount == 1 && group.Calls == 10,
                "首次Add后下一帧完成、再下一帧读取；shownAt=" + shownAt
                + " calls=" + group.Calls + " observers=" + group.ObserversCount);
            check("迷雾握手：只拒绝不安全的异步消费者，其他表现节流保持生效",
                PerformanceHooks.AppliedCount == 1 && poller.Calls == 3,
                "hooks=" + PerformanceHooks.AppliedCount + " unrelatedPolls=" + poller.Calls);

            PerformanceHooks.RemoveAll();
            finder = new Gameplay.FogOfWar.FogFinderFixture();
            group = new Gameplay.FogOfWar.FogOfWarDetectable(finder);
            for (int frame = 0; frame < 10; frame++)
            {
                // Reproduce the removed rule against the same native-shaped pipeline.
                if (frame % 3 == 0) group.CustomUpdate();
                finder.LateTick();
            }
            check("迷雾握手：夹具确实复现旧规则覆盖结果导致观察者始终为0",
                !group.Visible && group.ObserversCount == 0 && group.Calls == 4,
                "对照组必须表现为真实丢失结果，不能用静态字符串替代行为证据");
        }
        finally
        {
            PerformanceHooks.RemoveAll();
            UnityEngine.Time.frameCount = oldFrame;
        }
    }
}

namespace Gameplay.FogOfWar
{
    // Mirrors the native job's successful next-LateTick completion. Results exist only
    // between completion and the following schedule, which replaces the NativeArray.
    public sealed class FogFinderFixture
    {
        private int _detectables;
        private int[] _results = new int[0];
        private bool _jobStarted;
        public int GetObserversNumber(int index)
        { return _jobStarted || _results.Length <= index ? -1 : _results[index]; }
        public int Add() { return _jobStarted ? -1 : _detectables++; }
        public void LateTick()
        {
            if (_jobStarted) { _detectables = 0; _jobStarted = false; return; }
            _results = new int[_detectables];
            for (int i = 0; i < _results.Length; i++) _results[i] = 1;
            _jobStarted = true;
        }
    }

    public sealed class FogOfWarDetectable
    {
        private readonly FogFinderFixture _finder;
        private int _currentIndex;
        private bool _isInFindRequest;
        public int ObserversCount { get; private set; }
        public int Calls { get; private set; }
        public bool Visible { get; private set; }
        public FogOfWarDetectable(FogFinderFixture finder) { _finder = finder; }
        public void CustomUpdate()
        {
            Calls++;
            int observers = _finder.GetObserversNumber(_currentIndex);
            if (_isInFindRequest && observers >= 0)
            { ObserversCount = observers; _isInFindRequest = false; }
            int index = _finder.Add();
            if (index != -1) { _currentIndex = index; _isInFindRequest = true; }
            Visible = ObserversCount > 0;
        }
    }
}
