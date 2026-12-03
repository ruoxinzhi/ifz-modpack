using System;
using System.Collections.Generic;
using System.Reflection;
using IFZ.ModPack;
using UnityEngine;

internal static class DefenceActionRegressionTests
{
    private const BindingFlags Hidden = BindingFlags.Static | BindingFlags.NonPublic;

    private sealed class Button
    {
        public string Text;
        public Action Click;
        public void SetText(string value) { Text = value; }
        public void SetAction(Action value) { Click = value; }
    }

    private sealed class Popup
    {
        public Button[] Buttons;
        public void Show(string text, Button[] buttons, string title) { Buttons = buttons; }
    }

    private sealed class RepairTarget
    {
        public bool IsClaimedByPlayer { get; set; } = true;
        public bool IsDone { get; set; } = true;
        public bool IsRuined { get; set; }
        public float Ratio = 0.5f;
        public int Repairs;
        public string GetId() { return "defence-action-building"; }
    }

    public static void Run(Action<string, bool, string> check)
    {
        var popupFields = new Dictionary<string, object>();
        foreach (string name in new[] { "_popup", "_settingsType", "_popupShow", "_settingsText", "_settingsAction" })
            popupFields[name] = Field(typeof(DecisionPanel), name).GetValue(null);
        FieldInfo hosting = Field(typeof(NetPatches), "_hosting");
        FieldInfo session = Field(typeof(NetPatches), "_session");
        FieldInfo mySeat = Field(typeof(NetPatches), "_mySeat");
        object oldHosting = hosting.GetValue(null), oldSession = session.GetValue(null), oldSeat = mySeat.GetValue(null);
        float oldClock = Controllers.Time.TimeController.GameplayTime, oldTime = Time.unscaledTime;
        bool oldPaused = Controllers.Time.TimeController.IsPaused;
        var owners = NetCoop.ExportStructureOwners();
        var resolved = (Dictionary<Type, object>)Field(typeof(GameBridge), "Resolved").GetValue(null);
        var resolvedAt = (Dictionary<Type, float>)Field(typeof(GameBridge), "ResolvedAt").GetValue(null);
        Type squadsType = typeof(Gameplay.Units.SquadsController);
        object oldSquads; float oldSquadsAt;
        bool hadSquads = resolved.TryGetValue(squadsType, out oldSquads);
        bool hadSquadsAt = resolvedAt.TryGetValue(squadsType, out oldSquadsAt);
        NetSession guest = null;
        try
        {
            var popup = new Popup();
            Field(typeof(DecisionPanel), "_popup").SetValue(null, popup);
            Field(typeof(DecisionPanel), "_settingsType").SetValue(null, typeof(Button));
            Field(typeof(DecisionPanel), "_popupShow").SetValue(null, typeof(Popup).GetMethod("Show"));
            Field(typeof(DecisionPanel), "_settingsText").SetValue(null, typeof(Button).GetMethod("SetText"));
            Field(typeof(DecisionPanel), "_settingsAction").SetValue(null, typeof(Button).GetMethod("SetAction"));
            hosting.SetValue(null, false); session.SetValue(null, null); mySeat.SetValue(null, "p0");
            Time.unscaledTime = 10f; Controllers.Time.TimeController.GameplayTime = 100f;
            Controllers.Time.TimeController.IsPaused = false;
            var squads = new Gameplay.Units.SquadsController();
            var squad = new Gameplay.Units.Group { StubPos = new Vector3(12f, 0f, 24f) };
            squads.StubSelected.Add(squad);
            resolved[squadsType] = squads; resolvedAt[squadsType] = Time.unscaledTime;

            BaseDamagePatches.Apply(new ModPackConfig { Enabled = true, BaseDamage = new BaseDamageSection { Enabled = false } });
            MinefieldPatches.RemoveAll(); ModPackHud.RemoveAll();
            SetApplied(typeof(MinefieldPatches), true);
            MinefieldPatches.Tick();
            check("地雷入口：维修层关闭时选中原生小队仍可布雷",
                !BaseDamagePatches.Applied && FindAction("布地雷") != null,
                "Minefield.Tick must own its action registration independently of the repair layer");

            ModPackHud.RemoveAll(); Controllers.Time.TimeController.IsPaused = true;
            MinefieldPatches.Tick();
            check("地雷入口：暂停期间仍刷新选中小队的布雷入口",
                FindAction("布地雷") != null, "pausing simulation cannot suppress menu updates");
            MinefieldPatches.PresentPlacement(); squads.StubSelected.Clear();
            MinefieldPatches.Tick();
            check("地雷入口：暂停中取消选择立即移除布雷入口",
                FindAction("布地雷") == null, "the old selection must not leave a stale action registered");

            squads.StubSelected.Add(squad); MinefieldPatches.PresentPlacement();
            float paid = 0f;
            MinefieldControl.Consume = delegate(float amount) { paid += amount; return true; };
            Action mineClick = OpenAction(popup, "布地雷");
            MinefieldPatches.RemoveAll();
            if (mineClick != null) mineClick();
            check("地雷操作：停用后旧原生弹窗按钮不能布雷或扣弹药",
                mineClick != null && MinefieldControl.Mines.Count == 0 && paid == 0f,
                "a popup keeps its callback after the module unregisters its menu entry");

            MinefieldControl.Reset(); SetApplied(typeof(MinefieldPatches), true);
            MinefieldPatches.PresentPlacement(); mineClick = OpenAction(popup, "布地雷");
            guest = new NetSession(NetRole.Client, ModPackInfo.Version);
            typeof(NetSession).GetField("_phase", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(guest, NetPhase.Active);
            session.SetValue(null, guest);
            if (mineClick != null) mineClick();
            check("地雷操作：切为客机后旧原生弹窗按钮不能修改影子世界",
                mineClick != null && MinefieldControl.Mines.Count == 0, "the click must recheck world authority");
            session.SetValue(null, null);
            MinefieldPatches.RemoveAll();

            var target = new RepairTarget();
            Action repairClick = PrepareRepair(popup, target);
            BaseDamagePatches.RemoveAll();
            if (repairClick != null) repairClick();
            check("维修操作：停用后旧原生弹窗按钮不能发起维修",
                repairClick != null && target.Repairs == 0 && BaseDamagePatches.LastRepairBatch == 0,
                "callback=" + (repairClick != null) + " repairs=" + target.Repairs
                    + " batch=" + BaseDamagePatches.LastRepairBatch + " enabled=" + BaseDamagePatches.Applied);

            repairClick = PrepareRepair(popup, target); target.IsClaimedByPlayer = false;
            if (repairClick != null) repairClick();
            check("维修操作：打开菜单后失去认领的建筑不能被旧按钮维修",
                repairClick != null && target.Repairs == 0 && BaseDamagePatches.LastRepairBatch == 0,
                "repair eligibility must be checked when the action executes");

            target.IsClaimedByPlayer = true; target.IsDone = true;
            repairClick = PrepareRepair(popup, target); target.IsDone = false;
            if (repairClick != null) repairClick();
            check("维修操作：打开菜单后变为未完成工地不能被旧按钮维修",
                repairClick != null && target.Repairs == 0 && BaseDamagePatches.LastRepairBatch == 0,
                "the latest native completion state controls eligibility");

            target.IsDone = true; hosting.SetValue(null, true);
            NetCoop.ImportStructureOwners(new Dictionary<string, string> { { target.GetId(), "p0" } });
            repairClick = PrepareRepair(popup, target);
            NetCoop.ImportStructureOwners(new Dictionary<string, string> { { target.GetId(), "p2" } });
            if (repairClick != null) repairClick();
            check("维修操作：打开菜单后被其他玩家夺走的建筑不能再维修",
                repairClick != null && target.Repairs == 0 && BaseDamagePatches.LastRepairBatch == 0,
                "the repair batch cannot spend work on a previous owner's target");

            hosting.SetValue(null, false); session.SetValue(null, null);
            repairClick = PrepareRepair(popup, target); session.SetValue(null, guest);
            if (repairClick != null) repairClick();
            check("维修操作：切为客机后旧原生弹窗按钮不能本地发起维修",
                repairClick != null && target.Repairs == 0 && BaseDamagePatches.LastRepairBatch == 0,
                "guest callbacks must not mutate the locally mirrored native structure");

            session.SetValue(null, null); target.Ratio = 0.5f;
            repairClick = PrepareRepair(popup, target);
            if (repairClick != null) repairClick();
            check("维修操作：仍属玩家且仍受损的建筑正常发起一次维修",
                repairClick != null && target.Repairs == 1 && BaseDamagePatches.LastRepairBatch == 1,
                "execution-time checks must retain the normal repair workflow");
        }
        finally
        {
            BaseDamagePatches.RemoveAll(); MinefieldPatches.RemoveAll(); ModPackHud.RemoveAll();
            MinefieldControl.Reset(); NetCoop.ImportStructureOwners(owners);
            hosting.SetValue(null, oldHosting); session.SetValue(null, oldSession); mySeat.SetValue(null, oldSeat);
            if (guest != null) guest.Dispose();
            Time.unscaledTime = oldTime; Controllers.Time.TimeController.GameplayTime = oldClock;
            Controllers.Time.TimeController.IsPaused = oldPaused;
            if (hadSquads) resolved[squadsType] = oldSquads; else resolved.Remove(squadsType);
            if (hadSquadsAt) resolvedAt[squadsType] = oldSquadsAt; else resolvedAt.Remove(squadsType);
            foreach (KeyValuePair<string, object> saved in popupFields)
                Field(typeof(DecisionPanel), saved.Key).SetValue(null, saved.Value);
        }
    }

    private static Action PrepareRepair(Popup popup, RepairTarget target)
    {
        target.Repairs = 0;
        ModPackHud.RemoveAll(); BaseDamagePatches.ResetSession();
        SetApplied(typeof(BaseDamagePatches), true);
        BaseDamageControl.Structures = delegate { return new object[] { target }; };
        BaseDamageControl.IsRepairable = (Func<object, bool>)Delegate.CreateDelegate(typeof(Func<object, bool>),
            typeof(BaseDamagePatches).GetMethod("IsPlayerOwnedStructure", Hidden));
        BaseDamageControl.HealthRatio = delegate(object value) { return ((RepairTarget)value).Ratio; };
        BaseDamageControl.LabelOf = delegate { return "建筑"; };
        BaseDamageControl.Repair = delegate(object value) { ((RepairTarget)value).Repairs++; };
        BaseDamagePatches.Tick();
        return OpenAction(popup, "一键维修");
    }

    private static Action OpenAction(Popup popup, string prefix)
    {
        Action action = FindAction(prefix);
        if (action == null) return null;
        bool shown = DecisionPanel.ShowActions("选择操作", "Mod 操作",
            new List<KeyValuePair<string, Action>> { new KeyValuePair<string, Action>(prefix, action) }, null);
        return shown && popup.Buttons != null && popup.Buttons.Length > 0 ? popup.Buttons[0].Click : null;
    }

    private static Action FindAction(string prefix)
    {
        foreach (KeyValuePair<string, Action> action in ModPackHud.AvailableActions())
            if (action.Key.StartsWith(prefix, StringComparison.Ordinal)) return action.Value;
        return null;
    }

    private static void SetApplied(Type type, bool applied)
    {
        type.GetProperty("Applied").GetSetMethod(true).Invoke(null, new object[] { applied });
    }

    private static FieldInfo Field(Type type, string name) { return type.GetField(name, Hidden); }
}
