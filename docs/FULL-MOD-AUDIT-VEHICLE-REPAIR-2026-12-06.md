# 原生车辆与维修权威链审计

## 审查范围与原生机制

- 对应总范围 A08/A10/A11/A15/A21；候选 1.3.6、wire 7。保留其他审查线的所有未提交修改。
- 原生 `AbandonedVehiclePanelInfo.StartRepair` 在调用 `Vehicle.InitRepairWork` 前先执行 `Owner.VehicleHandler.UnassignVehicle(false)`。后者调用 `Vehicle.AssignOwner(null)`，所以任务创建之后读取 `Vehicle.Owner` 已经丢失维修前的小队归属。
- `VehicleRepairWork` 的 `GetRelatedStructure()` 为 null；资源来自构造时传入的 StockroomsController 和 ResourcesDispatcher；原生 WorkersCountChanger 同样用于该任务。现有建筑劳工桥在 null structure 处拒绝，NetPopulation 将无建筑任务归到房主。
- 原生车辆有可保存稳定字符串 Id，`VehicleSerialized` 保存模型、位置、血量、燃油、弹药、行李箱、当前小队等；维修工作单独由 `RepairVehicleWorkSerializedInfo` 保存。原生车辆弃置与维修完成都不会持久保留玩家席位。
- 原生 `TakeVehicleOrder` 由车辆鼠标入口创建，直接调用 OrdersHandlers.GiveOrder；现有 NetOrders 只截取地面 MoveOrder 与少数 SquadsController 入口。载具获取也必须接入权威链，否则无法可靠建立客机车辆归属。

## 实现协调接口（实施前）

- 新模块 `NetVehicleRepairs` 独占车辆身份、原生开始/取消/获取入口、维修工作状态与车辆镜像；不把车辆伪装成建筑。
- 车辆模块使用命令 kind 29、状态消息 type 31，待主会话统一接入 NetCmd/NetSession/NetPatches；区域任务使用 28/30，避免冲突。
- 非建筑劳工公共解析由主会话协调：NetPopulation 需要通过统一 WorkOwner(work) 取得车辆或区域任务所属玩家，并用 work.GetPosition() 选人；NetWorkOrders 在 RelatedStructure 为空时委托对应模块处理。
- 模块提供 `OwnerOfWork`、`TryWorkUi`、`ExecuteCommand`、`Receive`、`BaselineStream`、`Tick`、`ExportOwners/ImportOwners`、`Reset/RemoveAll`，主会话在现有生命周期、存档和基线入口接入。
- 接管车辆在房主原生小队命令上执行；车辆镜像使用原生 VehicleSerialized/工厂/SetInfoToLoadedVehicle，维修镜像只回填名册和账本，禁止客机自行执行维修或消耗资源。

## 验证约束

先跑可见入口的红测，再增加成功、拒绝、取消、资源归属、工人归属、过期 generation、断线重进、原生失败、销毁与重置用例。原生边界模型证明对应断言，不代替 Unity 画面、输入或跨网测量。

## 主会话接线清单（进行中）

