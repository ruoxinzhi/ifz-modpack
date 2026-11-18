# IFZ.ModPack 系统清单（Stage 13–20：非战斗玩法扩展）

此前三层是「配置平衡 / 战斗深度 / 帧预算」。Stage 13 起是**独立模拟系统**：它们各自持有状态、按游戏时间推进、并把结果写回游戏的真实数值与实体，而不是改一个静态倍率。Stage 14 补上两条长期空白：**把地图打下来的长期收益**（安全度）与**人是会变的**（专精与小队协同）。Stage 15 把**天气**从贴图变成环境变量，并给**物资**加上天气驱动的需求侧：供暖烧燃料、热浪烂存粮。

所有系统都在 `IFZ.ModPack/modpack.json` 里独立成段，`Enabled=false` 即刻卸载（`Reload()` 会 `UnpatchAll` 并清空状态）。

---

## 1. 噪音与热度 `Noise`

**问题**：原版里枪声和尸潮没有任何因果关系。玩家可以在基地门口打空一整个弹匣，世界毫无反应。

**机制**
- 每次攻击都经过 `CharacterFightHandler.TryRemoveAmmo`，钩子按武器类型记录噪音：枪械 `NoisePerShot`，近战 `NoisePerMelee`。
- 热度按游戏小时衰减（`DecayPerHour / HourLengthInGts`），上限 `MaxHeat`。
- 热度写回 `SwarmSpawner.GetAggroPoints()`：尸潮规模 ×`(1 + heat × AggroBonusPerHeat)`，封顶 `MaxAggroBonus`。
- 热度同时加到夜袭概率：`RaidChancePerHour + heat × RaidChanceBonusPerHeat`，封顶 `MaxRaidChanceBonus`。

**玩家可感知的结果**：连续开火 → 下一波更大、夜里更容易被敲门；改用近战/点射 → 热度降下来。这是「打得起但惹不起」的取舍。

配置要点：`NoisePerShot=6`、`DecayPerHour=4`、`AggroBonusPerHeat=0.012`、`MaxAggroBonus=1.2`、`MaxRaidChanceBonus=0.30`。

---

## 2. 感染与恶化 `Infection`

**问题**：原版疾病只在日落按抽象来源掷骰；被丧尸咬伤不会留下任何后果，药品在战斗中也没有意义。

**机制**
- `CharacterFightHandler.GetDamage` 是「攻击者 → 受害者」唯一能同时拿到两端的位置。攻击者为 `Infected`、受害者为玩家阵营时，按 `BiteChancePerHit` 传播。
- 感染分三段：**潜伏**（`IncubationHours`，无症状）→ **发热**（严重度按 `1/HoursToDeath` 每小时上涨，发热期间工作效率 ×`(1 - severity × EfficiencyPenalty)`，并且每小时按 `HpDrainPerHourFraction × maxHp × severity` 掉血）→ **死亡**（severity ≥ 1，`Character.Kill(Sickness)`）。
- 治疗：每 `DrugCheckHours` 小时检查一次仓库 `res_drugs`，有药就消耗 1 份并让严重度 −`DrugCureSeverity`；严重度低于 3% 视为痊愈。
- 轻症（severity < 0.6）每小时有 `NaturalRecoveryChancePerHour` 自愈概率。

**玩家可感知的结果**：被咬不是掉一格血，而是接下来两天的工作效率和血量都在往下走；药品从「摆设资源」变成必须囤的战备。

配置要点：`BiteChancePerHit=0.16`、`IncubationHours=4`、`HoursToDeath=36`、`DrugCureSeverity=0.35`。

---

## 3. 老兵与战斗压力 `Veterancy`

**问题**：原版经验只喂技能 UI；活过二十波的老兵和第一天的新兵射击完全一样，挨打也没有心理成本。

**机制**
- **击杀记账**：`CharacterFightHandler.OnSuccessfulAttack` 后检查目标是否真的死亡，给攻击者记 1 杀。
- **军衔**：`Rank1/2/3Kills` 三档，每级 +`DamageBonusPerRank` 伤害（写回 `GetDamage`）。
- **压力**：`Character.ReceiveDamage` 每受一次伤按「损失血量比例 × `StressPerDamageFraction`」累积，上限 `MaxStress`。
- **崩溃**：压力 ≥ `ShellShockAt` 触发 `ShellShockSeconds` 的「炮击休克」，期间 `CanAttackThisFrame` 直接返回 false（打不出子弹），压力同时 ×0.6。
- **恢复**：不在挨打时按 `StressDecayPerHour` 自然回落；高压力同时降低工作效率（`StressEfficiencyPenalty`）。

**玩家可感知的结果**：老兵越打越强，但不能无限顶——连续硬仗会把士兵打崩，需要轮换休整。

配置要点：`Rank1/2/3Kills=3/9/20`、`DamageBonusPerRank=0.07`、`ShellShockAt=80`、`ShellShockSeconds=10`。

---

## 4. 自动配给 `Rationing`

**问题**：殖民地会在玩家打仗时悄悄断粮，唯一手段是手动开法条。

