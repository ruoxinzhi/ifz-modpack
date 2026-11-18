# 机制深挖研究报告（2026-11-15）

> 方法：全部候选都先在反编译语料里核实了 vanilla 真实系统与消费者（类:行号列出），
> 按"机制、反馈、选择空间、成长路径、风险回报"五维评估。零空想钩子——没有真实
> 消费者的方向直接不写。工程约束全局适用：新 section 默认关（F-003 纪律）、不双重
> hook 已占用的方法、每个机制配宿主测试 + 变异验证 + 实机验收。

---

## A. 战术战斗（战斗层延伸）

### A1. 进驻掩体减伤 ✅已落地（Stage 27，CoverDamageReduction=0.15）
- **vanilla 证据**：`Character.Enterable`（CharactersConfig.cs:106 消费）+ 战斗层已挂的
  `CharacterFightHandler.GetDamage`。
- **设计**：角色处于 `Enterable`（进驻建筑）状态时，受远程伤害 ×(1−0.15)。近战不受减伤
  （破门近身肉搏），轰炸类不受减伤（天花板挡不住炮击）。
- **五维**：机制=进驻有真实防御意义；反馈=命中数字变化+决策面板提示；选择空间=守楼 vs
  机动；成长=与 Overwatch 叠加形成"驻楼流派"；风险=楼被包围时跑不掉。
- **风险**：与 combat 层 GetDamage 的现有 postfix 需在同一方法内合并逻辑（不新建 hook）。

### A2. 埋伏与警戒位（规模 M）
- **vanilla 证据**：`EventsSystem/Triggers/CharacterInsideUpdatedSignal.cs`（角色进出建筑
  是游戏原生事件信号）；`AttackTarget.cs:329` 有 `!character.IsInsideEnterable()` 分支。
- **设计**：埋伏在建筑里的小队对**首次进入射程的敌人**命中部位判定加成（爆头率 ×1.5 一次），
  触发后加成消失（暴露了）。"守株待兔"成为可执行的战术。
- **风险回报**：埋伏换一次高质量击杀，代价是机动性归零。

## B. 政治与社会（派系层延伸）

### B1. 法律政治化 ★推荐（规模 M）
- **vanilla 证据**：`LawID.cs` 25 条法律（出生/年龄/配给/工作/移民/病尸/葬仪 8 族），
  `CheckIfLawEnabled` 全语料 47 处消费（LawsController.cs:163-311、Character.cs:1295、
  TransmissionManager.cs:430 等）；`ImmigrantsController.cs:380-415` 移民法真实生效。
- **设计**：每条法律对三个 bloc（工人/士兵/老住户）有 ±忠诚倾向（配置表）。开关法律时
  走派系层的忠诚结算；派系诉求池新增"要求/废除某法律"类诉求，决策面板 Alt+1~3 处理。
  例如：死体食人法 → 工人忠诚 −0.10/天但食物压力缓解；移民拒收 → 士兵 +0.05、工坊
  人手不足。
- **五维**：机制=法律从"开关"变成"政治立场"；反馈=派系面板实时反映；选择空间=25 条法律
  的组合治理；成长=治理风格解锁不同诉求组合；风险=两边都不能讨好。
- **规模注**：vanilla 部分法律已有效果（配给/工作/移民/食人），mod 只加"政治后果"，不
  重复实现效果本体。

### B2. 民心层（MoodController）★推荐（规模 M）
- **vanilla 证据**：`MoodController.CurrentMood` 是活的殖民地基调——`CitizensController.cs:410`
  把它 InverseLerp 进出生率参数；**`EmmigrantsController.cs:103`：民心低于阈值且非夜间，
  市民直接离城**；`MoodCanvas.cs` 有现成的 UI 条。
- **设计**：尸潮破防、饥荒、同伴死亡（已发生的各层事件）按配置写 CurrentMood（delta 制）；
  派系让步除了扣资源还给民心缓冲；HUD 第三行附近显示民心等级与趋势箭头。**vanilla 的
  出生/移民惩罚就是天然的后果系统，mod 只需要正确地推动它。**
- **五维**：机制=民心是资源也是债；反馈=HUD 条+移民潮；选择空间=短期压榨 vs 长期稳定；
  风险=民心崩了人真的会走。

## C. 经济与后勤

### C1. POI 风险收益分层（规模 M）
- **vanilla 证据**：`PoiController.TryGetPoiTagToResourcesInBuilding(OsmTag)`（OSM 标签→
  资源组）、`ResourcesToFindProvider`（搜刮抽取，按 EconomyConfig + 解锁内容）。
- **设计**：按 POI 类型附加条件——医院：药品权重 ×2 但室内感染检定 +0.10；加油站：燃料
  ×2 但被击中殉爆（范围伤害）；警局：武器弹药但可能有守尸。搜刮目标从"哪近去哪"变成
  "用风险换什么"。
- **依赖**：Expedition 层的 `AddResourceWithIcon`/搜刮 hook 已就位，往里加判定即可。

### C2. 交易供需定价 ✅已落地（Stage 28，供应商饱和定价）
- **vanilla 证据**：`ExchangeStarter/ExchangeController/ExchangeOffer`（小队移动到目标点
  交易，OnInterrupt 中断链）。
- **设计**：交易对价随库存稀缺度与季节浮动（接太阳能季/事件层状态）；饥荒年粮价飞涨。
- **注**：ExchangeOffer 的定价构造点还需再读一轮才能定 hook，列为后置。

## D. 世界与模拟

### D1. 研究扩展到塔楼与生产 ✅已落地（Stage 27，塔楼射程 doctrine）
- **vanilla 证据**：`researchBonusValue` 已真实作用于 Gate/Wall 最大血量
  （Gate.cs:218-219、Wall.cs:166、GatesController.cs:299-300）。
- **设计**：同一 bonus 通道扩展到防御塔（射程/射速）与工坊（生产效率）——研究投入从
  "墙更硬"变成战略分层。
- **风险**：塔楼射程字段需再核实消费链（StructureDefenceModule.cs:241-245 的 ViewRadius
  已确认可写）。

### D2. 载具巡逻（规模 L，后置）
- **vanilla 证据**：`VehiclesController`、`Expedition/VehiclesSpawner`、车辆碰撞参数
  （CharacterStats.VehicleCollision* 三项）。
- **设计**：载具巡逻路线自动警戒、夜间车灯引怪（风险回报）。依赖载具移动 API 的进一步
  核实，规模大，后置。

## E. 既有层的低hungry果（顺手可做）

- **老兵体质**：VeterancyControl 等级 → `CharacterStats.Speed/AccuracyModifier` 反射加成
  （真实字段已核实）。
- **气象失准已上线**（combat 层 misfire=10%），可与 Overwatch 夜视形成"夜战要看天"组合。

---

## 优先级建议

| 序 | 机制 | 规模 | 为什么先 |
|----|------|------|----------|
| 1 | A1 掩体减伤 | S | 半天工作量，与 Overwatch 合成完整"驻楼战术包" |
| 2 | B2 民心层 | M | 全局反馈闭环，vanilla 出生/移民后果现成，机制感最强 |
| 3 | B1 法律政治化 | M | 25 条法律现成，派系层基建现成 |
| 4 | C1 POI 风险 | M | 远征层基建现成 |
| 5 | D1 研究扩展 | M | bonus 通道现成 |
| 6 | A2 埋伏 | M | 需要信号触发核实 |
| 7 | C2/D2 | L | 需要更多核实，后置 |

## 工程纪律（每个机制落地时）
1. 新 section 默认 Enabled=false（F-003：`Harmony.Active.Count==2` 契约不破）。
2. 已被占用的 hook（GetDamage/GetAggroPoints/GetProfitPairs）合并进现有 postfix，不新建。
3. 宿主测试 + 变异验证 + 实机日志验收，三项齐才算交付。
4. 零真实消费者的方向（本次核实中已剔除若干）不进清单。


---

# F. 非剧情「让游戏不空」路线图（2026-11-15 剧情层撤销后重排）

> **决策**：Stage 29 卷宗面板整体撤销。删 `StoryPack.cs` / `StoryPanel.cs` /
> `data/Story/nodes.json`（417KB）、配置段、STORY 预设、HUD 第四行、Stage 29 断言；
> DLL 649,728 → 217,600 B，回归 66/66、selftest 21/21。原稿保留在
> `C:/Users/Administrator/WorkBuddy/2026-11-14-14-27-24/谁在签收_全稿/`，不删、不进游戏。
> **本节所有方向不含分支剧情、长文本、角色故事线、结局。**
>
> 硬约束不变：无 `AssetBundle.LoadFromFile`，3D 模型 / 新建筑外观 / 过场 / 配音不可行；
> 可行的是 XML、CSV、PNG、反射 uGUI、以及挂到真实消费者上的 Harmony patch。
>
> **Stage 30 已落地（2026-11-15 下午）**：F3 一夜扰动、F2 日常委托已实现，回归 71/71，
> DLL 231,424 B。`NightEvents.cs` = 8 张卡 + 3 个真消费者 postfix；`Contracts.cs` =
> 5 类差事、真实读数驱动进度与奖励。**展示只走已有 HUD 行与决策面板，没有新增悬浮窗**。
> F1 按用户要求暂缓：机制显形需要专门做 UI 与文案，不能堆一个文本悬浮窗。

## F0. 先诊断：现在到底空在哪

| 层 | 症状 | 根因 |
|----|------|------|
| 信息层 | 做了 20+ 个机制，玩家感觉「什么都没发生」 | HUD 只有 3 行 + 决策面板，机制状态全在日志里 |
| 目标层 | 每天「等天亮 / 等尸潮」，没有下一步 | 原版 Objective 只在偶发事件出现，无日常循环 |
| 事件层 | 日子重复，除了尸潮没有起伏 | colony event director 每 2-4 天才动一次，扰动幅度小 |
| 人名层 | 幸存者是编号、墙是空墙、格子只是格子 | 姓名表 / 地名 / 涂鸦 / POI 标记全是 vanilla 默认 |
| 环境层 | 电台反复几句，没有「今天」的感觉 | 无按天数 / 天气 / 库存生成的环境短讯 |

**结论：顺序不能反。** 先让已有机制「看得见」，再往世界里填人和事；
否则再加十个系统，玩家依然觉得空。这也是撤销剧情后最该先做的一件事。

## F1. 机制显形层 ★（暂缓：需专门 UI 设计；规模 M，风险低，零外部资源）

- 把 HUD 从「3 行静默文本」升级成**今日简报**：夜间威胁等级、塔楼视野加成、
  掩体 / 埋伏是否武装、诱饵剩余小时、交易报价档位、节气与作物、燃料覆盖、
  忠诚 / 罢工状态。
