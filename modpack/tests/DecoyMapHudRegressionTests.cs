using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using IFZ.ModPack;
using UnityEngine;
using static UiArtAuditRegressionTests;

internal static class DecoyMapHudRegressionTests
{
    private const BindingFlags Static = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

    // GameCamera.Active is a field. UnityCamera is a property on its base class.
    private class MapCameraBase
    {
        public Lens UnityCamera { get; } = new Lens();
    }
    private sealed class MapCamera : MapCameraBase
    {
        public static MapCamera Active;
    }
    private sealed class Lens
    {
        public bool isActiveAndEnabled { get; set; } = true;
        public Vector3 Viewport = new Vector3(.25f, .5f, 1f);
        public Vector3 LastSite;
        public Vector3 WorldToViewportPoint(Vector3 point) { LastSite = point; return Viewport; }
    }
    private sealed class Transmission
    {
        public UiGo radioButton;
        public Label dialogueCloudText = new Label { font = new object() };
    }

    private static void Set(Type type, string field, object value)
    { type.GetField(field, Static).SetValue(null, value); }

    private static UiRect BindHud(Transmission transmission)
    {
        var types = (Dictionary<string, Type>)typeof(ReflectionUtil).GetField("Resolved", Static).GetValue(null);
        types["UnityEngine.GameObject"] = typeof(UiGo);
        types["UnityEngine.RectTransform"] = typeof(UiRect);
        types["UnityEngine.Transform"] = typeof(UiTransform);
        types["UnityEngine.Canvas"] = typeof(Canvas);
        types["UnityEngine.UI.Image"] = typeof(Image);
        types["UnityEngine.UI.LayoutElement"] = typeof(NativeGameplayModuleRegressionTests.Element);
        types["TMPro.TextMeshProUGUI"] = typeof(Label);
        types["Cameras.GameCamera"] = typeof(MapCamera);
        types["TransmissionSystem.UI.TransmissionCanvas"] = typeof(Transmission);
        Set(typeof(ReflectionUtil), "_assemblyCount", AppDomain.CurrentDomain.GetAssemblies().Length);
        UiRect hud = NativeSurface(1200f, 800f);
        transmission.radioButton = new UiGo("Radio", new[] { typeof(UiRect) });
        transmission.radioButton.transform.parent = hud;
        var cache = (Dictionary<Type, object>)typeof(GameBridge).GetField("Resolved", Static).GetValue(null);
        var cacheAt = (Dictionary<Type, float>)typeof(GameBridge).GetField("ResolvedAt", Static).GetValue(null);
        cache[typeof(Transmission)] = transmission;
        cacheAt[typeof(Transmission)] = Time.unscaledTime;
        return hud;
    }

    private static Label Visible(UiRect hud)
    {
        var labels = hud.gameObject.GetComponentsInChildren(typeof(Label), false).OfType<Label>()
            .Where(label => label.text.Contains("诱饵")).ToList();
        return labels.Count == 1 ? labels[0] : null;
    }

    private static bool At(Label label, float x, float y)
    {
        if (label == null) return false;
        Vector3 center = label.gameObject.transform.position;
        return Math.Abs(center.x - x) < 1f && center.y > y && center.y - y < 90f;
    }

