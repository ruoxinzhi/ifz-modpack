# UI Surface Inventory — mapper read-only pass

Root: `C:/Users/Administrator/WorkBuddy/2026-11-10-20-39-38/ifz-mod-dev`
Scope: `modpack/src/*.cs` only. `decompiled/` was not inventoried (used only to verify consumption relationships elsewhere).
Discipline: INVENTORY ONLY. No findings, no severity, no correctness conclusions, no intent claims without a cited proxy. Where a code comment is quoted, it is labelled as the comment's own text, not as this mapper's conclusion.
Path form below: `modpack/src/<File>.cs:<line>` relative to Root.

## Inventory summary (counts)
- UI construction / component-creation / text-refresh entry points enumerated: **143** (Sections UI_CONSTRUCTORS 1–143). Of these, ~20 are helper definitions (NewGo / Rect / Button / Text / Input / CardButton / BigButton / SmallButton / Rule / EnsureScaler / EnsureRaycaster / SetColor / SetActive / SetFont / Create / SetCjkFont / Apply / Show / Refresh / SetLine / SetDecision), the rest are call sites or reflection type/component resolutions.
- Chinese-text string literals: **369 matching lines** by `grep '"[^"]*\p{Han}[^"]*"'` across `modpack/src/*.cs` (includes user-facing labels, status lines, log text, and comment-embedded example strings). Listed per file in Section TEXT_STRINGS.
- Per-frame / timed execution entry points: **57** (Section PER_FRAME 1–57).

---

## UI_CONSTRUCTORS

### A. Main-menu injection (MenuInject.cs)
1. modpack/src/MenuInject.cs:52 — `ReflectionUtil.FindType("UI.EscMenu.MenuCanvas")` — main menu type resolution
2. modpack/src/MenuInject.cs:94 — `FindType("UnityEngine.Canvas")` — canvas type resolution
3. modpack/src/MenuInject.cs:96 — `FindType("TMPro.TextMeshProUGUI")` — TMP text type resolution
4. modpack/src/MenuInject.cs:97 — `FindType("TMPro.TMP_InputField")` — TMP input type resolution
5. modpack/src/MenuInject.cs:99 — `GetMethod("AddComponent", new Type[]{typeof(Type)})` — component factory cached
6. modpack/src/MenuInject.cs:207 — `AddButton(menu)` — called for menus already awake at patch time
7. modpack/src/MenuInject.cs:253 — `ShowPanelPostfix(object __instance)` — hook on native ShowPanel; re-shows hidden button
8. modpack/src/MenuInject.cs:266 — `SetText(label, "联机模式")` — button label write on native label
9. modpack/src/MenuInject.cs:281–284 — `Delegate.CreateDelegate(..., "OnCoopClick", ...)` + `AddClickListener` — click binding on native MenuButton
10. modpack/src/MenuInject.cs:292 — `BindClick(unityBtn, delegate { Show(); })` — fallback click binding
11. modpack/src/MenuInject.cs:304 — `OnCoopClick(object unused) { Show(); }`
12. modpack/src/MenuInject.cs:308 — `AwakePostfix` → `AddButton(__instance)`
13. modpack/src/MenuInject.cs:312 — `AddButton(object menu)` — template-clone path
14. modpack/src/MenuInject.cs:591 — `AddFallback(object panelT)` definition
15. modpack/src/MenuInject.cs:597 — `NewGo("IFZ.ModPack.MultiplayerButton", null)`
16. modpack/src/MenuInject.cs:604 — `Add(go, _imageType)` — Image on fallback button
17. modpack/src/MenuInject.cs:608 — `Rect(go, 0f, 0f, 320f, 48f)`
18. modpack/src/MenuInject.cs:609 — `Text(go, "联机模式", 18, 0, 0, 300, 44)`
19. modpack/src/MenuInject.cs:610 — `Add(go, _buttonType)` — Button component
20. modpack/src/MenuInject.cs:612 — `BindClick(btn, delegate { OnMultiplayerClicked(null); })`
21. modpack/src/MenuInject.cs:616 — `SetAsLastSibling` on inserted transform
22. modpack/src/MenuInject.cs:636 — `Show()` definition (config panel)
23. modpack/src/MenuInject.cs:642 — `NewGo("IFZ.ModPack.NetMenu", null)`
24. modpack/src/MenuInject.cs:643 — `Add(_root, _canvasType)` — Canvas component
25. modpack/src/MenuInject.cs:644 — `SetEnum(canvas, "renderMode", "ScreenSpaceOverlay")`
26. modpack/src/MenuInject.cs:645 — `Set(canvas, "sortingOrder", 2000)`
27. modpack/src/MenuInject.cs:647–648 — `EnsureScaler()` + `EnsureRaycaster()`
28. modpack/src/MenuInject.cs:651 — `NewGo("Dim", _root)` — full-screen dimmer
29. modpack/src/MenuInject.cs:654 — `Add(dim, _imageType)` + color/raycastTarget
30. modpack/src/MenuInject.cs:658 — `RectStretch(dim)`
31. modpack/src/MenuInject.cs:661 — `NewGo("Panel", _root)`
32. modpack/src/MenuInject.cs:664 — `Add(panel, _imageType)` + color/raycastTarget
33. modpack/src/MenuInject.cs:668 — `Rect(panel, 0f, 0f, 680f, 620f)`
34. modpack/src/MenuInject.cs:671–704 — header/step text, `CardButton`×3, `Input`×2, `Text` room label, `SmallButton`×3, `BigButton`×1 (see TEXT_STRINGS for every literal)
35. modpack/src/MenuInject.cs:719–733 — `EnsureScaler()` def; :725 FindType CanvasScaler; :727 Add; :729 uiScaleMode=ScaleWithScreenSize; :730 referenceResolution=1920×1080; :731 matchWidthOrHeight=0.5
36. modpack/src/MenuInject.cs:740–751 — `EnsureRaycaster()` def; :746 FindType GraphicRaycaster; :748 Add
37. modpack/src/MenuInject.cs:1088 — `NewGo(string name, object parent)` helper definition
38. modpack/src/MenuInject.cs:1110 — `NewGo("Label", parent)` — Text helper body
39. modpack/src/MenuInject.cs:1146 — `FindType("TMPro.TMP_FontAsset")` — TMP font asset resolution
40. modpack/src/MenuInject.cs:1205 — reflection on `CreateDynamicFontFromOSFont` — font creation path
41. modpack/src/MenuInject.cs:1237 — `NewGo("Rule", parent)` — separator helper
42. modpack/src/MenuInject.cs:1251 — `NewGo("BigButton", parent)`
43. modpack/src/MenuInject.cs:1269 — `NewGo("SmallButton", parent)`
44. modpack/src/MenuInject.cs:1290 — `NewGo("Card", parent)`
45. modpack/src/MenuInject.cs:1308 — `NewGo("Button", parent)`
46. modpack/src/MenuInject.cs:1325 — `NewGo("Input", parent)` — TMP_InputField host
47. modpack/src/MenuInject.cs:1340 — `NewGo("Text Area", go)` — input child
48. modpack/src/MenuInject.cs:1348 — `NewGo("Text", area)` — input text child
49. modpack/src/MenuInject.cs:1359 — `NewGo("Placeholder", area)` — input placeholder child
50. modpack/src/MenuInject.cs:1487 — `Rect(object go, float x, float y, float w, float h)` definition

