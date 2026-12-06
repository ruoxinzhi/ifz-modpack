using System;
using System.Collections.Generic;
using System.Reflection;
using IFZ.ModPack;

internal static class FullAuditTradeUiRegressionTests
{
    private const BindingFlags Hidden = BindingFlags.Static | BindingFlags.NonPublic;
    private static void Call(string method, params object[] args)
    { typeof(NetMenus).GetMethod(method, Hidden).Invoke(null, args); }
    internal static void Run(Action<string, bool, string> check)
    {
        var saved = new Dictionary<FieldInfo, object>();
        foreach (var type in new[] { typeof(NetMenus), typeof(DecisionPanel) })
            foreach (var field in type.GetFields(Hidden | BindingFlags.Public))
                if (!field.IsLiteral && !field.IsInitOnly) saved[field] = field.GetValue(null);
        float clock = UnityEngine.Time.unscaledTime;
        try
        {
            UnityEngine.Time.unscaledTime = 100f; DecisionPanel.Reset();
            var popup = new DecisionRecoveryRegressionTests.Popup(); DecisionRecoveryRegressionTests.Bind(popup);
            string mine = "p2"; NetMenus.MySeat = () => mine;
            var offer = new NetTradeConsent.OfferSnapshot { Id = Guid.NewGuid().ToString("N"), Owner = "p1", Target = "p2",
                GiveResource = "res_wood", GiveAmount = 20f, WantResource = "res_ammo", WantAmount = 10f, ExpiresAt = 160f };
            var offers = new List<NetTradeConsent.OfferSnapshot> { offer }; NetMenus.TradeOffers = () => offers;
            int calls = 0; string id = null; NetTradeConsent.Decision choice = 0;
            NetMenus.AnswerTrade = (key, decision) => { calls++; id = key; choice = decision; };
            Call("ShowTradeOffers");
            check("Trade UI: offers use a native action popup with a separate explicit confirmation",
                popup.Open && popup.Title == "待确认贸易" && calls == 0 && popup.Buttons.Length >= 2, popup.Title);
            popup.Click(0);
            check("Trade UI: exact receipt and payment terms appear before acceptance", popup.Open
                && popup.Title == "确认贸易货单" && popup.Body.Contains("你将收到") && popup.Body.Contains("20")
                && popup.Body.Contains("你将支付") && popup.Body.Contains("10") && calls == 0, popup.Body);
            popup.Click(0);
            check("Trade UI: explicit acceptance sends only the immutable offer ID and decision", calls == 1
                && id == offer.Id && choice == NetTradeConsent.Decision.Accept, "calls=" + calls);
            Call("ShowTradeProposal", offer.Id); popup.Click(1);
            check("Trade UI: recipient can explicitly reject", calls == 2 && choice == NetTradeConsent.Decision.Reject, "");
            mine = "p1"; Call("ShowTradeProposal", offer.Id);
            bool senderOnly = popup.Buttons.Length == 2 && popup.Buttons[0].Text.Contains("撤回"); popup.Click(0);
            check("Trade UI: sender can withdraw but cannot accept its own proposal", senderOnly && calls == 3
                && choice == NetTradeConsent.Decision.Cancel, "");
            mine = "p2"; Call("ShowTradeProposal", offer.Id); offers.Clear(); popup.Click(0);
            check("Trade UI: revoked proposal cannot execute an already visible acceptance button", calls == 3, "calls=" + calls);
            offers.Add(offer); Call("ShowTradeProposal", offer.Id); UnityEngine.Time.unscaledTime = 161f; popup.Click(0);
            check("Trade UI: expiry while the native dialog is open prevents stale action", calls == 3, "");
            UnityEngine.Time.unscaledTime = 100f; Call("ShowTradeProposal", offer.Id); NetMenus.ResetRoom(); popup.Click(0);
            check("Trade UI: a room reset invalidates an old native confirmation callback", calls == 3, "");
            popup.Fail = true; NetMenus.ActionFailed = false; Call("ShowTradeProposal", offer.Id);
            string feedback = (string)typeof(NetMenus).GetField("_roomFeedback", Hidden).GetValue(null);
            check("Trade UI: native popup failure retains visible room feedback without sending an action",
                NetMenus.ActionFailed && !string.IsNullOrEmpty(feedback) && calls == 3, feedback);
        }
        finally
        {
            DecisionPanel.Reset(); NetMenus.ResetRoom(); UnityEngine.Time.unscaledTime = clock;
            foreach (var entry in saved) entry.Key.SetValue(null, entry.Value);
        }
    }
}
