# Hidden-defect report -- ifz-mod-dev  2026-11-20

## data_flow -- 1
### F-005 DrugCheckHours below 0.5 uses two different check cadences: first dose vs all later doses
- severity/confidence: **minor / traced**  (confirmed)
- trigger: 房主把 Infection.DrugCheckHours 设成低于 0.5（例如 0.2），随后有居民被僵尸咬伤
- expected: 配置的 DrugCheckHours 应统一决定两次检查节奏；兄弟代码 InfectionSystem.cs:134 的 cadence = Mathf.Max(0.5f, DrugCheckHours) * hourSeconds 是代理
- actual: Infect() 用原始值调度首次检查 now + s.DrugCheckHours * hourSeconds（0.2*hourSeconds），AdvanceHour() 用 Mathf.Max(0.5f, ...) * hourSeconds（0.5*hourSeconds）重排后续；低于 0.5 时首次剂量提前约 2.5 倍消耗，之后静默回落到 0.5h 下限
- where: `modpack/src/InfectionSystem.cs:100` NextDrugCheck = now + s.DrugCheckHours * (hourSeconds > 0f ? hourSeconds : 60f),
- probe: diff diff 两处 NextDrugCheck 公式（DrugCheckHours=0.2），grep 全部 DrugCheckHours 引用
- blast radius: 所有把 DrugCheckHours 调到 0.5 以下的房间；该设置下每个感染病例都受影响，首次剂量节奏与其余疗程不一致
- fix: Infect 的首次 NextDrugCheck 也用 Mathf.Max(0.5f, s.DrugCheckHours)。
- how to verify the fix: DrugCheckHours=0.2 时首次与后续药检间隔同为 0.5*hourSeconds。

## state_lifecycle -- 1
### F-012 读档后夜袭与静默升级永久失效：夜袭游标未做 F-008 防回退
- severity/confidence: **major / reproduced**  (fixed)
- trigger: 游戏中读一份较早的存档（TimeController.Init 把 GameplayTime 写回接近 0），继续玩任意时长
- expected: 按 intent.md 链 1，读档只应重新锚定计时基线；22h–4h 夜袭与 36h 静默升级继续按新的模拟时间推进（代理：GameplayPatches.cs:151 与启动日志 nightRaids=True/quietEscalation=True）
- actual: Evaluate 用 now - _lastSpawnTime / _lastRaidTime，读档后 now 变小，两者为负，既不会回锚也不会触发；_lastSpawnTime 只在 Evaluated 的首次基线和 OnSwarmSpawned 时更新，而此后永远不会触发，所以游标永远停在读档前的大值，直到本局结束
- where: `modpack/src/GameplayPatches.cs:107` float sinceSpawn = now - _lastSpawnTime;
- probe: trace trace: 静态跨边界追踪 Now()=GameplayTime、Evaluate、OnSwarmSpawned、Reset 的全部调用点；对照 CombatPatches.cs:688 的同款防护
- blast radius: 所有读档继续游玩的存档（不是边缘情形）；夜袭、静默加压、SecurityPatches.NotifyBreach 与 Lair 清理节奏全部失去输入，游戏后段难度曲线塌陷
- fix: Evaluate 内在 now < _lastSpawnTime 时回锚两个游标并清掉 _suppressUntil，按 F-008 规范 return。
- how to verify the fix: 宿主断言 PROBE-REWIND（GameplayTime 72000→0）从 FAIL 变 PASS，夜袭/安静升级重新触发。

## chain_contract -- 2
### F-013 联机存档只写不读：Save 有两个生产调用点，NetCoop.Load 在 src 中无任何调用者
- severity/confidence: **major / traced**  (fixed)
- trigger: 玩家在联机局中触发保存（NetPatches.cs:752 手动 / :988 自动），之后重启游戏或载入存档
- expected: 已保存的座位钱包、基地、停战表、车队、结局应能恢复；NetCoop.cs:621 已提供 Load 实现
- actual: 全仓 src 中 NetCoop.Load 无调用者，唯一调用出现在 harness（RuntimeHarness.cs:3379）；同处载入钩子的 NetPatches.cs:1194/1196 只调用 NetAdmin.Load，未调用 NetCoop.Load
- where: `modpack/src/NetCoop.cs:621` public static void Load(string directory)
- probe: trace grep -rn 'NetCoop\.Load\|NetCoop\.Save' --include=*.cs . | grep -v decompiled/
- blast radius: 全部联机房的存档恢复；玩家看到重启后钱包/基地/结局回到初始态，尽管盘上存在 coop.json 与 purse.*.txt
- fix: 在读档钩子 NetPatches.cs:1194 附近与 NetAdmin.Load 并列调用 NetCoop.Load(directory)。
- how to verify the fix: 存档→重启→进房：座位钱包/基地/停战表从 coop.json 恢复。

