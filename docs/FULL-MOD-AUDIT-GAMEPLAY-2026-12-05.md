# 1.3.6 全模组审查：玩法、原生补丁与生命周期

审查基线：`35db30dcc8a71aba4338266bd0992e9704d3cb90`，候选版本 `1.3.6`。本报告第一轮为全文件静态追链，读取现有 `decompiled/Ifz`，未启动游戏，不把静态证据称为游戏复现。主会话后续授权修复 GP01，验证记录待串行执行后补充。

## 确认缺陷

### GP01 [HIGH] 快照捕获失败被当作无侧车的成功保存

- 位置：`modpack/src/GameplayPersistence.cs:285`、`:299`、`:309`、`:419`、`:568`。
- 触发：原生资源容器读取抛错使 `NetCoop.CaptureSaveSnapshot()` 失败，或玩法 `Capture/Validate` 失败，或保存根目录解析失败。
- 调用链与根因：`NativeSavePrefix` 三个 catch 仅警告，仍把缺少 Progress/CoopSnapshot/roots 的 PendingSave 交给原生保存；`NativeSnapshotPreparedPostfix` 未检查捕获是否完整。`NativeSavedPostfix` 从 `saved=true` 起算，空 Progress/CoopSnapshot 被跳过，因此可清掉旧警告并删除旧 native 备份。旧 coop.json 仍绑定旧 marker，`NetCoop.Load:1011-1024` 会拒绝并清空房间侧车状态。
- 玩家表现：原生提示保存成功，下一次载入时独立基地、余额、所有权等模组进度丢失，或玩法进度被拒绝；捕获错误本身没有玩家可见失败。
- 原生机制：`SaveHandler.SaveGame:259-322` 的 try 包含 `SerializeSaveInfoByDirPath:279`，旧目标删除在 `308`；故可以在 Prepared 回调拒绝，保住旧原生和侧车，并沿原生 result=false 路径返回。
- 现有保护：marker、原子侧车替换、previous native 备份只保护已经完整捕获的快照；空字段绕过这些提交检查。
- 修复边界：记录捕获错误，在写 marker、删除旧目标前使整个保存失败；不制造空快照。
- 失败测试：真实坏余额读取/NaN 玩法状态，覆盖已有槽与新槽，断言 native false、旧 native marker/data 与两个侧车逐字不变、新槽不存在、保存门禁释放，修复后重试成功。
- 置信度：高。

### GP02 [HIGH] 默认建造放宽会跳过后续物理校验

- 位置：`modpack/src/BuildFreedom.cs:270-295`。
- 触发：默认 IgnoreSlope/IgnoreMinDistance 为 true，待放建筑同时不满足坡度/距离及任一重叠、水域、地图边界限制。开启 IgnoreRoad/IgnoreOverlap 时同样可跳过其后边界/水域检查。
- 调用链与根因：原生 `ValidatableStructure.IsInValidPosition:71-80` 在坡度、距离失败后立即返回，最后才调用 MapObjectValidator；StructurePostfix 直接把失败变 true，不补执行剩余校验。原生 `MapObjectValidator.IsInValidPosition:55-75` 也依序短路，ValidatorPostfix 同样把首个可忽略原因改 true。
- 玩家表现：仅开启设计限制放宽也能在重叠物体、水里或边界外得到绿色合法预览并提交建造，触发不可达建筑和路径/进出冲突。
- 现有保护：AllowForStructure/AllowForValidator 的原因白名单只审查第一个拒绝原因，无法恢复原生未执行的后续门禁；IgnoreDeepWater 的二次检查仅在原生返回 InWater 时运行。
- 修复边界：在每个原生独立门禁处放宽，或完整执行剩余验证，不能把总结果直接提升为 true。
- 失败测试：组合坡度失败+重叠、距离失败+水域、道路重叠+越界，断言只忽略被授权的原因。
- 置信度：高。

### GP03 [MEDIUM] 读档重新获得两天夜袭保护

