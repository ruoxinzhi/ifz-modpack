# 1.3.5 对照实际安装游戏的代码审查

## 结论

这是 2026-11-29 修复前的基线审查，列出的 F1-F7/R1 已由 `FIX-1.3.5-2026-11-29.md` 逐项复核；本文保留作问题来源记录，不代表当前候选状态。
检查目标是同城、同一个房主权威世界、每人独立总部/库存/居民/生产、共享时间；没有修改既定需求。
本轮只纠正版本、记录版本规则并审查代码，没有改写下列游戏逻辑，也没有部署、提交、推送或更新线上服务。

## 版本、来源与范围

- 记录时间：2026-11-29 17:22:45 +08:00（Asia/Shanghai，实际终端取时）。
- mod 版本：`1.3.5`。前序擅自标为 `1.3.6` 的候选编号已纠正；以后同一候选不自动升号，正式版本逐级递增，不得跳号。
- Git 基线：`bda60cc`，工作树包含前序大量未提交修复；本次没有重置或覆盖这些修改。
- 原生依据：实际安装游戏 `0.26.11.21 10 BETA` 的 `Infection Free Zone_Data/Managed/Ifz.dll`。
- 原生 Ifz.dll SHA256：`42CEFA0649388AAADE602399123D2D33D1FB12FC184C4F91EE3CA5EBFB276720`。
- `binaries/managed` 中的 Ifz、MapOperator、Assembly-CSharp、Assembly-CSharp-firstpass、JutsuGamesConfig 共 5 个 DLL，与安装目录对应文件的 SHA256 全部相同。
- 原生依据使用项目现有 `decompiled/Ifz/` 语料及安装 DLL 成员校验；本任务生成的临时 review 语料已按用户要求删除。
- 优先对照当前工作树 diff，再追踪总部初始化、认领、招募、库存、生产、改造、原生小队操作、地图握手、时间和 Esc 接口。下列结论评估当前候选的真实行为，包含其依赖但尚未修复的前序链路，并非声称所有缺陷都是本轮引入。

## 已确认缺陷

### F1 [HIGH] 新总部没有独立居民初始化，招募仍从共用人口池取人

- **位置：** `modpack/src/NetRecruit.cs:330`；`modpack/src/NetPatches.cs:307`；`modpack/src/NetBasesPatches.cs:265`。
- **分类：** 缺陷，置信度高。
- **触发与问题：** 房主已有总部后，客人认领另一栋总部并在自己的兵营招募。mod 只登记建筑/钱包及成队后的归属，没有为客人建立独立居民池，也没有在原生取人前按建筑主人筛选。
- **原生证据：** `Controllers.HqController.decompiled.cs:315` 的 `_hqWasSet`/`_firstHqWasSet` 限制首次总部初始化；`Gameplay.Units.Player.Workers.WorkersController.decompiled.cs:93,158` 通过首次 HQ 信号创建初始居民。`Gameplay.Units.SquadCreatorController.decompiled.cs:139` 调用 `GetCharactersForSquad(structure)`，而 `Gameplay.Units.SquadsCreator.decompiled.cs:61,260` 不使用该建筑筛选人员，直接从注入的 `_workController.AvailableWorkers` 选择。
- **现有保护为何不足：** `RecruitAt` 的兵营归属检查只验证建筑；`OnSquadReady` 在原生已经取人、训练之后才绑定小队。`NetLabor` 的过滤只作用于 mod 的施工 corps，不作用于原生招募/居民派工。生产构造还会发送 `AssignWorkersSignal` 给同一个场景 WorkController。
- **影响：** 客人没有自己的开局居民；有可用房主居民时，招募会消耗共用池中的人，无人时则无法招募。独立人员和生产派工不成立。
- **修复方向：** 在房主权威侧建立居民的玩家归属、独立开局初始化及按归属取人/派工契约；必须在取人前执行，不能靠训练完成后改小队标签补救。回归覆盖客人招募前后双方居民数及生产派工，而非只断言小队 owner。

### F2 [HIGH] 私有仓库登记没有重定向原生建筑和生产物流的实际资源入口

