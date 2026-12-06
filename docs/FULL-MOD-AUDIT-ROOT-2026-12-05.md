# 主会话跨模块审查记录

基线 `35db30d`，候选 `1.3.6`。本文件记录实际发现及证据，不代表全目标完成。

## R01 原生余额被旧影子账本覆盖，以及读取失败被存成零

- 触发：客机殖民地由普通 ledger 绑定原生仓库后，非初始五种资源被消耗到零；或保存时原生 GetResourceQuantity 抛出异常。
- 玩家表现：消耗完的资源读档后复活；仓库读取异常时保存并恢复虚构零余额，造成进度损失。
- 调用链：原生保存入口 → GameplayPersistence.NativeSavePrefix → NetCoop.CaptureSaveSnapshot → NetTreasury.CapturePurses → Get / P.Ledger。
- 根因：CapturePurses 只收录 native 正余额，再用绑定前 ledger 补缺；而 Get 是面向容错显示的读取接口，吞错返回零。快照持久化错误复用了两种不具权威性的语义。
- 底层机制：原生 MainResourcesContainer 是绑定后的唯一余额来源；零值也是有效权威状态。ledger 不会跟随 native 消费更新。
- 修复：复用现有严格 SnapshotResources，保存完整零余额，原生读取失败向上抛出，finally 恢复调用者上下文。
- 红灯：`--room-audit-only` 旧实现失败 2 条：已消费罐头被保存成 37；原生读取失败未拒绝快照。
- 绿灯：同命令修复后全部通过（31 条检查，零失败）；测试项目仍有基线已知 10 条编译警告。完整门禁待最终候选。
- 关联缺陷：上层捕获快照失败后继续原生保存的错误传播，由玩法分线追查并修复，不能只在本层抛错就宣告存档链路闭环。

## 待继续核实的跨模块路径

- NetTrade：所有未知归属 NPC 一律视为敌对，需对照原生 affiliation 规则，核实友好商队可触发围困的路径。
- NetPact：联盟合并时战争闭包是否允许同一联盟内成员仍可互相攻击。
- AutoUpdate：禁用/重载时后台 worker 生命周期、替换脚本对特殊路径的处理、暂存失败与安装启动失败反馈。
- DownloadRetry：RemoveAll/重Apply 与已等待的异步重试之间是否引用清空后的 MethodInfo，是否跨代继续请求。
- Telemetry：声明的后台磁盘写入与实际 Flush 路径、禁用后重载契约、入队字段脱敏及失败保留。

## R02 更新器破坏含感叹号的安装路径

- 链路：下载暂存 DLL → ApplyScript → cmd delayed expansion → copy。脚本启用 delayed expansion 时，路径中的 `!` 被当作变量边界吞掉，与外部输入无关，普通合法 Windows 路径即可触发。
- 修复：脚本禁用 delayed expansion；重试计数使用独立脚本行上的 `%N%`。
- 证据：执行真实生成 CMD，五字节无害暂存文件，旧脚本 exit 2 且内容不符；修复后 exit 0、目标逐字相同且暂存删除。异步专项 3/3 通过（另两项覆盖 DownloadRetry 的卸载/重配代际）。

## R03 建造总结果补丁跳过后续原生门禁

- 完整根因见玩法报告 GP02。根本修复位于 `BuildPlacementGates.cs`，只改被明确允许的单个原生判断，不提升聚合验证结果。坡度、间距、碰撞、浅水、深水、内部、地图边界、墙端点各保留独立语义。
- 红灯：旧实现 5/6 失败；修复并扩展组合矩阵后 11/11 通过。
- 实际程序集证据：`NativeBuildGateProbe` 对当前 `binaries/managed/Ifz.dll` 六个方法运行生产 transpiler，6/6 通过；原始指令对象全部保留，插入数量分别 1/2/1/1/1/4。该探针证明 IL 兼容，不等同 Unity 内实际放置验收。
- 后续继续核对原生 NPC 施工、AreaStructure 道路检查与 Fisherman 特殊验证，不能因通用夹具通过而默认这些路径已覆盖。

## R04 部分改建在原生 Reset 后丢失目标

- 链路：客机拖动部分范围 → 原生 release/Reset/OnDeselected 清空 Building → 原 postfix 再读取目标 → 未发送改建命令。
- 修复：prefix 保存建筑、draft、位置、方向及几何，postfix 读取最终份额并发意图；完整点击、额外区域、取消和离线沿原生流程区分。
- 证据：旧实现 5 条失败；修复后部分范围专项 5/5 通过。独立 offline/cancel/extra-at-1 几何矩阵仍待补强。

## R05 公开恢复标识不能证明殖民地身份

- 链路：公开 Roster 含旧 Key → 新 TCP Hello 声明该 Key → 旧 registry 恢复离线 owner。标识公开后不具备身份鉴别能力，过滤 p0 或改显示不足以修复。
- 修复：每世界持久化 RSA-2048 私钥，签名绑定 world、room、nonce、公钥及 Hello 声明；证明完成前不分席、不 Welcome。Roster 不再带恢复 Key；旧 TCP 席位由房主原生界面明确交还，真实 Steam transport 身份可迁移尚未证明的旧 Steam 席位。私钥只存本地。
- 协议决策：mod 保持 1.3.6，wire protocol 改 7。本候选未发布；无 Diagnostic 绕过、无协议 6 静默兼容。
- 准入：满房允许有界认证后本人替换旧连接；新身份满房仍拒绝。Steam 回调即时预留有界 pending，无首包同样超时清理。
- 扩展缺陷：空的迁移 source 仍列为恢复对象；未限长名字放大公开名单；坏 challenge 在 key I/O 后才错误归因。新 4 条红灯已观察；修复后当前身份专项 50/50 通过，包括仅隐藏明确标记且无资产的迁移 source，所有带基地（含倒塌）、人口、小队、建筑、账本、仓库、工地、车队的 source 保留。
- 后续已补双端Steam传输模型与旧epoch/片段/Bye/Dispose归属验证，专项17/17通过（steam-reconnect-green-17.log）。真实Steam跨网验收仍单列于覆盖矩阵。

