using System;
using UnityEngine;

namespace IFZ.ModPack
{
    /// <summary>
    /// 首次进主菜单时，用**游戏自己的弹窗**告知遥测与隐私处理。
    ///
    /// 三个条件同时满足才弹，任一不满足就静默跳过：
    ///   1. 启动后满 2.5 秒（主菜单的入场动画跑完，别盖在 Logo 上）
    ///   2. 还在主菜单（GameInitializer.IsGameStarted 为 false）
    ///   3. 遥测确实开着（关掉遥测的人不该被这个弹窗打扰）
    ///
    /// 测试期每次启动都弹一次（进程内只弹一次，靠 _done 兜住，不会每帧重复）。
    /// 正式版要改成只弹一次时，在这里加一次「已读」判断即可。
    /// </summary>
    public static class TelemetryNotice
    {
        private const float DelaySeconds = 2.5f;

        // 文案照用户原话，只在「补充」前分段：原版弹窗一屏放不下 60 个字的一整段。
        private const string Body =
            "mod处于测试阶段，为便于分析与排查故障，"
            + "将收集游玩过程中产生的日志并上传，一定会做好隐私保护！\n\n"
            + "补充：后续正式版将移除相关代码。";

        private static float _elapsed;
        private static bool _done;
        private static bool _showing;

        /// <summary>
        /// 提示还挂在屏幕上。自动更新拿它当闸门：玩家正在读隐私说明的时候，
        /// 上面再盖一个「有新版本」既没礼貌也会把说明顶掉。
        /// </summary>
        public static bool Pending { get { return _showing; } }

        /// <summary>主线程每帧调用。内部只在未完成前做几次廉价判断。</summary>
        public static void Tick()
        {
            if (_done) return;
            // 配置还没读进来时 Telemetry.Enabled 还是 false。以前这里会被当成
            // 「玩家关了遥测」，顺手把 _done 置位，于是这一次运行再也不会弹——
            // 而启动永远超过 2.5 秒，等于这条提示从来没生效过（2026-11-28 实测）。
            if (!Telemetry.Booted) return;
            _elapsed += Time.unscaledDeltaTime;
            if (!Telemetry.Enabled) { _done = true; return; }
            if (ModPackRunner.GameStarted()) return;
            if (!NativeMount.MainMenuActive()) return;
            // 起点是主菜单真正建好的那一刻：loading 屏上弹出来玩家看不见，
            // 场景一重建还会把它跟着销毁。
            float since = MenuInject.MenuAwakeAt > 0f
                ? Time.unscaledTime - MenuInject.MenuAwakeAt
                : _elapsed;
            if (since < DelaySeconds) return;
            _done = true;

            Action closed = delegate { _showing = false; };
            if (DecisionPanel.ShowMessage(Body, "测试版说明", "我知道了", closed, closed))
            {
                _showing = true;
                ModPackLog.Info("telemetry notice shown on the main menu");
            }
            else
                // 弹窗不可用（换版本/换皮肤）时不阻塞，但留痕便于排查「为什么没提示」
                ModPackLog.Warn("telemetry notice skipped: native popup unavailable");
        }

        /// <summary>测试用：把「这次运行已经弹过」的状态清掉。</summary>
        public static void ResetForTests()
        {
            _done = _showing = false;
            _elapsed = 0f;
        }
    }
}
