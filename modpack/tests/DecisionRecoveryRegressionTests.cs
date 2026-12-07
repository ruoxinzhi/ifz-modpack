using System;
using System.Collections.Generic;
using System.Reflection;
using IFZ.ModPack;

internal static class DecisionRecoveryRegressionTests
{
    private const BindingFlags Hidden = BindingFlags.Static | BindingFlags.NonPublic;
    internal sealed class Button
    {
        public string Text;
        public Action Click;
        public void SetText(string value) { Text = value; }
        public void SetAction(Action value) { Click = value; }
    }
    internal sealed class Popup
    {
        public bool Fail, Open;
        public string Title, Body;
        public Button[] Buttons;
        public int Attempts;
        public void Show(string text, Button[] buttons, string title)
        {
            Attempts++;
            if (Fail) throw new InvalidOperationException("native window unavailable");
            Open = true; Title = title; Body = text; Buttons = buttons;
        }
        public void ResetPopup() { Open = false; }
        public void Click(int index)
        {
            if (Buttons == null || index < 0 || index >= Buttons.Length) return;
            Action action = Buttons[index].Click;
            ResetPopup(); // DecisionButton.Init registers native reset before our callback.
            action();
        }
    }
    private sealed class HqCanvas
    {
        public string Text;
        public Button Retry, Close;
        public bool Open;
        public void Setup(string text, Button retry, Button close)
        { Text = text; Retry = retry; Close = close; Open = true; }
        public void Clear() { Open = false; }
        public void ClickRetry() { Clear(); if (Retry != null && Retry.Click != null) Retry.Click(); }
    }
    private sealed class HqSetter
    {
        public readonly HqCanvas _hqSelectionCanvas = new HqCanvas();
        public bool Fail = true;
        public void HandleOnMapGenerated(object unused)
        { if (Fail) throw new InvalidOperationException("picker unavailable"); }
        public void HandleGameStarted(object unused) { }
    }

