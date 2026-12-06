# IFZ 1.3.6 视野分支修复交接

本域源码已冻结，专项检查通过，版本保持 `1.3.6`。未提交、合并、部署或启动游戏。最终主线全量门禁由主会话在集成后执行。

## 范围与基线

- 源码工作树：`C:/Users/Administrator/Desktop/IFZ/.worktrees/ifz-ui-consolidation`，分支 `fix/ui-consolidation-136`，HEAD `bb34044`，包含既有未提交改动。
- 主仓库：`C:/Users/Administrator/Desktop/IFZ/ifz-mod-dev`，`main`。报告及探针证据保存在主仓库。
- 实际运行日期为 **2026-12-07，UTC+08:00**；证据目录沿用 `.hunt/branch-convergence-136-20261206/map-vision/`。
- 接手时核对到中断前的五组局部修复已在 `NetVision.cs` 中。本次先重建并复测，未把旧 `red2.log` 的 `0/6` 当作现状。
- 本次新增组级视野采集、收紧局部退休后的整波清理条件、新增 `PlayerVisionBoundaryRegressionTests.cs`，并调整原视野测试的类型缓存初始化时机。未修改 `NetSession.cs`、`NetPatches.cs`、`NetCmd.cs`、`RuntimeHarness.cs` 或 `run_regression.py`。

## 根因与最终行为

| 问题 | 根因 | 最终行为与证据 |
| --- | --- | --- |
| 已筛选尸潮再次过滤后误杀隐藏存活组 | `SendScoutingBaseline` / `SendRevealedGroups` 先调用 `WaveFor`，实际 `SendTo` 又调用 `FilterWave`；局部清单不能当完整库存计算失踪 | `WaveFor` 只做无副作用投影；`Partial` 只传明确的 `Retired`；最终发送过滤器才提交该接收者已知组集合。真实 `SendTo` 双过滤和之后真正死亡均有运行断言 |
| 原生人物销毁后死亡消息被丢弃 | `CharacterVisible` 依赖 `NetUnits.Find` 与 `GameBridge.Alive`，终态生成时对象已不可找 | 接收者记住已发送 Units / Groups 中的人物身份；已知人物的权威 `Dead` 终态不再依赖活对象。未知人物死亡仍过滤；`ResetPeer` 清除旧接收者知识 |
| 同盟邀请、传递同盟与盟友战争丢失 | 邀请使用 `>` 编码；按普通无向 `|` 关系过滤会丢邀请。裁掉外交图边还会破坏 `NetPact.Coalition` 的传递语义 | 保留公开战争与同盟图；只按 `>` 的两个参与者限制私人邀请。接收者导入后仍能判断传递同盟及盟友引入的战争 |
| 远处自有建筑初始缺失，实时创建却放行 | 基线与增量走了不同的所有权/可见性规则 | `VisibleBuilding` / `VisibleAdoptedBuilding` 与 `FilterBuildings` 使用同一所有权共享或真实视野规则 |
| 稳定隐藏人物每 0.1 秒被反复展开 | 呈现层逐人读取 View；即使呈现层已减负，有客机时 `Tick` 仍调用 `NetGroups.Collect(true)` 展开人物身份，且 `NetHost.CollectUnits` 再执行人物归属遍历 | 呈现层只在显隐变化或成员失效时处理成员，并由原生启用钩子阻止重新显示。`Tick` 直接从原生 `GroupsController.Groups`、`SquadsController.Squads` 采集组 Id / Handle / Owner / Position，按对象去重，不生成 CharacterIds，不重复做人物归属归因 |
| 空的局部退休包丢掉仍有隐藏成员的整波索引 | `ApplyWave` 用 `wave.Groups.Count == 0` 判断整波结束；局部包可没有任何可见组，但还保留隐藏存活组 | 只有收到空组列表且镜像的 Physical / Virtuals 两个索引都为空时才移除波。专项先复现 `seen=False survivors=1`，修复后 `seen=True survivors=1` |

原生呈现契约使用现有 `decompiled/Ifz` 语料核对：`Group.CharactersNumberChanged`、`OnCharactersSwaped`、`Group.Show`，以及 `Character.EnableObjectAndRenderer` / `CharacterView.EnableRenderer`。没有重复反编译。人物根对象继续参与主机模拟；室内人物不会因为恢复视野而强行显示模型。

原 `PlayerVisionRegressionTests` 首次独立执行出现 15 项失败，第二轮正常。测试在 `NetPeerRegistry.Join` 前写入 `ReflectionUtil._assemblyCount`，随后首次加载程序集使注入的类型缓存失效。将该记录移到 Join 后，独立首轮与邻接合跑均通过；没有用重复跑测试掩盖首轮失败。

## 实际验证

探针项目 `MapVisionProbe.csproj` 编译分支全部源码与测试，`net8.0` 桩运行环境；最终构建 **0 错误、14 个既有警告**。专项通过不代表原生游戏或真实 Steam 联机验收。