- **位置：** `modpack/src/NetBuild.cs:374,401,429`；`modpack/src/NetBasesPatches.cs:369`。
- **分类：** 缺陷，置信度高。
- **触发与问题：** 客人的总部/仓库登记到自己的 StockroomsController 后，原生库存读取、补给或生产物流继续执行。当前 `InjectPurse` 只改 ConstructingState；`RebindProduction` 只改 ProductionWork 对象及其基类中直接类型为 StockroomsController 的字段。
- **原生证据：** `Gameplay.Rebuilding.Structure.decompiled.cs:213,487` 显示，仓库建筑的 `ResourcesContainer` 返回该 Structure 自己 `_stockroomsController.Container`，该字段由场景注入。`Gameplay.Production.ProductionWork.decompiled.cs:127` 在构造时另外创建持有原控制器的 `_resourcesDispatcher`；`Gameplay.GameResources.ResourcesDispatcherFloat.decompiled.cs:28,79` 保留并读取它自己的 `_stockroomsController`。
- **现有保护为何不足：** `StockroomPrefix` 仅改变仓库登记到哪个管理器；没有改 Structure 的资源入口，也没有改已创建的 dispatcher。`CompleteOwnedStructure` 返回成功不代表这些消费者已经切换到客人的库房。
- **影响：** 显示的独立钱包与原生建筑库存、补给、物流判断分离，仍会读到房主库存或因两个控制器的余额不一致而卡住生产。独立经济不能闭环。
- **修复方向：** 按建筑主人统一绑定 Structure、相关状态和原生生产/物流依赖，覆盖创建与完工时序。断言双方容器中的实际资源变化，以及原生 `ResourcesContainer` 和 dispatcher 的最终指向。

### F3 [HIGH] 原生进楼、攻击和跟随只做归属过滤，没有把命令交给房主

- **位置：** `modpack/src/NetOrders.cs:108,141,164`。
- **分类：** 缺陷，置信度高。
- **触发与问题：** 客人选择自己的小队后，右键进楼、攻击建筑/单位或跟随。新增 prefix 对这些方法只运行 `GuardSelectionPrefix`；实际发送网络命令的仍只有 `MoveSelectedTo(Vector3)`。
- **原生证据：** `Gameplay.Units.SquadsController.decompiled.cs:653,754,778,787` 中，FollowWithSelected、MoveSelected(Structure,Vector3)、AttackBuildingSelected 和 AttackGroupSelected 各自直接向 OrdersHandlers 发对应原生 Order，不经过 `MoveSelectedTo`。
- **现有保护为何不足：** 过滤别人小队不能使自己的操作到达权威世界。当前源码没有这些原生命令的通用 GiveOrder 转发；mod 菜单中的单独攻击命令也不在这条点击调用路径上。
- **影响：** 客机画面可以先发生本地动作，但房主世界没有执行相同意图，随后被权威状态纠正或持续分歧。仅移动地面这一条通路通过不能证明原生操作等价。
- **修复方向：** 在这些真实入口转发带稳定目标标识的语义命令，房主验证小队、目标和敌对关系后执行，并保留受权威结果纠正的本地预表现。按进楼/攻击/跟随分别验收，不能仅测试 Forward(move)。

### F4 [HIGH] 局部和追加改造绕开独立施工及完工接管链

- **位置：** `modpack/src/NetAdopt.cs:451`；`modpack/src/NetBuild.cs:429`。
- **分类：** 缺陷，置信度高。
- **触发与问题：** 客人通过当前允许的局部改造光标提交 PartialAdapt，或对建筑追加改造。`StartPartial` 改材质/目标值并调用 StartAdapt/StartExtraAdapt 后就报成功，没有像完整接管那样登记 Claim、隔离原生派工、跟进完工或进入 CompleteOwnedStructure。
- **原生证据：** `Gameplay.Rebuilding.StateMachine.States.ConstructingState.decompiled.cs:67` 创建 BuildWork 并向场景发 AssignWorkersSignal。追加改造走独立的 `Gameplay.Rebuilding.StateMachine.States.BuildingExtraAdaptingState.decompiled.cs:59`，使用该状态自己的 `_stockroomsController`，同样发送派工信号。
- **现有保护为何不足：** 新增 BindStructure 只登记名字。AttachPurse 的返回值在此被忽略，而且它只绑定 ConstructingState，不绑定 ExtraAdaptingState；局部调用也没有完整接管 `Claims.Add`/`IsolateFromHost` 的路径。`NetSync.Scan` 的控制器列表不含城市建筑，不能自动补上这条改造状态广播。
- **影响：** 客人的局部改造会借用场景共用工人；追加改造还会使用原来的状态钱包。完工后缺少本流程的资源重绑和可靠改造同步。
- **修复方向：** 让完整、局部、追加改造共用具有明确 owner、真实 work、资源依赖、完工及广播结果的生命周期；对各原生状态分别绑定。测试一次真实的“开工到完工”，并拒绝资源绑定失败。