- 数据**全部来自已有系统的公开状态**（ThreatDirector / Overwatch / Combat / Decoy /
  Trade / SolarTerms / Logistics / Faction），**不需要新 Harmony patch**，只改 `ModPackHud`。
- 可折叠「态势面板」复用 Stage 20 决策面板的反射 uGUI 骨架（动效 `HudMotion` 现成）。
- 键位继续用 Alt+组合，避开小队 1-9 与 F1/F2/F3；文本密度要控，不能挡地图。
- **验收口径**：玩家不看日志也能说出「这个 mod 到底改了什么」。

## F2. 日常委托 / 目标链 ✅已落地（Stage 30，规模 M，风险中）
- **实际实现**（`Contracts.cs`）：`ContractBoard` 每 3 天发 1 条差事，5 类——再攒口粮 /
  补弹药 / 囤木料 / 清巢穴 / 守过几夜。进度来自**真实读数**：`GameBridge.ResourceQuantity`
  读库房、`SecurityControl.LairsCleared` 读清巢计数、模拟日读守夜天数；都是增量，
  开局库存不能直接白嫖奖励。
- **F-009 安全分支**：读数返回 -1（探针失效）时该类差事不可发放，只可能发「守夜」这种
  按天计数的；绝不会因为读不到库房就白送补给。
- **完成/过期**：达标发真奖励（`GameBridge.AddResource`），过期不给；两种结算都走已有
  决策面板的一张小卡片，HUD 状态行实时显示「还差多少 / 剩几天」。
- **F-008**：读档回退天数时重锚游标，不冻结、不重复发卡。
- **为什么不用原版任务栏**：见下方优先级说明——目标 JSON 走 `Resources.Load<TextAsset>`，
  mod 写磁盘进不去，`ActionType.AddObjective` 是空实现。反射构造 `Mission` 实例虽理论可行，
  但离线宿主无法验证 Unity 行为，不拿它当交付。

## F3. 一夜扰动 / 事件卡 ✅已落地（Stage 30，非剧情，规模 M，风险中）
- **实际实现**（`NightEvents.cs`）：`DisturbanceDeck` 每 1~2 天清晨抽 1 张卡，共 8 张
  （漏雨 / 闹鼠 / 弹药返潮 / 锅炉熄火 / 路过商队 / 电台杂音 / 都熬累了 / 有人敲门）。
  每张两句人话 + 两个选项，走**已有非阻塞决策面板**（有动效、会过期、到期按较麻烦的一侧结算）。
- **每张卡都有真数值后果**：资源走 `GameBridge.ConsumeResource` / `AddResource`
  （`MainResourcesContainer.TryRemoveResource` / `ForceAddResource` 有 `OnResourcesUpdated` 消费者）；
  另三个后果用独立 HarmonyId 挂在已核实有下游读取者的方法上——
  `MoodController.GetCurrentWorkersEfficiencyModifier`（干活变慢）、
  `LawsController.GetConsumptionModifier`（多吃一口）、
  `SwarmSpawner.GetAggroPoints`（今夜尸潮更大）。**零 placebo**。
- **F-008**：`Reanchor` 在 GameplayTime / 天数回退时清掉临时惩罚，之后仍能继续发卡。
- **不新增窗口**：卡片进 `DecisionPanel` 队列，与派系诉求共用同一面板。

## F4. 名字与地点（纯数据包，规模 S，风险低）

- `CharacterNameGenerator/DataBase/CN.xml`（261 姓氏）→ 中文姓名池，按 zone 类型加权。
- `StreamingAssets/Languages/zh-CN.csv`（4362 条）→ 建筑名 / POI 名 / 状态词 /
  提示文案替换；mod **追加不覆盖**。
- `GraffitiDatabase.GetRandomGraffiti(...)` → 中文末世涂鸦 PNG + 索引（"别开门"
  "出去就是死"），给县城的墙注入地方感。
- 远征格子加「已搜刮 / 危险度 / 上次到访」小标记（uGUI Image，Sprite 路径现成）。
- 一次性工作、零 patch，但**观感提升最直接**：格子从「坐标」变成「地方」。

## F5. 电台环境短讯（非剧情，规模 M，风险中）

- **证据仍在**：`StreamingAssets/Transmissions/*.xml` 296 个、
  `TransmissionManager.StartTransmission(string id)` 是 public、播放时才查文件存在、
  文本放 `Languages/*.csv`。F 节旧稿的管线核实结论全部有效。
- **但只做无分支短播报**：天气预报、尸潮预警、交易报价、频段噪声、值班提示——
  每条 1~2 句，**无选项、无旗标、无长线、无角色**。定位是环境音，不是剧情。
- 约束：新条目无语音（vanilla 有 `NOT RECORDED` 先例，实机表现未验证）；
  不引用 vanilla 的 action 注册表；后果由 mod 代码给。

## 优先级

> 当前进度：F3 / F2 已交付；F1 暂缓；F4 / F5 未动。
> F2 的原版任务栏路线已核实**不可行**：`JsonSerializer.LoadJson` 走
> `Resources.Load<TextAsset>`，`ActionType.AddObjective` 是空实现，外部 JSON 进不去。
> 因此委托改用「已有 HUD 状态行 + 已有决策面板」，不新增窗口，也不碰 Unity 资源系统。

| 序 | 方向 | 规模 | 治什么 | 风险 |
|----|------|------|--------|------|
| 1 | F1 机制显形 | M | 做了但看不见 | 低 |
| 2 | F2 日常委托 | M | 没有下一步 | 中 |
| 3 | F3 一夜扰动 | M | 日子重复 | 中 |
| 4 | F4 名字与地点 | S | 没人名没地名 | 低 |
| 5 | F5 电台短讯 | M | 没有环境声 | 中（无语音未验） |

## 组合方式

F1 的信息面、F2 的目标、F3 的扰动共用**同一套 HUD / 面板骨架 + 同一个事件 director**，
一次搭好可持续加内容；F4 / F5 是纯数据包，随时可插、可单独回滚。
先做 F1（零 patch、当天可见），再按 F2 → F3 推进，比先铺内容更划算。

## 明确不做

- 分支剧情 / 长文本 / 角色线 / 结局 / 卷宗面板（本轮撤销，不再回头）
- 3D 模型、新建筑外观、过场、配音（无 AssetBundle）
- 第二张可建造地图 / 实体前哨站（一局一张 3D 图、全局唯一 HQ，世界结构不允许）
- 纯数值 placebo：`PerformanceConfig.howOffen*` 那类全语料零读取的旋钮一律不加


## G. 多人联机（Stage 31，2026-11-15）

**需求（用户 2026-11-15 对齐）**：对称双殖民地——双方完整自由建筑、资源独立可互送、各自小队、背刺随时开关、互相可见。**当前交付**＝联机底座＋第一块可玩功能：同图见面（组级差量 10Hz＋插值）、真实战斗（背刺/袭击/潮汐走原生关系表与 FightSimulator）、聊天与态势板、会话纸条。**完全体（B 完整建筑/生产）** 为下一大迭代，先验证：运行时创建第二玩家建筑、B 账本重定向建造消耗、工人隔离。

**架构**：主机权威＋客机瘦终端（timeScale=0 冻结＋mod UI）；自建 TCP 帧（LEB128 自实现——Unity mscorlib 把 BinaryWriter 7-bit 对设为 internal）；Steamworks 仅做发现层（游戏已初始化，AppId 1465460）。

**已验证挂点**：`EnemiesProvider.IsEnemy`＝查关系表（可 Set、原生进存档）；`GroupsController.Groups`/`SquadsController.Squads`/`HqController.MainHq`；`TargetHandler.SetTarget`（DecoySystem 先例）。第二阵营复用 Bandits。

**文件**：NetLink / NetProto / NetSession / NetDelta / NetCmd / NetPact / NetHost / NetPatches / NetView。键位：Alt+O 开房、Alt+I 加入、Alt+K 离开、Alt+M 态势板；R/T/G/C/X 指令、[ ] 选组。

**验证**：回归 76/76（Stage 31 真实 TCP 16 条）；变异 M1/M2 抓红；net472 262,656B。


## H. 对称双殖民地三生死点验证（2026-11-15 晚，全 GO）

| # | 生死点 | 结论 | 证据（file:line） |
|---|--------|------|-------------------|
| ① | 运行时创建第二玩家的建筑 | **GO** | `StructuresController.CreateStructure(draft)`:134（玩家 UI 与 NPC 共用同一工厂）→ 摆位+`AdjustToTerrain()` → `Structure.BuildImmediately()`:1320（public virtual，立即完成）。**官方范本＝NPC 势力**：NpcZoneController:418-426 用完全相同的三步造农田营地，不走玩家 UI、不走工人、不走扣费 |
| ② | B 资源账本 | **GO（无需 hook 游戏扣费）** | B 建筑走 mod 进度账：B 下单→mod 账本记进度扣 B 资源→满进度调 BuildImmediately。游戏原生扣费只对 A 生效；「进度互不干扰」天然成立。建筑草案全集=`BuildingsDatas.Instance.GetPlaceableObjectDraftById`（StructuresController:232，存档同源） |
| ③ | 工人隔离 | **GO（结构性隔离）** | B 建筑复制 NPC 模式不进 Work 工人系统（DeadaptationWorkController/DeconstructWorkController 均为玩家侧专用），A 的工人结构上不可能出现在 B 工地 |
| ④ | B 的小队 | **GO** | 官方运行时造组入口 `GameConsoleCommandHandler.SpawnSquadAt`:857 → `_groupBuilder.Clear().SetCharactersCountToCreate().SetPosition().Build(draft)`；任意势力类型 `GroupsConfig.GetDraftByName` |

**架构定案**：B 基地＝CreateStructure+BuildImmediately 的建筑群（mod 进度账驱动）＋SpawnSquadAt 的小队（挂 GroupsController/独立管理）＋mod 双账本；HQ 单例绕开（B 核心用 NPC 类建筑承载）。所有反射入口均有官方/NPC 先例，无单例假设触碰。

**实机探针（下一步第一件事）**：真机控制台调 SpawnSquadAt + 一次 CreateStructure/BuildImmediately 三连，确认出现与存档往返——静态链全 GO 后这步是走流程确认，不再是可行性风险。


## J. B 的殖民地上原生轨道（Stage 33，2026-11-15 夜）

**需求**：联机中其余玩家对自家阵地的经营，必须和单人一模一样。