    private sealed class Seat : IDisposable
    {
        private readonly string _owner;
        private readonly ConnectionJourneyRegressionTests.Link _link = new ConnectionJourneyRegressionTests.Link();
        private readonly NetSession _session = new NetSession(NetRole.Host, "decoy-map") { Diagnostic = true };
        public Seat(string owner, bool ready = true)
        {
            _owner = owner;
            _session.HostOn(_link, 0);
            typeof(NetSession).GetField("_phase", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(_session, NetPhase.Active);
            _session.OnWorldReady = delegate { };
            if (ready) Ready();
            NetRoom.Add(owner, _session);
            _link.Sent.Clear();
        }
        public void Ready() { typeof(NetSession).GetProperty("WorldSynchronized").SetValue(_session, true); }
        public void Poll() { NetGameplay.Send(_session, _owner, false); }
        public void Force() { NetGameplay.Send(_session, _owner, true); }
        public void Clear() { _link.Sent.Clear(); }
        public int Count { get { return _link.Sent.Count(m => m.Type == NetMsg.GameplayState); } }
        public bool Shows(bool expected)
        {
            var message = _link.Sent.LastOrDefault(m => m.Type == NetMsg.GameplayState);
            if (message == null) return false;
            try
            {
                Set(typeof(NetPatches), "_hosting", false);
                Set(typeof(NetPatches), "_guestReadySent", true);
                Set(typeof(NetPatches), "_mySeat", _owner);
                return NetGameplay.Apply(message.Payload)
                    && GameplayWorldMarkers.Current.Exists(m => m.Kind == GameplayPresentation.DecoyMarker) == expected;
            }
            finally
            {
                Set(typeof(NetPatches), "_hosting", true);
                Set(typeof(NetPatches), "_guestReadySent", false);
                Set(typeof(NetPatches), "_mySeat", "p0");
            }
        }
        public void Dispose() { _session.Dispose(); }
    }

    private sealed class Detector { public bool DetectionEnabled { get; set; } }