## R06 非致命战斗快照在降级路径被写成零血

- 触发：Health.SetHp/Kill 可用但可选 SubtractHp 绑定不可用。Bind 明确允许该状态，因此属于受支持降级路径。
- 链路：NetCombat.ApplyTo 收到 Hp01=.37 → Damage(100-37) → `_subtractHp == null` → SetHp(0)，普通伤势变成死亡。
- 原生机制：Health.SetHp 接收绝对血量，SubtractHp 接收差值；fallback 必须使用权威目标血量。
- 红灯：生产 ApplyTo、真实 Character/Health 夹具，预期 37，实得 0；治疗与明确死亡两条通过。
- 修复：Damage 接收目标血量，缺少 hit reaction 方法时 SetHp(targetHp)。战斗/交易专项实跑 9/9 通过，覆盖本项 3 条和 R07 的 6 条。

## R07 中立 NPC 围困并掠夺车队

- 原生事实：Enemy.GroupsController.TryAddGroup 收录全部 Fraction != Player，包括中立移民和友好军方；不是敌人白名单。
- 链路：NetTrade.StartSiege/HostileNearby → OwnerOfSquad 为 null → 直接视敌对 → 45 秒后 Seize。原生关系变化也不解除围困。
- 红灯：Own/Neutral/Indifferent 三类均错误开围；敌对转中立后库存从 100 变 70；缺失 native identity 也开围。合计该域 5 条失败，敌对正常开围通过。
- 修复：玩家按正式外交关系判定；非玩家通过 NetHost 的实际 handle 查活群组，读取原生 AffiliationProvider.Get(Fraction.Player)，只有 Hostile 允许开围与维持围困。无法解析不授予掠夺权。战斗/交易专项 9/9 通过。

## 本轮整合状态与真实失败记录

- GP01 保存捕获失败保护 6 条新增检查已绿，完整功能保存专项通过。
- GP03–GP09 新增 18 条检查已绿，涵盖老存档保护期、同局重挂、地雷关系、真实商人库存、温室消费者上下文、天气关闭的节气采样、诱饵永久目标撤销；见玩法报告。
- 下载重试代际 2/2、网络底层 20/20、UI 生命周期 11/11 曾在本批次通过，最终候选需集中复验。
- 中间完整 harness 运行记录 `.hunt/full-mod-audit-136-20261205/harness-integration-01.log`：39 失败。已定位并修订认证升级后无 world/room 的测试主机、旧公开 Key 预期、Native purse 缺枚举/读取方法、relay 不完整握手等夹具；尚未重新取得全量绿灯，不能抹除旧结果。
- 殖民地玩法隔离基础：重构后首次执行暴露单机 host owner=null，已修为既有 p0 约定；后一次 11 项中 9 通过、供暖 2 失败正在辨明配置夹具与语义。桥接 8 项中 5 失败，缺真正 guest 状态/原生决策链；两条多殖民地与旧保存迁移已通过。
- 遥测最新 8 项中 4 失败：失败本地写不补写、相关成功不重复检查因文件缺失失败、local-only 截批、Boot 不更新配置。首版 namedpipe 3 条为绿，不能证明慢盘；正在改用已实测可阻塞 File.AppendAllText 的 NTFS oplock。

## R08 停用后的更新任务继续发布结果和暂存文件

- 链路：原生更新按钮或主菜单延迟检查 → StartCheck/StartDownload 启动线程 → Disable/配置重载只改布尔值 → 迟到的 HTTP 响应继续覆盖静态字段、写正式 staged，甚至启动安装器。DownloadWorker 还在后台读取依赖 Unity Application.dataPath 的 ConfigDirectory。
- 原因：后台任务没有捕获配置和生命周期；下载、正式暂存与安装启动没有提交边界。原生决策回调同样没有代际归属。
- 红测：实际本机 TCP CONNECT + TLS 端点将检查/下载响应停在网络边界，再停用或重载，旧实现四条均失败（检查 state=1，下载 state=4 且 staged=True）；脚本缺失单项也因吞错而失败。仅网络响应由本机夹具提供，生产线程和生产下载流程完整执行，不访问公网。
- 修复：主线程捕获 generation/repo/asset/path 的任务快照；旧代结果不发布，响应、分段读取、暂存提交均验证代际。临时文件归每个代际，验证通过后在生命周期锁内提交并启动安装器；只有 Process.Start 成功才发布 ready。停用/配置变更清理旧更新决定，已经成功启动的安装器仍保留自己的包。
- 复验：异步专项 8/8 通过，证据 update-worker-red.log → update-worker-green.log；原下载重试和真实 CMD 特殊路径用例均仍通过。

## 后续整合证据（保留上文中间失败记录）