| 检查 | 实际结果 | 日志 |
| --- | --- | --- |
| 接手后的原始六项 | 6/6 | `repair29-initial.log` |
| 新增专项红测 | 13/15；连接客机人口身份展开、空 Partial 清理两项按预期失败 | `repair29-red.log` |
| 仅组级采集修复后 | 14/15；仅空 Partial 清理仍失败 | `repair29-sight-green.log` |
| 最终专项 | **15/15** | `repair29-green.log` |
| 最终原始六项 | **6/6** | `repair29-original-green.log` |
| 最终视野、原生玩家地图、队名邻接检查 | **105/105** | `repair29-neighbors.log` |

规模口径均为 **100 组、每组 200 人、合计 20,000 人、120 次 0.1 秒视野 Tick**。计时是桩环境单次观测，最终绿测当时同时运行邻接检查；不作为真实游戏帧率结论。

| 路径与候选 | 人物 Id 读取次数 | 人物 View 读取次数 | 当前线程分配字节数 | 耗时毫秒 |
| --- | ---: | ---: | ---: | ---: |
| 旧原始隐藏呈现探针，无 NetRoom（历史 `measure.log`） | 未统计 | 2,400,000 | 967,680,120 | 1,598.256 |
| 接手时隐藏呈现已减负，无 NetRoom（`repair29-initial-measure.log`） | 未统计 | 0 | 2,592,120 | 51.568 |
| 新增有客机红测，真实 NetRoom + 活跃会话（`repair29-red.log`） | 2,400,000 | 0 | 352,870,088 | 4,554.613 |
| 最终有客机绿测，同组数与人口（`repair29-green.log`） | **0** | **0** | **16,116,488** | **294.345** |

有客机规模夹具绑定真实 `NetGroups` 收集路径，保持人物身份字段可读，并通过实际 `NetVision.Tick` / `NetSession.SendTo` 运行。最终还核对了同一组同时出现在两个原生控制器时只发送一次 `scale-0` 身份。这里测的是本次视野轮询；其他模块的独立同步轮询不在该数字内。完整定义基线仍可在真正新显露时生成，由主会话的增量基线整合继续收窄其成本。

2026-12-07 05:32:58 曾启动分支 `python modpack/tests/run_regression.py`。主会话随后明确要求取消旧分支全量、由整合后的 main 执行门禁；05:35:19 仅停止本会话核实归属的 Python 16360 与直接 dotnet 子进程 7388。该命令尚未输出检查结果，拟定日志文件未创建；**不声称分支全量或 net472 编译通过**。确切取消记录见 `repair29-cancelled.md`。

## 集成交接

1. 从冻结分支取 `NetVision.cs` 及两份视野测试；`PlayerVisionBoundaryRegressionTests.Run(check)` 需要由主会话挂入主线 harness。独立探针已通过 `--repair-boundaries` 调用它。
2. **不要用分支旧 `NetHorde.cs` 覆盖 main。** 仅带入 `WaveState.Partial` / `Retired`、局部包不推断遗漏组退休，以及清空整波必须两个镜像成员索引均为空的语义。main 既有 `complete`、`PendingWaves`、成员退休失败保留与主线程恢复必须保留；明确退休也需沿 main 的成功确认与待重试路径处理。
3. main 的 `AreaWorkState` / `VehicleState` / `ConstructionState` 是分支没有的类型，由主会话直接在 `NetVision.FilterFor` 现有 switch 与 `ScopedWorldMessage` 集合中整合接收者过滤；不要靠分支默认放行。这里没有加入虚构类型或额外委托框架。
4. 初始基线使用 main 的 `InitialStateStream`；所有实际发送帧最终经过一次 `FilterFor`。保持本次无副作用投影语义，避免重新把局部清单当完整库存。全量 main 门禁、清单哈希和 net472 构建由主会话完成。

## 冻结文件

SHA256 记录于 `repair29-freeze.json`；源码哈希采集于 2026-12-07 05:35:04+08，之后只写本报告与证据说明，未再改源码。

| 分支文件 | SHA256 |
| --- | --- |
| `modpack/src/NetVision.cs` | `77E54FEEEBB8A12D10ABAA41753D6BC3DE8C56493FD4DD395A7F1F82CA407584` |
| `modpack/src/NetHorde.cs` | `0366DBFD36136FDEE269847F79C83604A4F708271902A80566C89F5EDBD1D6A7` |
| `modpack/tests/PlayerVisionRegressionTests.cs` | `21C5E720B88E8E4E8B7B80A26941EF63907A248E27D6F2CB6565473C22A9965C` |
| `modpack/tests/PlayerVisionBoundaryRegressionTests.cs` | `D1F8149197EE12C2C7AFCA4EA12B321CAC7B26546E0916212CB4CDE7D43C04D6` |
