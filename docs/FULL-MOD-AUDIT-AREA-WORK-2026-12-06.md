# 原生区域采集与种树权威链

## 范围与协调

- 接续总审计 A10/A11/A15/A21；版本 1.3.6、wire 7 不变，保留共享树全部修改。
- 本分线负责新增 `NetAreaWorks.cs`、对应行为测试与本报告，不修改其他分线拥有的 `NetAdopt/NetNative/NetCoop/NetTreasury`。
- 集成接口：命令种类 `28`、状态帧 `30`；当前共享源码已在 NetCmd/NetProto/NetSession/NetPatches 接线。原生劳工入口在 RelatedStructure 为空时交给 `NetAreaWorks.WorkforcePrefix`；人口归属先查 `NetAreaWorks.OwnerOfWork`，再保留既有建筑归属逻辑。共享完整门禁由主会话执行。
- 本分线不将模块专项通过称为整合或游戏运行验收；实际接线后由主会话复跑共享完整门禁。

## 已确认根因

1. `AreaWorkCursor.OnReleasedPrimary` 将选中地图物的 `GetWork()` 列表直接交给 `AreaWorkController.CreateAreaWork`。该过程没有建筑，现有建筑命令桥不会发意图给房主；客机只能生成本地影子任务。
2. 原生 `AggregateWork.Initialize` 会立即激活工作场所并发 `AssignWorkersSignal`。归属不能在创建后才补，否则这次自动安排已经抽取房主居民。AreaWork 不继承 Work，现 `NetEconomy` 只给 Work 的构造函数补丁不足以覆盖其库房。
3. `GatherResourcesWork` 的子工作和父任务均无 RelatedStructure。`NetPopulation` 将其回退 Host 会让客人区域任务使用房主人口；普通建筑劳工面板逻辑在无建筑时拒绝，并无状态回流。
4. 种树由 `PlaceObjectsInGridCursor` 先生成幽灵树、调用 `Tree.OnCursorReleased(true)` 创建 `PlantTreeWork`，最后创建 AreaWork。必须先保留种类/蓝图/位置并清掉客机预览任务，不可把幽灵树或进程内工作引用作为跨机身份。
5. 原生采集完成通过 `GatheringDone` 回调移除地图物并可触发树倒与再生；原生种树通过 `RegatherableObjectsController.CreateRegatherable` 和 `GatherableObjectsFactory.Create` 新增真实地图点。仅同步任务进度或库存不能同步这些世界变化。
6. 原生 `GatherResourcesWork.OnObjectDestroyed` 在 `_timeGathering < _timeToGather` 时结束子工。客机仅调用 `GatheringDone(false)` 会在地图物销毁回调中提前结束尚处于搬运阶段的子工。`ApplyGather` 先同步采集时钟，再触发无资源生成的原生回调；接续前任 49/50 红测，本轮最终 56 项均通过。
7. `DescribeItem` 的两条无地图物恢复路径直接返回 `Copy(known/saved)`，而保存副本刻意不携带 `Native`。恢复重新追踪后 `Capture` 因弱引用为空不再采样搬运进度。本轮先复现恢复后 0.5 不能推进到 0.75，再为两个恢复描述分支重绑同一原生 work。
8. 原生 `AreaWork.RemoveWork` 会增加 `_completedWorks` 并减少 `_initialMaxWorkers/_maxWorkers`。镜像先写房主汇总、再完成子工会重复运算，红测得到完成数 2、两个上限 0；修复为原生子工回调完成后再写房主汇总，且容量变化通知原生面板。最终值为完成数 1、两个上限 2、面板容量 2。
9. `CancelPrefix` 只拦截客机，房主原生面板可直接取消其他座位的任务；客机未追踪的原生存档任务也能被直接删除。新增 `AreaWorkPanel.DeleteAreaWork`、`PlaceItemsAreaWorkInfoPanel.DeleteAreaWork` 的 UI 归属门禁。原生 `DeleteWork` 的权威命令通路保留，远端拥有者的合法取消仍能执行。

## 必须证明的行为

