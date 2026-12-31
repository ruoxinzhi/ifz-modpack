using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace IFZ.ModPack
{
    internal static class NativeGameplayPlacement
    {
        private const string HarmonyId = "ifz.modpack.gameplay-placement";
        private static readonly Harmony Harmony = new Harmony(HarmonyId);
        private static object _target;
        private static byte _action;
        private static int _primaryHooks, _secondaryHooks;
        private static int _hookFailures;
        private static string _hookProblem;
        private static int _escapeConsumedFrame = -1;
        private static bool _installed;
        private static Func<bool> _contextCurrent;
        private static Action _changed;

        internal static Func<object, bool> CanControl;
        internal static Func<object, bool> HasActiveDecoyFor;
        internal static Func<bool> CanSubmit;
        internal static Func<Vector3> WorldMousePosition;
        internal static Func<bool> PointerOverUi;
        internal static Func<object, bool> IsWorldCursor;
        internal static Action<object, byte, Vector3> Submit;
        internal static Action<object> CancelDecoy;

        internal static bool Active { get { return _target != null; } }
        internal static object Target { get { return _target; } }
        internal static byte Action { get { return _action; } }
        internal static bool InputAvailable { get { return _installed && _primaryHooks > 0 && _secondaryHooks > 0; } }
        internal static string HookProblem { get { return _hookProblem; } }
        internal static bool EscapeConsumedThisFrame { get { return _escapeConsumedFrame == Time.frameCount; } }

        internal static string PromptFor(object target)
        {
            if (!Active || !ReferenceEquals(_target, target)) return null;
            return _action == 0 ? "选点中：点击地图放置诱饵；右键取消。"
                : "选点中：点击地图布雷；右键取消。";
        }

        internal static int Apply()
        {
            RemoveHooks();
            Type cursorBase = ReflectionUtil.FindType("GameInput.GameCursor");
            if (cursorBase == null)
                cursorBase = ReflectionUtil.FindType("GameInput.DefaultGameCursor");
            if (cursorBase == null)
            {
                FailHooks("地图放置输入未就绪：找不到原生地图光标。", "gameplay placement input: GameCursor and DefaultGameCursor types missing");
                return 0;
            }

            // Release can be handled by the base implementation or a cursor-specific override.
            PatchDeclared(cursorBase, "OnReleasedPrimary", "PrimaryPrefix");
            PatchDeclared(cursorBase, "OnReleasedSecondary", "SecondaryPrefix");
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type[] types;
                try { types = assembly.GetTypes(); }
                catch (ReflectionTypeLoadException e) { types = e.Types; }
                catch (Exception) { continue; }
                if (types == null) continue;
                foreach (Type type in types)
                {
                    if (type == null || type.IsAbstract || type.ContainsGenericParameters
                        || !cursorBase.IsAssignableFrom(type)) continue;
                    PatchDeclared(type, "OnReleasedPrimary", "PrimaryPrefix");
                    PatchDeclared(type, "OnReleasedSecondary", "SecondaryPrefix");
                }
            }

            _installed = _primaryHooks > 0 && _secondaryHooks > 0;
            if (!_installed)
                FailHooks("地图放置输入未就绪：无法绑定原生地图点击，请确认模组与游戏版本匹配。",
                    "gameplay placement input hooks incomplete | primary=" + _primaryHooks
                    + " secondary=" + _secondaryHooks + " failures=" + _hookFailures);
            else if (_hookFailures > 0)
            {
                _hookProblem = "地图放置输入部分未就绪，部分原生光标下可能无法选点。";
                ModPackLog.Warn("some gameplay placement input hooks failed | failures=" + _hookFailures);
                ModPackHud.SetStatus(_hookProblem, 12f);
            }
            return _primaryHooks + _secondaryHooks;
        }

        private static void PatchDeclared(Type type, string methodName, string prefixName)
        {
            MethodInfo method = type == null ? null : type.GetMethod(methodName,
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly,
                null, new[] { typeof(float) }, null);
            if (method == null) return;
            try
            {
                Harmony.Patch(method, new HarmonyMethod(typeof(NativeGameplayPlacement).GetMethod(
                    prefixName, BindingFlags.Public | BindingFlags.Static)), null, null, null);
                if (methodName == "OnReleasedPrimary") _primaryHooks++;
                else if (methodName == "OnReleasedSecondary") _secondaryHooks++;
            }
            catch (Exception e)
            {
                _hookFailures++;
                ModPackLog.Warn("gameplay placement input hook " + methodName + ": " + ModPackLog.Detail(e));
            }
        }

        private static void FailHooks(string playerMessage, string logMessage)
        {
            _hookProblem = playerMessage;
            ModPackLog.Warn(logMessage);
            ModPackHud.SetStatus(playerMessage, 15f);
        }

        // Shift and Ctrl switch cursors without closing the squad panel. These cursors start
        // selection on press and must receive the matching release to finish their drag.
        private static bool SelectingArea(object cursor)
        {
            return cursor is Gameplay.Units.SquadsSelectionCursor
                || cursor is Gameplay.Units.Workers.WorkSystem.AreaWorkSystem.AreaScavengeCursor;
        }

        internal static bool Begin(object target, byte action, Func<bool> contextCurrent = null, Action changed = null)
        {
            if (!_installed || target == null || action > 1 || CanControl == null || !CanControl(target))
            {
                if (!_installed)
                    ModPackHud.SetStatus(_hookProblem ?? "地图放置输入未就绪，请确认模组与游戏版本匹配。", 8f);
                return false;
            }
            if (CanSubmit == null || !CanSubmit() || Submit == null)
            {
                ModPackHud.SetStatus("联机同步完成后才能放置。", 6f);
                return false;
            }
            if (SelectingArea(GameInput.CursorsManager.CurrentCursor))
            {
                Cancel();
                ModPackHud.SetStatus("请先退出框选，再点击放置。", 6f);
                return false;
            }
            if (Active && ReferenceEquals(_target, target) && _action == action)
            {
                Cancel("已取消放置。");
                return true;
            }
            _target = target;
            _action = action;
            _contextCurrent = contextCurrent;
            _changed = changed;
            ModPackHud.SetStatus(action == 0
                ? "请在地图上点击诱饵位置；右键或 Esc 取消。"
                : "请在地图上点击布雷位置；右键或 Esc 取消。", 20f);
            NotifyChanged(changed);
            return true;
        }

        internal static bool TryPlace(Vector3 position)
        {
            if (!Active) return false;
            if (DecisionPanel.InputBlocked)
            {
                Cancel("弹窗已打开，放置已取消。");
                return false;
            }
            object target = _target;
            byte action = _action;
            if (CanControl == null || !CanControl(target))
            {
                Cancel();
                ModPackHud.SetStatus("小队控制权已变化，放置已取消。", 8f);
                return false;
            }
            if (CanSubmit == null || !CanSubmit())
            {
                ModPackHud.SetStatus("正在等待联机同步，请稍后点击地图。", 6f);
                return false;
            }
            if (!GameplayPlacementMap.Contains(position))
            {
                ModPackHud.SetStatus("只能放置在地图范围内。", 6f);
                return false;
            }

            Action<object, byte, Vector3> submit = Submit;
            Action changed = _changed;
            Clear();
            NotifyChanged(changed);
            if (submit == null) return false;
            try
            {
                submit(target, action, position);
                return true;
            }
            catch (Exception e)
            {
                ModPackLog.Warn("gameplay placement submit: " + ModPackLog.Detail(e));
                ModPackHud.SetStatus("放置命令未能提交，请重试。", 8f);
                return false;
            }
        }

        internal static bool Cancel(string message = null)
        {
            if (!Active) return false;
            Action changed = _changed;
            Clear();
            if (!string.IsNullOrEmpty(message)) ModPackHud.SetStatus(message, 6f);
            NotifyChanged(changed);
            return true;
        }

        internal static void Tick()
        {
            if (!Active) return;
            if (DecisionPanel.InputBlocked)
            {
                Cancel("弹窗已打开，放置已取消。");
                return;
            }
            if (Input.GetKeyDown(KeyCode.Escape))
            {
                _escapeConsumedFrame = Time.frameCount;
                Cancel("已取消放置。");
                return;
            }
            if (SelectingArea(GameInput.CursorsManager.CurrentCursor)) { Cancel("已切换到框选，放置已取消。"); return; }
            if (_contextCurrent != null && !_contextCurrent()) { Cancel("小队面板已关闭，放置已取消。"); return; }
            if (CanControl == null || !CanControl(_target)) { Cancel("小队控制权已变化，放置已取消。"); return; }
        }

        public static bool PrimaryPrefix(object __instance, float holdTime)
        {
            if (!Active) return true;
            if (SelectingArea(__instance)) { Cancel("已切换到框选，放置已取消。"); return true; }
            if (DecisionPanel.InputBlocked)
            {
                Cancel("弹窗已打开，放置已取消。");
                return false;
            }
            if (IsWorldCursor != null && !IsWorldCursor(__instance)) return true;
            try
            {
                Func<bool> overUi = PointerOverUi ?? ResolvePointerOverUi;
                if (overUi()) return true;
                Func<Vector3> mouse = WorldMousePosition ?? ResolveWorldMousePosition;
                TryPlace(mouse());
            }
            catch (Exception e)
            {
                ModPackLog.VerboseInfo("gameplay placement cursor position: " + ModPackLog.Detail(e));
                ModPackHud.SetStatus("无法读取地图位置，请移动鼠标后重试。", 6f);
            }
            return false;
        }

        public static bool SecondaryPrefix(object __instance, float holdTime)
        {
            if (!Active) return true;
            if (DecisionPanel.InputBlocked)
            {
                Cancel("弹窗已打开，放置已取消。");
                return false;
            }
            if (IsWorldCursor != null && !IsWorldCursor(__instance)) return true;
            Cancel("已取消放置。");
            return false;
        }

        private static Vector3 ResolveWorldMousePosition()
        {
            Type cursor = ReflectionUtil.FindType("GameInput.GameCursor");
            MethodInfo method = cursor == null ? null : cursor.GetMethod("GetWorldMousePosition",
                BindingFlags.Public | BindingFlags.Static);
            if (method == null) throw new MissingMethodException("GameCursor.GetWorldMousePosition");
            object result = method.Invoke(null, null);
            if (!(result is Vector3)) throw new InvalidOperationException("world mouse position is unavailable");
            return (Vector3)result;
        }

        private static bool ResolvePointerOverUi()
        {
            Type cursor = ReflectionUtil.FindType("GameInput.GameCursor");
            PropertyInfo property = cursor == null ? null : cursor.GetProperty("IsCursorOverGameObject",
                BindingFlags.Public | BindingFlags.Static);
            if (property != null && property.PropertyType == typeof(bool))
                return (bool)property.GetValue(null, null);
            Type eventSystem = ReflectionUtil.FindType("UnityEngine.EventSystems.EventSystem");
            object current = eventSystem == null ? null : eventSystem.GetProperty("current",
                BindingFlags.Public | BindingFlags.Static)?.GetValue(null, null);
            MethodInfo over = current == null ? null : current.GetType().GetMethod("IsPointerOverGameObject",
                BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
            return over != null && Equals(over.Invoke(current, null), true);
        }

        private static void Clear()
        {
            _target = null;
            _action = 0;
            _contextCurrent = null;
            _changed = null;
        }

        private static void NotifyChanged(Action changed)
        {
            if (changed == null) return;
            try { changed(); }
            catch (Exception e) { ModPackLog.VerboseInfo("gameplay placement UI refresh: " + e.Message); }
        }

        private static void RemoveHooks()
        {
            try { Harmony.UnpatchAll(HarmonyId); }
            catch (Exception e) { ModPackLog.VerboseInfo("gameplay placement hooks: " + e.Message); }
            _primaryHooks = _secondaryHooks = 0;
            _hookFailures = 0;
            _hookProblem = null;
            _installed = false;
        }

        internal static void RemoveAll()
        {
            RemoveHooks();
            Clear();
            _escapeConsumedFrame = -1;
            CanControl = null;
            HasActiveDecoyFor = null;
            CanSubmit = null;
            WorldMousePosition = null;
            PointerOverUi = null;
            IsWorldCursor = null;
            Submit = null;
            CancelDecoy = null;
        }
    }

    internal static class GameplayPlacementMap
    {
        internal static bool Contains(Vector3 position)
        {
            if (!Finite(position.x) || !Finite(position.y) || !Finite(position.z)) return false;
            Type map = ReflectionUtil.FindType("MapEssentials.Map");
            if (map == null) return false;
            FieldInfo boundField = map.GetField("RawBound", BindingFlags.Public | BindingFlags.Static);
            PropertyInfo boundProperty = map.GetProperty("RawBound", BindingFlags.Public | BindingFlags.Static);
            object value = boundProperty != null ? boundProperty.GetValue(null, null)
                : boundField == null ? null : boundField.GetValue(null);
            if (!(value is Rect)) return false;
            return ((Rect)value).Contains(new Vector2(position.x, position.z));
        }

        internal static bool TrySampleGround(Vector3 position, out Vector3 ground)
        {
            return TrySampleGroundForPlacement(position, out ground);
        }

        internal static bool TrySampleGroundForPlacement(Vector3 position, out Vector3 ground)
        {
            ground = position;
            Type map = ReflectionUtil.FindType("MapEssentials.Map");
            PropertyInfo mapperProperty = map == null ? null : map.GetProperty("Mapper",
                BindingFlags.Public | BindingFlags.Static);
            object mapper = mapperProperty == null ? null : mapperProperty.GetValue(null, null);
            if (mapper == null) return false;
            MethodInfo sample = mapper == null ? null : mapper.GetType().GetMethod("GetTerrainHeight",
                BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(Vector3) }, null);
            if (sample == null) return false;
            try
            {
                object sampled = sample.Invoke(mapper, new object[] { new Vector3(position.x, 0f, position.z) });
                if (!(sampled is float)) return false;
                Vector3 result = new Vector3(position.x, (float)sampled, position.z);
                if (!Finite(result.x) || !Finite(result.y) || !Finite(result.z)
                    || Math.Abs(result.x - position.x) > 0.01f || Math.Abs(result.z - position.z) > 0.01f)
                    return false;
                ground = result;
                return true;
            }
            catch (Exception e)
            {
                ModPackLog.VerboseInfo("gameplay placement terrain sample: " + ModPackLog.Detail(e));
                return false;
            }
        }

        private static bool Finite(float value)
        { return !float.IsNaN(value) && !float.IsInfinity(value); }
    }
}