**机制**
- 每 `CheckHours` 小时读一次仓库（`res_food_rations + res_cans`）与市民数，算出「还能吃几天」。
- 三档：`≥ DaysForFullRations` 正常；`≥ DaysForHalfRations` 半份；更低则四分之一份。
- 半份/四分之一份分别把 `LawsController.GetConsumptionModifier` 压到 `HalfConsumption / QuarterConsumption`（用 `Math.Min`，不会覆盖更严格的手动法条），同时把工作效率乘 `HalfEfficiency / QuarterEfficiency`。
- 库存恢复后自动回到正常档。

**玩家可感知的结果**：饥荒不再是瞬间团灭，而是「吃得少、干得慢」的慢性压力；玩家有窗口去搜刮或贸易。

配置要点：`DaysForFullRations=6`、`DaysForHalfRations=3`、`QuarterConsumption=0.40`、`QuarterEfficiency=0.75`。

---

## 5. 事件导演 `Events`

**问题**：原版压力是单向的（尸潮变大，你去打），殖民地本身永远不会「发生事情」。

**机制**：每 `MinDaysBetweenEvents`–`MaxDaysBetweenEvents` 天，在 `EventHour` 点抽一张牌（权重可调）：

| 卡 | 效果 | 实现 |
|---|---|---|
| `SupplyDrop` 空投 | +`SupplyFoodAmount` 口粮、+`SupplyDrugsAmount` 药品 | 写入 `StockroomsController.Container` |
| `HerdSurge` 尸潮涌动 | 立即生成一波尸潮 | `GameplayPatches.SpawnSwarmNow()` 走游戏自己的 `SpawnSwarm` |
| `Outbreak` 爆发 | 随机 `OutbreakVictims` 名市民直接进入感染（跳过潜伏） | `InfectionControl.Infect` |
| `Reprieve` 喘息 | `ReprieveHours` 小时内不组织夜袭；热度清零 | `ThreatDirector.Suppress` |
| `ColdSnap` 寒潮 | `ColdSnapHours` 小时内工作效率 −`ColdEfficiencyPenalty`，食物消耗 +`ColdConsumptionBonus` | 效率/消耗 postfix |

另外：**击退一波尸潮**（`SwarmSpawner.OnSwarmDestroyed`）会给 `ReprieveAfterDefenceHours` 小时的安静窗口并清空热度——防守成功终于有回报。

配置要点：`MinDaysBetweenEvents=2`、`MaxDaysBetweenEvents=4`、`EventHour=9`、五张牌权重 `1.0/1.2/0.7/0.9/0.7`。

---

## 6. 领地清剿与安全度 `Security`（Stage 14）

**问题**：原版清掉巢穴只给一次情绪加成，地图照样在墙外刷同样的尸潮——打下来和没打下来，长期没有区别。

**机制**：每清掉一个 **感染者/匪徒巢穴**（`HideoutsController.OnHideoutClearedOut`，玩家自己的巢穴易手不算），殖民地获得 `PerLairCleared` 的**安全度**（上限 `SecurityCap`）。安全度做三件事：

| 作用 | 落点 | 公式 |
|---|---|---|
| 尸潮变小 | `SwarmSpawner.GetAggroPoints` postfix | ×(1 − 安全度比 × `MaxAggroReduction`) |
| 全殖民地效率提升 | `MoodController.GetCurrentWorkersEfficiencyModifier` postfix | ×(1 + 安全度比 × `MaxEfficiencyBonus`) |
| 夜袭被「劝退」 | 威胁导演出手前 `SecurityPatches.TryAbsorbRaid()` | 概率 = 安全度比 × `RaidCallOffChance`，成功后扣 `RaidCallOffCost` |

**代价**：安全度每天按 `DecayPerDay` 衰减（清过的地方会「变旧」）；真被尸潮打进来一次扣 `RaidBreachPenalty`。所以「清一片 → 回去守墙」是亏的，必须持续清。

**读档**：`SeedFromCleared` 用 `GetAllClearedHideoutsCount()` 按已清巢穴数补算初始安全度，不会每次进存档从 0 开始。

配置要点：`PerLairCleared=0.18`、`DecayPerDay=0.05`、`MaxAggroReduction=0.45`、`MaxEfficiencyBonus=0.12`、`RaidCallOffChance=0.35`。

## 7. 幸存者专精与小队协同 `Specialization`（Stage 14）

**问题**：原版技能是全员的通用百分比图标，一个打了七天枪的人和一个新兵除了图标没区别；队伍怎么组也不影响战斗。

**机制**：按**实际行为**定角色（每人一份行为账本，键仍是 `Health` 实例）：

| 角色 | 触发条件 | 效果 |
|---|---|---|
| `Sharpshooter` 精准射手 | 远程击杀 ≥ `KillsToSpecialise` 且多于近战击杀 | ≥`LongRangeMeters` 伤害 +`LongRangeBonus`；≤`CloseRangeMeters` 伤害 −`CloseRangePenalty`；近战无加成 |
| `Breacher` 突击手 | 近战击杀 ≥ `KillsToSpecialise` 且多于远程击杀 | 近战伤害 +`BreacherMeleeBonus`，受伤 −`BreacherIncomingReduction` |
| `Anchor` 坚守者 | 累计挨打 ≥ `HitsToAnchor`（不分击杀） | 受伤 −`AnchorIncomingReduction`——就是放在栅栏上那个位置的人 |

**小队协同**：通过 `Character.IGroup → Group.Characters` 扫描同队成员的专精，不同专精每多一种，全队伤害 +`SquadSynergyBonus`（最多 `SquadSynergyMaxRoles` 种）。扫描结果按队伍缓存 5 秒游戏时间，不会每发子弹都走一遍反射。

