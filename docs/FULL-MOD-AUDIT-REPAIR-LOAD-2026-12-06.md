# 原生维修名册恢复审计与修复

## 范围与结论

本专项沿 `docs/FULL-MOD-AUDIT-CONSTRUCTION-2026-12-06.md` 的维修加载交接继续，独占修改 `NetPopulation.cs`、`GameplayPersistence.cs`，新增 `FullAuditRepairLoadRegressionTests.cs`。保留 main 上已有协作未提交内容；基线提交 `5cae287f7bdf2e16eb388861f94137c71b94a4f4`。版本保持 1.3.6 / wire 7，未提交、发布或部署。

指控成立，但“空维修抢人、指定工人被挤掉、Restart 后调度器漏登记”首先是原生加载顺序缺陷，不能归为本次 mod 新引入的原生故障。mod 的原有房间门禁不覆盖尚未开房的原生加载；结构和居民归属又在原生加载结束后导入，所以多所有者存档同样会暴露这条链。

## 原生机制与支持路径

- `DeserializationOrderHandler.StartLoad` 183-203 先恢复建筑与载具，再调用 `_workSerializer.LoadState()`。`BuildingsLoader` 108-109 对 Repairing 建筑先用 `LoadAdaptedBuilding` 恢复为已改建楼。
- `WorkSerializer.Load` 114-119 先创建所有居民，再恢复所有工作。`LoadWorks` 134-147 先调用 `GetWorkBase` 构造工作，然后逐个调用 `AddWorker` 恢复保存名单；返回 false 被忽略。保存为空的名单也是受支持的真实状态。
- `LoadRepairWork` 916 切到保存的维修状态，`RepairingState.InitRepairWork` 57-69 正常创建、激活、登记工作，并发出 `AssignWorkersSignal`。该信号并非加载器恢复名单的动作。原生定制维修也在 `BuildingCustomizationState` 77-89 发出相同的自动分工信号。
- `WorkController.AssignWorkers` 505-528 的自动挑人循环不检查 `SaveHandler.LoadingData`，只有后面的优先级调整受该标志保护。所有工人此前已经创建，最近的闲置工人因此会先被占用。
- `WorkBase.AddWorker` 348-368 拒绝重复人物和满员工作；`Work.AddWorker` 96-103 只在 base 成功后调用 `WorkModule.AssignWork`。后者 239-249 才把居民登记到当前资源调度器、分配资源，并发出实际分工事件。
- `LoadRepairWork` 931 的 `Restart(false)` 会经 `ConstructableWork.Restart` 189-205 创建新的 `ResourcesDispatcherFloat`。自动加入的人仍在工作名册中，后续重复 AddWorker 返回 false，因此不会登记进这个新调度器。这里能确认的是名册/调度器不一致，以及取货统计缺失；尚未在游戏进程中证明某种固定的维修停摆现象。
- 另一个受支持输入来自 `UI.InfoPanels.WorkersCountChanger` 388/408：玩家可以修改 `MaxWorkers`，该值由 `WorkSerializedInfo` 24/36 保存。原生加载直到 `LoadWorks` 150-153 才恢复上限，晚于 AddWorker。保存上限大于 draft 默认值时，指定名单可能先被容量拒绝；上限 setter 的 `OnMaxWorkerChange` 又可能引发新一轮自动分工。
- `GameplayPersistence.NativeLoadedPostfix` 最后才调用 `NetCoop.Load`。修复不把未知归属猜成房主，也不提前导入 sidecar 改变世界初始化顺序，而是先完整恢复原生保存的关系。

## 实现

- 持久化模块给 `WorkSerializer.Load(): Task` 安装前缀/后缀/finalizer，用 AsyncLocal 保存原生恢复作用域。原生 async 方法捕获自己的作用域，返回 Task 时立即恢复调用者；Task.Yield、异常、取消和乱序完成不会留下全局派工开关。世界重置通过 generation 使旧作用域失效。
- 持久化模块独立给 `WorkController.AssignWorker(WorkBase)` 安装 `NativeAutomaticAssignmentPrefix`，仅在该作用域内跳过自动选人，保留 RepairingState 状态切换、工作激活、原生 Restart、通知和加载器显式 AddWorker/AssignWork。不能只依赖 NetPopulation：`Multiplayer.Enabled=false` 会卸载人口模块，但持久化仍启用。
- `GetWorkBase` 后缀在原生创建及 Restart 完成后、指定名单恢复前，用原生 setter 恢复 WorkManagement=1 的保存容量；不复制原生构造过程，也不直接写工人列表或调度器集合。未知管理绑定、缺失 setter 和负容量明确抛错，不报告虚假的完整恢复。WorkManagement=0 保留原生 draft 容量。
- `NetPopulation` 在恢复期间允许加载器直接 AddWorker，并跳过未导入归属的优先级过滤；普通房主仍按所有者选择最近工人，普通客机仍不能本地派工。人口就绪状态要求持久化恢复钩子绑定成功。
- 作用域之外的单机自动分工保持原生行为。关闭整个 mod 会卸载本专项钩子；测试明确观察到原生空维修抢人及 Restart 后调度器为空的原始行为。