### F-006 [已排除] 读档后订单进度与结局计数分叉（前提不可达，根因并入 F-013）
- severity/confidence: **minor / traced**  (dismissed)
- trigger: 保存一个已完成 2/3 联合订单的联机局，随后载入该存档
- expected: NetObjective 类注释自述订单 'it survives a save'（NetObjective.cs:17）；订单进度应与结局的 Orders 计数一致
- actual: CoopSave 结构不含 Completed/Current 字段（NetCoop.cs:670-687）；载入路径只恢复 NetEnding.Import(paper.Ending)（NetCoop.cs:647），NetObjective.Completed 停留在 Reset 后的 0（NetPatches.cs:691），而 NetEnding.Tick 用 max 语义只增不减保留旧值（NetEnding.cs:71）
- where: `modpack/src/NetObjective.cs:17` a pooled delivery order uses the purses and the clock that already exist, and it survives a save.
- probe: diff grep -rn 'NetObjective' modpack/src/ --include=*.cs; sed -n '670,687p' modpack/src/NetCoop.cs
- blast radius: 所有使用联合订单+结局双条件的联机房间；任何执行存读档的房主，21 天/3 单胜利判定一致性被破坏
- fix: CoopSave 增加 NetObjective 的 Completed/Current 字段并在 Load 时 Restore。
- how to verify the fix: 保存 2/3 订单后读档：HUD 与结局计数都是 2。

## error_path -- 1
### F-001 Security rating seeding burns its only attempt when the hideouts probe fails, leaving earned security permanently at zero after a load
- severity/confidence: **major / traced**  (fixed)
- trigger: 在已清空过多个敌对巢穴的存档读入后进入游戏，第一个有效 game-day tick 时 GameBridge.Resolve("Gameplay.Units.Enemy.Hideouts.HideoutsController") 尚未绑定或抛异常
- expected: SeedFromCleared 应收到存档里真实的已清巢穴数，恢复已赚到的治安等级（SecuritySystem.cs:336-337 注释原文；意图链 4/11 的治安→call-off 行为）
- actual: SavedClearedLairs() 在 _controller==null(:354) 和异常(:360 catch return 0) 两条失败路径都返回 0，与『确实没清过巢穴』不可区分；Tick 在探测前就把 _seeded=true(:335)，用 0 调 SeedFromCleared(:341)，后者在 :115 因 cleared<=0 直接 return，_security 保持 0；_seeded 只在 Apply/RemoveAll 复位，本会话不再重试，TryAbsorbRaid(:300) 无法叫停袭击，HUD 治安一直为空且无可见错误
- where: `modpack/src/SecuritySystem.cs:335` _seeded = true;
- probe: inject RuntimeHarness/stub: savedClearedLairs=5，首次 SecuritySystem.Tick 时 GameBridge.Resolve 返回 null 或抛异常，随后恢复并推进 10 tick
- blast radius: 所有读入『已清过敌对巢穴』存档的单人/联机会话；治安等级、袭击叫停概率与 HUD 显示在本会话内永久错误，无用户可见提示
- fix: 把 _seeded=true 移到成功 seed 之后，并让探测失败返回可区分的 sentinels 而非 0。
- how to verify the fix: 首次 Tick 注入 null 控制器、随后恢复：治安恢复为 5*PerLairCleared 且 TryAbsorbRaid 能叫停。

