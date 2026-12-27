using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using IFZ.ModPack;
using UnityEngine;
using static UiArtAuditRegressionTests;

internal static class NativeMessageEntryRegressionTests
{
    private const BindingFlags Hidden = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private sealed class Transmission
    {
        public UiGo gameObject, radioButton;
        public UiTransform transform { get { return gameObject.transform; } }
        public Label dialogueCloudText;
        public Raycaster graphicRaycaster;
        public bool _isDialogueCloudShowing;
        public Animation TransmissionPanelAnimator = new Animation();
    }
    private sealed class Animation { public bool PanelState; }
    private sealed class Raycaster { public bool enabled = true; }
    private sealed class FocusSystem
    {
        public static FocusSystem current { get; set; } = new FocusSystem();
        public UiGo currentSelectedGameObject { get; private set; }
        public void SetSelectedGameObject(UiGo selected) { currentSelectedGameObject = selected; }
    }
    private static Type _entry;
    private static void Call(string name, params object[] args) { _entry.GetMethod(name, Hidden).Invoke(null, args); }
    private static void Set(string name, object value) { _entry.GetField(name, Hidden).SetValue(null, value); }
    private static Button ButtonNamed(string text)
    {
        foreach (UiGo go in UiGo.All.Where(go => go.activeInHierarchy))
        {
            var button = go.GetComponent(typeof(Button)) as Button;
            if (button == null) continue;
            if (go.GetComponentsInChildren(typeof(Label), true).Cast<Label>().Any(label => label.text == text)) return button;
        }
        return null;
    }
    public static void Run(Action<string, bool, string> check)
    {
        _entry = typeof(DecisionPanel).Assembly.GetType("IFZ.ModPack.NativeMessageEntry");
        check("Native message entry: unread messages have a visible gameplay HUD entry", _entry != null,
            "Esc and clock hover do not provide a persistent message affordance");
        if (_entry == null) return;
        var menuFields = typeof(NetMenus).GetFields(Hidden).Where(field => !field.IsLiteral && !field.IsInitOnly)
            .ToDictionary(field => field, field => field.GetValue(null));
        var entryFields = typeof(NativeMessageEntry).GetFields(Hidden)
            .Where(field => !field.IsLiteral && !field.IsInitOnly)
            .ToDictionary(field => field, field => field.GetValue(null));
        var menuLists = typeof(NetMenus).GetFields(Hidden).Where(field => field.IsInitOnly).Select(field => field.GetValue(null))
            .OfType<IList>().ToDictionary(list => list, list => list.Cast<object>().ToArray());
        var menuMaps = typeof(NetMenus).GetFields(Hidden).Where(field => field.IsInitOnly).Select(field => field.GetValue(null))
            .OfType<IDictionary>().ToDictionary(map => map, map => map.Cast<DictionaryEntry>().ToArray());
        using (new NativeUiRectificationRegressionTests.Scope(typeof(ReflectionUtil), typeof(GameBridge), typeof(DecisionPanel), typeof(ModPackRunner), typeof(FocusSystem)))
        {
            bool wasStarted = ZenjectExtensions.Installers.GameInitializer.IsGameStarted;
            float time = Time.unscaledTime;
            try
            {
                NetMenus.ResetRoom();
                typeof(NativeMessageEntry).GetField("OpenMessagesInGame", Hidden).SetValue(null, null);
                typeof(NativeMessageEntry).GetField("OpenChatInGame", Hidden).SetValue(null, null);
                typeof(NativeMessageEntry).GetField("OpenColony", Hidden).SetValue(null, null);
                ZenjectExtensions.Installers.GameInitializer.IsGameStarted = true;
                Type runner = typeof(ModPackRunner);
                object gameField = runner.GetField("_gameStartedField", Hidden).GetValue(null);
                runner.GetField("_gameStartedField", Hidden).SetValue(null, typeof(ZenjectExtensions.Installers.GameInitializer).GetField("IsGameStarted"));
                var native = new UiGo("TransmissionCanvas", new[] { typeof(UiRect) });
                ((UiRect)native.transform).sizeDelta = new Vector2(1920, 1080);
                var radio = new UiGo("RadioButton", new[] { typeof(UiRect) }); radio.transform.parent = native.transform;
                var anchor = (UiRect)radio.transform;
                anchor.anchorMin = anchor.anchorMax = new Vector2(1, 0); anchor.pivot = new Vector2(1, 0);
                anchor.sizeDelta = new Vector2(160, 60); anchor.anchoredPosition = new Vector2(-185, 10);
                var transmission = new Transmission { gameObject = native, radioButton = radio, dialogueCloudText = new Label(), graphicRaycaster = new Raycaster() };
                var textInput = new UiGo("Native text input", new[] { typeof(UiRect) });
                FocusSystem.current = new FocusSystem();
                FocusSystem.current.SetSelectedGameObject(textInput);
                var types = (Dictionary<string, Type>)typeof(ReflectionUtil).GetField("Resolved", Hidden).GetValue(null);
                void Register()
                {
                    types["TransmissionSystem.UI.TransmissionCanvas"] = typeof(Transmission);
                    types["UnityEngine.GameObject"] = typeof(UiGo); types["UnityEngine.RectTransform"] = typeof(UiRect);
                    types["UnityEngine.UI.Image"] = typeof(Image); types["UnityEngine.UI.Button"] = typeof(Button);
                    types["TMPro.TextMeshProUGUI"] = typeof(Label);
                    types["UnityEngine.EventSystems.EventSystem"] = typeof(FocusSystem);
                    types["UnityEngine.UI.VerticalLayoutGroup"] = typeof(NativeGameplayModuleRegressionTests.Layout);
                    types["UnityEngine.UI.HorizontalLayoutGroup"] = typeof(NativeGameplayModuleRegressionTests.Layout);
                    types["UnityEngine.UI.LayoutElement"] = typeof(NativeGameplayModuleRegressionTests.Element);
                    typeof(ReflectionUtil).GetField("_assemblyCount", Hidden).SetValue(null, AppDomain.CurrentDomain.GetAssemblies().Length);
                    var cache = (Dictionary<Type, object>)typeof(GameBridge).GetField("Resolved", Hidden).GetValue(null);
                    var cacheAt = (Dictionary<Type, float>)typeof(GameBridge).GetField("ResolvedAt", Hidden).GetValue(null);
                    cache[typeof(Transmission)] = transmission; cacheAt[typeof(Transmission)] = Time.unscaledTime;
                }
                Register(); Call("Apply");
                int unread = 3, messages = 0, chat = 0, colonies = 0;
                bool inRoom = true;
                Set("Unread", (Func<int>)(() => unread)); Set("OpenMessages", (Action)(() => messages++)); Set("OpenChat", (Action)(() => chat++));
                Set("InRoom", (Func<bool>)(() => inRoom)); Set("OpenColony", (Action)(() => colonies++));
                Register(); Call("Tick");
                var root = UiGo.All.FirstOrDefault(go => go.activeInHierarchy && go.name == "IFZ.ModPack.Messages");
                var rect = root?.transform as UiRect;
                check("Native message entry: message and chat controls share the real native transmission canvas",
                    root != null && ReferenceEquals(rect.parent, native.transform) && root.GetComponent(typeof(Canvas)) == null
                        && ButtonNamed("消息 3") != null && ButtonNamed("聊天") != null,
                    "no independent overlay canvas or keyboard shortcut is created");
                check("Native message entry: the new toolbar sits beside the native radio without overlap",
                    rect != null && rect.anchoredPosition.x + rect.sizeDelta.x * (1 - rect.pivot.x) <= -353
                        && rect.anchoredPosition.y >= 10 && rect.sizeDelta.y == 32,
                    "radio spans x[-345,-185] and y[10,70] in its own logical canvas");
                ButtonNamed("消息 3")?.onClick.Invoke(); ButtonNamed("聊天")?.onClick.Invoke();
                check("Native message entry: only explicit clicks open messages or chat", messages == 1 && chat == 1, "callbacks are command-only");
                Call("ShowNotice", "贸易提案", "玩家甲发来了新货单");
                Register(); Time.unscaledTime += 1; Call("Tick");
                bool summary = UiGo.All.Select(go => go.GetComponent(typeof(Label)) as Label).Any(label => label?.text.Contains("新货单") == true);
                check("Native message entry: important notices remain visible as a clickable one-line summary", summary
                    && UiGo.All.Where(go => go.activeInHierarchy && go.GetComponent(typeof(Button)) != null).Count() >= 3,
                    "arrival does not open a blocking popup or steal text input");
                check("Native message entry: binding and notice updates preserve another native input's focus",
                    ReferenceEquals(FocusSystem.current.currentSelectedGameObject, textInput), "an incoming message cannot take over typing");

                Set("Unread", (Func<int>)NetMenus.UnreadCount);
                NetMenus.ReceiveMessage("Old room", "Old cargo.", "notice", "");
                Call("ShowNotice", "Old room", "Old cargo.");
                Register(); Time.unscaledTime += 1; Call("Tick");
                Button roomMessage = ButtonNamed("消息 1");
                Button roomSummary = ButtonNamed("Old room：Old cargo.");
                Button roomChat = ButtonNamed("聊天");
                NetMenus.ResetRoom();
                inRoom = false;
                roomChat?.onClick.Invoke();
                Register(); Time.unscaledTime += 1; Call("Tick");
                check("Native message entry: a room reset clears its transient HUD notice while gameplay stays loaded",
                    NetMenus.MessageCount() == 0 && ButtonNamed("消息 0") != null && rect.sizeDelta.y == 32
                        && roomSummary != null && !roomSummary.gameObject.activeInHierarchy
                        && !UiGo.All.Where(go => go.activeInHierarchy).Select(go => go.GetComponent(typeof(Label)) as Label)
                            .Any(label => label?.text.Contains("Old cargo.") == true),
                    "resetting room history must also retire the old room's visible one-line notification");
                ButtonNamed("基地管理")?.onClick.Invoke();
                check("Native message entry: leaving a room switches to colony management without dispatching a stale chat click",
                    chat == 1 && colonies == 1 && ReferenceEquals(roomChat, ButtonNamed("基地管理")),
                    "single player has no room chat and keeps the same native button");
                int afterReset = messages;
                roomSummary?.onClick.Invoke();
                Call("ShowNotice", "新消息", "本局通知");
                Register(); Time.unscaledTime += 1; Call("Tick");
                ButtonNamed("新消息：本局通知")?.onClick.Invoke();
                check("Native message entry: a room reset retains the same native controls and their current click callbacks",
                    ReferenceEquals(roomMessage, ButtonNamed("消息 0")) && ReferenceEquals(roomSummary, ButtonNamed("新消息：本局通知"))
                        && rect.sizeDelta.y == 68
                        && ReferenceEquals(root, UiGo.All.FirstOrDefault(go => go.activeInHierarchy && go.name == "IFZ.ModPack.Messages"))
                        && messages == afterReset + 1 && ReferenceEquals(FocusSystem.current.currentSelectedGameObject, textInput),
                    "session cleanup removes transient text without rebuilding the scene entry or stealing focus");
                inRoom = true;
                Set("Unread", (Func<int>)(() => unread));
                Register(); Time.unscaledTime += 1; Call("Tick");
                native.SetActive(false);
                int before = messages;
                ButtonNamed("消息 3")?.onClick.Invoke();
                check("Native message entry: native HUD hiding also hides and disables the added entry", !root.activeInHierarchy && messages == before,
                    "pause menus and native visibility retain ownership");
                native.SetActive(true); unread = 4; Register(); Time.unscaledTime += 1; Call("Tick");
                check("Native message entry: returning to gameplay refreshes unread state", ButtonNamed("消息 4") != null, "state changes without rebuilding native controls");
                var oldMessage = ButtonNamed("消息 4");
                FocusSystem.current.SetSelectedGameObject(oldMessage?.gameObject);
                transmission.graphicRaycaster.enabled = false;
                oldMessage?.onClick.Invoke();
                Register(); Time.unscaledTime += 1; Call("Tick");
                check("Native message entry: native input blocking hides the toolbar and releases only its own focus",
                    messages == before && !root.activeSelf && FocusSystem.current.currentSelectedGameObject == null,
                    "a disabled native raycaster must not leave an invisible selected message control");
                transmission.graphicRaycaster.enabled = true;
                FocusSystem.current.SetSelectedGameObject(textInput);
                Register(); Time.unscaledTime += 1; Call("Tick");
                check("Native message entry: native interaction recovery retains the existing controls without stealing focus",
                    ReferenceEquals(ButtonNamed("消息 4"), oldMessage) && ReferenceEquals(FocusSystem.current.currentSelectedGameObject, textInput),
                    "visibility changes do not replace native keyboard selection");
                transmission.TransmissionPanelAnimator.PanelState = true;
                oldMessage?.onClick.Invoke();
                Register(); Time.unscaledTime += 1; Call("Tick");
                check("Native message entry: an active native transmission owns input over the added HUD",
                    messages == before && !root.activeSelf, "a pending dialogue cannot be interrupted by an old callback");
                transmission.TransmissionPanelAnimator.PanelState = false;
                transmission._isDialogueCloudShowing = true;
                Register(); Time.unscaledTime += 1; Call("Tick");
                check("Native message entry: the radio dialogue cloud retains its space while playing",
                    !root.activeSelf, "the dialogue cloud can be visible after closing the full transmission panel");
                transmission._isDialogueCloudShowing = false;
                anchor.anchoredPosition = new Vector2(-205, 12);
                Register(); Time.unscaledTime += 1; Call("Tick");
                check("Native message entry: native radio relocation updates the same logical HUD anchor",
                    root.activeSelf && rect.anchoredPosition.x == -373 && rect.anchoredPosition.y == 12,
                    "the radio's current layout remains the coordinate source after a scale or aspect-ratio change");
                anchor.anchorMin = new Vector2(.6f, 0); anchor.anchorMax = new Vector2(1, 0); anchor.pivot = new Vector2(.25f, 0);
                Register(); Time.unscaledTime += 1; Call("Tick");
                float radioLeft = 1920 * .7f - 205 - 928 * .25f;
                float toolbarRight = 1920 * rect.anchorMin.x + rect.anchoredPosition.x;
                check("Native message entry: the toolbar keeps a fixed logical width when the native radio uses stretch anchors",
                    root.activeSelf && Math.Abs(rect.rect.width - 220) < .01f && Math.Abs(rect.anchorMin.x - .7f) < .001f
                        && rect.anchorMin.x == rect.anchorMax.x && Math.Abs(toolbarRight - (radioLeft - 8)) < .01f,
                    "the resolved anchor point and radio edge determine the sibling placement");
                anchor.anchorMin = anchor.anchorMax = anchor.pivot = new Vector2(0, 0);
                anchor.anchoredPosition = new Vector2(10, 12);
                Register(); Time.unscaledTime += 1; Call("Tick");
                check("Native message entry: a left-aligned radio places the toolbar on the available side",
                    root.activeSelf && rect.pivot.x == 0 && rect.anchoredPosition.x == 178 && ReferenceEquals(roomChat, ButtonNamed("聊天")),
                    "neither the chat command nor the message entry disappears on realignment");
                ZenjectExtensions.Installers.GameInitializer.IsGameStarted = false;
                Register(); Time.unscaledTime += 1; Call("Tick");
                check("Native message entry: leaving gameplay retires the scene entry", !root.activeSelf, "old scene callbacks cannot reopen the UI");
                oldMessage?.onClick.Invoke();
                check("Native message entry: an unloaded entry cannot reopen a stale scene", messages == before, "retired callbacks no longer own input");
                Call("RemoveAll");
                runner.GetField("_gameStartedField", Hidden).SetValue(null, gameField);
            }
            finally
            {
                Call("RemoveAll"); Time.unscaledTime = time; ZenjectExtensions.Installers.GameInitializer.IsGameStarted = wasStarted; UiGo.All.Clear();
                foreach (var pair in menuFields) pair.Key.SetValue(null, pair.Value);
                foreach (var pair in menuLists)
                    if (pair.Key.IsFixedSize) for (int i = 0; i < pair.Value.Length; i++) pair.Key[i] = pair.Value[i];
                    else { pair.Key.Clear(); foreach (object value in pair.Value) pair.Key.Add(value); }
                foreach (var pair in menuMaps) { pair.Key.Clear(); foreach (DictionaryEntry value in pair.Value) pair.Key.Add(value.Key, value.Value); }
                foreach (var pair in entryFields) pair.Key.SetValue(null, pair.Value);
            }
        }
    }
}
