# 原生施工取消与中间状态

## 修复前确认的机制与范围

- 版本 1.3.6 / wire 7；接续 A08/A10/A11/A15/A17/A21，使用已有 Ifz 0.26.11.21 语料。
- 两种原生施工面板的取消按钮调用 ConstructableWork.CancelWork → 虚拟 DeleteWork。普通施工将 UsedResources 放入 DropResourcesContainer，再发 OnDeleted 并退工；城市楼 DeleteBuildWork 切 Abandoned，独立放置物切 Empty；原版状态退出负责解除控制器登记、导航和外观。
- ExtraAdaptationWork.DeleteWork 在未完成时恢复 StartPartialValue、归还 UsedResources 到楼内 ResourcesContainer，再由 OnDeleted 切回 Completed；镜像时再次执行退款会产生第二份物资。
- 现行 NetStructureOrders 仅路由生产与维修，不包含原生施工取消；NetAdopt 仅在完工发 OpAdopted。普通城市楼改建/追加的任务、进度和取消不能从房主回到其他客机。
- 客机原生 ConstructableWork/BuildStructureWork/ExtraAdaptationWork.Execute 没有独立权威门禁；不能只靠阻止新分配居民推断本地旧任务永远不会执行。
- 施工构造还会启动原生搜刮并随机生成资源。镜像必须使用房主原生搜刮名册/工时，禁止在客机镜像构造时重新抽取资源。

## 实现边界

新增 NetConstructionOrders，命令 kind 30、状态 message 32，独立管理建筑稳定 key、任务实例 generation、原生状态与取消命令。所有原版 UI 保持；房主按归属和实际当前任务实例裁决，调用原生 CancelWork；客机只发意图，所有施工 Execute 冻结。城市改建的中间状态、费用名册、搜刮工时及几何由独立有界状态消息同步；放置物继续复用 NetSync 创建销毁。

公共接线契约：

- `Install(): int` 安装该模块自己的 Harmony 补丁；`RemoveAll(): void` 卸载并清空所有状态和委托；`Reset(): void` 清空房间状态但保留已接委托。
- `Active`、`GuestMode`、`CanSend` 为 `Func<bool>`；`MySeat` 为 `Func<string>`；`Submit` 为 `Action<Intent>`；`Publish` 为 `Action<NetMessage>`；`Say` 为 `Action<string>`。`Snapshot: Func<List<object>>` 是可选的权威对象来源，未接时读取原生控制器。
- `Intent` 为 `Key: string`、`Slot: string`、`Generation: int`。`Encode(Intent, ushort)` 返回完整 Command 包：U16 命令编号、U8 kind 30、Key、Slot、Generation；`ExecutePayload(byte[])` 接收这份完整 payload，原生取消只由房主执行。调用方必须先进入发起者的 NetCoop 所有者上下文，沿用命令去重和回执。
- `StateMessage = 32`；只从已认证房主通道交给 `Receive(NetMessage)`。状态 payload 的种类为 0 Begin、1 数据、2 End。数据包先完整解析、验证再入队；一个数据包最多 24 项，且 payload 加消息类型字节不得超过 `NetLink.MaxFrameBytes`。
- `Tick(): void` 在游戏主线程调用，房主每 0.25 秒最多采样 128 个对象；客机每次最多应用 32 项。`BaselineStream(): IEnumerable<NetMessage>` 的 `null` 是调度让步，必须保留流式枚举语义；初始基线排在建筑创建之后、StructureState 之前。
- 进出房间、重连重建和停用沿用 Reset/RemoveAll。状态 32 内部格式是本轮新增协议，1.3.6 / wire 7 不变；没有向已发布旧格式兼容的承诺。

## 本轮根因修复

- Begin 清理旧 Applied/Pending/显示修订号，允许新的权威基线覆盖旧修订；End 对房主名册中缺席的本地施工执行无退款原生撤工。普通施工回到 Abandoned/Empty，追加改建回到 Completed 并保留归属。
- 共享原生面板及继承取消/删除补丁只接实际的 BuildWork/ExtraAdaptationWork，其他原生工作保留自己的入口和材料台账。
- 原生 `ConstructableWork.DeleteWork`、`ExtraAdaptationWork.DeleteWork` 在循环退款完成之后才清空 UsedResources。退款期间临时接管 `OnResourceAdded`/`OnResourcesUpdated`，只收集实际资源写入后触发的通知；原生整段取消（含派生容器的保质期记账）返回后，先提交工作材料台账、恢复原始订阅，再按原顺序发布通知。原生中途失败时，已到达 added 的材料从 UsedResources 扣除，尚未写入的部分保留；外部通知异常只记录，不改变已经提交的取消结果。旧 `RefundPrefix` 已删除，不再在实际资源写入前预记到账。
- 状态还同步追加改建的 StartPartialValue、StartHealthDiff 和 MaxHp。客机原生追加任务的构造起点本来是本地收到的当前进度，必须覆盖为房主真正的起点，才能正确执行取消回滚。
- 容器使用容量先用 double 计算全部资源/锁定数量并核对 int 上限，读取时即拒绝溢出，镜像赋值前再次核对，避免先改容器后发现溢出。
- 基线按编码后的真实字节和项数共同分包；单项超过帧上限时明确拒绝。等待队列每批只构建一次稳定 key 索引，并轮转起点；前面的迟到对象不会永久饿死后面的已存在对象。
- 房主终结状态成功发布后移除重型任务记录；基线枚举结束也退休已包含的终结记录；采样和基线开始时清除已销毁原生对象。客机终结状态不保留工作/显示对象，只保留有界的 key/revision 墓碑以拒绝旧状态，新基线及离房时清空。等待项与修订 key 合计上限为 16,384。

