# 原生 Harmony 装钩专项审计（1.3.6）

## 结论

已修复一个真实启动阻断：NetConstructionOrders.Install 直接向 Harmony 注册抽象的 Structure.DropResources()。修复改为注册两个有体实现 PlaceableStructure.DropResources() 与 Building.DropResources()，继续使用原来的客机模拟门禁。有效红绿回归为旧代码 44/48、新代码 48/48；新增的 4 项安装检查均能检测旧缺陷。

随后对全部 122 个生产源文件对应的 Harmony 装钩入口进行了只读检查。在仓库与 canonical 正式安装的两套 managed 目录上，普通菜单入口和菜单备用入口合并后，各覆盖 **49 个装钩类、149/149 个静态 Patch 调用点、253 个唯一目标签名**，未发现第二个可确认的抽象目标、接口目标、无方法体目标、未闭合泛型目标，或所检查的补丁参数形状错误。

“调用点”按生产方法和 IL 偏移去重；“目标”按声明类型、名称和参数签名去重；一次“选择记录”对应安装器一次向 Harmony.Patch 提交目标的动作。每种菜单分支每次运行各记录 303 次选择，同一目标可能重复出现。

本专项没有修改其余生产源码、共享 RuntimeHarness、正式原生探针、scope、inventory 或 root 报告，没有启动游戏、操作玩家存档、提交或部署。

## 输入与来源纠正

| 输入 | SHA256 | 用途 |
|---|---|---|
| binaries/managed/Ifz.dll | 42CEFA0649388AAADE602399123D2D33D1FB12FC184C4F91EE3CA5EBFB276720 | 仓库编译引用及语料基线 |
| D:/SteamLibrary/steamapps/common/Infection Free Zone/Infection Free Zone_Data/Managed/Ifz.dll | 2A8ED95F452D2E391DA975FCD08E4FF61B70A8CDB368F9CFB643EBE062626345 | canonical 正式安装的第二输入 |
| 初期 D:/IFZ-Audit-136-20261206/Infection Free Zone_Data/Managed/Ifz.dll | E3212041C851E4E5076485A26AAFC95694692CDDA7B7364AD6CD06458172ECCB | 历史故障发现；由仓库 DLL 改写存档路径而来 |
| 主线纠正输入后重新生成的同路径隔离 DLL | BB3E0B9456699399B3F1B5C6931D3F8878D7657C18D59C66B5771419970ACD2C | 文件哈希于 2026-12-06T20:28:52+08:00 复核；实际启动验收由主线记录 |
| 全入口审计使用的未插桩候选 | 3CA131ED6017DC66A27CB65FE6603B1C78F0E00BD84FD0BF2A472645D074A066 | 122 个生产源文件完整编译后，供选择探针复制和插桩 |

canonical 路径与完整哈希已于 **2026-12-06T20:07:03+08:00** 核对。E321... 不是独立的新游戏版本证据；初期 Unity 启动使用了旧 DLL 与新资源的混合环境，只能用于发现错误，不能作为版本、UI 或完整运行兼容验收。主线随后已纠正 RedirectSaves 的输入，说明改从 canonical 原始 DLL 只重写两处存档路径，生成匹配资源的 BB3E... 隔离副本。本专项复核了新副本的文件哈希，未启动该副本；真实启动验收由主线记录。

本专项的完整第二轮审计直接读取 canonical managed 目录，不依赖上述隔离副本的来源。没有重复反编译游戏。

## 已修复缺陷与调用链

原始故障链为 ModPackRunner.Boot → ApplyAll → NetPatches.Apply → NetConstructionOrders.Install → Hook("Gameplay.Rebuilding.Structure", "DropResources", "SimulationPrefix") → Harmony.Patch → BadImageFormatException: Method has no body。

仓库与 canonical 元数据都表明 Structure.DropResources 为 abstract=true、virtual=true、body=false、RVA=0。旧候选 Install 在 IL_0084 开始准备该 Hook 的参数，与原始实机堆栈的调用偏移一致。

ConstructableWork 虽为抽象类，其 CancelWork、DeleteWork、Execute 均有方法体，不是该启动异常目标。修复后本模块的 13 个目标在仓库与 canonical 上均有体，两个 DropResources 实现均被覆盖。

原生状态链中，ConstructingState.Exit 在转入 Abandoned 或 Empty 时调用 DropResources，EmptyState.Enter 也调用它。修复保留两个具体实现上的 SimulationPrefix，没有跳过必要保护或吞掉异常。