- Steam 重连专项 17/17 通过，新增队列溢出用例先观察 mapped=True/nativeCloses=0，修复后 mapped=False/nativeCloses=1。两种本地身份拒绝不再触发网络恢复。证据 steam-reconnect-red-17.log / steam-reconnect-green-17.log。
- 原生招募字段专项先 2 失败，修复后 6/6 通过，训练实入队且原生消耗居民/武器/装备；拒绝分支验证进入正确阶段。证据 recruit-native-red.log / recruit-native-green.log。
- 遥测持久化 17/17 通过；三个真实重启子进程完成本地失败、远端确认、恢复补写。两份积压同值记录按一对一匹配恢复，本地 3 份、远端 2 份。证据 telemetry-restart-red-17.log / telemetry-restart-green-17.log。
- integration02 的 3 项失败中，两项身份失败分类已专项通过；派系恢复项实际已生成 faction_p0_Workers_3，是旧 fixture 仍期待不含 owner 的 ID。已仅更新该预期，未改恢复生产行为；完整整合绿灯仍待最终候选。
- owner 玩法 13/13、guest bridge 11/11 已实测通过；之前供暖两条差异来自 fixture 期望 .5 却使用默认 MinEfficiencyFactor=.7，已明确 fixture 配置而未改变生产阈值。
- 当前新确认项继续：客机劳工原生入口没有权威命令/状态桥；遥测上传 ack 绕过同名错误限流；通用日志同步写盘仍待慢盘测试。交付工具分线也在修复已取得失败证据的缺陷，均不能登记为全目标完成。

## 主会话覆盖进度

已阅读并追踪：NetTrade、NetTreasury、NetEconomy、NetPact、NetChat、NetRegions、NetObjective、NetMilestone、NetEnding、NetEvents、NetPvp、NetMirror、AutoUpdate、DownloadRetry、EmbeddedResources。

待深查的主会话/后续分线：NetCoop、NetCmd、NetPatches、NetBuild、NetAdopt、NetStructureOrders、NetOrders、NetRecruit、NetPopulation、NetGroups、NetUnits、NetHorde、NetCombat、NetNative、NetCatalogue、NetBases、NetBasesPatches、NetAdmin、NetDiag、NetSelfTest、NetView、GameBridge、VersionGuard、Telemetry、配置与Python交付/运维测试。每项继续追实际跨模块契约，不能把已阅读自动记作已验收。

## R09 普通建筑占领被播报成总部失守

- 实际链路：NetWar.TickControlledStructures成功交接普通建筑 → 无类型OnCapture → NetPatches固定发Capture事件及总部丢失/重新认领提示 → NetEvents.Line在全部客机同样显示总部。不是单纯一处中文写错，是事件契约丢失了目标类型。
- 红证据：生产Apply安装回调，真实围攻推进与交接后，普通建筑本机提示/客机wire roundtrip两条失败；总部正确分支保留通过。capture-feedback-red.log，18项中2失败。
- 修复：回调明确CaptureTarget，总部与普通建筑分别发类型事件；本机提示按类型，只有实际失去最后总部才提示重新认领；不显示内部结构Key。
- 绿证据：capture-feedback-green.log，18/18，包括原有围攻、守军、原生转移拒绝和三条反馈检查。

## R10 一般日志同步磁盘写阻塞游戏线程

- 原Write持Gate进行AppendAllText；同文件真实NTFS oplock下，主线程日志、缓存路径读取和Shutdown分别阻塞691/654/656ms。
- 修复：1024条有界磁盘队列、单后台串行writer；捕获每条路径、同路径合并追加，Unity/遥测sink仍只在主线程。Shutdown最多Join250ms，停止Unity后仍允许末尾诊断写盘。
- 证据：logger-storage-red.log → logger-storage-green.log，3/3，阻塞释放后标记完整；BackgroundUnitySafety读取改为FileShare.ReadWrite|Delete，以允许真实后台writer继续追加，不删除内容断言。

## 后续整合与仍在进行的工作

- harness-integration-03在BackgroundUnitySafety.LoggerLifetime遭遇测试读取文件共享冲突终止；未记为产品线程失败。修正读取方式后integration-04完整运行，HARNESS PASS/0 failures；新增建造20/20、占领反馈18/18及遥测26/26都在该构建内。
- 遥测强杀和上传积压恢复详情见TELEMETRY报告；所有正常/轮转恢复保留本地1份、远端1份，合法旧同值事件保留出现次数。
- 继续新增规模与原生失败链审查：240tile同时读取与销毁渲染引用已红绿验证4项；进一步取消/损坏恢复测试待统一重建。接管/总部新10项已观察全部失败，正在修复，不将integration-04当作新候选验收。
- 当前实际plugin编译integration-02通过，119源文件，1017344字节；此为中间兼容证据，后续生产变化仍须重建。

## 2026-12-06 继续：原生副作用和实体身份

- 共享候选强制 Rebuild：12 warning、0 error。性能专项 12/12，新增 6 条先失败后通过，完整根因与真实原生 IL 核对见 UI-PERF 报告第三轮。
- 原生劳工专项共享实跑 **28/28**，覆盖 36,000 人名册三帧传输、大批状态容量拒绝原子性、删除/延迟包/重建和生成器 128 项切片与取消；日志 `work-orders-integration-root.log`。基线发送队列背压仍由分线继续修复，该 28 项不代表网络发送链已验收。
- 总部/接管专项共享实跑 **22 项 21 pass、1 fail**；未完项为儿童在原生 AddCitizen 提前归属后未补住所，日志 `adoption-recovery-integration-root-22.log`。原生 AdaptImmediately 中途失败的事务边界仍在深查。
- 新增实体报告与生产链测试，主会话实跑 **7 项全部预期失败**：非玩家个人身份缺失、伤害无法命中随机本地角色、成员减少误杀存活者、群组名单移除没有实体退休、退休后保留 handle、已销毁 Unity 缓存不重建。日志 `entity-lifecycle-root-red.log`；详见 `FULL-MOD-AUDIT-ENTITIES-2026-12-06.md`。已分配独立分线修根因。
- 清单新鲜度专项 **18/18**，字段索引专项 **6/6**，均由主会话直接执行且 exit0。前者保护旧证据/DLL/测试/配置/素材/同大小同时间戳变更，后者保护原生字段真实归属和损坏/缺失输入。完整交付工具及最终稳定候选回归仍留待集成。
- 中间 plugin-integration-03 编译通过，真实 IL 探针同时验证建造、NPC农田、渔场、配给与性能边界。当前结果不是全目标完成，完整 22 域范围和终验门禁继续保留。

