using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using IFZ.ModPack;
using UnityEngine;
using static UiArtAuditRegressionTests;

internal static class FullAuditHistoricalUiScaleRegressionTests
{
    private const BindingFlags Hidden = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
    private static readonly Func<string> Signature = (Func<string>)Delegate.CreateDelegate(
        typeof(Func<string>), typeof(NetMenus).GetMethod("TabSignature", Hidden));

    private sealed class NativeMenu
    {
        private readonly UiRect panelsParent;
        internal NativeMenu(UiRect parent) { panelsParent = parent; }
    }

    private sealed class Sample
    {
        internal long Bytes, Ticks;
        internal int Characters;
        public override string ToString()
        { return "bytes=" + Bytes + " ms=" + (1000d * Ticks / Stopwatch.Frequency).ToString("F3", System.Globalization.CultureInfo.InvariantCulture) + " chars=" + Characters; }
    }

    private static object Get(string name) { return typeof(NetMenus).GetField(name, Hidden).GetValue(null); }
    private static void Set(string name, object value) { typeof(NetMenus).GetField(name, Hidden).SetValue(null, value); }
    private static object Call(string name, params object[] args)
    { return typeof(NetMenus).GetMethods(Hidden).Single(m => m.Name == name && m.GetParameters().Length == args.Length).Invoke(null, args); }
    private static Label Caption(string value)
    { return UiGo.All.Where(go => go.activeInHierarchy).Select(go => go.GetComponent(typeof(Label))).OfType<Label>().FirstOrDefault(label => label.text == value); }

    internal static void Run(Action<string, bool, string> check)
    {
        List<NetPeer> savedPeers = NetPeerRegistry.Snapshot();
        List<string> wars = NetPact.ExportPairs(), alliances = NetPact.ExportAlliances(), offers = NetPact.ExportAllianceOffers();
        var fields = new Dictionary<FieldInfo, object>();
        var arrays = new Dictionary<Array, Array>();
        var oldObjects = UiGo.All.ToArray();
        foreach (Type type in new[] { typeof(NetMenus), typeof(NetView), typeof(NativeMount), typeof(NativeSkin) })
            foreach (FieldInfo field in type.GetFields(Hidden))
                if (!field.IsLiteral && !field.IsInitOnly) fields[field] = field.GetValue(null);
                else if (field.IsInitOnly && field.GetValue(null) is Array array) arrays[array] = (Array)array.Clone();
        try
        {
            NetPact.ImportPairs(new List<string>());
            NetMenus.Hosting = () => true; NetMenus.MySeat = () => "p0";
            NetMenus.SessionActive = () => true; NetMenus.ConnectionPending = () => false;
            Populate(8); Set("_tab", 1); Signature(); Set("_tab", 4); Signature();
            foreach (int tab in new[] { 1, 4 })
            {
                Set("_tab", tab);
                Sample small = Measure(500), large = Measure(5000);
                string detail = "tab=" + tab + " 500: " + small + "; 5000: " + large;
                check("Full audit historical UI: tab " + tab + " signature allocation stays linear across 500 and 5000 seats",
                    large.Bytes < small.Bytes * 15, detail);
                check("Full audit historical UI: tab " + tab + " 5000-seat refresh stays within 32 MiB of managed allocation",
                    large.Bytes < 32L * 1024 * 1024, detail);
            }
            BindRoom();
            foreach (int count in new[] { 500, 5000 }) CheckPages(check, count);
            CheckLiveRefresh(check);
            CheckPermissionsAndIdentity(check);
            CheckSituationScale(check);
        }
        finally
        {
            NetMenus.ResetRoom();
            NetPeerRegistry.ApplyRoster(savedPeers);
            NetPact.ImportPairs(wars); NetPact.ImportAlliances(alliances, offers);
            foreach (var item in fields) item.Key.SetValue(null, item.Value);
            foreach (var item in arrays) Array.Copy(item.Value, item.Key, item.Key.Length);
            UiGo.All.Clear(); UiGo.All.AddRange(oldObjects);
        }
    }

    private static void Populate(int count)
    {
        var peers = new List<NetPeer>(count);
        for (int i = 0; i < count; i++)
            peers.Add(new NetPeer { Owner = "p" + i, Name = "Colony" + i.ToString("D5"),
                Active = i == 0 || i >= count - 7, Key = "historical-ui-" + i });
        NetPeerRegistry.ApplyRoster(peers);
    }

    private static Sample Measure(int count)
    {
        Populate(count);
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        long before = GC.GetAllocatedBytesForCurrentThread();
        long start = Stopwatch.GetTimestamp();
        string value = Signature();
        return new Sample { Bytes = GC.GetAllocatedBytesForCurrentThread() - before,
            Ticks = Stopwatch.GetTimestamp() - start, Characters = value.Length };
    }

    private static void BindRoom()
    {
        NetMenus.ResetRoom();
        NativeMount.Reset();
        typeof(UiArtAuditRegressionTests).GetMethod("Bind", Hidden).Invoke(null, new object[] { typeof(NetMenus) });
        Set("_bound", true); Set("_canvasType", typeof(Canvas)); Set("_menuType", typeof(NativeMenu));
        var native = new UiGo("Historical UI native parent", new[] { typeof(UiRect) });
        ((UiRect)native.transform).sizeDelta = new Vector2(1280, 900);
        NativeMount.Remember(new NativeMenu((UiRect)native.transform));
        NetMenus.StatusLine = () => "Room active"; NetMenus.RoomCode = () => "ABC234";
        NetMenus.Open();
    }