### 决定性发现：钱包是注入的，不是单例
| 链路 | 证据 |
|---|---|
| 建造扣费方 | `ConstructingState` ctor 收 `StockroomsController`，`Enter()` → `Structure.InitializeBuildWork(_stockroomsController)`（ConstructingState.cs:69）→ `new BuildStructureWork(structure, GetBuildCost(), GetTimeToBuild(), stockroomsController, ..)`（Structure.cs:768） |
| 生产入货方 | `new ProductionWork(.., StockroomsController ..)`（ProductionWork.cs:111）→ `_resourcesDispatcher(.., _stockroomsController, ..)`(:127)、`_stockroomsController.GetResourceQuantity`(:312)、`VirtualResourcesContainer.AddCrates`(:618) |
| 逐工人推进度 | `ConstructableWork.Execute(Character)`(:94) → `UpdateConstructionProgress(..)`(:123) → 进度满 `ConsumeAllConstructionResources()` |
| 状态机预建 | `StructureStateMachine` 在造结构时 `AddState(new BuildingConstructingState(building, .., _stockroomController, ..))`（StructureStateMachine.cs:169-179） |
| 容器 API | `MainResourcesContainer(CharactersConfig, FoodConsumingConfig, capacity, blockCapacity)`；`GetResourceQuantity` / `TryRemoveResource` / `AddResource` / `SpaceLeftInCrates` |

**结论**：一个世界里可以有第二个殖民地，前提只是给它一个自己的 `StockroomsController`。运行时把建造状态里的那**一个字段**换成 B 的钱包，之后成本、工期、进度、扣料、完工全部走原生代码；生产同理换 `ProductionWork` 的字段。

### 创建入口（各类建筑不统一，已逐个核实）
- 农田/雷区/渔场：`StructuresController<T>.CreateStructure`（子类：FarmlandsController / MinefieldController / FishermanStructureController），会经 `OnPlaced` 把结构登记进自己的列表 → 优先走它。
- 塔/墙：`TowersController` **没有** CreateStructure，走 Zenject 工厂 `Tower.Factory : PlaceholderFactory<GameObject, Tower>`。
- 房屋/工厂：`BuildingsController.TryAddBuilding(Building)`(:130)，实例来自预制体＋`BuildingInstaller`；统一工厂兜底为 `PlaceableProductionObject.Factory`。
- 目录：`BuildingsDatas.GetAllBuildings()`(:97)、`IsBuildingInMenu(id)`(:190)、`GetPlaceableObjectDraftById`(:141)、本地化名 `PlaceableObjectDraft.GetNameBuilding()`(:539)。

### 实现
- `NetTreasury`：未初始化实例 + 两个原生 `MainResourcesContainer` 组成 B 的 `StockroomsController` 外壳（有真实格子/容量/TryRemove），失败则退回纯台账，`Native` 标志区分，绝不假装。
- `NetCatalogue`：游戏自己的建筑目录（名称/成本/工期/可派人数），按 Id 排序保证两端一致，分页为文本。
- `NetBuild`：原生工地（换钱包 → 进 Constructing → 从 WorkController 摘除 → B 的工人调原生 `Execute`），完工后把 `ProductionWork` 的钱包改到 B。
- `NetLabor`：B 的施工队＝官方组生成器造出的真实角色，不进 A 的工人名册（结构性隔离）。
- 界面：Alt+B 打开建造菜单（[ ] 选、回车开工、Esc 关），HUD 追加 B 库房与工地进度。

### 边界（诚实）
`bld_*` 房屋/工厂的统一工厂路径**未经实机验证**（语料里没找到 `Building.Factory`，兜底类型可能类型不符）；仓库类建筑暂不增加 B 的容量；客户端仍看不到新建筑的立体模型（只有态势板标记）。这是下一迭代。

### 验证
回归 **82/82**（Stage 33 共 11 条宿主断言＋5 条静态契约）；变异 M4（允许透支）、M5（任意句柄退任务）均抓红（`.hunt/evidence/native-sanity.txt`）；net472 编译通过。


## K. 建筑可见化 / 菜单对齐 / B 仓库容量（Stage 34，2026-11-15 夜）

### K1 房屋到底能不能盖：**不能，原生也不给**
`BuildingMenuCanvas.SpawnMainActions`（:196-300）按 `PlaceableObjectType` 分派：AdoptBuilding→`HandleStartAdaptation`、Tower→`PrepareTowerCursor`、Wall→`PrepareWallCursor`、Gate→`PrepareCursor`、Farm/Minefield→`PrepareCursor`、Fisherman/ClayPit→`PrepareCursor`，而 **`case PlaceableObjectType.Building: break;`** —— 房屋按钮在原版里就是空操作。城市房屋走的是「接管」（对着一栋楼点适配），不是平地起楼；`Building` 的实例来自 `MapObjectsInitializer:359` 对**已有地图对象** `AddComponent<Building>()` + 22 个 `Inject` + 34 个 `InjectBuilding` 参数，没有工厂。
→ 结论：**「B 能盖房屋」是伪需求**；正确的对齐是「B 的菜单＝玩家菜单」，房屋两类（Building/AdoptBuilding）都不出现在建造列表里。接管流程是另一件事（要在客户端点楼上，未接）。

### K2 每类可放置物的创建入口（逐个核实）
| 类型 | 入口 |
|---|---|
| Farm / Minefield / Fisherman / ClayPit | `StructuresController<T>.CreateStructure(draft)`（控制器从 `PlaceableObjectsController` 的公开字段取：`FarmlandsController`/`MinefieldController`/`FishermanStructureController`/`ClayPitStructureController`） |
| Tower | `TowerFactory.Create(GameObject prefab)`（Towers/TowerFactory.cs:18） |
| Wall | `WallFactory.Create(GameObject prefab, Vector3 position, Quaternion rotation, bool isGenerated)`（Walls/WallFactory.cs:24）——位置是创建参数，不是事后摆 |
| Gate | `GateFactory.Create(GameObject prefab)`（Gates/GateFactory.cs:18） |
| Building / AdoptBuilding / Convoy | 不可放置（见 K1） |

菜单本身：`BuildingsDatas.BuildingMenuSectionCount`(:85) + `GetBuildingMenuSection(i)`(:151) → `BuildingMenuSection.SectionId` / `PlaceableObjects`。**目录按菜单分区枚举**，与玩家看到的一模一样，天然排除不可放置项。

### K3 建筑可见化（同步）
- 服务器每 0.5s 扫一次：`PlaceableObjectsController` 的七个控制器字段 → `IObjectsContainer.Objects` → `Structure.GetId()` / `.Draft.Id` / `transform.position` / `.IsDone` / `.BuildWork.Progress`。
- 纯函数 `NetSync.Diff(prev, next)` 产出四种操作：Create（带位置/进度/是否完工）、Progress（阈值 2%）、Complete、Remove；上限 48 条/包。
- 首扫只记基线（客机同一存档本来就有这些楼）。迟到加入的客机补发 `Diff(基线, 当前)` 的 Create 集合。
- 客机落地：`NetBuild.SpawnReplica` 用**同一套原生创建路径**造出真结构（不扣费、不给工人），`SetReplicaProgress` 调原生 `SetProgress`，`FinishReplica` 调原生 `BuildImmediately`，`Remove` 销毁 GameObject。所以对面屏幕上看到的是真的墙/塔/农田在长，不是标记。
- 新消息 `NetMsg.Buildings = 13`，独立编解码（`NetCmd.EncBuildings/DecBuildings`），不挤占单位差量。

### K4 B 的仓库容量
`StockroomsController.TryAddStockroom`(:96) 是原生唯一入口：登记结构 → `UpdateCapacity()` 按 `StructureResourceContainer.Capacity` 求和 → `Container.SetCapacity`。B 的外壳是 `GetUninitializedObject` 造的，**字段初始化器不执行**，所以必须先手工建好 `_stockrooms`（`HashSet<Structure>`）与 `_resourcesBuffer`（`Dictionary<ResourceID,float>`），再调该方法；否则一调就 NRE。已在 B 的工地完工时调用。

### 验证
回归 **87/87**（Stage 34 新增 10 条宿主断言＋5 条静态契约）；变异 M6（完工信号丢弃）、M7（进度量化失真）均抓红、逐字节复原（`.hunt/evidence/sync-sanity.txt`）；net472 306,176B。


## L. B 接管城市建筑（Stage 35，2026-11-15 夜）

**需求**：联机中其余玩家要在城里「有一栋自己的楼」（床位、内部空间、生产位）。

### 为什么是接管，不是建造
`BuildingMenuCanvas.SpawnMainActions` 里 `case PlaceableObjectType.AdoptBuilding:` → `_buildingsController.HandleStartAdaptation(draft, cb)`；`Building` 类型则是空分支（K1 已证）。原版房屋来自两处：地图上的既有楼（`MapObjectsInitializer:359` AddComponent + 全量 Inject），或**接管**既有楼（适配工作）。

### 接管走的还是同一条建造链
| 跳 | 证据 |
|---|---|
| 玩家入口 | `BuildingsController.HandleStartAdaptation`(:667) → FastConstruction 时 `building.AdaptImmediately(draft)`，否则 `StartAdaptCursor.Prepare` |
| 适配服务 | `AdaptController.StartFullAdapt(building, draft)`（AdaptController.cs:65）→ `building.StartAdapt(draft)` |
| 关键一跳 | `Building.StartAdapt`(:1692) → `SetDraft(draft)` + **`StateMachine.ChangeTo(StructureStateType.Constructing)`** |
| 于是 | 回到 `ConstructingState.Enter → InitializeBuildWork(_stockroomsController)` —— **和新建工地同一个钱包注入点** |

**实现**（`NetAdopt`）：选蓝图（菜单里的接管项，`PlaceableObjectType.AdoptBuilding`）→ 找最近一栋 `IsStanding && !IsClaimedByPlayer && CanAdapt` 且 `CanBeFullyAdapted` 的楼 → `NetBuild.AttachPurse(building)` → `AdaptController.StartFullAdapt` → 把工作从主机工人派发表摘除 → B 的施工队调原生 `Execute(worker)` 推进度 → 完工时若 `IsClaimedByPlayer` 仍为 false 则调 `MarkAsClaimedByPlayer()`。
**边界**：只做「完整适配」（`CanBeFullyAdapted` = `Volume < MinVolumeForPartialAdapt`）；大体积建筑的**局部改造是拖拽光标流程**，未接。

### 两端一致
完工时主机发 `OpAdopted`（buildingId + 蓝图 id，走既有 `NetMsg.Buildings` 通道）。客机按 id 在本机 `BuildingsController.Buildings` 里找同一栋楼（同一存档，id 一致），调原生 `AdaptImmediately(draft, …, force:true)`——两边屏幕上的楼同时变成已接管。
`ApplyAdopted` 失败会写 `LastApplyError`（未就绪／没有目标／本机找不到这栋楼／没有这个蓝图），便于实机定位。

