using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using IFZ.ModPack;

internal static class FullAuditPartialCursorRegressionTests
{
    private const BindingFlags Hidden = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
    private sealed class Draft { public string Id { get; set; } = "bld_factory"; }
    private sealed class Building : UnityEngine.MonoBehaviour
    {
        public string GetId() { return "native-partial-building"; }
        public Geometry PartialBuildingHandler { get; } = new Geometry();
    }
    private sealed class Geometry
    {
        public float CurrentPartialValue { get; set; } = 0.4f;
        public float Lenght { get; set; } = 64f;
        public float Rotation { get; set; } = 121f;
    }
    private sealed class AdaptController { public Draft CurrentDraft { get; set; } = new Draft(); }
    private class Cursor
    {
        public Building Building { get; private set; } = new Building();
        public float AdaptValue { get; private set; }
        public bool IsExtraAdapt { get; private set; }
        public bool IsAdaptationCanceled { get; private set; } = true;
        public int NativeCommits, NativeCleanups;
        public Cursor(float share, bool extra) { AdaptValue = share; IsExtraAdapt = extra; }
        public void OnReleasedPrimary(float holdTime)
        {
            IsAdaptationCanceled = false;
            if (holdTime < .2f) AdaptValue = 1f;
            NativeCommits++;
            Reset();
        }
        private void Reset() { OnDeselected(); }
        private void OnDeselected() { NativeCleanups++; Building = null; }
    }
    private sealed class HorizontalCursor : Cursor
    { public HorizontalCursor(float share, bool extra) : base(share, extra) { } }

    private static object InvokeBefore(Cursor cursor)
    {
        MethodInfo prefix = typeof(NetNative).GetMethod("PartialPrefix", Hidden);
        if (prefix == null) return null;
        object[] args = { cursor, null }; prefix.Invoke(null, args); return args[1];
    }
    private static void InvokeAfter(Cursor cursor, object state)
    {
        MethodInfo postfix = typeof(NetNative).GetMethod("PartialPost", Hidden);
        postfix.Invoke(null, postfix.GetParameters().Length == 1 ? new object[] { cursor } : new[] { cursor, state });
    }