### B. Pause-menu injection (NetMenus.cs)
51. modpack/src/NetMenus.cs:105 — `FindType("UI.EscMenuCanvas")`
52. modpack/src/NetMenus.cs:123 — `FindType("UnityEngine.Canvas")`
53. modpack/src/NetMenus.cs:125 — `FindType("TMPro.TextMeshProUGUI")`
54. modpack/src/NetMenus.cs:128 — `GetMethod("AddComponent", ...)`
55. modpack/src/NetMenus.cs:163 / :177 — `AddButton(__instance)` / `AddButton(menu)`
56. modpack/src/NetMenus.cs:249 — `AddButton(object menu)` definition
57. modpack/src/NetMenus.cs:292 — `SetText(label, "联机")` — native label write
58. modpack/src/NetMenus.cs:335 — `NewGo("IFZ.ModPack.CoopButton", null)` — fallback button
59. modpack/src/NetMenus.cs:345 — `Text(go, "联机", 18, 0, 0, 300, 44)`
60. modpack/src/NetMenus.cs:409 — `LowestButton(object columnT)` — placement helper
61. modpack/src/NetMenus.cs:510–533 — Show(live): reuse when `_builtForLive == live`, else `Destroy(_root)` and rebuild
62. modpack/src/NetMenus.cs:536 — `NewGo("IFZ.ModPack.CoopPanel", null)`
63. modpack/src/NetMenus.cs:537 — `Add(_root, _canvasType)` ; :538 renderMode ; :539 sortingOrder 2500
64. modpack/src/NetMenus.cs:540–541 — `EnsureScaler()` + `EnsureRaycaster()`
65. modpack/src/NetMenus.cs:543 — `NewGo("Panel", _root)` ; :546 Add image ; :550 Rect(620×780)
66. modpack/src/NetMenus.cs:552–595 — Text/Button construction (see TEXT_STRINGS)
67. modpack/src/NetMenus.cs:609 — `Refresh()` → `SetText(_statusLabel, line)`
68. modpack/src/NetMenus.cs:641–655 — EnsureScaler def; :647 FindType; :650 uiScaleMode; :651 referenceResolution; :652 matchWidthOrHeight
69. modpack/src/NetMenus.cs:657–663 — EnsureRaycaster def; :661 Add(GraphicRaycaster)
70. modpack/src/NetMenus.cs:774 — `NewGo(string, object)` definition
71. modpack/src/NetMenus.cs:806 — `NewGo("Label", parent)` — Text helper body
72. modpack/src/NetMenus.cs:840 — `FindType("TMPro.TMP_FontAsset")`
73. modpack/src/NetMenus.cs:894 — reflection on `CreateDynamicFontFromOSFont`
74. modpack/src/NetMenus.cs:911 / :914 — `Button(...)` def / `NewGo("Button", parent)`
75. modpack/src/NetMenus.cs:953 — `Rect(...)` definition

