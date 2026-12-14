using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using IFZ.ModPack;
using UnityEngine;
using static UiArtAuditRegressionTests;

internal static class NetSummaryViewRegressionTests
{
    private const BindingFlags Hidden = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private sealed class Event
    {
        private Action _listeners;
        public void AddListener(Action listener) { _listeners += listener; }
        public void RemoveListener(Action listener) { _listeners -= listener; }
        public void Invoke() { _listeners?.Invoke(); }
    }
    private sealed class NativeButton : UnityEngine.Object
    {
        public UiGo gameObject { get; } = new UiGo("native summary action", new[] { typeof(UiRect) });
        public Event onClick { get; set; } = new Event();
        public bool interactable { get; set; } = true;
        internal readonly Label Label;
        internal NativeButton(string caption)
        {
            var child = new UiGo("native summary caption");
            child.transform.parent = gameObject.transform;
            Label = (Label)child.AddComponent(typeof(Label)); Label.text = caption;
        }
    }
    private sealed class NativePanel : UnityEngine.Object
    {
        public readonly NativeButton okBtn = new NativeButton("Continue to statistics");
        public readonly NativeButton sendFeedbackBtn = new NativeButton("Send feedback");
        public readonly NativeButton exitToMenuButton = new NativeButton("Main menu");
        public readonly NativeButton quitBtn = new NativeButton("Quit");
        public readonly NativeButton continueBtn = new NativeButton("Continue migration");
        internal readonly UiGo Root = new UiGo("GameSummaryPanel", new[] { typeof(UiRect) });
        public UiGo gameObject { get { return Root; } }
        internal readonly UiGo Footer = new UiGo("Footer", new[] { typeof(UiRect) });
        internal bool ClearedZone;
        internal int FeedbackOpened, NextPanels, Exits, Quits, Migrations;
        internal NativePanel()
        {
            ((UiRect)Root.transform).sizeDelta = new Vector2(800f, 600f);
            var footer = (UiRect)Footer.transform; footer.parent = Root.transform;
            footer.anchorMin = new Vector2(0f, 0f); footer.anchorMax = new Vector2(1f, 0f);
            footer.pivot = new Vector2(0.5f, 0.5f); footer.sizeDelta = new Vector2(0f, 50.025024f);
            footer.anchoredPosition = new Vector2(0f, 24.987488f);
            foreach (NativeButton button in Buttons())
            {
                var rect = (UiRect)button.gameObject.transform; rect.parent = footer;
                rect.anchorMin = rect.anchorMax = new Vector2(0.5f, 1f); rect.pivot = new Vector2(0.5f, 0.5f);
                rect.sizeDelta = new Vector2(185f, 25f);
                rect.anchoredPosition = new Vector2(button == sendFeedbackBtn ? -250f : button == quitBtn ? 250f : 0f, -25f);
            }
            sendFeedbackBtn.onClick.AddListener(OpenForm);
            okBtn.onClick.AddListener(ShowNextPanel);
            exitToMenuButton.onClick.AddListener(ExitToMainMenu);
            quitBtn.onClick.AddListener(HandleGameQuit);
            continueBtn.onClick.AddListener(HandleContinueClicked);
        }
        internal NativeButton[] Buttons() { return new[] { sendFeedbackBtn, okBtn, exitToMenuButton, quitBtn, continueBtn }; }
        private void OpenForm() { FeedbackOpened++; }
        private void Before(string method)
        {
            string target = "ifz.modpack.summary-view|" + GetType().FullName + "." + method + "|True|";
            foreach (string patch in Harmony.Active)
                if (patch.StartsWith(target, StringComparison.Ordinal)) { NetSummaryView.ResetPrefix(this); return; }
        }
        public void ShowPanel()
        {
            Before("ShowPanel");
            okBtn.gameObject.SetActive(true); sendFeedbackBtn.gameObject.SetActive(false);
            exitToMenuButton.gameObject.SetActive(false); quitBtn.gameObject.SetActive(false);
            continueBtn.gameObject.SetActive(false);
        }
        public void ShowZoneClearedPanel() { Before("ShowZoneClearedPanel"); ShowPanel(); ClearedZone = true; }
        public void ShowNextPanel()
        {
            Before("ShowNextPanel"); NextPanels++;
            okBtn.gameObject.SetActive(false); sendFeedbackBtn.gameObject.SetActive(!ClearedZone);
            exitToMenuButton.gameObject.SetActive(!ClearedZone); quitBtn.gameObject.SetActive(!ClearedZone);
            continueBtn.gameObject.SetActive(ClearedZone);
            NetSummaryView.SummaryPostfix(this);
        }
        public void ExitToMainMenu() { Before("ExitToMainMenu"); Exits++; }
        public void HandleGameQuit() { Before("HandleGameQuit"); Quits++; }
        public void HandleContinueClicked() { Before("HandleContinueClicked"); Migrations++; }
        public void OnDestroy()
        {
            Before("OnDestroy");
            sendFeedbackBtn.onClick.RemoveListener(OpenForm); okBtn.onClick.RemoveListener(ShowNextPanel);
        }
    }