### F5 [HIGH] 已加载同城但不同大小的世界会被当成同一张地图

- **位置：** `modpack/src/NetSession.cs:329,343`；`modpack/src/NetPatches.cs:1960,2783`。
- **分类：** 缺陷，置信度高。
- **触发与问题：** 客人已有地图，城市 tile 相同但 padding 不同，再加入房间。JoinRoom 传入非零指纹，而 MapFingerprint 在取得坐标后立即返回，只包含 Tx/Ty/Zoom。HandleWelcome 在这个分支不触发 OnCityInfo，不应用刚收到的地图大小，只比较上述指纹后激活。
- **原生证据：** `Commands.MenuConsoleCommandsHandler.decompiled.cs:66` 明确把 padding 和 expeditionSize 作为单独参数传给 ScenesManager.LoadGame；同一坐标不能证明世界范围一致。
- **现有保护为何不足：** Welcome 虽然追加了 padding/expeditionSize，但未参与已加载世界的相等判断。`OnHostCityOffered` 也按同城坐标提前返回；该情况中 `_offeredFingerprint` 仍为默认 0，WorldReady 条件不会补验实际世界。不同城市已加载时则在握手中直接拒绝，也不会走注释所称的自动切图。
- **影响：** 不同范围和建筑集合的两个世界进入 Active，客人仍可能看到错误地图；后续建筑稳定 ID、基地位置及单位同步建立在错误基线上。
- **修复方向：** 先协商并保留完整地图描述，再统一决定复用、加载或明确拒绝；WorldReady 必须验证生成后的世界范围。覆盖主菜单加入、同城不同大小及已加载异城三种路径。

### F6 [MEDIUM] 房主总部的局部比例和方向未写入基地表

- **位置：** `modpack/src/NetPatches.cs:2741`；`modpack/src/NetBases.cs:41`。
- **分类：** 缺陷，置信度高。
- **触发与问题：** 房主原生选择局部总部，或推荐城市选择较大总部，随后客人加入。RegisterHostBase 仅登记建筑 ID、owner、位置和对象，未读取实际 PartialBuildingHandler 和改造方向；新 Base 的 Partial 默认为 1，Horizontal 默认为 false。
- **原生证据：** `Controllers.HqController.decompiled.cs:225` 对大总部使用 Horizontal 和小于 1 的 partialValue；`Controllers.HqSetterController.decompiled.cs:224` 也按实际选择设置方向和比例。客机 `NetBasesPatches.BindMirror` 则依基地表中的默认几何调用 AdaptImmediately。
- **现有保护为何不足：** 客人认领路径会写 Partial/Horizontal，但房主注册走另一条路径。城市建筑也不在 SendBuildingBaseline 的普通 placeable 扫描中，后续没有完整几何状态覆盖它。
- **影响：** 房主的局部总部在客机上被创建为整栋、竖向改造，容量和表现不一致；这与同一个权威世界的要求冲突。
- **修复方向：** 注册房主总部时读取并广播原生实际几何；同一城市的大楼、Horizontal/Vertical、部分面积分别往返验证。

### F7 [MEDIUM] 选总部期间断线或离房未恢复原生雾效和标签层

- **位置：** `modpack/src/NetHeadquarters.cs:235`。
- **分类：** 缺陷，置信度高（原生状态恢复缺失；具体画面仍需实机验收）。
- **触发与问题：** 客机已进入原生总部选择，在确认完成前断线或离房。Reset 调用手动 CancelNative，恢复部分光标/时间/UI 并销毁开局雾对象，但遗漏进入该流程时改动的其他原生状态。
- **原生证据：** `Controllers.HqSetterController.decompiled.cs:115,118` 打开 LabelsGroup 并关闭 GameCamera.Active.VolumetricFogPosT；正常确认在 `:228,231` 恢复这两项。CancelNative 没有对应恢复。
- **现有保护为何不足：** 离房不会必然卸载当前游戏场景；销毁 `_startAntiFog` 也不会把 VolumetricFogPosT.enabled 设回 true，或恢复标签层状态。宿主 HqPicker 替身没有这些状态。
- **影响：** 退出联机后本地场景仍留在部分总部选择的显示状态，无法把会话清理视为完成。
- **修复方向：** 按真实原生副作用完成取消恢复，并在选择中断线/离房的原生场景验证雾效、层状态、键盘、光标与相机。

## 条件风险

### R1 [HIGH] 新旧 1.3.5 会通过握手，但新客机无法从旧房主得到总部选择前置状态