- `NetCmd`：常量 29，Name 分支；Execute switch `case NetVehicleRepairs.CommandKind: return NetVehicleRepairs.ExecuteCommand(cmd);`。Encode 直接由模块提供，不需要拆解 payload。
- `NetProto`：可给 type 31 命名 `VehicleState`；模块常量已固定 31，区域模块现使用 30。
- `NetSession`：`Action<NetMessage> OnVehicleState`；仅 authenticated Active guest 的收到分支调用，同 StructureState 规则；不可给客机注入房主状态的路径。
- `NetPatches.Apply`：绑定模块 Active/GuestMode/CanSend/MySeat；Submit 用现有 QueueGuestOrder/TrackPending 入口发送 `NetVehicleRepairs.Encode(intent, NextCommand())`；Publish 用现有 host Broadcast、Say=PushNotice，Install。具体队列方法按当前主会话版本接入。
- `NetPatches`：Attach session OnVehicleState→Receive；InitialBaselineSequence 在 Units/Groups 之后 `foreach NetVehicleRepairs.BaselineStream()`；host/guest Tick 调模块 Tick；真正换世界/清侧车走 `Reset()`；普通关房、离房但保留同一原生世界走 `ResetTransport()`；RemoveAll 调 RemoveAll。
- `NetCoop.CoopSave`：新增 `Dictionary<string,string> VehicleOwners` 字段；导出 `ExportOwners()`；已校验侧车导入 `ImportOwners()`；ClearSidecarState/换世界清 Reset。记录与原生 VehicleSerialized.Id 绑定，不保存进程 handle；借用原生维修存档保存工时/资源，不二次发料。
- `NetPopulation`：把所有 `NetCoop.OwnerOfStructure(RelatedStructure(work)) ?? Host` 收束到统一 WorkOwner：`NetAreaWorks.OwnerOfWork(work) ?? NetVehicleRepairs.OwnerOfWork(work) ?? structureOwner ?? Host`；AssignWorker 取 work.GetPosition，保留建筑原来位置兼容。用于 AssignmentPrefix、AssignWorkerPrefix、批量优先级、ScopePriorities、Realign 枚举。
- `NetWorkOrders.UiPrefix`：RelatedStructure 为空时先 `if (NetVehicleRepairs.TryWorkUi(...)) return false`，再区域分支，只有两者未识别时走原来的拒绝。TryWorkUi 返回已处理语义，右键优先级保留原生分支。
- 测试注册 `FullAuditVehicleRepairRegressionTests.Run`；我不改公共 RuntimeHarness。

### 当前红绿

- 真实红测 `.hunt/full-mod-audit-136-20261205/vehicle/red.log`：9 项中 5 失败。缺陷检测包含 guest 原生点击直接弃车且本地开工、未完成同步仍修改、无房主执行链、取消本地删工、侧车不能保留弃车后归属。
- 初步绿测 `green-02.log`：9/9。新模块对原生入口转发、房主创建、归属、拒绝过期/越权、取消意图和侧车字典往返均通过。
- 车辆完整原生状态/维修镜像、传输解析事务等测试仍在继续，不能据此标记整条链完成。

## 2026-12-06 接续生命周期验证

### 已确认修复与机制

- 开工提交点是原生 `RepairWork` 创建并进入 `InRepair`。其后的自动分工或面板回调异常记录为警告，不能给客机发送拒绝但留住房主已创建任务。原生创建失败时恢复旧库房、稳定归属与小队车辆绑定。
- 原生取消已清除车辆的 `RepairWork` 后发生展示回调异常，同样按已提交取消确认；旧任务 generation 无法操作后来新建的维修。
- 全量快照重放前清车辆行李箱及维修资源容器，重复快照和等待工人身份后的重放都不能追加资源；工人名册使用稳定居民 Id，缺失身份留在有上限的等待表，不生成虚假居民。
- `DestroyVehicle` 和 `OnDestroyExplicitly` 均挂清理入口，车辆销毁前结束原生维修；接收删除/新基线收尾同时移除相关 pending、owner、job 和视觉移动记录。基线起始清旧等待状态，防止已删车辆由旧 pending 复活。
- 基线发送时记录已知车辆；车辆在基线结束与第一次周期 Tick 之间消失也会发删除消息。每 128 辆基线显式 yield，周期状态最多处理 16 辆。
- 原生 `TakeVehicleOrder` 构造器已订阅 `Vehicle.OnDestroyed/OnOwnerChanged`，尚未入队时不能调用依赖 `Group` 的 `End()`。客机转发和权限拒绝显式移除这两个构造器订阅；房主通过原生 `GiveOrder` 执行，未成功入队也释放订阅。
- 原生 `Work.RemoveWorker(int)` 在清名册后调用居民 `WorkModule.UnassignWork(false)`；因此客机显示名单在原生 DeleteWork 前先清 `_workers`/`_workersWorking`，不能因删除镜像把居民从实际本地工作中移走。房主仍完整执行原生释放流程。
- 原生取得车辆的 `AssignOwner` 回调发现稳定归属改变后执行 `NetCoop.MarkDirty()`，保证普通取得车辆也触发侧车保存，而非只有开工时保存归属。
- `WorkSerializer.LoadRepairVehicleWork` 在行 1002 先 `InitRepairWork(false)`，行 1015 追加恢复资源，行 1016 自动分工。`RepairPrefix/RepairPostfix` 为房主在构造前后绑定所属库房；客机原生场景加载尚未就绪时允许该入口，联机就绪后禁止自行新建维修。`ImportOwners` 也立即重绑已存在的车辆与工作，周期快照补齐晚到对象。
- 原生 `WorkController.OnPriorityChange` 行 254-287 的 `AllBuildings=true` 只处理建筑或 `AreaWork`；`VehicleRepairWork` 的 related structure 为 null 且不是 AreaWork，原生明确直接返回。车辆 Shift 优先级现在明确提示不支持批量并不发送命令；普通优先级调用原生 `OnPriorityChange(..., false)` 保留重新分工。