- 使用原版框选、种树光标、工作图标、任务信息与劳工面板。客机只提交意图，房主复核地图物可用性/资源类型/位置并创建原生任务。
- 在原生 Initialize/自动用工前附着玩家身份和库房；子工作继承父任务归属。增加/移除、上限、优先级与取消走同一权威任务实例。
- 初始基线与增量包含稳定任务键、归属、世代、子工作、进度、名册与原生收益面板数据；解析事务、迟到任务、已删除任务、重入、取消、断线清理均验证。
- 地图物采集消失、真实新树及生长状态从房主回流；客机不另滚资源或生成随机新树。
- 存档只保存稳定任务键/玩家/原生子工作签名，恢复时重新匹配原生任务，不重复造工或发资源。

## 证据

最终证据核对时间：2026-12-06 11:56:30 +08:00。独立行为回归 56/56、真实 Ifz 方法/字段形状检查 30/30；两项退出码均为 0。没有执行共享构建、游戏部署或发布。

### 集成接口

- 新模块 `NetAreaWorks`：`CommandKind=28`（需与载具维修编号协调）、`MessageType=30`；公开 `EncodeIntent(Intent,ushort)`、`ReadIntent(NetReader)`、`Execute(Intent)` / `ExecutePayload(byte[])`。命令读者进入时应已读 header+kind，调用 ReadIntent→Execute；调用 ExecutePayload 时传完整 Command payload。
- 委托：`Active/GuestMode/CanSend`、`MySeat`、`Submit(Action<Intent>)`、`Publish(Action<NetMessage>)`、`Say`。`Install/RemoveAll/Reset/Tick`，`Baseline():IEnumerable<NetMessage>` 先地图变化、后任务；客机 `Receive(byte[])`、`ApplyPending()`（Tick 已调用）。
- 保存：`Export/Import(List<SaveData>)` 稳定任务；`ExportWorld/ImportWorld(List<WorldData>)` 地图变化。`Import` 会 Reset，保存读取顺序必须先 Import tasks 再 ImportWorld。不得从客机保存反向覆盖房主世界。
- 共享扩展只需在 `NetWorkOrders.UiPrefix` 的无建筑分支先检查 `NetAreaWorks.OwnsWork(work)`，命中则返回 `NetAreaWorks.WorkforcePrefix(panel, original,args)`；人口 `AssignmentPrefix/AssignWorkerPrefix/WorkPriorityChangePrefix/ScopePriorities/RealignPrefix` 选择 WorkOwner 时先查 `NetAreaWorks.OwnerOfWork(work)` 再既有建筑归属，不把无结构 work 固定为 Host。WorkforcePrefix 自行保留 Shift/警报与原生面板。
- 必须把 `CreatePrefix/Postfix/Finalizer` 加在真实 `AreaWorkController.CreateAreaWork`；`InitializePrefix` 必须加在原生 `AggregateWork.Initialize`，因为自动安排发生在创建方法内部。模块 Install 已注册。
- 已执行 `area-work-red-10.log`：10 条中 9 fail，原始客机 sent=0/localCreated=1；`area-work-iteration-02.log` 10/10。追加真实加载任务再使用基线红测 `area-work-red-13.log` 12/13，发现 native save 已载入任务后又创建第二图标；已改为匹配稳定子工作集合复用。
- 地图移除早期红测 `area-work-red-15.log` 13/15：host gathering 记录缺失导致客机物件仍在/回调 0；后续已补齐世界变化，并包含在本轮最终 56 项行为回归中。

### 本轮红绿与重演

全部证据位于 `.hunt/full-mod-audit-136-20261205/`。独立工程直接编译当前共享源码与测试，但只写 `area-probe-obj/area-probe-bin`；未修改共享 RuntimeHarness/UnityStubs。

| 问题 | 红测 | 绿测 |
| --- | --- | --- |
| 恢复后搬运进度停止采样 | `area-work-rebind-red-current.log`：50 PASS / 1 FAIL，进度仍为 0.5 | `area-work-rebind-green-current.log`：51 PASS / 0 FAIL，进度 0.75、创建数 1 |
| 原生完成回调重复运算与面板容量 | `area-work-completion-panel-red.log`：51 PASS / 1 FAIL，完成数 2、上限 0、面板旧容量 4 | `area-work-completion-order-green.log`：52 PASS / 0 FAIL，完成数 1、上限/面板容量 2 |
| 原生面板取消越权/未同步任务 | `area-work-cancel-ui-red.log`：53 PASS / 3 FAIL | `area-work-final-56.log`：56 PASS / 0 FAIL，包含远端拥有者合法取消 |