    public static void Run(Action<string, bool, string> check)
    {
        var saved = new Dictionary<string, object>();
        foreach (string name in new[] { "_popup", "_settingsType", "_popupShow",
            "_settingsText", "_settingsAction", "_bindFailures", "_bindRetryAt" })
            saved[name] = Field(typeof(DecisionPanel), name).GetValue(null);
        Func<bool> guest = NetHeadquarters.GuestMode;
        Func<string> seat = NetHeadquarters.MySeat;
        var savedBases = NetBases.Export();
        try
        {
            DecisionPanel.Reset();
            var popup = new Popup { Fail = true };
            Bind(popup);
            int resolved = 0, expired = 0;
            DecisionPanel.Push(new Decision { Id = "recovery-first", Title = "First",
                OnExpire = delegate { expired++; },
                Options = new List<DecisionOption> { new DecisionOption { Label = "Choose",
                    Resolve = delegate { resolved++; } } } });
            DecisionPanel.Tick();
            check("决策恢复：原生弹窗失败保留决定且不锁住操作菜单",
                DecisionPanel.Current != null && DecisionPanel.Pending == 1
                && !DecisionPanel.Active && resolved == 0 && expired == 0,
                "失败不能当成玩家已作决定或挡住恢复入口");
            Action retry = FindAction("重试打开决定");
            Action close = FindAction("关闭未显示的决定");
            check("决策恢复：失败后的重试与关闭是可执行操作",
                retry != null && close != null, "两个入口都应注册到官方 Mod 操作菜单");
            popup.Fail = false;
            if (retry != null) retry();
            popup.Click(0);
            check("决策恢复：原生窗口恢复后只结算一次",
                resolved == 1 && expired == 0 && DecisionPanel.Pending == 0,
                "重试不能提前结算或重复执行");

            popup.Fail = true;
            DecisionPanel.Push(new Decision { Id = "recovery-close", Title = "Close",
                OnExpire = delegate { expired++; }, Options = new List<DecisionOption>
                { new DecisionOption { Label = "Choose", Resolve = delegate { resolved++; } } } });
            DecisionPanel.Push(new Decision { Id = "recovery-next", Title = "Next",
                Options = new List<DecisionOption> { new DecisionOption { Label = "Next" } } });
            DecisionPanel.Tick();
            close = FindAction("关闭未显示的决定");
            popup.Fail = false;
            if (close != null) close();
            check("决策恢复：关闭失败提示释放后续队列且不触发默认后果",
                DecisionPanel.Current != null && DecisionPanel.Current.Id == "recovery-next"
                && popup.Open && resolved == 1 && expired == 0, "关闭必须只关闭指定失败提示");

            DecisionPanel.Reset();
            FactionControl.Reset();
            popup.Fail = true;
            var factionSettings = new FactionSection
            { DaysBetweenDemands = 1, RecoveryPerDay = 0f };
            FactionControl.OnDay(1, factionSettings);
            FactionControl.OnDay(2, factionSettings);
            DecisionPanel.Tick();
            close = FindAction("关闭未显示的决定");
            bool offered = FactionControl.HasDemand && close != null;
            if (close != null) close();
            check("决策恢复：关闭未显示的派系诉求释放挂起状态且没有代价",
                offered && !FactionControl.HasDemand
                && Math.Abs(FactionControl.Loyalty(Faction.Workers) - 0.6f) < 0.001f
                && FactionControl.Conceded == 0 && FactionControl.Refused == 0
                && FactionControl.Suppressed == 0,
                "pending=" + FactionControl.HasDemand + " refused=" + FactionControl.Refused);
            FactionControl.OnDay(3, factionSettings);
            DecisionPanel.Tick();
            check("决策恢复：关闭失败诉求后后续派系诉求仍会出现",
                FactionControl.HasDemand && DecisionPanel.Current != null
                && DecisionPanel.Current.Id == "faction_p0_Workers_3",
                "current=" + (DecisionPanel.Current == null ? "none" : DecisionPanel.Current.Id));
            DecisionPanel.Reset();
            FactionControl.Reset();
            popup.Fail = false;
            DecisionPanel.ShowActions("First menu", "First",
                new List<KeyValuePair<string, Action>> { new KeyValuePair<string, Action>("Open next",
                    delegate { DecisionPanel.ShowMessage("Second menu", "Second", "OK", null); }) }, null);
            popup.Click(0);
            check("原生弹窗：动作打开的下一层窗口不会被旧回调误关",
                popup.Open && popup.Title == "Second", "原生按钮在业务回调前已经 ResetPopup");

            popup.Click(0);
            FieldInfo warning = Field(typeof(GameplayPersistence), "_pendingSaveError");
            object savedWarning = warning.GetValue(null);
            try
            {
                warning.SetValue(null, null);
                ModPackHud.RemoveAll();
                bool emptyShown = ModActionHub.Show();
                check("原生操作菜单：没有可用动作时仍显示原因",
                    !emptyShown && !popup.Open && NetPatches.NoticeLine().Contains("没有可执行"),
                    "空状态通过当前页面提示，不占用决定弹窗");
            }
            finally { warning.SetValue(null, savedWarning); }

            GuestDecisionDriver(popup, check);

            popup.Fail = true;
            var setter = new HqSetter();
            NetHeadquarters.Reset();
            NetBases.Reset();
            NetHeadquarters.GuestMode = delegate { return true; };
            NetHeadquarters.MySeat = delegate { return "p1"; };
            Field(typeof(NetHeadquarters), "_controller").SetValue(null, setter);
            NetHeadquarters.WorldReady(); NetHeadquarters.RosterReceived();
            Field(typeof(NetHeadquarters), "_selectAttempts").SetValue(null, 9);
            NetHeadquarters.BeginSelection();
            check("总部恢复：通用弹窗失败时仍由原生总部窗口显示重试",
                setter._hqSelectionCanvas.Open && setter._hqSelectionCanvas.Retry != null,
                "总部失败不能只写日志");
            setter.Fail = false;
            setter._hqSelectionCanvas.ClickRetry();
            check("总部恢复：重试按钮重新打开实际总部选择",
                NetHeadquarters.Selecting, "必须重置耗尽次数并重新执行原生选择流程");
        }
        finally
        {
            NetHeadquarters.Reset();
            NetHeadquarters.GuestMode = guest; NetHeadquarters.MySeat = seat;
            NetBases.Import(savedBases);
            DecisionPanel.Reset();
            foreach (KeyValuePair<string, object> entry in saved)
                Field(typeof(DecisionPanel), entry.Key).SetValue(null, entry.Value);
        }
    }
    private static void GuestDecisionDriver(Popup popup, Action<string, bool, string> check)
    {
        var sessionField = Field(typeof(NetPatches), "_session");
        var hostingField = Field(typeof(NetPatches), "_hosting");
        var appliedField = Field(typeof(NetPatches), "_applied");
        var trackedField = Field(typeof(NetPatches), "_coopSaveSessionTracked");
        object oldSession = sessionField.GetValue(null), oldHosting = hostingField.GetValue(null);
        object oldApplied = appliedField.GetValue(null), oldTracked = trackedField.GetValue(null);
        bool oldStarted = ZenjectExtensions.Installers.GameInitializer.IsGameStarted;
        var session = new NetSession(NetRole.Client, ModPackInfo.Version);
        try
        {
            typeof(NetSession).GetField("_phase", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(session, NetPhase.Active);
            sessionField.SetValue(null, session); hostingField.SetValue(null, false);
            appliedField.SetValue(null, false); trackedField.SetValue(null, false);
            ZenjectExtensions.Installers.GameInitializer.IsGameStarted = true;
            DecisionPanel.Reset();
            DecisionPanel.Push(new Decision { Id = "update_ready_guest", Title = "Guest update",
                Options = new List<DecisionOption> { new DecisionOption { Label = "OK" } } });
            typeof(ModPackRunner).GetMethod("Update", BindingFlags.NonPublic | BindingFlags.Instance)
                .Invoke(new ModPackRunner(), null);
            check("原生决定：客机也能显示本机通知队列",
                DecisionPanel.Current != null && popup.Open && popup.Title == "你的决定"
                    && popup.Body.Contains("Guest update"),
                "本机界面驱动不能被房主世界权威开关一起停掉");
        }
        finally
        {
            DecisionPanel.Reset(); session.Dispose();
            sessionField.SetValue(null, oldSession); hostingField.SetValue(null, oldHosting);
            appliedField.SetValue(null, oldApplied); trackedField.SetValue(null, oldTracked);
            ZenjectExtensions.Installers.GameInitializer.IsGameStarted = oldStarted;
        }
    }
    private static FieldInfo Field(Type owner, string name) { return owner.GetField(name, Hidden); }
    internal static void Bind(Popup popup)
    {
        Field(typeof(DecisionPanel), "_popup").SetValue(null, popup);
        Field(typeof(DecisionPanel), "_settingsType").SetValue(null, typeof(Button));
        Field(typeof(DecisionPanel), "_popupShow").SetValue(null, typeof(Popup).GetMethod("Show"));
        Field(typeof(DecisionPanel), "_settingsText").SetValue(null, typeof(Button).GetMethod("SetText"));
        Field(typeof(DecisionPanel), "_settingsAction").SetValue(null, typeof(Button).GetMethod("SetAction"));
        Field(typeof(DecisionPanel), "_bindFailures").SetValue(null, 0);
    }
    private static Action FindAction(string label)
    {
        foreach (KeyValuePair<string, Action> item in ModPackHud.AvailableActions())
            if (item.Key == label) return item.Value;
        return null;
    }
}