### 给主会话的最终接口约定

- `ResetTransport()` 清 Pending/Last/Known/Seen/Motions/Panels、基线状态与传输游标；保留 `Owners`、`Jobs` 与 generation，普通断连不能丢失世界资产或使旧面板代次撞号。`Reset()` 只用于真正换世界/清侧车，清全部身份。
- `HasSaveState` 直接返回是否有稳定车辆归属；`CollectRecoveryAssetOwners(HashSet<string>)` 直接加入 owner 值，无需为计数或席位恢复复制字典。
- `TryWorkUi(panel, method, args)` 返回 **handled**；true 时公共 UI prefix 必须返回 false。优先级右键不处理。`OwnerOfWork(work)` 返回维修车辆的稳定席位，供人口边界、优先级队列与原生分工选人共同使用。
- `ImportOwners(Dictionary<string,string>)` 全字典先验证再替换，拒绝时保留旧归属；应在所属库存侧车已恢复后调用。原生工作/车辆可以早于或晚于该导入恢复。
- 仍由主会话接入 command 29、state 31、认证 guest 接收、基线、Tick、UI handled 语义、人口边界、侧车及 `FullAuditVehicleRepairRegressionTests.Run` 注册；本专项未编辑公共接线文件。

### 实际运行记录

- 环境：Windows PowerShell，.NET SDK 对应运行时仅安装 `Microsoft.NETCore.App 10.0.15`；工程目标 net8.0，执行需 `dotnet --roll-forward Major`，整套回归产生子进程时还需 `$env:DOTNET_ROLL_FORWARD='Major'`。所有构建输出隔离在 `.hunt/full-mod-audit-136-20261205/vehicle`，未写共享 `modpack/tests/bin` 或 `obj`。
- 基线：`main`，HEAD `5cae287f7bdf2e16eb388861f94137c71b94a4f4`；工作树有其他并行专项的未提交变更，完整保留；版本仍 1.3.6、wire 7，未提交、推送或部署。
- 接续开始执行时间：2026-12-06 10:45-11:04 +08:00（来自终端运行记录）；后续增量验证时间另见实际日志文件时间。
- `resume-red-01.log`：工程编译后运行被 net8 运行时缺失阻断；`resume-red-02.log` 用 Major 运行后实际 16 通过/2 失败。优先级失败源于测试类型缓存随首次 JIT 新程序集加载失效，修正测试注册时点；创建后分工异常则为实际模块缺陷。
- `lifecycle-red.log`：24 通过/6 失败，覆盖销毁、pending 复活、基线至首 Tick 删除、读档库存绑定；`lifecycle-green-02.log`：33/33。迟到居民一次失败也属于测试注册映射在首次 Tick JIT 后失效，预热后既有等待重放通过。
- `start-rollback-red.log`：34 通过/4 失败，真实检测弃车后创建失败的绑定恢复、客机/拒绝上车事件订阅泄漏、失败却认领无主车辆。修复后先取得 38/38。
- `shift-red.log`：40 通过/1 失败，检测 Shift 被悄悄降为单任务优先级；最终此阶段 `final-green.log`：41/41。
- `owner-dirty-red.log`：41 通过/1 失败（native acquisition 未标记 dirty）；`guest-roster-red.log`：42 通过/1 失败（客机显示名单退休却调用居民原生解除工作）。两项按原生调用路径修复。
- 最终专项执行时间 2026-12-06 11:17-11:18 +08:00；`final-build.log` 编译退出 0（22 个既有/并行测试警告，0 错误）；`final-green.log` **43/43，退出 0**。
- 最终模块 SHA256：`85A552E366EB37FA38138ED4AEF22AF70CC88038C69C100970E4F2F82872C988`；专项测试 SHA256：`AA3586F8AF2CA3A517FD46ADE39D02ED2ADDE86410476287461F3211FE07DC39`。这是源码快照哈希，不是部署 DLL 的哈希。
- 全量运行时首次执行记录 `full-runtime.log`：因子进程未继承 Major roll-forward，在 Telemetry restart/crash 测试出现退出码 `-2147450730`，7 个相关断言失败，随后 `UploadBacklogDoesNotDuplicateLocalHistory` 访问子进程未产生的日志触发 FileNotFoundException 中止；这是运行时环境证据，不能报告为完整全量结果。将传递环境选项重跑。
- 并行区域专项曾导致编译临时失败：`NetAreaWorks.cs:760 state`、`:795 count` 的 CS0136，完整原始输出分别保存在 `owner-dirty-red-build.log` 与 `guest-roster-red-build.log`；未修改其他负责人的文件。