## 后续集成与新增边界

- `harness-integration-06.log` 2,431 PASS/0 FAIL；`harness-integration-07.log` 2,439 PASS/0 FAIL。前者包括实体生灭和原生副作用修复，后者增加改建权威边界。此后生产代码继续变化，保留它们作为历史候选证据。
- 改建最小面积浮点边界 37/37、游标精确整栋目标 7/7、奖励通知顺序与欠付结算 13/13 均已主会话复验，详见 ADOPTION-HQ、NATIVE-TASKS 和 REWARDS 专项记录。
- `plugin-integration-05.log` 实际 122 源文件、1,129,472 bytes、0 error；`native-build-performance-integration-05.log` 使用实际 Ifz DLL 检查建造/配给/移动及新追加改建/资源事件顺序，exit0。该候选早于公共任务接线与后续心跳修复。
- 新增公共原生任务接线红测 8/8 失败，修后 8/8 通过；施工分线另有 29 项通过，但退款通知重入保存的提交边界仍在独立复查，尚不算最终闭环。
- `harness-integration-08.log` 完整运行出现 4 项失败，全部集中于大厅心跳的预等待和依赖该前置的三项。初始等待 45,059ms 后仍未调用人数采样、未开始本地 HTTP；并非删去失败或增加超时取绿。

## R11 心跳短睡眠累计调度延迟

- 链路：StartHeartbeat → HeartbeatLoop 300 次 Thread.Sleep(100) → 人数采样 → HTTP。每次恢复线程所需的调度时间都会加在 30 秒之外；游戏/编译压力下累计延迟使名义心跳间隔显著变长，还产生每轮 300 次无业务唤醒。
- 保留真实 30 秒间隔，改为每代专属 ManualResetEvent 的一次可取消等待；StopHeartbeat 设置该代事件而不等待 HTTP，旧 worker 完成后在相同锁内释放事件，不操作后来一代事件。
- 同一 LobbyJourney 专项 `heartbeat-deadline-green.log` exit0：startup=True、startupMs=30012、requestMs=3、stopMs=0；旧线程完成、下一租约未误触、最终注销均通过。完整回归仍需后续稳定候选重新运行。

## R12 城市楼初始基线仍有全量原生读取峰值

- InitialStateStream 在首次 yield 前调用 CompletedSnapshot；BuildingBaselineStream 默认入口也同步描述全部城市楼。原生属性反射和归属登记发生在单次主线程生成步骤，后续消息分包不能摊开前面的成本。
- 两条真实生产生成器红测均读完 4,097 栋才返回首项，`city-pacing-red-02.log` 2 fail。改为 CompletedStream，先快照原生引用以免跨帧枚举失效，每 128 栋让步；原同步 API 仅用于仍需同步返回的既有消费者。
- `city-pacing-green.log` 全基线专项 exit0，新两条最大首次原生读取 128。尚未处理的其他一次性名单构建/群组归属/常规广播扫描继续审查，不能把此数字称为游戏 FPS 提升。

当前 HEAD 已有其他会话的文档整理提交 `5cae287`；本轮继续保留该提交和所有未提交修改。审计初始代码基线仍为 `35db30d`，不回退主线、不替换原始失败记录。

## R13 群组基线在单个大群组内仍然同步读取全部成员

- `NetGroups` 旧生成器只在消息之间分片，描述一个群组时仍一次读取所有成员身份；城市楼分片不能覆盖这段工作。原生名单还会在让步期间变化，不能跨帧保留活枚举器。
- 增加 `BaselineStream`，先捕获该群组的成员引用，每 128 次身份读取让步；群组引用去重使用引用 HashSet，避免每次追加线性查找。共享初始基线消费该生成器。
- `group-pacing-red.log` 记录旧实现缺少增量生产器；强制构建后的 `group-pacing-final-green.log` 完整基线专项 exit0。新增断言验证 2,001 人、每步最多 128 次身份读取、原生列表中途移除后仍完整发送本轮捕获的 2,001 个身份。首次绿色构建被区域夹具编译错误阻断的日志保留，未作为行为结果。

## R14 原生区域任务和载具的保存及断线公共入口漏接

- sidecar 已导出 AreaWorks/AreaWorld/VehicleOwners，但 `HasSaveState` 和 `RecoveryAssetOwners` 未计入这两类资产。只有载具或待恢复采集任务的世界会被判断无须 sidecar；仅剩这些资产的迁移来源身份也会被误当成无资产来源。
- `ResetRoomTransient` 未清两模块的 Pending/Motions 等传输态，断线后旧状态可留到下一连接激活、新基线开始之前再次应用。清理必须保留同一世界的 Owners、Jobs、任务 generation，真实换世界仍由原有 Reset 清空。
- 先新增公共边界回归，`task-lifecycle-red-02.log` 5 fail；生产入口接入两个模块现有 HasSaveState、资产收集、ResetTransport，`task-lifecycle-green.log` 16 项全部通过、exit0。其中同时验证同世界任务/归属保留和新世界清空，未用完整导出代替每帧的廉价判定。
- 区域、车辆专项已注册到 RuntimeHarness 独立入口和全量入口，后续当前候选完整回归须包含两者。车辆当前独立源码专项 44/44；区域最后修复和施工镜像退休仍继续验证，不能沿用前一版通过数。

## R15 原版总部失败回调在逐帧巡检前被 mod 吞掉

