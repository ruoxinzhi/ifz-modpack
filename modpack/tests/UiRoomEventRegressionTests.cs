using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using IFZ.ModPack;
using static UiArtAuditRegressionTests;

internal static class UiRoomEventRegressionTests
{
    private const BindingFlags Flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private sealed class Menu
    {
        private readonly UiRect panelsParent;
        internal Menu(UiRect surface) { panelsParent = surface; }
    }
    private static object Call(string name, params object[] args)
    { return typeof(NetMenus).GetMethods(Flags).Single(m => m.Name == name && m.GetParameters().Length == args.Length).Invoke(null, args); }
    private static void Set(Type type, string name, object value) { type.GetField(name, Flags).SetValue(null, value); }
    private static List<Label> Labels()
    { return UiGo.All.Where(go => go.activeInHierarchy).Select(go => go.GetComponent(typeof(Label))).OfType<Label>().ToList(); }
    private static Button Find(string caption)
    { return Labels().FirstOrDefault(label => label.text == caption)?.gameObject.transform.parent?.gameObject.GetComponent(typeof(Button)) as Button; }

    internal static void Run(Action<string, bool, string> check)
    {
        Type[] owners = { typeof(NetMenus), typeof(NativeMount), typeof(DecisionPanel), typeof(NetPatches), typeof(NetEvents),
            typeof(UiGameplayBridge), typeof(GameplayPresentation), typeof(NetGameplay), typeof(NativeGameplayModule), typeof(NativeMessageEntry) };
        var fields = owners.SelectMany(t => t.GetFields(Flags)).Where(f => !f.IsLiteral && !f.IsInitOnly)
            .ToDictionary(f => f, f => f.GetValue(null));
        var lists = owners.SelectMany(t => t.GetFields(Flags)).Where(f => f.IsInitOnly).Select(f => f.GetValue(null))
            .OfType<IList>().ToDictionary(list => list, list => list.Cast<object>().ToArray());
        var maps = owners.SelectMany(t => t.GetFields(Flags)).Where(f => f.IsInitOnly).Select(f => f.GetValue(null))
            .OfType<IDictionary>().ToDictionary(map => map, map => map.Cast<DictionaryEntry>().ToArray());
        var peers = NetPeerRegistry.Snapshot(); UiGo[] objects = UiGo.All.ToArray();
        try
        {
            var config = new ModPackConfig { Enabled = true };
            NetMenus.ResetRoom(); NetEvents.Reset(); DecisionPanel.Reset(); NativeMount.Reset();
            Set(typeof(NetPatches), "_hosting", true); Set(typeof(NetPatches), "_mySeat", "p0");
            Set(typeof(NetPatches), "_session", null);
            NetPeerRegistry.ApplyRoster(new List<NetPeer> {
                new NetPeer { Owner="p0", Name="房主", Active=true },
                new NetPeer { Owner="p1", Name="东岸殖民地", Active=true },
                new NetPeer { Owner="p2", Name="西岸殖民地", Active=true }
            });
            int observed = 0; NetEvents.OnItem = _ => observed++;
            UiGameplayBridge.Apply(config); UiGameplayBridge.Apply(config);
            PrepareMenu();
            NetEvents.Emit(NetEvents.Ambush, "p1", "p2", "口粮 ×7");
            NetMenus.OpenMessages();
            check("UI room events: a named room event reaches the host message history exactly once after reapply",
                NetMenus.MessageCount() == 1 && NetMenus.UnreadCount() == 1 && observed == 1
                    && Labels().Any(l => l.text.Contains("东岸殖民地") && l.text.Contains("西岸殖民地") && l.text.Contains("口粮")),
                "messages=" + NetMenus.MessageCount() + " unread=" + NetMenus.UnreadCount() + " observer=" + observed);

            var popup = BindPopup();
            Find("查看")?.onClick.Invoke();
            check("UI room events: the message detail retains the actor, victim and exact cargo",
                popup.Open && popup.Body.Contains("东岸殖民地") && popup.Body.Contains("西岸殖民地") && popup.Body.Contains("口粮 ×7"),
                popup.Body ?? "detail was not opened");
            popup.ResetPopup(); DecisionPanel.Reset();

            NetMenus.ResetRoom(); NetEvents.Reset();
            Set(typeof(NetPatches), "_hosting", false); Set(typeof(NetPatches), "_mySeat", "p1");
            using (var session = new NetSession(NetRole.Client, ModPackInfo.Version))
            {
                Set(typeof(NetPatches), "_session", session);
                typeof(NetPatches).GetMethod("Wire", Flags).Invoke(null, new object[] { session });
                session.OnEvent(NetEvents.Encode(new NetEvents.Item { Kind=NetEvents.Raid, Actor="p2", Target="p1", Detail="木材 ×13", Index=9 }));
                NetMenus.SessionActive = () => true; NetMenus.ConnectionPending = () => false;
                NetMenus.OpenMessages();
                check("UI room events: the guest wire receive exposes the named raid in message history",
                    NetMenus.MessageCount() == 1 && NetMenus.UnreadCount() == 1
                        && Labels().Any(l => l.text.Contains("西岸殖民地") && l.text.Contains("东岸殖民地") && l.text.Contains("木材")),
                    "messages=" + NetMenus.MessageCount() + " unread=" + NetMenus.UnreadCount());
                NetMenus.ResetRoom();
                check("UI room events: changing rooms clears the prior room event history and unread count",
                    NetMenus.MessageCount() == 0 && NetMenus.UnreadCount() == 0, "history is scoped to the room");
                Set(typeof(NetPatches), "_session", null);
            }

            UiGameplayBridge.RemoveAll(); int before = observed;
            NetEvents.Emit(NetEvents.Raid, "p2", "p1", "木材 ×2");
            check("UI room events: bridge teardown stops recording while retaining another event consumer",
                NetMenus.MessageCount() == 0 && observed == before + 1,
                "messages=" + NetMenus.MessageCount() + " observer=" + observed);
            GiftControls(check);
        }
        finally
        {
            UiGameplayBridge.RemoveAll(); NetMenus.ResetRoom(); DecisionPanel.Reset(); NetEvents.Reset();
            foreach (var field in fields) field.Key.SetValue(null, field.Value);
            foreach (var list in lists)
                if (list.Key.IsFixedSize) for (int i = 0; i < list.Value.Length; i++) list.Key[i] = list.Value[i];
                else { list.Key.Clear(); foreach (object value in list.Value) list.Key.Add(value); }
            foreach (var map in maps) { map.Key.Clear(); foreach (DictionaryEntry value in map.Value) map.Key.Add(value.Key, value.Value); }
            NetPeerRegistry.ApplyRoster(peers); UiGo.All.Clear(); UiGo.All.AddRange(objects);
        }
    }

