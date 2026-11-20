# 玩法层隐藏缺陷排查报告 — IFZ ModPack — 2026-11-20

## 结论（3 行）
本轮用 standard 模式扫了 **35 个格子**（5 个玩法区域 × 7 个透镜），从 13 条候选里确认 **11 条真实缺陷**、**1 条待实机复现**、**1 条经独立反驳排除**。最要紧的是：**读旧档后夜袭系统永久停摆**，而且是被宿主断言实际跑红过的；其次是联机存档**只写不读**。

**修复状态（2026-11-20 续）**：F-012 / F-013 / F-001 先修并部署（回归 357/357）；随后 F-002 / F-003 / F-005 / F-007 / F-008 / F-009 / F-010 / F-011 也全部修完，新增 Stage 80 的 11 条断言，回归 **365/365**。11 条修复各自都做过变异验证：旧写法让对应断言变红后逐字节还原。最终 DLL sha256 `035b032802258d76`，已安装且 `--verify PASS`。只剩 F-004（Alt+1 双触发）停在 needs-review，需实机确认 Rewired 是否按修饰键过滤。

探针 instrumentation 都已还原；工作树的源码改动仅限上述三处修复与其断言。

## 会伤到人的三件事

1. **读档后夜袭与静默升级永久冻结**（F-012，major / **reproduced**）—— 玩家读一份更早的存档，继续玩到夜里，再也不会有夜袭；`GameplayTime` 回拨到 0 后 `now - _lastSpawnTime` 变负，游标不回锚，而 `_lastSpawnTime` 只有在尸潮真正生成时才更新——于是永远等不到下一次。宿主探针 `PROBE-REWIND` 已跑红：`decision after GameplayTime 72000 -> 0 = None`。证据：`modpack/src/GameplayPatches.cs:107`，产物 `.hunt-gameplay/evidence/raid_rewind_probe.out`。

2. **联机存档写了却从来不读**（F-013，major / traced）—— 房主手动保存（NetPatches.cs:752）和自动保存（:988）都会写 `coop.json` / `purse.*.txt`，但 `NetCoop.Load`（NetCoop.cs:621）在生产源码里零调用；读档钩子只调 `NetAdmin.Load`（NetPatches.cs:1194/1196）。重启后钱包、基地、车队、结局全部回到初始态，盘上的存档形同虚设。独立反驳用 K1–K6 逐条攻击后仍成立，连反射调用也已排查（`.hunt-gameplay/evidence/netcoop_load.txt`）。

3. **治安种籽一次性锁死**（F-001，major / traced）—— 读入「已清过敌对巢穴」的存档后，第一个 tick 先把 `_seeded=true`，再取已清巢穴数；控制器尚未解析或抛异常时该数为 0，与「真没清过」不可区分，`SeedFromCleared` 直接早退。此后本会话不再重试：治安恒为 0，`TryAbsorbRaid` 叫停不了袭击，HUD 无显示也无报错。证据：`modpack/src/SecuritySystem.cs:335`。

## 确认的问题（按透镜分组）

### state_lifecycle（1）

#### F-012 读档后夜袭与静默升级永久失效 · major / reproduced
- 触发：读一份较早的存档后继续游玩（默认配置即可）。
- 期望：像其它六层一样按 F-008 回锚游标，夜袭/36h 兜底加压在新时间轴继续生效。
- 实际：`sinceSpawn`/`sinceRaid` 变负导致两个规则都不触发，`_suppressUntil` 反而因绝对时间戳重新生效。
- 位置：`modpack/src/GameplayPatches.cs:107`（另有 :62/:113/:249）。
- 探测：宿主断言临时注入后运行 → `FAIL PROBE-REWIND ... = None`，已还原。
- 影响面：所有读档续玩的会话；旧档越靠后恢复越慢，实际等同永久失去夜袭压力。
- 最小修法：`Evaluate` 内在 `now < _lastSpawnTime` 时回锚两个游标并清 suppression 后 return。
- 验收：`PROBE-REWIND` 断言从 FAIL 变 PASS。

