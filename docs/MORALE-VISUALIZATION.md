# 士气可视化：接入方案

目标：让玩家**看见**“人心快撑不住了”，并且在界面里直接知道该做什么，而不是等效率掉了才去翻面板。

边界：`Mood` 是整体心情（影响工作效率、出生率），`Faction` 忠诚是派系政治（罢工、让步）。
两者不要重复扣分——本方案只读 Mood，不新增惩罚。

---

## 一、数据源（全部为真实成员）

`decompiled/Ifz/Gameplay/Mood/MoodController.cs`

| 成员 | 类型 | 用途 |
|---|---|---|
| `CurrentMood` | `static float` | 当前心情值，HUD 阈值判断 |
| `CurrentMoodLevel` | `int` | 档位，事件卡只在“掉档”时弹 |
| `GetCurrentMoodLevelName()` | `string` | 档位中文名，直接上屏 |
| `GetCurrentMoodLevelDescription()` | `string` | 面板一句话解释 |
| `GetCurrentWorkersEfficiencyModifier()` | `float` | “效率 -18%” 的真实来源 |
| `GetBirthRateModifier()` | `float` | “出生 -12%” |
| `MoodModifiers` | `List<MoodModifier>` | 原因列表（负向排前） |
| `OnMoodLevelChanged` / `OnMoodChanged` | `event Action` | 掉档触发 |

关键点：`CurrentMood` 是 **static**，HUD 每帧读它不需要解析实例；
其余成员需要实例，用 `GameBridge.Resolve("Gameplay.Mood.MoodController")` 取一次并缓存。

---

## 二、UI 三层，按性价比排序

### L1：HUD 一行（零新资产，半天）

只在**低档**出现，正常时不占屏：

```
人心不稳 · 疲惫 · 效率 -18%
```

- 位置：`ModPackHud.SetDamageLine` 同级的新行，或直接复用状态行（`SetStatus` + 4 秒 hold）。
- 触发条件：`CurrentMoodLevel <= 1`（用配置里的档位阈值，别硬编码）。
- 文案里**不出现**系数名、枚举名，只给结论和后果。

### L2：接管原生士气面板（零新资产，收益最大）

原版悬浮面板已经存在：`MoodCanvas`（`CanvasViewsContainer.MoodCanvas`，Zenject 单例），
字段包含 `_moodText`、`_moodDescriptionText`、`_modifiersHeader`、`_effectsHeader`、
`_workersEfficiencyModifierLabel`、`_birthRateModifierLabel`。

做法：Harmony **postfix** `MoodCanvas.OnPointerEnter`（public，`IPointerEnterHandler`），
在原版填完文本之后追加两段：

1. **为什么**：从 `MoodModifiers` 里取负值最大的 3 条，拼成“住处挤、吃得太差、连着两晚没睡好”。
2. **怎么办**：按原因映射一句动作（加住房 / 补口粮 / 停一晚夜班）。

这样位置、字体、交互、层级全部原生，不新增 prefab，也不怕 UI 缩放。
风险：字段是 `private`，反射拿不到就整段跳过（面板保持原样），不抛异常。

### L3：世界内头顶图标（要美术，最后做）

`MoodIndicatorVisualLevel` 已经是 `{ trend, icon, color }` 的映射表，
说明原版本来就有“头顶显示趋势”的意图。要做需要：

- 一个 world-space canvas + 图标池（≤ 人口数，按距离剔除）
- 直接用 `MoodIndicatorVisualLevel.color` 做底色，避免新画图标

这条**不建议第一版做**：没有实机无法验证遮挡、缩放、层级，容易做出来一团糊。

---

## 三、让玩家“感觉到”的关键：掉档弹卡

只显示数字不够，要有一个**事件**。复用现有 `DecisionPanel`（原生按钮，已有）：