落点：`CharacterFightHandler.GetDamage`（攻击方加/减益 + 协同）、`Character.ReceiveDamage`（受伤减免 + 记挨打）、`CharacterFightHandler.OnSuccessfulAttack`（记击杀，且只在目标确实死亡时）。

配置要点：`KillsToSpecialise=5`、`HitsToAnchor=30`、`LongRangeBonus=0.22`、`CloseRangePenalty=0.10`、`BreacherMeleeBonus=0.25`、`AnchorIncomingReduction=0.18`、`SquadSynergyBonus=0.05`。

## 8. 天气与环境变量 `Weather`（Stage 15）

**问题**：原版把天气当纯视觉系统。温度、云量、降水、风速、季节全部在算，但只喂给天空 shader 和 UI——`WeatherPanel` 甚至对玩家明示「高温/低温影响生产效率」，而 `Character.WorkerEfficiencyModifier` 只走情绪，**整个代码库里没有任何温度→效率的消费者**（F-007）。所以暴雪天和晴天，殖民地干活一样快。

**环境模型**（`EnvironmentModel`，每 `SampleSeconds` 采样一次，只读 `WeatherController.CurrentWeather`）：

| 派生量 | 来源 | 含义 |
|---|---|---|
| `Cold` / `Heat` | 温度斜坡（`ColdTemperature=6℃` 起，`ColdSpan=20` 到顶；`HeatTemperature=26℃` 起） | 冷不冷 / 热不热 |
| `Storm` | 降水 ≥ `LightningPrecipitation` 且云量 ≥ `HeavyCloudsPercent` | 是否暴雨 |
| `Wet` / `Wind01` | 降水、风速（20 m/s 归一） | 潮湿、风 |
| `Regime` | 上面几项 | `clear / overcast / rain / snow / storm / freeze / blizzard / heatwave`，日志里能直接看出当前状态 |
| `Night` | `TimeController.SunriseHour / SunsetHour` | 是否天黑 |

**四个真实落点**：

| 作用 | 落点 | 说明 |
|---|---|---|
| 极寒/酷热降低工作速度 | `Character.WorkerEfficiencyModifier` postfix | 满冷 −`ColdEfficiencyPenalty`（20%）、满热 −`HeatEfficiencyPenalty`（12%），有燃料供暖可抵消（见 §9） |
| 暴雨掩盖枪声、大风把声音送远 | `SwarmSpawner.GetAggroPoints` postfix | 暴雨 ×(1−0.30)，满风 ×1.18（独立 Harmony id，与热度/天数/安全度**乘法叠加**） |
| 寒冷潮湿让咬伤更容易得手 | `InfectionSystem` 的咬伤判定乘 `EnvironmentModel.InfectionRisk` | 满冷 +35%、满湿 +20% |
| 暴雪让枪械哑火 | `CharacterFightHandler.CanAttackThisFrame` prefix | 仅 `Snowing && Cold≥0.5` 时按 `MisfireChance=10%` 跳过一帧；近战不受影响 |

## 9. 供应链：供暖与腐败 `Logistics`（Stage 15）

**问题**：物资只有「产出/消耗」两个方向，天气不对库存提任何要求——你可以空着油箱过冬，也可以在三伏天囤一仓鲜肉。

**机制**（每小时结算一次，全部是真实容器操作）：

- **供暖**：气温低于 `HeatingStartTemperature=10℃` 开始要烧，`HeatingFullColdTemperature=-12℃` 达到满负荷。每小时按 `FuelPerHour=0.45` 烧 `res_fuel`，不够就按 `WoodPerHour=1.10` 折算烧 `res_wood`。烧到的那部分比例就是 `LogisticsState.HeatingCoverage`（0–1），天气层用它把寒冷的工作惩罚抵消掉——**燃料断了，效率才开始掉**。
- **腐败**：气温高于 `SpoilageStartTemperature=20℃` 时，口粮/鲜肉/蔬菜/谷物按 `SpoilagePerDegreePerDay=0.6%/度/天` 腐败（封顶 `MaxSpoilagePerDay=6%/天`），直接 `TryRemoveResource` 从仓库扣。冷天完全不腐（外面就是冰柜）。
- 每次结算都写日志：`logistics | fuel=.. wood=.. heat=..% spoiled=.. short=../..`；覆盖率跌破 `LowCoverageWarning=50%` 时单独告警一次。

配置要点：`FuelPerHour=0.45`、`WoodPerHour=1.10`、`SpoilagePerDegreePerDay=0.006`、`MaxSpoilagePerDay=0.06`。

---

## 10. CPU 性能层（Stage 17）

这不是"关几个画质开关"。游戏后期卡的那一半在 **CPU 模拟侧**：`GameManager.Update` 每帧驱动 22 个控制器，每个角色还有自己的 `CustomUpdate`；寻路是托管的 `AstarPathfindingProject`。玩家说"降画质也没用"恰好印证瓶颈不在显卡。

