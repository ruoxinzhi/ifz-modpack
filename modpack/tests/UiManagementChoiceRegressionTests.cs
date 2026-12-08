using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using IFZ.ModPack;
using static UiArtAuditRegressionTests;

internal static class UiManagementChoiceRegressionTests
{
    private const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
    private sealed class NamedCarrier
    {
        public string Name { get { return "同类型巡逻队"; } }
        public string GroupName { get; set; }
        public bool IsEmpty() { return false; }
    }

    public static void Run(Action<string, bool, string> check)
    {
        Type[] owners = { typeof(NetMenus), typeof(NativeMount), typeof(DecisionPanel), typeof(NetPeerRegistry) };
        var saved = owners.SelectMany(type => type.GetFields(Flags))
            .Where(field => !field.IsLiteral && !field.IsInitOnly)
            .ToDictionary(field => field, field => field.GetValue(null));
        var lists = owners.SelectMany(type => type.GetFields(Flags)).Where(field => field.IsInitOnly)
            .Select(field => field.GetValue(null)).OfType<IList>()
            .ToDictionary(list => list, list => list.Cast<object>().ToArray());
        var dictionaries = owners.SelectMany(type => type.GetFields(Flags)).Where(field => field.IsInitOnly)
            .Select(field => field.GetValue(null)).OfType<IDictionary>()
            .ToDictionary(dictionary => dictionary, dictionary => dictionary.Keys.Cast<object>()
                .Select(key => new DictionaryEntry(key, dictionary[key])).ToArray());
        UiGo[] objects = UiGo.All.ToArray();
        float oldTime = UnityEngine.Time.unscaledTime;
        bool oldDeferred = Input.DeferActivation;
        try
        {
            Input.DeferActivation = false;
            CheckRecipientBoundary(check);
            CheckRecipientRefresh(check);
            CheckCarrierBoundary(check);
            CheckCarrierRefresh(check);
            CheckNamedCarriers(check);
            CheckProviderCollectionOwnership(check);
            CheckRecoveryRefresh(check);
            CheckChatHistoricalUnread(check);
        }
        catch (Exception error) { check("UI management choices: behavioral fixtures execute", false, error.ToString()); }
        finally
        {
            NetMenus.ResetRoom(); DecisionPanel.Reset();
            foreach (var pair in saved) pair.Key.SetValue(null, pair.Value);
            foreach (var pair in lists)
                if (pair.Key.IsFixedSize)
                    for (int i = 0; i < pair.Value.Length; i++) pair.Key[i] = pair.Value[i];
                else { pair.Key.Clear(); foreach (object value in pair.Value) pair.Key.Add(value); }
            foreach (var pair in dictionaries)
            { pair.Key.Clear(); foreach (DictionaryEntry entry in pair.Value) pair.Key.Add(entry.Key, entry.Value); }
            UnityEngine.Time.unscaledTime = oldTime; Input.DeferActivation = oldDeferred;
            UiGo.All.Clear(); UiGo.All.AddRange(objects);
        }
    }

    private static void Prepare()
    {
        NetMenus.ResetRoom(); NativeMount.Reset(); DecisionPanel.Reset(); UiGo.All.Clear();
        typeof(UiArtAuditRegressionTests).GetMethod("Bind", Flags).Invoke(null, new object[] { typeof(NetMenus) });
        Set("_bound", true); Set("_canvasType", typeof(Canvas)); Set("_root", null); Set("_tab", 2);
        NetMenus.SessionActive = () => true; NetMenus.Hosting = () => true; NetMenus.ConnectionPending = () => false;
        NetMenus.MySeat = () => "p0"; NetMenus.CommandsReady = () => true; NetMenus.CommandPending = null;
        NetMenus.TradeOffers = () => new List<NetTradeConsent.OfferSnapshot>();
        NetMenus.TradeCarriers = () => new List<NetMenus.ManagementChoice>();
        NetMenus.TradeResources = () => new List<NetMenus.ManagementChoice>();
        NetMenus.TradeTarget = () => "p2";
        NetPeerRegistry.ApplyRoster(new List<NetPeer> {
            new NetPeer { Owner = "p0", Name = "Host", Active = true },
            new NetPeer { Owner = "p1", Name = "ColonyOne", Active = true },
            new NetPeer { Owner = "p2", Name = "ColonyTwo", Active = true }
        });
        NetMenus.Open();
    }

    private static void CheckRecipientBoundary(Action<string, bool, string> check)
    {
        Prepare(); string selected = null;
        NetMenus.SelectTradeTarget = owner => selected = owner;
        Call("OpenPicker", "recipient");
        Button previous = ChoiceButton("ColonyOne");
        NetPeerRegistry.Of("p1").Active = false;
        previous.onClick.Invoke();
        check("UI management choices: a recipient leaving before the click cannot enter the trade draft",
            selected == null && Equals(Get("_managementView"), 3),
            "selected=" + selected + " view=" + Get("_managementView"));
    }