- 原生顺序：`StructureStateMachine.ChangeTo(Ruined)` → `HqController.OnStructureStateChanged` 更新可用总部 → `HqController.TryResetHq` 同步发 `OnNoHq` → `GameOverController.HandleHqFallen`。mod 在最后一个回调上用尚未刷新的 `NetBases.AliveCount` 拦截原生失败，后续逐帧 Watch 已来不及恢复结算。
- 第二个边界使延迟 watcher 也不可靠：`ExtendedMonoBehavior.OnDestroy` 继续执行 `Structure.Clear()`，清空 `StateMachine`，故 `IsRuined` 对已销毁 wrapper 返回 false。
- 修复前生产逻辑红测 5 项失败。Watch 现在在同步原生结算前刷新登记，并通过 `GameBridge.Alive` 判定销毁对象；恢复中结构的 null 引用不被误判死亡。
- 另以游戏席位 `p0` 复现旧状态摘要错误：固定查询迁移旧键 `host`，导致全失时显示“无基地”。摘要现在从毁坏日期判断失败记录；仅离房/搬迁而 FallenDay 为 -1 时仍显示无基地。
- `base-lifecycle-red.log` 为原实现 5 fail；共享候选强制 Rebuild 后 `integration-11-full-audit-base-lifecycle-only.log` 9/9 通过；相邻 `integration-11-functional-structure-only.log` 50/50。完整链、边界及证据位置见 `FULL-MOD-AUDIT-BASE-LIFECYCLE-2026-12-06.md`。实际游戏结果弹窗尚未在运行游戏里观察。

## R16 历史总部态势摘要按总部数重复线性查名/去重

- `BuildBoard → DistrictWords → NameOf → OfLocked` 对每个历史总部都线性扫描身份表，复杂度为总部数×身份数；辖区交易提示 `SeatsIn` 又对每个总部使用线性 `List.Contains` 去重。8 人在线上限没有限制历史身份与总部的总数。
- 5000 身份、5000 总部、四次态势刷新红测 628.014ms；四次交易提示 404.023ms。
- 修复后每次态势刷新使用一次 roster 快照和临时 owner 字典，交易伙伴以 HashSet 按首次出现顺序去重；不缓存跨刷新状态，改名和换房在下次刷新立即体现。最终隔离及相邻 UI 检查 336/336；整合 `integration-11-full-audit-district-ui-only.log` 12/12，历史身份 UI 20/20。测量是离线 .NET/真实 mod UI builder 逻辑，不代表 Unity FPS。详细记录见 `FULL-MOD-AUDIT-DISTRICT-UI-2026-12-06.md`。

## R17 热重载测试仍锁死旧版 Harmony 数字

- 维修恢复修复在正常 mod 持久化生命周期新增了 WorkSerializer.Load、GetWorkBase 和 WorkController.AssignWorker 三个必要补丁；其余现有 GameplayPersistence.Apply 读档前后钩子没有变化。
- `harness-integration-10.log` 中 6 条失败均含旧持久化钩子总数 10 的条件；热重载断言还将全部 `ifz.modpack.*` owner 的总集合固定为 2。禁用/重新启用时产品钩子清理正常，状态重置也正常，失败来自断言没有随受测契约更新。
- 测试现要求维修恢复绑定成功且至少包含相应安装边界，并将 60 次重载后的活动补丁身份集合与首次安装集合比较，不再把全 mod patch 数写死为两个。世界开始/结束的噪音与尸潮缓解行为断言保留。
- 最终共享 Rebuild `harness-integration-12-build.log` 为 0 错误、23 个既有警告；完整 `harness-integration-12.log` **2704 PASS / 0 FAIL**、退出 0。此前 `harness-integration-10.log` 的六项失败原样保留作为红证据。

## 本轮整合状态

- `integration-11` 统一接入人口规模13、历史玩家 UI20、维修加载29、总部生命周期9、历史总部态势12五个新专项入口；加既有结构50、区域56、载具44、施工44、公共任务生命周期16等相邻专项，均由各自有边界的运行日志记录。
- `harness-integration-12.log` 在这些接线后全量运行2704项、零失败。居民死亡可靠投递、每帧玩家小队归属扫描、尸潮协议/生命周期仍由隔离分线进行；该全量结果不涵盖后续分线源码的最终接入，稳定候选仍需再 Rebuild 和全量复验。

## R18 建筑归属查询随全部历史总部数成倍放大

- 实际广播/任务入口使用 NetCoop.OwnerOfStructure；其中先按 key 调用 NetBases.Find，再查普通建筑 owner。旧 Find 线性扫描所有历史总部，未认领的全城建筑也需扫到表尾。离线身份和旧总部按用户要求保留，8 人在线上限不限制这张历史表。
- 新专项先观察失败：4097 栋城市建筑、8 轮相同查询，500 条总部记录为 53.933ms，5000 条为 474.808ms，见 base-registry-scale-red.log。
- 修复在总部注册表维护 ordinal key 字典；Register、Import、Reset 同步维护，与原有列表引用相同对象；不改 Capture、Fallen、Abandon 以及同 owner 搬迁规则。
- base-registry-scale-green.log 7/7：相同输入为 5.039ms / 8.407ms；另覆盖原地刷新、他人不能覆盖 key、旧基地退休保留、毁坏记录、重复/冲突导入及世界重置。该计时是离线 .NET 查询时间，不作为 Unity FPS。后续整合17再过7/7，原总部生命周期9/9。

## 2026-12-06 后续统一接线

