# 原生招募、劳工与归属链专项

## 范围与基线

继续总范围文档的 A10/A11/A15/A17/A21；候选 1.3.6、wire 7 不变。使用项目 `decompiled/Ifz` 中 0.26.11.21 语料，保留其他审计线全部改动。这里只记录真实读取/测试得到的结论，不把已读当作运行验收。

## NL01：原生兵营列表绑定错误

- 玩家入口：客机原生兵营按钮 → `NetRecruit.AddRequestPrefix` → `SquadRecruit` 命令 → 房主 `RecruitAt` → `FindBarracksNear` → 原生 `AddCreationRequestAtStructure`。
- 底层机制：原生 `Gameplay.Units.SquadCreatorController.StructuresWithSquadCreator` 是 public readonly `List<Structure>` 字段（语料第 26 行），不是属性；原生 `SquadCreatorModule.Requests` 才是属性。
- 根因：`NetRecruit.Bind` 对列表用了 GetProperty，且缺少该句柄仍返回就绪。实际搜索永远得到 null，所有客机招募均在“附近没有兵营”提前退出。
- 修复：按原生字段读取列表；绑定要求列表、请求集合和资源枚举存在，防止假就绪。继续由原生训练方法负责居民、装备及训练队列，mod 不另造小队或重复扣款。
- 红测：`.hunt/full-mod-audit-136-20261205/recruit-native-red.log`，6 条行为断言中 2 条失败：自己的兵营 queued=0，居民/武器/装备原样。
- 绿测：主会话实跑 `recruit-native-green.log`，6/6。正例进入原生边界且居民 4→0、武器/装备各 8→4；他人兵营/超距未执行，无居民与原生拒绝确实进入各自拒绝分支。
- 测试：`FullAuditRecruitRegressionTests.Run`，使用保持原生字段/属性/五参方法形状的边界夹具；没有声称这份 net8 夹具运行了 Unity 训练动画。

## NL02：原生劳工面板未进入权威链

### 已确认调用链

- 原生 `UI.InfoPanels.WorkersCountChanger`：Add/AddMaxWorkers → `AssignWorkersSignal` → `WorkController.AssignWorkers` → AssignWorker；Remove/RemoveAllWorkers → 原生 WorkBase；Increase/DecreaseMaxWorkers → `WorkBase.MaxWorkers`；OnPriorityPressed → `WorkPriorityChangedSignal`。Shift 使用 10 人步进及 AllBuildings。
- 现有 `NetPopulation.AssignWorkerPrefix` 在客机直接返回 false，阻止真实加人；其余面板入口没有路由，原生 Remove、上限和优先级只改客机影子对象。
- 现有 NetCmd 没有劳工命令，StructureState 仅同步生产/维修，不含工人名册、目标上限和优先级，因此房主不执行这些操作，也无权威状态修正客机面板。
- 房主 Shift 点优先级时，原生 `WorkController.OnPriorityChange(AllBuildings=true)` 对全 `_works` 的同 Draft 建筑逐一改优先级；`ScopePriorities` 只影响后续分配，拦不住已写入其他玩家建筑的 Priority。

### 修复前约束与验收

1. 保留原生面板/按钮/Shift 操作；客机只发意图，房主鉴权后调用原生 AssignWorkers/RemoveWorker/MaxWorkers/OnPriorityChange，不以禁用功能代替。
2. 每个请求含建筑稳定 key、work 槽位及房主实例 generation；建筑归属与原生 work 实例变化后拒绝旧请求。
3. 原生批量优先级严格限于请求者建筑；正常单机/NPC 保持原生行为。
4. 复用既有 StructureState 初始基线与 0.25 秒环形结构采样，避免额外全世界扫描。同步目标/原始上限、优先级、居民稳定 ID 与疲劳计数；镜像写入不触发扣款/工作分配。
5. 红测必须覆盖玩家点击后的可见结果、真实执行分支、他人/过期/非法参数拒绝、批量归属、权威回流与断线清理。