最终构建：`area-work-cancel-ui-green-build.log`，23 个警告、0 个错误。警告包括原独立工程的 MSB3539 中间目录设置与测试替身未使用字段/事件，没有隐藏构建失败。

```powershell
dotnet build .hunt/full-mod-audit-136-20261205/AreaWorkProbe.csproj --no-restore -c Release -p:UseSharedCompilation=false
dotnet --roll-forward Major .hunt/full-mod-audit-136-20261205/area-probe-bin/net8.0/AreaWorkProbe.dll
dotnet build .hunt/full-mod-audit-136-20261205/area-signatures/AreaSignatures.csproj --no-restore -c Release -p:UseSharedCompilation=false
dotnet --roll-forward Major .hunt/full-mod-audit-136-20261205/area-signatures/bin/Release/net8.0/AreaSignatures.dll C:/Users/Administrator/Desktop/IFZ/ifz-mod-dev
```

本机安装 .NET SDK 10.0.404、运行时 10.0.15，未安装 .NET 8 运行时，因此显式使用 Major roll-forward。`area-work-rebind-red.log` 是运行时缺失记录；`area-work-rebind-red-runtime10.log` 误指向旧的根输出 DLL，只有旧 50 项，均不作为本轮验收证据。实际候选位于 `area-probe-bin/net8.0/`。中间各次运行没有单独记录绝对起止时刻，不能据日志文件名推算实际运行时间。

### 原生链路与版本指纹

复用 `decompiled/Ifz`，未再次反编译。核对路径包括 GatherResourcesWork.Execute/GatheringDone/OnObjectDestroyed、GatherableObject 的销毁/地图移除事件、AggregateWork/AreaWork 的完成与取消、AreaWorkController.CreateAreaWork、WorkSerializer.LoadGatherResourcesAreaWork/LoadPlantTreesAreaWork、WorkersCountChanger 与两个原生任务面板。

真实签名代码在 `area-signatures/Program.cs`，工程 `area-signatures/AreaSignatures.csproj`；最终 `area-work-native-signatures-30.log` 为 30 PASS。原 28 项基础上新增两个 `DeleteAreaWork()` 私有 UI 方法，并在字段组同时确认 `_data/_position/_timeGathering/_timeToGather/_completedWorks` 和采集时钟 float 类型。此检查证明反射目标存在及形状匹配，不等同于 Unity 运行中的 Harmony 安装验收。

最终核对时 HEAD 为 `5cae287f7bdf2e16eb388861f94137c71b94a4f4`，工作树包含多分线未提交变更。以下 SHA256 只标识对应材料，不把该 HEAD 称为完整受测树：

| 材料 | SHA256 |
| --- | --- |
| `modpack/src/NetAreaWorks.cs` | `1EBF0C99FA04DF859C654F806EBDB996006C54D88CC1AFDCC29727B372F4DD4E` |
| `modpack/tests/FullAuditAreaWorkRegressionTests.cs` | `681D3CD225DCC1BA1AD108D21092A68E0D69F79CDC32D5D7E1E852CD5D319AF4` |
| `area-probe-bin/net8.0/AreaWorkProbe.dll` | `0A02095ACBC38F35A5CDAD894C914FCB0E76C7E89D945DCE69B2308ABDC51AF0` |
| `binaries/managed/Ifz.dll` | `42CEFA0649388AAADE602399123D2D33D1FB12FC184C4F91EE3CA5EBFB276720` |
| `area-signatures/Program.cs` | `162AF6F26240E92911ED823F3CCBFA574E40BDEC0E1CDDBE1F882AB868EDCDF1` |

### 验收边界

尚未在真实游戏中启动联机并操作光标、任务图标、劳工面板、树倒动画、搬运资源或原生存档晚加入；未运行实际 Unity/Harmony 方法修补。专项回归覆盖对应权威状态与原生副作用模型，真实签名检查覆盖当前游戏程序集反射目标。主会话须对含本轮最终源码的共享候选执行完整门禁；本分线未运行共享门禁，也未部署或发布。