### 验证
回归 **90/90**（Stage 35 新增 5 条宿主断言＋3 条静态契约）；变异 M8（通知丢蓝图）、M9c（去掉未绑定守卫）均抓红、逐字节复原（`.hunt/evidence/adopt-sanity.txt`）；net472 312,832B。
**教训**：断言必须能分辨「是哪一步拦下的」——初版只断言 `!ApplyAdopted(...)`，在「未绑定」和「找不到楼」两种实现下都为 false，变异不红；改成断言 `LastApplyError` 的具体原因后才有牙。


## M. 方向定案「丁」与第一步：一个权威世界（Stage 36，2026-11-15 夜）

**用户定案**：要「每人一份完整的家/人/僵尸，且两边始终一样」——即真·多人同世界。

**必须先说清的现实**：在 Unity 游戏上加确定性锁步（两边各自演算、结果逐位一致）不可行（物理、寻路、随机数、浮点）。所以「两边始终一样」只有一条工程上成立的路：**一个世界由房主运算，另一台机器显示同一个世界**。这一步先做「停掉客机自己那份世界」，否则两边从第一秒就各走各的。

### 关键发现：游戏自带暂停开关
`TimeController.SpeedMultiplier`（TimeController.cs:64）是 public static 可写，`IsPaused => SpeedMultiplier == 0f`（:100）；相机与界面走真实时间，不受影响。**客机冻结用它，而不是全局 `Time.timeScale`**——和单人玩家按暂停是同一个开关。

### 三件「堵假象」的实现
| 项 | 做法 | 依据 |
|---|---|---|
| 停住客机世界 | 加入会话时记下原速度 → 置 0；每帧 `Guard()` 再压一次（客机按速度键会解除）；离房 `Thaw()` 还原 | `SpeedMultiplier` 可写 + `IsPaused` |
| 屏幕数字变真 | `SlowState` 改为发 **B 的钱包**（`NetTreasury`，房主侧真账），客机 HUD 用收到的数字；客机本地那本自己账不再上屏 | 房主才是执行方，客机本地账本是空壳 |
| 禁止本地乱盖 | Harmony 前缀挂 `CursorsManager.SelectCursor(ICursor,bool)`（CursorsManager.cs:153，所有建造/适配光标唯一入口），冻结时按类型名拒绝改造/放置类光标 | 一个钩子挡住全部原生放置 |

`NetInputGuard` 的 Harmony 实例在 `Apply` 里惰性创建，所以既有 `Harmony.Active.Count == 2` 的断言（多人在测试中恒关闭）不受影响。

### 验证
回归 **94/94**（Stage 36 6 条宿主＋4 条契约）；变异 M10（不再拦截光标）、M11（钱包字段顺序错位）均抓红、逐字节复原（`.hunt/evidence/guest-sanity.txt`）；顺手修掉 Stage 31 两条偶发（断言等错对象：等主机断开却断言客机）。

### 两条流程教训（都影响可信度）
1. **脚本会被重跑**：非幂等的「插入块」脚本会插两份——这就是此前三次「契约/断言整块重复」的真正原因。此后所有改写必须**幂等**（已应用则跳过）。
2. **变异也会编译失败**：失败即宿主没跑，旧脚本把它记为「未抓到」，等于谎报。必须把 `error CS` / `BUILD FAILED` 单独归类为「编译拒绝」，否则变异结论不可信。

### 丁的下一步（本步只做了地基）
客机现在「看的是自己的世界但停住了」→ 还要让它**看见房主世界里的活人**：单位/僵尸/工人在客机屏幕上作为受控影像出现并动起来，而不是只在一块文字板上显示点。这是丁的核心工作，也是后面所有玩法的前提。


## N. 需求固定 + P1 时钟同锁（Stage 37，2026-11-15 夜）

**需求已固定**：`REQUIREMENTS-MULTIPLAYER.md`（R1~R7 + 验收 A1~A6 + 阶段 P1~P5）。核心一句：**世界只算一次**，两台机器看同一个世界；客机的"自由"体现在"能做的事和单人一样多 + 点下去立刻有反馈"，不体现在"自己算"。
> 用户指出我此前把"两边一模一样"说成取舍是保守：正确的说法是——一模一样**只能**由单次运算保证，这不是降级，是定义；做不到的只是"两台机器各算一遍还保证一致"（确定性锁步）。

### P1 交付：一个钟
| 项 | 做法 | 依据 |
|---|---|---|
| 官方设时间 | `TimeController.SetDay(int)`(:235)、`SetHour(int)`(:328)；`TimeChangerController.SetSpeedMultiplier(float,bool)`(:34) 同时把速度写进全局着色器，昼夜表现一致 | 不用 `Time.timeScale` |
| 心跳携带时钟 | `SlowState` 增 `Day/Hour/Speed`（与钱包同一个秒级消息，不另开通道） | `NetCmd.Enc/DecSlowState` |
| 客机跟随 | 收到即 `Follow(day,hour,speed)`；每帧 `Apply()`：速度不同就写；日期/钟点偏差达阈值才纠正（同日 ≤2 小时不纠，避免每帧改写） | `NetClock.ShouldCorrect` 为纯函数 |
| 屏幕可见 | 状态栏追加「房主时间 第X天 HH:00」，房主暂停时显示「（暂停）」 | — |

### 验证
回归 **97/97**（Stage 37 共 7 条宿主断言 + 3 条静态契约）；变异 M12（永不纠正时间）、M13（心跳丢掉日期）均抓红并逐字节复原（`.hunt/evidence/clock-sanity.txt`）；net472 318,976B。

### 下一步（按固定需求的阶段表）
P2 单位镜像（客机屏幕上出现房主世界里的人与僵尸，取代文字点位）→ P3 尸潮统一结算 → P4 操作即时反馈 → P5 面板原生化。


## O. P2.1a/b：客机开始显示"房主那批人"（Stage 38，2026-11-15 夜）

**口径见** `REQUIREMENTS-MULTIPLAYER.md` 附录 A：客机走游戏原生画面，看到的是**同一个人**（同一身份编号），不是替身；允许 0.1 秒内的动作差与个体命运差异。

### 已核实
| 用途 | 证据 |
|---|---|
| 人的身份 | `Character.Id => _characterInfo.CharacterId`（Character.cs:499）——同一存档两端同 id |
| 本地人名单 | `CitizensController.Citizens => List<Character>`（:76）、`WorkersController.Workers => IReadOnlyList<Character>`（:71） |
| 摆位置 | `Component.transform.position`（可写；`Character.Position` 可能是只读视图，故优先 transform） |

### 实现
- 新消息 `NetMsg.Units = 14`：`u16 count + repeat{ Text id, I32 x, I32 z }`（定点厘米，与既有约定一致）。
- **环采样**：房主每 0.1 秒取 `MaxPerTick=400` 人（`NextWindow` 纯函数，游标环形推进），一包不超上限，几百人也能在数百毫秒内全刷一遍。
- 客机收到后：`Apply()` 按 id 查本地同一人（`RebuildIndex` 从 Citizens+Workers 建索引），把 `transform.position` 写成房主的 x/z（保留本地 y）。
- 查不到的人计入 `Missing` 并在状态栏显示——这些是房主在我们加入后新招的人，属于 P2.1d（现场生成同款）。

### 现状与差距（诚实）
客机目前仍处于"世界停住"（`SpeedMultiplier=0`），所以人会被摆到正确位置、但**没有走路的动画**（像雕像在跳）。要让动作也原生，必须让客机时钟跑起来 + 让本地 AI 对这些被接管的角色让位（P2.1c）。这是下一步，也是最容易出"两套动作打架/抖动"的一步。

### 验证
回归 **100/100**（Stage 38 共 6 条宿主断言 + 3 条静态契约）；变异 M14（去掉单包上限）、M15（X 轴写成 Z）均抓红并逐字节复原（`.hunt/evidence/units-sanity.txt`）；net472 322,560B。


## P. P2.1c/d + P4：客机开始「自己走、点下去就有」（Stage 39/40，2026-11-15 夜）

### P2.1c 组按目的地走（不是把人搬过去）
- 关键判断：**这游戏里走路的主体是「组」**（`Group.MoveTo`，Group.cs:2887）。把房主的目的地交给客机的**同一支队伍**，它就会用自己的寻路、自己的步行动画走过去——这就是"渲染跟单人一样"。
- 于是把人「瞬移」的通道降级为兜底：**组通道可用时不再逐人写坐标**（两者会互相打架：瞬移会打断走路动画）。`NetPatches` 里 `if (!NetGroups.Bound) NetUnits.Apply(...)`，房主侧同理不发逐人数据。
- 客机不再一刀切停世界：只在**时钟驱不动**时才硬停（`!NetClock.Bound` → `NetFreeze.Freeze()`）。正常运行下客机跟着房主的钟走，于是有走路、有昼夜。
- 新增 `NetMsg.Groups=15`：每支队伍 `id + 模板名 + 位置 + 人数`，房主 2Hz 下发。客机按 `Group.Id` 找本地同一支队伍：
  - 找到 → 目标离上次下发点超过 4 米才重新下令（`ShouldIssueMove` 纯函数），避免每帧重置走路导致原地抖；
  - 找不到 → 用官方 `GroupBuilder...Build(draft)` **现场生成同款**（模板名来自 `Group.Type`，查询用 `GroupsConfig.GetDraftByName`）。
- 队伍来源：`GroupsController.Groups`（:58）+ `SquadsController.Squads`，按引用去重。

### P4 下单立刻有反应
- 客机点"开工"时立刻用原生工地给自己画一个（`NetPredict.Guess` → `NetBuild.SpawnReplica`），不等房主回话。
- 房主的确认到达时**认领**这个工地（同蓝图 + 8 米内，取最近），把房主的 id 绑到它身上，后续进度/完工照常落在同一处——**不会出现两个工地**。
- 12 秒没确认就自己撤掉并记日志（不留在屏幕上骗人）。
- 纯函数 `FindMatch` 承担匹配，离线可断言。

### 验证
回归 **106/106**（Stage 39 六条 + Stage 40 八条宿主断言，共六条静态契约）；变异 M16（每帧重新下令）、M17（队伍人数丢失）、M18（匹配忽略距离）、M19c（非创建消息也认领）全部抓红并逐字节复原（`.hunt/evidence/groups-sanity.txt`、`predict-sanity.txt`）；net472 330,240B。
**教训**：M19 前两版没抓到——因为断言只观察"返回 false"，而守卫被删后下游 `draftId` 判空仍然返回 false。加一个可观察的 `Ignored` 计数后才有牙。**凡是"删掉守卫仍返回同样结果"的地方，断言必须盯副作用，不是盯返回值。**

### 还差
P2.1e 死亡/尸体同步、P2.2 战斗表现、P3 尸潮统一、P5 面板原生化。