### C. Self-drawn HUD + decision overlay (ModPackHud.cs)
76. modpack/src/ModPackHud.cs:100 — `Apply(HudSection section)` definition
77. modpack/src/ModPackHud.cs:107–109 — FindType GameObject / Canvas / `UnityEngine.UI.Text`
78. modpack/src/ModPackHud.cs:116 — GetMethod AddComponent
79. modpack/src/ModPackHud.cs:119 — `Activator.CreateInstance(goType, "IFZ.ModPack.HUD")`
80. modpack/src/ModPackHud.cs:120–122 — Add Canvas; renderMode=ScreenSpaceOverlay; sortingOrder=1000
81. modpack/src/ModPackHud.cs:125–128 — CanvasScaler + GraphicRaycaster added when types resolve
82. modpack/src/ModPackHud.cs:130–135 — `NewGo("Panel")`, Parent(panel,_root), Add `UnityEngine.UI.Image`
83. modpack/src/ModPackHud.cs:142 — `Rect(panel, 0,0,0,0, 0,0, ScreenX,ScreenY, Width,hudH)` ; hudH floored at 96f (:141)
84. modpack/src/ModPackHud.cs:144–151 — optional sprite from PNG; SetColor on Image
85. modpack/src/ModPackHud.cs:154–160 — `NewGo("Label")`, Add Text, SetFont, SetColor, Rect(anchor 0,0/0,1 pivot 0,0.5)
86. modpack/src/ModPackHud.cs:161 — `CreateDecisionPanel(goType, textType, imageType, add, section)`
87. modpack/src/ModPackHud.cs:177 — `CreateDecisionPanel(...)` definition
88. modpack/src/ModPackHud.cs:182–183 — `Activator.CreateInstance(goType, "IFZ.ModPack.Decision")`, Parent(...,_root)
89. modpack/src/ModPackHud.cs:186–189 — Add Image; Rect(0.5,0 → 0.5,0, pivot 0.5,0, pos 0,170, size 760×170); SetColor alpha 0
90. modpack/src/ModPackHud.cs:192–197 — `NewGo("DecisionAccent")`, Add Image, Rect(3px wide), SetColor amber alpha 0
91. modpack/src/ModPackHud.cs:200–210 — DecisionLabel: Add Text, SetFont(size+1), supportRichText, alignment=UpperLeft, horizontalOverflow=Wrap, verticalOverflow=Overflow, Rect(-44,-28 size)
92. modpack/src/ModPackHud.cs:213 / :215–221 — SetActiveRaw(false); or restore animated-in state when text present
93. modpack/src/ModPackHud.cs:235 — `Tick(float dt)` definition — per-frame tween
94. modpack/src/ModPackHud.cs:256 — `ApplyDecisionVisual(float t)` — opacity/position/scale writes
95. modpack/src/ModPackHud.cs:276 — `SetAnchoredPosition(object go, float x, float y)`
96. modpack/src/ModPackHud.cs:285 — `SetLocalScale(object go, float scale)`
97. modpack/src/ModPackHud.cs:301 — `SetActiveRaw(bool active)` reflection Invoke on SetActive
98. modpack/src/ModPackHud.cs:314 — `RefreshDecision()` → Set(_decisionText, "text", _decision)
99. modpack/src/ModPackHud.cs:453 — `CreateDynamicFontFromOSFont` reflection inside SetFont
100. modpack/src/ModPackHud.cs:488 — `Rect(object go, 10 floats)` definition (anchorMin/Max, pivot, anchoredPosition, sizeDelta)

### D. Native clock-panel row injection (NativePanelInject.cs)
101. modpack/src/NativePanelInject.cs:42 — `Apply()` definition
102. modpack/src/NativePanelInject.cs:45–46 — FindType("UI.TimePanelCanvas") / ("TMPro.TextMeshProUGUI")
103. modpack/src/NativePanelInject.cs:53 — GetField("parent") on TimePanelCanvas
104. modpack/src/NativePanelInject.cs:60 — GetMethod AddComponent
105. modpack/src/NativePanelInject.cs:67–74 — Harmony.Patch on parameterless `Init` → InitPostfix
106. modpack/src/NativePanelInject.cs:106 — `InitPostfix(object __instance)` definition
107. modpack/src/NativePanelInject.cs:112 — `Attach(object panel)` definition
108. modpack/src/NativePanelInject.cs:118 — `Activator.CreateInstance(_goType, "IFZ.ModPack.NetStatus")`
109. modpack/src/NativePanelInject.cs:124–130 — SetParent under clock panel's `parent` Transform
110. modpack/src/NativePanelInject.cs:134 — `_addComponent.Invoke(go, _textType)` — TextMeshProUGUI row
111. modpack/src/NativePanelInject.cs:136–143 — fontSize 14; Font(); Set font; raycastTarget false; SetText(_pending)
112. modpack/src/NativePanelInject.cs:150 — `SetLine(string line)` definition — updates row text + `enabled`
113. modpack/src/NativePanelInject.cs:181 — `Font()` definition
114. modpack/src/NativePanelInject.cs:185–195 — TMP_FontAsset / CreateFontAsset / `CreateDynamicFontFromOSFont("Microsoft YaHei", 16)`

### E. Situation board (NetPatches.cs, class BoardPanel)
115. modpack/src/NetPatches.cs:1272 — `public static class BoardPanel`
116. modpack/src/NetPatches.cs:1278 — `Show(string content)` definition
117. modpack/src/NetPatches.cs:1282–1285 — Create() on first Show; Set text; SetActive(true)
118. modpack/src/NetPatches.cs:1293 — `Hide()` → SetActive(false)
119. modpack/src/NetPatches.cs:1306 — `Create()` definition
120. modpack/src/NetPatches.cs:1309–1316 — FindType GameObject/Canvas/`UnityEngine.UI.Text`; AddComponent; NewGo "IFZ.ModPack.Board"; Add Canvas
121. modpack/src/NetPatches.cs:1317–1318 — renderMode=ScreenSpaceOverlay; sortingOrder=900
122. modpack/src/NetPatches.cs:1320–1328 — "BoardText" child, Add Text, fontSize 15, SetCjkFont, supportRichText, raycastTarget false, SetColor, Rect(center, pos 0,40, size 620×340)
123. modpack/src/NetPatches.cs:1335 — `SetCjkFont(object text, int size)` definition
124. modpack/src/NetPatches.cs:1341–1350 — CreateDynamicFontFromOSFont; font-name list; Set(text,"font",f)
125. modpack/src/NetPatches.cs:1407 — `Rect(object go, 10 floats)` definition; :1410 rectTransform; :1414–1418 anchorMin/Max, pivot, anchoredPosition, sizeDelta