| 机制 | 落点 | 为什么是真的 |
|---|---|---|
| **自适应帧预算** `FrameBudget.cs` | 每帧读 `unscaledDeltaTime` 做 EMA，超预算就把全局 `Scale` 上调（1→MaxScale），所有节流层按 priority 拉长间隔；帧时间回落再逐档恢复（±25% 滞回带，30 帧冷却） | 不是固定"每 N 帧"，是机器越吃力退得越多；priority 0 永不退让、1 加法、2 乘法 |
| **官方单位分频** | 反射写 `Gameplay.Units.Characters.UpdateFrameProvider.MaxFrames`（原版 15） | 游戏自己的控制台命令 `SetCharactersUpdateDivider` 写的就是同一个字段，有 `Character.CustomUpdate` / `GroupMovement` 等真实消费者。不是 placebo |
| **14 条安全节流白名单** | `PerformanceHooks.FrameSkipPrefix` 按 `Type.Method` 挂 Harmony bool prefix | 4→14 条：成就轮询、通知、输入提示、鸟群、路径线预览、移动动画值、迷雾观察者计数、遥测采样、炮塔动画、UI 闪烁等 |
| **A\* 重寻路去抖** | `Movement.Repath` prefix，按实例记绝对 `GameplayTime` | 同一单位在 `MinRepathIntervalGts` 内重复要路径直接跳过；正常 5 秒一次不会触发，只在多系统同时要求重算时省掉重复 |
| **重渲染组件重扫** | `PerformanceEngine.Tick` 每 N 秒重新 `FindObjectsOfType` 并禁用 | 场景切换后新生成的雾/后处理不会再偷偷跑起来 |
| 画质档 | `PerformanceEngine.Apply` 原有 | LOD bias / 阴影距离 / 抗锯齿 / 目标帧率 / 禁用体积雾与 Beautify |

**一条铁律**：`FrameSkips` 里只能放**纯表现**，或**用 `(GameplayTime - lastTime)` 绝对差值**判定的队列。凡是用 `Time.deltaTime` / `GameplayDeltaTime` **累加**的方法一律排除——跳掉那些帧等于把游戏时间拨慢，不是省 CPU。`EventsLimiter`、`ImmigrantsSpawner`、`LawsController`、`MoodController`、`TimeController`、`CitizensController`、`Character`、`Group` 等全部被明确排除，`build_presets.py` 里有完整清单。

**可调**（`Performance` 段）：`AdaptiveFrameBudget` / `BudgetTargetMs=16.7` / `BudgetMaxScale=4` / `BudgetAdjustFrames=30`、`CharacterUpdateDivider`（0=不动）、`MinRepathIntervalGts`（0=关）、`HeavyComponentRescanSeconds`、`FrameSkips[].Priority`。四套预设：complete/hardcore=20 分频、performance-first=30 分频且开重扫、vanilla-plus 全关。

**边界**：能削 CPU 模拟开销，削不了 GPU、内存、着色器、原生崩溃。草地/植被渲染那条仍无解（Built-in 管线，Shader 编译在 `resources.assets` 里）。

## 11. 二十四节气 `SolarTerms`（Stage 18）

用游戏**自带的 365 天年历**（`TimeController.DayOfYearInGame`）划分 24 个节气，不是自己造历法。`DayOfYearInGame` 是实例属性，通过 `WeatherController._timeController` 反射读（Zenject 项目容器解析不到场景对象）。

**真实影响的链路**（两个 postfix，都有核实过的消费者）：

| 钩子 | 游戏里的真实效果 |
|---|---|
| `ProductionWork.GetCurrentTemperatureEfficiency` postfix | `ProductionWork.cs:489` 用这个值推进 `CurrentProductionTime`，即**农田生产周期速度**；`NeedsPanel` / `ProductionBar` 的 tooltip 也读它 |
| `ProductionData.GetProfitPairs` postfix | `ProductionWork.cs:609` `ProduceResources` 用它决定**实际收成数量**；UI 面板调用同一方法，所以显示的产量是节气调整后的真值 |

两者都是 **postfix**（F-006 教训：prefix 写 `__result` 会被原方法覆盖）。`GetProfitPairs` 每次返回新 list，改元素不会污染共享资产。

**农事曲线**不是正弦波：冬季休眠（生长 0.20）、春季两个播种窗口、立夏/小满峰值（1.25）、大暑热浪回落（0.80）、处暑第二季收成（1.20）、霜降起霜冻敏感。低温叠加霜冻会进一步减产（`FrostTemperatureC=2℃`）。**温室免疫**（按 `GreenhouseAppearance` 识别），所以造温室有真实收益。只缩放 `res_grain` / `res_vegetables`，弹药、罐头、工坊完全不受影响。

节气切换会写日志 `solar term changed | day=.. | 节气 .. 生长 ..% 收成 ..% 霜冻 ..`，并刷新 HUD。日历回退（读旧档）会无条件重锚，不会停摆。

## 12. UI 与素材：能改到什么程度（Stage 18 结论）

游戏 UI 是 **uGUI（`UnityEngine.UI`）+ TextMeshPro + UnityUIExtensions**，不是 IMGUI。游戏没有 `AssetBundle.LoadFromFile`，UI 预制体和图集都打包在 `resources.assets` 里 —— 所以**外部 prefab 塞不进去**，但这不等于不能改 UI。

