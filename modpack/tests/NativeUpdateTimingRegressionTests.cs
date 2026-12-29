using System;
using System.Collections.Generic;
using System.Reflection;
using IFZ.ModPack;

internal static class NativeUpdateTimingRegressionTests
{
    public sealed class Poller { public int Calls; public void CustomUpdate() { Calls++; } }

    public static void Run(Action<string, bool, string> check)
    {
        int oldFrame = UnityEngine.Time.frameCount;
        try
        {
            var gun = new Gameplay.Vehicles.MachineGunHandler();
            var birds = new Controllers.Birds.BirdsController();
            var blip = new UI.Effects.BlipCanvas();
            var analytics = new Analytics.AnalyticsSender();
            var achievements = new Achievements.AchievementsManager();
            var poller = new Poller();
            object[] targets = { gun, birds, blip, analytics, achievements, poller };
            string[] methods = { "CustomUpdate", "Update", "Update", "Update", "CustomUpdate", "CustomUpdate" };
            var rules = new List<FrameSkipRule>();
            var updates = new MethodInfo[targets.Length];
            for (int i = 0; i < targets.Length; i++)
            {
                Type type = targets[i].GetType();
                rules.Add(new FrameSkipRule { Type = type.FullName, Method = methods[i],
                    Interval = i >= 4 ? 4 : 3, Priority = 2 });
                updates[i] = type.GetMethod(methods[i]);
            }
            PerformanceHooks.Apply(new PerformanceSection { Enabled = true, LegacyTuning = true,
                AdaptiveFrameBudget = false, MinRepathIntervalGts = 0f, FrameSkips = rules });
            gun.UpdateTarget();
            int firstShot = -1;
            for (int frame = 0; frame < 16; frame++)
            {
                UnityEngine.Time.frameCount = frame;
                gun.NativeTweenTick();
                achievements.RecordGrenadeKill();
                for (int i = 0; i < targets.Length; i++)
                    if (PerformanceHooks.FrameSkipPrefix(updates[i], targets[i]))
                        updates[i].Invoke(targets[i], null);
                if (gun.TryAttack() && firstShot < 0) firstShot = frame;
            }
            check("原生射击时序：旧配置不再把换靶停火等待从5帧拖到13帧",
                firstShot == 5 && gun.Calls == 16,
                "firstShot=" + firstShot + " turretUpdates=" + gun.Calls);
            check("原生增量计时：旧鸟群/告警/统计节流均被拒绝，安全轮询保留",
                PerformanceHooks.AppliedCount == 1 && birds.Calls == 16
                && blip.Calls == 16 && analytics.Calls == 16 && poller.Calls == 4,
                "hooks=" + PerformanceHooks.AppliedCount + " birds=" + birds.Calls
                + " blip=" + blip.Calls + " analytics=" + analytics.Calls
                + " safePolls=" + poller.Calls);
            check("原生成就：不同帧的手雷击杀不会合并成单帧达标而误解锁",
                !achievements.Completed && achievements.Calls == 16,
                "completed=" + achievements.Completed + " updates=" + achievements.Calls);

            PerformanceHooks.RemoveAll();
            gun = new Gameplay.Vehicles.MachineGunHandler();
            gun.UpdateTarget();
            firstShot = -1;
            for (int frame = 0; frame < 16; frame++)
            {
                gun.NativeTweenTick();
                if (frame % 3 == 0) gun.CustomUpdate();
                if (gun.TryAttack() && firstShot < 0) firstShot = frame;
            }
            check("原生射击时序：对照组复现累计deltaTime丢帧导致换靶长时间停火",
                firstShot == 13 && gun.Calls == 6,
                "firstShot=" + firstShot + " turretUpdates=" + gun.Calls);
            achievements = new Achievements.AchievementsManager();
            for (int frame = 0; frame < 5; frame++)
            {
                achievements.RecordGrenadeKill();
                if (frame % 4 == 0) achievements.CustomUpdate();
            }
            check("原生成就：对照组复现4帧节流把多帧击杀拼成错误成就",
                achievements.Completed && achievements.Calls == 2,
                "completed=" + achievements.Completed + " updates=" + achievements.Calls);
        }
        finally
        {
            PerformanceHooks.RemoveAll();
            UnityEngine.Time.frameCount = oldFrame;
        }
    }
}

namespace Gameplay.Vehicles
{
    // Native UpdateTarget sets rotating before CustomUpdate can start the new tween.
    // CustomUpdate accumulates one deltaTime; CharacterFightHandler rejects attacks
    // while rotating. Tween completion itself runs outside this throttled method.
    public sealed class MachineGunHandler
    {
        private float _elapsedTime;
        private float _turretMoveTime = 1f;
        private bool _isTurretRotating;
        private bool _tweenPending;
        public int Calls;
        public void UpdateTarget() { _isTurretRotating = true; }
        public void NativeTweenTick()
        { if (_tweenPending) { _tweenPending = false; _isTurretRotating = false; } }
        public void CustomUpdate()
        {
            Calls++;
            _elapsedTime += 0.25f;
            if (_elapsedTime > _turretMoveTime)
            {
                _turretMoveTime = 0.25f;
                _isTurretRotating = true;
                _tweenPending = true;
                _elapsedTime = 0f;
            }
        }
        public bool TryAttack() { return !_isTurretRotating; }
    }
}

namespace Controllers.Birds
{ public sealed class BirdsController { public int Calls; public void Update() { Calls++; } } }
namespace UI.Effects
{ public sealed class BlipCanvas { public int Calls; public void Update() { Calls++; } } }
namespace Analytics
{ public sealed class AnalyticsSender { public int Calls; public void Update() { Calls++; } } }
namespace Achievements
{
    public sealed class AchievementsManager
    {
        private int _killedPerFrameCounter;
        public int Calls;
        public bool Completed;
        public void RecordGrenadeKill() { _killedPerFrameCounter++; }
        public void CustomUpdate()
        {
            Calls++;
            if (_killedPerFrameCounter >= 2) Completed = true;
            _killedPerFrameCounter = 0;
        }
    }
}
