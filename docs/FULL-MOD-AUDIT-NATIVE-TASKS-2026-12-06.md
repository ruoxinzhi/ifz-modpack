# 原版非建筑任务与施工交互深审

本文件接续总范围 A08/A10/A11/A15/A17/A21。版本 1.3.6、wire 7；现有语料 `decompiled/Ifz`，不重复反编译。此处是生产修改前的调用链及验收登记，不把已有建筑劳工测试外推为其他原生任务已支持。

## 区域采集与种树

- 原生入口 `AreaWorkCursor.OnReleasedPrimary` 取得 `IAreaWorkable.GetWork()`，交给 `AreaWorkController.CreateAreaWork`。后者创建原生 AreaWork、图标、通知及音效并注册 `_areaWorks`。
- `AggregateWork.Initialize` 把所有子工作登记 ParentWork，再发送 AssignWorkersSignal；`AreaWork.AddWorker` 把居民分配给子任务，并维护 ParentWork。它没有 RelatedStructure，不能按建筑归属解析。
- `GatherableObject.Id` 是原地图 long ID；GetWork 返回该对象已经初始化的 GatherResourcesWork。完成采集经过 GatheringDone、地图删除信号与掉落资源，取消则解除区域关联并恢复可选择状态。不能用本地进程 instance ID 或只同步一个百分比代替世界对象。
- `PlaceObjectsInGridCursor` 预览树，再创建 PlantTreeWork；种树完成经 RegatherableObjectsController 创建正式地图树，并删除 GhostTree。取消必须回收预览和原生任务；不能把预览树当成正式世界对象。
- 已确认现行缺口：NetWorkOrders 对无 RelatedStructure 客机任务直接拒绝；NetPopulation 无建筑任务默认归房主；没有区域任务创建、取消、状态或地图资源变化同步。
- 分工：native_area_work_deep 审查并修复。必须覆盖原生 UI、权威创建/取消、个人居民和库房、对象身份与地图变化、工作图标/面板、基线与重连、保存加载、暂停、失败和重载。

## 载具维修

- `AbandonedVehiclePanelInfo` 的维修按钮先调用原 owner.VehicleHandler.UnassignVehicle，再调用 `Vehicle.InitRepairWork(true)`；因此只在 InitRepairWork 后读取 Owner 会丢失原玩家归属。
- InitRepairWork 创建 VehicleRepairWork，切换 InRepair，发送 AssignWorkersSignal。维修 work 使用 VehicleBeingRepaired 而没有 RelatedStructure。
- VehicleRepairWork 使用私有 StockroomsController、ResourcesDispatcher、Cost/StartingCost/UsedResources 和实际交付 crates。Execute 根据工时和资源更新车辆生命；DeleteWork 走原生退款/退工链。
- `VehicleInRepairPanel` 共用 WorkersCountChanger，取消直接 DeleteWork；面板依赖进度、ResourceUsed 及原生车辆状态。现有建筑桥不覆盖这些边界。
- 分工：native_vehicle_repair_deep 审查并修复。必须同时处理车辆稳定 ID/主人、资源消费者、任务创建/取消/人员/进度镜像、保存与重连，不能仅禁止客机点击。

## 施工、追加改建与取消

- `PartialAdaptCursor.OnReleasedPrimary` 确认后 Reset；OnDeselected 先运行 AdaptController.HandleOnDeselect，再将 Building 清空。前轮已修为 prefix 捕获目标、postfix 读取最终比例并转发。水平游标可在 override 中更新旋转，必须在原生释放边界读取真实几何。
- 原生追加改建仅当 `目标比例 - CurrentPartialValue > AdaptConfig.MinimalRatioDiffForExtraAdapt` 才开工。Building.InitializeExtraAdaptingWork 把该差值直接用于费用与工时，不能接受负数或未达到门槛的命令。原生面积没有 mod 当前 5%～99% 的固定钳制。
- 已确认房主 StartPartial 未执行原生追加差值门槛；也不核对追加订单的 draft 是否仍是原楼 draft，成功广播却使用订单 draft。主会话先添加失败用例，再修复权威边界。
- 另确认取消链尚未接入命令：StructureInProgressPanelInfo 和 SplitWorkPanel 的取消按钮调用 `_displayedWork.CancelWork()`，现行 NetStructureOrders 只路由生产与维修。还需联查原生施工/城市改建状态镜像、退款、取消后的归属和地图几何；不能把房主 Tick 能识别取消当成客机取消已可用。

## 验收状态