### F. Decision prompt text producer (DecisionPanel.cs) — no uGUI construction here
126. modpack/src/DecisionPanel.cs:39 — `public static class DecisionPanel`
127. modpack/src/DecisionPanel.cs:58 — `Push(Decision decision)` — enqueue
128. modpack/src/DecisionPanel.cs:65 — `Tick()` definition — dequeue + Alt+1..4 input
129. modpack/src/DecisionPanel.cs:123 — `Show()` → :125 `Compose(_current)` → :126 `ModPackHud.SetDecision(_text)`
130. modpack/src/DecisionPanel.cs:129 — `Compose(Decision d)` — rich-text string builder, no UI objects
131. modpack/src/DecisionPanel.cs:55 / :93 / :108 — `ModPackHud.SetDecision("")` on Reset / Expire / Choose

### G. Cross-file construction consumers (call sites of the above helpers)
132. modpack/src/NetPatches.cs:168 / :179 — `NetRecruit.Notify = PushNotice` / `NetOrders.Say = PushNotice` — notice delegates bound
133. modpack/src/NetPatches.cs:194 / :482 / :489 / :1257 — `BoardPanel.Show(NetDiag.Page(_hosting))` / `BoardPanel.Show(text)`
134. modpack/src/NetPatches.cs:200 / :490 — `BoardPanel.Hide()`
135. modpack/src/NetPatches.cs:776 / :1224 — `NativePanelInject.SetLine("")` / `NativePanelInject.SetLine(line + alert)`
136. modpack/src/NetPatches.cs:1093 / :1099 — `PushNotice(string)` / `PushNotice(string, float)` definitions
137. modpack/src/NetMenus.cs:190 / :196 — `NetMenus.ShowDiag` / `NetMenus.ShowBoard` delegates assigned in NetPatches
138. modpack/src/ModPackHud.cs:49–55 — SetSolarTerm / SetStatus / SetDecoyLine / SetNetLine → Refresh()
139. modpack/src/ModPackHud.cs:56 — `SetDecision(string text)` definition
140. modpack/src/ModPack.cs:24–26 — `new GameObject("IFZ.ModPack.Runner")` + `AddComponent<ModPackRunner>()` — root bootstrap (not UI)
141. modpack/src/LoadSpeed.cs:80 — `FindType("UI.LoadingScreenCanvas")` — loading-screen canvas type resolution
142. modpack/src/NetMenus.cs:929 — `SetText(txt, "✓ 已发送")` — transient button label write
143. modpack/src/MenuInject.cs:829 — `_coopTextProp.SetValue(_coopBtnLabel, "联机模式", null)` — periodic native-label rewrite

---

## TEXT_STRINGS

Chinese string literals grouped by file. Format: `file — line numbers — representative literal(s)`. Counts are grep hit lines. No judgment on i18n quality is made here.