## 需加入真实语料签名探针的接口

- `Gameplay.GameResources.ResourcesContainer` 的 `OnResourceAdded` backing field 为 `Action<ResourcesContainer, ResourceID, float, ResourceAddReason>`，`OnResourcesUpdated` backing field 为 `Action`。退款范围临时替换这两份委托，不再对 ForceAddResource 安装 Harmony 前缀。原生 `MainResourcesContainer` 的 ForceAddResource override 调用 base 后继续记账；普通施工的 DropResourcesContainer 是原生 ResourcesContainer。
- `Gameplay.Units.Workers.WorkSystem.Works.ExtraAdaptationWork.SetStartPartialValue(float): void`、`SetStartHealthDiff(float): void`。
- `Gameplay.Units.Health.SetMaxHpWithoutIncrease(float): void`。
- 原有入口仍需覆盖 `ConstructableWork.CancelWork()/DeleteWork()/Execute(Character)`、`BuildStructureWork.Execute(Character)`、`ExtraAdaptationWork.DeleteWork()`、`Structure.DropResources()`、`ScavengeWork.Execute(Character,float)`、`Building.InitializeScavengeWorkAndGenerateResources()` 和 `InitializeScavengeWork(List<ResourceCrate>)`。

## 验证要求

先观察取消入口和镜像状态用例失败，再修复：原生退款仅房主一次、过期实例/他人楼/非法输入拒绝、断线未就绪保持本地、追加取消不杀归属、普通取消恢复城市楼、重连基线包含未完工城市楼、暂停不执行、本地模拟被阻、停用恢复、迟到及截断消息不部分提交。

## 首轮实际证据

- 运行日期为 2026-12-06，最后检查时间 `2026-12-06T11:06:11.8484403+08:00`。基线提交 `5cae287f7bdf2e16eb388861f94137c71b94a4f4`，被测候选还包含工作树中保留的并行修改；没有提交、部署或改写其他专项文件。
- 修正旧测试仅接收 Begin 的错误后，先观察 12/15 通过；剩余 3 项镜像失败。新增实际边界样本观察 16/24 通过，8 项失败分别是新基线修订、缺席撤工、共享面板、退款回调重试、终结记录、容量溢出、逐项扫描、超帧分包。后续追加起点/健康/迟到轮转观察 24/27 通过；继承原生补丁观察 27/28 通过；销毁记录观察 28/29 通过。每组修复均在相应红灯后完成。
- 最终独立构建命令：`dotnet build .hunt/full-mod-audit-136-20261205/ConstructionProbe.csproj --no-restore --nologo -v:q`，退出 0，0 错误，22 个来自全源码/测试编译的已有告警。NuGet 与编译中间件明确写入 `construction-probe-obj/`，输出写入 `construction-probe-bin/`，均在专项目录内，不使用共享 bin/obj。
- 最终运行命令：`dotnet .hunt/full-mod-audit-136-20261205/construction-probe-bin/net8.0/ConstructionProbe.dll`，退出 0，`CONSTRUCTION: passed=29 failed=0`。终端输出保存为 `.hunt/full-mod-audit-136-20261205/construction-final.log`。本机只有 .NET 10.0.15，probe 使用 Major roll-forward 运行 net8.0 目标。
- 32 项等待队列在一个 ApplyPending 中只调用一次对象快照；33 项中前 32 项缺席时，最后一个实际存在的建筑能被轮转处理。24 个各含 32,768 个搜刮资源箱的施工基线由修复前单包 15,734,440 字节拆成 2 包，最终最大 payload 7,867,322 字节，小于 8 MiB 帧上限。
- 最终 SHA256：NetConstructionOrders.cs `17019AD6A99489D9DF7C6381484D985FE76E4E3F5CA75A98D7367CC786695942`；FullAuditConstructionRegressionTests.cs `11348E2E79F8BEF27C1D13DC2A394546B3148F97061ED90304F77C4F3C974DDA`；独立 probe DLL `2421F17AAC0BE38B4FFA442F2D7094223FBA20979C33FB890A7072D024A54E7C`。
- 这是完整源码在 Unity/Harmony stub 环境中的行为回归，尚未证明游戏内实际面板点击、真 Unity 状态机、副本间截图或运行时 Harmony 安装；这些由公共真实签名探针和最终原生游戏验收负责。专项未运行全项目回归，主会话集中执行。首轮检查时 RuntimeHarness 尚未登记本组，主会话后续已加入专项入口及全量入口（本次复核见 RuntimeHarness.cs 的两处 Run 调用）。

