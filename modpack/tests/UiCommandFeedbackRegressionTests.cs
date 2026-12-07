using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using IFZ.ModPack;
using static UiArtAuditRegressionTests;

internal static class UiCommandFeedbackRegressionTests
{
    private const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
    private static void Call(string name, params object[] args)
    { typeof(NetMenus).GetMethods(Flags).Single(m => m.Name == name && m.GetParameters().Length == args.Length).Invoke(null, args); }
    private static Button ActionButton(string text)
    {
        Label label = UiGo.All.Where(g => g.activeInHierarchy).Select(g => g.GetComponent(typeof(Label))).OfType<Label>()
            .FirstOrDefault(l => l.text.Contains(text) && l.gameObject.transform.parent?.gameObject.GetComponent(typeof(Button)) is Button);
        return label?.gameObject.transform.parent?.gameObject.GetComponent(typeof(Button)) as Button;
    }
    internal static void Run(Action<string, bool, string> check)
    {
        var fields = new[] { typeof(NetMenus), typeof(NativeMount) }.SelectMany(t => t.GetFields(Flags))
            .Where(f => !f.IsLiteral && !f.IsInitOnly).ToDictionary(f => f, f => f.GetValue(null));
        var objects = UiGo.All.ToArray(); var peers = NetPeerRegistry.Snapshot();
        try
        {
            NetMenus.ResetRoom(); NativeMount.Reset();
            typeof(UiArtAuditRegressionTests).GetMethod("Bind", Flags).Invoke(null, new object[] { typeof(NetMenus) });
            typeof(NetMenus).GetField("_bound", Flags).SetValue(null, true);
            typeof(NetMenus).GetField("_canvasType", Flags).SetValue(null, typeof(Canvas));
            NetPeerRegistry.ApplyRoster(new List<NetPeer> { new NetPeer { Owner="p0",Name="Host",Active=true }, new NetPeer { Owner="p1",Name="Guest",Active=true } });
            NetMenus.SessionActive = () => true; NetMenus.Hosting = () => true;
            NetMenus.ConnectionPending = () => false; NetMenus.MySeat = () => "p0";
            bool ready = false, pending = false; byte kind = NetCmd.OfferAlliance;
            NetMenus.CommandsReady = () => ready; NetMenus.CommandPending = command => pending && command == kind;
            int offers = 0, recalls = 0, repairs = 0;
            NetMenus.OfferAlliance = owner => offers++;
            NetMenus.RecallConvoy = () => recalls++; NetMenus.RepairColony = () => repairs++;
            NetMenus.Open(); Call("SwitchTab", 1);
            Button invite = ActionButton("邀请结盟");
            invite?.onClick.Invoke();
            check("UI command feedback: diplomacy waits for the authoritative world before enabling or submitting",
                invite != null && !invite.interactable && offers == 0, "offers=" + offers);
            ready = true; Call("RebuildPanel"); invite = ActionButton("邀请结盟");
            invite?.onClick.Invoke(); pending = true; invite?.onClick.Invoke();
            check("UI command feedback: the same visible diplomacy action cannot submit again while awaiting acknowledgement",
                offers == 1, "offers=" + offers);
            Call("RebuildPanel");
            check("UI command feedback: a pending alliance has visible waiting feedback and disabled controls",
                ActionButton("等待") != null && !ActionButton("等待").interactable, "pending alliance caption");
            kind = NetCmd.RecallConvoy; Call("SwitchTab", 2);
            Button recall = ActionButton("召回车队"); recall?.onClick.Invoke();
            check("UI command feedback: recall remains disabled until its previous request has completed",
                recall != null && !recall.interactable && recalls == 0, "recalls=" + recalls);
            kind = NetCmd.GameplayAction; NetMenus.OpenColony();
            Button repair = ActionButton("维修"); repair?.onClick.Invoke();
            check("UI command feedback: colony repair follows the same pending-command gate as squad actions",
                repair != null && !repair.interactable && repairs == 0, "repairs=" + repairs);
        }
        finally
        {
            NetMenus.ResetRoom(); NetPeerRegistry.ApplyRoster(peers);
            foreach (var field in fields) field.Key.SetValue(null, field.Value);
            UiGo.All.Clear(); UiGo.All.AddRange(objects);
        }
    }
}
