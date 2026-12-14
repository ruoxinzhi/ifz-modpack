using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using IFZ.ModPack;

internal static class NativeButtonStateRegressionTests
{
    private const BindingFlags Hidden = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
    internal struct Tint
    {
        public float r, g, b, a;
        public Tint(float red, float green, float blue, float alpha) { r = red; g = green; b = blue; a = alpha; }
    }
    internal sealed class Border { public float x = 3, y = 3, z = 3, w = 3; }
    internal sealed class Sprite : UnityEngine.Object { public Border border = new Border(); }
    internal sealed class Rect { public float width = 180, height = 40; }
    internal sealed class Transform
    {
        public Go gameObject; public Transform parent; public Rect rect = new Rect();
        public Transform background;
        public Transform Find(string path) { return path == "BackgroundMenuPanel" ? background : null; }
        public object GetComponent(Type type) { return gameObject.GetComponent(type); }
    }
    internal sealed class Go : UnityEngine.Object
    {
        private readonly Dictionary<Type, object> _parts = new Dictionary<Type, object>();
        public Transform transform; public bool activeInHierarchy = true;
        public Go() { transform = new Transform { gameObject = this }; }
        public object AddComponent(Type type)
        {
            object value = Activator.CreateInstance(type);
            if (value is Part part) part.gameObject = this;
            _parts[type] = value; return value;
        }
        public object GetComponent(Type type) { object value; return _parts.TryGetValue(type, out value) ? value : null; }
    }
    internal class Part { public Go gameObject; }
    internal enum ImageKind { Simple, Sliced }
    internal sealed class Image : Part
    {
        public object sprite; public Tint color = White; public bool raycastTarget; public ImageKind type { get; set; }
        public Transform rectTransform { get { return gameObject == null ? null : gameObject.transform; } }
    }
    internal sealed class Label : Part
    {
        public object font; public object fontSharedMaterial; public Tint color = White;
    }
    internal sealed class ClickEvent { public int Calls; public void Invoke() { Calls++; } }
    internal enum Transition { None, ColorTint }
    internal struct Colors { public Tint normalColor, highlightedColor, pressedColor, disabledColor; public float colorMultiplier; }
    internal sealed class Button : Part
    {
        public object targetGraphic; public bool interactable = true;
        public Transition transition { get; set; } = Transition.ColorTint;
        public Colors colors = new Colors { pressedColor = new Tint(.7f, .7f, .7f, 1) };
        public ClickEvent onClick = new ClickEvent();
    }
    internal sealed class Pointer { }
    internal sealed class Trigger : Part
    {
        public Action<Pointer> OnPointerEnterAction, OnPointerExitAction, OnPointerDownAction, OnPointerUpAction;
    }
    internal enum EventKind { Select, Deselect, Submit }
    internal sealed class UnityTrigger : Part
    {
        internal sealed class Callback
        {
            public Action<Pointer> Listener;
            public void AddListener(Action<Pointer> action) { Listener += action; }
        }
        internal sealed class Entry { public EventKind eventID; public Callback callback = new Callback(); }
        public List<Entry> triggers { get; } = new List<Entry>();
        public void Emit(EventKind kind) { foreach (Entry entry in triggers) if (entry.eventID == kind) entry.callback.Listener?.Invoke(new Pointer()); }
    }
    internal sealed class MenuButton : Part
    {
        public Label buttonText; public Button Button; public bool Active = true;
        public Tint _initColor = NormalBackground, _initTextColor = NormalText;
        public Tint activeColor = NormalText, deactiveColor = DisabledText;
        public Tint highlightColor = HighlightBackground, highlightTextColor = White;
    }
    internal sealed class Menu { public MenuButton settingsBtn; public object _decisionPopupController, _bugReportWindow, _loadWindow; }
    internal sealed class EditField
    {
        public Image targetGraphic; public Label textComponent = new Label(), placeholder = new Label();
        public string text; public int characterLimit, caretWidth; public object onValueChanged = new object();
    }
    private static readonly Tint White = new Tint(1, 1, 1, 1);
    private static readonly Tint NormalText = new Tint(.70f, .70f, .70f, 1);
    private static readonly Tint DisabledText = new Tint(.29f, .29f, .29f, 1);
    private static readonly Tint NormalBackground = new Tint(.12f, .14f, .16f, 1);
    private static readonly Tint HighlightBackground = new Tint(.38f, .41f, .45f, 1);