### 额外未闭环边界

- 同一原生面板也服务 VehicleRepairWork 及 AreaWork。当前 mod 未建立这些非建筑工作的独立归属、创建和镜像链；不能将建筑劳工修复外推为这两类任务已支持。后续继续原生载具/区域任务专项。
- NetCoop 后半存档已完整读到 reset/CoopSave；native job 不保存进程内 handle，而靠稳定 StructureKey 恢复，小队归属由稳定居民 ID 重建。换档 ClearSidecarState 清队列/归属/外交/目标；尚需最终候选组合验证。
- NetAdopt Start/StartPartial 在原生成功前写归属与钱包；取消/异常后的 Claim 清理仍待生产失败用例验证，不记为已修复。

## NL03：劳工扩展令按建筑数分包突破传输帧上限

- 复核时间：2026-12-06 09:18 +08:00。独占改动仅 `NetStructureOrders.cs` 与 `FullAuditWorkOrdersRegressionTests.cs`；没有修改公共 harness、NetPatches 或 NetPopulation。
- 调用链：客机 WorldReady → `NetPatches.SendInitialState` → `NetStructureOrders.Baseline/Pack` → `NetSession.SendTo` → TCP `NetLink.Send` / Steam `SteamLink.Send`。原有 32 座计数上限没有约束劳工字符串的实际字节。
- 失败证据：三座建筑各 12,000 名居民，稳定 ID 长 247 字符，均在当前单 work 的 16,384 人、ID 256 字符限制内。旧 Pack 合成一个 9,036,500 字节帧，超过两个传输实现的 8 MiB 上限。TCP 断开连接，Steam 丢弃帧；前者可能表现为入房中途断线，后者会缺少劳工基线。该压力用例验证的是协议规模，不是常见存档人口或游戏 FPS。
- 红测：`.hunt/full-mod-audit-136-20261205/work-orders-frame-red-isolated.log`，`Passed=0 Failed=1`。针对当时已有 harness DLL（SHA256 `1DB82E85CE25D0A02C53372017E7C044D1BF12683CC90EDE693559C20F52BE1A`）独立编译测试入口，实际调用生产 Pack，未运行或修改共享构建。
- 修复：逐座编码一次，按真实编码字节和 32 座双上限组合；普通批次目标 256 KiB，单座较大时独占一个合法帧。保持同座基础状态与名册完整，同一解析事务内提交；单座自身超过传输硬限制时明确拒绝，避免继续发出无法传输的帧。
- 绿测：`.hunt/full-mod-audit-136-20261205/work-orders-frame-green-isolated.log`，2/2；分为 3 帧，最大 3,012,170 字节，经过实际 Receive/ApplyPending 后完整恢复 36,000 名居民名册。
- 扩展劳工检查：`.hunt/full-mod-audit-136-20261205/work-orders-final-21-isolated-02.log`，21/21；覆盖原生 AllBuildings 的本 colony 隔离、异常后的注册表恢复、旧 work 实例、截断包原子解析、Shift/警报语义、重装不重复及 RemoveAll 不误卸其他 Harmony 所有者。安装检查核对的是注册边界，未把 stub 注册表当真实 Unity Harmony 执行证据。
- 构建方法：SDK Roslyn csc 将当前全部 `modpack/src/*.cs`、`modpack/tests/*.cs` 和独立 ProbeMain 编译到 `.hunt/.../work-orders-probe.dll`，随后运行 `--all`；未写共享 bin/obj、插件 DLL 或 manifest。`work-orders-isolated-build-02.log` 有 13 条现有 warning、0 error。完整共享构建仍由主会话运行。
- 初次冷启动 Probe 的 5 条额外失败查明为夹具绑定失效：第一次命令加载框架程序集后，ReflectionUtil 按设计清空类型缓存，测试注入的 NativeController 别名随之丢失。测试现在每次请求前补回外部夹具映射，生产解析器没有改动；第二次 21 条全绿。不能把这 5 条夹具失败计作产品缺陷。