- 每帧小队归属专项16/16已在 integration-13 由主会话 fresh Rebuild 复验；详情见 SQUAD-OWNERSHIP-SCALE。原生成员变化和同数量换人事件在真实 Ifz.dll 验证通过。
- 居民死亡专项初版20/20共享通过，后补两项玩家中文提示红测；修复 PlainReason 后 integration-16 为22/22。死亡先于迟到人物定义、实体 alias 不符、32768/32769 边界、签名准入和 WorldReady 再检查均有断言。详见 COMBAT-DEATH-DELIVERY。
- integration14 的10条聊天/握手失败与 NetRegression600 崩溃已追到共同前置：旧 CitizensController 夹具缺少原生 RemoveCitizen(Character)，部分 Wire 测试绕过 Apply 绑定。补齐真实方法形状，并为这些测试显式准备原生世界，没有移除或放宽 AdmissionCheck；integration15 完整运行只剩两条有意新增的中文提示红测。实际原生 RemoveCitizen 签名、AddCitizen 的事件订阅及 DestroyCharacter 通知早于 Destroy 的顺序，在 native-integration-16.log 通过。
- 强制共享 Rebuild `harness-integration-17-build.log` 0 error /22 warnings；完整 `harness-integration-17.log` 2798 PASS /0 FAIL、exit0。新接入劳工/类型25、战争外交18、尸潮契约6、总部索引7及死亡22均包含在内；此前尸潮28口径含相邻既有专项，不能记为共享入口的28项新断言。
- 尸潮后续四个深层缺口、建筑占领后的旧劳工清退正在分线继续，尚未被上述整合候选覆盖；不把历史全量绿灯作为最新源码验收。
- 原生任务镜像退休：NetWorkOrders.ClearReplicaWorkers 在 NetStructureOrders 删除维修和 fallback 完工前清理显示名单，避免原生 RemoveWorker → WorkModule.UnassignWork 错误解绑角色当前任务。structure-roster-red.log 曾2fail、unassign=1，修后 functional structure50/50。
- 普通结构基线所有权过滤改为从引用快照分片，每128候选让步，避免在首 yield 前读取4097栋归属；structure-ownership-pacing-red.log 与后续完整基线27/27记录该边界。

## 真实游戏验收准备

以下为早期准备记录，后续实际结果见下一节；不再代表当前启动状态。

已在 `D:/IFZ-Audit-136-20261206` 建立独立约6.3GB游戏副本，正式 Steam 安装未替换。临时辅助程序仅在该精确副本路径启用，将 SaveHandler 两个存档路径导向副本 AuditUserData，并检查实际路径；隔离失败即退出，不继续操作用户存档。脚本和辅助源位于 .hunt/full-mod-audit-136-20261205/native-ui-runtime。副本关闭 mod 自动更新、遥测上传和大厅登记。2026-12-06T18:52:59.935800+08:00 staged DLL SHA256 为 `3E56AC41649C890A695055B3B61E0E96AFC231C46840C6BC2CEB8F91D8FD1FED`。首次 Computer Use 启动未返回游戏窗口，尚无副本启动日志或 SAVE_ISOLATION_PASS；不能登记实机通过。后续改用带独立日志的启动进程17644，当前正核对实际结果。

## R19 尸潮事件、散群与重连公共链路

- 原生事件不经过 SwarmSpawner 的普通尸潮生成入口；已排队事件协程还可越过入房时点继续生成。新增事件入口与协程推进守卫；房主保持原生逻辑，客机与保留的断线世界抑制自主生成。
- 散落虚拟组使用现有 Wave 信封的保留ID库存，不伪造Swarm；散落实体组仍走 Groups。虚拟成员增长经原生工厂与Add补足，减少经Health.Kill，失败保留可继续恢复的原组。
- NetPatches正式接入库存广播/入房基线、Wave/Groups分流、BeginBaseline/CompleteBaseline、逐帧ApplyPending及明确角色的ResetRoomTransient。保留同场景镜像与实体别名，完整基线后退休已消失对象；房主重置不能杀权威对象。
- 分线末尾新增红测已收取：final-boundary-red.log 73项中2fail。root修正散群错误累加尸潮波数、实体退休失败后过早删除跟踪；原生夹具同时补齐Bind实际同时解析的两处Characters属性。共享integration-19为26/26。
- 新增正式会话回调与完整基线4项。隔离单变量删除公共接线后，root-wiring-mutant-red-v2.log准确出现4项FAIL：错误创建Swarm、断线误杀、基线结束不退休、缺少库存消息；初次脚本路径少了net8.0目录导致启动失败的日志保留，不计行为红测。
- integration-20-horde-journey.log为30/30；随后继续查出队列公平性问题，见R20。原生签名和IL15项已由分线检查；Unity实际装钩及可见画面仍在继续。

## R20 尸潮待恢复队列始终重试头8项

- 原实现每次从PendingWaves及退休字典取前8项，前8个原生操作持续拒绝时，第9个以后即使已可恢复也永远不被调用。它影响单次退休包后持续残留的感染者以及迟到模型/原生工厂恢复。
- integration-21-horde-pending-red.log：两条真实生产边界测试均fail，第9个对象仍存活；其余30项pass。
- 改为各类别独立轮转索引，每类别每次最多8项原生处理，空表和真实世界/房主重置清索引；保留快照后执行，避免原生回调改变字典时破坏枚举。
- integration-22-horde-pending-green.log为32/32，包含上述2条、原生生命周期20条、正式会话接线4条、减员契约6条；强制Rebuild 0error/22warning。候选NetHorde SHA256 `44C4D252D0189164E1F8C73B193F8186E98048B00BE24F1CA77FF6998480DBC0`。

## R21 建筑占领劳工事务集成