1. modpack/src/MenuInject.cs — 38 lines — 12,266,296,384,395,609,618,671,672,673,680,681,683,685,689,690,691,693,694,701,703,704,794,797,798,829,908,913,914,943,945,946,968,976,997,1010,1012,1014 — e.g. "联机模式" (266/384/609/829), "和朋友一起守同一座城" (672), "三步：选玩法 → 点开始 …" (673), "开房"/"加入"/"单机" + hints (681/683/685), "房主 IP 地址"/"端口" (690/691), "正在找同一WiFi里的房间…" (693), "开始联机"/"取消"/"Esc 也可以关闭" (701/703/704), "没找到房间，请手动填地址" (794), "开房已就绪。…" (943), "保存失败："/"找不到配置文件"/"写入失败：" (968/976/997), status texts (1010/1012/1014)
2. modpack/src/NetMenus.cs — 29 lines — 15,81,292,310,345,353,552,558–561,563,569,570,572,575–577,579,580,582–584,588,591,592,595,611,929 — e.g. "联机" (292/345), "联  机" (552), "现在没有联机。…" (558–561), "关闭" (563/595), "── 查看 ──"/"── 战局 ──"/"── 给对方 ──" (569/575/582), "自检（哪一环断了）"/"态势板" (570/572), "尸潮压力 +/−"/"停战 / 开战"/"离开联机" (576/577/579/580), "送口粮 ×10"/"送弹药 ×10" (583/584), "认领刚选中的建筑，作为我的总部" (588), "未连接" (611), "✓ 已发送" (929)
3. modpack/src/NetDiag.cs — 52 lines — 40,43,44,47,49,54,61,64,70,74,75,79,81,84,86,91,94,98,105,108,114,120–122,125,128,129,133,135,136,140,142,147,150,158,162–164,169,171,175,178,180,183–185,201,216,238,246,247,260,261 — e.g. "会话"/"未连接" (40/44), "世界时钟"/"未跟随" (47/49), "B 的钱袋"/"建筑目录"/"工地"/"空闲" (54/61/70/74), "自检 N 项异常（Alt+J）" (238), "联机自检　房主/客机" (246), "全部就绪。Alt+J 关闭" (260)
4. modpack/src/NetAdopt.cs — 28 lines — 162,163,170,174,176,199,223,231,237,264,269,430–432,434,436,445,448,456,461,474,487,488,490,492,574–576 — e.g. "接管未就绪："/"附近没有可接管的建筑"/"接管失败："/"局部改造接口缺失"/"没有目标建筑"
5. modpack/src/SolarTerms.cs — 27 lines — 41–64 (24 solar-term names: "小寒","大寒","立春",…,"冬至"), 125,126,127 — "霜冻"/"无" (125), "节气 … 生长 …% 收成 …% 霜冻 …" (126–127)
6. modpack/src/NetPatches.cs — 27 lines — 198,236,240,246,249,369,383,386,389,396,415,621,624,626,628,630,632,654,656,718,777,860,1210,1211,1234,1235,1344 — e.g. "房主不需要态势板：世界就在这台机器上" (198), "正在认领这栋楼…" (249), "连接结束"/"和对方的连接断了…"/"两边 mod 版本不同…" (621–632), "正在加载房主的城市，请稍等（可能要几分钟）…" (718), "联机已断开：" (777), "B 库房 等待房主" (1234), font names "微软雅黑","SimHei" (1344)
7. modpack/src/Contracts.cs — 19 lines — 179,181,182,183,185,192,197,198,208–211,221–226,232 — e.g. "差事办成了"/"差事没赶上" (179), "按住 Alt 按 1 收下。" (183), "今日差事 · …" (197), unit words " 份"/" 发"/" 处"/" 夜" (208–211)
8. modpack/src/NetBuild.cs — 16 lines — 180,181,190,220,232,234,239,254,256,263,265,267,272,277,742,743 — e.g. "原生工地未就绪："/"没有位置"/"开工失败："/"没有建筑目录"/"工地 … % 在场 … 人"
9. modpack/src/FactionSystem.cs — 15 lines — 104–107,127–129,292,299,300,305,310,421,423,425 — e.g. "工人"/"士兵"/"老住户"/"无人" (104–107), "【…】提出诉求" (292), "让步：给 …"/"拒绝：…"/"压下：…" (299/305/310)
10. modpack/src/NetRecruit.cs — 13 lines — 158,194,201,211,215,222,273,275,278,281,288,293,301 — e.g. "这个兵营不是你的"/"已下单：你自己的兵营开始训练…"/"招兵接口未就绪"
11. modpack/src/NetNative.cs — 13 lines — 459,461,468,473,490,493,499,503,511,518,557–559 — e.g. "没有目标建筑"/"不知道要改成什么"/"原生建造 已接"
12. modpack/src/NetCatalogue.cs — 11 lines — 32,33,168,180,198,211,212,274,294,297,298 — e.g. "免费" (168/180), "材料" (198), "约 N 小时" (212), "建筑目录未载入（…）" (274), "第 N-M / Total 项　[ ] 翻页　回车选取" (297–298)
13. modpack/src/DecoySystem.cs — 10 lines — 77–81,110,121,123,153,202 — e.g. "诱饵未启用"/"未选择小队"/"弹药不足"/"诱饵还撑 … 小时，已经引走 … 波"
14. modpack/src/NetBasesPatches.cs — 10 lines — 191,192,194,200,202,222,234,238,253,256 — e.g. "没有选中建筑"/"没有归属方"/"认领失败："/"这个位置没有可认领的楼"
15. modpack/src/NetKinds.cs — 8 lines — 67–73,115 — mapping table e.g. { "Defence","防御" }, { "Food","食物" }, … ; default "其他" (115)
16. modpack/src/ModPackHud.cs — 6 lines — 92–97 — "天气有人盯着"/"天气随它去", "库房清点过了"/"库房还没清点", "夜里安稳"/"夜里有点动静"/"今夜难熬", "画面略紧"/"画面顺畅", "今日 | …"
17. modpack/src/NetPerf.cs — 5 lines — 70,77,80,81,96 — " 峰 …ms"/"还没测到"/" 均 …ms 峰 …ms"/"累计 …ms / … 次"
18. modpack/src/NetMirror.cs — 4 lines — 87,117,118,119 — "写入被拒："/"等待房主数据"/"已镜像 … 次"
19. modpack/src/NetBases.cs — 3 lines — 189,194,195 — "无基地", "房主"/"朋友" + "在"/"失守"
20. modpack/src/VersionGuard.cs — 3 lines — 41,77,81 — "人物","建筑","基地","库房","资源","建筑目录","时间" (41); "游戏版本已更新（…）" (77); "以下模块可能失效：…" (81)
21. modpack/src/DecisionPanel.cs — 2 lines — 141,146 — "（不可用）" (141); "按住 Alt 按数字选；放着不管，到日子就按最麻烦的那种算。" (146)
22. modpack/src/NetCmd.cs — 2 lines — 548,604 — "招兵未就绪"/"招小队已改为在兵营里训练（点兵营 → 创建小队）"
23. modpack/src/NetClock.cs — 2 lines — 189,190 — "房主时间 第N天 HH:00" + "（暂停）"
24. modpack/src/NetHorde.cs — 2 lines — 428,429 — "尸潮：由房主统一下发"/"已重建 N 波"
25. modpack/src/NetDiscovery.cs — 2 lines — 117,142 — "IFZ 房间"
26. modpack/src/NetOrders.cs — 2 lines — 108,132 — "（点地移动走原生入口，不再用快捷键）"/"移动命令已发给房主（N 支队伍）"
27. modpack/src/NetInputGuard.cs — 1 line — 82 — "这一步只能在房主那边做"
28. modpack/src/NetFreeze.cs — 1 line — 113 — "本机世界已暂停（一切以房主为准）"
29. modpack/src/NetPredict.cs — 1 line — 165 — "待确认 N 处"
30. modpack/src/NetView.cs — 14 lines — 63–66,73,75,112–120 — "战场态势" (63), "休战"/"交战" + color tags (64/113), "尸潮压力 x…" (65), "P 你的小队 · B 对方的队伍 · Z 尸群 · H 主基地" (73), "对手说：" (75/117), "联机[房主/客机] …" (115), "Alt+M 战场图" (120)
31. modpack/src/LoadSpeed.cs — 0 UI-visible literals inventoried; comment block at :18 references "UI.LoadingScreenCanvas.PlayIntro(Action)"
32. modpack/src/NativePanelInject.cs — 0 Chinese string literals; font name "Microsoft YaHei" at :194 is ASCII