| 能力 | 结论 | 做法 |
|---|---|---|
| **新增 UI 元素** | ✅ 可行，已实装 | `ModPackHud.cs` 全反射创建 `Canvas` → `CanvasScaler` / `GraphicRaycaster` → `Image` 面板 → `Text`，`ScreenSpaceOverlay` + `sortingOrder=1000`，`DontDestroyOnLoad`。不引用任何 uGUI 类型编译，因此离线宿主也能编译测试 |
| **新增美术素材** | ✅ 可行，已实装 | `Texture2D.LoadImage(任意 PNG)` → `Sprite.Create` → 赋给 `Image.sprite`。`modpack/assets/solar-term.png` 是随包发的一张 430×56 底板，安装器复制到 `<game>/IFZ.ModPack/assets/`。**不用重打图集、不用替换游戏文件** |
| **中文字形** | ✅ 可行 | `Font.CreateDynamicFontFromOSFont("Microsoft YaHei", 15)`，不依赖游戏字体资产 |
| **替换现有 UI 素材** | ✅ 可行（提供能力，默认不启用） | `ModPackHud.TryReplaceSprite(target, member, png)`：拿到游戏 ScriptableObject / `Image` 实例后反射写 `sprite` 字段。例如 `SeasonDaytimeSpritesData.SeasonsDaytimeData[season].daySprite`（季节时钟图标）即可换成自定义图 |
| **改现有 UI 文本** | ✅ 可行 | 两条路：`StreamingAssets/Languages/*.csv` 加行（官方本地化），或 `LEManager.Get(key)` 的 postfix；也可用 Harmony patch `ClockUI` / `ProductionBar` 等方法 |
| **新增剧情/任务 UI** | ✅ 可行 | 事件系统 JSON 数据驱动（见下节调研），文本走 CSV |
| **新增过场动画 / 配音 / 3D 模型** | ❌ 不可行 | FMOD bank、模型、NavMesh 绑定都在打包资源里，没有热替换路径 |

**当前 HUD 内容**（左上）：第一行 `节气 <名> 生长 x% 收成 x% 霜冻 有/无`，第二行 `mod | 天气 开 物资 开 安全度 x.xx 帧预算 xN`。配置段 `Hud` 可关、可调位置/字体/图标。

**边界**：反射创建 UI 依赖游戏进程里存在 `UnityEngine.UI` 程序集（已确认存在）；离线合成宿主找不到这些类型时会 WARN 一次并静默跳过，所以回归测试只验证文本逻辑，不验证像素。真机渲染效果需要进游戏看。

## 13. 远征层：越深越险，越险越肥 `Expedition`（Stage 19）

**问题**：原版的世界地图远征是一张平的难度表——离基地两公里的格子和门口那一格掷同样的尸潮，暴雪天和晴天搜刮一样快，小队走回来毫发无伤。于是"往外推天线"只是地图填色，不是取舍。

**机制**（六个钩子，全部挂在真实方法上）：

| 环节 | 落点 | 真实消费者 |
|---|---|---|
| 深度 | `HqController.MainHq.Position` 到格子的距离 ÷ `ExpeditionGrid.TileWorldSize` | 深度 = 距离 / 格子世界尺寸，按 `TilesPerDepthStep` 折档 |
| 尸潮概率 | `ExpeditionConfig.SpawnHorde` postfix | 原版掷骰失败时，按深度追加一次额外的生成判定 |
| 尸潮人数 | `ExpeditionConfig.GetRandomHordeMembersCount` postfix | 深度每档 +15%，恶劣天气再 +25%，封顶 |
| 搜刮时长 | `ExpeditionTilerTile.GetScavengeWorkVolume` postfix | 深度每档 +5%，恶劣天气 +30%，每多一名队员 −6% |
| 战利品 | `ExpeditionTilerTile.AddResourceWithIcon` prefix | 深度每档 +10%，恶劣天气 −20%，直接改入箱数量 |
| 归队代价 | `ExpeditionTilerTile.OnScavengeFinished` postfix | 每名队员按深度/军衔掷伤；受伤者按 `InfectionChanceOnInjury` 转入现有感染系统 |

**玩家可感知的结果**：
- 把天线往前推一格，下一趟更肥，但回来的尸潮更大、路上更久；
- 暴雪天出门，搜刮慢三成、战利品少两成，但尸潮也更容易撞上；
- 老兵（`VeterancyControl` 军衔）回来的伤更少；新兵跑远路是真会死人；
- 受伤走 `Health.SubtractHp`，感染走 `InfectionControl.Infect`，没有另造一套生命系统。

**配置要点**（`Expedition` 段）：`TilesPerDepthStep=2`、`MaxDepthSteps=8`、`DepthLootPerStep=0.10`、`MaxLootBonus=0.80`、`InjuryChanceBase=0.10`、`InjuryChancePerStep=0.02`、`InjuryHpFraction=0.15`。`vanilla-plus` 档默认关，其余三档开启；`hardcore` 档更陡（1.5 格/档、尸潮 +20%/档、伤病更高）。

**未验证**：远征地图的实际手感与数值平衡（需要进游戏跑一趟远处格子）。

## 14. 派系政治：诉求、让步、罢工 `Faction`（Stage 20）

**问题**：原版殖民地是一个没有内部矛盾的整体——只有法条和情绪，没有派系、没有诉求、没有罢工，也没有"谁说了算"的合法性。你做什么，市民都只是数字。

**机制**：把具名市民按当前身份分成三个 bloc（`Character.Name` / `IsSoldier` / `IsChild` / `CharacterInfo.Age`）：

