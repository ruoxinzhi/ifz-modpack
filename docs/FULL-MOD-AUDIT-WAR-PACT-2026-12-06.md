# 外交、战争与占领链专项

## 受测对象

- 目录：C:/Users/Administrator/Desktop/IFZ/ifz-mod-dev；main / 5cae287；保留协作中的全部未提交变更。候选 1.3.6 / wire 7。
- 范围：NetWar、NetPact、NetPvp、NetRegions 全文与 NetCmd / NetPatches 的菜单、命令、逐帧推进、慢状态、NetCoop/NetTreasury/NetEconomy 的交接与保存边界；原生 EnemiesProvider、Group、AffiliationProvider、Work、WorkBase、WorkModule、HouseData。
- 语料：现有 decompiled/Ifz，当前 0.26.11.21 10 BETA；未反编译、未部署、未发布、未提交。没有修改 NetBases 或 NetRegions；前者由主会话并行维护，后者本次只读核对并保留 DISTRICT-UI 改动。
- 时间：2026-12-06 18:30--18:42，+08:00，以实际日志时间为准。

## WP01 占领进度没有目标生命周期

- 入口：房主 TickInner -> NetWar.Tick -> 总部与普通建筑占领。普通建筑毁坏后 PruneControlled 移除登记；总部 Fallen 后 Alive=false。
- 旧机制：Pressure / Attackers 只以建筑字符串 key 保存秒数和攻击方。循环跳过消失/倒塌对象，却不回收进度，也没有保存守方或原生对象身份。
- 后果：毁坏记录留存；同 key 重建可能一秒占领；同 key 换主仍继承针对旧主的 299 秒。普通建筑在实际红测中立即错误转给攻击者。总部虽因缺少原生钱包拒绝交接，仍消耗整轮旧进度，无法视为正常的新围攻。
- 修复：记录当前围攻的守方、原生对象引用和目标类型；变化即重开进度；每轮清除已经不在有效对象集中的围攻。不是以房间在线人数作为世界资产清理条件。
- 红证据：red.log 中退役/重建总部及普通建筑、换守方、同 key 新原生对象六项失败；最终均通过。

## WP02 关闭 PvP 仍能占领

- 配置入口：MultiplayerSection.Pvp -> NetPvp.Enabled。原生 IsEnemy 前缀和掠夺 Tick 检查该值，占领 NetWar.Tick 原来只看是否存在宣战。
- 旧行为：已宣战状态下关 PvP，真实 Tick 仍夺走建筑；重新开启后进度也不满足新一轮要求。关闭房间 PvP 不能只停枪击却继续转移领土。
- 修复：占领服从同一 PvP 策略；关闭时不采集群组、清除未完成围攻、保留已有战功和外交记录。
- 红证据：red.log 两条 policy 检查失败，实际 captures=1 / owner=p2；最终 captures=0 / samples=0 / owner=p1，重开从 1 秒起。

## WP03 原生索敌反复重建完整外交图

- 原生依据：EnemiesProvider.HaveEnemyInViewRange/GetEnemyInFightRange/多种 GetNearest 路径反复调用 IsEnemy；Group.CanBeTargeted 也调用对方 EnemiesProvider.IsEnemy。NetPvp 的 IsEnemyPrefix 对玩家归属调用 NetPact.CanFight。围攻对附近群组亦调用 AreAllied/CanFight。
- 旧机制：每次查询创建 HashSet，反复遍历全部 AlliancePairs，并对每条字符串 Split；CanFight 又做两个闭包的乘积。历史玩家关系跨断线/重连保留，八名同时在线并不能限制这些关系总量。
- 输入：1000 条历史独立同盟 + 当前 p0-p1 同盟与当前战争，2400 次稳定查询。
- 红测：817,334,440 bytes，1848.766 ms；绿测：40 bytes，0.184 ms。40 bytes 是测试 Stopwatch 对象；这是当前线程 .NET 分配与查询时间测量，不是 Unity 帧率。
- 修复：只在实际外交编辑、导入、遗忘、重置时使关系图失效；查询时一次建立连通分量与分量战争集合。稳定查询为字典/集合查询，不分配，不按历史关系数反复遍历。未改同盟传递、共同防御、联盟停战或离房保留规则。
- 边界断言：和平、退出同盟、遗忘、sidecar/roster 导入、新房重置、接受邀请立即更新生效，包含对称与无关系查询。

## WP04 普通建筑被占领期间没有进度反馈