## 实际证据

运行于 2026-12-06，最终核对时间 `2026-12-06T12:09:59.1017995+08:00`。测试目标是当前协作工作树的完整源码与 Unity/Harmony stubs；测试中的原生链替身按上述语料保留顺序、容量拒绝、工作登记、Restart、AssignWork、资源登记和事件。不是实际游戏进程的完整存档往返。

- 初次红测纠正 fixture 缺少原生 GetId 接口后，`repair-load/red-final.log` 为 **9 通过、12 失败**。修复前失败覆盖空名单、指定名单、满员调度、保存容量、异步作用域、多人名单、缺失绑定及恢复往返。
- 首轮修复为 21/21；加入实际 sidecar 写入及 `NativeLoadedPostfix` 导入、嵌套、取消、乱序完成和世界重置后为 26/26。
- 复查发现关闭多人功能会卸载人口钩子的实际配置路径；新增用例后 `network-disabled-red.log` 为 **27 通过、2 失败**。持久化独立安装自动分工门禁后，`final.log` 为 **29/29**，进程退出 0。
- `adjacent-final.log` 为 **233/233**，进程退出 0；包含本专项 29 项，以及 Population、NativeBuildPersistence、NativeAdoptPersistence、CoopNativeSave、GameplayLedgerPersistence 和 FullAuditNativeTaskIntegration 六组已有回归。未代替主会话的最终全项目回归。
- `signatures-final.log` 验证真实 `binaries/managed/Ifz.dll` 的 **7/7** 项元数据契约，退出 0：Load 的 Task 返回、GetWorkBase 参数与 WorkBase 返回、容量 setter、保存容量 int 属性、管理模式绑定、自动 AssignWorker 和显式 AddWorker。真实 Ifz.dll SHA256 为 `42CEFA0649388AAADE602399123D2D33D1FB12FC184C4F91EE3CA5EBFB276720`。
- `build-final.log` 为 **0 错误、22 个已有警告**。`git diff --check` 在两个生产文件上退出 0；只提示 NetPopulation 未来由 Git 写入时将规范为 CRLF。

重演命令：

```powershell
dotnet build .hunt/full-mod-audit-136-20261205/repair-load/RepairLoadProbe.csproj --no-restore --nologo -v:q
dotnet .hunt/full-mod-audit-136-20261205/repair-load/bin/net8.0/RepairLoadProbe.dll
dotnet .hunt/full-mod-audit-136-20261205/repair-load/bin/net8.0/RepairLoadProbe.dll --adjacent
dotnet run --project .hunt/full-mod-audit-136-20261205/repair-load/signatures/RepairLoadSignatures.csproj --no-launch-profile -- .
```

所有构建中间件与输出均在独立的 `repair-load/obj`、`repair-load/bin` 和签名项目自己的 obj/bin 内，不使用共享 modpack/tests 的 bin/obj；运行 net8.0 目标使用 Major roll-forward。临时 sidecar 测试目录由各用例创建并在 finally 删除，没有清理用户原件或公共产物。

最终 SHA256：

| 文件 | SHA256 |
| --- | --- |
| NetPopulation.cs | `36C906778D349A09D4696291CEBB36E7B8319C24A0375B7CCF0727419CDF1BC0` |
| GameplayPersistence.cs | `472136454CC272C08BBCB53834A3367945C621D2164E23137DF4EAD397F4E103` |
| FullAuditRepairLoadRegressionTests.cs | `907140BD1303A4AAD971197E86BD912F096D5B3F7D3CC49FF573168ADE9B6770` |
| RepairLoadProbe.dll | `167F5F822659C672E18509372D4E94CBEF38955380F612504BB028D6C4B2E23E` |

## 公共接线与剩余验收

本专项未修改 RuntimeHarness、NetPatches 或 NetCoop。主会话需在 RuntimeHarness 的专项/全量入口登记 `FullAuditRepairLoadRegressionTests.Run(Check)`；现有施工/载具两组附近分别是 1027/1039 与 8016/8018 行。生产接线已由既有 GameplayPersistence.Apply 和 NetPopulation.Install 自行安装，无新增网络消息。

最终游戏验收仍需：原生空/指定/满员维修的真实保存加载，修改过上限的维修，多殖民地指定名单及随后开房/晚加入，禁用多人配置，客机接收房主维修名册。真实 Unity/Harmony 安装、维修取货动画和设备性能未由本专项证明。
