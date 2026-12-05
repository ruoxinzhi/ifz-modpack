using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using IFZ.ModPack;
using Gameplay.GameResources;
using Gameplay.Units;

internal static class DecoyActionAuthorityRegressionTests
{
    private const BindingFlags Hidden = BindingFlags.Static | BindingFlags.NonPublic;

    public static void Run(Action<string, bool, string> check)
    {
        FieldInfo sessionField = Field(typeof(NetPatches), "_session");
        FieldInfo hostingField = Field(typeof(NetPatches), "_hosting");
        FieldInfo stockroomsField = Field(typeof(GameBridge), "_stockrooms");
        FieldInfo containerField = Field(typeof(GameBridge), "_pContainer");
        object oldSession = sessionField.GetValue(null), oldHosting = hostingField.GetValue(null);
        object oldStockrooms = stockroomsField.GetValue(null), oldContainer = containerField.GetValue(null);
        var uiState = new Dictionary<FieldInfo, object>();
        var uiLists = new Dictionary<IList, object[]>();
        foreach (Type type in new[] { typeof(DecisionPanel), typeof(ModPackHud) })
            foreach (FieldInfo field in type.GetFields(Hidden | BindingFlags.Public))
                if (!field.IsLiteral && !field.IsInitOnly) uiState[field] = field.GetValue(null);
                else if (field.IsInitOnly && field.GetValue(null) is IList list)
                { var copy = new object[list.Count]; list.CopyTo(copy, 0); uiLists[list] = copy; }
        foreach (string field in new[] { "_notice", "_noticeUntil" })
        { FieldInfo item = Field(typeof(NetPatches), field); uiState[item] = item.GetValue(null); }
        foreach (string field in new[] { "_noticeLabel", "_roomFeedback", "_roomFeedbackUntil", "_feedbackRevision" })
        { FieldInfo item = Field(typeof(NetMenus), field); uiState[item] = item.GetValue(null); }
        IDictionary resolved = (IDictionary)Field(typeof(GameBridge), "Resolved").GetValue(null);
        IDictionary resolvedAt = (IDictionary)Field(typeof(GameBridge), "ResolvedAt").GetValue(null);
        Type squadsType = typeof(SquadsController);
        bool hadController = resolved.Contains(squadsType), hadTime = resolvedAt.Contains(squadsType);
        object oldController = resolved[squadsType], oldTime = resolvedAt[squadsType];
        var client = new NetSession(NetRole.Client, ModPackInfo.Version);
        try
        {
            foreach (IList list in uiLists.Keys) list.Clear();
            Field(typeof(DecisionPanel), "_view").SetValue(null, null);
            Field(typeof(DecisionPanel), "_recoveryCanvas").SetValue(null, null);
            Field(typeof(NetMenus), "_noticeLabel").SetValue(null, null);
            DecisionPanel.Reset();
            var popup = new NativeDialogOverhaulRegressionTests.Popup();
            Type button = typeof(NativeDialogOverhaulRegressionTests.Button);
            Field(typeof(DecisionPanel), "_popup").SetValue(null, popup);
            Field(typeof(DecisionPanel), "_popupShow").SetValue(null, popup.GetType().GetMethod("Show"));
            Field(typeof(DecisionPanel), "_settingsType").SetValue(null, button);
            Field(typeof(DecisionPanel), "_settingsText").SetValue(null, button.GetMethod("SetText"));
            Field(typeof(DecisionPanel), "_settingsAction").SetValue(null, button.GetMethod("SetAction"));
            sessionField.SetValue(null, null); hostingField.SetValue(null, false);
            var rooms = new Controllers.StockroomsController();
            GameBridge.CaptureStockrooms(rooms);
            containerField.SetValue(null, null);
            var squads = new SquadsController();
            squads.StubSelected.Add(new Group());
            resolved[squadsType] = squads; resolvedAt[squadsType] = UnityEngine.Time.unscaledTime;
            var section = new DecoySection { AmmoPerHour = 8f };
            var config = new ModPackConfig { Enabled = true, Decoy = section };

            Action normal = Present(config, rooms);
            if (normal != null) normal();
            check("诱饵入口：当前单机操作正常扣首小时弹药并启动",
                normal != null && DecoyControl.Active && Ammo(rooms) == 92f,
                "ammo=" + Ammo(rooms) + " active=" + DecoyControl.Active);
            check("诱饵反馈：成功启用显示中文结果",
                ModPackHud.Text.Contains("诱饵已启用") && !ModPackHud.Text.Contains("decoy:")
                    && popup.Open && popup.Body.Contains("诱饵已启用"),
                "操作结果进入玩家状态而非只写日志");
            popup.Press("知道了");
            DecoyInput.Poll(section);
            Action stop = ModPackHud.AvailableActions().Find(action => action.Key == "撤销诱饵").Value;
            if (stop != null) stop();
            check("诱饵反馈：手动撤销显示中文结果且不再扣弹药",
                stop != null && !DecoyControl.Active && Ammo(rooms) == 92f && ModPackHud.Text.Contains("诱饵已撤销"),
                "撤销不能表现成没有响应");
            popup.Press("知道了");
            DecoyInput.Poll(section); ModPackHud.SetStatus("");
            Action cooling = FindStart();
            if (cooling != null) cooling();
            check("诱饵反馈：冷却中明确说明拒绝原因",
                cooling != null && !DecoyControl.Active && Ammo(rooms) == 92f && ModPackHud.Text.Contains("冷却中"),
                "实际菜单回调保留失败原因");
            popup.Press("知道了");

            Action poor = Present(config, rooms);
            rooms.Container.Resources[ResourceID.res_ammo] = 0f; ModPackHud.SetStatus("");
            if (poor != null) poor();
            check("诱饵反馈：弹药不足可见且不会启动",
                poor != null && !DecoyControl.Active && Ammo(rooms) == 0f && ModPackHud.Text.Contains("弹药不足")
                    && popup.Open && popup.Body.Contains("弹药不足"),
                "失败时不能只有日志");
            Action lostSelection = Present(config, rooms);
            squads.StubSelected.Clear(); ModPackHud.SetStatus("");
            if (lostSelection != null) lostSelection();
            check("诱饵反馈：打开操作菜单后失去小队选择仍能看见原因",
                lostSelection != null && !DecoyControl.Active && Ammo(rooms) == 100f && ModPackHud.Text.Contains("选择小队"),
                "选择变化不应变成无响应按钮");
            squads.StubSelected.Add(new Group());

            Action guestStale = Present(config, rooms);
            typeof(NetSession).GetField("_phase", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(client, NetPhase.Active);
            sessionField.SetValue(null, client);
            if (guestStale != null) guestStale();
            check("诱饵入口：成为客机后旧菜单不能本地扣弹药或启动",
                guestStale != null && !DecoyControl.Active && Ammo(rooms) == 100f,
                "ammo=" + Ammo(rooms) + " active=" + DecoyControl.Active);
            sessionField.SetValue(null, null);

            Action disabledStale = Present(config, rooms);
            DecoyPatches.RemoveAll();
            if (disabledStale != null) disabledStale();
            check("诱饵入口：停用模块后旧菜单不能继续扣弹药",
                disabledStale != null && !DecoyControl.Active && Ammo(rooms) == 100f,
                "ammo=" + Ammo(rooms) + " active=" + DecoyControl.Active);

            Action previousWorld = Present(config, rooms);
            DecoyPatches.ResetSession();
            DecoyInput.Poll(section);
            Action currentWorld = FindStart();
            if (previousWorld != null) previousWorld();
            bool oldIgnored = !DecoyControl.Active && Ammo(rooms) == 100f;
            if (currentWorld != null) currentWorld();
            check("诱饵入口：换局后旧回调失效而新菜单仍可正常操作",
                previousWorld != null && currentWorld != null && oldIgnored
                && DecoyControl.Active && Ammo(rooms) == 92f,
                "oldIgnored=" + oldIgnored + " ammo=" + Ammo(rooms));

            Present(config, rooms);
            var replacement = new DecoySection { AmmoPerHour = 20f };
            DecoyPatches.Apply(new ModPackConfig { Enabled = true, Decoy = replacement });
            DecoyInput.ToggleNow(section);
            check("诱饵入口：重新配置后拒绝旧配置启动",
                !DecoyControl.Active && Ammo(rooms) == 100f,
                "ammo=" + Ammo(rooms) + " active=" + DecoyControl.Active);
        }
        finally
        {
            DecisionPanel.Reset();
            DecoyPatches.RemoveAll(); ModPackHud.HideAction(); client.Dispose();
            sessionField.SetValue(null, oldSession); hostingField.SetValue(null, oldHosting);
            stockroomsField.SetValue(null, oldStockrooms); containerField.SetValue(null, oldContainer);
            foreach (var field in uiState) field.Key.SetValue(null, field.Value);
            foreach (var entry in uiLists)
            { entry.Key.Clear(); foreach (object value in entry.Value) entry.Key.Add(value); }
            if (hadController) resolved[squadsType] = oldController; else resolved.Remove(squadsType);
            if (hadTime) resolvedAt[squadsType] = oldTime; else resolvedAt.Remove(squadsType);
        }
    }

    private static Action Present(ModPackConfig config, Controllers.StockroomsController rooms)
    {
        DecisionPanel.Reset();
        DecoyPatches.Apply(config);
        rooms.Container.Resources[ResourceID.res_ammo] = 100f;
        DecoyInput.Poll(config.Decoy);
        return FindStart();
    }

    private static Action FindStart()
    {
        foreach (var action in ModPackHud.AvailableActions())
            if (action.Key == "布诱饵") return action.Value;
        return null;
    }

    private static float Ammo(Controllers.StockroomsController rooms)
    { return rooms.Container.GetResourceQuantity(ResourceID.res_ammo); }
    private static FieldInfo Field(Type owner, string name) { return owner.GetField(name, Hidden); }
}