## 检查方法

1. 清点整个 modpack/src/*.cs 的 Harmony 创建、Patch、PatchAll、属性式声明和目标解析入口；从完整编译产物继续枚举全部直接 Harmony.Patch 调用点，包含私有帮助函数、构造函数枚举及泛型前缀闭合路径。不是只审查 diff。
2. 仅在自有证据目录复制候选 DLL，将复制品的 Harmony.Patch 替换为记录器、UnpatchAll 替换为空操作。没有对真实游戏方法安装 detour，没有执行被选原生方法或补丁回调。
3. 安装器执行生产代码原有的类型、成员、重载及构造函数选择逻辑，分别从两套真实 managed 目录解析类型。NetNative、NetCombat 先执行 Bind，两套输入上均返回 true；NetHorde 分别覆盖客机和房主路径。
4. 为禁止控制台探针进入 Unity 场景、存档路径或容器操作，复制品的 GameBridge.Resolve/ResolveType 返回 null，Day/Hour/Now 使用固定值，GameplayPersistence.CacheRoots 为空，日志输出到控制台，LayerMask.NameToLayer 使用固定层值。这些替换不改变反射读取的原生成员和签名。
5. 菜单备用分支只在第二个复制品中把 MenuInject.Bind 对可选字段 bugReportBtn 的查找键改成不存在的名字，模拟该可选字段缺失；保留生产条件分支、Awake 选择逻辑和真实目标元数据。

记录器检查目标不得为 abstract、接口声明、开放泛型或无体方法；补丁方法须为静态且泛型已闭合。检查 __instance、__result、__args、__originalMethod、__exception、__runOriginal、__state、字段注入、按名称及按索引注入参数，及 prefix/postfix/finalizer 返回类型约束。Transpiler 的目标、静态性、闭合状态和声明签名有记录，未在此运行其 IL 变换。

## 覆盖与结果

本组实际执行开始时间为 **2026-12-06T20:16:52+08:00**。全部 MSBuild 构建为隔离输出，使用 -t:Rebuild -p:UseSharedCompilation=false。

| 原生目录与菜单分支 | 静态调用点覆盖 | 选择记录数 | 唯一目标数 | 契约失败 |
|---|---:|---:|---:|---:|
| 仓库，普通 | 148/149 | 303 | 252 | 0 |
| 仓库，模拟可选字段缺失后的备用分支 | 148/149 | 303 | 252 | 0 |
| 仓库，两分支并集 | **149/149** | 606，未去重 | **253** | **0** |
| canonical，普通 | 148/149 | 303 | 252 | 0 |
| canonical，模拟可选字段缺失后的备用分支 | 148/149 | 303 | 252 | 0 |
| canonical，两分支并集 | **149/149** | 606，未去重 | **253** | **0** |

普通分支未命中的调用点是 MenuInject.Apply(bool)@00AC；备用分支未命中的是正常入口 @0061，两者互补。备用目标为真实 UI.EscMenu.MenuCanvas.Awake()，元数据为 abstract=false、interface=false、open=false、body=true；回调为静态 void AwakePostfix(object __instance)。

重点模块的每次普通分支运行结果：

| 安装器 | 选择记录数 | 核对点 |
|---|---:|---|
| NetAreaWorks.Install | 16 | CreateAreaWork 前后缀及 finalizer、显式接口 OnSpawned、DeleteWork 的 DeclaredOnly 选择、两个 Execute 泛型闭合、地图与世界模拟 |
| NetVehicleRepairs.Install | 13 | 车辆生命周期、维修前后缀、补给模拟门禁、VehicleRepairWork.Execute 泛型闭合 |
| NetWorkOrders.Install | 9 | 7 个 UI 操作、SetWork 后缀、GetTiredWorkersCount 后缀 |
| NetHorde.Install(false) | 6 | 小时生成、SpawnHorde、SpawnGroupFromAction.MoveNext、Swarm 转换及进攻、虚拟组转换 |
| NetHorde.Install(true) | 2 | SpawnSwarm 结果与实体化后的 Materialized 后缀 |
| NetConstructionOrders.Install | 13 | 取消、退款前清理、两个掉落实现、施工/搜刮模拟及材料显示 |

完整四次运行没有出现 AmbiguousMatchException 或其他安装器异常。生产代码的重载选择被真实执行，而不是由探针自建同名选择器替代。

## 两套原生输入的实际差异

两个分支并集的签名集合比较只有一组构造函数差异：仓库 Gameplay.Units.Workers.AggregatableWork 构造函数以 int maxWorkers 开头；canonical 对应构造函数增加首参 Gameplay.Rebuilding.Structure structure，随后仍为 maxWorkers、SignalBus、LawsController、WorkersConfig、StockroomsController、GameCustomize。

NetEconomy.Install 枚举所有含原生 StockroomsController 参数的 Work 构造函数；ConstructorPrefix 接收 object[] __args 并按对象/类型扫描，不依赖该首参位置。因此该变化在当前装钩契约中兼容，没有被误报为缺陷。其余被选签名一致，不代表两个游戏版本的全部行为或资源等价。

## 失败传播与边界

ModPackRunner.ApplyAll 直接调用 NetPatches.Apply，后者直接调用 NetHeadquarters、NetEconomy、NetPopulation、NetStructureOrders、NetWorkOrders、NetAreaWorks、NetVehicleRepairs、NetConstructionOrders、NetEnding 等安装器。新增三类任务与施工安装器的 Hook 选择/注册没有逐个吞异常的外围保护；必要装钩抛错会向上传播，阻断当次 ApplyAll/Boot，后面的菜单与 ready 汇总也不会完成。原施工故障已验证这条真实路径。

其他安装器各有整层或逐目标 catch、日志及返回失败路径，例如 NetHorde 客机安装失败撤销该层注册并返回 false，MenuInject 对菜单安装失败记录日志。此次未触发新的真实失败，因此没有增加全局 try/catch 或改变这些策略。

**结论限于被测候选、现有配置与两套目录上的目标选择及元数据契约。** 控制台探针未实际执行 Harmony 原生 detour/完整包装器生成、transpiler、场景资源、UI、玩法或网络会话。覆盖所有静态 Patch 调用点不等于验收所有配置组合和玩法行为。后续匹配 canonical 的 Unity 装载与正式全量门禁由主线验收；此前混合环境启动不充当这部分证据。

## 文件与重现

正式生产改动仅有施工掉落挂钩替换；新增测试为 modpack/tests/FullAuditNativeHookInstallationRegressionTests.cs。冻结哈希：

- NetConstructionOrders.cs：F4D9DD7319A459E1ED8EE0AD12C9345C7F7E8853BC78E194AFBDD4045A80A790。
- 新测试：EF7DCBABBED91293988E4AC9F6D4C38F7F55212F9A5B2368CAA2ED9AA0DDA769。

完整材料在 .hunt/full-mod-audit-136-20261205/native-hook-install/：

- REPORT.md：施工根因、有效红绿证据、历史输入来源纠正和编译说明。
- native-contract-canonical-green.log：修复后的 13 个施工目标对仓库与 canonical 的有体及全部 DropResources 实现覆盖。
- all-harmony-source-inventory.log：全生产源码装钩入口清单。
- all-install/Program.cs、AllNativeHookAudit.csproj：自有插桩记录器与独立项目。
- all-install/repository-audit.log、repository-fallback-audit.log、canonical-audit.log、canonical-fallback-audit.log：四次完整选择及参数记录。
- all-install/instrumented-*/visited-sites.txt、selected-targets.txt：可复算的调用点及签名集合。
- all-install/coverage-summary.json：并集统计、被测候选哈希及签名差异。
- all-install/probe-build.log、native-build.log：隔离构建。探针零警告/错误；生产编译零错误、6 条既有警告。

从仓库根目录运行，最后参数 menu-fallback 仅用于备用分支；去掉它运行普通分支。第二参数换成 binaries/managed 可检查仓库输入：

~~~powershell
& tools/dotnet-sdk/dotnet.exe build .hunt/full-mod-audit-136-20261205/native-hook-install/all-install/AllNativeHookAudit.csproj -t:Rebuild -c Release --nologo -p:UseSharedCompilation=false
& tools/dotnet-sdk/dotnet.exe .hunt/full-mod-audit-136-20261205/native-hook-install/all-install/bin/Release/net8.0/AllNativeHookAudit.dll . 'D:/SteamLibrary/steamapps/common/Infection Free Zone/Infection Free Zone_Data/Managed' .hunt/full-mod-audit-136-20261205/native-hook-install/all-install/native/IFZ.ModPack.dll .hunt/full-mod-audit-136-20261205/native-hook-install/all-install/replay-canonical-fallback menu-fallback
~~~

复制品含审计替换，不得安装到游戏。它与未插桩候选、正式源码及正式验收产物分开存放。