- 订阅 `OnMoodLevelChanged`；记录上一次档位，只有**下降**才触发，回升不弹。
- 卡片：标题“人心散了”，正文列出前两条原因，选项：
  - 「今晚加餐」：扣口粮，心情 +X
  - 「放假半天」：停生产，心情 +Y
  - 「先扛着」：不扣资源，效率继续掉
- 每个档位只弹一次（按 `level+day` 去重），避免反复骚扰。
- 结算复用 `NightEvents` 的资源交换模式：先检查够不够，不够就只显示“没做成”，不发免费资源。

---

## 四、实施顺序与验收

| 步骤 | 内容 | 状态 |
|---|---|---|
| 1 | `MoraleView`：读 `CurrentMoodLevel` / 效率，HUD 低档提示 | **已实现**（`src/MoraleView.cs` + `ModPackHud.SetMoraleLine`） |
| 2 | `MoodCanvas.OnPointerEnter` postfix 追加原因/建议 | **已实现**（绑定失败自动降级为只有 L1） |
| 3 | 掉档事件卡（`OnMoodLevelChanged` → `DecisionPanel`） | 未实现 |
| 4 | 基地头顶气泡（形态 1，世界空间画布） | **已实现**（`src/MoraleBubble.cs`） |

已实现部分的细节：

- HUD 行只在 `CurrentMoodLevel <= 1` 时出现；文案 `人心不稳 · 疲惫 · 效率 -18%`，最差档写「濒临崩溃」而不是数字。
- HUD 面板默认只够 5 行，所以 `ModPackHud.Compose` 按紧急度裁剪：节气最先让位，其次士气；状态、联网、破损优先保留。
- 面板追加两行：`为什么：住处挤、吃得太差` 和 `怎么办：补口粮，或把配给调回正常。`，最多三条原因，已在文本里带 `为什么：` 标记，重复触发不会叠加。
- 只读：不写 `_currentMood`，也不调 `AddModifier`，惩罚完全留给原版。

L3（形态 1：基地气泡）实现细节：

- 只做**一个**气泡，锚在 `HqController.MainHeadquarter.Position + 8m`。原版心情是全局值，
  做成全员头顶图标是假精度，人一多就糊。
- 世界空间 Canvas，`renderMode = WorldSpace`，`localScale 0.01`（220×64 → 2.2m×0.64m），
  每帧把 `transform.rotation` 设成相机旋转，任意视角都不会看成一条线。
- 距离：180m 外不显示，120m 起淡出，60m 内不缩；缩放下限 0.55，避免远处变成一根针。
- 配色：疲惫 = 琥珀 `(1.00, 0.62, 0.18)`；濒临崩溃 = 红 `(0.92, 0.22, 0.18)` + 呼吸动画
  （0.85–1.0，三角波，不依赖 `Mathf.Sin`）。
- 文字：`人心不稳 · -18%` / `濒临崩溃`，用 UI.Text + 系统中文字体，禁止折行。
- 生命周期：档位回升立即隐藏；关 mod / 重载销毁根对象；对象被场景带走后下次 Tick 自动重建。

## 五、风险与回退

- **反射字段改名**：`MoodCanvas` 字段是私有序列化字段，游戏更新可能改名；所有绑定失败必须静默降级到 L1。
- **重复惩罚**：只读 Mood，不写 Mood；加餐/放假的效果走 `AddModifier`（原版接口），不直接改 `_currentMood`。
- **刷屏**：事件卡按档位去重；HUD 行只在低档显示，且总行数硬上限 5。
- **性能**：`CurrentMood` 是 static，每帧读无成本；原因列表只在面板打开时算。

## 六、尚未验证

- `MoodCanvas.OnPointerEnter` 在实机上的调用时机（是否需要 `OnEnable` 兜底）
- 低档阈值与现有 `MoodConfig` 档位的对应关系（需读实机配置资产；当前按 `CurrentMoodLevel <= 1` 判断）
- 面板追加两行后是否会被原版文本区域裁切（当前只保证不重复追加）