    private static int Entries()
    { return ((ICollection)typeof(NetSummaryView).GetField("Entries", Hidden).GetValue(null)).Count; }

    private static NetMessage Report(int revision, byte result)
    {
        return new NetMessage(NetMsg.ReportState, new NetWriter().U8(1).I32(revision).U8(result)
            .I32(12).I32(3).I32(70).Text("").Text("host results").Build());
    }

    private static bool OriginalGeometry(NativePanel panel)
    {
        foreach (NativeButton button in panel.Buttons())
        {
            var rect = (UiRect)button.gameObject.transform;
            if (!ReferenceEquals(rect.parent, panel.Footer.transform) || !rect.anchorMin.Equals(new Vector2(0.5f, 1f))
                || !rect.anchorMax.Equals(new Vector2(0.5f, 1f)) || !rect.pivot.Equals(new Vector2(0.5f, 0.5f))
                || !rect.sizeDelta.Equals(new Vector2(185f, 25f))
                || !rect.anchoredPosition.Equals(new Vector2(button == panel.sendFeedbackBtn ? -250f : button == panel.quitBtn ? 250f : 0f, -25f))) return false;
        }
        return true;
    }

    private static bool FitsFooter(NativePanel panel, int expected)
    {
        var footer = (UiRect)panel.Footer.transform;
        float width = footer.rect.width, height = footer.rect.height;
        var boxes = new List<float[]>();
        foreach (NativeButton button in panel.Buttons())
        {
            if (!button.gameObject.activeInHierarchy) continue;
            var rect = (UiRect)button.gameObject.transform;
            float w = rect.rect.width, h = rect.rect.height;
            float left = rect.anchoredPosition.x + width * (rect.anchorMin.x
                + (rect.anchorMax.x - rect.anchorMin.x) * rect.pivot.x - footer.pivot.x) - w * rect.pivot.x;
            float bottom = rect.anchoredPosition.y + height * (rect.anchorMin.y
                + (rect.anchorMax.y - rect.anchorMin.y) * rect.pivot.y - footer.pivot.y) - h * rect.pivot.y;
            float right = left + w, top = bottom + h;
            if (w <= 0f || h <= 0f || left < -width * footer.pivot.x || right > width * (1f - footer.pivot.x)
                || bottom < -height * footer.pivot.y || top > height * (1f - footer.pivot.y)) return false;
            foreach (float[] other in boxes)
                if (left < other[2] && right > other[0] && bottom < other[3] && top > other[1]) return false;
            boxes.Add(new[] { left, bottom, right, top });
        }
        return boxes.Count == expected;
    }

    private static void Install()
    {
        ReflectionUtil.FindType("System.Object");
        var resolved = (Dictionary<string, Type>)typeof(ReflectionUtil).GetField("Resolved", Hidden).GetValue(null);
        resolved["UI.InfoPanels.GameSummaryPanel"] = typeof(NativePanel);
        resolved["TMPro.TMP_Text"] = typeof(Label);
        typeof(ReflectionUtil).GetField("_assemblyCount", Hidden).SetValue(null, AppDomain.CurrentDomain.GetAssemblies().Length);
        NetSummaryView.Install();
    }