- 位置：`modpack/src/GameplayPatches.cs:123-125`。
- 触发：任何第 3 天以后的正常存档载入。
- 调用链与根因：ThreatDirector 把 `GameplayTime` 当本局累计年龄；原生 `TimeController.Init:137` 每次载入都将 GameplayTime 归零，Day 从存档单独恢复于 `141-143`。因此 `now < hourSeconds*48` 对老存档仍成立。
- 玩家表现：每次读档都会获得 48 游戏小时无 mod 夜袭/强制袭击；重读可以一直避开此机制。
- 现有保护：ResetSession 与倒退重锚正确清旧时钟，但并未重建存档年龄；该处注释声称第 5 天读档不获保护，与原生机制冲突。
- 修复边界：保护按存档 Day/当前日内时间或持久化的保护余量计算。
- 失败测试：Day=5、GameplayTime=0 的原生载入状态，经过首次锚定后应按正常袭击条件判断；Day=1 的真正新局保留保护。
- 置信度：高。

### GP04 [HIGH] 热重载清空已保存的治安与差事

- 位置：`modpack/src/ModPack.cs:597`、`:673-706`；`SecuritySystem.cs:218`、`Contracts.cs:359`。
- 触发：游戏中执行公开的 `ModPackBootstrap.Reload()`，配置仍启用同一玩法；或 Boot 因未解析配置触发 20 秒 ApplyAll 重试。
- 调用链与根因：ApplyAll 对 Security 调用 Apply->RemoveAll->ResetSession 清空；ContractBoard.Arm 总是 ResetSession。GameplayPersistence.Apply 只重装钩子，不清已观测世界边界、不重新读当前进度。
- 玩家表现：仅改其他配置也会丢失活跃差事及其到期/进度，已花费治安恢复为历史巢穴种子而重新获得奖励。
- 现有保护：Infection/Veterancy/Spec/Faction 使用 RemoveHooks 保留同局状态，证明同局重挂不应等同世界重置；GameplayPersistence 的世界边界防重复读取也阻止自动恢复。
- 修复边界：统一区分重挂配置与换局；同一启用系统更新设置而保留账本/消耗状态。
- 失败测试：产生衰减/花费后的治安、活跃差事，执行 Apply 后断言账本不变且无重发/补偿。
- 置信度：高。Minefield 正常保持启用的 Apply 已保留地雷；全局停启的保留语义未确认，不列为独立缺陷。

### GP05 [MEDIUM] 地雷攻击中立及友好 NPC

- 位置：`modpack/src/MinefieldSystem.cs:347-361`、`:394`。
- 触发：移民、幸存者或与玩家友好的军方群组经过地雷半径。
- 调用链与根因：GroupsNear 将 Enemy.GroupsController.Groups 全集作为敌人，原生 `GroupsController.TryAddGroup:90-96` 收录所有 `Fraction != Player`，并非敌对集合。原生 `AffiliationProvider.Get:34-36` 才给关系，Minefield 从不检查。
- 玩家表现：友方/中立群组触发地雷并受伤死亡，原生移民接纳事件也会受影响。
- 现有保护：仅判空和 IsEmpty；没有 Fraction/关系检查；DetonateAt 对其所有成员直接 SubtractHp。
- 修复边界：以实际对玩家敌对关系过滤触发及伤害，保留 NPC 不可见/特殊分组语义。
- 失败测试：同位置 hostile infected、neutral immigrants、friendly army，只有 hostile 触发且受伤。
- 置信度：高。

### GP06 [MEDIUM] 交易饱和度读取的是报价而非商人库存

- 位置：`modpack/src/TradePatches.cs:135-165`。
- 触发：启用 Trade，以商人库存中已有的资源交换另一种资源。
- 调用链与根因：唯一原生调用 `TradingController.UpdateOffer:176` 传入 `_playerOffer, _vendorOffer`；商人真实库存单独在 vendorStorage/_currentContractor。补丁把 contractorRes 当库存，导致只根据商人本次付出的货物判断饱和度。
- 玩家表现：商人已囤 400 木料而本次报价只给弹药时，玩家木料被认定“商人完全没有”，反获 UnstockedPremium；相反仅因报价中放入同类货物而降价。
- 现有保护：保留 Empty/NoSpace/Canceled 只维护报价状态，不能校正库存语义。
- 修复边界：从 TradingController/ITrader 库存边界提供商人实际库存；若 TradeHelper 不能知道交易上下文，应调整挂钩位置。
- 失败测试：商人实际库存不变，仅改变其 offer 拆分不应改变“是否缺货”；两商人库存不同而报价相同应定价不同。
- 置信度：高。

### GP07 [MEDIUM] 温室免疫仅免生长速度，不免收成倍率