## 仍需主会话接续的真实链路

1. **基线累计队列预算未闭环。** `SendInitialState` 同帧顺序发送所有建筑、结构、居民、群组和伤害，而 TCP 出站上限 256 帧 / 4 MiB（独占的单个合法大帧例外），Steam 入站累计 16 MiB。上述 3 个各约 3 MiB 的合法帧在慢链路仍能超过出站累计预算。字节分包修复不能代替全基线的分帧推进、背压与 BaselineReady 排序。需要在 NetPatches/NetSession/INetLink 的真实发送边界做独立红测并修复。
2. **区域采集/种树未进入权威链。** 原生 `AreaWorkCursor.OnReleasedPrimary` 把所选 IAreaWorkable.GetWork() 交给 `AreaWorkController.CreateAreaWork`；AreaWork 聚合子工作并通过原生信号分配居民。现 `NetWorkOrders.UiPrefix` 对 RelatedStructure==null 的客机任务直接拒绝，`NetPopulation.AssignWorkerPrefix` 把所有无建筑任务归属回退房主，NetCmd 没有区域任务创建/取消命令。需完整建立对象稳定身份、玩家归属、原生创建/取消、资源与地图物件变化及任务镜像，不能用关闭区域按钮替代。
3. **载具维修同类缺口。** 原生 `Vehicle.InitRepairWork` 创建 `VehicleRepairWork`，原生 `VehicleInRepairPanel` 复用 WorkersCountChanger 并直接 DeleteWork 取消；维修 work 的 related structure 为 null、使用 VehicleBeingRepaired。当前建筑桥不识别载具，且没有维修创建/取消/资源进度/劳工回流。要和载具归属、资源消费者重绑定及车辆镜像一起修，不能只把载具当建筑塞入当前 key。
4. **单座超大 work 状态。** 当前分包完整保留单座事务；如果一座建筑自身就超出 8 MiB，明确报错仍不是完整支持方案。原生常规稳定 ID 与工作容量下通常先遇到总基线预算；若确认支持的存档可触发单座超限，需协议级分段事务，而不能截断名册。
5. **Pending 生命周期。** 本段旧问题已继续按 NL04 修复。未知且尚未创建完成的建筑仍保留有效等待，不以随意超时删除；明确删除、迟到消息和容量事务已取得下面的红绿证据。

## NL04：删除建筑后的待应用状态与整批容量事务

- 已查实际链路：`NetSession.OnBuildings` → `NetPatches.ApplyBuildings` → `BuildingOp.OpRemove`。旧分支只在已有 replica handle 时销毁副本，不通知结构状态模块；所以尚未生成副本的建筑即使已经被房主删除，其待应用名册仍每帧重新入队。
- 同根生命周期缓存还有 NetWorkOrders.Host/Guest 与 RepairDisplays；这三处现在由显式删除消息同时清理。创建和接管消息在尝试生成副本前重新打开该 key 的接收，允许慢加载、暂时缺失原生绑定后重试。
- 为拦住迟到的结构状态，保留一整个支持世界规模（16,384 个最近删除通知）的有界撤销窗口；相同 key 多次删除采用代次匹配，重新创建使旧撤销失效。返回菜单/换房 Reset 清空窗口。该窗口不是无限历史防重承诺。
- 另一个确认缺陷：Receive 虽先解析再写入，容量检查却仍夹在逐项写入之中。已有 16,383 个待应用项时接收包含两座新建筑的包，会提交第一座后才报满。现在先核对唯一 key 和整批新增容量，再一次提交；明确已删除的 key 不占用新增容量。
- 红测：`work-orders-pending-red-25.log`，22 通过 / 3 失败。未生成副本时删除后 pending=1、迟到后 pending=1、容量拒绝后 pending=16,384 且 firstCommitted=True。
- 绿测：`work-orders-pending-green-25.log`，25/25；删除后 pending=0、迟到后仍为 0、显式再建后恢复等待；容量拒绝后保持 16,383 且 firstCommitted=False。编译同为独立 .hunt 输出，当前全源码，0 error / 13 warning。
- 本阶段仅新增改动 `NetWorkOrders.ForgetStructure`、`NetStructureOrders` 生命周期和 Receive 事务、`NetPatches.ApplyBuildings` 的三个生命周期分支及专用测试。没有修改 `NetPopulation.cs`。