## 退款提交边界补审

- 主会话指出首轮 `RefundPrefix` 在 ForceAddResource 实际写入之前就记录 Credited，仅在外层异常处理时扣减 UsedResources。这既会使写前异常丢失退款，也会让 added 监听者重入保存时同时保存“已到账容器”和“仍有全额 UsedResources”。首轮 29/29 不足以覆盖这两个契约。
- 重新核对已有语料：`ResourcesContainer.ForceAddResource` 先写 `_resources` 和 `_usedCapacity`，再依次调用 added/updated；`MainResourcesContainer` 在 base 返回后还会更新食物、肉、尸体保质期。两种原生 DeleteWork 都以 foreach 遍历 UsedResources，并在整个资源循环结束后清空。直接在逐项回调中改材料字典会破坏原生枚举，写入前预记又不代表提交。
- 本次改为整段原生取消的通知作用域：以事件原始签名收集实际 added/updated，阻止外部监听者在枚举期间重入；等完整原生调用结束，先提交 UsedResources（成功时原生已清空；中断时仅扣除确已触发 added 的资源）、恢复原有订阅，再按原事件顺序调用当前监听者。每个监听者单独隔离异常，added 对下一 updated 的订阅修改仍生效。生产 `RefundPrefix` 及其 Harmony hook 均已删除。
- 新用例先得到 `construction-refund-commit-red.log`：**30 通过、5 失败**。普通施工和追加改建在通知内分别序列化原生所使用的 UsedResources 字典与容器余额，恢复后再取消会重复退款；第一笔写前失败与第二笔写前失败分别丢失木材或金属；通知异常也把已经可提交的原生取消当成失败。另有两项 added/updated 订阅顺序特征用例在修复前已通过。
- 修复后 `construction-refund-commit-green.log` 与最终 `construction-refund-commit-final.log` 均为 **35/35**，退出 0。通知观察到两笔派生入库均完成、UsedResources 已清空及正确终结状态；恢复 JSON 快照后再取消仍只有木材 4、金属 3；两种写前失败均保留未付款并能精确重试。JSON 测试复用原生 ExtraAdaptationWorkSerializedInfo 对 UsedResources 直接序列化的契约，尚未执行游戏进程中的完整存档往返。
- 最终构建日志 `construction-refund-commit-build.log`：0 错误、22 警告。仍使用上文独立 ConstructionProbe 项目及输出路径。期间两次并行区域施工中间版本分别出现 `NetAreaWorks.cs:795` 变量重名和 `FullAuditAreaWorkRegressionTests.cs:513` 缺失 Contains 扩展编译错误；本专项未改这两个文件，对应作者更新后重新构建成功。
- 最新检查时间 `2026-12-06T11:19:48.1631263+08:00`。当前 SHA256：NetConstructionOrders.cs `91ECF9DAE916282ECC7843465E90779D6BCCE9EF4F44951F2FB928C529D9130D`；FullAuditConstructionRegressionTests.cs `9A757B914F29E26EF597AA99E957AEC0F4F789ECF64ED8EBBF7D815047B886D1`；独立 probe DLL `25C4CA70EA87442FBB00CC50F13AF7F5985931A7C3B9B8E70BA94497E79A48D1`。

## 镜像工人名册退休补审

