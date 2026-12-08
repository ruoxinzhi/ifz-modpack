using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using IFZ.ModPack;
using static UiArtAuditRegressionTests;

internal static class UiManagementLayoutRegressionTests
{
    private const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
    private sealed class Menu
    {
        private readonly UiRect panelsParent;
        internal Menu(UiRect surface) { panelsParent = surface; }
    }
    private static void Call(string name, params object[] args)
    { typeof(NetMenus).GetMethods(Flags).Single(m => m.Name == name && m.GetParameters().Length == args.Length).Invoke(null, args); }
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
            NetMenus.SessionActive = () => true; NetMenus.Hosting = () => true; NetMenus.ConnectionPending = () => false;
            NetMenus.MySeat = () => "p0"; NetMenus.CommandsReady = () => true; NetMenus.CommandPending = null;
            NetMenus.TradeOffers = () => new List<NetTradeConsent.OfferSnapshot>();
            NetMenus.ColonyContent = (owner, section) => "殖民地状态\n物资、效率和持续修正按当前事实显示。";
            NetMenus.TradeResources = () => Enumerable.Range(1, 16).Select(i => new NetMenus.ManagementChoice { Key="res_test"+i, Label="可选择的物资名称 " + i }).ToList();
            NetPeerRegistry.RestoreHistory(null, Enumerable.Range(0, 12).Select(i => "p"+i).ToArray());
            NetPeerRegistry.StartHost("Host", "ui-layout-host");
            var surface = new UiGo("Native management layout", new[] { typeof(UiRect) });
            NativeMount.Remember(new Menu((UiRect)surface.transform));
            MethodInfo verify = typeof(UiArtAuditRegressionTests).GetMethod("VerifyRoomGeometry", Flags);
            foreach (var size in new[] { new UnityEngine.Vector2(1280,900), new UnityEngine.Vector2(720,640), new UnityEngine.Vector2(640,480), new UnityEngine.Vector2(2560,1080) })
            {
                ((UiRect)surface.transform).sizeDelta = size;
                NetMenus.OpenColony();
                verify.Invoke(null, new object[] { check, "colony status at " + size.x + "x" + size.y });
                for (int i = 0; i < 8; i++) NetMenus.ReceiveMessage("通知 " + i, "这是可回查的结果与原因。", "notice", "");
                NetMenus.OpenMessages();
                verify.Invoke(null, new object[] { check, "message history at " + size.x + "x" + size.y });
                Call("OpenPicker", "give");
                verify.Invoke(null, new object[] { check, "resource picker at " + size.x + "x" + size.y });
                NetMenus.OpenRecovery(owner => { });
                verify.Invoke(null, new object[] { check, "colony recovery at " + size.x + "x" + size.y });
                var rows = UiGo.All.Where(go => go.activeInHierarchy && go.name == "Recovery identity")
                    .Select(go => (UiRect)go.transform).OrderByDescending(rect => rect.anchoredPosition.y).ToList();
                bool separated = rows.Count == 8;
                for (int i = 1; i < rows.Count; i++)
                    separated &= rows[i - 1].anchoredPosition.y - rows[i - 1].sizeDelta.y / 2f
                        >= rows[i].anchoredPosition.y + rows[i].sizeDelta.y / 2f + 1f;
                check("UI management layout: recovery click targets retain a gap at " + size.x + "x" + size.y,
                    separated, "all eight retained identities have independent click targets");
            }
        }
        finally
        {
            NetMenus.ResetRoom(); NetPeerRegistry.ApplyRoster(peers);
            foreach (var field in fields) field.Key.SetValue(null, field.Value);
            UiGo.All.Clear(); UiGo.All.AddRange(objects);
        }
    }
}
