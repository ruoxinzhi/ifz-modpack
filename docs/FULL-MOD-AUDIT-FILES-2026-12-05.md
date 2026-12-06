# 全模组逐文件覆盖清单

基线与总范围见 `FULL-MOD-AUDIT-SCOPE-1.3.6-2026-12-05.md`。本清单对应当前 122 个 C# 生产文件，按实际审查报告登记。已读不等于已验收；未登记的文件明确保留，不从其他文件的通过结果外推。新增文件随实现继续补独立复核。下列专项结果是对应候选的证据，最新公共接线仍需集中回归。

| 生产文件（modpack/src） | 记录归属 | 当前证据状态 |
|---|---|---|
| AutoUpdate.cs | UPDATER-FINAL / ROOT | 特殊路径二次shell解释根因已修，真实进程红绿、清理边界与代际回归已过；独立复核及全量继续 |
| BaseDamageSystem.cs | GAMEPLAY | 玩法报告逐文件审查；组合与归属继续 |
| BehaviourPatches.cs | GAMEPLAY | 玩法报告逐文件审查；组合与归属继续 |
| BuildFreedom.cs | GAMEPLAY | 玩法报告逐文件审查；组合与归属继续 |
| BuildPlacementGates.cs | NATIVE-BUILD / ROOT | 聚合门禁、NPC农田、渔场消费者及真实IL已核对；最终候选复验继续 |
| ColonyEvents.cs | GAMEPLAY | 玩法报告逐文件审查；组合与归属继续 |
| CombatPatches.cs | GAMEPLAY | 玩法报告逐文件审查；组合与归属继续 |
| ConfigOverrideEngine.cs | GAMEPLAY | 玩法报告逐文件审查；组合与归属继续 |
| Contracts.cs | GAMEPLAY | 玩法报告逐文件审查；组合与归属继续 |
| DecisionPanel.cs | UI-PERF | UI/性能报告逐文件审查；实机与规模证据继续 |
| DecoySystem.cs | GAMEPLAY | 玩法报告逐文件审查；组合与归属继续 |
| DownloadRetry.cs | ROOT | 主会话已读并追相关调用；整合复核中 |
| EmbeddedResources.cs | ROOT | 主会话已读并追相关调用；整合复核中 |
| EnvironmentModel.cs | GAMEPLAY | 玩法报告逐文件审查；组合与归属继续 |
| ExpeditionSystem.cs | GAMEPLAY | 玩法报告逐文件审查；组合与归属继续 |
| FactionSystem.cs | GAMEPLAY | 玩法报告逐文件审查；组合与归属继续 |
| FrameBudget.cs | UI-PERF | UI/性能报告逐文件审查；实机与规模证据继续 |
| GameBridge.cs | UI-PERF | UI/性能报告逐文件审查；实机与规模证据继续 |
| GameplayColonies.cs | GAMEPLAY / ROOT | 每殖民地状态与上下文隔离、单机p0、旧保存迁移已查；owner/bridge专项已过 |
| GameplayPatches.cs | GAMEPLAY | 玩法报告逐文件审查；组合与归属继续 |
| GameplayPersistence.cs | GAMEPLAY | 玩法报告逐文件审查；组合与归属继续 |
| InfectionSystem.cs | GAMEPLAY | 玩法报告逐文件审查；组合与归属继续 |
| LoadSpeed.cs | UI-PERF | UI/性能报告逐文件审查；实机与规模证据继续 |
| LogisticsSystem.cs | GAMEPLAY | 玩法报告逐文件审查；组合与归属继续 |
| MenuInject.cs | UI-PERF | UI/性能报告逐文件审查；实机与规模证据继续 |
| MenuInject.Lobby.cs | UI-PERF | UI/性能报告逐文件审查；实机与规模证据继续 |
| MinefieldSystem.cs | GAMEPLAY | 玩法报告逐文件审查；组合与归属继续 |
| ModActionHub.cs | UI-PERF | UI/性能报告逐文件审查；实机与规模证据继续 |
| ModPack.cs | GAMEPLAY | 玩法报告逐文件审查；组合与归属继续 |
| ModPackHud.cs | UI-PERF | UI/性能报告逐文件审查；实机与规模证据继续 |
| MoraleBubble.cs | UI-PERF | UI/性能报告逐文件审查；实机与规模证据继续 |
| MoraleView.cs | UI-PERF | UI/性能报告逐文件审查；实机与规模证据继续 |
| NativeButtonState.cs | UI-PERF | UI/性能报告逐文件审查；实机与规模证据继续 |
| NativeMount.cs | UI-PERF | UI/性能报告逐文件审查；实机与规模证据继续 |
| NativePanelInject.cs | UI-PERF | UI/性能报告逐文件审查；实机与规模证据继续 |
| NativeSkin.cs | UI-PERF | UI/性能报告逐文件审查；实机与规模证据继续 |
| NativeTypography.cs | UI-PERF | UI/性能报告逐文件审查；实机与规模证据继续 |
| NetAdmin.cs | LABOR-KINDS / ROOT | 管理调用已逐文件读查；保持既有封禁策略，不扩展封禁设计；准入链继续随总回归验证 |
| NetAdopt.cs | ADOPTION-HQ / NATIVE-TASKS / ROOT | 原生原子性、部分/额外改建、精确目标、浮点边界、损坏恢复和人口住所已专项验证 |
| NetAreaWorks.cs | AREA-WORK / ROOT | 创建/取消/劳工/地图变化/搬运/保存/晚加入已深查；最后销毁回调和恢复采样继续验证 |
| NetBases.cs | ROOT / BASE-LIFECYCLE | 多总部权威、失败摘要、捕获和回档已查；同步毁坏回调、毁坏/离房历史状态有专项红绿，跨系统继续 |
| NetBasesPatches.cs | ROOT / BASE-LIFECYCLE | 原生围攻目标/失败/基地巡检链已按 0.26.11.21 语料追查并新增同步回调与Unity销毁专项 9/9；游戏进程结果窗待验 |
| NetBuild.cs | NATIVE-BUILD / NATIVE-TASKS | 原生建造、失败边界、权限、住房与保存链已查；施工镜像独立模块继续 |
| NetCatalogue.cs | ROOT | 主会话已读并追相关调用；整合复核中 |
| NetChat.cs | ROOT | 主会话已读并追相关调用；整合复核中 |
| NetClock.cs | NET-CORE | 网络报告逐文件审查；修复与交叉验证继续 |
| NetCmd.cs | NATIVE-LABOR / NATIVE-TASKS / ROOT | 命令分派、原生消费、owner上下文与回执已查；新增三任务命令接线专项已过 |
| NetCombat.cs | COMBAT-DEATH-DELIVERY / ROOT | 原生死亡事件、迟到定义、身份复用拒绝、终态容量及签名准入22/22共享通过；最终候选继续 |
| NetCoop.cs | ROOT / REWARDS / NATIVE-TASKS | 资源快照、任务/身份侧车、退款奖励重入、清理与恢复资产已查；最新跨模块回归继续 |
| NetConstructionOrders.cs | CONSTRUCTION / NATIVE-HOOK / ROOT | 施工退款/扩建/退休劳工已查；抽象装钩改为两具体实现，4项安装回归及正式13有体目标契约通过 |
| NetDelta.cs | NET-CORE | 网络报告逐文件审查；修复与交叉验证继续 |
| NetDiag.cs | UI-PERF | UI/性能报告逐文件审查；实机与规模证据继续 |
| NetDifficulty.cs | NET-CORE | 网络报告逐文件审查；修复与交叉验证继续 |
| NetDiscovery.cs | NET-CORE | 网络报告逐文件审查；修复与交叉验证继续 |
| NetEconomy.cs | CAPTURE-WORKFORCE / ROOT | 原生重新找工与占领所有权提交顺序、聚合移除通知异常已修，正式30/30与相邻66/66 |
| NetEnding.cs | ROOT | 主会话已读并追相关调用；整合复核中 |
| NetEvents.cs | ROOT | 主会话已读并追相关调用；整合复核中 |
| NetFreeze.cs | NET-CORE | 网络报告逐文件审查；修复与交叉验证继续 |
| NetGameplay.cs | GAMEPLAY / ROOT | 客机玩法命令、状态/决策与代际已查；bridge专项11/11历史候选通过 |
| NetGroups.cs | ENTITIES / ROOT | 个人身份、存活成员、实体退休/重建与群组基线128读取预算已专项验证 |
| NetHeadquarters.cs | NET-CORE | 网络报告逐文件审查；修复与交叉验证继续 |
| NetHorde.cs | HORDE-CONTRACT / ROOT | 原生减员、事件散群、虚拟增长、重连保留/退休、队列公平及正式会话接线32/32；Unity装钩与实际显隐继续 |
| NetHost.cs | NET-CORE / SQUAD-OWNERSHIP-SCALE | 每帧归属全成员扫描已根因修复，原生成员事件和归属代际触发刷新，16/16共享通过 |
| NetIdentity.cs | ROOT / NET-CORE | 实际RSA签名、world/room/nonce绑定、密钥本地化和身份恢复已查；身份50项历史候选通过 |
| NetInputGuard.cs | NET-CORE | 网络报告逐文件审查；修复与交叉验证继续 |
| NetKinds.cs | LABOR-KINDS | 原生类型映射与实际消费者逐项核对，无需改动；真实DLL契约20项通过 |
| NetLabor.cs | LABOR-KINDS / ROOT | 降级施工候选存活、当前群组与实时owner再核对；25/25共享通过，1000人按需坐标读取已有测量 |
| NetLink.cs | NET-CORE | 网络报告逐文件审查；修复与交叉验证继续 |
| NetLobby.cs | NET-CORE | 网络报告逐文件审查；修复与交叉验证继续 |
| NetMenuConfig.cs | UI-PERF | UI/性能报告逐文件审查；实机与规模证据继续 |
| NetMenus.cs | UI-PERF | UI/性能报告逐文件审查；实机与规模证据继续 |
| NetMilestone.cs | ROOT | 主会话已读并追相关调用；整合复核中 |
| NetMirror.cs | ROOT | 主会话已读并追相关调用；整合复核中 |
| NetNative.cs | UI-PERF | UI/性能报告逐文件审查；实机与规模证据继续 |
| NetObjective.cs | ROOT | 主会话已读并追相关调用；整合复核中 |
| NetOrders.cs | UI-PERF | UI/性能报告逐文件审查；实机与规模证据继续 |
| NetPact.cs | WAR-PACT / ROOT | 双边关系状态及联盟图缓存失效已逐链检查；战争外交专项18/18共享通过 |
| NetPatches.cs | ROOT / NATIVE-TASKS / HORDE-CONTRACT | 准入/任务/角色/尸潮和基线公共接线已测；施工启动异常根因已修，匹配版本Unity呈现继续 |
| NetPeerRegistry.cs | NET-CORE / DISTRICT-UI | 身份表及名字安全格式保持；历史总部页建立单次 roster 索引并测5000人输入，整合专项12/12；网络身份总链继续 |
| NetPerf.cs | NET-CORE | 网络报告逐文件审查；修复与交叉验证继续 |
| NetPick.cs | NET-CORE | 网络报告逐文件审查；修复与交叉验证继续 |
| NetPopulation.cs | NATIVE-LABOR / ADOPTION-HQ / ROOT | 人口归属、原生招募/住所/工人过滤、非建筑任务最近选工已查；规模链继续 |
| NetPredict.cs | NET-CORE | 网络报告逐文件审查；修复与交叉验证继续 |
| NetProto.cs | NET-CORE | 网络报告逐文件审查；修复与交叉验证继续 |
| NetPvp.cs | ROOT | 主会话已读并追相关调用；整合复核中 |
| NetRecruit.cs | NATIVE-TASKS / ROOT | 原生训练字段、人员/装备/武器实际消耗与拒绝阶段已专项验证 |
| NetRegions.cs | ROOT / DISTRICT-UI | 总部交易席位顺序及历史身份重复去重修复，5000总部专项 12/12；区域争夺/结算其余组合继续 |
| NetRoom.cs | NET-CORE | 网络报告逐文件审查；修复与交叉验证继续 |
| NetSelfTest.cs | UI-PERF | UI/性能报告逐文件审查；实机与规模证据继续 |
| NetServer.cs | NET-CORE | 网络报告逐文件审查；修复与交叉验证继续 |
| NetServers.cs | NET-CORE | 网络报告逐文件审查；修复与交叉验证继续 |
| NetSession.cs | NET-CORE | 网络报告逐文件审查；修复与交叉验证继续 |
| NetSteam.cs | NET-CORE | 网络报告逐文件审查；修复与交叉验证继续 |
| NetStructureOrders.cs | STRUCTURE-REFRESH / ROOT | 原生BuildingsToId避开未认领全城扫描；维修/废墟/施工覆盖及基线分帧22/22隔离通过，真实DLL8项契约通过 |
| NetSync.cs | NET-CORE | 网络报告逐文件审查；修复与交叉验证继续 |
| NetTrade.cs | ROOT | 主会话已读并追相关调用；整合复核中 |
| NetTradeConsent.cs | TRADE-CONSENT26 | 在线明确接受、权限/时效/重入/返程28项与邻接89项通过；最终整合继续 |
| NetTradeProtocol.cs | ROOT | 私有提案、严格解析、相对时钟、签名Wire全程22项通过；原生UI9项通过 |
| NetTreasury.cs | ROOT | 主会话已读并追相关调用；整合复核中 |
| NetUnits.cs | ENTITIES / UNIT-ROSTER / ROOT | 个人身份/实体生命周期已修；名单解耦稳定14/14，原生事件已核对；连续减员复杂度专项继续 |
| NetVehicleRepairs.cs | VEHICLE-REPAIR / ROOT | 创建/取消/上车/经济/归属/镜像/迟到居民/旋转及回收已查；当前独立44/44，公共接线专项已过 |
| NetView.cs | UI-PERF / DISTRICT-UI | 历史总部详情姓名查找从重复线性扫描改为单次临时索引；5000总部态势专项12/12、相邻UI336/336；实际 Unity 帧与弹窗待测 |
| NetWar.cs | WAR-PACT / ROOT | 重建/换属主/关闭PvP的围城连续性、普通楼进度、联盟查询18/18共享通过；占领劳工交接继续 |
| NetWorld.cs | NET-CORE | 网络报告逐文件审查；修复与交叉验证继续 |
| NetWorkOrders.cs | NATIVE-LABOR | 客机劳工意图/权威执行/镜像12项已过，规模与非建筑work继续 |
| NightEvents.cs | GAMEPLAY | 玩法报告逐文件审查；组合与归属继续 |
| NoiseSystem.cs | GAMEPLAY | 玩法报告逐文件审查；组合与归属继续 |
| NpcAiSystem.cs | GAMEPLAY | 玩法报告逐文件审查；组合与归属继续 |
| OverwatchSystem.cs | GAMEPLAY | 玩法报告逐文件审查；组合与归属继续 |
| PerformanceEngine.cs | UI-PERF | UI/性能报告逐文件审查；实机与规模证据继续 |
| PerformanceHooks.cs | UI-PERF | UI/性能报告逐文件审查；实机与规模证据继续 |
| RationingSystem.cs | GAMEPLAY | 玩法报告逐文件审查；组合与归属继续 |
| RefCache.cs | UI-PERF | UI/性能报告逐文件审查；实机与规模证据继续 |
| SecuritySystem.cs | GAMEPLAY | 玩法报告逐文件审查；组合与归属继续 |
| SolarTermPatches.cs | GAMEPLAY | 玩法报告逐文件审查；组合与归属继续 |
| SolarTerms.cs | GAMEPLAY | 玩法报告逐文件审查；组合与归属继续 |
| SpecializationSystem.cs | GAMEPLAY | 玩法报告逐文件审查；组合与归属继续 |
| Telemetry.cs | ROOT | 主会话已读并追相关调用；整合复核中 |
| TelemetryNotice.cs | UI-PERF | UI/性能报告逐文件审查；实机与规模证据继续 |
| TradePatches.cs | GAMEPLAY | 玩法报告逐文件审查；组合与归属继续 |
| UiText.cs | UI-PERF | UI/性能报告逐文件审查；实机与规模证据继续 |
| VersionGuard.cs | UI-PERF | UI/性能报告逐文件审查；实机与规模证据继续 |
| VeterancySystem.cs | GAMEPLAY | 玩法报告逐文件审查；组合与归属继续 |
| WeatherSystem.cs | GAMEPLAY | 玩法报告逐文件审查；组合与归属继续 |

## 跨文件验收

- ROOT 的具体根因和测试结果见主会话 ROOT 报告；分线报告各列真实调用链。身份、Steam 重连、玩法桥与遥测的新改动必须再独立检查。
- 配置、预设、安装/卸载、版本/清单/发布、运维/服务器 Python 与外部资源尚须单列清单和验收，不能以 C# 清单代替。
- UI 实际字体、位置、原生鼠标命中、三维感染者画面与性能测量仍须运行证据；离线夹具只证明各自断言。