### chain_contract（1 条确认 + 1 条排除）

#### F-013 联机存档只写不读 · major / traced
- 触发：联机局保存后重启/读档。位置：`modpack/src/NetCoop.cs:621`，`NetPatches.cs:752/988/1194/1196`。
- 影响面：全部联机房的持久化；用户看到重启后联机状态归零。
- 最小修法：读档钩子与 `NetAdmin.Load` 并列调用 `NetCoop.Load(directory)`。
- 验收：存档→重启→进房，座位钱包/基地/停战表从 `coop.json` 恢复。

#### F-006（已排除）读档后订单进度与结局计数分叉
- 独立反驳 K1：唯一能恢复 `NetEnding.Orders` 的入口 `NetCoop.Load` 在生产不可达；生产路径里 `Orders` 单向派生自 `Completed`（`NetPatches.cs:959`、`NetEnding.cs:71`）。此现象是 F-013 的下游表现，不单列缺陷。

### error_path（1）

#### F-001 治安种籽一次性锁死 · major / traced
- 位置：`SecuritySystem.cs:335/341/354/360/115/300`。
- 最小修法：把 `_seeded=true` 移到成功 seed 之后；失败返回可区分的 sentinel，允许下个 tick 重试。
- 验收：首 tick 注入控制器失败、随后恢复，治安升至 `5 × PerLairCleared` 且能叫停袭击。

### timing_concurrency（1）

#### F-004 Alt+1 回答诉求同时改写小队选择 · major / traced / needs-review
- 触发：按屏幕提示 Alt+1 回答派系诉求。
- 期望：只回答诉求，不改小队；`DecisionPanel.cs:75-76` 注释正是这么写的。
- 实际：Alt 守卫只在 `UnityEngine.Input` 侧；同一按键被 Rewired 的 `GetGroup1` 消费（`GameKeysController.cs:257-270`，键位表无 Alt 过滤），同帧执行 `Choose(0)` + `OnGroupInvoked(1)`。
- 影响面：所有收到诉求的派系局；战斗中编队被打乱。
- 最小修法：在 Rewired `GetGroupN` 的 prefix 中检测 Alt 按住时阻断。
- 验收：**需要实机复验**——有诉求时按 Alt+1，诉求结算但当前小队编号不变。可信度停在 traced，因此列为待复现。

### data_flow（1）

#### F-005 药检首次与后续节奏不一致 · minor / traced
- `InfectionSystem.cs:100` 用原始 `DrugCheckHours`，`:134` 用 `Mathf.Max(0.5f, ...)`；配置 0.2 时首次剂量约提前 2.5 倍。修法：首次也 clamp。验收：0.2 配置下两次间隔相同。

### wiring_reach（2）

#### F-002 赠送物资委托没有入口 · minor / traced
- `NetMenus.GiftFood/GiftAmmo` 只在 Apply 赋值、RemoveAll 置空，零 UI/热键/命令调用；关系页无赠送按钮。修法：在 `BuildRelations` 加两个按钮绑定委托。验收：点击后目标座位资源增加。

#### F-003 车队召回零调用 · minor / traced
- `NetTrade.Cancel`（:168，注释写 Recall）零调用者，NetCmd 无召回命令。修法：加面板按钮或命令路由。验收：派出后点召回，车队从在途移除。

### user_visible（5）

#### F-007 派系让步库存不足时静默失败 · minor / traced
- `FactionSystem.cs:341-347` 支付失败只写日志；面板关闭，忠诚先加后静默扣。修法：返回可见拒绝串或禁用选项。验收：不足时按 Alt+1 看到提示且忠诚不变。