- 位置：`modpack/src/SolarTermPatches.cs:294-315`。
- 触发：默认 GreenhouseImmune=true，冬季温室产出 CropResourceIds 中的粮食/蔬菜。
- 调用链与根因：GrowthPostfix 275-276 检查 Farmland 与 Greenhouse，ProfitPostfix 仅依据资源ID。原生 `ProductionWork.ProduceResources` 也调用 ProductionData.GetProfitPairs，因此温室的真实产量照样乘冬季约 0.3 倍；该回调没有生产建筑上下文。
- 玩家表现：温室运行速度正常，但收成被节气和霜冻削减，与“温室免疫”设置相悖；相同作物的其他生产来源也被全局缩放。
- 现有保护：新建结果列表避免污染共享资产，但资源类型白名单不能区分温室和普通田。
- 修复边界：在拥有 Structure 的真实收获边界应用，并同步对应UI；不得对全局 ProductionData 无上下文缩放。
- 失败测试：同一冬日普通田和温室同种作物，前者缩放、后者完整；非田产同种资源按既定支持语义核对。
- 置信度：高。

### GP08 [MEDIUM] 禁用天气会使独立节气使用错误的日历和温度

- 位置：`modpack/src/SolarTermPatches.cs:75-86`、`:65-67`；`WeatherSystem.cs:155-162`。
- 触发：SolarTerms.Enabled=true、Weather.Enabled=false。
- 调用链与根因：节气日历依赖 EnvironmentModel.Controller._timeController，唯一天气控制器捕获钩子由 WeatherPatches 安装；天气关闭同时 Reset 清控制器和section，使 Refresh 不再取样。DayOfYear 退回 GameBridge.Day%365，而原生 `TimeController.UpdateDate:280-298` 以 `365/DaysPerYear` 推进日历，并且开局日历不等于Day；温度退回固定10C。
- 玩家表现：节气农事季节与原生季节错位，霜冻永远按10C计算，单独节气开关失去其承诺。
- 现有保护：fallback 保持可运行，但不保持日历和霜冻语义。Logistics 明确日志说明依赖 Weather；SolarTerms 没有禁用依赖或独立采样。
- 修复边界：把基础天气/日历读取与天气玩法开关分离，SolarTerms 按需要独立捕获。
- 失败测试：天气玩法关闭，原生 Day=5/DayOfYear=310/temperature=-8，节气应为立冬并触发霜冻；切图后用新控制器。
- 置信度：高。

### GP09 [MEDIUM] 诱饵结束不撤回强制的永久目标

- 位置：`modpack/src/DecoySystem.cs:163-170`、`:486-492`、`:399-410`。
- 触发：尸潮被诱饵重定向后，玩家撤销诱饵、弹药耗尽、到期或热重载；尤其接近日出原生开始停止进攻总部时。
- 调用链与根因：SetTarget(target,false,true) 写入非临时目标；Stop/RemoveAll 只清自己状态，从未记录/清理已改群组。原生 `Swarm.StopAttackingHq:328-337` 仅清当前总部 Structure 目标，不会清 Squad；`StartAttackingHq` 直到下一次其夜间分支运行才可能覆盖。
- 玩家表现：取消/到期后尸潮仍追诱饵小队，白天撤退逻辑无法恢复，诱饵实际持续超过付费时长。
- 现有保护：原生敌人视野内的临时目标选择可能暂时覆盖，但没有保证；不是针对补丁永久目标的撤销。
- 修复边界：记录受本系统控制的群组，结束只撤销仍指向本诱饵的目标，再交回原生时段逻辑；不要覆盖玩家/其他系统的新目标。
- 失败测试：重定向后到期、取消、停用，断言永久诱饵目标被撤回；群组已转向其他目标时保持原目标。
- 置信度：高。

## 全文件覆盖矩阵

各文件均读完整实现并追踪有行为影响的原生入口；“未发现确认缺陷”不等于游戏验收。

