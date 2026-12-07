using System;
using System.Collections.Generic;
using System.Reflection;
using IFZ.ModPack;

internal static class HudVisualRegressionTests
{
    private const BindingFlags Members = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private sealed class ClockFixture
    {
        public TriggerFixture[] tooltipTriggerUI;
    }

    private sealed class TriggerFixture
    {
        private string _uiElementID;
        public TriggerFixture(string id) { _uiElementID = id; }
        public string Id { get { return _uiElementID; } }
        private void SetId(string id) { _uiElementID = id; }
    }

    private sealed class MoodCanvasFixture
    {
        private readonly MoodControllerFixture _moodController;
        private readonly PanelFixture _moodPanelParent = new PanelFixture();
        private readonly LabelFixture _moodDescriptionText = new LabelFixture { text = "原版描述" };
        public MoodCanvasFixture(MoodControllerFixture controller) { _moodController = controller; }
        public LabelFixture Label { get { return _moodDescriptionText; } }
        public PanelFixture Panel { get { return _moodPanelParent; } }
    }

    private sealed class PanelFixture
    {
        public PanelFixture gameObject { get { return this; } }
        public bool activeInHierarchy { get; set; }
    }

    private sealed class LabelFixture
    {
        public string text { get; set; }
        public float fontSize { get; set; } = 15f;
        public LabelFixture rectTransform { get { return this; } }
        public LabelFixture rect { get { return this; } }
        public float width { get; set; } = 285f;
    }

    private sealed class MoodControllerFixture
    {
        public int CurrentMoodLevel { get; set; } = 1;
        public List<MoodFixture> MoodModifiers { get; } = new List<MoodFixture>();
    }

    private sealed class MoodFixture
    {
        public string MoodModifierId { get; set; }
        public string ModifierDescription { get; set; }
        public float ModifierValue { get; set; }
    }

    internal static void Run(Action<string, bool, string> check)
    {
        LatencyState(check);
        ClockTooltip(check);
        MoodGuidance(check);
        ConnectionFeedback(check);
    }

    private static void ConnectionFeedback(Action<string, bool, string> check)
    {
        MethodInfo explain = typeof(NetPatches).GetMethod("PlainReason", Members);
        var cases = new[]
        {
            new[] { "handshake stalled", "握手", "重试" },
            new[] { "no connection within 20s", "超时", "房主" },
            new[] { "peer went silent for 30s", "响应", "网络" },
            new[] { "invalid message", "联机数据", "同一份" },
            new[] { "invalid map options", "地图参数", "重新" },
            new[] { "version mismatch: game build", "版本", "更新" }
        };
        foreach (string[] item in cases)
        {
            bool readable = true;
            string observed = "";
            foreach (string prefix in new[] { "", "peer left: ", "could not reach peer: ", "connection lost: " })
            {
                string text = (string)explain.Invoke(null, new object[] { prefix + item[0] });
                readable &= text.Contains(item[1]) && text.Contains(item[2]) && !text.Contains(item[0]);
                observed += prefix + " => " + text + "; ";
            }
            check("HUD visual: connection failure explains " + item[0] + " before generic transport wording",
                readable, observed);
        }
    }

    private static void LatencyState(Action<string, bool, string> check)
    {
        check("HUD visual: unmeasured latency is distinct from the host or guest connecting",
            !NetView.HudLine(true, "房间", -1f, true, true, "").Contains("延迟 等客人")
                && !NetView.HudLine(true, "房主", -1f, true, false, "").Contains("连接中"),
            "a live room is waiting for a peer or its first latency measurement");
    }