- NetBases.Capture与NetCoop.TransferControlledStructure将归属、Revision和Dirty提交移进Treasury四参数回调。原生WorkModule解除任务会立即触发重新找工作，因此必须在该通知之前提交真实新属主。
- 聚合父工作通知中途抛错的父指针残留由NetEconomy根因修复；p3真实钱包和任意嵌套成功累计断言确认转移锁有实际检测力。正常新主人已有劳工保留，旧主和盟友劳工退出，居民归属保持。
- root共享integration-22-capture-workforce.log 30/30，包含无法完成原生解绑时明确抛出已提交错误，而非返回false假称保留旧主。相邻及真实DLL 13项证据见CAPTURE-WORKFORCE报告。
- 分线完整运行暴露更新器感叹号路径进程超时及临时目录占用，已单独分线追查；未将该完整运行计为通过。

## 实际Unity启动与新增装钩缺陷

- 2026-12-06T19:29:30.7778604+08:00，隔离副本实际记录SAVE_ISOLATION_PASS，根为D:/IFZ-Audit-136-20261206/AuditUserData/Saves；正式安装和用户原存档未替换。加载候选SHA256 `A6DF6590D319C5E73D6C67B2A17D1F0C2869C464BC4EF5822F196BBB9C4BA221`。
- Unity日志实报BadImageFormatException: Method has no body，在NetConstructionOrders.Install→Hook中断联机Apply。Cecil及原生语料确认精确目标Structure.DropResources为abstract、无体、RVA0，而PlaceableStructure与Building两个override有真实体。正按两个具体实现修复，不删除掉落隔离保护。
- 原生body验证早前只核方法签名，未验证可装钩性；此缺口同步补测试。Windows截图连续两次分别超时和Direct3D转SoftwareBitmap超时，未产出可验收截图；已停止该副本进程19012并保留日志。后续使用实际Unity渲染采样辅助程序继续，不能把离线几何夹具算作真实截图。
- 回归工具build_harness现显式-t:Rebuild，防止历史增量构建复用旧源码。最终全量门禁仍须冻结当前所有分线后集中执行。

## R22 居民名单与战斗名单的重复展开

- 正式房主位置采样10Hz、伤害采样20Hz，原CachedRoster却每0.5秒把居民与全部战斗成员一并展开；只取居民位置也遍历敌人。原生Group.Characters直接返回成员列表，人数变化和成员交换有独立原生事件。
- 已将居民和战斗缓存拆开，用原生成员事件失效，仍按0.5秒发现新增/退休群组；缺少完整事件时保留原轮询。死亡终态、墓碑、镜像生成和伤害采样机制不变。
- unit-roster/red-run.log为9/14，green-run.log为14/14。1000居民+20000感染者下，冷居民名单的敌人成员访问20000降为0；120次稳定伤害轮询的重复访问240000降为0、当前线程分配95080B降为18280B。这些是离线生产逻辑测量，不代表Unity帧率。
- integration-24-unit-roster.log正式入口14/14；原生事件类型及发布契约见native-integration-24.log。另已追加高变动战斗下的复杂度审查，不能用稳定态结果覆盖连续减员场景。

## R23 更新器特殊路径与进程清理

- 真实更新启动器使用CALL时，包含脱字符或百分号变量形式的目录会经过二次shell解释；更换为/d /v:off /c apply-update.cmd，由WorkingDirectory传递目录。不是只改转义测试夹具。
- FullAuditAsyncLifecycleRegressionTests保持原10000ms上限、退出码、完整字节和暂存删除断言；清理先取自身ping子进程句柄，杀树后分别等待父子进程退出，消除已杀根进程但子进程仍占用目录的测试清理失败。
- 分线最终红样本9/11，准确检测混合特殊字符和独立百分号路径；最终候选专项累计53/53。共享integration-24-async.log退出0。根因与证据见FULL-MOD-AUDIT-UPDATER-FINAL-2026-12-06.md。最初单独!path超时未复现，不把新增已确认根因冒充该次超时的确切归因。

## R24 原生安装门禁及运行证据有效性

- NativeBuildGateProbe新增ConstructionHookContracts，读取实际编译产物Install的IL，检查9个直接目标、4个循环目标都有可执行方法体，并检查全部虚拟DropResources具体实现均受保护。native-integration-24-build.log为0错误/0警告，native-integration-24.log退出0。
- 共享harness-integration-23-build.log及24均强制Rebuild、关闭共享编译，0错误/22警告。integration-23结构刷新22项、施工安装4项、遥测持久化专项均退出0；遥测崩溃边界实际到达append/cleanup且恢复后本地和远端各一份。
- 实际审查发现旧隔离脚本曾从仓库Ifz.dll读取后重写整个游戏副本，形成旧程序集配新资源。该混合环境只保留为故障发现材料，不再支持版本兼容/UI验收结论。脚本现从canonical正式游戏原始Ifz.dll读取，仅重写两处SaveHandler路径；source SHA256为2A8ED95F452D2E391DA975FCD08E4FF61B70A8CDB368F9CFB643EBE062626345，副本为BB3E0B9456699399B3F1B5C6931D3F8878D7657C18D59C66B5771419970ACD2C。真实安装未改。
- 匹配版本的副本启动后，实际截图确认停在原版PublisherFollow推广页；MenuAwakeAt=0的超时不能推断联机UI失败。后续渲染测试使用测试专用原生GoToMenu路径进入菜单，不写发行商关注偏好，结果只证明运行呈现，不冒充鼠标点击或8人验收。
- 本轮还实测发现未知harness selector会悄悄跑完整套；现未识别参数返回2并明确报错。对应旧调用完整输出保留在unit-roster/baseline-fixture-red.log（2项失败来自直接注入旧CombatRosterCache的夹具）。改为原生形态群组来源后，integration-24-baseline-flow.log退出0，仍断言2001人全部发送且每步最多128次原生读取。

## R25 尸潮诊断与原生隐藏状态