---

## PER_FRAME

1. modpack/src/ModPack.cs:359 — `private void Update()` — root per-frame driver
2. modpack/src/ModPack.cs:362–380 — `SafeTick(...)` sequence: perf, combat, noise, infection, veterancy, rationing, security, weather, logistics, faction, disturbance, contracts, decoy, net, hud, solarterms
3. modpack/src/ModPack.cs:364 — `FrameBudget.Sample()`
4. modpack/src/ModPack.cs:365 — `PerformanceEngine.Tick(...)`
5. modpack/src/ModPack.cs:367–379 — layer `Tick` delegates (combat/noise/infection/...)
6. modpack/src/ModPack.cs:380–383 — hud delegate: `if (ModPackHud.Created) ModPackHud.Tick(Time.unscaledDeltaTime)`
7. modpack/src/ModPack.cs:385–392 — solarterm delegate; `if (Time.frameCount % 30 == 0 && ...)` refresh of status line
8. modpack/src/ModPack.cs:403 — `SafeTick(string layer, Action tick)` definition
9. modpack/src/ModPack.cs:458 — `LoadSpeedPatches.RemoveAll()` on reload path
10. modpack/src/ModPack.cs:550 — `LoadSpeedPatches.Apply(_config)` on boot path
11. modpack/src/FrameBudget.cs:79 — `Sample()` definition; :81 `Time.frameCount`; :84 rewind guard; :94 `Time.unscaledDeltaTime`; :97 EMA; :105 adjust-window; :110–111 scale hysteresis; :113 3600-frame log
12. modpack/src/FrameBudget.cs:124 — `EffectiveInterval(int interval, int priority)`; :134 `ShouldRun(...)`; :138 `frame % effective == 0`
13. modpack/src/PerformanceHooks.cs:69 — `FrameBudget.ShouldRun(interval, priority, frame)` call
14. modpack/src/PerformanceHooks.cs:76 — `FrameBudget.Configure(section)`
15. modpack/src/PerformanceHooks.cs:148 — `FrameBudget.Reset()`
16. modpack/src/PerformanceHooks.cs:156 — `if (ShouldRun(entry.Interval, entry.Priority, Time.frameCount))`
17. modpack/src/PerformanceEngine.cs:85 — `Tick(PerformanceSection p)` definition
18. modpack/src/MenuInject.cs:754 — `TickInput()` def; :758 `_openClock += Time.unscaledDeltaTime`; :759 0.2s guard; :762 Escape→Hide
19. modpack/src/MenuInject.cs:816 — `TickPlace()` def; :821 `_coopLabelClock += Time.unscaledDeltaTime`; :822 0.5s interval; :829 label rewrite
20. modpack/src/MenuInject.cs:835–836 — `_pendingFrames++`; `if (_pendingFrames < 2) return` — deferred placement
21. modpack/src/MenuInject.cs:899 — `TickRooms(float dt)` def; :902 `_roomClock += dt`; :903 1s interval; :915 SetText
22. modpack/src/NetMenus.cs:183 — `Tick(float dt)` def; :185 TickPlace; :186 TickFlashes; :189 TickInput
23. modpack/src/NetMenus.cs:202 — `TickPlace()` def (panel placement)
24. modpack/src/NetMenus.cs:627 — `TickInput()` def; :630 `_openClock += Time.unscaledDeltaTime`; :631 0.2s guard; :634 Escape→Close
25. modpack/src/NetMenus.cs:941 — `TickFlashes()` def — transient button label reset
26. modpack/src/NetPatches.cs:346 — `Tick()` def
27. modpack/src/NetPatches.cs:356–360 — per-frame fan-out: MenuInject.TickRooms/TickInput/TickPlace, LateBind, NetMenus.Tick, RefreshDiag
28. modpack/src/NetPatches.cs:363–364 — `_session.Tick(Time.unscaledDeltaTime)`; `NetView.Tick(Time.unscaledDeltaTime)`
29. modpack/src/NetPatches.cs:382 — `HostBroadcast(Time.unscaledDeltaTime)`
30. modpack/src/NetPatches.cs:385 — `NetBuild.Tick(Time.unscaledDeltaTime)`
31. modpack/src/NetPatches.cs:395 — `SyncBuildings(Time.unscaledDeltaTime)`
32. modpack/src/NetPatches.cs:397 — `NetAdopt.Tick(Time.unscaledDeltaTime)`
33. modpack/src/NetPatches.cs:407 — `_sinceDelta += Time.unscaledDeltaTime` — delta send timer
34. modpack/src/NetPatches.cs:410 — `NetPredict.Tick(Time.unscaledDeltaTime)`
35. modpack/src/NetPatches.cs:489–490 — `_diagOpen ? BoardPanel.Show(NetDiag.Page(...)) : BoardPanel.Hide()` — per-frame refresh driven by _diagClock
36. modpack/src/ModPackHud.cs:235 — `Tick(float dt)` def; :238 threshold 0.0005; :246–252 ease step; :253 deactivate
37. modpack/src/ModPackHud.cs:247 — `HudMotion.EnterSeconds` / `ExitSeconds`
38. modpack/src/ModPackHud.cs:259 — `HudMotion.Alpha(t)`; :265 `HudMotion.Slide(t)`; :266 `HudMotion.Scale(t)`
39. modpack/src/ModPackHud.cs:520 — `class HudMotion` def; :522–525 constants EnterSeconds 0.24 / ExitSeconds 0.18 / SlidePixels 26 / ScaleFrom 0.96; :533 EaseOutExpo; :540 Slide
40. modpack/src/NetView.cs:129 — `Tick(float unscaledDt)` def; :131 `_chatHold -= unscaledDt`
41. modpack/src/NetSession.cs:232 — `Tick(float unscaledDt)` def; :280 `if (_phase == Active) _link.Tick(unscaledDt)`
42. modpack/src/NetLink.cs:193 — `Tick(float unscaledDt)` def — main-thread queue pump
43. modpack/src/NetBuild.cs:493 — `Tick(float dt)` def
44. modpack/src/NetAdopt.cs:296 — `Tick(float dt)` def
45. modpack/src/NetPredict.cs:121 — `Tick(float dt)` def
46. modpack/src/CombatPatches.cs:149 — `Tick(float now, float dt, Action<object,float> apply)` def; :664 `Tick()` def; :689 `WoundSystem.Tick(now, dt, ApplyBleed)`
47. modpack/src/Contracts.cs:275 — `Tick()` def
48. modpack/src/DecisionPanel.cs:65 — `Tick()` def — called per frame per :64 comment
49. modpack/src/FactionSystem.cs:501 — `Tick()` def; :512 `DecisionPanel.Tick()`
50. modpack/src/DecoySystem.cs:320 — `Tick()` def; :325 `DecoyInput.Tick`; :328 `DecoyControl.Tick`
51. modpack/src/NoiseSystem.cs:105 / :231 / :242 — `Tick(now,dt)` def, `Tick()` def, `NoiseHeat.Tick(now,dt)`
52. modpack/src/InfectionSystem.cs:347 — `Tick()` def
53. modpack/src/LogisticsSystem.cs:224 — `Tick()` def
54. modpack/src/RationingSystem.cs:226 — `Tick()` def; :257 `RationingState.Update(...)`
55. modpack/src/SecuritySystem.cs:325 — `Tick()` def
56. modpack/src/SolarTermPatches.cs:127 — `Tick()` def
57. modpack/src/WeatherSystem.cs:219 — `Tick()` def; NightEvents.cs:342 `Tick()`; VeterancySystem.cs:388 `Tick()`

