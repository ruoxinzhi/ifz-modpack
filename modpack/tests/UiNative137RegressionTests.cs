using System;
using System.Collections.Generic;
using System.Reflection;
using IFZ.ModPack;
using UnityEngine;

internal static class UiNative137RegressionTests
{
    private const BindingFlags Hidden = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

    private sealed class Transmission
    {
        public UiArtAuditRegressionTests.UiGo gameObject;
        public UiArtAuditRegressionTests.UiGo radioButton;
        public UiArtAuditRegressionTests.Label dialogueCloudText;
        public Raycaster graphicRaycaster = new Raycaster();
        public Animation TransmissionPanelAnimator = new Animation();
    }

    private sealed class Raycaster { public bool enabled = true; }
    private sealed class Animation { public bool PanelState; }
    private static void Set(string name, object value)
    { typeof(NativeMessageEntry).GetField(name, Hidden).SetValue(null, value); }

    private static object Get(string name)
    { return typeof(NativeMessageEntry).GetField(name, Hidden).GetValue(null); }

    private static object Call(string name, params object[] args)
    { return typeof(NativeMessageEntry).GetMethod(name, Hidden).Invoke(null, args); }

    public static void Run(Action<string, bool, string> check)
    {
        using (new NativeUiRectificationRegressionTests.Scope(
            typeof(NativeMessageEntry), typeof(DecisionPanel),
            typeof(ReflectionUtil), typeof(ModPackRunner), typeof(ZenjectExtensions.Installers.GameInitializer),
            typeof(ZenjectExtensions.Installers.ScenesManager)))
        {
            var resolved = (Dictionary<string, Type>)typeof(ReflectionUtil).GetField("Resolved", Hidden).GetValue(null);
            UiArtAuditRegressionTests.UiGo[] oldObjects = UiArtAuditRegressionTests.UiGo.All.ToArray();
            bool wasStarted = ZenjectExtensions.Installers.GameInitializer.IsGameStarted;
            bool wasSwitching = ZenjectExtensions.Installers.ScenesManager.IsSceneSwitching;
            float oldTime = Time.unscaledTime;
            try
            {
                resolved["UnityEngine.GameObject"] = typeof(UiArtAuditRegressionTests.UiGo);
                resolved["ZenjectExtensions.Installers.GameInitializer"] = typeof(ZenjectExtensions.Installers.GameInitializer);
                resolved["ZenjectExtensions.Installers.ScenesManager"] = typeof(ZenjectExtensions.Installers.ScenesManager);
                typeof(ReflectionUtil).GetField("_assemblyCount", Hidden)
                    .SetValue(null, AppDomain.CurrentDomain.GetAssemblies().Length);
                ZenjectExtensions.Installers.GameInitializer.IsGameStarted = true;
                ZenjectExtensions.Installers.ScenesManager.IsSceneSwitching = false;
                Time.unscaledTime = 70f;
                DecisionPanel.Reset();
                typeof(DecisionPanel).GetField("_popup", Hidden).SetValue(null, null);
                Set("_applied", true);
                var native = new UiArtAuditRegressionTests.UiGo("Transmission", new[] { typeof(UiArtAuditRegressionTests.UiRect) });
                var radio = new UiArtAuditRegressionTests.UiGo("Radio", new[] { typeof(UiArtAuditRegressionTests.UiRect) });
                radio.transform.parent = native.transform;
                var messages = new UiArtAuditRegressionTests.UiGo("Messages", new[] { typeof(UiArtAuditRegressionTests.UiRect) });
                messages.transform.parent = native.transform;
                var flowType = typeof(NativeMessageEntry).Assembly.GetType("IFZ.ModPack.NativeGameplayUi+Flow");
                object flow = Activator.CreateInstance(flowType, true);
                SetFlow(flow, messages);
                Set("_transmission", new Transmission
                {
                    gameObject = native,
                    radioButton = radio,
                    dialogueCloudText = new UiArtAuditRegressionTests.Label()
                });
                Set("_radio", radio);
                Set("_flow", flow);
                int opens = 0;
                Set("OpenMessages", (Action)(() => opens++));
                Set("OpenChat", (Action)(() => opens++));
                Call("ShowNotice", "贸易提案", "等待你的确认。");
                string notice = (string)Get("_noticeTitle");
                float noticeUntil = (float)Get("_noticeUntil");

                bool ready = (bool)Call("Interactable");
                ZenjectExtensions.Installers.ScenesManager.IsSceneSwitching = true;
                bool interactable = (bool)Call("Interactable");
                Call("Open", false);
                check("UI native lifecycle: scene transition cannot consume a notice through a stale radio click",
                    ready && !interactable && opens == 0 && (string)Get("_noticeTitle") == notice
                        && (float)Get("_noticeUntil") == noticeUntil,
                    "ready=" + ready + " switching=" + ZenjectExtensions.Installers.ScenesManager.IsSceneSwitching
                        + " interactable=" + interactable + " opens=" + opens
                        + " notice=" + Get("_noticeTitle"));
            }
            finally
            {
                DecisionPanel.Reset();
                Set("_applied", false);
                Set("_flow", null); Set("_transmission", null); Set("_radio", null);
                Set("OpenMessages", null); Set("OpenChat", null);
                ZenjectExtensions.Installers.GameInitializer.IsGameStarted = wasStarted;
                ZenjectExtensions.Installers.ScenesManager.IsSceneSwitching = wasSwitching;
                Time.unscaledTime = oldTime;
                UiArtAuditRegressionTests.UiGo.All.Clear();
                UiArtAuditRegressionTests.UiGo.All.AddRange(oldObjects);
            }
        }
    }

    private static void SetFlow(object flow, object root)
    { flow.GetType().GetField("Root", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public).SetValue(flow, root); }
}