| 文件 | 已核对边界及结论 |
|---|---|
| ModPack.cs | Bootstrap、Update authority、Boot重试、Reload、停用、Apply顺序；GP04，OnDestroy只移除持久化钩子的Runner销毁场景待真实环境 |
| GameplayPatches.cs | 小时钩子、原生SpawnSwarm、保护期、暂停、spawner跨局重置；GP03 |
| GameplayPersistence.cs | 原生保存前捕获、AsyncLocal范围、并发保存门禁、原子native替换、侧车身份、失败提醒、读档/菜单重置；GP01 |
| ConfigOverrideEngine.cs | 全配置发现、继承字段、struct集合writeback、baseline幂等、停用恢复、失效规则；未发现确认缺陷，动态替换同索引集合的支持承诺待查 |
| BehaviourPatches.cs | 各kind、移除、重载、Stopwatch节流；内置配置需由配置审查核对重复target及具体消费者 |
| CombatPatches.cs | GetDamage/ReceiveDamage/SubtractHp、reload、bleed、LastStand、Suppression、authority、跨局清理；未发现新的高置信独立缺陷，武器抛射路径不经GetDamage属覆盖边界需产品确认 |
| BuildFreedom.cs | 原生验证短路、道路/水域/边界、NPC隔离、custom shape；GP02 |
| TradePatches.cs | 唯一原生TradingController消费者、报价/库存、tier返回类型；GP06 |
| SolarTerms.cs | 24节气索引、跨年、霜冻数学；未发现确认缺陷 |
| SolarTermPatches.cs | 原生日历、温室、生产效率/利润、alerts、开关组合；GP07、GP08 |
| WeatherSystem.cs | controller捕获、Work效率、aggro、Misfire实际武器、暂停、reset；天气对NPC WorkerEfficiency也生效的范围待产品确认 |
| EnvironmentModel.cs | 采样、失效/重试、原生CurrentTemperature、昼夜日历；GP08交叉依赖 |
| InfectionSystem.cs | 只感染Player、人类/感染者区分、潜伏/用药/死亡、owner药品、时钟/侧车；未发现确认独立缺陷 |
| VeterancySystem.cs | OnSuccessfulAttack击杀、伤害/压力、休息、ShellShock、dead prune、持久化；未发现确认独立缺陷 |
| SpecializationSystem.cs | 击杀类型、受伤晋升、队伍协同缓存、入伤减免、持久化；未发现确认独立缺陷 |
| RationingSystem.cs | Laws消费、Player效率、检查累积、原生资源数量；独立基地下全局状态只读当前库存与全人口的归属语义待跨域复核 |
| FactionSystem.cs | 日推进、诉求/拒绝/压制、资源失败、卡片过期取消、恢复、authority；独立基地全局派系/host支付设计待跨域复核 |
| NoiseSystem.cs | Player攻击、枪/近战噪声、衰减、aggro、重置；未发现确认独立缺陷 |
| NightEvents.cs | 排程、决策、资源交易、失败后不给奖励、定时效果、重置；奖励写入失败无退款是已证实结算缺口，但需真实可达外部失败用例再升为缺陷 |
| ColonyEvents.cs | 小时事件、禁感染权重、资源空投、强制尸潮、reprieve、cold、reset；Gameplay关闭时HerdSurge无效的开关组合待明确产品契约 |
| Contracts.cs | 日去重、目标/期限、奖励失败保持pending、捕获/恢复、native保存期间延迟；GP04 |
| SecuritySystem.cs | hostile hideout过滤、评分/衰减/吸收、legacy seed、持久化；GP04 |
| ExpeditionSystem.cs | tile上下文、原生chance/size/work/loot/finish、Player成员、HQ与tile尺寸跨图；未发现确认独立缺陷 |
| LogisticsSystem.cs | heating partial fuel+wood、spoilage、有效环境、暂停累积；独立基地归属同Rationing待跨域复核 |
| DecoySystem.cs | 预付/续费/到期、暂停/倒退、输入generation、原生目标、热重载；GP09；Swarm parent定位与实际群组范围不一致需真实移动场景补证 |
| MinefieldSystem.cs | 支付、arm、pause、trigger、native死亡删除时冻结victims、VFX、侧车；GP05；group中心范围伤害全成员需产品确认是群组或逐人半径 |
| BaseDamageSystem.cs | claimed+completed/ruined、current-seat所有权、native StartRepairing、重验/失效/冷却；未发现确认独立缺陷 |
| NpcAiSystem.cs | return-fire的IsAThreat+CanAttack、wounded sentinel、worker flee距离与radius；未发现确认独立缺陷 |
| OverwatchSystem.cs | native view计算、garrison、高度、夜间、towerFov+collider；热重载不立即刷新既有tower扩大半径的残留待原生调用频率补证 |

## 未执行与继续点

第一轮未运行游戏。后续实现及测试由主会话统一串行构建，以避免共享 DLL 产物失真；记录如下。

### GP03–GP09 实施与红灯证据