    private static void RecipientDelivery(Action<string, bool, string> check)
    {
        using (new NativeUiRectificationRegressionTests.Scope(typeof(NetVision), typeof(NetPatches),
            typeof(NetRoom), typeof(DecoyControl), typeof(Time)))
        {
            var wars = NetPact.ExportPairs();
            var allies = NetPact.ExportAlliances();
            var offers = NetPact.ExportAllianceOffers();
            NetRoom.Reset();
            Set(typeof(NetPatches), "_hosting", true);
            Set(typeof(NetPatches), "_guestReadySent", false);
            Set(typeof(NetPatches), "_mySeat", "p0");
            Set(typeof(NetVision), "_observer", (Func<string>)(() => "p0"));
            Set(typeof(NetVision), "_active", (Func<bool>)(() => true));
            Set(typeof(NetVision), "_hosting", (Func<bool>)(() => true));
            foreach (string name in new[] { "SensorCells", "MaxSensorRadius" })
                ((System.Collections.IDictionary)typeof(NetVision).GetField(name, Static).GetValue(null)).Clear();
            NetPact.ImportPairs(new List<string> { "p0|p1", "p1|p3" });
            NetPact.ImportAlliances(new List<string> { "p1|p2" }, null);
            var cfg = new ModPackConfig { Decoy = new DecoySection { AmmoPerHour = 0f, DurationHours = 2f } };
            GameplayPresentation.Apply(cfg);
            DecoyControl.Reset();
            var site = new Vector3(14f, 0f, -71f);
            var eye = new Detector();
            Type type = typeof(NetVision).GetNestedType("Sensor", BindingFlags.NonPublic);
            object sensor = Activator.CreateInstance(type);
            type.GetField("Eye").SetValue(sensor, new WeakReference(eye));
            type.GetField("Source").SetValue(sensor, new WeakReference(eye));
            typeof(NetVision).GetMethod("IndexSensor", Static).Invoke(null, new object[] { sensor, "p3", site, 50f });
            try
            {
                using (var owner = new Seat("p1"))
                using (var ally = new Seat("p2"))
                using (var enemy = new Seat("p3"))
                using (var loading = new Seat("p4", false))
                {
                    owner.Poll(); ally.Poll(); enemy.Poll(); loading.Poll();
                    owner.Clear(); ally.Clear(); enemy.Clear();
                    var squad = new Gameplay.Units.Group { Id = "decoy-wire-squad" };
                    string result = DecoyControl.TryStartAt(squad, site, "p1", cfg.Decoy, 1f, 0f);
                    GameplayPresentation.Tick(.01f);
                    bool hiddenFromHost = !GameplayWorldMarkers.Current.Exists(m => m.Kind == GameplayPresentation.DecoyMarker);
                    check("Decoy sync: activation reaches the owner and ally on the first frame, not an unseen opponent",
                        result == null && owner.Count == 1 && owner.Shows(true) && ally.Count == 1 && ally.Shows(true)
                        && enemy.Count == 0 && hiddenFromHost && NetPact.CanFight("p1", "p3"),
                        "owner=" + owner.Count + " ally=" + ally.Count + " enemy=" + enemy.Count + " hiddenFromHost=" + hiddenFromHost);
                    bool held = loading.Count == 0;
                    loading.Ready(); loading.Poll();
                    check("Decoy sync: a loading link does not consume the initial poll or receive a hidden pin",
                        held && loading.Count == 1 && loading.Shows(false), "held=" + held + " ready=" + loading.Count);
                    for (int i = 1; i <= 20; i++)
                    {
                        Time.unscaledTime += .01f;
                        DecoyControl.Tick(cfg.Decoy, 1f + i * .01f, true, amount => true);
                        GameplayPresentation.Tick(.01f);
                        owner.Poll(); ally.Poll(); enemy.Poll();
                    }
                    check("Decoy sync: countdown updates alone cannot bypass the ordinary per-seat poll limit",
                        owner.Count == 1 && ally.Count == 1 && enemy.Count == 0,
                        "owner=" + owner.Count + " ally=" + ally.Count + " enemy=" + enemy.Count);
                    eye.DetectionEnabled = true; enemy.Poll();
                    bool revealed = enemy.Count == 1 && enemy.Shows(true);
                    eye.DetectionEnabled = false; enemy.Poll();
                    check("Decoy sync: entering and losing sight reveals and retracts the pin within the same poll interval",
                        revealed && enemy.Count == 2 && enemy.Shows(false) && owner.Count == 1 && ally.Count == 1,
                        "revealed=" + revealed + " enemy=" + enemy.Count);
                    using (var reconnect = new Seat("p1"))
                    {
                        reconnect.Poll();
                        check("Decoy sync: replacing a connection on the same seat sends the current pin immediately",
                            reconnect.Count == 1 && reconnect.Shows(true), "reconnect=" + reconnect.Count);
                        DecoyControl.Tick(cfg.Decoy, 2f + 2f * GameBridge.HourSeconds, true, amount => true);
                        GameplayPresentation.Tick(.01f);
                        check("Decoy sync: expiry clears only previously visible pins without waiting for the slow poll",
                            !DecoyControl.Active && reconnect.Count == 2 && reconnect.Shows(false)
                            && ally.Count == 2 && ally.Shows(false) && owner.Count == 1 && enemy.Count == 2,
                            "owner=" + owner.Count + " reconnect=" + reconnect.Count + " ally=" + ally.Count + " enemy=" + enemy.Count);
                        DecoyControl.Reset();
                        result = DecoyControl.TryStartAt(squad, site, "p1", cfg.Decoy, 1f, 0f);
                        reconnect.Force(); GameplayPresentation.Tick(.01f);
                        bool activated = result == null && reconnect.Count == 3 && reconnect.Shows(true)
                            && ally.Count == 3 && ally.Shows(true);
                        DecoyControl.Stop("手动取消", 1f, cfg.Decoy);
                        reconnect.Force(); GameplayPresentation.Tick(.01f);
                        check("Decoy sync: command replies and the frame update deliver only one activation or cancellation per recipient",
                            activated && reconnect.Count == 4 && reconnect.Shows(false) && ally.Count == 4 && ally.Shows(false)
                            && enemy.Count == 2 && loading.Count == 1,
                            "activated=" + activated + " reconnect=" + reconnect.Count + " ally=" + ally.Count + " enemy=" + enemy.Count);
                    }
                }
            }
            finally
            {
                NetPact.ImportPairs(wars); NetPact.ImportAlliances(allies, offers);
                GameplayPresentation.RemoveAll(); DecoyControl.Reset();
                GC.KeepAlive(eye);
            }
        }
    }