## NL05：完整基线突发发送的实际红测与发送粒度

- `.hunt/.../BaselineBurstProbe.cs` 使用真实已连接的本地 TCP NetworkStream，在传输写端被背压的边界暂停 writer，进入真实 `NetSession.Dispatch(WorldReady)`，回调发送生产 `NetStructureOrders.Baseline` 的三个合法大帧及 BaselineReady。它没有伪造 TCP 队列结果。
- `baseline-burst-red.log`：结构分包与完整名册两项先通过，WorldReady 基线发送失败，`connected=False reason=send queue limit exceeded`。
- 该受控压力输入中，生成与尝试入队的同步调用耗时 **194.8 ms**，当前线程分配 **70,234,320 字节**；这是 fixture 下生产序列化/队列链的单次采样，不是游戏 FPS/CPU 验收，也不是常见 1,000 人存档数据。足以证明只在 TCP 队列前节流已编码的大列表仍会保留主线程峰值。
- 下一阶段必须同时处理：按帧生成/发送，TCP 的非破坏性背压，Steam 单次大帧分片循环的主线程工作量，BaselineReady 与后续增量的有序性，重复 WorldReady、断线与重连取消，以及内存上限。不得通过扩大 4 MiB 队列或把失败静默吞掉取绿。
- 需要主会话协调的实际文件/方法：`NetSession.Send/Dispatch/Tick/Dispose`、TCP `NetLink.Send/TryReserveOutbound`、Steam `SteamLink.Send/Tick`，以及 `NetPatches.SendInitialState/SendBuildingBaseline` 的增量生成入口；不要与身份/Steam epoch 修复并行覆盖相同方法。现有身份、分片 epoch 与 admission 校验必须保留。
- 当前普通共享 harness 新增至 25 条的劳工选择器均绿。这个仍红的完整基线 Probe 独立放在 .hunt，尚未冒充已注册/已完成的共享门禁。复跑：独立构建额外带上 `BaselineBurstProbe.cs`，执行 `work-orders-probe.dll --baseline`。

## NL06：异步基线集成与建筑、伤情生成消峰