    private static void CheckRecipientRefresh(Action<string, bool, string> check)
    {
        Prepare(); Call("OpenPicker", "recipient");
        NetPeerRegistry.Of("p1").Active = false;
        var updated = NetPeerRegistry.Snapshot();
        updated.Add(new NetPeer { Owner = "p3", Name = "ColonyThree", Active = true });
        NetPeerRegistry.ApplyRoster(updated);
        Call("TickRefresh", 1.1f);
        check("UI management choices: an open recipient picker refreshes the online identities",
            ChoiceButton("ColonyOne") == null && ChoiceButton("ColonyThree") != null,
            "visible=" + string.Join(",", ActiveCaptions()));
    }

    private static void CheckCarrierBoundary(Action<string, bool, string> check)
    {
        Prepare();
        var choices = new List<NetMenus.ManagementChoice> { new NetMenus.ManagementChoice { Key = "42", Label = "CarrierFortyTwo" } };
        NetMenus.TradeCarriers = () => choices;
        Call("OpenPicker", "escort");
        Button previous = ChoiceButton("CarrierFortyTwo");
        choices.Clear();
        previous.onClick.Invoke();
        check("UI management choices: a carrier disappearing before the click cannot enter the trade draft",
            Equals(Get("_tradeEscort"), 0) && Equals(Get("_managementView"), 3),
            "escort=" + Get("_tradeEscort") + " view=" + Get("_managementView"));
    }

    private static void CheckCarrierRefresh(Action<string, bool, string> check)
    {
        Prepare();
        var choices = new List<NetMenus.ManagementChoice> { new NetMenus.ManagementChoice { Key = "42", Label = "CarrierFortyTwo" } };
        NetMenus.TradeCarriers = () => choices;
        Call("OpenPicker", "escort");
        choices.Clear(); choices.Add(new NetMenus.ManagementChoice { Key = "43", Label = "CarrierFortyThree" });
        Call("TickRefresh", 1.1f);
        check("UI management choices: an open carrier picker refreshes same-count replacements",
            ChoiceButton("CarrierFortyTwo") == null && ChoiceButton("CarrierFortyThree") != null,
            "visible=" + string.Join(",", ActiveCaptions()));
    }

    private static void CheckNamedCarriers(Action<string, bool, string> check)
    {
        using (new NativeUiRectificationRegressionTests.Scope(typeof(NetPatches), typeof(NetHost), typeof(NetCoop)))
        {
            Prepare();
            typeof(NetPatches).GetField("_hosting", Flags).SetValue(null, true);
            typeof(NetPatches).GetField("_session", Flags).SetValue(null, null);
            typeof(NetPatches).GetField("_guestReadySent", Flags).SetValue(null, false);
            typeof(NetPatches).GetField("_mySeat", Flags).SetValue(null, "p0");
            var east = new NamedCarrier { GroupName = "东岸运输队" };
            var west = new NamedCarrier { GroupName = "西岸运输队" };
            int eastHandle = NetHost.HandleOf(east), westHandle = NetHost.HandleOf(west);
            NetCoop.NoteSquadOwner(eastHandle, "p0"); NetCoop.NoteSquadOwner(westHandle, "p0");
            Func<List<NetMenus.ManagementChoice>> choices = () => (List<NetMenus.ManagementChoice>)typeof(NetPatches)
                .GetMethod("TradeCarrierChoices", Flags).Invoke(null, null);
            var listed = choices();
            check("UI management choices: same-type carriers retain their distinct player-assigned squad names",
                listed.Any(choice => choice.Key == eastHandle.ToString() && choice.Label == "东岸运输队")
                    && listed.Any(choice => choice.Key == westHandle.ToString() && choice.Label == "西岸运输队"),
                string.Join(",", listed.Select(choice => choice.Label)));
            NetMenus.TradeCarriers = choices;
            Call("OpenPicker", "escort");
            ChoiceButton("西岸运输队")?.onClick.Invoke();
            string preview = Call("CarrierName", westHandle) as string;
            string summary = GameplayPresentation.SquadSummary(west);
            check("UI management choices: selecting a named carrier preserves its identity in the preview and tactical summary",
                Equals(Get("_tradeEscort"), westHandle) && preview == "西岸运输队" && summary.StartsWith("西岸运输队\n", StringComparison.Ordinal),
                "escort=" + Get("_tradeEscort") + " preview=" + preview + " summary=" + summary);
            west.GroupName = "西岸补给队";
            check("UI management choices: renaming a carrier refreshes the current native squad identity",
                Call("CarrierName", westHandle) as string == "西岸补给队"
                    && GameplayPresentation.SquadSummary(west).StartsWith("西岸补给队\n", StringComparison.Ordinal),
                "renames must not leave a cached type name in the management page");
        }
    }