## user_visible -- 5
### F-007 派系让步选项在库存不足时静默失败，玩家看不到任何结果
- severity/confidence: **minor / traced**  (confirmed)
- trigger: 玩家在派系诉求面板按 Alt+1 选择让步（给 N 资源换忠诚），而库房中该资源少于 DemandCost
- expected: 选项文案承诺支付资源换取忠诚提升，失败时应有可见反馈或禁用（proxy: FactionSystem.cs:299-300 选项标签，DecisionPanel.cs:140-141 已有（不可用）渲染位）
- actual: GameBridge.ConsumeResource 返回 false 后仅写 ModPackLog.Warn，无任何 in-game 文本；面板照常关闭，忠诚先经 AfterConcede 增加再静默减去 0.5*ConcedeGain
- where: `modpack/src/FactionSystem.cs:341` bool paid = GameBridge.ConsumeResource(resource, cost);
- probe: trace grep -n 'bool paid' FactionSystem.cs; 读 DecisionPanel.Choose/Compose，与 NetObjective.Contribute:88-93 对照
- blast radius: 每 8 天一轮的派系诉求 × 3 阵营的让步选项；资源紧张的局与新手必现
- fix: ResolveConcede 在 !paid 时返回可见拒绝串（或把选项标为不可用）而不是只写日志。
- how to verify the fix: 库存不足按 Alt+1：面板显示资源不足，忠诚不被改动。

### F-008 夜间事件资源交换选项在库存不足时静默失败，仍发放对方资源且无可见提示
- severity/confidence: **minor / traced**  (confirmed)
- trigger: 夜间事件「门口来了辆车」按 Alt+1 拿 20 口粮换 25 子弹，但口粮不足 20
- expected: 支付失败时应有可见反馈或禁用（proxy: NightEvents.cs:103/125 选项标签，NetObjective.Contribute:88-93 的拒绝串模式）
- actual: TakeFood 失败仅写 ModPackLog.Warn，GiveAmmo/GiveDrugs 独立照常执行；卡片关闭，玩家无可见提示且净得资源
- where: `modpack/src/NightEvents.cs:388` if (!ok) ModPackLog.Warn("night effect could not move " + resource);
- probe: trace 读 DisturbancePatches.ApplyEffects 与 Cards 表，对照 NetObjective.Contribute
- blast radius: 8 张夜间事件卡中 2 张为资源交换；每次事件触发可达，库存不足时净得资源且无反馈
- fix: Take 失败时不执行 Give，并把拒绝串回传 DecisionPanel。
- how to verify the fix: 口粮不足按 Alt+1：不获得弹药/药品，且看到失败提示。

### F-009 同一资源在联机 HUD 与库房面板显示不同名字
- severity/confidence: **minor / traced**  (confirmed)
- trigger: HUD 显示联合订单行、交易失败提示或辖区状态行，资源为 res_wood / res_canned_food / res_drugs / res_wood_planks
- expected: 同一资源在所有玩家可见面板显示一致名称（proxy: NetTreasury.Word:486-492 与 Contracts.Word:239-247 的规范化映射）
- actual: Friendly 用子串匹配：res_wood→木材（规范木料）、res_canned_food→口粮（规范罐头）、res_drugs→物资（规范药品）、res_wood_planks→木材（规范木板）
- where: `modpack/src/NetTrade.cs:381` if (id.IndexOf("wood", StringComparison.OrdinalIgnoreCase) >= 0) return "木材";
- probe: diff diff 两份 Friendly 子串映射与 NetTreasury.Words 字典；grep IsResource 与 Trade 指令入口
- blast radius: 联机房间 HUD 的订单行、交易失败提示、辖区状态行；使用罐头/药品/木板等资源的局可见
- fix: NetTrade/NetRegions/NetObjective 的展示统一调用 NetTreasury.Word(id)。
- how to verify the fix: res_canned_food 在订单行、交易提示、库房面板都显示同一个名字。

### F-010 差事标题显示未钳制的原始目标值，与实际完成目标不一致
- severity/confidence: **minor / traced**  (confirmed)
- trigger: 配置中某差事目标小于 1（例如 vanilla-plus profile 的整数目标为 0）时差事面板出现
- expected: 标题中的数字应等于玩家实际要完成的目标值（proxy: Contracts.cs:140 Target = Math.Max(1f, targets[slot])）
- actual: Title = TitleFor(kind, targets[slot]) 使用原始值，ToString("0") 显示 0，而实际判定目标已钳制为 1
- where: `modpack/src/Contracts.cs:143` Title = TitleFor(kind, targets[slot]),
- probe: trace 对照 ContractBoard.Issue 中 Target 与 TitleFor 的入参，枚举 targets[slot] <= 0
- blast radius: 使用目标值为 0 的自定义配置或 profile 的存档；差事全程显示 0 但实际需 1
- fix: TitleFor 入参改为 Math.Max(1f, targets[slot])，与 Target 同源。
- how to verify the fix: 目标配置 0 时标题与判定同为 1。