    public static void Run(Action<string, bool, string> check)
    {
        var saved = typeof(NativeSkin).GetFields(Hidden).Where(f => !f.IsInitOnly && !f.IsLiteral)
            .ToDictionary(f => f, f => f.GetValue(null));
        var types = (Dictionary<string, Type>)typeof(ReflectionUtil).GetField("Resolved", Hidden).GetValue(null);
        var oldTypes = new Dictionary<string, Type>(types);
        object count = typeof(ReflectionUtil).GetField("_assemblyCount", Hidden).GetValue(null);
        float oldTime = UnityEngine.Time.unscaledTime;
        try
        {
            // NativeSkin logs through Thread; load it before installing aliases that
            // ReflectionUtil invalidates when the runtime discovers another assembly.
            GC.KeepAlive(System.Threading.Thread.CurrentThread.ManagedThreadId);
            types["UnityEngine.UI.Image"] = typeof(Image);
            types["UITools.EventTriggerComponent"] = typeof(Trigger);
            types["UnityEngine.EventSystems.EventTrigger"] = typeof(UnityTrigger);
            typeof(ReflectionUtil).GetField("_assemblyCount", Hidden).SetValue(null, AppDomain.CurrentDomain.GetAssemblies().Length);
            Capture(check);
            NativePalette(check);
            States(check);
        }
        finally
        {
            foreach (var field in saved) field.Key.SetValue(null, field.Value);
            types.Clear(); foreach (var pair in oldTypes) types[pair.Key] = pair.Value;
            typeof(ReflectionUtil).GetField("_assemblyCount", Hidden).SetValue(null, count);
            UnityEngine.Time.unscaledTime = oldTime;
        }
    }

