using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using IFZ.ModPack;
using static UiArtAuditRegressionTests;

internal static class RoomPopupOcclusionRegressionTests
{
    private const BindingFlags Hidden = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
    private sealed class UnmountableMenu { }
    private static void Set(Type type, string name, object value)
    { type.GetField(name, Hidden).SetValue(null, value); }
    private static object Get(string name) { return typeof(NetMenus).GetField(name, Hidden).GetValue(null); }
    private static void TickInput() { typeof(NetMenus).GetMethod("TickInput", Hidden).Invoke(null, null); }
    private static bool Visible(Group group)
    { return group != null && group.alpha == 1f && group.interactable && group.blocksRaycasts; }
    private static bool Yielding(Group group)
    { return group != null && group.alpha == 0f && !group.interactable && !group.blocksRaycasts; }

    public static void Run(Action<string, bool, string> check)
    {
        Type[] owners = { typeof(NetMenus), typeof(NativeMount), typeof(DecisionPanel) };
        var fields = owners.SelectMany(type => type.GetFields(Hidden)).Where(field => !field.IsLiteral && !field.IsInitOnly)
            .ToDictionary(field => field, field => field.GetValue(null));
        var arrays = owners.SelectMany(type => type.GetFields(Hidden)).Where(field => field.IsInitOnly)
            .Select(field => field.GetValue(null)).OfType<IList>()
            .ToDictionary(list => list, list => list.Cast<object>().ToArray());
        var types = (Dictionary<string, Type>)typeof(ReflectionUtil).GetField("Resolved", Hidden).GetValue(null);
        var savedTypes = new Dictionary<string, Type>(types);
        object assemblyCount = typeof(ReflectionUtil).GetField("_assemblyCount", Hidden).GetValue(null);
        var previousObjects = UiGo.All.ToArray();
        var popup = new NativeDialogOverhaulRegressionTests.Popup();
        try
        {
            types["UnityEngine.CanvasGroup"] = typeof(Group);
            types["UI.EscMenuCanvas"] = types["UI.EscMenu.MenuCanvas"] = typeof(UnmountableMenu);
            Set(typeof(ReflectionUtil), "_assemblyCount", AppDomain.CurrentDomain.GetAssemblies().Length);
            typeof(UiArtAuditRegressionTests).GetMethod("Bind", Hidden).Invoke(null, new object[] { typeof(NetMenus) });
            NativeMount.Reset();
            Set(typeof(DecisionPanel), "_current", null); Set(typeof(DecisionPanel), "_view", null);
            Set(typeof(DecisionPanel), "_popup", popup);
            Set(typeof(DecisionPanel), "_settingsType", typeof(NativeDialogOverhaulRegressionTests.Button));
            Set(typeof(DecisionPanel), "_popupShow", popup.GetType().GetMethod("Show"));
            Set(typeof(DecisionPanel), "_settingsText", typeof(NativeDialogOverhaulRegressionTests.Button).GetMethod("SetText"));
            Set(typeof(DecisionPanel), "_settingsAction", typeof(NativeDialogOverhaulRegressionTests.Button).GetMethod("SetAction"));
            Set(typeof(NetMenus), "_bound", true); Set(typeof(NetMenus), "_canvasType", typeof(Canvas));
            Set(typeof(NetMenus), "_root", null); Set(typeof(NetMenus), "_tab", 4); Set(typeof(NetMenus), "_chatDraft", "");
            NetMenus.SessionActive = () => true; NetMenus.Hosting = () => true; NetMenus.ConnectionPending = () => false;
            NetMenus.MySeat = () => "p0"; NetMenus.ChatHistory = () => new string[0]; NetMenus.StatusLine = () => "房间正常";
            UiGo.All.Clear(); NetMenus.Open();
            var root = Get("_root") as UiGo;
            var canvas = root?.GetComponent(typeof(Canvas)) as Canvas;
            check("Room popup: production fallback creates the private canvas that can cover the native popup",
                canvas != null && canvas.sortingOrder > 12 && !Equals(Get("_mountedInNative"), true) && NetMenus.PanelOpen,
                "installed native DecisionPopupCanvas uses sortingOrder 12; room fallback uses 2500");
            var input = Get("_chatInput") as Input;
            if (root == null || input == null) throw new InvalidOperationException("production room/chat build failed");
            input.text = "通知关闭后继续编辑"; input.isFocused = true;
            bool shown = DecisionPanel.ShowMessage("请先处理此通知。", "原生通知", "知道了", null);
            TickInput();
            var group = root.GetComponent(typeof(Group)) as Group;
            check("Room popup: an informational native popup suppresses room drawing and hit testing",
                shown && popup.Open && !DecisionPanel.Active && Yielding(group) && NetMenus.PanelOpen
                    && input.text == "通知关闭后继续编辑",
                "the room stays open with its draft while alpha, interactable and blocksRaycasts yield to the popup");
            NetMenus.Close(); NetMenus.Open();
            TickInput();
            check("Room popup: reopening during a native notification cannot cover or intercept it",
                ReferenceEquals(root, Get("_root")) && NetMenus.PanelOpen && Yielding(group)
                    && input.text == "通知关闭后继续编辑",
                "reusing the live room must retain modal occlusion and the draft");
            popup.Press("知道了"); TickInput();
            check("Room popup: dismissing the native notification restores the same room and draft",
                !popup.Open && NetMenus.PanelOpen && ReferenceEquals(root, Get("_root"))
                    && Visible(group) && input.text == "通知关闭后继续编辑",
                "native completion restores drawing and interaction without rebuilding or discarding chat");
            NetMenus.Close();
            popup.Show("游戏原生故事", new NativeDialogOverhaulRegressionTests.Button[0], "native-story");
            NetMenus.Open(); TickInput();
            check("Room popup: an unrelated native story receives the same precedence",
                NetMenus.PanelOpen && Yielding(group) && popup.Body == "游戏原生故事",
                "occlusion follows the native controller rather than only the mod's current decision");
            popup.ResetPopup(); TickInput();
            check("Room popup: external dismissal also restores room interaction",
                NetMenus.PanelOpen && Visible(group), "the native window need not close through a mod callback");
        }
        finally
        {
            popup.ResetPopup(); NetMenus.Close();
            foreach (var pair in fields) pair.Key.SetValue(null, pair.Value);
            foreach (var pair in arrays)
            {
                if (pair.Key.IsFixedSize) for (int i = 0; i < pair.Value.Length; i++) pair.Key[i] = pair.Value[i];
                else { pair.Key.Clear(); foreach (object value in pair.Value) pair.Key.Add(value); }
            }
            types.Clear(); foreach (var pair in savedTypes) types[pair.Key] = pair.Value;
            Set(typeof(ReflectionUtil), "_assemblyCount", assemblyCount);
            UiGo.All.Clear(); UiGo.All.AddRange(previousObjects);
        }
    }
}