    private static void ClockTooltip(Action<string, bool, string> check)
    {
        Type type = typeof(NativePanelInject);
        var date = new TriggerFixture("日期与日出");
        var weather = new TriggerFixture("温度与天气");
        var other = new TriggerFixture("不是时钟");
        var clock = new ClockFixture { tooltipTriggerUI = new[] { date, weather } };
        var fields = new Dictionary<FieldInfo, object>();
        try
        {
            ModPackHud.RemoveAll();
            Set(type, "_bound", true, fields);
            Set(type, "_fTriggers", typeof(ClockFixture).GetField("tooltipTriggerUI", Members), fields);
            Set(type, "_fUiElementId", typeof(TriggerFixture).GetField("_uiElementID", Members), fields);
            Set(type, "_mSetId", typeof(TriggerFixture).GetMethod("SetId", Members), fields);
            NativePanelInject.SetLine("等待房主");
            NativePanelInject.RefreshPostfix(clock);
            NativePanelInject.SetLine("已连接 · 延迟 42 ms");
            string observed = ShowTooltip(weather);
            check("HUD visual: a paused clock hover reads the latest status without touching another trigger",
                observed.StartsWith("温度与天气", StringComparison.Ordinal) && observed.Contains("延迟 42 ms")
                    && !observed.Contains("等待房主") && ShowTooltip(other) == "不是时钟",
                "the owning native trigger adds current text at presentation, independently of the scaled game clock");
            check("HUD visual: native tooltip identity survives each show",
                date.Id == "日期与日出" && weather.Id == "温度与天气" && other.Id == "不是时钟",
                "no appended text remains in native trigger storage");
            MethodInfo prefix = type.GetMethod("TooltipShowPrefix", Members);
            MethodInfo finalizer = type.GetMethod("TooltipShowFinalizer", Members);
            var error = new InvalidOperationException("native tooltip unavailable");
            object[] show = { date, null };
            prefix?.Invoke(null, show);
            object restored = finalizer?.Invoke(null, new object[] { date, show[1], error });
            check("HUD visual: a failed native clock show restores original text without swallowing the exception",
                ReferenceEquals(restored, error) && date.Id == "日期与日出",
                "the mod's scoped mutation does not escape when a native render fails");
            ModPackHud.SetStatus(new string('紧', 90) + "\n" + new string('急', 90), 25f);
            ModPackHud.SetSolarTerm(new string('节', 120));
            ModPackHud.SetDamageLine("建筑待修 2 处");
            string addon = NativePanelInject.BuildAddon();
            bool withinBudget = true;
            foreach (string row in addon.Split('\n')) withinBudget &= UiText.WidthEm(UiText.StripTags(row)) <= 430f / 14f;
            check("HUD visual: clock tooltip keeps its network and repair rows with oversized status text",
                addon.Contains("延迟 42 ms") && addon.Contains("建筑待修 2 处") && withinBudget,
                "each status has its own width budget before optional information is discarded");
        }
        finally
        {
            NativePanelInject.RemoveAll();
            Restore(fields);
            ModPackHud.RemoveAll();
        }
    }

    private static string ShowTooltip(TriggerFixture trigger)
    {
        Type type = typeof(NativePanelInject);
        MethodInfo prefix = type.GetMethod("TooltipShowPrefix", Members);
        MethodInfo finalizer = type.GetMethod("TooltipShowFinalizer", Members);
        if (prefix == null || finalizer == null) return trigger.Id;
        object[] args = { trigger, null };
        prefix.Invoke(null, args);
        string visible = trigger.Id;
        finalizer.Invoke(null, new object[] { trigger, args[1], null });
        return visible;
    }