---

## RENDER_STATE

1. modpack/src/MenuInject.cs:605 — SetColor(img,"color",0.12,0.12,0.12,0.85) on fallback button
2. modpack/src/MenuInject.cs:645 — Set(canvas,"sortingOrder",2000)
3. modpack/src/MenuInject.cs:655 — SetColor(dimg,"color",0.01,0.02,0.03,0.55) dimmer
4. modpack/src/MenuInject.cs:665 — SetColor(img,"color",0.07,0.09,0.12,0.985) card
5. modpack/src/MenuInject.cs:1028 — SetColor(image,"color",...) — card-button state color
6. modpack/src/MenuInject.cs:1241 — SetColor(img,"color",0.28,0.40,0.50,0.8) — Rule
7. modpack/src/MenuInject.cs:1256 — SetColor(btnImg,"color",0.12,0.52,0.72,1f) — BigButton
8. modpack/src/MenuInject.cs:1274 — SetColor(btnImg,"color",0.18,0.24,0.30,1f) — SmallButton
9. modpack/src/MenuInject.cs:1295 — SetColor(img,"color",0.10,0.13,0.17,0.9) — Card
10. modpack/src/MenuInject.cs:1312 — SetColor(img,"color",0.16,0.28,0.42,1f) — Button
11. modpack/src/MenuInject.cs:1330 — SetColor(img,"color",0.04,0.06,0.09,1f) — Input bg
12. modpack/src/MenuInject.cs:1366 — SetColor(phComp,"color",0.45,0.50,0.55,1f) — placeholder
13. modpack/src/MenuInject.cs:1464 — `SetColor(object target,string prop,float r,float g,float b,float a)` definition
14. modpack/src/MenuInject.cs:1508 / :1512 — `SetActive(object go, bool on)` + GetMethod("SetActive")
15. modpack/src/NetMenus.cs:539 — Set(canvas,"sortingOrder",2500)
16. modpack/src/NetMenus.cs:342 — SetColor(img,0.12,0.12,0.12,0.85) fallback button
17. modpack/src/NetMenus.cs:547 — SetColor(img,0.04,0.06,0.09,0.97) panel
18. modpack/src/NetMenus.cs:918 — SetColor(img,0.16,0.28,0.42,1f) button
19. modpack/src/NetMenus.cs:997 — `SetColor(...)` definition; :1072/:1076 SetActive def
20. modpack/src/ModPackHud.cs:122 — Set(canvas,"sortingOrder",1000)
21. modpack/src/ModPackHud.cs:149 / :151 — SetColor sprite white / fallback panel alpha 0.72
22. modpack/src/ModPackHud.cs:158 — SetColor(_text,"color",0.93,0.95,0.88,1f)
23. modpack/src/ModPackHud.cs:189 / :197 / :204 — decision image/accent/text alpha 0 at build
24. modpack/src/ModPackHud.cs:206–209 — supportRichText=true; alignment=UpperLeft; horizontalOverflow=Wrap; verticalOverflow=Overflow
25. modpack/src/ModPackHud.cs:213 / :301–309 — SetActiveRaw / reflection SetActive
26. modpack/src/ModPackHud.cs:256–273 — ApplyDecisionVisual: alpha via HudMotion.Alpha; position via Slide; scale via HudMotion.Scale; reduced-motion branch pins position/scale
27. modpack/src/ModPackHud.cs:260–262 — SetColor decision image/accent/text with alpha multiplier
28. modpack/src/ModPackHud.cs:439 — `SetColor(...)` definition; :453 font creation in SetFont
29. modpack/src/NativePanelInject.cs:136–142 — fontSize 14; Set("font", font); Set("raycastTarget", false); :160 enabled = _pending.Length > 0
30. modpack/src/NetPatches.cs:1318 — Set(canvas,"sortingOrder",900)
31. modpack/src/NetPatches.cs:1323–1327 — fontSize 15; SetCjkFont; supportRichText; raycastTarget false; SetColor(0.92,0.95,0.88,0.9)
32. modpack/src/NetPatches.cs:1397 — `SetColor(...)` definition; :1299–1303 SetActive def
33. modpack/src/NetView.cs:64 / :75 — inline rich-text color tags `#9FE1CB`/`#E24B4A`/`#E8C47A` in board string
34. modpack/src/DecisionPanel.cs:134 / :140 / :148 — rich-text tags `<b>`, `<color=#E8C47A>`, `<color=#8FA3B0>` in composed text
35. modpack/src/NetMenus.cs:929 — `SetText(txt, "✓ 已发送")` transient label state

