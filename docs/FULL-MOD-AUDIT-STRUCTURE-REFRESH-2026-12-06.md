# 建筑同步候选刷新与城市规模专项

## 审查范围（实现前登记）

- 正常房主的 `Tick → RefreshCandidates → Structures → CollectOwned`；客机的 `Receive → ApplyPending → RefreshCandidates`；基线与劳工查找共用入口。
- 原生 `BuildingsController.BuildingsToId` 的注册、状态改变及销毁，与 `AdaptedBuildings` 的不同保留语义；总部、施工中、维修中及废墟必须保留。
- 单局新增/删除、同ID新原生对象、所有权变化、切房重置、特殊结构集合及缺少索引时的受支持降级路径。
- 比较相同少量已认领建筑、不同规模未认领城市的实际候选查找成本与访问次数；不将该测量表述为游戏FPS。
- 先取得旧行为失败，再修复根因；隔离构建和测试输出位于 `.hunt/full-mod-audit-136-20261205/structure-refresh/`。

## 初步机制

`RefreshCandidates` 每0.75秒调用 `Structures()`，后者同步逐个检查原生全城 `Buildings`，再重复查属主和ID。`BaselineStream` 虽然扫描循环中每128项yield，但先同步物化 `Structures(false)`；因此第一次迭代之前仍完整遍历城市。

原生 `AddBuilding` 同时写入 `Buildings` 与 `_buildingsToId`；`BuildingStateChanged` 会把维修/废墟从适应列表移除，但不从字典移除；只有 `RemoveBuilding` 会删除字典项。拟验证通过已登记属主键查原生字典，在保留这些语义的同时将普通城市建筑查询降为已归属建筑规模。

## 确认缺陷与修复

### SR01：普通建筑周期同步和入房基线把未认领全城建筑当作热路径输入

- 触发：包含大量未认领建筑的原生地图，在房主0.75秒候选刷新、客机待收建筑刷新或入房序列化时。
- 调用链：`Tick/ApplyPending/FindOwnedStructure → RefreshCandidates → Structures → CollectOwned → NetCoop.OwnerOfStructure`；基线 `BaselineStream → Structures(false)` 在首次yield前已物化全城列表。
- 根因：网络只需要已登记所有权的建筑，却从原生全城 `Objects/Buildings` 出发逐项反射查询。原有MaxStates限制的是已归属结果数，无法限制前面的未认领扫描；每128项yield位于物化之后，也不能拆开这段阻塞。
- 原生约束：`BuildingsToId` 返回原生 `_buildingsToId: Dictionary<long, Building>`；注册和删除同步维护；维修、施工、废墟等状态变化不删除索引。`Building.Id` 来自长整型ID的字符串，`Structure.GetId`使用该属性。
- 修复：`Structures()` 对普通建筑先根据属主表和总部记录查原生ID字典；特殊结构继续走其原生集合。不存在字典的支持路径保留集合枚举。`BaselineStream`同样从原生ID字典取得已登记键对应的候选引用，避免生成全城临时列表；其`ownedOnly=false`仍将原生ID/归属反射留在分帧循环内。`RefreshCandidates`移除对已筛选候选重复执行的属主查询。
- 生命周期：每次刷新读取当前字典与当前属主快照，不额外保存原生控制器或ID索引；创建/删除通知、0.75秒刷新与房间Reset沿用原有边界。

### SR02：审查中纠正基线优化的分帧退化

第一次优化将`BaselineStream`改为`Structures()`，完整harness检出了旧Snapshot路径在首次让帧前读取全部4097个对象ID。恢复`Structures(false)`后，又专门对原生字典路径建立4097座已归属建筑的回归：即使不扫未归属城市，索引收集时若预先检查每个原生属主，首次让帧之前仍产生4225次ID读取（`pacing-red-run.log`，21/22通过）。

最终把“按已登记键取得引用”与“原生ID/属主反射”分开；流式基线收集引用时不提前过滤，按原有让帧预算逐步检查。最终原生索引路径首次让帧前128次ID读取，旧Snapshot路径127次，均通过；没有用原生适应列表删掉维修/废墟，也没有放宽最后的权威属主检查。

## 红绿证据与规模测量

目录：`.hunt/full-mod-audit-136-20261205/structure-refresh/`。实际运行时间保留在日志，时区为`+08:00`。