    internal static void Run(Action<string, bool, string> check)
    {
        ReflectionUtil.FindType("System.Object");
        var resolved = (Dictionary<string, Type>)typeof(ReflectionUtil).GetField("Resolved", Hidden).GetValue(null);
        resolved.TryGetValue("UI.InfoPanels.GameSummaryPanel", out Type previous);
        resolved.TryGetValue("TMPro.TMP_Text", out Type previousText);
        var ending = NetEnding.Export();
        Func<bool> active = NetMenus.SessionActive; Action show = NetMenus.ShowEnding;
        resolved["UI.InfoPanels.GameSummaryPanel"] = typeof(NativePanel);
        resolved["TMPro.TMP_Text"] = typeof(Label);
        typeof(ReflectionUtil).GetField("_assemblyCount", Hidden).SetValue(null, AppDomain.CurrentDomain.GetAssemblies().Length);
        bool online = true; int reports = 0;
        NetMenus.SessionActive = () => online; NetMenus.ShowEnding = () => reports++;
        try
        {
            NetEnding.Current.Result = 2; Install();
            var defeat = new NativePanel();
            Event feedbackClick = defeat.sendFeedbackBtn.onClick, nextClick = defeat.okBtn.onClick;
            defeat.ShowPanel(); defeat.okBtn.onClick.Invoke();
            check("Summary lifecycle: native cover still advances to statistics",
                defeat.NextPanels == 1, "next=" + defeat.NextPanels);
            defeat.sendFeedbackBtn.onClick.Invoke();
            check("Summary lifecycle: feedback keeps its own original action and caption",
                defeat.FeedbackOpened == 1 && reports == 0 && ReferenceEquals(feedbackClick, defeat.sendFeedbackBtn.onClick)
                    && defeat.sendFeedbackBtn.Label.text == "Send feedback", "feedback=" + defeat.FeedbackOpened + " reports=" + reports);
            defeat.okBtn.onClick.Invoke();
            check("Summary lifecycle: a separate native button opens one report without advancing again",
                reports == 1 && defeat.NextPanels == 1 && defeat.okBtn.gameObject.activeSelf
                    && defeat.okBtn.interactable && defeat.okBtn.Label.text == "联机战报", "reports=" + reports + " next=" + defeat.NextPanels);
            check("Summary layout: all four defeat actions fit the real native footer without overlap",
                FitsFooter(defeat, 4), "footer=800x50.025 original action size=185x25");
            NetSummaryView.RemoveAll();
            check("Summary lifecycle: uninstall restores the hidden native next button and its event",
                !defeat.okBtn.gameObject.activeSelf && ReferenceEquals(nextClick, defeat.okBtn.onClick)
                    && defeat.okBtn.Label.text == "Continue to statistics" && Entries() == 0,
                "active=" + defeat.okBtn.gameObject.activeSelf + " entries=" + Entries());
            check("Summary layout: uninstall restores every native action rectangle",
                OriginalGeometry(defeat), "native feedback=-250 next/exit/continue=0 quit=250");

            Install(); reports = 0;
            var zone = new NativePanel(); zone.okBtn.interactable = false;
            Event zoneClick = zone.okBtn.onClick;
            zone.ShowZoneClearedPanel(); zone.ShowNextPanel(); zone.okBtn.onClick.Invoke();
            check("Summary lifecycle: cleared-zone report leaves feedback hidden and migration usable",
                reports == 1 && !zone.sendFeedbackBtn.gameObject.activeSelf && zone.continueBtn.gameObject.activeSelf
                    && zone.okBtn.interactable, "reports=" + reports + " feedbackActive=" + zone.sendFeedbackBtn.gameObject.activeSelf);
            check("Summary layout: report and migration fit the native footer without overlap",
                FitsFooter(zone, 2), "report and continue originally share x=0 y=-25");
            NetSummaryView.RemoveAll();
            check("Summary lifecycle: removal restores original visibility and disabled interaction",
                !zone.okBtn.gameObject.activeSelf && !zone.okBtn.interactable && ReferenceEquals(zoneClick, zone.okBtn.onClick)
                    && !zone.sendFeedbackBtn.gameObject.activeSelf && zone.continueBtn.gameObject.activeSelf,
                "active=" + zone.okBtn.gameObject.activeSelf + " interactable=" + zone.okBtn.interactable);
            check("Summary layout: cleared-zone removal restores all native geometry",
                OriginalGeometry(zone), "original anchors, pivot, position and size restored");

            Install(); NetEnding.Current.Result = 2;
            var leaving = new NativePanel(); leaving.ShowPanel(); leaving.ShowNextPanel();
            int patches = Harmony.CountFor("ifz.modpack.summary-view");
            online = false; NetEnding.ResetTransport(); leaving.sendFeedbackBtn.onClick.Invoke();
            check("Summary lifecycle: leaving a room restores the visible native feedback immediately",
                Entries() == 0 && !leaving.okBtn.gameObject.activeSelf && leaving.FeedbackOpened == 1,
                "entries=" + Entries() + " reportActive=" + leaving.okBtn.gameObject.activeSelf);
            check("Summary layout: leaving restores the entire footer before native feedback is used",
                OriginalGeometry(leaving), "ResetTransport restores all participating rectangles");
            check("Summary lifecycle: session reset keeps the installed native hooks",
                patches > 0 && Harmony.CountFor("ifz.modpack.summary-view") == patches,
                "patches=" + patches + " after=" + Harmony.CountFor("ifz.modpack.summary-view"));
            online = true; reports = 0; NetEnding.Current.Result = 2;
            leaving.ShowPanel(); leaving.okBtn.onClick.Invoke(); leaving.okBtn.onClick.Invoke();
            check("Summary lifecycle: reentering a room binds the report once after the native cover",
                reports == 1 && leaving.NextPanels == 2 && Entries() == 1,
                "reports=" + reports + " next=" + leaving.NextPanels + " entries=" + Entries());
            leaving.ShowNextPanel(); leaving.okBtn.onClick.Invoke();
            check("Summary lifecycle: repeated statistics refresh does not duplicate report listeners",
                reports == 2 && leaving.NextPanels == 3 && Entries() == 1 && FitsFooter(leaving, 4),
                "reports=" + reports + " next=" + leaving.NextPanels);
            NetEnding.Reset();
            check("Summary lifecycle: a new run releases the current report binding",
                NetEnding.Running && Entries() == 0 && !leaving.okBtn.gameObject.activeSelf,
                "running=" + NetEnding.Running + " entries=" + Entries());

            reports = 0;
            var delayed = new NativePanel(); delayed.ShowPanel(); delayed.okBtn.onClick.Invoke();
            NetEnding.ApplyReport(Report(2, 0)); NetEnding.ApplyReport(Report(1, 2));
            bool untouched = Entries() == 0 && !delayed.okBtn.gameObject.activeSelf && OriginalGeometry(delayed);
            NetEnding.ApplyReport(Report(3, 2)); NetEnding.ApplyReport(Report(4, 2));
            Event delayedReport = delayed.okBtn.onClick;
            delayedReport.Invoke();
            check("Summary lifecycle: only an accepted final report activates an already visible statistics page",
                untouched && Entries() == 1 && reports == 1 && delayed.NextPanels == 1 && FitsFooter(delayed, 4),
                "running and stale snapshots preserve the native footer until the final state arrives");
            delayed.ExitToMainMenu(); delayedReport.Invoke();
            check("Summary lifecycle: a pending click after leaving the report cannot open the previous room",
                reports == 1 && Entries() == 0 && OriginalGeometry(delayed), "a released native listener has no owner");
            foreach (string retirement in new[] { "migration", "new room", "hidden" })
            {
                NetEnding.Reset();
                var waiting = new NativePanel(); waiting.ShowZoneClearedPanel(); waiting.okBtn.onClick.Invoke();
                if (retirement == "migration") waiting.continueBtn.onClick.Invoke();
                else if (retirement == "new room") NetEnding.ResetTransport();
                else waiting.Root.SetActive(false);
                NetEnding.ApplyReport(Report(1, 2));
                check("Summary lifecycle: late reports ignore a retired statistics page after " + retirement,
                    Entries() == 0 && !waiting.okBtn.gameObject.activeSelf && OriginalGeometry(waiting),
                    "native controls must not be rebound after the player has moved on");
            }
            NetEnding.Reset();

            NetEnding.Current.Result = 2; reports = 0;
            foreach (string close in new[] { "ExitToMainMenu", "HandleGameQuit", "HandleContinueClicked" })
            {
                var panel = new NativePanel(); panel.ShowPanel(); panel.ShowNextPanel();
                typeof(NativePanel).GetMethod(close).Invoke(panel, null);
                check("Summary lifecycle: " + close + " restores the native action before closing",
                    Entries() == 0 && !panel.okBtn.gameObject.activeSelf
                        && panel.Exits + panel.Quits + panel.Migrations == 1 && OriginalGeometry(panel),
                    "entries=" + Entries() + " active=" + panel.okBtn.gameObject.activeSelf);
            }
            var old = new NativePanel(); old.ShowPanel(); old.ShowNextPanel();
            old.OnDestroy(); UnityEngine.Object.Destroy(old); UnityEngine.Object.Destroy(old.okBtn);
            var fresh = new NativePanel(); fresh.ShowPanel(); fresh.okBtn.onClick.Invoke(); fresh.okBtn.onClick.Invoke();
            check("Summary lifecycle: scene destruction releases old entries before a fresh panel binds",
                Entries() == 1 && reports == 1 && fresh.NextPanels == 1,
                "entries=" + Entries() + " reports=" + reports);
            NetSummaryView.ResetPrefix(fresh);
            var narrow = new NativePanel(); ((UiRect)narrow.Root.transform).sizeDelta = new Vector2(640f, 600f);
            narrow.ShowPanel(); narrow.ShowNextPanel();
            check("Summary layout: a narrower parent contains all four actions without overlap",
                FitsFooter(narrow, 4), "footer width=640");
            NetSummaryView.ResetPrefix(narrow);
            var unusual = new NativePanel();
            var custom = (UiRect)unusual.sendFeedbackBtn.gameObject.transform;
            custom.anchorMin = new Vector2(0.3f, 0.7f); custom.anchorMax = new Vector2(0.7f, 0.7f);
            custom.pivot = new Vector2(0.1f, 0.9f); custom.anchoredPosition = new Vector2(-223f, 17f);
            custom.sizeDelta = new Vector2(77f, 23f);
            unusual.ShowPanel(); unusual.ShowNextPanel(); NetEnding.ResetTransport();
            check("Summary layout: reset preserves nondefault native anchor, pivot, position and size values",
                custom.anchorMin.Equals(new Vector2(0.3f, 0.7f)) && custom.anchorMax.Equals(new Vector2(0.7f, 0.7f))
                    && custom.pivot.Equals(new Vector2(0.1f, 0.9f)) && custom.anchoredPosition.Equals(new Vector2(-223f, 17f))
                    && custom.sizeDelta.Equals(new Vector2(77f, 23f)), "restored original serialized vectors");
        }
        finally
        {
            NetSummaryView.RemoveAll(); NetEnding.Import(ending); NetMenus.SessionActive = active; NetMenus.ShowEnding = show;
            if (previous == null) resolved.Remove("UI.InfoPanels.GameSummaryPanel");
            else resolved["UI.InfoPanels.GameSummaryPanel"] = previous;
            if (previousText == null) resolved.Remove("TMPro.TMP_Text");
            else resolved["TMPro.TMP_Text"] = previousText;
        }
    }
}
