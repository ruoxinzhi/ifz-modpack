using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace IFZ.ModPack
{
    /// <summary>State styling for mod controls, driven by the game's pointer component.</summary>
    public sealed class NativeButtonState : MonoBehaviour
    {
        private object _host, _button, _image, _label, _normalImage, _normalText, _trigger;
        private NativeSkin.ButtonLook _look;
        private bool _hovered, _pressed, _focused, _selected, _primary;
        private object _pointerTarget, _pressedTarget;
        private int _releasedFrame = -1;
        private float _submitUntil;
        private IList _keyboardEvents;
        private readonly List<object> _keyboardEntries = new List<object>();
        private readonly List<KeyValuePair<FieldInfo, Delegate>> _listeners = new List<KeyValuePair<FieldInfo, Delegate>>();

        public static NativeButtonState Attach(object button, object image, object label,
                                                bool selected = false, bool primary = false)
        {
            return Bind(button, image, label, selected, primary, NativeSkin.ContentButton(null));
        }

        internal static NativeButtonState AttachMenu(object button, object image, object label)
        {
            return Bind(button, image, label, false, false, null);
        }

        internal static NativeButtonState BindLocal(object button, object image, object label, object sourceButton)
        {
            return Bind(button, image, label, false, false, NativeSkin.ContentButton(sourceButton));
        }

        private static NativeButtonState Bind(object button, object image, object label,
                                               bool selected, bool primary, NativeSkin.ButtonLook look)
        {
            object host = NativeSkin.FindMember(button, "gameObject");
            if (!NativeMount.Alive(host)) return null;
            var state = Component(host, typeof(NativeButtonState)) as NativeButtonState;
            if (state == null) state = Add(host, typeof(NativeButtonState)) as NativeButtonState;
            if (state == null) return null;
            state.Initialize(host, button, image, label, selected, primary, look);
            return state;
        }

        public static void SetEnabled(object buttonOrGo, bool enabled)
        {
            NativeButtonState state = Resolve(buttonOrGo);
            if (state == null)
            {
                NativeSkin.Set(buttonOrGo, "interactable", enabled);
                return;
            }
            if (Equals(NativeSkin.FindMember(state._button, "interactable"), enabled)) return;
            NativeSkin.Set(state._button, "interactable", enabled);
            state._hovered = state._pressed = state._focused = false;
            state._submitUntil = 0f;
            state.Refresh();
        }

        public static void SetSelected(object buttonOrGo, bool selected)
        {
            NativeButtonState state = Resolve(buttonOrGo);
            if (state == null || state._selected == selected) return;
            state._selected = selected;
            state.Refresh();
        }

        // A recycled lobby row can change owners while the mouse is held down.
        internal static void SetPointerTarget(object button, object target)
        {
            NativeButtonState state = Resolve(button);
            if (state != null) state._pointerTarget = target;
        }

        internal static object TakePointerTarget(object button)
        {
            NativeButtonState state = Resolve(button);
            if (state == null) return null;
            object target = state._releasedFrame == Time.frameCount ? state._pressedTarget : null;
            state._pressedTarget = null;
            return target;
        }

        private static NativeButtonState Resolve(object buttonOrGo)
        {
            object host = NativeSkin.FindMember(buttonOrGo, "gameObject") ?? buttonOrGo;
            return NativeMount.Alive(host) ? Component(host, typeof(NativeButtonState)) as NativeButtonState : null;
        }

        private void Initialize(object host, object button, object image, object label, bool selected, bool primary,
                                NativeSkin.ButtonLook look)
        {
            bool first = _button == null;
            bool rebound = first || !ReferenceEquals(_image, image) || !ReferenceEquals(_label, label) || !ReferenceEquals(_look, look);
            _host = host; _button = button; _image = image; _label = label;
            _selected = selected; _primary = primary;
            if (rebound)
            {
                _look = look;
                _look?.Bind(image, label);
                _normalImage = NativeSkin.FindMember(image, "color");
                _normalText = NativeSkin.FindMember(label, "color");
            }
            if (first)
            {
                Type triggerType = ReflectionUtil.FindType("UITools.EventTriggerComponent");
                _trigger = triggerType == null ? null : Component(host, triggerType) ?? Add(host, triggerType);
                Listen("OnPointerEnterAction", nameof(PointerEnter));
                Listen("OnPointerExitAction", nameof(PointerExit));
                Listen("OnPointerDownAction", nameof(PointerDown));
                Listen("OnPointerUpAction", nameof(PointerUp));
                ListenToKeyboard();
                // This component writes absolute native colors, not multiplicative ColorBlock tints.
                if (_listeners.Count == 4) NativeSkin.SetEnum(button, "transition", "None");
                Type audio = ReflectionUtil.FindType("Audio.StaticAudioButtonPlayer");
                if (audio != null && Component(host, audio) == null &&
                    ReferenceEquals(button, NativeSkin.ComponentOf(host, "UnityEngine.UI.Button"))) Add(host, audio);
            }
            Refresh();
        }

        private void Listen(string fieldName, string methodName)
        {
            if (_trigger == null) return;
            FieldInfo field = _trigger.GetType().GetField(fieldName, BindingFlags.Public | BindingFlags.Instance);
            if (field == null || !typeof(Delegate).IsAssignableFrom(field.FieldType)) return;
            MethodInfo method = GetType().GetMethod(methodName, BindingFlags.NonPublic | BindingFlags.Instance);
            Delegate listener = Delegate.CreateDelegate(field.FieldType, this, method);
            field.SetValue(_trigger, Delegate.Combine(field.GetValue(_trigger) as Delegate, listener));
            _listeners.Add(new KeyValuePair<FieldInfo, Delegate>(field, listener));
        }

        private void ListenToKeyboard()
        {
            Type type = ReflectionUtil.FindType("UnityEngine.EventSystems.EventTrigger");
            object trigger = type == null ? null : Component(_host, type) ?? Add(_host, type);
            _keyboardEvents = NativeSkin.FindMember(trigger, "triggers") as IList;
            if (_keyboardEvents == null) return;
            Type entryType = _keyboardEvents.GetType().GetGenericArguments()[0];
            AddKeyboard(entryType, "Select", nameof(Focus));
            AddKeyboard(entryType, "Deselect", nameof(Unfocus));
            AddKeyboard(entryType, "Submit", nameof(Submit));
        }

        private void AddKeyboard(Type entryType, string eventName, string methodName)
        {
            object entry = Activator.CreateInstance(entryType);
            FieldInfo id = entryType.GetField("eventID");
            if (id == null || !id.FieldType.IsEnum) return;
            id.SetValue(entry, Enum.Parse(id.FieldType, eventName));
            object callback = NativeSkin.FindMember(entry, "callback");
            MethodInfo add = callback == null ? null : callback.GetType().GetMethod("AddListener");
            if (add == null) return;
            MethodInfo method = GetType().GetMethod(methodName, BindingFlags.NonPublic | BindingFlags.Instance);
            Delegate action = Delegate.CreateDelegate(add.GetParameters()[0].ParameterType, this, method);
            add.Invoke(callback, new object[] { action });
            _keyboardEvents.Add(entry); _keyboardEntries.Add(entry);
        }

        public void Refresh()
        {
            if (!NativeMount.Alive(_host) || _button == null) return;
            bool enabled = !Equals(NativeSkin.FindMember(_button, "interactable"), false);
            NativeSkin.ApplyButtonState(_image, _label, _normalImage, _normalText,
                enabled, _hovered || _focused, _pressed || _submitUntil > 0f, _selected, _primary, _look);
        }

        private bool CanHighlight()
        {
            return NativeMount.Alive(_host) && !Equals(NativeSkin.FindMember(_host, "activeInHierarchy"), false)
                && !Equals(NativeSkin.FindMember(_button, "interactable"), false);
        }

        private void PointerEnter(object unused) { if (!CanHighlight()) return; _hovered = true; Refresh(); }
        private void PointerExit(object unused) { _hovered = _pressed = false; Refresh(); }
        private void PointerDown(object unused)
        {
            _pressedTarget = null; _releasedFrame = -1;
            if (!CanHighlight()) return;
            _pressedTarget = _pointerTarget; _pressed = true; Refresh();
        }
        private void PointerUp(object unused) { _releasedFrame = Time.frameCount; _pressed = false; Refresh(); }
        private void Focus(object unused) { if (!CanHighlight()) return; _focused = true; Refresh(); }
        private void Unfocus(object unused) { _focused = false; _submitUntil = 0f; Refresh(); }
        private void Submit(object unused) { if (!CanHighlight()) return; _submitUntil = Time.unscaledTime + .1f; Refresh(); }
        private void Update()
        {
            if (_submitUntil <= 0f || Time.unscaledTime < _submitUntil) return;
            _submitUntil = 0f; Refresh();
        }
        private void OnDisable() { _hovered = _pressed = _focused = false; _submitUntil = 0f; Refresh(); }
        private void OnEnable() { Refresh(); }

        private void OnDestroy()
        {
            if (NativeMount.Alive(_trigger))
                foreach (KeyValuePair<FieldInfo, Delegate> listener in _listeners)
                    listener.Key.SetValue(_trigger, Delegate.Remove(listener.Key.GetValue(_trigger) as Delegate, listener.Value));
            _listeners.Clear();
            if (_keyboardEvents != null)
                foreach (object entry in _keyboardEntries) _keyboardEvents.Remove(entry);
            _keyboardEntries.Clear(); _keyboardEvents = null;
            _look = null;
            _pressedTarget = _pointerTarget = null;
            _host = _button = _image = _label = _normalImage = _normalText = _trigger = null;
        }

        private static object Component(object host, Type type)
        {
            MethodInfo get = host.GetType().GetMethod("GetComponent", new[] { typeof(Type) });
            return get == null ? null : get.Invoke(host, new object[] { type });
        }

        private static object Add(object host, Type type)
        {
            MethodInfo add = host.GetType().GetMethod("AddComponent", new[] { typeof(Type) });
            return add == null ? null : add.Invoke(host, new object[] { type });
        }
    }
}
