using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using IFZ.ModPack;
using static UiArtAuditRegressionTests;

internal static class UiRecoveryRectificationRegressionTests
{
    private const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
    private static object Call(string method, params object[] args)
    { return typeof(NetMenus).GetMethods(Flags).FirstOrDefault(m => m.Name == method && m.GetParameters().Length == args.Length)?.Invoke(null, args); }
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
            NetPeerRegistry.RestoreHistory(null, Enumerable.Range(0, 5000).Select(i => "p" + i).ToArray());
            NetPeerRegistry.StartHost("Host", "ui-recovery-host");
            NetMenus.SessionActive = () => true; NetMenus.Hosting = () => true;
            NetMenus.ConnectionPending = () => false; NetMenus.MySeat = () => "p0";
            string selected = null;
            MethodInfo open = typeof(NetMenus).GetMethod("OpenRecovery", Flags);
            if (open != null) open.Invoke(null, new object[] { (Action<string>)(owner => selected = owner) });
            check("UI recovery: thousands of saved colonies open a searchable native management page",
                open != null && NetMenus.PanelOpen && Inputs().Count == 1, "input count=" + Inputs().Count);
            if (open == null) return;
            check("UI recovery: large recovery history renders only the current eight colony rows",
                UiGo.All.Count(g => g.activeInHierarchy && g.name == "Recovery identity") == 8, "visible row count");
            if (Inputs().Count == 0) return;
            Inputs()[0].text = "p4999";
            Click("搜索");
            var matches = UiGo.All.Where(g => g.activeInHierarchy && g.name == "Recovery identity").ToList();
            check("UI recovery: search selects an exact distant stable identity without paging or mutation",
                matches.Count == 1 && selected == null, "matches=" + matches.Count + " chosen=" + selected);
            if (matches.Count == 1) ((Button)matches[0].GetComponent(typeof(Button))).onClick.Invoke();
            check("UI recovery: selecting a result forwards its stable identity to the protected confirmation flow",
                selected == "p4999", "chosen=" + selected);
            NetMenus.ResetRoom();
            if (matches.Count == 1) ((Button)matches[0].GetComponent(typeof(Button))).onClick.Invoke();
            check("UI recovery: a retired recovery row cannot act in a replacement room",
                selected == "p4999", "old row is inactive after reset");
        }
        finally
        {
            NetMenus.ResetRoom(); NetPeerRegistry.ApplyRoster(peers);
            foreach (var field in fields) field.Key.SetValue(null, field.Value);
            UiGo.All.Clear(); UiGo.All.AddRange(objects);
        }
    }

    private static List<Input> Inputs()
    { return UiGo.All.Where(g => g.activeInHierarchy).Select(g => g.GetComponent(typeof(Input))).OfType<Input>().ToList(); }
    private static void Click(string caption)
    {
        Label label = UiGo.All.Where(g => g.activeInHierarchy).Select(g => g.GetComponent(typeof(Label))).OfType<Label>().FirstOrDefault(l => l.text == caption);
        if (label != null) ((Button)label.gameObject.transform.parent.gameObject.GetComponent(typeof(Button))).onClick.Invoke();
    }
}