复现专项命令：

```powershell
dotnet build .hunt/full-mod-audit-136-20261205/vehicle/VehicleProbe.csproj -c Release --no-restore
dotnet --roll-forward Major .hunt/full-mod-audit-136-20261205/vehicle/bin/Release/net8.0/VehicleProbe.dll
```

这些是实际模块运行配合原生边界模型的离线断言，尚未验证 Unity 输入/画面、真实双端联机、原生完整存档恢复或 DLL 部署。

## 2026-12-06 11:38 +08:00 独立复核

- 本次从终端确认当前时间为 `2026-12-06T11:38:35+08:00`。独立工程再次构建退出 0，22 个既有/并行警告、0 错误；日志 `vehicle/final-native-build.log` 于 11:36:28 +08:00 落盘。随后 `VehicleProbe.dll` 实际运行 **44 通过、0 失败、退出 0**，`vehicle/final-native-green.log` 于 11:37:55 +08:00 落盘，包含朝向断言 `yaw=90`。未修改共享 harness 产物、未重启 live 进程。
- 本次源码 SHA256：`NetVehicleRepairs.cs = 0E84D1F1EAA0B3948FE6A1032A45F144D8B5A7B87D3EFC1FE99DD80FB6B4C31B`；`FullAuditVehicleRepairRegressionTests.cs = E5D378ED4A98CB6B1280C3B6DBABFC86D36A8B9BDB69D09E49F48F81E7072968`。独立测试 DLL SHA256：`29113618285884F1A3E871086A4AA672B07F1394C1D59BA601160AD95C2FF97C`；这是含测试替身的 VehicleProbe.dll，不能当作游戏部署 DLL。
- 旧会话 `58367` 在本次终端工具查询返回 `Unknown process id`；已有 `vehicle/full-runtime-02.log` 的末尾为 `HARNESS: FAIL (6 failures)`。逐项失败为 `Native group pacing: a large native group yields between identity slices and preserves every member`，以及 Construction authority 的 native notification cancellation、Construction refund snapshot 的 ordinary/extra adaptation、Construction refund failure 的 before write 0/1 共 5 项。它们均属于旧全量候选，不代表本次车辆断言失败，也不能视作当前协作树的最终全量结果。