    internal static void Run(Action<string, bool, string> check)
    {
        var fields = new Dictionary<FieldInfo, object>();
        foreach (FieldInfo field in typeof(NetNative).GetFields(Hidden))
            if (!field.IsLiteral && !field.IsInitOnly) fields[field] = field.GetValue(null);
        var types = (Dictionary<string, Type>)typeof(ReflectionUtil).GetField("Resolved", Hidden).GetValue(null);
        var oldTypes = new Dictionary<string, Type>(types);
        FieldInfo assemblyCount = typeof(ReflectionUtil).GetField("_assemblyCount", Hidden);
        object oldCount = assemblyCount.GetValue(null);
        var resolved = (Dictionary<Type, object>)typeof(GameBridge).GetField("Resolved", Hidden).GetValue(null);
        var resolvedAt = (Dictionary<Type, float>)typeof(GameBridge).GetField("ResolvedAt", Hidden).GetValue(null);
        var oldResolved = new Dictionary<Type, object>(resolved);
        var oldAt = new Dictionary<Type, float>(resolvedAt);
        var placements = (List<MethodInfo>)typeof(NetNative).GetField("PlacementHooks", Hidden).GetValue(null);
        MethodInfo[] oldPlacements = placements.ToArray();
        try
        {
            NetNative.Unbind();
            types["UI.PartialAdaptCursor"] = typeof(Cursor);
            types["Controllers.AdaptController"] = typeof(AdaptController);
            assemblyCount.SetValue(null, AppDomain.CurrentDomain.GetAssemblies().Length);
            resolved[typeof(AdaptController)] = new AdaptController();
            resolvedAt[typeof(AdaptController)] = UnityEngine.Time.unscaledTime;
            typeof(NetNative).GetMethod("BindPartialCursor", Hidden).Invoke(null, null);
            typeof(NetNative).GetField("_getId", Hidden).SetValue(null, typeof(Building).GetMethod("GetId"));
            typeof(NetNative).GetField("_draftId", Hidden).SetValue(null, typeof(Draft).GetProperty("Id"));
            typeof(NetNative).GetField("_transform", Hidden).SetValue(null, typeof(UnityEngine.Component).GetProperty("transform"));
            typeof(NetNative).GetField("_position", Hidden).SetValue(null, typeof(UnityEngine.Transform).GetProperty("position"));
            typeof(NetNative).GetField("_bound", Hidden).SetValue(null, true);
            bool installed = NetNative.Install();
            check("Full audit partial cursor: the native release hook captures before and forwards after cleanup",
                installed && HarmonyLib.Harmony.Active.Any(entry => entry.Contains("|" + typeof(Cursor).FullName
                    + ".OnReleasedPrimary|True|True")),
                "a capture helper must be registered on the actual release boundary");
            NetNative.ShouldRoute = () => true;
            int partial = 0, full = 0; float share = 0f; bool extra = false, horizontal = false;
            string key = null, draft = null;
            NetNative.OrderPartial = (id, building, direction, value, addition) =>
            { partial++; draft = id; key = building; horizontal = direction; share = value; extra = addition; };
            NetNative.OrderPartialGeometry = null;
            NetNative.OrderAdopt = (id, x, z) => { full++; draft = id; };
            var cursor = new HorizontalCursor(.4f, false);
            object captured = InvokeBefore(cursor);
            cursor.OnReleasedPrimary(1f); InvokeAfter(cursor, captured);
            check("Full audit partial cursor: native reset can clear its building before a guest drag is forwarded",
                cursor.Building == null && cursor.NativeCommits == 1 && cursor.NativeCleanups == 1
                    && partial == 1 && key == "native-partial-building" && draft == "bld_factory"
                    && horizontal && Math.Abs(share - .4f) < .001f && !extra,
                "native cleanup=" + cursor.NativeCleanups + " sent=" + partial + " key=" + key);
            var addition = new HorizontalCursor(.6f, true);
            captured = InvokeBefore(addition); addition.OnReleasedPrimary(1f); InvokeAfter(addition, captured);
            check("Full audit partial cursor: extra adaptation retains the original building and share",
                partial == 2 && extra && Math.Abs(share - .6f) < .001f && addition.Building == null,
                "sent=" + partial + " share=" + share + " extra=" + extra);
            var whole = new HorizontalCursor(.4f, false);
            captured = InvokeBefore(whole); whole.OnReleasedPrimary(.1f); InvokeAfter(whole, captured);
            check("Full audit partial cursor: a large-building full click retains its exact identity and target after native reset",
                whole.Building == null && whole.AdaptValue == 1f && full == 0 && partial == 3
                    && key == "native-partial-building" && share == 1f,
                "a large building cannot use the nearby-small-building CanBeFullyAdapted path");
            var nearlyWhole = new HorizontalCursor(.997f, false);
            captured = InvokeBefore(nearlyWhole); nearlyWhole.OnReleasedPrimary(1f); InvokeAfter(nearlyWhole, captured);
            check("Full audit partial cursor: a near-full drag preserves its selected ratio instead of changing it to a full-adapt search",
                partial == 4 && full == 0 && Math.Abs(share - .997f) < .00001f, "share=" + share + " nearby searches=" + full);
            float length = 0f, rotation = 0f;
            NetNative.OrderPartialGeometry = (id, building, direction, value, addition, width, angle) =>
            { partial++; key = building; share = value; length = width; rotation = angle; };
            var geometry = new HorizontalCursor(.7f, false);
            captured = InvokeBefore(geometry); geometry.OnReleasedPrimary(1f); InvokeAfter(geometry, captured);
            check("Full audit partial cursor: native length and rotation survive the cursor clearing its building",
                partial == 5 && key == "native-partial-building" && share == .7f && length == 64f && rotation == 121f,
                "length=" + length + " rotation=" + rotation);
            NetNative.ShouldRoute = () => false;
            var solo = new HorizontalCursor(.5f, false);
            captured = InvokeBefore(solo); solo.OnReleasedPrimary(1f); InvokeAfter(solo, captured);
            check("Full audit partial cursor: offline native adaptation keeps its commit and cleanup without sending",
                solo.NativeCommits == 1 && solo.NativeCleanups == 1 && partial == 5 && full == 0,
                "native path must remain unchanged outside guest routing");
        }
        finally
        {
            NetNative.Unbind();
            foreach (var field in fields) field.Key.SetValue(null, field.Value);
            placements.Clear(); placements.AddRange(oldPlacements);
            types.Clear(); foreach (var pair in oldTypes) types[pair.Key] = pair.Value;
            assemblyCount.SetValue(null, oldCount);
            resolved.Clear(); foreach (var pair in oldResolved) resolved[pair.Key] = pair.Value;
            resolvedAt.Clear(); foreach (var pair in oldAt) resolvedAt[pair.Key] = pair.Value;
        }
    }
}