| 派系 | 归属 | 诉求 | 让步成本 |
|---|---|---|---|
| 工人 | 非士兵、非儿童、年龄 < `OldTimerAge` | 每人多一份口粮 | `res_food_rations` |
| 士兵 | `IsSoldier`（玩家小队成员） | 补一批弹药 | `res_ammo` |
| 老住户 | 非士兵、年龄 ≥ `OldTimerAge` | 优先供暖 | `res_fuel` |

每 `DaysBetweenDemands` 天，忠诚最低的派系提出诉求。玩家在**不暂停游戏**的决策面板里**按住 Alt 再按 1/2/3** 选（原版 1~9 已绑定 `GetGroup1~9` 选小队，不能直接占用）：

- **让步**：扣真实资源，忠诚 +`ConcedeGain`（资源不够只兑现一半，会 WARN）。
- **拒绝**：不付，忠诚 −`RefuseLoss`。
- **压制**：不付，忠诚 −`SuppressLoss`，但 `SuppressComplianceDays` 天内不罢工。
- 不选：到期（`DemandExpiryDays`）默认按拒绝处理。

**忠诚的后果**（全部真实）：
- 低于 `StrikeThreshold`：该派系工作效率 ×`StrikeEfficiency`（`Character.WorkerEfficiencyModifier` postfix）。
- 士兵低于阈值：按 `SoldierRefusalChance × (1 − 忠诚)` 的比例拒绝开火（`CharacterFightHandler.CanAttackThisFrame` prefix，按角色 ID 做确定性分桶，不是每帧掷骰）。
- 高于 `HighLoyaltyThreshold`：工作效率 +`HighLoyaltyBonus`。
- 每天按 `RecoveryPerDay` 缓慢回升；读档/新局 `GameplayTime` 回退时重锚，不会冻结。

**决策面板**：`ModPackHud` 在原 HUD 之外新建一个底部居中的 uGUI 面板（`CreateDecisionPanel`），`DecisionPanel` 负责队列、文本与数字键输入。**不弹窗、不暂停、不阻塞移动**；面板只在有诉求时出现。视觉是「调度单」：深板岩底 + 左侧 3px 琥珀规则线，不发光、不毛玻璃；标题加粗、选项数字琥珀、脚注灰（三层 hierarchy）。入场 240ms ease-out-expo（上滑 26px、缩放 0.96→1、淡入），出场 180ms（入场的 75%），只动 transform/opacity、无回弹；`Hud.DecisionAnimations=false` 时只淡入、不位移。选项文案用「口粮/弹药/燃料」，**不暴露 `res_*` 内部 ID**。

**配置要点**（`Faction` 段）：`InitialLoyalty=0.60`、`DaysBetweenDemands=8`、`StrikeThreshold=0.30`、`StrikeEfficiency=0.70`、`SoldierRefusalChance=0.35`、`OldTimerAge=45`。`vanilla-plus` 默认关；`hardcore` 更紧（6 天一次、初始 0.55、罢工效率 0.60）。`Hud.DecisionAnimations=true` 控制动效。

**边界**：忠诚度不跨存档（读档后按 `InitialLoyalty` 重算，和现有各层的做法一致）；HUD 关闭时决策面板不可见，`ApplyAll` 会 WARN。

## 15. 建造自由：全图都能盖 `Build`（Stage 21）

**问题**：原版把「能建在哪」和「建了会不会坏」混成同一套校验。玩家想在斜坡上、两栋楼之间、挖空的黏土坑上盖东西，会被 `InvalidSlope` / `TooCloseToOther` / `ResourceDepleted` 拦住——这三条是纯设计限制，引擎并不依赖。另外 `Map.Bound` 在构造时被硬砍到 `RawBound` 的 95%（`MapBoundProvider`），最外圈 2.5% 永远盖不了。

**做法**：只改玩家放置路径上的五个判定点，不动 NPC 自动建造，也不动树木种植。

| 判定点 | 拦什么 | 默认处理 |
|---|---|---|
| `ValidatableStructure.IsInValidPosition` | 坡度、离别的建筑太近、资源枯竭 | 全部放开 |
| `MapObjectValidator.IsInValidPosition` | 重叠、水、楼里、马路 | 按开关 |
| `MapObjectValidator.IsInMapBound` | 出界（`Bound` = `RawBound × 0.95`） | 改用 `RawBound` |
| `CustomBuildingData.TestIsValid` | 手绘建筑的坡度 / 碰撞 / 悬空 | 坡度放开，其余按开关 |
| `WallConstructor.IsValid` | 整段墙被一栋楼挡断 | 默认不放开 |

**为什么不能全放开**：`BuildBlockReason` 里剩下的几条是引擎硬约束，不是平衡项。

- `OutsideOfMap`：图外没有地形、没有 NavMesh，建了会掉出世界。**永远不放行**，`AllowForValidator` 的 `default` 直接拒绝。
- `InWater` / `WaterAreaOnGround`：水面节点不可行走，楼会浮空。
- `InsideBuilding` / `OverlappingOther`：碰撞体重叠会破坏进出、寻路与战斗判定。
- `OnRoad`：道路承载 road graph，切断会让工人和车辆寻路死锁。**在路面上建**只在「重叠对象全是道路 / 路障层」时放行；混进建筑就必须显式开 `IgnoreOverlap`。