---

## LAYOUT_MATH

1. modpack/src/MenuInject.cs:35–36 — cached PropertyInfo `_sizeDelta`, `_anchoredPos`, `_pivot`, `_anchorMin`, `_anchorMax`
2. modpack/src/MenuInject.cs:116–125 — reflection resolution of sizeDelta / anchoredPosition / anchorMin / anchorMax
3. modpack/src/MenuInject.cs:451–480 — anchor-pin logic; :474 `Get(anchorT,"anchoredPosition")`; :480 `_sizeDelta.SetValue(cloneT, Vector2(w,h))`
4. modpack/src/MenuInject.cs:679 — comment text: "Panel is 680 wide => x in [-340,340] ... center = -340 + width/2"
5. modpack/src/MenuInject.cs:846–847 — `Get(_pendingClone, "anchoredPosition")`, `Get(..., "rect")` — deferred-placement reads
6. modpack/src/MenuInject.cs:858–866 — `RebuildLayout`: reflection on `LayoutRebuilder.ForceRebuildLayoutImmediate`
7. modpack/src/MenuInject.cs:878–891 — `PlaceAtCorner`: anchorMin/Max=0,0; pivot=0,0; anchoredPosition=(56,72); sizeDelta=(340,52)
8. modpack/src/MenuInject.cs:883–887 — same corner values written via cached PropertyInfo
9. modpack/src/MenuInject.cs:1219–1227 — anchorMin/anchorMax/sizeDelta/anchoredPosition writes via reflection
10. modpack/src/MenuInject.cs:1492–1497 — `Rect(...)`: anchoredPosition + sizeDelta writes
11. modpack/src/MenuInject.cs:1487 — `Rect(object go,float x,float y,float w,float h)` definition
12. modpack/src/NetMenus.cs:44–45 — cached `_anchorMin`,`_anchorMax`,`_pivot`,`_sizeDelta`,`_anchoredPos`
13. modpack/src/NetMenus.cs:145–149 — reflection resolution of anchors/size/position
14. modpack/src/NetMenus.cs:372–390 — clone placement; :384 anchoredPosition read; :390 sizeDelta write
15. modpack/src/NetMenus.cs:479–480 — `_sizeDelta.GetValue(rectT,null)` — height read
16. modpack/src/NetMenus.cs:953–962 — `Rect(...)` def; :959/:960 anchors 0.5; :962 sizeDelta
17. modpack/src/ModPackHud.cs:141 — `float hudH = section.Height < 96f ? 96f : section.Height` — height floor
18. modpack/src/ModPackHud.cs:142–143 — Rect(panel, 0,0,0,0, 0,0, ScreenX,ScreenY, Width,hudH)
19. modpack/src/ModPackHud.cs:160 — Rect(label, 0,0,0,1, 0,0.5, 58,0, 360,0)
20. modpack/src/ModPackHud.cs:188 — Rect(_decisionRoot, 0.5,0, 0.5,0, 0.5,0, 0,170, 760,170)
21. modpack/src/ModPackHud.cs:196 — Rect(accent, 0,0,0,1, 0,0.5, 0,0, 3,0)
22. modpack/src/ModPackHud.cs:210 — Rect(label, 0,0,1,1, 0.5,0.5, 0,0, -44,-28)
23. modpack/src/ModPackHud.cs:276–283 — SetAnchoredPosition via Vector2 reflection
24. modpack/src/ModPackHud.cs:285–292 — SetLocalScale via Vector3 reflection
25. modpack/src/ModPackHud.cs:488–501 — Rect 10-arg helper def writing anchorMin/Max, pivot, anchoredPosition, sizeDelta
26. modpack/src/NetPatches.cs:1328 — Rect(label, 0.5,0.5, 0.5,0.5, 0.5,0.5, 0,40, 620,340)
27. modpack/src/NetPatches.cs:1407–1418 — Rect 10-arg helper def; :1410 rectTransform; :1414–1418 anchorMin/Max, pivot, anchoredPosition, sizeDelta
28. modpack/src/NetMenus.cs:650–652 — scaler referenceResolution 1920×1080; matchWidthOrHeight 0.5
29. modpack/src/MenuInject.cs:729–731 — same scaler values (1920×1080, 0.5)
30. modpack/src/NetView.cs:79–87 — `Put(grid,x,z,hqX,hQZ,ch)`: dx/dz bounds check ±BoardSpanMeters/2; col/row from rounded ratios; :68–72 grid rows emitted