## Q. P3 尸潮：房主决定，客机重建（Stage 41，2026-11-15 夜）

**用户提出的问题**：客机完全不刷怪，会不会影响任务/事件？——**会**。游戏里的"来袭"提醒、事件卡、击杀计数挂的是**波次对象**（`Swarm`），不是零散的人。把波次整个抹掉，客机本地那套事件系统就看不到东西了。

**因此改方案**：不是"客机不刷"，而是"**客机刷什么由房主说了算**"。

| 环节 | 做法 | 依据 |
|---|---|---|
| 停掉客机的"自作主张" | 前缀挡 `SwarmSpawner.OnHourChanged`（`private void`，SwarmSpawner.cs:176）——**返回值是空，挡掉不会给调用方一个 null** | 这也是不能直接拦 `SpawnSwarm()` 的原因：它返回 `Swarm`，拦掉就返回 null |
| 房主上报波次 | 后缀在 `SpawnSwarm` 上读刚生成的波次：`Swarm.Groups`（Swarm.cs:135）+ `Group.Type` + `Group.Characters.Count` | 一条消息带一整套构成 |
| 客机重建 | `Swarm.Factory.Create(id)`（Swarm.cs:46）+ 逐队 `Swarm.Add(Group)`（:445），队伍用官方 `GroupBuilder` 按模板/人数/位置重建 | **连波次对象一起重建**，所以客机的事件/提醒照常工作 |
| 不重复 | 重建出的队伍用 `NetGroups.Register(hostId, group)` 挂到房主的组 id 上，目的地流直接驱动它们，不会再生成第二份 | 队伍流与波次流不打架 |

新消息 `NetMsg.Wave=16`：`waveId + [hostGroupId, draft, x, z, members]`。同一 waveId 只重建一次。

### 验证
回归 **109/109**（Stage 41 八条宿主断言 + 三条契约）；变异 M20b（压制函数恒真）、M21（波次人数丢失）均抓红并逐字节复原（`.hunt/evidence/horde-sanity.txt`）；net472 336,384B。

### 还差（P3 的第二半）
**击杀按总数对账**：目前两边的波次是同一份"入场名单"，但各自打各自的，人数会逐渐分开。要做的是房主定期上报每队剩余人数，客机裁掉多余成员（需要核实 `Group` 的成员移除接口，不能直接改血量作弊式抹人）。这是 P3 剩下的工作。


## R. P3 第二半：人数对账 + 可读性（Stage 42，2026-11-15 夜）

### 人数对账（击杀同步）
- 数据来源不用另开通道：队伍流里本来就带 `Members`（房主每 0.5 秒报一次）。
- 客机对每支被驱动的队伍：`TrimCount(local, host, cap)` 算出这一拍要少几个人（纯函数），然后**用游戏自己的死亡**处理掉：
  `Character.Kill(SubtractionHpReason.Enemy)`（Character.cs:1466），失败则退回 `Group.RemoveCharacter`（Group.cs:1513）。
  **不直接改血量作弊**——这样死亡动画、掉落、尸体都是游戏自己的。
- 整队被打光（host=0）时用 `Group.KillAllCharacters`（Group.cs:1204）一次清场。
- 每拍最多处理 `TrimPerTick=8` 人，避免一波全灭时卡帧。
- 边界：对账是**每 0.5 秒一次**、按**队伍**粒度。所以交火过程中两边会短暂差几个人，半秒内收敛。要做到"每杀一只立刻同步"，得改成逐击杀事件流（下一步，非必须）。

### 玩家体验（自发优化）
| 问题 | 处理 |
|---|---|
| 指令被拒只写日志，玩家点了没反应还不知为什么 | `PushNotice` + 状态栏 6 秒提示（例：`! 木料不够`） |
| 十二条快捷键无从发现 | `Alt+H` 打开帮助页，逐条列出全部键位与菜单操作 |
| 状态栏越堆越长 | 提示/尸潮/待确认按需出现，无内容不占位 |

### 验证
回归 **113/113**（Stage 42 五条宿主断言 + 四条契约）；变异 M22（对账恒不生效）、M23（拒绝静默吞掉）均抓红并逐字节复原（`.hunt/evidence/trim-sanity.txt`）；net472 338,432B。

**流程教训（第三次同源）**：`idem()` 只在**所有替换都成功**后才落盘，所以当第二段锚点写错时，第一段"ok"其实没写进文件，编译才报字段不存在。**改完必须回读验证**（`grep` 关键字），不能只看脚本打印的 ok。


## S. P5 原生界面：客机直接用游戏自己的建造菜单（Stage 43，2026-11-15 夜）

**修正一个错误判断**：之前说"客机界面只能自制"，是把自己的封堵当成游戏限制。客机跑的是完整客户端，菜单/光标/预览本来就在。

### S.1 原生放置的唯一确认点

| 跳 | 证据 |
|---|---|
| 松开左键 | `PlaceObjectsCursor.OnReleasedPrimary`(:173) → 校验 → `PlaceableCursorUser.OnCursorReleased(placeObject: true)`(:188) |
| 线性/网格放置 | `PlaceObjectsInSingleLineCursor.HandlePlacingObjects`(:192) → `CallCursorReleasedOnCreateObjects`(:236) 逐座调用同一方法 |
| 每种可放置物各重写一次 | Tower:197、Gate:174、AreaStructure:91、PlaceableProductionObject:204、ConvoyStructure:199（**全语料只有这 5 处**） |
| 真正的落地 | `PlaceableObject.InvokeOnPlaced()`(:132) → 事件 + `InvokePlaceableStructurePlaced()` |

**为什么钩 `OnCursorReleased` 而不是 `InvokeOnPlaced`**：`PlaceableStructure.PlaceBeforeLoad`(:216) 载入存档时也调 `Place()`，而 Tower/Gate/Convoy/ProductionObject 的 `Place()` 内部会调 `InvokeOnPlaced`（Tower:249 等）——钩在那里，**读档时会把全城的楼当成玩家刚放的**，逐座下单。`OnCursorReleased` 只有玩家确认才会走到，读档永远不经过。

### S.2 实现

- `NetNative`：枚举 `PlaceableObject` 的所有非抽象子类 → 取各自 `DeclaredOnly` 的 `OnCursorReleased(bool)` → 打 **postfix**（`null, HarmonyMethod(postfix)`）。
  **不能用 prefix**：该方法返回 `AggregatableWork`，前缀返回 false 会把 null 交给调用方。
- postfix 只做三件事：`placeObject == false` 直接跳过；不是"客机在会话中"跳过；否则 `Draft.Id` + `PlaceableObjectType` + `transform.position` → 下单。
- 本地这座楼立刻转镜像体（`NetBuild.AdoptLocal`：从工人派发表摘除、`Replica=true`、进度由房主驱动），并 `NetPredict.Remember` 记住；房主回执 `OpCreate` 按"同蓝图 + 8 米内"认领**这一座**，不会再生成第二座。
- 接管另挂一处：`AdaptController.StartFullFullAdapt` 的 postfix（`AdaptController.cs:65`），同样只在客机生效；房主执行时 `ShouldRoute=false`，不会回声。
- 顺手补一个洞：输入守卫原来是"冻结才拦"，而客机在时钟可驱动时**不冻结**——等于客机可以随便在本地盖楼而房主不知道。现改为**会话驱动**（`Restricted`），并且当原生菜单已接时只拦无法转发的三种流程（局部/垂直改造、自定义建筑、拆分公寓），被拦时屏幕上有提示。

### S.3 验证

回归 **119/119**（静态契约含 Stage 43 六条）；宿主 Stage 43 共 **11 条**（离线不可挂载要说清、取消不算订单、房主不接管、读不出蓝图则拒发、镜像体被回执认领而非重复、异地不同蓝图不误认、守卫放行/拦截两侧）；变异 M24（取消当成订单）、M25（又把原生菜单全拦回去）均抓红并逐字节复原（`.hunt/evidence/native-sanity.txt`）；net472 **345,088B**。

### S.4 仍然本地化

局部改造（拖楼层）、自定义建筑、拆分公寓仍然拒绝（有提示）；资源/人口面板显示的是客机本地镜像值，真实库存在状态栏——这两项要么需要新转发通道，要么需要账本单向镜像，属下一轮。


## T. 客机本地先执行，房主只当裁判（Stage 44，2026-11-15 夜）

**用户提问**：为什么客机的行为要房主来执行？——答案是"只有一部分必须"，而我此前把所有世界变更都塞给了房主，多了一个来回。

### T.1 判据（三条全中才可以本地先做）
① 两边已有相同输入；② 结果能被权威流自我纠正；③ 猜错只导致动作重来，不导致死人/丢钱/换主。
移动、撤回三条全中；攻击不中（本地一次判定可能让对面多死一个，而 `TrimCount` 只裁不补，误差会累积）。

### T.2 实现
| 项 | 做法 | 原因 |
|---|---|---|
| 句柄 | `GroupState.Handle`（`NetHost.HandleOf`）随组流下发；客机 `NetGroups.IndexHandle(handle, id, group)` | 客户端原来只知道字符串 id，`NetCmd` 的指令句柄解析不到本机对象 |
| 白名单 | `NetCmd.IsLocalSafe`：仅 `SquadMove` / `Recall` | 其余一律回房主 |
| 本地执行 | `NetPatches.Issue` → `TryLocalOrder(cmd)` → `NetCmd.Execute(cmd, LocalEnv())`，然后照常上报；只有返回 ok 才计 `LocalOrders` | 本机还没有这支队伍时不算"已执行" |
| 防重启 | 本地下完单后 `NetGroups.RememberTarget(handle,x,z)`（经 `NetCmd.PeekMove` 取回句柄与目的地） | 否则房主下一包目的地会让 `ShouldIssueMove` 判定"变了"，把刚起步的走路重启，肉眼可见一顿 |
| 边界 | `LocalEnv()` 里没有 `SetTide`/`SetPact`/`Coop`/`OrderTarget` | 写不出来就不会被误用 |

### T.3 验证
静态契约 **123/123**（+4）；宿主 Stage 44 共 **9 条**（白名单两侧、指令种类识别、移动回读、句柄映射、自身目的地不被覆盖、未知句柄不污染、本机执行只作用于自己那份、不可执行不计数）；变异 M26（所有指令都本地跑）、M27（忘掉自己下的目的地）均抓红、逐字节复原（`.hunt/evidence/local-sanity.txt`）；net472 **346,624B**。


## U. 游戏内自检（Stage 45，2026-11-15 夜）

十五层反射脊柱，任何一层失手都是**静默失效**（点了没反应）。真机联测前必须让它自己报出哪一环死了。