**只影响玩家**：`MapObjectValidator` 的 `_subject` 不是 `ValidatableStructure` 时直接返回原判定，所以 `Tree.IsInValidPosition`（工人植树）、`NpcZoneController` 的农田布置、`PredefinedBuilding` 都保持原版规则——世界不会自己往海里长房子。

**配置**（`Build` 段）：`IgnoreSlope` / `IgnoreMinDistance` / `IgnoreResourceDepleted` / `RaiseMapBound` 默认 `true`；`IgnoreRoad` / `IgnoreWater` / `IgnoreInsideBuilding` / `IgnoreOverlap` / `IgnoreWallObstacles` 默认 `false`。`vanilla-plus` 整段关闭，其余三档一致（建造自由是体验选项，不是难度旋钮）。

**边界**：地图大小仍是开局那个 `(1+2×padding)²` 的选择，这一层不改变地图尺寸，只放开「地图内哪些地块能建」；边缘地块的像素表现与寻路尚未在真存档验证。

## 16. 尸潮引流：诱饵小队 `Decoy`（Stage 22）

**问题**：`Swarm.Add(Group)` 和 `Swarm.StartAttackingHq()` 都硬编码 `SetTarget(HqController.MainHeadquarter, temporary: false)`——尸潮只会冲总部，防守是纯静态的。

**做法**：选中一个小队按 **Alt+D**，它成为诱饵。诱饵持续期间，半径内的尸潮改追小队而不是总部。

- **两个钩子**：`Swarm.Add` postfix（新成员改道）+ `Swarm.StartAttackingHq` prefix（周期重定向时整群改道，返回 `false` 跳过原方法）。`StopAttackingHq` 不动——它只清 HQ 目标，诱饵目标不受影响。
- **真实代价**：每小时烧 `AmmoPerHour` 弹药（首小时开局预付）；小队真的会被攻击，全灭即诱饵失效；结束后 `CooldownHours` 冷却。
- **终止条件**：到期、弹药耗尽、小队溃散、手动取消（Alt+D）。
- **半径**：`RadiusMeters=260`（hardcore 220）。半径外走原版行为——`StartPrefix` 返回 `true`。
- **防回退**：`GameplayTime` 回退时重锚结算游标（F-008 规范）；诱饵状态不跨存档。
- **HUD**：`ModPackHud` 新增第三行「诱饵 · 剩余 Xh · 已引走 N」（`SetDecoyLine`）。
- **失败安全**：所有钩子 try-catch，异常回退原版行为，绝不卡死重定向。

**风险**：尸潮会真的打诱饵小队——这是设计而不是缺陷；诱饵失败会损失人。快键 Alt+D 未与 Rewired 的 `GetGroup1..5` 冲突（它们在 Alpha1..5）。

## 17. 加载提速 `LoadSpeed`（Stage 22）

**问题**（代码证据见 `DESIGN-2026-11-14.md`）：过场视频固定时长；`MapData.LoadFromFile` 在 `foreach` 里逐 tile 串行读盘+反序列化（3×3 图 9 块、5×5 图 25 块）；`WorldObjects` 每帧实例化 30~100 个对象；`MapEssentials.MapConfig` 有 17 个生成开关。

**做法**（结构性削减，不加大缓存、不跳过下载）：

1. **跳过过场**：`PlayIntro` prefix 调游戏自己的公开方法 `MarkIntroToBeSkipped()`，让原方法走它自己的跳过分支——菜单音乐与结束回调全部保持原样。
2. **读盘并行**（Stage 24 重写）：替换 `MapData.LoadFromFile`——**只并行读盘（IO），反序列化与合并按原版顺序串行**（游戏的 tile 序列化器共享内部缓冲，非线程安全）。**失败语义逐行复刻原版**：原版私有 per-tile 加载器 `catch(Exception)→Log→null→外层 return false`，`LoadFromFile` 的 Task **永不 fault**；复刻保持同一不变量，任何失败（读盘失败/反序列化异常/意外异常）都 LogError + 完成 `false`，与原版损坏文件的行为一致——游戏本来就处理 false，绝不会再出现 2026-11-14 那种 Task fault 进 await 导致的永久卡死。反射 prelude（Clear/TileGrid/新 IdAssigner/ObjectsInTiles.Clear/枚举 tile）同步跑在 prefix 的 try 里，失败即返回 `true` 让原版整体接管（Clear 幂等可重入）。关键细节：`MapData.Add` 有多个重载，必须按 `参数类型名==DataTile + 非泛型` 精确匹配（无参 `GetMethod` 会 AmbiguousMatchException）；反序列化返回 `Task<Dto.DataTile>`，不能强转 `Task<object>`（泛型不变），要用开放泛型助手 `AwaitGenericResult<T>` 经 `MakeGenericMethod` await；**.NET 的 async Task 运行时类型是内部 `AsyncStateMachineBox<T>`（继承 Task<T>），类型判定必须沿 `BaseType` 链找 `Task<>` 祖先**；进度分母用 `tileGrid.TilesCount`（不是本地枚举数）。
3. **每帧实例化预算**：`MapOperator.MapConfig` 的 `Min/MaxObjectsInstantiatePerFrame` 30/100 → 12/40（`loadspeed` 组 override，所有非 vanilla 档生效）。
4. **装饰生成开关**：仅 `performance-first` 档关闭树/草/装饰/车辆/路灯/屋顶（画面变少、加载变快）；其余档不动画面对象。