    private static void PrepareMenu()
    {
        NetMenus.ResetRoom(); NativeMount.Reset(); UiGo.All.Clear();
        typeof(UiArtAuditRegressionTests).GetMethod("Bind", Flags).Invoke(null, new object[] { typeof(NetMenus) });
        Set(typeof(NetMenus), "_bound", true); Set(typeof(NetMenus), "_canvasType", typeof(Canvas));
        Set(typeof(NetMenus), "_root", null); Set(typeof(NetMenus), "_tab", 0);
        var surface = new UiGo("Native room events", new[] { typeof(UiRect) });
        ((UiRect)surface.transform).sizeDelta = new UnityEngine.Vector2(1280, 900);
        Set(typeof(NetMenus), "_menuType", typeof(Menu)); NativeMount.Remember(new Menu((UiRect)surface.transform));
    }

    private static NativeDialogOverhaulRegressionTests.Popup BindPopup()
    {
        var popup = new NativeDialogOverhaulRegressionTests.Popup();
        Type button = typeof(NativeDialogOverhaulRegressionTests.Button);
        Set(typeof(DecisionPanel), "_popup", popup); Set(typeof(DecisionPanel), "_settingsType", button);
        Set(typeof(DecisionPanel), "_popupShow", popup.GetType().GetMethod("Show"));
        Set(typeof(DecisionPanel), "_settingsText", button.GetMethod("SetText")); Set(typeof(DecisionPanel), "_settingsAction", button.GetMethod("SetAction"));
        return popup;
    }

    private static void GiftControls(Action<string, bool, string> check)
    {
        PrepareMenu();
        NetMenus.SessionActive = () => true; NetMenus.Hosting = () => false; NetMenus.ConnectionPending = () => false;
        NetMenus.MySeat = () => "p1";
        bool ready = true, pending = false; int food = 0, ammo = 0;
        NetMenus.CommandsReady = () => ready; NetMenus.CommandPending = kind => pending && kind == NetCmd.Gift;
        NetMenus.GiftFood = () => { food++; pending = true; }; NetMenus.GiftAmmo = () => { ammo++; pending = true; };
        NetMenus.Open(); Call("SwitchTab", 1);
        Button giveFood = Find("赠粮 ×10"), giveAmmo = Find("赠弹 ×10");
        giveFood?.onClick.Invoke(); giveAmmo?.onClick.Invoke();
        check("UI room gifts: visible host-card gifts dispatch the chosen action and reject a second pending request",
            giveFood != null && giveAmmo != null && food == 1 && ammo == 0, "food=" + food + " ammo=" + ammo);
        pending = false; Call("RebuildPanel"); Find("赠弹 ×10")?.onClick.Invoke();
        check("UI room gifts: ammunition keeps its distinct action after the prior request completes",
            food == 1 && ammo == 1, "food=" + food + " ammo=" + ammo);
        ready = false; pending = false; Call("RebuildPanel");
        giveFood = Find("赠粮 ×10"); giveAmmo = Find("赠弹 ×10");
        giveFood?.onClick.Invoke(); giveAmmo?.onClick.Invoke();
        check("UI room gifts: an unsynchronized guest cannot activate either gift from the host card",
            giveFood != null && giveAmmo != null && !giveFood.interactable && !giveAmmo.interactable && food == 1 && ammo == 1,
            "food=" + food + " ammo=" + ammo);
    }
}