### F-011 诱饵启动只校验 1 小时弹药，状态行却承诺 6 小时时长
- severity/confidence: **minor / traced**  (confirmed)
- trigger: 玩家用仅够 1 小时消耗的弹药（AmmoPerHour=8，库存 8~47）启动诱饵
- expected: 启动后状态行显示的剩余时长应与实际可维持时长一致（proxy: DecoySystem.cs:153 状态行 + DurationHours=6f + AmmoPerHour=8f）
- actual: TryStart 只检查 ammoStock >= AmmoPerHour，随后把 _hoursLeft 设为 6 并显示诱饵还撑 6.0 小时；Tick 第 1 小时后弹药耗尽提前停止
- where: `modpack/src/DecoySystem.cs:81` if (s.AmmoPerHour > 0f && ammoStock < s.AmmoPerHour) return "弹药不足";
- probe: trace 对照 TryStart 弹药门槛与 Tick 每小时消耗及提前停止分支
- blast radius: 弹药刚好够 1 小时的新手局；诱饵在玩家预期之外提前 5 小时失效
- fix: 启动门槛改为 AmmoPerHour * DurationHours，或状态行显示 min(6h, stock/ammoPerHour)。
- how to verify the fix: 库存仅 8 发时状态行不再承诺 6 小时。

## wiring_reach -- 2
### F-002 联机赠送食物/弹药的委托已在 Apply 中接线但无任何 UI 按钮触发，玩家无法转物资
- severity/confidence: **minor / traced**  (confirmed)
- trigger: 玩家在联机『关系』页选中一名盟友，想给他转 10 份食物或弹药
- expected: 关系页应有赠送按钮调用 NetMenus.GiftFood / GiftAmmo；完整服务端链已存在（NetCmd.EncGift:240 → case Gift:732 → NetCoop.Gift:164），NetPatches.cs:348/352 在 Apply 中赋值、:741/742 卸载时置空
- actual: 两个委托只在 Apply 赋值、RemoveAll 置空；全仓 grep GiftFood|GiftAmmo 仅 6 处（2 声明+2 赋值+2 置空），零 Button/热键/命令调用，关系页 NetMenus.cs:815-845 只有和战/贸易/打最近/抢最近/宣战停战
- where: `modpack/src/NetMenus.cs:67` public static Action GiftFood;
- probe: diff grep -rn "GiftFood\|GiftAmmo" modpack/src modpack/tests; sed -n '815,845p' modpack/src/NetMenus.cs
- blast radius: 所有联机玩家（房主与客机、全平台）：盟友间资源转移功能完全不可用，表现为按钮缺失而非报错
- fix: 在 BuildRelations 增加两个按钮并分别绑定 NetMenus.GiftFood / GiftAmmo。
- how to verify the fix: 关系页点赠送：目标座位钱包/库房增加对应资源。

### F-003 护送车队召回（NetTrade.Cancel）零调用者：车队派出后无法中途召回
- severity/confidence: **minor / traced**  (confirmed)
- trigger: 玩家派出护送车队后发现目标或货物选错，想中途召回止损
- expected: 车队面板应有召回入口调用 NetTrade.Cancel(owner,id) 或 NetCmd 有对应命令；同文件 SendConvoy 已通过 NetMenus.cs:783 接线，Cancel 的 XML 注释明确写着 Recall(NetTrade.cs:167)
- actual: Cancel 只被声明(NetTrade.cs:168)；grep 全仓 modpack/src + modpack/tests 零调用点，NetMenus/NetCmd/NetPatches 无召回命令或按钮
- where: `modpack/src/NetTrade.cs:168` public static bool Cancel(string owner, int id)
- probe: diff grep -rn "NetTrade.Cancel\|Cancel(string owner" modpack/src modpack/tests; grep -rn "召回\|recall" modpack/src/NetMenus.cs modpack/src/NetCmd.cs modpack/src/NetPatches.cs
- blast radius: 所有使用联机贸易的玩家：派错目标/货物的车队只能等抵达或被劫，无法止损
- fix: 给 NetTrade.Cancel 增加车队面板按钮或 NetCmd 命令路由。
- how to verify the fix: 派出车队后点召回：车队从在途列表移除。