**宿主测试**（Stage 24，2026-11-15）：此前回归宿主没有 `MapData/FileReader` 桩链，并行加载器从未在宿主跑过——这正是真机首炸的原因之一。现补齐同名桩链（FileReader/IdAssigner/双序列化器/CacheParameters/TileGridStub/UnityTile），9 条断言覆盖：双钩子接管、成功路径（added=4、新 IdAssigner、ObjectsInTiles 清空、byte=3/json=1 分流、进度 4 次）、三种失败（读盘失败/反序列化异常/意外异常）全部完成 `false` 且 added=0、teardown。变异测试：外层兜底改 rethrow → outer-guard 断言红（faulted=True，即卡死签名）→ 逐字节还原。

**明确不做**（详见设计文档）：
- `GeneratorChainPart.Generate` 的 500ms 轮询——在 async 状态机内部，patch 无法安全触及；
- 「装饰真延后」——需要改生成器调度器，跳过会缺树少草；
- 这两条用官方旋钮和配置开关近似，真实收益需实机 profile 验证。

## 连接方式（共用设施）

`GameBridge` 负责所有反射与生命周期：

- 游戏时间：`TimeController.GameplayTime / HourInt / Day / HourLengthInGts / DayLengthInSeconds / IsPaused`。
- 角色：`Fraction`（Player 判定）、`Type`（Infected 判定）、`Health`、`WorkerEfficiencyModifier`。
- 单例：优先走 Zenject `ProjectContext.Container.Resolve`；场景上下文取不到时，用被 patch 的实例方法（`StockroomsController.GetResourceQuantity`、`CitizensController.get_Citizens`）**捕获活实例**作为兜底。
- 资源：`ResourceID` / `ResourceAddReason` 枚举按名反射，`ForceAddResource` / `TryRemoveResource` / `GetResourceQuantity`。

## 关闭方式

单项关闭：`"Noise": { "Enabled": false }`（其余同理，`: "Weather"` / `"Logistics"` 也各自独立）。整包关闭：`"Enabled": false`。
`Reload()` 会依次 `UnpatchAll` 各层的 Harmony id（含 `ifz.modpack.build` / `ifz.modpack.decoy` / `ifz.modpack.loadspeed`）并清空 `InfectionControl/VeterancyControl/NoiseHeat/RationingState/ColonyEventDirector/SecurityControl/SpecControl/EnvironmentModel/LogisticsState/ExpeditionControl/FactionControl` 的状态，并清空 `DecisionPanel` 队列。

`Build` / `LoadSpeed` 段没有运行期状态，关闭即 `UnpatchAll`。`Decoy` 段关闭时同时清空 `DecoyControl`（当前诱饵、冷却、引走计数）。

## 回归

`python modpack/tests/run_regression.py` → **PASS 66/66**；C# 宿主含 Stage 13 **32 条**、Stage 14 **18 条**、Stage 15 **18 条**、Stage 16 **3 条**、Stage 17 **9 条**、Stage 18 **11 条**、Stage 19 **7 条**、Stage 20 **13 条**、Stage 21 **13 条**、Stage 22 **20 条**断言（冷热斜坡、暴雨/顺风对尸潮、供暖抵消工作惩罚、湿冷提高感染、天气状态名、供暖需求与腐败曲线、真实扣燃料、空油箱导致的冷惩罚、热浪腐败、暴雪哑火、两层钩子数与卸载清理；读档时间回退、"关物资不等于满供暖"；自适应帧预算升降档、priority 分档、单位分频写入与复原、重扫回退、A\* 去抖与回退、两 Harmony id 卸载；24 节气映射与农事曲线、霜冻减产、真实日历反射、两个生产 postfix、农田/温室/工坊区分、农作物与弹药区分、日历回退、HUD 文本与素材降级）。

Stage 17 的九条断言都做过**变异测试**：把三处"回退重锚"改回旧写法后，对应断言立刻变红（`samples` 停在 80、`rescan` 停在 100、`repath rewind=False`），随后 `diff -q` 确认源码逐字节还原。

## 两条硬约束（2026-11-11 审计修复后补）

**① 任何按 `GameplayTime` 做差值的游标，回退时必须重锚。**
`TimeController.Init` 每次开新局/读档都会把 `GameplayTime` 写回 `0f`。写成 `if (dt <= 0f) return;` 会让整层在本会话内**永久冻结**（游标停在旧的较大值上，差值恒为负）——F-008 一次影响了六个系统。正确写法：

```csharp
float dt = now - _lastSample;
if (dt <= 0f) { _lastSample = now; return; }   // rewind (older save) -> re-anchor
_lastSample = now;
if (dt > 5f) dt = 5f;                          // a pause must not dump a huge settlement
```

整数天游标同理：`if (day < _lastDecayDay) { _lastDecayDay = day; return; }`。
新增任何带时间游标的系统，都必须同时补一条"回退后仍在结算"的断言。

**② 跨层共享的状态量，默认值取「没有数据」而不是「最理想情况」。**
`HeatingCoverage` 曾经默认 `1f`，语义上等于断言「永远满供暖」，于是关掉物资层就静默取消了天气层的全部寒冷惩罚（F-009）。现在初值与 `Reset()` 都是 `0f`，禁用分支显式 `Reset()`。判断标准很清楚：**这个值被别的层乘进去时，取 0 会让世界更危险还是更安全？** 取安全的那一侧就是错的。