- 主会话强制 Rebuild 后运行 `--functional-gameplay-only`：GP01 新增六条捕获失败、保存保全与重试断言通过；GP03 第五天读档保护失败；GP04 治安/差事重挂两条失败；GP05 中立触发/伤害两条失败。GP06 初始夹具遗漏 ammo 的 ResourceData 导致空引用，先补完整数据，未把夹具错误算作缺陷证据。
- 第二次重建已观察 GP06 四条失败（原生 consumer 挂钩、真实库存、保留在报价中的商品、scope 退出）；GP07 四条失败（五个 consumer 挂钩、温室、非田、原生 UI）；GP08 独立天气采样一条失败；GP09 永久目标与隐藏 absolute target 两条失败，其他系统替换的目标保留通过。
- GP03：保护期同时核对持久化的 Day，仅本局头两天可获保护，不再把读档后 GameplayTime 当殖民地年龄。主会话中间复验 GP03–GP05 新增断言已绿。
- GP04：Security 的移除 hooks 与 ResetSession 分离；同一启用系统 Apply 保留 `_seeded` 和账本。ContractBoard 由显式 Arm/世界边界负责清账，启用中 Apply 只 Reconfigure，保留活动目标、期限和统计。
- GP05：按原生 `AffiliationProvider.Get(Fraction.Player)` 筛选 Hostile，触发与伤害使用同一查询。旧同步死亡测试夹具补上真实 enum 关系与绑定，继续覆盖“角色死亡同步移除群组”机制，未放宽未知关系。
- GP06：在 `Trade.TradingController.UpdateOffer(bool)` 进入时捕获商人库存，finalizer 恢复嵌套上下文；报价 helper 在无对应上下文时保持原生。拖到报价中的物资仍属于商人，因此饱和度取余仓与 `_vendorOffer` 之和，报价本身只用于分母。
- GP07：`ProductionWork.CanExecute`、`CanStoreProductionProfit`、`ProduceResources`，以及 `ProductionBar.RefreshBar`、`ProductionPanel.SetProduction` 逐 consumer 传递 Structure；finalizer 恢复嵌套上下文。共享 ProductionData 只在田地上下文缩放，温室和非农业来源免受影响，原生生产显示与实际收获同规则。
- GP08：EnvironmentModel 的基础采样与天气玩法系数分开，节气独立捕获原生 WeatherController.Update 并按既有间隔采样；没有启用天气时，各天气效果访问器仍返回中性系数。
- GP09：记录本系统写入的 handler/诱饵目标；停止、到期或卸载时，仅撤销仍属于本诱饵的 absolute target。暂时战斗目标保留；其结束后不能恢复已取消的诱饵；其他系统已经替换的永久目标不动。清理在清除反射绑定前执行，并先冻结/清空记录再调用原生目标事件。
- 主会话修复后强制重建并运行 `--functional-gameplay-only`，新增 GP03–GP09 的 18 条断言和该 selector 中既有用例全部通过。完整门禁和实机证据不在此处提前记为通过。

### 第二轮范围：独立殖民地的玩法归属

用户已确认每名玩家操作独立基地、居民和资源；合作和结盟不自动合并所有权。第二轮追查 `RationingSystem`、`FactionSystem`、`LogisticsSystem` 及其与 Weather、人口归属、GameBridge 资源上下文、持久化/决策 UI 的跨域链路。先建立可观察红测试，再修复。

必查：两座人口及资源差异明显的殖民地；房主与客机角色的工作/射击效果；原生食品消费作用域；同一日逐 owner 推进；每 owner 供暖和腐败扣款；NPC 不受玩家内政影响；host 原生决策不得代付客机资源；保存/恢复、离线保留、重载与切局清理；既有单机行为及合作模式契约。

初步已追到：`ModPack.Update → authority Tick → Rationing.Evaluate` 无 owner scope，仅读当前库存但分母用所有 Fraction.Player 居民，静态配给状态再应用于所有 Player 工人；Faction 的全局 States/单个 demand 与 Logistics 的单个 HeatingCoverage 同样跨殖民地共享。下文继续登记具体证明、修复和验证，不把初步候选自动算为修复完成。

### GP10 [HIGH] 独立殖民地被全局内政账本合并