## timing_concurrency -- 1
### F-004 按住 Alt 用数字回答派系诉求仍会触发 Rewired 的小队选择，一次按键两用
- severity/confidence: **major / traced**  (needs-review)
- trigger: 派系诉求弹出后，玩家按屏幕页脚提示按住 Alt+1（或 Alt+2/3）回答诉求
- expected: 此次按键只回答诉求，不改变小队选择/保存组。代理：AUDIT-2026-11-14.md §二；DecisionPanel.cs:75-76 注释声称 Requiring Alt keeps the answer from also selecting a squad group
- actual: Alt 守卫只在 UnityEngine.Input 轮询侧(DecisionPanel.cs:77-83)，同一物理按键仍被 Rewired 消费：GameKeysController.cs:257-270 用 GetButtonDown("GetGroup1")→OnGroupInvoked(1)，键位表只有 49..53、无 Alt 排除；同帧先 Choose(0) 结算诉求，随后 OnGroupInvoked(1) 改写小队选择
- where: `modpack/src/DecisionPanel.cs:77` bool alt = UnityEngine.Input.GetKey(KeyCode.LeftAlt) || UnityEngine.Input.GetKey(KeyCode.RightAlt);
- probe: trace 读 DecisionPanel.Tick 的 Alt+AlphaN 分支与反编译 GameKeysController.cs:257-270，核对键位表无 Alt 过滤
- blast radius: 所有开启派系层并收到诉求的玩家；每次按提示回答都伴随小队选择被改写或保存组被覆盖，战斗中打乱编队
- fix: 在 Rewired GetGroupN 的 patch prefix 中当 Alt 按住时返回 false，阻断同帧选组。
- how to verify the fix: 实机有诉求时按 Alt+1：诉求结算但当前小队编号不变。

## Coverage ledger

