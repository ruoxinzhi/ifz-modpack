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
        var uiDictionaries = new Dictionary<IDictionary, Dictionary<object, object>>();
        foreach (Type type in new[] { typeof(DecisionPanel), typeof(ModPackHud), typeof(GameplayPresentation) })
            foreach (FieldInfo field in type.GetFields(Hidden | BindingFlags.Public))
                if (!field.IsLiteral && !field.IsInitOnly) uiState[field] = field.GetValue(null);
                else if (field.IsInitOnly && field.GetValue(null) is IList list)
                { var copy = new object[list.Count]; list.CopyTo(copy, 0); uiLists[list] = copy; }
                else if (field.IsInitOnly && field.GetValue(null) is IDictionary dictionary)
                {
                    var copy = new Dictionary<object, object>();
                    foreach (DictionaryEntry entry in dictionary)
                    {
                        copy[entry.Key] = entry.Value;
                        if (entry.Value is IList values)
                        { var items = new object[values.Count]; values.CopyTo(items, 0); uiLists[values] = items; }
                    }
                    uiDictionaries[dictionary] = copy;
                }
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
            foreach (IList list in uiLists.Keys) if (!list.IsFixedSize) list.Clear();
            GameplayPresentation.NotificationSink = (title, body) => { };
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
                ModPackHud.Text.Contains("诱饵") && ModPackHud.Text.Contains("启用") && !ModPackHud.Text.Contains("decoy:"),
                "操作结果进入玩家状态而非只写日志");
            popup.Press("知道了");
            DecoyInput.Poll(section);
            Action stop = ModPackHud.AvailableActions().Find(action => action.Key == "撤销诱饵").Value;
            if (stop != null) stop();
            check("诱饵反馈：手动撤销显示中文结果且不再扣弹药",
                stop != null && !DecoyControl.Active && Ammo(rooms) == 92f && ModPackHud.Text.Contains("诱饵") && ModPackHud.Text.Contains("撤销"),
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
                poor != null && !DecoyControl.Active && Ammo(rooms) == 0f && ModPackHud.Text.Contains("弹药不足"),
                "失败时不能只有日志");
            Action lostSelection = Present(config, rooms);
            squads.StubSelected.Clear(); ModPackHud.SetStatus("");
            if (lostSelection != null) lostSelection();
            check("诱饵反馈：打开操作菜单后失去小队选择仍能看见原因",
                lostSelection != null && !DecoyControl.Active && Ammo(rooms) == 100f && ModPackHud.Text.Contains("小队"),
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

            LegacyOwnershipAndHistory(check, config, rooms, squads, hostingField);
        }
        finally
        {
            DecisionPanel.Reset();
            DecoyPatches.RemoveAll(); ModPackHud.HideAction(); client.Dispose();
            sessionField.SetValue(null, oldSession); hostingField.SetValue(null, oldHosting);
            stockroomsField.SetValue(null, oldStockrooms); containerField.SetValue(null, oldContainer);
            foreach (var field in uiState) field.Key.SetValue(null, field.Value);
            foreach (var entry in uiLists)
            {
                if (entry.Key.IsFixedSize)
                    for (int i = 0; i < entry.Value.Length; i++) entry.Key[i] = entry.Value[i];
                else
                { entry.Key.Clear(); foreach (object value in entry.Value) entry.Key.Add(value); }
            }
            foreach (var entry in uiDictionaries)
            { entry.Key.Clear(); foreach (var value in entry.Value) entry.Key[value.Key] = value.Value; }
            if (hadController) resolved[squadsType] = oldController; else resolved.Remove(squadsType);
            if (hadTime) resolvedAt[squadsType] = oldTime; else resolvedAt.Remove(squadsType);
        }
    }

    private static Action Present(ModPackConfig config, Controllers.StockroomsController rooms)
    {
        DecisionPanel.Reset();
        DecoyPatches.Apply(config);
        GameplayPresentation.Apply(config);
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

    private static void LegacyOwnershipAndHistory(Action<string, bool, string> check, ModPackConfig config,
        Controllers.StockroomsController rooms, SquadsController squads, FieldInfo hostingField)
    {
        var own = new Group { Id = "legacy-decoy-own" };
        var other = new Group { Id = "legacy-decoy-other-own" };
        var foreign = new Group { Id = "legacy-decoy-foreign" };
        IDictionary handles = (IDictionary)Field(typeof(NetHost), "Handles").GetValue(null);
        IDictionary groups = (IDictionary)Field(typeof(NetHost), "ByHandle").GetValue(null);
        IDictionary owners = (IDictionary)Field(typeof(NetCoop), "SquadOwner").GetValue(null);
        IDictionary purses = (IDictionary)Field(typeof(NetTreasury), "Purses").GetValue(null);
        IDictionary history = (IDictionary)Field(typeof(GameplayPresentation), "History").GetValue(null);
        int nextHandle = (int)Field(typeof(NetHost), "_nextHandle").GetValue(null);
        int revision = (int)Field(typeof(NetCoop), "<SquadOwnershipRevision>k__BackingField").GetValue(null);
        string seat = NetPatches.CurrentSeat, ownerContext = NetCoop.CurrentOwner, purseContext = NetTreasury.CurrentOwner;
        bool hadPurse = purses.Contains("p1");
        NetTreasury.Enter("p1"); float guestStock = NetTreasury.Get("res_ammo"); NetTreasury.Set("res_ammo", 100f);
        int ownHandle = NetHost.HandleOf(own), otherHandle = NetHost.HandleOf(other), foreignHandle = NetHost.HandleOf(foreign);
        NetCoop.NoteSquadOwner(ownHandle, "p0"); NetCoop.NoteSquadOwner(otherHandle, "p0"); NetCoop.NoteSquadOwner(foreignHandle, "p1");
        try
        {
            hostingField.SetValue(null, true); Field(typeof(NetPatches), "_mySeat").SetValue(null, "p0");
            squads.StubSelected.Clear(); squads.StubSelected.Add(own);
            Action start = Present(config, rooms); history.Clear();
            int notifications = 0; GameplayPresentation.NotificationSink = (title, body) => notifications++;
            start?.Invoke();
            check("诱饵旧入口：房主启动只扣一次弹药且产生一条统一历史和通知",
                start != null && ReferenceEquals(DecoyControl.Squad, own) && Ammo(rooms) == 92f
                    && OutcomeCount("p0") == 1 && notifications == 1,
                "ammo=" + Ammo(rooms) + " history=" + OutcomeCount("p0") + " notices=" + notifications);
            DecoyInput.Poll(config.Decoy);
            Action stop = FindStop(); squads.StubSelected.Clear(); stop?.Invoke();
            check("诱饵旧入口：取消自己的诱饵不依赖当前选择且统一记录一次结果",
                stop != null && !DecoyControl.Active && Ammo(rooms) == 92f && OutcomeCount("p0") == 2 && notifications == 2,
                "ammo=" + Ammo(rooms) + " history=" + OutcomeCount("p0") + " notices=" + notifications);

            squads.StubSelected.Add(own); Action staleStart = Present(config, rooms); history.Clear(); notifications = 0;
            squads.StubSelected.Clear(); squads.StubSelected.Add(other); DecoyInput.Poll(config.Decoy);
            Action currentStart = FindStart(); staleStart?.Invoke();
            check("诱饵旧入口：目标切换后旧启动按钮不能操作新目标或扣费",
                staleStart != null && !DecoyControl.Active && Ammo(rooms) == 100f && OutcomeCount("p0") == 0,
                "ammo=" + Ammo(rooms) + " active=" + DecoyControl.Active);
            currentStart?.Invoke();
            check("诱饵旧入口：目标切换后的新按钮仍能执行一次对应小队",
                currentStart != null && ReferenceEquals(DecoyControl.Squad, other) && Ammo(rooms) == 92f && OutcomeCount("p0") == 1,
                "ammo=" + Ammo(rooms) + " history=" + OutcomeCount("p0"));
            currentStart?.Invoke();
            check("诱饵旧入口：已执行的启动按钮不能变成撤销按钮",
                ReferenceEquals(DecoyControl.Squad, other) && Ammo(rooms) == 92f && OutcomeCount("p0") == 1,
                "the retained start callback must not toggle the active operation");

            DecoyInput.Poll(config.Decoy); Action staleStop = FindStop(); DecoyControl.Reset();
            GameplayPresentation.ExecuteSquad("p0", own, 0);
            int before = OutcomeCount("p0"); staleStop?.Invoke();
            check("诱饵旧入口：旧撤销按钮不能取消后来另一小队的诱饵",
                staleStop != null && ReferenceEquals(DecoyControl.Squad, own) && Ammo(rooms) == 84f && OutcomeCount("p0") == before,
                "the operation target changed after the popup retained its callback");

            squads.StubSelected.Clear(); squads.StubSelected.Add(own); staleStart = Present(config, rooms); history.Clear();
            NetCoop.Enter("p1");
            var env = (NetCmd.Env)typeof(NetPatches).GetMethod("BuildEnv", Hidden).Invoke(null, new object[] { false });
            NetMessage accepted = NetCmd.Execute(NetCmd.EncGameplayAction(0, foreignHandle, 1), env);
            var reply = new NetReader(accepted.Payload); reply.U16(); bool ok = reply.Bool(); NetCoop.Enter(ownerContext);
            check("诱饵旧入口夹具：客机经真实房主命令执行启动自己的诱饵并只付首小时",
                ok && ReferenceEquals(DecoyControl.Squad, foreign) && GameplayColonies.Resource("p1", "res_ammo") == 92f,
                "accepted=" + ok + " guest ammo=" + GameplayColonies.Resource("p1", "res_ammo"));
             check("Stage 22 remote-owner isolation keeps guest ammo scoped",
                 ok && ReferenceEquals(DecoyControl.Squad, foreign) && Ammo(rooms) == 100f
                     && GameplayColonies.Resource("p1", "res_ammo") == 92f,
                 "accepted=" + ok + " guest ammo=" + GameplayColonies.Resource("p1", "res_ammo"));
            DecoyInput.Poll(config.Decoy); FindStop()?.Invoke();
            check("诱饵旧入口：房主不能从旧操作入口取消客机诱饵",
                ReferenceEquals(DecoyControl.Squad, foreign) && Ammo(rooms) == 100f && GameplayColonies.Resource("p1", "res_ammo") == 92f,
                "active=" + DecoyControl.Active + " guest ammo=" + GameplayColonies.Resource("p1", "res_ammo"));
            staleStart?.Invoke(); DecoyInput.ToggleNow(config.Decoy);
            check("诱饵旧入口：保留回调和直接切换都必须保留他人的活动与资源",
                ReferenceEquals(DecoyControl.Squad, foreign) && Ammo(rooms) == 100f && GameplayColonies.Resource("p1", "res_ammo") == 92f
                    && OutcomeCount("p1") == 1,
                "guest history=" + OutcomeCount("p1") + " guest ammo=" + GameplayColonies.Resource("p1", "res_ammo"));
        }
        finally
        {
            DecoyPatches.ResetSession(); GameplayPresentation.NotificationSink = null;
            foreach (object group in new object[] { own, other, foreign }) handles.Remove(group);
            foreach (int handle in new[] { ownHandle, otherHandle, foreignHandle }) { groups.Remove(handle); owners.Remove(handle); }
            Field(typeof(NetHost), "_nextHandle").SetValue(null, nextHandle);
            Field(typeof(NetCoop), "<SquadOwnershipRevision>k__BackingField").SetValue(null, revision);
            Field(typeof(NetPatches), "_mySeat").SetValue(null, seat); NetCoop.Enter(ownerContext);
            NetTreasury.Enter("p1"); NetTreasury.Set("res_ammo", guestStock); if (!hadPurse) purses.Remove("p1");
            NetTreasury.Enter(purseContext);
        }
    }

    private static Action FindStop()
    {
        foreach (var action in ModPackHud.AvailableActions())
            if (action.Key == "撤销诱饵") return action.Value;
        return null;
    }

    private static int OutcomeCount(string owner)
    { return GameplayPresentation.ColonySection(owner, 4).Split(new[] { "诱饵结果" }, StringSplitOptions.None).Length - 1; }

    private static float Ammo(Controllers.StockroomsController rooms)
    { return rooms.Container.GetResourceQuantity(ResourceID.res_ammo); }
    private static FieldInfo Field(Type owner, string name) { return owner.GetField(name, Hidden); }
}