    private static void CheckProviderCollectionOwnership(Action<string, bool, string> check)
    {
        Prepare();
        var carriers = new List<NetMenus.ManagementChoice> { new NetMenus.ManagementChoice { Key = "42", Label = "CarrierFortyTwo" } };
        var resources = new List<NetMenus.ManagementChoice> { new NetMenus.ManagementChoice { Key = "res_wood", Label = "Wood" } };
        NetMenus.TradeCarriers = () => carriers; NetMenus.TradeResources = () => resources;
        Call("OpenPicker", "escort"); Call("BackFromManagement"); Call("OpenPicker", "escort");
        Call("BackFromManagement"); Call("OpenPicker", "want"); Call("BackFromManagement"); Call("OpenPicker", "want");
        check("UI management choices: reopening pickers never inserts synthetic options into provider-owned lists",
            carriers.Count == 1 && carriers[0].Key == "42" && resources.Count == 1 && resources[0].Key == "res_wood",
            "carrier count=" + carriers.Count + " resource count=" + resources.Count);
    }

    private static void CheckRecoveryRefresh(Action<string, bool, string> check)
    {
        Prepare(); NetPeerRegistry.Of("p1").Active = false;
        string selected = null;
        Call("OpenRecovery", (Action<string>)(owner => selected = owner));
        UiGo oldRow = RecoveryRows().Single();
        var input = (Input)Get("_recoveryInput"); input.text = "Colony";
        NetPeerRegistry.Of("p1").Active = true; NetPeerRegistry.Of("p2").Active = false;
        ((Button)oldRow.GetComponent(typeof(Button))).onClick.Invoke();
        check("UI management choices: a recovered colony is rejected by its retired row callback",
            selected == null, "selected=" + selected);
        Call("TickRefresh", 1.1f);
        var rows = RecoveryRows();
        string visible = string.Join("|", rows.SelectMany(row => row.GetComponentsInChildren(typeof(Label), true)).OfType<Label>().Select(label => label.text));
        check("UI management choices: same-count recovery identities refresh without losing the search draft",
            rows.Count == 1 && visible.Contains("ColonyTwo") && !visible.Contains("ColonyOne")
                && ((Input)Get("_recoveryInput")).text == "Colony",
            "visible=" + visible + " draft=" + ((Input)Get("_recoveryInput")).text);
    }

    private static void CheckChatHistoricalUnread(Action<string, bool, string> check)
    {
        Prepare();
        var history = new List<string> { "Historical passage shown before a new message." };
        NetMenus.ChatHistory = () => history;
        NetMenus.OpenChat();
        Set("_chatReadingSnapshot", new List<string>(history));
        Call("RefreshChat");
        string before = ((Label)Get("_chatHistoryLabel")).text;
        history.Add("New message that is outside the frozen historical snapshot.");
        NetMenus.ReceiveMessage("Chat", history[1], "chat", "");
        Call("RefreshChat");
        string after = ((Label)Get("_chatHistoryLabel")).text;
        check("UI management choices: unseen chat arriving during frozen history remains unread",
            before == after && Equals(Call("UnreadCount"), 1),
            "unchanged=" + (before == after) + " unread=" + Call("UnreadCount"));
        NetMenus.Close(); NetMenus.OpenChat();
        check("UI management choices: reopening historical chat never marks unseen messages read",
            Equals(Call("UnreadCount"), 1) || ((Label)Get("_chatHistoryLabel")).text.Contains("New message that is outside"),
            "unread=" + Call("UnreadCount") + " visible=" + ((Label)Get("_chatHistoryLabel")).text);
        Call("StepChatPage", -1);
        check("UI management choices: returning to live chat clears unread only after the new message is presented",
            Equals(Call("UnreadCount"), 0) && ((Label)Get("_chatHistoryLabel")).text.Contains("New message that is outside"),
            "unread=" + Call("UnreadCount") + " visible=" + ((Label)Get("_chatHistoryLabel")).text);
    }

    private static List<UiGo> RecoveryRows()
    { return UiGo.All.Where(go => go.activeInHierarchy && go.name == "Recovery identity").ToList(); }
    private static IEnumerable<string> ActiveCaptions()
    { return UiGo.All.Where(go => go.activeInHierarchy).Select(go => go.GetComponent(typeof(Label))).OfType<Label>().Select(label => label.text); }
    private static Button ChoiceButton(string name)
    {
        foreach (UiGo go in UiGo.All.Where(go => go.activeInHierarchy))
        {
            var label = go.GetComponent(typeof(Label)) as Label;
            if (label == null || !label.text.Contains(name)) continue;
            Button button = label.gameObject.transform.parent.gameObject.GetComponent(typeof(Button)) as Button;
            if (button != null) return button;
        }
        return null;
    }
    private static object Get(string name) { return typeof(NetMenus).GetField(name, Flags)?.GetValue(null); }
    private static void Set(string name, object value) { typeof(NetMenus).GetField(name, Flags).SetValue(null, value); }
    private static object Call(string name, params object[] arguments)
    { return typeof(NetMenus).GetMethods(Flags).Single(method => method.Name == name && method.GetParameters().Length == arguments.Length).Invoke(null, arguments); }
}