#### F-008 夜间交易库存不足仍给出资源 · minor / traced
- `NightEvents.cs:381-396` 的 Take 失败只写日志，Give 独立执行，玩家净得资源。修法：Take 失败则不 Give 并回传拒绝串。验收：口粮不足时不获得弹药/药品且有提示。

#### F-009 同一资源在 HUD 与库房显示不同名字 · minor / traced
- `NetObjective.cs:191`、NetTrade/NetRegions 用 `Friendly` 子串匹配，`NetTreasury.Word` 是规范化字典；`res_canned_food` 一处显示「口粮」一处「罐头」。修法：统一调用 `NetTreasury.Word`。验收：同一 id 在所有面板同名。

#### F-010 差事标题显示未钳制目标 · minor / traced
- `Contracts.cs:140` 目标 `Math.Max(1f, ...)`，`:143` 标题用原始 `targets[slot]`；目标 0 时标题写「0」实际要 1。修法：标题也用钳制值。验收：配置 0 时标题与判定同为 1。

#### F-011 诱饵时长承诺错误 · minor / traced
- `DecoySystem.cs:81` 只校验 1 小时弹药，`:85` 写死 6 小时，`:118` 第 1 小时就停。修法：门槛按 `AmmoPerHour×DurationHours` 或状态行显示实际可撑时长。验收：8 发弹药时不再显示 6 小时。

## 待复现
- F-004 的 Rewired 双触发：静态链完整，但 Alt 是否被 Rewired 键位表按修饰键过滤需要实机按键确认；缺的就是这一步实机验证。

## 已排除（下一轮不必再查）
- F-006 订单/结局读档分叉：K1 reachability 不成立，根因并入 F-013；机制见 `NetPatches.cs:959` 与 `NetEnding.cs:71`。
- `NetPact.TruceBetween` 零消费者：现版由 `NetPatches.cs:288` → `NetMenus.CycleTruce` 正常消费，旧说法已过时。
- 153 处 empty catch / 17 处静态 orphan：Harmony 反射注册与有意软失败，逐站点核对后未计入缺陷。
- 另附各透镜的 safe-with-reason 清单（12+20+99 项）见原始 hunter 回复与 `.hunt-gameplay/evidence/`。

## 覆盖台账
`hunt_plan.py check` = **VALID**：35/35 cells closed，13 findings（11 confirmed / 1 needs-review / 1 dismissed），0 static-only。完整机器台账见 `.hunt-gameplay/report.md`，单元格与逐条证据在 `.hunt-gameplay/plan.json`、`.hunt-gameplay/findings.json`、`.hunt-gameplay/verdicts.json`。

## 本轮没看到的地方（盲点声明）
- **无两真机联调**：PvP 敌我覆盖、Steam P2P、房间同步、Alt+1 的 Rewired 行为都没有实机验证；F-004 因此只能停在 traced。
- **无真实存档样本**：读档类结论基于反编译 `TimeController.Init:137`（GameplayTime=0）与代码静态追踪，未用玩家真实存档回放。
- **扫描器覆盖有限**：`wiring_sweep.py` 对 C#/Harmony 只稳定触发 2/14 类检查；17 条 orphan 是反射假阳性，不能把「扫描通过」当健康证明。
- **两个 hunter .cell 深度不足**：`chain_contract/coop` 的判别探针未跑完（但被独立反驳逐条复核）；`chain_contract/world` 与 `user_visible/combat#2/2` 由编排层补查关闭。
- **未纳入**：UI 布局/皮肤/传输协议/性能/加载层（上一轮与上一任务已审）；`decompiled/` 只作只读语料。

## 方法说明
standard 模式：map → plan → 7 个独立透镜猎手并行 → 探针取证 → 3 组独立反驳（K1–K6）→ 定级去重 → gate。工具：`surface_map.py` / `wiring_sweep.py` / `code_graph.py` / `hunt_plan.py`。唯一 reproduced 结论有运行中的宿主断言输出；其余为跨边界静态追踪（traced），没有把「看起来明显」升级成 confirmed。