    private static void MoodGuidance(Action<string, bool, string> check)
    {
        Type type = typeof(MoralePatches);
        var fixture = new MoodControllerFixture();
        fixture.MoodModifiers.Add(new MoodFixture { MoodModifierId = "minor1", ModifierDescription = "轻微压力一", ModifierValue = -1 });
        fixture.MoodModifiers.Add(new MoodFixture { MoodModifierId = "minor2", ModifierDescription = "轻微压力二", ModifierValue = -2 });
        fixture.MoodModifiers.Add(new MoodFixture { MoodModifierId = "minor3", ModifierDescription = "轻微压力三", ModifierValue = -3 });
        fixture.MoodModifiers.Add(new MoodFixture { MoodModifierId = "untranslated-internal-id", ModifierValue = -4 });
        fixture.MoodModifiers.Add(new MoodFixture { MoodModifierId = "ForumCapacity", ModifierDescription = "集会场所拥挤", ModifierValue = -18 });
        var canvas = new MoodCanvasFixture(fixture);
        var fields = new Dictionary<FieldInfo, object>();
        try
        {
            Set(type, "<PanelBound>k__BackingField", true, fields);
            Set(type, "_fDescription", typeof(MoodCanvasFixture).GetField("_moodDescriptionText", Members), fields);
            Set(type, "_fCanvasController", typeof(MoodCanvasFixture).GetField("_moodController", Members), fields);
            Set(type, "_fPanelParent", typeof(MoodCanvasFixture).GetField("_moodPanelParent", Members), fields);
            Set(type, "_pLevel", typeof(MoodControllerFixture).GetProperty("CurrentMoodLevel"), fields);
            Set(type, "_pModifiers", typeof(MoodControllerFixture).GetProperty("MoodModifiers"), fields);
            Set(type, "_pModifierId", typeof(MoodFixture).GetProperty("MoodModifierId"), fields);
            Set(type, "_pModifierDesc", typeof(MoodFixture).GetProperty("ModifierDescription"), fields);
            Set(type, "_pModifierValue", typeof(MoodFixture).GetProperty("ModifierValue"), fields);
            Set(type, "_instance", fixture, fields);
            MethodInfo refresh = type.GetMethod("MoodLayoutPrefix", Members) ?? type.GetMethod("EnterPostfix", Members);
            refresh.Invoke(null, new object[] { canvas });
            check("HUD visual: hidden native mood panel leaves its description unchanged",
                canvas.Label.text == "原版描述", "opening or unlocking the panel owns the extra guidance");
            canvas.Label.text = "原版描述";
            canvas.Panel.activeInHierarchy = true;
            refresh.Invoke(null, new object[] { canvas });
            string shown = canvas.Label.text;
            check("HUD visual: morale presents the strongest translated cause first with matching advice",
                shown.Contains("集会场所拥挤") && shown.IndexOf("集会场所拥挤", StringComparison.Ordinal) < shown.IndexOf("轻微压力三", StringComparison.Ordinal)
                    && shown.Contains("集会场所") && !shown.Contains("untranslated-internal-id") && !shown.Contains("加住房"),
                "forum capacity advice must not send the player to build housing");
            canvas.Label.width = 165f;
            for (int i = 0; i < 3; i++)
                fixture.MoodModifiers[i].ModifierDescription += new string('长', 120);
            refresh.Invoke(null, new object[] { canvas });
            string[] rows = canvas.Label.text.Split('\n');
            int reasonRows = rows.Length < 3 ? int.MaxValue
                : (int)Math.Ceiling(UiText.WidthEm(rows[1]) / (canvas.Label.width / canvas.Label.fontSize));
            check("HUD visual: narrow native morale descriptions reserve space for actionable advice",
                reasonRows <= 2 && rows[2].StartsWith("怎么办：", StringComparison.Ordinal),
                "long reasons consume at most two estimated native rows, independently of guidance");
            fixture.MoodModifiers.Clear();
            refresh.Invoke(null, new object[] { canvas });
            check("HUD visual: changing live mood reasons removes stale tips without damaging native text",
                canvas.Label.text == "原版描述", "a live panel refresh can retire the previous note");

            canvas.Label.width = 285f;
            fixture.MoodModifiers.Add(new MoodFixture { MoodModifierId = "LivingQuarters", ModifierDescription = "住房拥挤", ModifierValue = -9 });
            fixture.MoodModifiers.Add(new MoodFixture { MoodModifierId = "CitizenDied", ModifierDescription = "居民死亡", ModifierValue = -6 });
            fixture.MoodModifiers.Add(new MoodFixture { MoodModifierId = "CitizenDied", ModifierDescription = "居民死亡", ModifierValue = -6 });
            refresh.Invoke(null, new object[] { canvas });
            check("HUD visual: stacked native mood penalties are ranked by their combined impact",
                canvas.Label.text.Contains("为什么：居民死亡、住房拥挤"),
                "two native resident losses total -12 and outrank a -9 housing penalty");
            check("HUD visual: known native loss ids give advice relevant to casualties",
                canvas.Label.text.Contains("怎么办：") && canvas.Label.text.Contains("伤亡")
                    && MoraleView.AdviceFor("ChildDied").Contains("伤亡"),
                "the native CitizenDied and ChildDied ids must not trigger housing or supply advice");
        }
        finally
        {
            MoralePatches.ResetSession();
            Restore(fields);
        }
    }

    private static void Set(Type type, string field, object value, Dictionary<FieldInfo, object> saved)
    {
        FieldInfo member = type.GetField(field, Members);
        if (member == null) return;
        saved.Add(member, member.GetValue(null));
        member.SetValue(null, value);
    }

    private static void Restore(Dictionary<FieldInfo, object> saved)
    {
        foreach (var entry in saved) entry.Key.SetValue(null, entry.Value);
    }
}