| 项 | 做法 |
|---|---|
| 采集 | `NetDiag.Collect(hosting)` 逐层读各自已有的 `Bound/Installed/Loaded/Native/Following/Suppressed` 与 `Unavailable` 原因，返回 15 条 |
| 角色区分 | `GuestOnly` / `HostOnly`：本角色不用的层标 `NotNeeded`（页面显示 `－`），**不会**把房主的自检报成异常 |
| 三态 | `✓` 正常 / `！` 该起来却没起来（带原因）/ `－` 本角色不用 |
| 屏幕 | `NetDiag.Verdict` 有异常时给状态栏一行「自检 N 项异常（Alt+J）」；正常时不占位 |
| 入口 | `Alt+J` 打开面板，每秒刷新，只写人话（无 `res_`、无异常类名、无空占位） |

**验证**：契约 **127/127**（+4）；Stage 45 共 **8 条**；变异 M28（自检永不报警）、M29b（房主页不再标记"本角色不用"）均抓红、逐字节复原（`.hunt/evidence/diag-sanity.txt`）；net472 **349,696B**。

**教训（第四次同源）**：`idem` 的重复检查串必须**逐字符等于插入块首行**，我连续四次写成了意译版本，导致同一契约块被插两份；正确姿势是把首行存进变量、既用它做守卫又用它拼块。另外本轮 M29 首次存活，原因是断言只查了"客机页有 `－`"，而变异只影响房主页——**凡"两侧对称"的页面，两侧都要断言**。


## V. 库存面板单向镜像 + 局部改造转发（Stage 46/47，2026-11-15 夜）

### V.1 面板为什么显示假数
原生资源面板读 `StockroomsController.Container`（本机）。客机有自己那份世界，容器里是它自己的数 → 与 B 真实持有必然分叉。**改成把房主发的数写进本机容器**：`GameBridge.ResourceQuantity` 读、`ForceAddResource`/`TryRemoveResource` 写（与面板同一容器），阈值 1 单位、读不到（-1）不写。单向：从不回传。

### V.2 局部改造的真实形状
| 跳 | 证据 |
|---|---|
| 入口 | `AdaptController.StartPartialAdapt(building, draft, isExtraAdapt)`(:76) → 按 `_adaptConfig.SelectAdaptationStyle` 选 `_verticalAdaptCursor` / `_horizontalAdaptCursor` |
| 拖动值 | `PartialAdaptCursor.AdaptValue`（0..1，`VerticalAdaptCursor` 用屏幕高度插值，:36-39 直接写材质进度） |
| 提交 | `PartialAdaptCursor.OnReleasedPrimary`(:79) → 置 `AdaptConfirmed`；短按=1（触发 `OnStartFullAdaptBigBuildingByOneClick`），拖拽=触发 `OnStartPartialAdaptation` → 订阅者 `AdaptController.HandleOnDeselect` |
| 落地序列 | `HandleOnDeselect`(:115) 尾部：`PartialBuildingHandler.SetTargetValue(_currAdaptValue)` + `StartAdapt(CurrentDraft)`（追加则 `SetTargetValue` + `StartExtraAdapt`） |
| 可用接口 | `Building.PartialBuildingHandler`(public, :644)、`BuildingMaterialChanger`(**internal 字段**, :479)、`StartAdapt`/`StartExtraAdapt`(public) |

**实现**：客机钩 `PartialAdaptCursor.OnReleasedPrimary` → 读 `AdaptValue`/`Building`/`IsExtraAdapt` + `AdaptController.CurrentDraft` → 发 `PartialAdapt`(12)；房主 `NetAdopt.StartPartial` 复刻上面那一段（样式枚举取自 `SetAdaptationStyle` 的**参数类型**，不猜命名空间），并先 `AttachPurse`。比例 ≥0.995 视为"整栋"，交给完整认领钩子，避免重复下单。

### V.3 验证
契约 **135/135**（+4）；Stage 46 共 **10 条**（阈值、方向、读不到不猜、写入落到容器、回扣、整包心跳、稳态无写入、拒绝上报、单行自述、reset）；Stage 47 共 **7 条**（份额/楼/样式在线上、指令可识别、异种指令不误读、追加标记、主机不可用要说原因、无光标忽略、拖拽光标放行）；变异 M30/M31（镜像阈值与空库存猜测）、M32/M33（继续拦拖拽、丢楼号）全部抓红并逐字节复原（`.hunt/evidence/mirror-sanity.txt`、`partial-sanity.txt`）；net472 **355,840B**。


## W. 配置入口简化（Stage 49，2026-11-16）

**问题不是功能，是入口**。小白玩家要联机得连过：命令行安装 → 手改 1149 行 JSON 找第 996 行的 `Multiplayer` → 自己 `ipconfig` 查房主 IP 并手抄 → 记 12+ 快捷键。任一步错，症状都是"按了没反应"。且本机 IP 是动态的（同机两次查到 .6/.5），手抄不可靠。

**做法（只改入口，内核零改动）**：一个双击 `.bat` + 一个 Python 向导。向导动态枚举本机 IPv4（UDP connect 找出口网卡 + `gethostbyname_ex` 兜底），房主选 1 亮出自己的地址让玩家转发，客机选 2 填地址；`valid_ip` 校验四段 0–255；每次改动 `backup()` 用毫秒+序号命名（秒级会撞名覆盖——本轮真实抓到的 bug），`write_cfg` 先 `json.loads` 自证、写盘再读回、`os.replace` 原子替换，失败 `shutil.copy2(bak, path)` 回滚。只写 `Multiplayer.Enabled` 与 `HostIp`，其余字段不动。

**坑**：Windows 上 `.bat` 中文文件名/内容会编码损坏 → 用 ASCII 文件名 `NET-SETUP.bat` + `chcp 65001`；`py -3` / `python` 双探测。

**验证**：向导 17/17、变异 M36/M37 抓红复原、主回归 143/143。已把三个文件部署到游戏目录（`NET-SETUP.bat`/`net_setup.py`/`怎么联机.txt`），只读自检确认能自动定位游戏目录且不改配置。


## X. 双基地联机（Stage 50，2026-11-16）

**需求对齐**：用户要"同一座城市里两个能各自经营、都能被尸潮打、能一起守的基地"。13 题全部问清并记入 `联机方案-对齐稿.md`。关键纠正：之前误说"两份游戏各一基地"——错，那样无法互动；**真算数的只有房主那份世界**，客人是显示屏+遥控器，操作发指令给房主执行。

**核心洞察（不硬破 110 处）**：静态 `HqController.MainHeadquarter` 被 110 处读，硬改是灾难。但第二基地本质是另一栋 `IsHq=true` 的原生楼（`Structure.IsHq => Draft.IsHq`），游戏自己有 `_availableHq` 池。所以只改三处路由：①认领 = 客人挑楼发坐标 → 房主 `BuildingsController.GetBuildingsByPosition` 找楼 → `AdaptImmediately(bld_hq)`（照抄 `HqSetterController.OnSelectionConfirmed:225`），登记进 `NetBases`；②尸潮 = hook `Swarm.StartAttackingHq` prefix，按注册表把 group 分流到两个基地（复用 decoy 的 `TargetHandler.SetTarget` 路径），返回 false 阻止原版全打一个；③失败 = hook `GameOverController.HandleHqFallen` prefix，仅 `AliveCount==0` 才判负。**静态基地一个字节不改**。

**钩子铁律**：`Active` 委托必须要求 `SessionActive && _hosting && NetBases.Count>0`；`Watch()` 每帧查 `IsRuined`/`IsDemolished` 标记失守并清 Structure 引用以支持重建；`CurrentDay` 走 `NetClock.LocalDay()` 不能用离线恒 0 的 GameBridge.Day。

**指纹 bug（用户点破）**：原 `MapFingerprint` 只用 `Map.Bound.Size`，很多城市同尺寸 → 不同城也连上 → 建筑错乱叠加。改用 `Map.Coordinate` 的 `Tx/Ty/Zoom`（`GoogleGeoTileCoordinate` 字段）做哈希，边界尺寸仅兜底。

**验证**：契约 151/151、宿主 422 条（Stage 50 新增 13 条）、变异 M38（单失守判负）/M39（尸潮不分流）/M40（hook 被 `false&&` 短路）全抓红并逐字节复原；net472 **366,592B**，哈希 `57076772…` 已覆盖安装。M40 存活过一次——契约只数 `Harmony.Patch(` 出现次数，短路守卫文本不变 → 补一条禁止 `false && start` 且校验守卫行序。

**未做到（如实）**：客人"一键自动进城"没做——NET-SETUP.bat 能配地址+启动游戏，但没法替玩家在游戏 UI 里选城市点开始。玩家必须手动选同一座城，选错被挡住。


## Y. 主菜单注入：游戏内图形化联机配置（Stage 51，2026-11-16）

**做法**：hook 真主菜单 `UI.EscMenu.MenuCanvas.Awake` 后置，克隆现成的 `settingsBtn`（`UnityEngine.Object.Instantiate<GameObject>`）→ 改 `MenuButton.buttonText`(TMP) 为"联机模式" → 经 `MenuButton.button.onClick`（UnityAction 无参，避开 PointerEventData 签名）绑打开面板。因 Boot 等 30 帧才装 hook、菜单可能已 Awake，另加 `InjectExisting()` 用 `Object.FindObjectsOfType(MenuCanvas)` 补插；`HasInjectedButton(panel)` 幂等防重复。

**配置面板**：全反射造 uGUI（Canvas/Image/TMP Text/TMP_InputField/Button），中文字体 `CreateDynamicFontFromOSFont("Microsoft YaHei")`。三角色按钮 + IP/端口输入 + 保存/取消。保存只改 `Multiplayer` 的四键（Enabled/HostIp/Port/PlayerName），`JObject` 改完 `File.Replace` 原子写 + 备份，再反射调 `ModPackBootstrap.Reload()` 立即生效。

**纯逻辑**：`NetMenuConfig`（无 UnityEngine/Newtonsoft 依赖）管 IP 四段校验、端口范围、角色语义、Mutations、文案。

**验证**：契约 157/157、宿主 433（Stage51 +10）、变异 M41（无 IP 上限）/M42（单机不关）/M43（去重守卫删掉）/M44（原子写删掉）全抓红逐字节复原；net472 **377,856B** 哈希 `acd34545…` 已部署。M43 首轮存活——契约只查函数存在，删调用抓不住，补"调用点在 AddButton 里"断言。

**真机未验证（高风险）**：`InjectExisting()` 用 FindObjectsOfType 找 MenuCanvas——若 Boot 时主菜单尚未实例化、或在别的场景，按钮插不上。日志有 `menu inject armed|hooks=1` 和 `menu button added` 可判定；按钮没出现就用 NET-SETUP.bat 兜底。TMP 输入框在反射造的 Canvas 里能否正常接收键盘输入也没真机验证。