- 实际链路：权威 Update → 全 Player 人口统计、host GameBridge 仓库读取 → 全局配给等级；Faction 全局忠诚/诉求 → UI 本机回答 → host 仓库付款；Logistics host 燃料 → 全局 HeatingCoverage → 每名工人的 Weather 效率。游戏所有玩家居民都为 Fraction.Player，因此原版阵营检查不能提供 mod owner 隔离。
- 玩家表现：客机的人口拉低房主配给；房主罢工影响其他殖民地；客机缺自己的派系答复，房主燃料却替所有人供暖，腐败只扣一个仓库。
- 主会话观察最初 owner 回归 11 项中的 9 红，证实配给、食物消费作用域、派系付款与重复回答、供暖、腐败跨归属。基础实现引入 GameplayColonies，按 NetPopulation owner 分组，资源操作明确选择 host 原生仓库或 guest 原生 purse，且 finally 还原上下文；FactionColonies 与原生 checkpoint 同步保存，旧单账本只给 host。
- 基础复验曾因未开房 NetBases.HostSeat=null 崩溃，改用既有 p0 host 身份约定后，主会话观察 9 绿、2 条供暖红。后两条的根因是测试配置 ColdPenalty=.5 但 MinEfficiencyFactor=.7，测试错误要求 .5；现已显式设置测试 Min=.5，保留两个方向的独立扣款与效率断言，不将夹具修正登记为生产修复。
- 原生 FoodConsumer 的实际语料为 `Gameplay.Units.FoodConsuming.FoodConsumer.TryToConsume(ResourcesContainer, FoodConsumingData)`；该实例的 `_owner` 决定消费角色，方法内调用全局 LawsController。补丁 prefix 捕获 owner、finalizer 恢复嵌套上下文，NPC 保留原生。新增定向类型映射测试核对生产 Apply 注册该入口，不改变公共 stub 默认 hook 数。

### GP11 [HIGH] 客机缺少内政状态与派系决策权威桥

- 主会话已观察 bridge 8 项中 5 红：客机不显示自己的 native 诉求；选择不会转发；重复快照、坏包原子性、断线清理无实现。两项 per-owner 存档/旧版迁移通过，foreign-state 断言当时仅因无桥而通过，不能当权限已验证。
- 实施新增 NetGameplay / GameplayState=28。初始世界基线与每 owner 周期独立发送配给、供暖、派系及 host 设置的诉求成本；每秒采样，变化发送、五秒校准。客机只接受当前 seat，完整解码与数值/枚举/长度/计数校验成功后一次提交，坏包不动有效 UI 或账本。
- 原生 DecisionPanel 继续承载诉求。选择只发送 FactionDecision=25 意图，不在客机扣款、改变忠诚或处理逾期处罚。房主按已认证命令 owner、诉求派系、发起日和选项裁决，回执后强制发该 owner 新状态。
- 同诉求快照不重复弹出；断线使旧按钮代次失效并清本系统卡片；拒绝或回执超时允许重新显示有效诉求。补实际 NetSession + NetPatches.Wire 收包与反向注入隔离用例。
- 最新实现和补充测试的绿灯由主会话串行构建确认后登记，尚不提前宣称通过。

### 继续验证的组合

- Weather=false 而 SolarTerms 保持独立 EnvSnapshot.Valid=true 时，Logistics 原代码只看 Valid，仍会烧燃料，与其明确的关闭契约相冲突。已追加具体双 owner 燃料用例，待主会话先观察红灯后修复。
- Day 已超过诉求期限时延迟收到旧 state，不能重新显示旧卡，也不能由客机代房主执行拒绝。已追加界面行为用例，待观察红灯后修复。

主会话后续强制 Rebuild 验证：owner 13/13 通过。FoodConsumer 登记最初红灯是测试在 ReflectionUtil._assemblyCount=-1 时插入映射被正常缓存失效清空；夹具先预热依赖、记录并恢复原缓存和计数后，生产 Apply 的原生入口登记断言通过，未改生产挂钩来适配夹具。天气组合已实际观察燃料被扣的红灯，再由 Logistics 独立记录 Weather.Enabled，供暖和腐败不再把基础采样有效误当成天气玩法开启。

bridge 最新 11 项中 10 绿，仅过期状态重新提示一项红。现已在 Present 使用 host 同步游戏日与诉求截止日，延迟旧状态只更新其账本，不弹出已过期卡，也不让客机执行拒绝处罚。该最后 guard 的绿灯待主会话集中复验。NativeBuildGateProbe 增加对真实 Ifz FoodConsumer 字段、参数类型、Laws 调用 IL 和生产 prefix/finalizer 参数协议的核对；该探针不声称运行 Unity 消费逻辑或安装了游戏内补丁。