- 本轮记录时间：2026-12-06 10:11 +08:00。保持候选 1.3.6、wire 7、身份签名与 Steam epoch 规则；不扩大队列，不发版、部署或提交。输出独占 `.hunt/baseline-integration-20261206/`。
- 当前树重新红测：`functional-red.log` 为功能报告 6 项失败；`latency-red.log` 的 200 队入房检查 1 项失败；`journey-red.log` 的基线结束排序 1 项失败。报告 fixture 在 HostOn 后仍为 Linking，直接调用 BeginBaseline 被正确拒绝；其余 fixture 则在发送泵尚未完成时立即读 Sent。
- 测试修正：报告使用 SignedHandshake 的真实签名挑战/证明进入 Active；报告、NetworkLatency、ConnectionJourney 以及同样直接读取基线库存的 ColonySession 测试按 SendingBaseline/Active 有界推进 Tick，再验 WorldSynchronized、完整数据和 BaselineReady 顺序。没有在生产放宽认证门禁，也没有把 fixture 强设 Active 来消除这几项失败。
- 新行为红测：`native-pacing-red.log` 原有基线 19 条通过，新增 4 条失败。4,097 个放置建筑首次 MoveNext 全部描述；4,096 个无 Draft 建筑也在一次 MoveNext 全扫完。2,001 人伤情首次生成全扫且合并一包；2,001 个 Health 缺失条目同样整扫。
- 修复生产路径：NetSync.ScanStream 按源容器固定原生引用数组，逐条描述，每 128 个候选返回一次让步；普通 Scan 沿同一个实现完整消费。NetPatches.BuildingBaselineStream 按现有 48 条限制直接编码流，不再预先构造完整 WorldBuilding 列表。引用快照允许后续帧的原生 List 修改，避免异步枚举失效；它仍有一次与引用数量成正比的数组复制，不声称所有线性内存工作已消失。
- NetCombat.BaselineStream 按 MaxPerTick（默认 96）分包，最多检查 128 人就让步；继续保留给现有调用方的 CollectFull。初始基线改为消费新流。该路径只读伤情，不推进房间 LastHp/LastDead 广播确认。健康值按既有协议量化精度验证，不能要求接收浮点值与 0.25 精确相等。
- `flow-final.log`：23/23；建筑单步最多 48 次描述且完整恢复 4,097 个唯一 key，原生源在首包后删除一个条目不会令已捕获基线枚举失效；无效建筑 128 次内让步。伤情单步最多 96 次描述，2,001 人完整成为 21 包；Health 缺失 128 次内让步。仍包括真实 TCP 背压/恢复、Steam 分片/进度/取消、8 人公平推进、错误反馈与 ready 排序。
- 同一独立编译候选的 `functional-final.log` 为零失败；`latency-final.log` 24/24；`journey-final.log` 16/16；`related-final.log` 20/20（已有建筑基线/持续同步、战斗独立性、战斗贸易检查）；`colony-final.log` 53/53。完整共享 harness 仍由主会话组合复验。
- 复跑：在仓库根执行 `.hunt/baseline-integration-20261206/build.ps1`，再运行 `dotnet .hunt/baseline-integration-20261206/baseline-integration.dll`，以及参数 `--functional-infection-report-only` / `--latency` / `--journey` / `--related` / `--colony`。独立构建包括当前全源码/全测试，使用 SDK 10.0.404 Roslyn 和 .NET 10.0.15 引用及运行时；正式项目常规 net8/harness、游戏插件编译和真实 Unity 验收由主会话组合执行，不能把这份 stub 运行外推为原生游戏性能验收。最终 probe DLL SHA256 为 `F28B9E007F6076184DE672846AF58A9E477A125748491C9F6DD76A3025922181`，构建日志 `build-final.log`，exit 0。

### 尚需继续的实际调用

1. InitialStateStream 仍先调用 NetAdopt.CompletedSnapshot 整扫原生建筑并注册归属，然后才编码名单；不能简单移到名单之后，否则会把需要先建的 owner 槽位顺序改坏。可由 NetAdopt 所有者提供可让步的完整采集入口，初始流在名单前消费它。
2. NetGroups.Collect(true) 仍先 Gather 全集合，再逐队 Describe；单队 Describe 还会完整枚举 CharacterIds。Gather 合并玩家队伍使用逐项线性去重。该文件由实体审计线独占，本轮没有覆盖。
3. InitialStateStream 最前面的 NetHost.AttributePlayerSquads 仍嵌套枚举全部小队及成员。NetUnits.BaselineStream 的 CachedRoster(true) 仍强制 Gather/PruneSentState/CombatRosterCache 重建，随后才进入已有逐批 Describe。NetCombat 的新分批测试使用有效的现有名册缓存，不能据此宣称冷名册建立消峰已经验收。
4. NetStructureOrders.BaselineStream 进入逐批序列化前仍由 Structures 收集、去重并筛选全部建筑。此处原生引用采集成本与后续劳工序列化成本应分别衡量；不以发送队列变小代替这条调用的性能结论。
5. run_regression.py 的 Stage 105 源码文本门禁仍要求旧 joinedWounds/CollectFull 同步代码，应由主会话随异步路线更新为新流和对应行为证据；本轮没有修改共享 RuntimeHarness 或该脚本。