    private static void CheckPages(Action<string, bool, string> check, int count)
    {
        Populate(count);
        NetMenus.Hosting = () => true; NetMenus.MySeat = () => "p0";
        Set("_tab", 1); ((int[])Get("ListPages"))[1] = 0; Call("RebuildPanel");
        var listed = (List<NetPeer>)Call("ListedPeers", false);
        check("Full audit historical UI: " + count + " saved identities retain all seats and put the eight online players first",
            listed.Count == count && listed[0].Owner == "p0" && listed.Take(8).All(peer => peer.Active)
                && listed.Skip(8).All(peer => !peer.Active), "rows=" + listed.Count + " online=" + NetPeerRegistry.ActiveCount);
        ((int[])Get("ListPages"))[1] = (count - 1) / 8; Call("RebuildPanel");
        int visible = UiGo.All.Count(go => go.activeInHierarchy && go.name == "Player identity");
        string last = count == 500 ? "Colony00099" : "Colony00999";
        check("Full audit historical UI: " + count + " saved identities expose the final page through the native player controls",
            visible == (count % 8 == 0 ? 8 : count % 8) && Caption(last) != null
                && Caption("下一页")?.gameObject.transform.parent?.gameObject.GetComponent(typeof(Button)) is Button next && !next.interactable,
            "page=" + ((int[])Get("ListPages"))[1] + " visible=" + visible + " last=" + last);

        string owner = count == 500 ? "p400" : "p4500";
        Set("_tab", 4); Set("_diplomacyOwner", owner); Call("RebuildPanel");
        int oldPage = ((int[])Get("ListPages"))[4];
        NetPeerRegistry.Of("p" + (count - 1)).Active = false;
        NetPeerRegistry.Of(owner).Active = true;
        Call("TickRefresh", 1f);
        check("Full audit historical UI: " + count + " identities keep the selected colony when reconnection moves it across pages",
            (string)Get("_diplomacyOwner") == owner && oldPage > 0 && ((int[])Get("ListPages"))[4] == 0
                && Caption("Colony" + (count == 500 ? "00400" : "04500")) != null,
            "selected=" + Get("_diplomacyOwner") + " oldPage=" + oldPage + " current=" + ((int[])Get("ListPages"))[4]);
    }

    private static void CheckLiveRefresh(Action<string, bool, string> check)
    {
        foreach (int tab in new[] { 0, 1, 4, 6 })
        {
            Set("_tab", tab); Call("RebuildPanel");
            object body = Get("_body");
            for (int i = 0; i < 4; i++) Call("TickRefresh", 1f);
            check("Full audit historical UI: unchanged 5000-seat tab " + tab + " retains its native control tree",
                ReferenceEquals(body, Get("_body")), "four one-second refresh intervals");
        }
        Set("_tab", 1); Call("RebuildPanel");
        object before = Get("_body");
        NetPeerRegistry.Of("p1").Name = "Renamed colony"; Call("TickRefresh", 1f);
        check("Full audit historical UI: a changed saved identity invalidates the player list",
            !ReferenceEquals(before, Get("_body")), "mutable registry entries must remain visible to refresh detection");
    }

    private static void CheckPermissionsAndIdentity(Action<string, bool, string> check)
    {
        NetMenus.RestoreLegacyColony = () => { }; NetMenus.Hosting = () => true;
        Set("_tab", 3); Call("RebuildPanel");
        check("Full audit historical UI: historical colonies keep the host recovery action reachable",
            Caption("交还离线殖民地") != null, "offline colony history is retained at 5000 seats");
        NetMenus.Hosting = () => false; Call("TickRefresh", 1f);
        check("Full audit historical UI: losing the host role removes management and recovery controls",
            (int)Get("_tab") == 0 && Caption("管理") == null && Caption("交还离线殖民地") == null,
            "native navigation must follow the current role");
        NetMenus.IdentityCode = () => "AB12CD34";
        Set("_tab", 0); Call("RebuildPanel");
        check("Full audit historical UI: the guest room shows the current recovery identity code",
            UiGo.All.Where(go => go.activeInHierarchy).Select(go => go.GetComponent(typeof(Label))).OfType<Label>()
                .Any(label => label.text.Contains("AB12CD34")), "host confirmation is tied to the displayed connection identity");
    }

    private static void CheckSituationScale(Action<string, bool, string> check)
    {
        NetMenus.Hosting = () => false; NetMenus.MySeat = () => "p0";
        foreach (int count in new[] { 500, 5000 })
        {
            Populate(count);
            var bases = new List<NetBases.Base>(count);
            for (int i = 0; i < count; i++)
                bases.Add(new NetBases.Base { Owner = "p" + i, X = (i % 20 - 10) * 20, Z = (i % 19 - 9) * 20 });
            NetView.TacticalBoard board = null;
            NetMenus.Situation = () => board = NetView.BuildBoard(null, true, 0, 0, true, 1, 10, bases, "", "p0");
            Set("_tab", 5); Call("RebuildPanel");
            long bytes = GC.GetAllocatedBytesForCurrentThread(), start = Stopwatch.GetTimestamp();
            for (int i = 0; i < 4; i++) Call("TickRefresh", .25f);
            var sample = new Sample { Bytes = GC.GetAllocatedBytesForCurrentThread() - bytes,
                Ticks = Stopwatch.GetTimestamp() - start, Characters = board?.ToString().Length ?? 0 };
            check("Full audit historical UI: " + count + " retained headquarters stay in the tactical board and complete details",
                board != null && board.Summary.Contains("图内 " + count + " ")
                    && board.Footer.Contains("Colony00000") && board.Footer.Contains(count == 500 ? "Colony00499" : "Colony04999")
                    && Caption("详细态势") != null,
                "four 0.25-second refreshes: " + sample);
        }
    }
}