- [ ] 区域采集/种树完整红绿、原生兼容及集成。
- [ ] 载具维修完整红绿、原生兼容及集成。
- [x] 追加改建比例/蓝图/配置权威校验；实际红绿证据见下文，最终整合继续。
- [ ] 施工与追加取消的 UI→命令→房主→退款/退工→世界状态回流。
- [ ] 组合存档、重连、多人归属及最终完整回归。

## 追加改建与大楼整栋选择的修复证据

1. `partial-authority-red-02.log` 新增八项全部失败：缩小/相同/不足门槛的扩建都开工；目标 1 变 .99；有效 .02 变 .05；低于原生体积仍开工；缺原生规则仍修改；旧蓝图可骗过广播。
2. 房主 StartPartial 在改写库房、归属、几何前读取原生 AdaptController._adaptConfig。首次改建按真实体积校验 MinVolumeForPartialAdapt；追加要求当前蓝图仍一致且差值严格大于 MinimalRatioDiffForExtraAdapt。缺少或无效规则明确拒绝；合法目标不再被固定比例修改。
3. `partial-authority-green.log` **36/36**，包含既有 HQ/取消/恢复与新增八项。`harness-integration-07.log` 完整运行时回归 0 失败，尚早于奖励消费者接入与后续游标修复。
4. 深追 `AdaptController.CanBeFullyAdapted` 发现其本质是小楼/大楼交互分流（Volume 小于 MinVolumeForPartialAdapt），不是大楼能否最终改为整栋的规则。旧 ForwardPartial 将 >=.995 订单转为附近小楼搜索，既丢稳定 ID/几何，又会拒绝大楼或误选相邻小楼。
5. 游标订单现在无论比例多大都携带原稳定 ID、精确比例、方向和几何，走同一 StartPartial 权威路径；真正原生小楼 StartFullAdapt 仍保留原入口。红测 `partial-cursor-full-red.log` 3 通过/4 失败，其中后两条是共享计数受前面丢单影响；绿测 `partial-cursor-full-green.log` **7/7**，包含 .997 及 1.0、几何和离线隔离。
6. 测试中的原生配置、体积与 CurrentPartialValue 按语料补齐；没有放宽生产门禁来容纳旧的裸 object 夹具。实际游戏施工 UI/图标/取消状态仍按上文继续深查。
7. 后续边界测试确认 `29f / 103f * 103f` 会小于 29，旧乘法校验拒绝原生游标给出的精确最小比例。红测 `partial-minimum-rounding-red.log` 36 通过/1 失败；改为直接比较 `value < minimum / volume`，与原生游标的比例计算保持一致。`partial-minimum-rounding-green.log` **37/37**。
8. 使用重建的插件与实际 `binaries/managed/Ifz.dll` 执行 `NativeBuildGateProbe`，`native-build-performance-integration-05.log` 验证游标清理、小楼体积分流、追加门槛和精确目标转发；该探针不替代实际 UI 点击与画面验收。

## 公共任务接线深审

三类任务新增模块尚未接入共享命令、状态分发、生命周期及保存，不能仅按模块独立测试判定可用。主会话新增 `FullAuditNativeTaskIntegrationRegressionTests`，分别检查总命令分发的原始回执、状态方向、非建筑任务的居民归属与任务位置、车辆归属侧车捕获。先取得公共入口失败证据，再接线并验证。

- `native-task-integration-red.log` 实际 **8 项全部失败**：三条总命令返回 unknown command；状态没有接收事件；非建筑劳工仍默认为房主；车辆归属不进入协作保存。
- 接入 NetCmd、NetProto、NetSession 和 NetPatches 的安装、状态、初始基线、Tick 与卸载；状态仅交给当前房主连接的客机接收。区域、车辆与施工分别使用独立命令和状态种类，不改变 1.3.6/wire7。
- NetPopulation 统一工作归属解析，覆盖 AddWorker、最近居民选择、优先级整组筛选和重新对齐；非建筑任务以原生 GetPosition 选人。NetWorkOrders 在共享原生面板识别区域与维修任务并交给相应模块。
- NetCoop 保存区域任务、地图变化和车辆归属；加载时先导入区域任务再导入地图变化，并保留离线资产持有者。真正换世界清空所有新模块；关闭房间但留在当前世界不能丢弃归属，分线正在补齐运输层清理契约。
- `native-task-integration-green-01.log` **8/8**。这组只证明实际公共入口的断言，三类模块深层专项与游戏原生呈现继续验证，不作为全功能完成结论。
