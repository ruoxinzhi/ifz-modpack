# 原生特殊建造校验专项

## 范围与来源

- 候选保持 `1.3.6`；本轮不发布、部署或生成新反编译产物。
- 语料来自已有 `decompiled/Ifz`：`ValidatableStructure`、`MapObjectValidator`、`AreaStructure`、`Fisherman`、`FishermanValidator`、`NpcZoneController`。
- 修改限于 `BuildPlacementGates.cs`、对应回归用例与 `NativeBuildGateProbe`；共享构建由主会话串行执行。

## NB01：玩家建造放宽误改 NPC 农田

- 实际链路：`NpcZoneController.TryMeasurePlaceForFarm` 调用 `MeasurePlaceForFarm` 创建原生 `Farmland`，协程 `yield return null`，下一帧调用 `farmland.IsInValidPosition`，随后才进入 NPC 区域归属和最终建设。
- 底层机制：该农田同样继承 `ValidatableStructure`，构造其 `MapObjectValidator`；因此单纯检查 `_subject` 类型既会放宽玩家，也会放宽尚未归属的 NPC 候选。工厂调用结束即清除的线程上下文无法覆盖下一帧校验。
- 修复：给原生工厂返回的具体对象保留 `ConditionalWeakTable` 标记。坡度、间距、道路及共享验证器按实际对象排除标记，配置重载不清除弱标记；弱表值不引用键，不延长农田存活期。NPC 标记钩子缺失时停止装载该建造层，避免失去隔离后继续修改 NPC。
- 红灯证据：主会话 `build-special-native-red.log` 中 NPC 坡度、地图边界和深水三项失败。

## NB02：区域建筑忽略道路设置失效

- 实际链路：`AreaStructure.IsInValidPosition` 先调用基类，随后独立通过 `PathfindingUtils.GetNearestOnRoad` 和 `Vector3.Distance` 判断 `OnRoad`。共享碰撞补丁无法覆盖这一末端判断。
- 修复：仅在这一原生距离计算后插入调整，且只对已启用 `IgnoreRoad` 的玩家对象返回无穷距离。基类拒绝、原生道路查询、阈值和后续逻辑保持执行；NPC 农田保留原距。
- 红灯证据：同一日志区域建筑道路项失败。

## NB03：渔场绕过基类与聚合失败原因歧义

- 实际链路：`Fisherman.IsInValidPosition` 先检查捕鱼区高度，再完全转入专用 `FishermanValidator.GetPlaceStatus`，不走 `ValidatableStructure` 和 `MapObjectValidator`。
- 底层机制：专用验证器先检测建筑区和捕鱼区碰撞，然后检测两块区域的地图边界，再检测水域；碰撞和地图出界都会返回 `BuildingIntersect`。按最终状态整体放行会接受地图外的建筑或捕鱼区。
- 修复：只修改 `IsBlockingConstruction` 的逐碰撞结果、`IsOnWater`、`IsWaterAreaOnWater` 和独立地图边界入口。道路设置只忽略道路/路障层；忽略碰撞不消除出界；扩展地图仍限制两块区域完全处于 `Map.RawBound`。高度、聚合分支和其他原生校验保留。源码全引用检索确认该专用验证器仅由原生 `Fisherman` 创建。
- 红灯证据：同一日志渔场道路、碰撞、地图范围和启用水域放宽四项失败；默认水域拒绝已通过。

## 验证状态

- 新用例已由主会话构建执行：8 项预期失败，生产修复后等待主会话串行复验。
- 本次共增加 9 个断言，其中默认渔场水域限制在旧代码即通过；不要把新增断言数与失败数混用。
- 原生探针扩展为 7 个转换消费者，检查插入数为 `2/3/2/1/1/1/4`，原始指令引用、标签和异常区保留；额外检查 NPC 工厂真实继承关系、协程调用链以及渔场四个独立入口签名和两个地图判断。
- 仍须在最终真实插件编译后运行扩展原生探针；离线断言不作为游戏内呈现或最终建造验收。