    public static void Run(Action<string, bool, string> check)
    {
        using (new NativeUiRectificationRegressionTests.Scope(typeof(ReflectionUtil), typeof(GameBridge),
            typeof(NativeSkin), typeof(NetPatches), typeof(UiGo), typeof(DecoyControl), typeof(Time)))
        {
            var squad = new Gameplay.Units.Group { Id = "decoy-map-squad", StubPos = Vector3.zero };
            var site = new Vector3(110f, 4f, -80f);
            var config = new ModPackConfig { Decoy = new DecoySection { AmmoPerHour = 0f, DurationHours = 2f } };
            Set(typeof(NetPatches), "_hosting", true);
            Set(typeof(NetPatches), "_guestReadySent", false);
            Set(typeof(NetPatches), "_guestRecovery", false);
            Set(typeof(NetPatches), "_session", null);
            Set(typeof(NetPatches), "_mySeat", "p0");
            GameplayPresentation.Apply(config);
            DecoyControl.Reset();
            MapCamera.Active = new MapCamera();
            Lens lens = MapCamera.Active.UnityCamera;
            var transmission = new Transmission();
            UiRect hud = BindHud(transmission);
            try
            {
                string refusal = DecoyControl.TryStartAt(squad, site, "p1", config.Decoy, 1f, 0f);
                GameplayPresentation.Tick(.1f);
                Label label = Visible(hud);
                check("Decoy HUD: a live decoy is legible over its fixed deployment point without blocking map clicks",
                    refusal == null && At(label, 300f, 400f) && lens.LastSite.x == 110f && lens.LastSite.z == -80f
                    && !label.raycastTarget && label.text.Contains("2") && label.fontSize >= 14f
                    && hud.gameObject.GetComponentsInChildren(typeof(Image), false).OfType<Image>().All(i => !i.raycastTarget),
                    "label=" + (label?.text ?? "missing") + " refusal=" + refusal);

                DecoyProgress saved = DecoyControl.Capture(1f);
                DecoyControl.Tick(config.Decoy, 1f + GameBridge.HourSeconds, true, amount => true);
                lens.Viewport = new Vector3(.75f, .25f, 1f);
                GameplayPresentation.Tick(.1f);
                check("Decoy HUD: moving the camera repositions one existing label and refreshes remaining game time",
                    At(label, 900f, 200f) && ReferenceEquals(label, Visible(hud)) && label.text.Contains("1"),
                    "label=" + (label?.text ?? "missing"));
                lens.Viewport = new Vector3(.5f, .5f, -1f);
                GameplayPresentation.Tick(.1f);
                bool behind = Visible(hud) == null;
                lens.Viewport = new Vector3(1.1f, .5f, 1f);
                GameplayPresentation.Tick(.1f);
                bool outside = Visible(hud) == null;
                lens.Viewport = new Vector3(.5f, .5f, 1f);
                lens.isActiveAndEnabled = false;
                GameplayPresentation.Tick(.1f);
                bool switched = Visible(hud) == null;
                lens.isActiveAndEnabled = true;
                GameplayPresentation.Tick(.1f);
                check("Decoy HUD: suppresses off-screen and inactive camera projections and returns on the city map",
                    behind && outside && switched && At(Visible(hud), 600f, 400f), "projection visibility");

                lens.Viewport = new Vector3(.99f, .99f, 1f);
                hud.sizeDelta = new Vector2(960f, 540f);
                GameplayPresentation.Tick(.1f);
                var corners = new Vector3[4];
                (Visible(hud)?.gameObject.transform as UiRect)?.GetWorldCorners(corners);
                check("Decoy HUD: the countdown stays inside a resized canvas near its top right corner",
                    corners[0].x > 800f && corners[0].y > 450f && corners[2].x <= 960f && corners[2].y <= 540f,
                    "top right=" + corners[2].x + "," + corners[2].y);
                lens.Viewport = new Vector3(.5f, .5f, 1f);
                hud.sizeDelta = new Vector2(1200f, 800f);

                DecoyControl.Tick(config.Decoy, 1f + 2f * GameBridge.HourSeconds, true, amount => true);
                GameplayPresentation.Tick(.1f);
                bool expired = !DecoyControl.Active && Visible(hud) == null && label != null && !label.gameObject.activeInHierarchy;
                DecoyControl.Reset();
                DecoyControl.Restore(saved, squad, 1f);
                GameplayPresentation.Tick(.1f);
                Label restored = Visible(hud);
                check("Decoy HUD: expiry retires the pin and restoring saved progress remounts it",
                    expired && At(restored, 600f, 400f) && !ReferenceEquals(restored, label), "expired=" + expired);
                NetGameplay.Disconnect();
                check("Decoy HUD: closing the host's network room preserves its authoritative map marker",
                    restored != null && ReferenceEquals(restored, Visible(hud)), "label missing after host disconnect");

                NetMessage active = NetGameplay.Encode("p1");
                DecoyControl.Stop("手动取消", 1f, config.Decoy);
                GameplayPresentation.Tick(.1f);
                NetMessage stopped = NetGameplay.Encode("p1");
                bool cancelled = Visible(hud) == null && restored != null && !restored.gameObject.activeInHierarchy;
                Set(typeof(NetPatches), "_hosting", false);
                Set(typeof(NetPatches), "_mySeat", "p1");
                Set(typeof(NetPatches), "_guestReadySent", true);
                bool applied = NetGameplay.Apply(active.Payload);
                GameplayPresentation.Tick(.1f);
                bool joined = At(Visible(hud), 600f, 400f);
                lens.Viewport = new Vector3(.25f, .5f, 1f);
                GameplayPresentation.Tick(.1f);
                bool followed = At(Visible(hud), 300f, 400f);
                check("Decoy HUD: the guest projects host state and follows its own camera between packets",
                    cancelled && applied && joined && followed && !DecoyControl.Active,
                    "cancelled=" + cancelled + " applied=" + applied + " joined=" + joined + " followed=" + followed);
                UiRect previous = hud;
                hud = BindHud(transmission);
                GameplayPresentation.Tick(.1f);
                check("Decoy HUD: rebuilding the native radio canvas remounts the pin even without a message toolbar",
                    At(Visible(hud), 300f, 400f) && Visible(previous) == null,
                    "previous=" + (Visible(previous) != null) + " replacement=" + (Visible(hud) != null));
                previous = hud;
                hud = NativeSurface(960f, 540f);
                transmission.radioButton.transform.parent = hud;
                Time.unscaledTime += .11f;
                GameplayPresentation.Tick(.1f);
                check("Decoy HUD: reparenting the same radio moves its pin off the previous live canvas",
                    At(Visible(hud), 240f, 270f) && Visible(previous) == null,
                    "previous=" + (Visible(previous) != null) + " replacement=" + (Visible(hud) != null));
                bool removed = NetGameplay.Apply(stopped.Payload) && Visible(hud) == null;
                NetGameplay.Apply(active.Payload);
                GameplayPresentation.Tick(.1f);
                Label remote = Visible(hud);
                NetGameplay.Disconnect();
                check("Decoy HUD: cancellation and disconnect remove the remote pin immediately",
                    removed && remote != null && !remote.gameObject.activeInHierarchy && Visible(hud) == null,
                    "remote cancellation=" + removed);
                NetGameplay.Apply(active.Payload);
                GameplayPresentation.Tick(.1f);
                Label beforeExit = Visible(hud);
                // NetPatches.Leave clears guest readiness before ResetRoomTransient disconnects gameplay.
                Set(typeof(NetPatches), "_guestReadySent", false);
                NetGameplay.Disconnect();
                check("Decoy HUD: voluntary leave clears the remote pin even after guest readiness resets",
                    beforeExit != null && !beforeExit.gameObject.activeInHierarchy && Visible(hud) == null
                    && !GameplayWorldMarkers.Current.Exists(m => m.Kind == GameplayPresentation.DecoyMarker),
                    "before=" + (beforeExit != null) + " remaining=" + GameplayWorldMarkers.Current.Count);
            }
            finally
            {
                GameplayPresentation.RemoveAll();
                DecoyControl.Reset();
                MapCamera.Active = null;
            }
        }
        RecipientDelivery(check);
    }
}