    private static void NativePalette(Action<string, bool, string> check)
    {
        Menu menu = Source(out Sprite panel, out object material);
        ((Image)menu.settingsBtn.Button.targetGraphic).sprite = null;
        var native = new Button { targetGraphic = new Image(), colors = new Colors {
            normalColor = new Tint(.184f, .235f, .243f, 1f), highlightedColor = HighlightBackground,
            pressedColor = NormalText, disabledColor = DisabledText, colorMultiplier = 1f } };
        var template = new { button = native, label = new Label { font = new object(), fontSharedMaterial = material } };
        menu._decisionPopupController = new { decisionPopupWindow = new { buttonPrefab = template } };
        var field = new EditField { targetGraphic = new Image { sprite = new Sprite(), color = HighlightBackground },
            text = "Native draft", characterLimit = 90, caretWidth = 3,
            textComponent = new Label { font = new object(), fontSharedMaterial = new object(), color = NormalText } };
        menu._bugReportWindow = new { titleInputField = field };
        var load = new Go(); var background = new Go();
        load.transform.background = background.transform;
        var window = (Image)background.AddComponent(typeof(Image)); window.sprite = new Sprite();
        menu._loadWindow = load;
        NativeSkin.Capture(menu);
        var panelImage = (Image)new Go().AddComponent(typeof(Image));
        check("Native skin: the load window background takes priority over the menu column",
            NativeSkin.SkinPanelImage(panelImage) && ReferenceEquals(panelImage.sprite, window.sprite)
            && panelImage.type == ImageKind.Sliced, "the load window supplies the nine-sliced border");
        var go = new Go(); var image = (Image)go.AddComponent(typeof(Image));
        var label = (Label)go.AddComponent(typeof(Label)); var button = (Button)go.AddComponent(typeof(Button));
        button.targetGraphic = image;
        bool styled = NativeSkin.SkinButtonImage(image);
        NativeButtonState.AttachMenu(button, image, label);
        menu.settingsBtn._initColor = White;
        NativeSkin.Ensure(menu);
        NativeSkin.SkinButtonImage(image);
        check("Native skin: a flat menu image retains the initialized tint across repeated opens",
            styled && !NativeSkin.HasButtonSprite && Same(image.color, NormalBackground) && image.raycastTarget,
            "no sprite is the standard native settings button, not a reason to sample again");
        image.sprite = panel;
        NativeButtonState.Attach(button, image, label);
        var trigger = (Trigger)go.GetComponent(typeof(Trigger));
        bool normal = Same(image.color, native.colors.normalColor) && image.sprite == null && ReferenceEquals(label.font, template.label.font);
        trigger.OnPointerEnterAction(new Pointer()); bool hover = Same(image.color, native.colors.highlightedColor);
        trigger.OnPointerDownAction(new Pointer()); bool pressed = Same(image.color, native.colors.pressedColor);
        NativeButtonState.SetEnabled(button, false);
        check("Native skin: dialog buttons use the complete native tint states without copying commands",
            normal && hover && pressed && Same(image.color, native.colors.disabledColor) && native.interactable && native.onClick.Calls == 0,
            "a white prefab image relies on the native ColorBlock");
        NativeButtonState.SetEnabled(button, true);
        var local = new Button { targetGraphic = new Image(), colors = new Colors { normalColor = NormalText, colorMultiplier = 1f } };
        NativeButtonState.BindLocal(button, image, label, local);
        bool flat = Same(image.color, NormalText);
        ((Image)local.targetGraphic).sprite = new Sprite { border = new Border { x = 0, y = 0, z = 0, w = 0 } };
        NativeButtonState.BindLocal(button, image, label, local);
        check("Native skin: local answer buttons accept flat tints and exclude command icons",
            flat && image.sprite == null && Same(image.color, native.colors.normalColor), "icons cannot stretch over a label");
        var edit = new EditField { text = "Room name", characterLimit = 18, targetGraphic = image };
        object listeners = edit.onValueChanged;
        NativeSkin.SkinInputImage(image); NativeSkin.StyleInput(edit);
        check("Native skin: native input graphics, font and caret never import the source draft or listeners",
            ReferenceEquals(image.sprite, field.targetGraphic.sprite) && !ReferenceEquals(image.sprite, panel)
            && Same(image.color, HighlightBackground) && ReferenceEquals(edit.textComponent.font, field.textComponent.font)
            && ReferenceEquals(edit.textComponent.fontSharedMaterial, field.textComponent.fontSharedMaterial)
            && edit.caretWidth == 3 && edit.characterLimit == 18 && edit.text == "Room name" && field.text == "Native draft"
            && ReferenceEquals(listeners, edit.onValueChanged), "both fields keep their own limits and callbacks");
    }

    private static Menu Source(out Sprite panel, out object material)
    {
        var parent = new Go(); var parentImage = (Image)parent.AddComponent(typeof(Image));
        panel = new Sprite(); parentImage.sprite = panel; parentImage.color = NormalBackground;
        var go = new Go(); go.transform.parent = parent.transform;
        var image = (Image)go.AddComponent(typeof(Image)); image.sprite = new Sprite(); image.color = HighlightBackground;
        var label = (Label)go.AddComponent(typeof(Label)); label.font = new UnityEngine.Object();
        material = label.fontSharedMaterial = new UnityEngine.Object(); label.color = White;
        var button = (Button)go.AddComponent(typeof(Button)); button.targetGraphic = image;
        return new Menu { settingsBtn = new MenuButton { gameObject = go, buttonText = label, Button = button } };
    }