## Z. GUI 直连免快捷键 + "自动进城"的可行性判断（Stage 51b，2026-11-16）

**做成**：GUI 加【开房并开始】/【加入并开始】两按钮 → `StartMode(role)` 保存配置 + `NetPatches.RequestSession(role)` 记下待办 → DontDestroy 的 runner 每帧 `TryPendingSession()`，等 `MapFingerprint()!=0`（城市生成完）自动 `HostRoom/JoinRoom`。**玩家进游戏后不用按 Alt+O/I**。会话是纯 C# 静态字段不随场景销毁；`HostRoom/JoinRoom` 加 `if(_session!=null) return` 防 GUI+键重复触发。

**为什么"客机主界面按一下直接进房主世界"做不到（如实告知，不硬上）**：
1. 死循环：`JoinRoom` 要 `MapFingerprint()!=0`，即客机必须先有一座城才能连；而"自动加载房主城"又需要先连上拿到坐标。
2. Welcome 握手里只有 `MapFingerprint`（一个哈希），**没有可用来加载的 Tx/Ty/Zoom**，且握手发生在已有地图之后，来不及。
3. 唯一换图路径是游戏自己的迁徙车队 `MigrationConvoyController`（要车队/弹窗/换存档/换图重建场景）——hook 它去加载房主城市会牵动存档、人口、基地注册全部内存状态，风险极高，会把已跑通的东西推倒。

**结论**：GUI 能免掉快捷键、能一键配置+排队会话；但"玩家不用选城市、直接空降房主世界"在当前架构下不做。玩家仍需用游戏自己的新游戏/加载进一局并选同一座城，之后联机自动连上。

**验证**：契约 160/160、宿主 439、变异 M45（去掉自动开房 tick）/M46（加入按钮不排队）全抓红并复原；net472 378,880B 哈希 `22928aec…` 已部署。


## AA. 城市坐标自动同步：不再靠玩家约定（Stage 52，2026-11-16）

**用户点破**：真实地图游戏选城范围巨大，靠两人约定选同一座城不可靠。上一轮我说"做不到"下结论太快。

**重新核实后的解法（打破死循环）**：连接层 `NetLink` 是纯 TcpClient，**不依赖地图**。卡点只是我自己在 `JoinRoom` 加的 `MapFingerprint()==0 就拒绝`——那不是协议要求。握手 `HandleWelcome` 里两端各算 fingerprint 比较。于是：
1. 房主 `SetCity(tx,ty,zoom)`（读 `Map.Coordinate` 的 Tx/Ty/Zoom），Welcome 消息**尾部追加 3 个 I32** 发城市坐标；
2. 客机 `JoinRoom` 允许 fingerprint=0（主界面无地图）先连；`HandleWelcome` 里若自己 fingerprint==0 → 记下房主坐标+fingerprint，**先 Activate 不拒绝**（Stage 31 的"不同城拒绝"仍成立，因为那是两边非0）；
3. `OnCityInfo` 回调 → `OnHostCityOffered` → 比对本地城市，不同则 `LoadTileWithConfiguration(tx,ty,zoom,...)` 自动加载房主那座城；加载完 fingerprint 自然对上，已开的会话继续用。

**会话跨场景**：`_session` 是 NetPatches 静态字段、NetSession 是纯 C#，**场景重建不销毁**；握手只在连接时校验一次，加载城市后不再校验，所以连接保持 Active。场景切换时 `Wire` 的 OnActivated 不会重跑——没问题，数据流(快照/增量)是幂等的。

**反射加载的坑**：`LoadTileWithConfiguration` 参数含 `Vector2Int`/`bool`/`CacheParameters` 等值类型，`ps[i].DefaultValue` 可能是 `DBNull` → 必须 `Activator.CreateInstance(paramType)` 造零值，否则 Invoke 收到 null 抛异常。

**验证**：契约 164/164、宿主 441（Stage 52 用真实 TCP 测无地图客机拿到坐标、不同城仍拒绝）、变异 M47（不发城市）/M48（恢复拒绝无地图客机）/M49（禁止自动加载，首轮存活→补"防短路"契约）全抓红复原；net472 **381,440B** 哈希 `7ec93f06…` 已部署。

**真机未验证**：握手回调里同步调 `ScenesManager.LoadGame` 的时序（场景切换打断当前 Tick）、加载期间房主状态流涌入——有 try-catch + 提示手动兜底，但需真机确认。


## AB. 局域网房间自动发现 + 三项可行性判断（Stage 53，2026-11-16）

### 免输 IP（已做）
`NetDiscovery`：房主开房时每秒广播一个 UDP 信标（固定端口 47777，magic `0x49465A31` 过滤杂包，携带房间名/端口/城市/人数）；客机打开配置面板即扫描，`PeerBook` 按 **IP 去重**、`PeerTtlSeconds=4.5` 过期剔除（房主退出几秒内消失），面板显示"找到 N 个房间，点【用找到的房间】自动填入"。UDP 线程参照 `NetLink` 的后台线程模型；手工 IP 输入保留作防火墙兜底。

### 更多人（>2）：能做，工程大 —— 未做
硬障碍是**连接层单连接**：`NetLink.Listen` 里 `listener.Start(1)` 且 `AcceptTcpClient()` 只接一个，`NetSession` 只有单个 `_link`。要支持 N 人需要：TcpListener 常驻接受循环 → 每个 peer 一个 NetLink/会话 → `NetPatches` 的 `_session` 从单值改集合 → 快照/增量按 peer 广播 → `NetHost` 句柄分配与基地归属按 peer 分桶 → 失败/踢人/重连策略。牵动面覆盖整个 NetPatches，属中等偏大改造。

### 开放世界大厅：当前架构做不到 —— 未做
纯 P2P，没有中心服务器、没有账号、没有房间列表服务。真要做需要公网服务器（房间注册/查询/中继）+ 客户端房间浏览器 + NAT 穿透/中继。这是另一个产品，不是本 mod 的一层。

### 验证
契约 **167/167**、宿主 **449**（Stage 53 +8：信标往返、杂包拒绝、坏端口拒绝、按 IP 去重、过期剔除、短间隔保留、外来合法包被 magic 拒）；变异 M50（去 magic 首轮存活→补"字段全合法但 magic 错"断言后抓红）、M51（永不过期）、M52（按 ip+房间 作键导致同机重复）全部抓红逐字节复原；net472 **386,560B** 哈希 `2c038138…` 已部署。


## AC. 第三方联机工具 + 游戏更新失效面（2026-11-16）

### 小蓝盾 / Radmin VPN 类工具：可用
它们本质是**虚拟局域网**（给两块网卡虚拟 IP，做二层隧道）。本项目是**纯 TCP 点对点**（`NetLink` = TcpClient），不依赖真实同一网段，所以只要双方在同一虚拟网、填对虚拟 IP + 放行 7777 端口即可。
**限制**：`NetDiscovery` 的自动发现靠 **UDP 广播**（端口 47777），多数虚拟网卡不转发广播 → 自动搜房在这种工具下**大概率搜不到**，需手动填虚拟 IP。这是设计上已留的兜底（手工 IP 永远在）。

### 游戏更新后哪些会失效（按脆弱度）
| 层 | 依赖 | 官方改动概率 | 理由 |
|---|---|---|---|
| 配置覆写 57 条 | `Config` 子类**字段名** | **低** | `Config : ScriptableObject`，字段名=序列化数据契约，改名会让所有存档/配置资产失效 |
| 反射类型 93 个 | 完整类型名 | 低-中 | 命名空间/类名极少改（等于全项目重构），但大版本重排目录有可能 |
| Harmony 方法 159 个 | 方法名 + 签名 | **中-高** | 内部实现随时可能重构/改名（尤其战斗、AI、建造校验） |
| 私有字段 26 个 | `GetField` 字面量 | 中-高 | `[SerializeField]` 私有字段最易被重命名 |
| 存档字段（双基地/账本） | 自家 JSON | 极低 | 自己的格式 |

**结论**：配置层最稳（数据契约），Harmony 挂钩最脆（实现细节）。官方技术人员视角——**大概率会改**的：战斗数值与 AI 行为（平衡性补丁）、建造校验规则、UI 布局；**大概率不会改**的：`Config` 字段名（改=废存档）、核心类型名、存档结构。所以真机跑通后，最该盯的是战斗/建造相关钩子。

### 已做的防御
`VersionGuard`：启动时读 `Application.version`，与上次记录（`IFZ.ModPack/game-version.txt`）比对；变了就探测 7 条关键脊柱（人物/建筑/基地/库房/资源/建筑目录/时间），把缺失项写进 WARN + HUD 状态行。**游戏更新后不再静默失效，而是明确告诉玩家哪块挂了。**

### 验证
契约 170/170、宿主 458（Stage 54 +9）、变异 M53（版本变化不识别）/M54（缺失清单被吞，首轮存活→补"离线必报N项"断言后抓红）；net472 388,096B 哈希 `c7914b79…` 已部署。


## AD. 玩家视角问题清查与修复（Stage 55，2026-11-16）

**致命（功能性不可用）**
| 问题 | 根因 | 修复 |
|---|---|---|
| 配置面板**按钮完全点不动** | Canvas 缺 `GraphicRaycaster`（uGUI 不收指针事件） | `EnsureRaycaster()` 装上；HUD 本来有、面板漏了 |
| 面板在 4K/小屏尺寸错乱 | 缺 `CanvasScaler`，560×420 按像素渲染 | `EnsureScaler()`，参考分辨率 1920×1080、match 0.5 |
| 面板无法关闭 | 只有"取消"按钮，Esc 穿透到游戏 | `TickInput()` 每帧检测 Esc；`PanelOpen` 让 `HandleKeys` 整体短路 |

**视觉/可读性**
- HUD 原在**左上角**，压住游戏自己的资源/时间面板 → 改**左下角**锚点
- HUD 高度 56px 装不下多行 → 最小 96px；一行拼 12 段信息 → 精简为「联机[角色] 对方 · 交战 · 延迟 · 基地 · 库房 · 工地 · 尸潮」，诊断项退回 Alt+J
- 状态行不说你是谁 → 加 `联机[房主]` / `联机[客机]`
- 基地状态不在屏上 → 同一行显示「基地 我在/房主在」