- 链路：NetWar.SiegeLine 只遍历 NetBases；普通受控建筑走独立占领循环，因此攻击者和防守者在围攻中的行都为空。Capture 事件修正目标类型后仍没有修复这段过程反馈。
- UI/同步消费者：本机 NetMenus.NetWarSiegeLine -> SiegeLine；客机通过 CurrentSlowState.SiegeLine 发送，同一结果进入原生房间页。
- 修复：从当前有效围攻目标记录生成普通建筑提示，双方看到名称与秒数，第三方保持空；不显示内部 key，不为摘要再扫描全地图。
- 红证据 feedback-red.log：两方均空字符串；最终分别为“你的建筑正被 war-pact-2 围攻：120/300 秒”和“你正在围攻 war-pact-1 的建筑：120/300 秒”。

## 复验

全部证据位于 .hunt/full-mod-audit-136-20261205/war-pact/。

- red-build.log：0 error / 22 warning；red.log：6/15 pass，9 个预期失败。
- green-build.log / green-neighbors.log：15 个新断言及相邻用例合计 63/63。
- feedback-red-build.log：0 error / 22 warning；feedback-red.log：16/18 pass，新增显示用例 2 个预期失败。
- feedback-green-build.log：0 error / 22 warning；final-green-neighbors.log：18 个本专项 + 48 个相邻断言，66/66，exit 0。
- 相邻检查包括原生总部成功交接、唯一库房拒绝、守军与盟军打断、变更攻击方重新计时、暂停/和平、原生转移恢复 owner 上下文、占领反馈目标类型、外交持久化、正式双向同盟、聊天和普通建筑占领。
- 独立完整运行 full.log 确实执行过，但没有通过：10 个失败（ChatReceipt 三条，ConnectionJourney 基线两条，NetRegression 五条），随后 NetRegressionTests.cs:600 因预期 Roster 缺失而 NullReferenceException 终止，exit -1073741819。该运行早于 WP04 提示修复，不能作为当前候选完整验收。失败位置涉及最近更新的死亡捕获准入和相关签名夹具，仍需主会话/死亡分线进一步归因；本报告不将其擅自认定夹具问题。

复现命令：

```text
tools/dotnet-sdk/dotnet.exe build .hunt/full-mod-audit-136-20261205/war-pact/WarPactProbe.csproj -c Release --nologo --no-restore -t:Rebuild -clp:ErrorsOnly
tools/dotnet-sdk/dotnet.exe .hunt/full-mod-audit-136-20261205/war-pact/bin/Release/net8.0/WarPactProbe.dll --neighbors
tools/dotnet-sdk/dotnet.exe .hunt/full-mod-audit-136-20261205/war-pact/bin/Release/net8.0/WarPactProbe.dll --full
```

## 已复现而需主会话协调的跨模块缺陷

### WP05 占领后旧主人的劳工仍替新主人工作

- 实际生产路径：NetCoop.TransferControlledStructure -> NetTreasury.TransferStructure -> NetEconomy.BindStructure；只换结构与生产工作的钱包引用，随后提交 StructureOwners。没有移除工作中的原主人居民。
- 原生机制：WorkBase 持有 Workers；Work.AddWorker 才通过 WorkModule.AssignWork 建立工作联系；WorkModule.ExecuteWork 后续直接执行 CurrentWork。NetPopulation.AssignmentPrefix 仅限制新分配，无法纠正已经在名单和 WorkModule 中的旧居民。仅换控制权不会调用 RemoveAllWorkers 或 UnassignWork。
- 已运行生产转移探针：capture-workforce-red.log，exit 1；captured=True，buildingOwner=p2，destinationPurse=True，previousWorkersRetained=True。该探针真实调用生产交接入口，原生依赖只以保留 Workers 和控制器字段的最小夹具供给。
- 临时复现源码/工程 CaptureWorkforceProbe.cs / .csproj、workforce-build.log 均保留；没有将这条尚未修复的预期红测注册进公共 harness。
- 根因位于 NetTreasury/NetEconomy/NetPopulation 的交接提交与原生劳工清理，超出本分线允许写入的四个生产文件，留给主会话协调修复，不能把本专项 66 绿外推为交接全闭环。还需检查已住在被占房屋内的居民与在途工作资源；这两项目前是待验证，未冒充确认 bug。

## 文件冻结与集成

- NetWar.cs SHA256 3155E09E735CF797F81E084702B8E1FF4D3B5BCB732D38C9B71B2C605C433361
- NetPact.cs SHA256 1195488493C004292F0B369EA06F8223B6497A4228CE1DC690FB726507D0C405
- FullAuditWarPactRegressionTests.cs SHA256 23E712EB1C08312F4FDB7C495506F9DC2E77456B3E8E83E32CCD1A47D5B921F2
- 主会话须将 FullAuditWarPactRegressionTests.Run 注册到共享独立入口和全量入口，并用最新协作树强制 Rebuild、集中全回归。未改共享 RuntimeHarness、UnityStubs、产物或清单。
