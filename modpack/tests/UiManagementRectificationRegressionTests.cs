using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using IFZ.ModPack;
using static UiArtAuditRegressionTests;

internal static class UiManagementRectificationRegressionTests
{
    private const BindingFlags Flags = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
    private static object Call(string name, params object[] args)
    {
        MethodInfo method = typeof(NetMenus).GetMethods(Flags).FirstOrDefault(m => m.Name == name && m.GetParameters().Length == args.Length);
        return method == null ? null : method.Invoke(null, args);
    }
    private static void Set(string name, object value)
    { typeof(NetMenus).GetField(name, Flags)?.SetValue(null, value); }
    private static Label Caption(string value)
    { return UiGo.All.Where(g => g.activeInHierarchy).Select(g => g.GetComponent(typeof(Label))).OfType<Label>().FirstOrDefault(l => l.text == value); }

    internal static void Run(Action<string, bool, string> check)
    {
        var saved = new Dictionary<FieldInfo, object>();
        foreach (Type type in new[] { typeof(NetMenus), typeof(NativeMount) })
            foreach (FieldInfo field in type.GetFields(Flags))
                if (!field.IsInitOnly && !field.IsLiteral) saved[field] = field.GetValue(null);
        var peers = NetPeerRegistry.Snapshot(); var old = UiGo.All.ToArray();
        float clock = UnityEngine.Time.unscaledTime;
        try
        {
            NetMenus.ResetRoom(); NativeMount.Reset();
            typeof(UiArtAuditRegressionTests).GetMethod("Bind", Flags).Invoke(null, new object[] { typeof(NetMenus) });
            NetMenus.MySeat = () => "p0"; NetMenus.Hosting = () => true; NetMenus.SessionActive = () => true;
            NetMenus.ConnectionPending = () => false;
            NetPeerRegistry.ApplyRoster(new List<NetPeer> {
                new NetPeer { Owner="p0", Name="Host", Active=true },
                new NetPeer { Owner="p1", Name="东岸幸存者", Active=true },
                new NetPeer { Owner="p2345", Name="历史殖民地", Active=false }
            });
            Set("_rosterQuery", "p2345");
            var found = (List<NetPeer>)Call("ListedPeers");
            check("UI management: identity search finds an offline historical colony without paging through all seats",
                found != null && found.Count == 1 && found[0].Owner == "p2345", "matches=" + found?.Count);
            Set("_rosterQuery", "东岸"); found = (List<NetPeer>)Call("ListedPeers");
            check("UI management: Chinese name search retains the exact stable owner", found?.Count == 1 && found[0].Owner == "p1", "");
            Set("_rosterQuery", ""); Set("_rosterFilter", 2); found = (List<NetPeer>)Call("ListedPeers");
            check("UI management: history filter excludes current online players", found?.Count == 1 && found[0].Owner == "p2345", "");
            Set("_rosterFilter", 0);

            var panel = new UiGo("Trade test panel", new[] { typeof(UiRect) });
            Call("BuildTrade", panel);
            var inputs = UiGo.All.Where(g => g.activeInHierarchy).Select(g => g.GetComponent(typeof(Input))).OfType<Input>().ToList();
            check("UI management: trade exposes independent outbound and return numeric inputs", inputs.Count >= 2, "inputs=" + inputs.Count);
            check("UI management: trade resource and carrier choices are direct list controls", Caption("选择运出物资") != null
                && Caption("选择返程物资") != null && Caption("选择承运小队") != null, "");

            object terms = Call("ReadTradeTerms", "p1", "res_wood", "37.5", "res_ammo", "12.25", 42);
            check("UI management: custom independent trade quantities are accepted without cycling presets", terms != null, "");
            object invalid = Call("ReadTradeTerms", "p1", "res_wood", "NaN", "res_ammo", "12", 42);
            check("UI management: nonfinite trade quantities cannot be submitted", invalid == null, "");
            invalid = Call("ReadTradeTerms", "p1", "res_wood", "501", "", "0", 42);
            check("UI management: outbound quantity respects the supported 500 cargo maximum", invalid == null, "");
            invalid = Call("ReadTradeTerms", "p1", "res_wood", "20", "", "5", 42);
            check("UI management: a gift cannot silently retain a requested payment quantity", invalid == null, "");

            Call("ReceiveMessage", "聊天", "东岸：hello", "chat", "");
            object unread = Call("UnreadCount");
            check("UI management: received chat remains unread until the chat view is opened", unread is int n && n == 1, "unread=" + unread);
            Call("ReceiveMessage", "同盟邀请", "东岸请求结盟", "alliance", "p1");
            unread = Call("UnreadCount");
            check("UI management: alliance invitation has persistent visible unread state", unread is int n2 && n2 == 2, "unread=" + unread);
            for (int i = 0; i < 60; i++) Call("ReceiveMessage", "通知", "event" + i, "notice", "");
            object retained = Call("MessageCount");
            check("UI management: retained message history is bounded under long sessions", retained is int total && total == 40, "retained=" + retained);
            NetMenus.ResetRoom(); unread = Call("UnreadCount");
            check("UI management: room switch clears unread state and private messages", unread is int n3 && n3 == 0 && Equals(Call("MessageCount"), 0), "");
        }
        finally
        {
            NetMenus.ResetRoom(); NetPeerRegistry.ApplyRoster(peers); UnityEngine.Time.unscaledTime = clock;
            foreach (var field in saved) field.Key.SetValue(null, field.Value);
            UiGo.All.Clear(); UiGo.All.AddRange(old);
        }
    }
}