    private static void Capture(Action<string, bool, string> check)
    {
        NativeSkin.Reset();
        Sprite firstPanel; object material; Menu first = Source(out firstPanel, out material);
        NativeSkin.Capture(first);
        var target = new Image(); var text = new Label();
        NativeSkin.SkinButtonImage(target); NativeSkin.SkinTextColor(text);
        check("Native button skin: capturing a hovered source retains its initialized normal colors",
            Same(target.color, NormalBackground) && Same(text.color, NormalText),
            "live hover tints must not become the permanent palette");
        NativeSkin.SkinPanelImage(target);
        check("Native button skin: a bordered button is not mistaken for its parent panel",
            ReferenceEquals(target.sprite, firstPanel), "capture starts at the parent container");
        NativeSkin.SkinLabel(text);
        check("Native button skin: the borrowed font retains its native shared material",
            ReferenceEquals(text.fontSharedMaterial, material), "font asset and SDF material are one style sample");

        Sprite secondPanel; object nextMaterial; Menu second = Source(out secondPanel, out nextMaterial);
        NativeSkin.Ensure(second); NativeSkin.SkinPanelImage(target);
        bool changedPanel = ReferenceEquals(target.sprite, secondPanel);
        NativeSkin.SkinInputImage(target);
        check("Native button skin: a new live source replaces its previous panel and input skins",
            changedPanel && ReferenceEquals(target.sprite, secondPanel), "old assets can remain alive across menu transitions");

        second.settingsBtn.Active = false; second.settingsBtn._initColor = default(Tint);
        second.settingsBtn._initTextColor = default(Tint);
        ((Image)second.settingsBtn.Button.targetGraphic).color = NormalBackground;
        second.settingsBtn.buttonText.color = NormalText;
        NativeSkin.Reset(); NativeSkin.Capture(second); NativeSkin.SkinButtonImage(target); NativeSkin.SkinTextColor(text);
        check("Native button skin: capture before native Awake does not adopt uninitialized zero colors",
            Same(target.color, NormalBackground) && Same(text.color, NormalText), "initialized samples are preferred only after Active is set");
    }