| cell | status | calls/floor | findings | evidence |
|---|---|---|---|---|
| data_flow/coop | CLOSED-CLEAN | 9/7 | 0 | 候选 JSON 与 diff/trace 探针（原始账本 .hunt-gameplay/findings.raw.jsonl） |
| data_flow/economy | CLOSED-CLEAN | 8/7 | 0 | 候选 JSON 与 diff/trace 探针（原始账本 .hunt-gameplay/findings.raw.jsonl） |
| data_flow/combat#1/2 | CLOSED-FINDINGS | 7/7 | 1 | 候选 JSON 与 diff/trace 探针（原始账本 .hunt-gameplay/findings.raw.jsonl） |
| data_flow/combat#2/2 | CLOSED-CLEAN | 8/7 | 0 | 候选 JSON 与 diff/trace 探针（原始账本 .hunt-gameplay/findings.raw.jsonl） | 补查 .hunt-gameplay/eviden |
| data_flow/world | CLOSED-CLEAN | 8/7 | 0 | 候选 JSON 与 diff/trace 探针（原始账本 .hunt-gameplay/findings.raw.jsonl） | 补查 .hunt-gameplay/eviden |
| state_lifecycle/coop | CLOSED-CLEAN | 11/7 | 0 | 静态态/回拨守卫 population=1235 examined=24，5 cell 账本行 |
| state_lifecycle/economy | CLOSED-CLEAN | 8/7 | 0 | 静态态/回拨守卫 population=1235 examined=24，5 cell 账本行 |
| state_lifecycle/combat#1/2 | CLOSED-FINDINGS | 10/7 | 0 | 静态态/回拨守卫 population=1235 examined=24，5 cell 账本行 |
| state_lifecycle/combat#2/2 | CLOSED-CLEAN | 8/7 | 0 | 静态态/回拨守卫 population=1235 examined=24，5 cell 账本行 | 补查 .hunt-gameplay/evidence/cross_lens_cl |
| state_lifecycle/world | CLOSED-CLEAN | 8/7 | 0 | 静态态/回拨守卫 population=1235 examined=24，5 cell 账本行 | 补查 .hunt-gameplay/evidence/cross_lens_cl |
| chain_contract/coop | CLOSED-FINDINGS | 14/7 | 2 | 跨模块契约 population=278 examined=12；world 格由 .hunt-gameplay/evidence/chain_world_closer.txt 补 |
| chain_contract/economy | CLOSED-CLEAN | 8/7 | 0 | 跨模块契约 population=278 examined=12；world 格由 .hunt-gameplay/evidence/chain_world_closer.txt 补 |
| chain_contract/combat#1/2 | CLOSED-CLEAN | 10/7 | 0 | 跨模块契约 population=278 examined=12；world 格由 .hunt-gameplay/evidence/chain_world_closer.txt 补 |
| chain_contract/combat#2/2 | CLOSED-CLEAN | 8/7 | 0 | 跨模块契约 population=278 examined=12；world 格由 .hunt-gameplay/evidence/chain_world_closer.txt 补 |
| chain_contract/world | CLOSED-CLEAN | 9/7 | 0 | 跨模块契约 population=278 examined=12；world 格由 .hunt-gameplay/evidence/chain_world_closer.txt 补 |
| error_path/coop | CLOSED-CLEAN | 14/7 | 0 | catch population=145 examined≈100，逐站点分类与 down-stream 防线核对 |
| error_path/economy | CLOSED-CLEAN | 13/7 | 0 | catch population=145 examined≈100，逐站点分类与 down-stream 防线核对 |
| error_path/combat#1/2 | CLOSED-CLEAN | 12/7 | 0 | catch population=145 examined≈100，逐站点分类与 down-stream 防线核对 |
| error_path/combat#2/2 | CLOSED-FINDINGS | 11/7 | 1 | catch population=145 examined≈100，逐站点分类与 down-stream 防线核对 |
| error_path/world | CLOSED-CLEAN | 10/7 | 0 | catch population=145 examined≈100，逐站点分类与 down-stream 防线核对 |
| user_visible/coop | CLOSED-FINDINGS | 10/7 | 1 | 文案/数字 population=331 examined=24；combat#2/2 由 evidence/visible_combat2_closer.txt 补闭 |
| user_visible/economy | CLOSED-FINDINGS | 12/7 | 3 | 文案/数字 population=331 examined=24；combat#2/2 由 evidence/visible_combat2_closer.txt 补闭 |
| user_visible/combat#1/2 | CLOSED-CLEAN | 7/7 | 0 | 文案/数字 population=331 examined=24；combat#2/2 由 evidence/visible_combat2_closer.txt 补闭 | 补查  |
| user_visible/combat#2/2 | CLOSED-CLEAN | 8/7 | 0 | 文案/数字 population=331 examined=24；combat#2/2 由 evidence/visible_combat2_closer.txt 补闭 |
| user_visible/world | CLOSED-FINDINGS | 8/7 | 1 | 文案/数字 population=331 examined=24；combat#2/2 由 evidence/visible_combat2_closer.txt 补闭 | 补查  |
| wiring_reach/coop | CLOSED-FINDINGS | 14/7 | 2 | 注册/委托 population=426 examined=14，Apply/RemoveAll/NetCmd 路由对账 |
| wiring_reach/economy | CLOSED-CLEAN | 7/7 | 0 | 注册/委托 population=426 examined=14，Apply/RemoveAll/NetCmd 路由对账 |
| wiring_reach/combat#1/2 | CLOSED-CLEAN | 8/7 | 0 | 注册/委托 population=426 examined=14，Apply/RemoveAll/NetCmd 路由对账 | 补查 .hunt-gameplay/evidence/ |
| wiring_reach/combat#2/2 | CLOSED-CLEAN | 8/7 | 0 | 注册/委托 population=426 examined=14，Apply/RemoveAll/NetCmd 路由对账 | 补查 .hunt-gameplay/evidence/ |
| wiring_reach/world | CLOSED-CLEAN | 8/7 | 0 | 注册/委托 population=426 examined=14，Apply/RemoveAll/NetCmd 路由对账 | 补查 .hunt-gameplay/evidence/ |
| timing_concurrency/coop | CLOSED-CLEAN | 8/7 | 0 | 游标/交错 population=160 examined=22，逐条写出交错顺序 |
| timing_concurrency/economy | CLOSED-FINDINGS | 10/7 | 1 | 游标/交错 population=160 examined=22，逐条写出交错顺序 |
| timing_concurrency/combat#1/2 | CLOSED-CLEAN | 9/7 | 0 | 游标/交错 population=160 examined=22，逐条写出交错顺序 |
| timing_concurrency/combat#2/2 | CLOSED-CLEAN | 7/7 | 0 | 游标/交错 population=160 examined=22，逐条写出交错顺序 | 补查 .hunt-gameplay/evidence/cross_lens_closer.t |
| timing_concurrency/world | CLOSED-CLEAN | 7/7 | 0 | 游标/交错 population=160 examined=22，逐条写出交错顺序 | 补查 .hunt-gameplay/evidence/cross_lens_closer.t |