- 根因确认：`NetWorkOrders.Apply` 直接写入原生 `_workers` 作为房主显示名册，并未调用居民 `WorkModule.AssignWork`。原生 `WorkBase.DeleteWork`（Ifz 语料 439-442）发出 OnDeleted 后调用 RemoveAllWorkers，后者虚拟分派到 `Work.RemoveWorker`（106-110），最终无条件调用居民 `WorkModule.UnassignWork(false)`；该调用会清除居民真正的 CurrentWork、资源调度器、取货目标并重新找家。因此，客机不能把镜像名册交给原生退工。`ConstructingState.Exit` 和 `BuildingExtraAdaptingState.Exit` 也会触发原生删除，不能只处理显式 CancelWork。
- 修复集中在 `PrepareMirrorRetirement`：客机缺席基线、实例替换、终结状态退出及受支持原生 DeleteWork 前，先清空镜像 `_workers: List<Character>`、`_workersWorking: HashSet<Character>` 和退款台账，然后保留原生删除/状态退出。不会调用居民解除分工；原生 DeleteWork 补丁仍按 Active、Guest 和实际 BuildWork/ExtraAdaptationWork 引用限定，房主、离线及其他工作不进入这条清理路径。
- 交接红测在当前候选重新得到 `construction-roster-recheck-red.log`：35 通过、3 失败。补审将工作中集合改为实际 HashSet，并给普通施工与追加改建各覆盖缺席、替换、终结三条退休路径；另有客机、房主、离线三项原生删除入口用例。替换测试原先复用同一进程的房主/客机 Record 引用，房主采样会就地改写客机 generation，未真正执行旧实例撤工；现对客机 Record 作独立快照，且断言旧实例 CancelWork 恰好一次及新实例确已生成。
- 生产修复前，修正端点隔离后的 `construction-roster-isolated-red.log` 为 **37 通过、7 失败**：两类施工的六条退休路径全部观察到错误解除分工，客机原生删除也错误解除；房主及离线删除两项原本已通过。生产修复后 `construction-roster-green.log` 为 **44/44**，退出 0，包含此前 35 项退款/施工回归、六项退休和三项角色门禁。
- 构建命令仍是 `dotnet build .hunt/full-mod-audit-136-20261205/ConstructionProbe.csproj --no-restore --nologo -v:q`，`construction-roster-build-green.log` 为退出 0、0 错误、22 个既有告警；运行 `dotnet .hunt/full-mod-audit-136-20261205/construction-probe-bin/net8.0/ConstructionProbe.dll`。沿用独立 construction bin/obj，没有修改公共 harness/build。未运行全项目回归、实际游戏加载或 Harmony 运行时安装；主会话负责集中集成验收。
- 实际检查时间 `2026-12-06T11:52:17.7823383+08:00`。本轮最终 SHA256：NetConstructionOrders.cs `E1181D20B3B3C8418848E01DBE5F4DB77CC9CB45D424BD52F98928C684EDA7E7`；FullAuditConstructionRegressionTests.cs `CC7E3955EDDC53F757A7D0F6F8A84DFAAD8585E3FDBE5984F65496CD0BE9639E`；ConstructionProbe.dll `C9DD0410689865E170FF82920E03361977BA74C329212C418B138E1C2CA8569E`。版本保持 1.3.6 / wire 7，没有提交、发布或部署。

## 维修存档加载的共享路径交接

静态追踪确认了需由共享加载/分工模块处理的独立问题，当前施工独占范围未修改该路径：

- `DeserializationOrderHandler.StartLoad` 先加载建筑与载具，再执行 `_workSerializer.LoadState()`。`WorkSerializer.Load`（114-119）先 `LoadWorkers` 创建全部居民，再 `LoadWorks` 逐项恢复任务；创建的健康居民经 WorkersController.AddWorker 登记进 WorkController 的可用工人集合。
- `BuildingsLoader` 对保存为 Repairing 的楼先调用 LoadAdaptedBuilding，恢复为已改建楼；真正的维修是在 `WorkSerializer.LoadRepairWork` 的 `StateMachine.ChangeTo`（916）创建。`RepairingState.InitRepairWork`（57-67）随即发 AssignWorkersSignal，此时全部居民已存在，而保存的指定名册尚未在 `LoadWorks`（139-147）恢复。
- 原生 `WorkController.AssignWorkers`（505-528）在 LoadingData=true 时仍执行 AssignWorker 循环；该标志只阻止后面的优先级调整。于是保存为空的维修可占用原先闲置居民；保存了特定居民的维修也可先被其他附近居民填满，使后续 AddWorker 因 MaxWorkers 已满而失败，加载器忽略返回值。`LoadRepairWork` 又在自动分工后调用 Restart 创建新 ResourcesDispatcher，原先被自动加入的工人若因重复 AddWorker 返回 false，也不会重新注册到新调度器。
- `NetPopulation.AssignWorkerPrefix` 和 AssignmentPrefix 由 `NetPatches.SessionActive` 启用；当前正常原生加载尚未开房时不构成保护。`GameplayPersistence.NativeLoadedPostfix` 在原生加载完成后才 `NetCoop.Load` 导入结构/居民归属。因此该问题会影响原生名册恢复，并可使多殖民地存档的维修临时占用外属居民。以上是当前源路径与原生语料确认的静态缺陷链，尚无游戏进程往返复现。
- 建议共享路径在“恢复保存的任务和居民关系”期间阻止临时自动分工，同时保留加载器显式恢复保存名册；应覆盖空维修、指定维修工人、先后加载的多个任务，以及自动分工后 Restart 的调度器注册。需由主会话或该文件所有者修复并完成原生加载集成验证，不能用本专项的 44/44 作为这个加载问题已解决的证据。