### 公共接线复核与主会话待补项

- 已接入：NetPatches.cs:473-480 的模块 delegates/Install，:1549 Tick，:3093-3098 原生任务接收，:3235 在 Units/Groups 后发送车辆基线；NetCmd.cs:969-970 的命令 29；NetProto.cs:39 的状态 31。NetSession.cs:699-700 仅 Active 分发，:760-763 拒绝客机向房主注入状态。
- 已接入：NetPopulation.cs:276-279 统一 WorkOwner，:287-290 按工作所属席位和 GetPosition 选工；同一解析用于 AssignmentPrefix、WorkPriorityChangePrefix、ScopePriorities、RealignPrefix。NetWorkOrders.cs:85 对 `TryWorkUi` 的 handled=true 返回 false，保留原生优先级右键路径。
- 已接入：NetCoop.cs:1142 导出车辆归属，:1238 在 Purses 恢复后导入，:1244-1245 保留车辆 owner 席位；ClearSidecarState/:1293 与 Reset/:1343 清真正旧世界身份。GameplayPersistence.cs:801 的原生世界重置最终调用 ResetSaveState，换世界已有清理。
- 待主会话补：NetPatches.cs:2808 的 `ResetRoomTransient` 尚未调用 `NetVehicleRepairs.ResetTransport()`。关闭/重开同一世界的房间应清 pending、基线、运动和面板引用，同时保留 Owners/Jobs/generation，不能调用 Reset。完整 Reset 已由实际世界边界处理。
- 待主会话补：NetCoop.cs:1112 的 `HasSaveState` 未包含 `NetVehicleRepairs.HasSaveState`；车辆若是唯一持久资产，公共判定不能依赖碰巧还存在的 WorldId/殖民地/人口。NetCoop.cs:326-328 的 `RecoveryAssetOwners` 未调用 `NetVehicleRepairs.CollectRecoveryAssetOwners(owners)`；NetPeerRegistry.cs:100-103 对 RecoverySource 的恢复资格明确依赖该资产集，只有停放车辆的恢复来源席位会被漏掉。
- 待主会话补：本次 `rg -n -F FullAuditVehicleRepairRegressionTests modpack/tests/RuntimeHarness.cs` 返回 1（无匹配）；独立 VehicleProbe 已运行 44 项，但共享 RuntimeHarness 尚未注册该专项，旧全量日志不能替代车辆专项验收。

### 原生契约探针交接

- 独立片段：`.hunt/full-mod-audit-136-20261205/vehicle/VehicleNativeContracts.cs`。由主会话真实程序集探针显式 Include 后调用 `VehicleNativeContracts.Verify(game)`；本次未修改公共 Program.cs，也未将该片段自身的契约断言计入 44 项已执行断言。
- 片段检查 13 个实际挂钩的方法类型/返回值/参数、继承字段、维修前弃车顺序、上车构造器事件订阅、外层工厂稳定 Id 赋值及快照 localEulerAngles。具体接口以片段数组为准。
- 关键原生依据：`Vehicle.cs:66-72` 的外层 `Vehicle.Factory.Create` 调内部 prefab 工厂后设置 Id，故不能只看 `VehicleFactory.cs:24-27` 而误判工厂丢 Id；`VehicleSerialized.cs:103` 保存 localEulerAngles，`VehiclesController.SetInfoToLoadedVehicle` (:305-343) 不恢复现存车辆朝向，已修复的模块在回填后显式恢复 local rotation。
- `AbandonedVehiclePanelInfo.cs:153-166` 先弃车再创建/分工；`Vehicle.cs:687-710` 创建维修并触发分工；`TakeVehicleOrder.cs:12-16` 构造即订阅事件，:69-78 的 End 依赖 Group；`WorkBase.cs:439-443` 删除会通知并移除工人；`WorkSerializer.cs:995-1016` 先创建维修，再恢复资源并分工。这些实际路径支持现有专项边界断言。