- **位置：** `modpack/src/NetSession.cs:20,256`；`modpack/src/NetPatches.cs:2432`；`modpack/src/NetHeadquarters.cs:88`。
- **分类：** 条件风险，置信度高；条件是房主与客机使用不同候选 DLL。
- **本机证据：** 游戏目录的 DLL 仍是旧 1.3.5，ProtoVersion 为 1，没有 NetHeadquarters 类型；对该 DLL 重新反编译的 `decompiled/review-installed-mod-1.3.5/IFZ.ModPack.NetCmd.decompiled.cs:444` 显示旧 EncRoster 不发送 Bases/Structures。当前候选同为 1.3.5、ProtoVersion 1，Hello 比较的版本内容相同，无法区分它们。
- **失败链：** 新客机连接旧房主通过握手，解码旧 Roster 后 HasBases=false，因此不会调用 RosterReceived；NetHeadquarters.Tick/BeginSelection 一直被 `_rosterSeen=false` 挡住。不是“没有连接成功”才能没有总部选择。
- **现有保护为何不足：** 发布说明要求同包只是操作约束，握手本身没有拒绝该组合。两端版本文字相同也不能证明包相同。
- **影响：** 下一次双方各用一份“1.3.5”测试时，可以连上房间但仍缺少总部流程，导致对修复状态和网络归因的误判。
- **修复方向：** 保持用户指定的 mod 1.3.5，通过明确协议能力/构建标识协商拒绝不支持的候选组合；测试前核对双方 SHA256。不能用擅自抬高 mod 版本号掩盖该问题。

## 本轮实际验证

1. `python modpack/tools/compat_check.py --game <实际游戏目录>`：COMPAT PASS，317 个已登记成员；基线仍标记为 `0.26.10.21 11 BETA`，本次未把“成员签名通过”改写成“全部行为兼容”。
2. `python modpack/tests/run_regression.py --harness-only`：进程退出 0，847 条 PASS 断言，HARNESS PASS，0 failures。输出：`modpack/tests/native-review-2026-11-29-harness.log`（忽略提交）。Unity/Harmony 和部分原生服务是替身，不能覆盖上述真实依赖链。
3. `python modpack/tools/compile.py`：105 个源文件编译成功，现存 11 条 warning；没有为审查清理无关 warning。
4. 对编译后 DLL 读取 ModPackInfo.Version：确认为 `1.3.5`，670,208 字节；SHA256 为 `ED53A054AB67C3DC5CDE31FE838434D21129ECB8712CE1915FEB9ECC72779213`。
5. 安装目录 DLL SHA256 仍为 `6659A2C77743433176007ABA1403184B90325B019E228463DAD6F244C10BD440`；本轮没有替换它。前序未完成部署留下的暂存 DLL 仍保留，不能当作安装成功。
6. `git diff --check -- modpack/src/ModPack.cs`：通过。全部报告和版本文件写完后另作文本读回核对。

本轮没有重跑完整 554 项汇总门禁/安装器测试，没有构建新的 ZIP，没有真实双机测试或游戏画面/点击命中测试。前序这些测试的历史记录不用于推翻上述静态因果证据。

## 尚未认定为已修复的项目

- Esc 入口：本次核对到最新游戏仍有 UI.EscMenuCanvas、MenuButton.AddClickListener 及相关字段，前序点击回调改动符合原生签名；按钮实际可见、布局和命中仍缺本轮游戏画面证据。
- 时间：核对到原生暂停/倍速入口及枚举映射，宿主测试通过；没有本轮双机运行证据，因此不宣称用户观察到的独立调速已经消失。
- BindMirror：原生 AdaptImmediately 在 force=false 且 CanAdapt=false 时无声返回；当前镜像调用后未验证 IsHq/完成状态。这一保护缺口已看到，但本轮未证明哪种正常同步时序一定把该状态交到此处，不单独计入确认缺陷数。
- 认领中间失败：ClaimBuilding 在完整资源绑定成功前登记 Alive，重试对已有 Alive 直接返回成功；需要针对原生绑定失败做定向故障验证，本轮未将未复现的触发条件当作实机失败。

## 从哪里继续

先修 F1/F2 的人员与资源真实依赖，再接通 F3/F4 的原生操作生命周期，并修 F5/F6 的世界身份与总部几何；同时处理 R1，确保双方同包。之后再构建同一个 1.3.5 候选、核验安装哈希，并用两台机器按既定需求验收。所有前序未提交代码、玩家配置和存档继续保留。

后续核对优先读取项目现有 `decompiled/`，不重复反编译。