**操作/反馈**
- 断线后 HUD **冻结在最后一帧**（`if (!SessionActive) return;` 在刷新之前），玩家以为还连着 → `_detachedNotice` 12 秒明示"联机已断开：<人话原因>"，`PlainReason` 把 connection lost/different map/version 翻译成可操作的话
- 按 Alt+E 无任何即时反馈 → 按下即 `PushNotice("正在认领脚下这栋楼…")`，成功再提示"基地认好了"
- 加载房主城市只提示 6 秒（实需几分钟）→ `PushNotice(text, seconds)` 重载，加载提示 180 秒
- 客机进房不知道做什么 → 首次进会话且无基地时一次性引导"走到一栋楼旁按 Alt+E"

**验证**：契约 176/176、宿主 464（Stage 55 +6）、变异 M55b（去 raycaster，首轮因契约匹配到函数定义而存活→改断言调用点）、M56（按键穿透）、M57（HUD 回顶部）全抓红复原；net472 **390,144B** 哈希 `9e019396…` 已部署。


## AE. 房主开销实测 + 为什么是快捷键/自绘面板（Stage 56，2026-11-16）

### 房主每帧的真实成本（逐行核对）
| 频率 | 动作 | 规模 | 判断 |
|---|---|---|---|
| 10 Hz | `_delta.BuildDelta()` → `Sample()` → `CollectUnits()` | 遍历所有小队组 + 所有敌人组及其成员 | 单位多时是主要常量开销 |
| 每帧 | `HandleKeys` / `NetView.Tick` / `MenuInject.TickInput` | 几次 `Input.GetKey` | 可忽略 |
| 0.5 Hz(2s) | `NetSync.Scan()` | **7 个控制器 × 其全部对象**，每个读 4-6 个反射属性 | **最大单项**：1000 栋=每轮 5-6k 次反射 + 1000 个 `WorldBuilding` 分配 |
| 0.5 Hz | `NetBuild.Tick` / `NetBases.Watch` | 工地数、基地数（通常 2） | 便宜 |
| 1 Hz | `BuildSlowState` | 读 5 个数 | 便宜 |

**发现并修掉的三处真问题**
1. **`GameBridge.ResolveType` 每次全量解析**：两次属性查找 + 一次方法查找 + 一次 Zenject 容器 Resolve，被同步循环每秒调 10-20 次 → 加 1 秒 TTL 缓存 + 场景失效（`ClearResolveCache`）。
2. **`NetDelta._last` 只增不减**：死掉的敌人永远留在字典里，一波尸潮几百条 → 每 300 tick（30 秒）对存活集压缩，`LastCompacted` 只记"缩小"不记"填充"。
3. **开销不可见**：新增 `NetPerf`（Stopwatch，复用无分配），给广播/工地/基地/建筑同步四处打点，`Alt+J` 自检页显示「同步开销 均x.xxms 峰x.xxms」。

### 为什么是快捷键，而不是原生操作
**能走原生的已经全走原生了**：
- 建造 → hook 原生建造菜单 `OnCursorReleased`（`NetNative`）
- 认领城市建筑 → hook 原生 `AdaptImmediately`（`NetAdopt`）
- 局部改造 → hook 原生拖动光标（`NetNative.PartialPost`）
- 客机库房 → 镜像进原生资源面板（`NetMirror`）

**必须用快捷键的，都是原生没有的入口**：
- `Alt+E` 认领基地：原版基地在开局由 `HqSetterController` 定一次，全程只有一个，不存在"再认领一个"的操作
- 送礼 / 尸潮压力 / 休战开战 / 袭击 / 撤回 / 招小队：mod 新增玩法，原生零对应 UI
- `Alt+B` 文字建造菜单：原生菜单接管失败时的兜底

根因：**客机的操作必须由房主那份世界来判定**。客机自己的世界是**在跑的**（`NetClock.Follow` 把时钟拽到房主每一天每一小时，native 走路/攻击/昼夜都在动），但它的关键状态——单位位置、建筑列表、资源、尸潮——持续被房主的数据校正，所以"在这里做完就算了"是不成立的：必须在原生动作发生后拦截并转发给房主。原生动作没有"发给别人执行"的语义，mod 侧因此必须有自己的一层入口。

（更正：早期版本确实用 `NetFreeze` 冻结客机世界，但那会让动画和走路僵住；Stage 47 前后改成"时钟跟随"，`NetFreeze` 只在 `NetClock` 绑不上的极端情况兜底。任何说"客机世界是冻结的"的描述都已过时。）

### 为什么是自绘面板
- 联机状态、对方基地、尸潮同步、自检诊断：原生完全没有这个概念，没有可注入的宿主面板
- 游戏 UI 是 prefab + `[SerializeField]` 绑定，运行时新增控件只能克隆现有控件（`MenuInject` 已用这招克隆主菜单按钮）或纯代码造
- **但资源类信息已经走原生面板**（镜像），没有重复造

### 可改进方向（未做，需要时再评估）
1. 把散落的十几个快捷键收进一个可点击的联机面板（按钮代替记忆）
2. 关键状态注入原生面板而不是自绘 HUD（每项都要单独 hook，成本高）
3. `NetSync.Scan` 分片轮转：目前每轮全扫，若建筑规模上千可降到"每轮 2 个控制器、1.5 秒一轮"，代价是进度条更新变慢

**验证**：契约 179/179、宿主 470（Stage 56 +7）、变异 M58c（禁用解析缓存，首轮因契约匹配常量名而存活→改为断言缓存分支本体）/M59（去掉压缩）全抓红复原；net472 **392,704B** 哈希 `6b4a7506…` 已部署。


## AF. "招小队"其实是作弊命令 + 原生面板注入（Stage 58，2026-11-16）

### 更正：招小队不是"mod 新增玩法"，是 mod 走了作弊捷径
我之前说"招小队原生零对应 UI"是**错的**。语料核实：
- **原生正规链路**：`SquadCreatorController` → `SquadCreationRequest(structure, memberInfo...)` → `SquadsCreator.CreateSquadFromRequest(structure, request)`，从 `workersToMembers` **消耗现有工人转职**，在带 `SquadCreatorModule` 的**兵营建筑**里排队训练，UI 是 `CreateSquadPanel` / `SquadTrainingModule` / `SquadRequestsQueuePanel`。
- **mod 用的**：`GameConsoleCommandHandler.SpawnSquadAt`，带 `[GameCommand(Unlocked = false, CommandAvailability = Full | Alpha)]` —— **未解锁的控制台命令**；实现是 `CreateRandomSquadWithVehicleTypeAt` = `_groupBuilder.Clear().SetCharactersCountToCreate(n).SetPosition(p).AssignVehicle(v).Build(...)`，**不扣资源、不消耗工人、无训练时间、瞬间凭空生成**。

结论：mod 的招小队是**绕过玩法平衡的作弊**，应改成走 `CreateSquadFromRequest`。未做，因为需要：房主侧找到客机可用的兵营（客机得先建一个）、构造 `SquadCreationRequest` 的成员/技能列表、把"训练进度"接进同步。工作量中等偏大，且与"双基地"耦合（客机的兵营属于客机基地）。

### 关键状态注入原生面板：做了最小可用版
核实到两个原生容器本来就支持动态加子物体：
- `TimePanelCanvas`：`Instantiate(WeatherBtnPrefab, parent)`、`Instantiate(ClockPrefab, parent)`
- `ResourcesPanelCanvas`：`Instantiate(item.PanelGroupPrefab, groupsContainer).InitializeResourceUIGroup(...)`
- `ResourcePanelGroupController.CreateResourceUI`：`Instantiate(resourceUiPrefab, parent)` → 资源行本身也是动态的

实现 `NativePanelInject`：hook `UI.TimePanelCanvas.Init` 后置，往它的 `parent` 塞一个 TMP 文本作为联机状态行。**渐进增强**：面板/parent/文本类型任一缺失就静默返回，自绘 HUD 继续工作；注入成功时自绘行只保留告警（避免重复）。`RemoveAll` 用反射 `Object.Destroy`（离线桩没有）。

**未验证**：布局效果（时钟面板的 parent 若是固定锚点而非 LayoutGroup，新行可能重叠）——这一项只能真机看。资源面板注入（可复用 `resourceUiPrefab` 得到完全原生外观）留作下一步，因为要处理 `InitializeResourceUIGroup` 反复重建的覆盖问题。

**验证**：契约 183/183、宿主 474（Stage 58 +4）、变异 M60（去掉 null-parent 保护）/M61（双份状态同屏）抓红复原；net472 **395,264B** 哈希 `fd8be8da…` 已部署。


## AG. 招兵改走原生兵营（Stage 59，2026-11-16）

**问题**：`SpawnSquadAt` 带 `[GameCommand(Unlocked = false)]`，是控制台作弊；`CreateRandomSquadWithVehicleTypeAt` 不扣资源、不消耗工人、无训练时间、瞬间凭空生成。用户指出"这不是游戏本来就有的操作吗"——对，原生有完整链路。

**改法**：新增 `NetRecruit`
- 招募：`SquadCreatorController.AddCreationRequestAtStructure(空技能, eq_basic_melee_weapon, eq_wear_default, 兵营)` — 原生会取该兵营的工人、从兵营仓库扣武器/护甲、排队训练
- 兵营定位：`StructuresWithSquadCreator` 列表 + 坐标就近（60 米内）+ **归属校验**（不是你的兵营不能招）
- 完成：hook `SquadsCreator.CreateSquadFromRequest` 的 postfix（`__result` = 新队伍，`__0` = 兵营），按兵营归属把队伍 `NetLabor.Enlist` 给客机
- 旧指令 `SquadCreate` **保留常量但执行分支直接返回拒绝语**（"招小队已改为走兵营训练"），既不断旧客户端也不放行作弊
- 玩家入口：~~`Alt+V` 从"凭空造小队"改为"兵营排队训练"，按下即提示"正在兵营排队训练…"~~
  → 2026-11-17 已废弃该快捷键：招兵回到游戏原生入口，客机点**自己的兵营** →
  「创建小队」按钮（武器/装备/技能按面板所选），prefix 拦下本地执行、把同一份
  选择发给房主，训练完成后小队按兵营归属进客机队伍。详见 `NetRecruit.AddRequestPrefix`。

**失败语义（三选一说明）**：没兵营 → "这附近没有兵营（要先盖一个带训练模块的建筑）"；不是你的 → "这个兵营不是你的"；没排上 → "确认这个兵营有可用的工人和武器"。

**验证**：契约 187/187、宿主 479（Stage 59 +5）、变异 M62（恢复控制台作弊）/M63b（去掉归属校验）抓红复原；net472 **400,384B** 哈希 `f1104ad5…` 已部署。

**真机未验证**：`Structure.SquadCreatorModule` 是 internal 字段、`AddCreationRequestAtStructure` 的参数（`List<StaticSkillInfo>` 空列表 + 默认 ResourceID）能否被接受；训练完成时的归属判定依赖 `Structure.GetId` 与基地注册表一致。