    private static void States(Action<string, bool, string> check)
    {
        Sprite panel; object material; NativeSkin.Capture(Source(out panel, out material));
        Type stateType = typeof(NativeSkin).Assembly.GetType("IFZ.ModPack.NativeButtonState");
        check("Native button state: a shared native-state adapter is available", stateType != null,
            "both title and room controls must use the same state machinery");
        if (stateType == null) return;
        var go = new Go(); var image = (Image)go.AddComponent(typeof(Image));
        var label = (Label)go.AddComponent(typeof(Label)); var button = (Button)go.AddComponent(typeof(Button));
        button.targetGraphic = image;
        object state = Invoke(stateType, "Attach", button, image, label, false, false);
        var trigger = go.GetComponent(typeof(Trigger)) as Trigger;
        check("Native button state: native pointer callbacks drive one background transition owner",
            state != null && trigger != null && button.transition == Transition.None,
            "the default ColorBlock must not multiply the borrowed absolute palette");
        if (trigger == null) return;
        check("Native button state: resting text and background use stable source colors",
            Same(label.color, NormalText) && Same(image.color, NormalBackground), "normal state");
        var keyboard = go.GetComponent(typeof(UnityTrigger)) as UnityTrigger;
        check("Native button state: keyboard selection has its own native event route", keyboard != null,
            "disabling ColorBlock cannot remove keyboard focus feedback");
        keyboard?.Emit(EventKind.Select);
        check("Native button state: keyboard focus highlights the same native color pair",
            Same(label.color, White) && Same(image.color, HighlightBackground), "selection must be visible without moving the mouse");
        keyboard?.Emit(EventKind.Submit);
        check("Native button state: keyboard submit gives pressed feedback without submitting twice",
            image.color.r < HighlightBackground.r && button.onClick.Calls == 0, "native Button remains the only command route");
        UnityEngine.Time.unscaledTime += 1f;
        stateType.GetMethod("Update", BindingFlags.NonPublic | BindingFlags.Instance)?.Invoke(state, null);
        check("Native button state: keyboard pressed feedback expires back to visible focus",
            Same(image.color, HighlightBackground), "submit cannot leave a pressed button behind");
        keyboard?.Emit(EventKind.Deselect);
        check("Native button state: keyboard deselection restores normal colors",
            Same(label.color, NormalText) && Same(image.color, NormalBackground), "focus does not remain after navigation");
        trigger.OnPointerEnterAction?.Invoke(new Pointer());
        check("Native button state: hover changes text and background together",
            Same(label.color, White) && Same(image.color, HighlightBackground), "native highlight pair");
        trigger.OnPointerDownAction?.Invoke(new Pointer());
        float pressed = image.color.r;
        check("Native button state: pressing provides distinct feedback without firing the click",
            pressed < HighlightBackground.r && pressed > 0 && button.onClick.Calls == 0, "state adapter is presentation only");
        trigger.OnPointerUpAction?.Invoke(new Pointer());
        check("Native button state: pointer release restores hovered feedback",
            Same(image.color, HighlightBackground), "pressed is transient");
        Invoke(stateType, "SetEnabled", button, false);
        trigger.OnPointerEnterAction?.Invoke(new Pointer()); trigger.OnPointerDownAction?.Invoke(new Pointer());
        check("Native button state: disabled controls dim their caption and cannot highlight",
            !button.interactable && Same(label.color, DisabledText) && image.color.r < NormalBackground.r,
            "unavailable joins, sends and pagination remain visibly unavailable");
        Invoke(stateType, "SetEnabled", go, true);
        check("Native button state: re-enabling restores normal text without stale hover",
            button.interactable && Same(label.color, NormalText) && Same(image.color, NormalBackground), "enabled change clears pointer state");
        Invoke(stateType, "SetSelected", go, true);
        Tint selected = label.color;
        trigger.OnPointerEnterAction?.Invoke(new Pointer()); trigger.OnPointerExitAction?.Invoke(new Pointer());
        check("Native button state: selected navigation stays selected after the pointer leaves",
            !Same(selected, NormalText) && Same(label.color, selected) && button.interactable,
            "selection is independent from disabled state");
        Invoke(stateType, "SetSelected", button, false);
        trigger.OnPointerEnterAction?.Invoke(new Pointer()); trigger.OnPointerDownAction?.Invoke(new Pointer());
        stateType.GetMethod("OnDisable", BindingFlags.NonPublic | BindingFlags.Instance).Invoke(state, null);
        stateType.GetMethod("OnEnable", BindingFlags.NonPublic | BindingFlags.Instance).Invoke(state, null);
        check("Native button state: hiding and reopening clears hovered and pressed colors",
            Same(label.color, NormalText) && Same(image.color, NormalBackground), "no sticky native highlight");
        object again = Invoke(stateType, "Attach", button, image, label, false, false);
        check("Native button state: attaching twice reuses the adapter and one pointer callback",
            ReferenceEquals(state, again) && trigger.OnPointerEnterAction.GetInvocationList().Length == 1,
            "rebuilds cannot accumulate duplicate event routes");
        button.onClick.Invoke();
        check("Native button state: presentation leaves the original click route intact",
            button.onClick.Calls == 1, "pointer state callbacks never submit an action");
        Invoke(stateType, "Attach", button, image, label, false, true);
        Tint primary = label.color;
        Invoke(stateType, "SetEnabled", button, false);
        bool primaryDimmed = Same(label.color, DisabledText);
        Invoke(stateType, "SetEnabled", button, true);
        check("Native button state: an unavailable primary action loses its accent and recovers it when enabled",
            primaryDimmed && Same(label.color, primary) && !Same(primary, NormalText),
            "full-room join and pending-send captions cannot look like live primary actions");
        int foreignCalls = 0;
        Action<Pointer> foreign = unused => foreignCalls++;
        trigger.OnPointerEnterAction += foreign;
        if (keyboard != null)
        {
            var entry = new UnityTrigger.Entry { eventID = EventKind.Select };
            entry.callback.AddListener(foreign); keyboard.triggers.Add(entry);
        }
        stateType.GetMethod("OnDestroy", BindingFlags.NonPublic | BindingFlags.Instance).Invoke(state, null);
        trigger.OnPointerEnterAction?.Invoke(new Pointer()); keyboard?.Emit(EventKind.Select);
        check("Native button state: destruction removes only its own pointer and focus routes",
            foreignCalls == 2 && trigger.OnPointerEnterAction.GetInvocationList().Length == 1
                && keyboard != null && keyboard.triggers.Count == 1,
            "unrelated handlers survive without retaining the disposed adapter");
    }

    private static object Invoke(Type type, string method, params object[] args)
    { return type.GetMethods(Hidden).Single(m => m.Name == method && m.GetParameters().Length == args.Length).Invoke(null, args); }
    private static bool Same(Tint a, Tint b)
    { return Math.Abs(a.r - b.r) < .001f && Math.Abs(a.g - b.g) < .001f && Math.Abs(a.b - b.b) < .001f && Math.Abs(a.a - b.a) < .001f; }
}