- 旧可见性布尔值混合了无暴露样本、原生主动隐藏和真正缺少模型。原生 Group.Show 对车内、室内和虚拟据点交战成员保持隐藏；旧修复链把这些合法状态当作模型失败，旧自检又能在装钩缺失时因模型存在而报告健康。
- NetHorde.Diagnose 单次扫描返回健康/待观察/故障：缺装钩或客机仍自行生成明确失败；任何应暴露成员缺根节点或view失败；尚无样本及原生刻意隐藏进入待观察。NetDiag不把待观察算故障，也不再显示全部就绪。EnsureVisible遵守原生隐藏状态。
- horde-diagnostic/pending-red.log 35/42，visibility-red.log 42/46；其中旧fixture未建立hook状态和一条计数前置已明确修正，编译失败日志另存，不冒充行为红测。final-green-build.log 0错误/22警告，final-green.log 68/68、exit0。尚需与最终共享候选及Unity画面整合，不以stub证明实际画面。

## R26 客机命令权限与同步前操作

- 正式 Wire.OnCommand 原先只检查已握手和在线席位，未检查 WorldSynchronized；guest可在完整世界基线前创建外交状态。Tide、旧全局Pact与Gift方向由payload驱动，没有可信的房主来源标记。伪造Gift方向能扣房主资源。
- 真实签名会话进入正式Wire和NetCmd执行器，command-authority26/red2.log 3/12，确认加载前/基线中执行、客机改尸潮/全房停战及盗取房主物资。初次red.log因fixture重复BeginBaseline失败而终止，修正为泵完现有基线后重跑，日志保留。
- Wire同步未完返回带原请求编号的拒绝。NetCmd.Env.HostAuthority仅由房主本地RunLocal授予，远端默认为false；三项管理/扣款方向在执行器验证，Gift明确拒绝NaN/Infinity。green.log 12/12；合法外交、guest赠送自己的资源及host管理同时通过。旧直接host单测显式注入权限，保留原数值与控制器断言。

## R27 贸易须双方在线并明确接受

- 用户已明确选择在线收件人接受、离线不交易。原Trade→Dispatch→ArriveOutbound允许发件人单方索取对方库存，已由guest-cross25实际扣款红测确认。
- 核心拆分不可变提案和已接受运输：收件人接受前不扣货不派小队；接受时重新检查在线同步状态、基地、运力和双方余额；授权只用一次，拒绝/撤回/过期/掉线/换房失效。货损不再按原价扣对方库存，未完成交易返还原货。存档中的未完成出站授权撤销，已支付的回程货保留。
- 库存变更通知可能同步触发存档或重置，因此扣款/交货/退款与车队状态通过committed回调先提交再通知。另修复退款通知Reset后旧车队继续发移动的重入缺陷。trade-consent26/final.log 28/28、final-neighbors.log 89/89、final-build.log 0错误/22警告，详见TRADE-CONSENT26报告。
- 新TradeDecision命令31与私有TradeState消息33接线，主机按接收身份发送提案；客机用本机时钟转换剩余寿命，拒绝畸形/外人/重复项，旧连接回调不会写新房间。协议codec.log 13/13，签名端到端journey2.log 21/22的一条失败来自误把初始库存当零，实际为ammo120→130、wood150→170；现改断言交易前后增量，等待共享复验。
- 独立再审发现返程原货误报收件人已收货，trade-consent26/review.log 5/6复现。已将returned限定通知发件人、deal/delivered通知真实收货双方，正式回归正在接入。原生提案UI和最终整合仍在进行，不能按核心通过登记全功能完成。

## 本轮继续保留的证据缺口

- unit-roster分线最终差分比较24批、14400轮、52182次操作、14424次有序名单比较零差异；正式源最终SHA256为4B6B3EBA617C911A69700E5AFEC0A32F7741001BB2E6C0CF7222A2DC44303B60。高变动测试含21项、邻接124项；测量不是Unity FPS，详见UNIT-ROSTER报告。
- SaveHandler路径隔离并未涵盖PlayerPrefs及Application.persistentDataPath，其余持久化和城市列表仍指向用户原位置。隔离分线正使用独立company/product和完整目录边界重新准备；先前受欢迎页/GPU弹窗遮挡的6张截图不计UI验收。
- 全22域覆盖、剩余UI/HQ/Unity运行和最终完整门禁仍未关闭，最近历史全量2798项不能替代上述新候选。

## 2026-12-06 主线收尾与分支收敛接续

- 用户要求先快速收尾main，再深审所有本地分支并收敛；独立清单、审查及集成范围已持久化到BRANCH-CONVERGENCE-1.3.6-2026-12-06.md。原全模范围不丢弃，最终运行验收对应分支统一后的候选。
- integration-26共享强制Rebuild通过，guest authority12项、trade core28项+实际签名wire/codec22项通过。随后trade-flow26/ui.log为31/31，包含该22项与9项真实原生弹窗替身交互：精确货单、收件人接受/拒绝、发件人撤回、过期/撤销/换房后旧按钮拒绝、原生弹窗失败可见反馈。
- returned假成功正式通知回归FullAuditTradeNoticeRegressionTests已注册；独立review-final.log为6项通知与4项隔离共10/10。主线新增原生TradeOffers/AnswerTrade接线、提出贸易文案和待确认入口；最终共享组合待HQ状态机分线冻结后执行。
- compile-integration-27.log实际编译124个生产源文件成功，产物1209856字节，6个既有警告；不以该次编译替代最终完整回归。
- 隔离helper前分线停止时，实际prepare进程仍在运行；root已收取isolation-prepare-net8.log末尾正常完成的JSON，prepared-stage时间为2026-12-06T22:54:53.184657+08:00。该prepare仍引用旧C5BC候选，未stage或启动。Mono边界历次失败日志保留，新的net8 OfflineBoundaryProbe已构建，仍待实际执行并在统一候选后核验Unity根路径。