| 检查 | 结果 | 证据 |
|---|---|---|
| 旧实现专项（首版16项） | 11通过、5失败；周期/普通基线/流式基线都扫描30005项 | `red-build.log`、`red-run.log` |
| 修复后首版专项 | 16/16 | `green-build.log`、`green-run.log` |
| 补充宿主广播、所有权导入/删除、无索引降级及两种基线分帧后的最终专项 | 22/22；强制Rebuild为0错误22警告 | `final-pacing-build.log`、`final-pacing-run.log` |
| 实际Ifz.dll签名和IL契约 | 8/8；构建0错误0警告 | `native-build.log`、`native-run.log` |
| 中间隔离完整C# harness | 5项失败：1项基线分帧退化已按上文修复；4项遥测/磁盘时序失败保留，交主会话复验 | `final-full.log` |
| 最终受影响邻接专项 | 基线流27/27、建筑操作50/50；均exit0、HARNESS PASS | `baseline-neighbor.log`、`structure-neighbor.log` |

规模口径：同一已归属普通建筑，分别附带1000或30000座未归属城市建筑；16轮实际候选刷新。测量对象为.NET8隔离harness中的生产遍历逻辑，非游戏帧率。

| 候选 | 未归属城市规模 | 16轮总耗时 | 当前线程分配 | 原生全城集合访问次数（含已归属） |
|---|---:|---:|---:|---:|
| 修复前 | 1000 | 4.011 ms | 465024 B | 16016 |
| 修复前 | 30000 | 155.975 ms | 11602648 B | 480016 |
| 修复后最终 | 1000 | 0.330 ms | 76160 B | 0 |
| 修复后最终 | 30000 | 1.025 ms | 76160 B | 0 |

功能核对包括：大城市尾部普通建筑、维修、废墟、施工中、仅在总部表的建筑、Gates专用集合、忽略缺失/畸形ID、宿主实际广播、普通/流式基线、创建/销毁/同ID新对象、Unity对象已销毁但字典未清理、客机接收后原生HP变化、换房控制器替换、属主表删除/导入及无字典降级。

## 复现命令与集成

```powershell
& './tools/dotnet-sdk/dotnet.exe' build '.hunt/full-mod-audit-136-20261205/structure-refresh/StructureRefreshProbe.csproj' -c Release --no-restore --nologo -t:Rebuild -clp:ErrorsOnly
& './tools/dotnet-sdk/dotnet.exe' '.hunt/full-mod-audit-136-20261205/structure-refresh/bin/Release/net8.0/StructureRefreshProbe.dll' --full
& './tools/dotnet-sdk/dotnet.exe' build '.hunt/full-mod-audit-136-20261205/structure-refresh/NativeStructureIndexProbe.csproj' -c Release --nologo -t:Rebuild -clp:ErrorsOnly
& './tools/dotnet-sdk/dotnet.exe' '.hunt/full-mod-audit-136-20261205/structure-refresh/native-bin/net8.0/NativeStructureIndexProbe.dll' '.'
```

分帧复验的隔离构建增加`-p:UseSharedCompilation=false`，避免已观察到的共享编译服务器阻滞；未停止其他会话进程。完整harness中4项尚待主会话复验的失败为：`Telemetry batches: shutdown persists both batches and an older acknowledgement cannot delete newer events`、`Logger disk: a real stalled append cannot block a main-thread gameplay log`（513ms）、`Telemetry crash: an appended event is not duplicated when the process dies before backlog cleanup`、`Telemetry crash: recovering the interrupted local cleanup uploads the event only once`。没有将这些失败归为本次结构同步缺陷，也未把中间完整运行写成通过。

生产改动集中在`NetStructureOrders.cs`。正式测试为`FullAuditStructureRefreshScaleRegressionTests.Run`，由主会话接入共享入口；本分线未改共享harness、构建产物或清单，未发布或部署。

最终源码SHA256：

```text
NetStructureOrders.cs
06DD9D28B405620E6B5624F5FA9A4431E3BD28774C2EBAF1E681EC0E40D24630
FullAuditStructureRefreshScaleRegressionTests.cs
D2F076FA757FF0C7B57CEAFC7D41E60D5CF9E403676D2C9EBA7FCE6B51889407
Ifz.dll
42CEFA0649388AAADE602399123D2D33D1FB12FC184C4F91EE3CA5EBFB276720
```
