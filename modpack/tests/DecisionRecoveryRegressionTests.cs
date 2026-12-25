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
            Action retry = FindAction("decision-retry");
            Action close = FindAction("decision-close");
            check("决策恢复：失败后的重试与关闭是可执行操作",
                retry != null && close != null, "两项恢复操作均已注册为待办");
            popup.Fail = false;
            if (retry != null) retry();
            popup.Click(0);
            check("决策恢复：原生窗口恢复后只结算一次",
                resolved == 1 && expired == 0 && DecisionPanel.Pending == 0,
                "重试不能提前结算或重复执行");
            NightEventClickLifecycle(popup, check);
            DefaultDuringSave(popup, check);

            popup.Fail = true;
            DecisionPanel.Push(new Decision { Id = "recovery-close", Title = "Close",
                OnExpire = delegate { expired++; }, Options = new List<DecisionOption>
                { new DecisionOption { Label = "Choose", Resolve = delegate { resolved++; } } } });
            DecisionPanel.Push(new Decision { Id = "recovery-next", Title = "Next",
                Options = new List<DecisionOption> { new DecisionOption { Label = "Next" } } });
            DecisionPanel.Tick();
            close = FindAction("decision-close");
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
            close = FindAction("decision-close");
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
            DecisionPanel.Push(new Decision { Id = "guest_local_notice", Title = "Guest notice",
                Options = new List<DecisionOption> { new DecisionOption { Label = "OK" } } });
            typeof(ModPackRunner).GetMethod("Update", BindingFlags.NonPublic | BindingFlags.Instance)
                .Invoke(new ModPackRunner(), null);
            check("原生决定：客机也能显示本机通知队列",
                DecisionPanel.Current != null && popup.Open && popup.Title == "你的决定"
                    && popup.Body.Contains("Guest notice"),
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
    private static void DefaultDuringSave(Popup popup, Action<string, bool, string> check)
    {
        DecisionPanel.Reset();
        int defaults = 0;
        DecisionPanel.Push(new Decision { Id = "save-default", Title = "保存期间",
            Options = new List<DecisionOption> { new DecisionOption { Label = "选择" } },
            OnExpire = delegate { defaults++; } });
        DecisionPanel.Tick();
        object saves = Field(typeof(GameplayPersistence), "InFlightSaves").GetValue(null);
        object pending = Activator.CreateInstance(saves.GetType().GetGenericArguments()[0], true);
        var args = new[] { pending };
        saves.GetType().GetMethod("Add").Invoke(saves, args);
        try { popup.Click(1); }
        finally { saves.GetType().GetMethod("Remove").Invoke(saves, args); }
        DecisionPanel.Tick();
        bool reopened = defaults == 0 && popup.Open && DecisionPanel.Pending == 1;
        if (reopened) popup.Click(1);
        check("Decisions: a default click during a save restores the original prompt without settling it",
            reopened && defaults == 1 && DecisionPanel.Pending == 0, "reopened=" + reopened + " defaults=" + defaults);
        DecisionPanel.Reset();
        popup.ResetPopup();
    }

    private static void NightEventClickLifecycle(Popup popup, Action<string, bool, string> check)
    {
        bool wasArmed = DisturbanceDeck.Armed;
        DisturbanceSection oldSettings = DisturbanceDeck.Settings;
        Action<NightEffectKind, float> oldSink = DisturbancePatches.EffectSink;
        FieldInfo stockroomsField = Field(typeof(GameBridge), "_stockrooms");
        object oldStockrooms = stockroomsField.GetValue(null);
        object oldHudDisplay = Field(typeof(ModPackHud), "_display").GetValue(null);
        object oldHudLine = Field(typeof(ModPackHud), "_line2").GetValue(null);
        object oldHudHold = Field(typeof(ModPackHud), "_holdUntil").GetValue(null);
        int effects = 0;
        try
        {
            ModPackHud.Apply(new HudSection());
            DisturbanceDeck.Arm(new DisturbanceSection
            { SlowWorkPenalty = 0.1f, ExtraFoodBurn = 0.12f, BiggerHordeBonus = 0.15f, EffectHours = 12f }, 0);
            DisturbancePatches.EffectSink = delegate { effects++; };
            DecisionPanel.Reset();
            DecisionPanel.Push(DisturbanceDeck.AsDecision(DisturbanceDeck.Spec(NightCard.Static), 1));
            DecisionPanel.Tick();
            bool shown = popup.Open && !string.IsNullOrWhiteSpace(popup.Body)
                && popup.Buttons != null && popup.Buttons.Length > 0;
            popup.Click(0);
            bool confirmation = popup.Open && popup.Title == "夜间事件已结算"
                && popup.Body.Contains("工作效率降低 10%") && popup.Body.Contains("12 小时");
            if (confirmation) popup.Click(0);
            check("夜间事件：点击原生选项只结算一次、关闭原事件并反馈实际影响",
                shown && confirmation && !popup.Open && DecisionPanel.Current == null && DecisionPanel.Pending == 0
                    && effects == 1 && ModPackHud.Text.Contains("工作效率降低 10%")
                    && ModPackHud.Text.Contains("12 小时"),
                "shown=" + shown + " confirmation=" + confirmation + " popupOpen=" + popup.Open + " pending=" + DecisionPanel.Pending
                    + " effects=" + effects + " status=" + ModPackHud.Text);

            var noWood = new Controllers.StockroomsController();
            noWood.Container.Resources[Gameplay.GameResources.ResourceID.res_wood] = 0f;
            GameBridge.CaptureStockrooms(noWood);
            DecisionPanel.Reset();
            DecisionPanel.Push(DisturbanceDeck.AsDecision(DisturbanceDeck.Spec(NightCard.Leak), 2));
            DecisionPanel.Tick();
            popup.Click(0);
            DecisionPanel.Tick();
            string decisionText = Field(typeof(DecisionPanel), "_text").GetValue(null) as string;
            check("夜间事件：资源不足时保留选择并解释失败，不伪装成已完成",
                DecisionPanel.Current != null && DecisionPanel.Current.Id.Contains("_" + (int)NightCard.Leak)
                    && popup.Open && decisionText != null && decisionText.Contains("资源不足")
                    && noWood.Container.GetResourceQuantity(Gameplay.GameResources.ResourceID.res_wood) == 0f,
                "current=" + (DecisionPanel.Current == null ? "none" : DecisionPanel.Current.Id)
                    + " popupOpen=" + popup.Open + " text=" + decisionText);
            check("Night events: a shortage names the required wood without attempting a native removal",
                popup.Open && popup.Body.Contains("资源不足") && popup.Body.Contains("需要 6")
                    && popup.Body.Contains("木材") && noWood.Container.RemoveAttempts == 0,
                "attempts=" + noWood.Container.RemoveAttempts + " body=" + popup.Body);
            DecisionPanel.Reset();
            const Gameplay.GameResources.ResourceID food = Gameplay.GameResources.ResourceID.res_food_rations;
            const Gameplay.GameResources.ResourceID ammo = Gameplay.GameResources.ResourceID.res_ammo;
            noWood.Container.Resources[food] = 2f;
            foreach (NightCard kind in new[] { NightCard.Rats, NightCard.Trader })
            {
                DecisionPanel.Reset();
                int before = effects;
                DecisionPanel.Push(DisturbanceDeck.AsDecision(DisturbanceDeck.Spec(kind), 3));
                DecisionPanel.Push(new Decision { Id = "after-shortage", Title = "下一件事",
                    Options = new List<DecisionOption> { new DecisionOption { Label = "确认" } } });
                DecisionPanel.Tick();
                popup.Click(0);
                DecisionPanel.Tick();
                bool retry = popup.Open && DecisionPanel.Pending == 2 && popup.Body.Contains("资源不足");
                if (retry) popup.Click(2);
                DecisionPanel.Tick();
                check("Night events: an unaffordable default releases the queue without charging " + kind,
                    retry && DecisionPanel.Current != null && DecisionPanel.Current.Id == "after-shortage"
                        && popup.Open && popup.Body.Contains("下一件事") && effects == before
                        && noWood.Container.GetResourceQuantity(food) == 2f && ModPackHud.Text.Contains("未结算"),
                    "retry=" + retry + " pending=" + DecisionPanel.Pending + " body=" + popup.Body);
            }
            DecisionPanel.Reset();
            DecisionPanel.Push(DisturbanceDeck.AsDecision(DisturbanceDeck.Spec(NightCard.Trader), 3));
            DecisionPanel.Tick();
            bool expired = DecisionPanel.Expire(10);
            check("Night events: an unpaid expiry retires once without leaving a permanent modal",
                expired && DecisionPanel.Pending == 0 && !DecisionPanel.Expire(11)
                    && noWood.Container.GetResourceQuantity(food) == 2f && ModPackHud.Text.Contains("未结算"),
                "expired=" + expired + " pending=" + DecisionPanel.Pending);
            DecisionPanel.Reset();
            noWood.Container.Resources[food] = 20f;
            noWood.Container.FailNextAdd = ammo;
            DecisionPanel.Push(DisturbanceDeck.AsDecision(DisturbanceDeck.Spec(NightCard.Trader), 4));
            DecisionPanel.Tick();
            popup.Click(0);
            DecisionPanel.Tick();
            bool refunded = popup.Open && popup.Body.Contains("已退回") && popup.Body.Contains("弹药")
                && noWood.Container.GetResourceQuantity(food) == 20f && noWood.Container.GetResourceQuantity(ammo) == 0f;
            if (popup.Open) popup.Click(0);
            check("Night events: a failed delivery explains the refund on screen and permits one retry",
                refunded && DecisionPanel.Pending == 0 && noWood.Container.GetResourceQuantity(food) == 0f
                    && noWood.Container.GetResourceQuantity(ammo) == 25f, "refunded=" + refunded + " body=" + popup.Body);
        }
        finally
        {
            DecisionPanel.Reset();
            popup.ResetPopup();
            DisturbancePatches.EffectSink = oldSink;
            stockroomsField.SetValue(null, oldStockrooms);
            ModPackHud.Apply(oldHudDisplay as HudSection);
            Field(typeof(ModPackHud), "_line2").SetValue(null, oldHudLine);
            Field(typeof(ModPackHud), "_holdUntil").SetValue(null, oldHudHold);
            if (wasArmed && oldSettings != null) DisturbanceDeck.Arm(oldSettings, GameBridge.Day);
            else DisturbanceDeck.Disarm();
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
    private static Action FindAction(string key)
    {
        foreach (RecoveryTaskRegistry.Entry item in RecoveryTaskRegistry.Snapshot())
            if (item.Key == key) return item.Handler;
        return null;
    }
}
