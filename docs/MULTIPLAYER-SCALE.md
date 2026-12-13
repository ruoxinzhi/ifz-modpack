# 多人联机扩展设计（N 人 / PvP / 协同 PvE）

目标：记录多人架构扩展、容量测算与玩法路线。本文先给**真实上限与依据**，再给**分阶段路线**，
最后是**玩法机制表**。所有"现状"的数字都带 file:line。

> **当前口径（2026-11-30）**：房间实际准入上限为 8 人，包含房主，即房主 + 最多 7 位客人。
> 本文第 1 节记录的是 2026-11-15 的旧 1v1 基线，不代表当前代码；容量上限也不等于每种网络与玩法组合都已完成 8 人实机验收。

---

## 一、历史基线：严格 1v1（2026-11-15）

| 层 | 现状 | 位置 |
|---|---|---|
| 传输 | 监听只接受**一个**客户端，接受后立刻 `listener.Stop()` | `NetLink.cs:57-61` |
| 会话 | `NetSession` 只持有**一个** `NetLink` | `NetSession.cs:27` |
| 角色 | `NetRole` 只有 `Host` / `Client` | `NetSession.cs:6` |
| 归属 | 基地只有 `HostOwner` / `GuestOwner` 两个常量 | `NetBases.cs:23-27` |
| 殖民地 | `NetCoop._ledger` 是**单份**静态字典 | `NetCoop.cs:38` |
| 广播 | 所有出口走 `_session.SendTo(...)` 单例 | `NetPatches.cs:406,809,982,999,1005,1161` |
| delta | 10 Hz，只发移动超过 20cm 的单位 | `NetDelta.cs:24,26` |

**架构本质**：不是"多人进同一房间"，而是**每人一份独立殖民地**——
房主的世界是原版游戏，客机的殖民地由 mod 凭空创造（建筑/小队/独立钱包），
host 权威执行 + 状态镜像。见 `NetCoop.cs:1-24` 的模型说明。

这一点决定了扩展人数不是"加个循环"，而是**每个额外玩家都要一份完整的殖民地模拟与同步**。

---

## 二、真实上限（为什么"无上限"做不到）

三条硬约束，按先撞到的顺序：

### 1. 消息量是 O(N²)，不是 O(N)

每个殖民地都要广播给**所有**观察者。N 个玩家 = N 份殖民地 × (N-1) 个收件人。

实测口径：一个移动单位约 23 字节（id 4 + x 8 + z 8 + count 2 + kind 1）。
假设场上 100 个移动单位、delta 10 Hz：

```
单份殖民地 ≈ 100 × 23B × 10 = 23 KB/s
N=4  → 4 × 3 流 × 23KB/s ≈ 276 KB/s ≈ 2.2 Mbps
N=8  → 8 × 7 流 × 23KB/s ≈ 1.29 MB/s ≈ 10 Mbps
N=16 → 16 × 15 流 × 23KB/s ≈ 5.5 MB/s ≈ 44 Mbps
```

局域网（千兆）撑得住 16 人；公网家宽上行 10-30 Mbps，实际只能 4-6 人。
**上行带宽是第一个天花板。**

### 2. host 主线程 CPU：每帧反射 × N

`NetBuild.Tick` / `NetAdopt.Tick` / `NetCatalogue` 每帧对每个殖民地做反射扫描与集合分配
（审计已确认 `NetAdopt.cs:298` 每 tick `new List<BuildingOp>()`）。
N=8 时这些开销 × 8，且都在 Unity 主线程 —— 会直接表现为**房主掉帧**。

**必须先做批量采样**（一次遍历世界，喂给 N 个殖民地），否则 N>4 就会卡。

### 3. 游戏本体的上限

IFZ 一局一张城，原版对单位数/寻路/渲染就有单人上限。每个额外玩家的殖民地会**真实增加**
建筑与小队数量，即使走的是简化路径（无工人、无原版资源消耗）。

### 结论

| 模式 | 目标人数 | 依据 |
|---|---|---|
| **远征队**（共享房主世界，每人只控一队，不建殖民地） | **16 人** | 无独立殖民地，消息量 O(N)，只同步位置/命令 |
| **多殖民地**（现有玩法，每人独立殖民地） | **8 人准入** | O(N²) 消息 + O(N) 主线程工作；8 人端到端性能尚需按硬件与网络实测 |
| 公网 | **8 人准入上限** | `MaxPeers=8`；不代表任意公网链路都能维持 8 人体验 |

**"无上限"不是工程难度问题，是每位玩家一份完整殖民地模拟的成本问题。**
如果去掉"每人独立殖民地"，改成全员共享房主的城，人数可以到 16 甚至更多——那是另一种玩法，
不是现有玩法的参数调整。

---

## 三、分阶段路线

### 阶段 A：多 peer 基础层（本次交付）

1. `NetPeerRegistry` —— peer 注册表：稳定 owner id（`"p0"`,`"p1"`…）、容量上限、
   断线保留席位、owner → 显示名。
2. `NetServer` —— 多连接接收：`TcpListener` 常驻 accept loop，每个连接起一个 `NetSession`。
   现有 1v1 路径作为 `N=1` 特例保留，不动现有语义。
3. 路由改造：`_session.SendTo(x)` → `Broadcast(x)` / `SendTo(peerId, x)`。

**验收**：宿主测试能起 2 个假 peer，注册表分配 id、断线、超员拒绝；现有 221 条断言不退化。

### 阶段 B：殖民地多实例

1. `NetCoop` 从静态单例改为 `Dictionary<ownerId, Colony>`。
2. `NetBases` 的 `HostOwner/GuestOwner` → 任意 owner id（已支持多 owner 的 Register，只需放开常量校验）。
3. `NetBuild/NetAdopt/NetCatalogue` 按 owner 分片，采样批量化。
4. 广播按订阅裁剪：没人看的殖民地不发。

**验收**：3 个客机各自建一栋楼、各自有钱包，互不可见对方的钱包，尸潮分流到 3 个基地。

### 阶段 C：玩法层（PvP / PvE）

见下一节。

---

## 四、玩法机制设计

### C-1 远征队模式（合作 PvE，16 人）

共享房主的世界与资源，每人只控制**一队人**（不建殖民地）：

| 机制 | 做法 | 复用什么 |
|---|---|---|
| 分队 | 每人一个 `Squad` handle，归属用原生 `AffiliationProvider.Set` | `NetGroups` / `NetUnits` 已有 |
| 共享仓库 | 全员读写房主 stockroom，消耗走原生 `TryRemoveResource` | `NetTreasury` |
| 协同目标 | 每晚尸潮按"在线人数"缩放波次规模与目标数 | `NetHorde` 已有 wave 池 |
| 复活 | 队伍全灭后 90 秒在房主 HQ 复活（不掉装备） | 新逻辑 |

### C-2 多殖民地模式（现有玩法，8 人）

| 机制 | 做法 | 复用什么 |
|---|---|---|
| 基地 | 每人认领一栋楼（已实现，需放开 owner 校验） | `NetBases` |
| 钱包 | 每殖民地一份 ledger | `NetCoop` 改多实例 |
| 赠予 | 送物资按 peer 选择收件人（现在固定"给对方"） | `NetCmd.EncGift` 加 target |
| 尸潮分流 | 按 `GuestShare` 扩成 N 份权重 | `NetBases.TargetOwner` |

### C-3 PvP（可选房间开关，默认关）

| 机制 | 做法 | 风险 |
|---|---|---|
| 阵营 | 每人绑一个 `Fraction`，互相敌对 | 需确认游戏 faction 数量够分；`NetPact` 现在只有二元停战 |
| 掠夺 | 攻破对方基地后按比例夺取对方 ledger | 需要"基地失守"判定从"全灭输"改成"单基地被攻破" |
| 战斗 | 复用原生 `Combat`：把对方小队设为 enemy 目标 | `NetHost` 已有 `SetTarget` |
| 计分 | 存活基地数 + 击杀数 | 新逻辑，纯数据 |

**PvP 的前置**：`NetPact` 的二元停战要扩成 N×N 关系矩阵；否则"谁和谁停战"无法表达。
这是 PvP 最大的改造点，不是战斗本身。

---

## 五、不做的事（明确边界）

- **不做"无上限"承诺**：物理与 CPU 成本决定，写进 README 而不是含糊其辞。
- **不做服务端独立进程**：mod 必须跑在游戏进程里，没有专用服务器。
- **不做跨平台/跨 mod 版本**：`NetSession.ProtoVersion` 已锁版本，多人沿用。
- **不做 PvP 平衡性调参**：先能打，再谈平衡。

---

## 六、本轮的交付范围

1. 本文档（上限论证 + 路线 + 机制表）
2. `NetPeerRegistry`：纯逻辑，可离线测试
3. `NetServer`：多连接接收，保留 1v1 兼容
4. 契约断言：注册表容量/断线/id 稳定性，1v1 不退化

阶段 B/C 需要多轮迭代，本轮不伪装成已完成。

---

## 七、已实装（2026-11-18 更新，替换上面的"交付范围"）

阶段 A/B/C 的地基与玩法都已落地，不再是路线图：

| 能力 | 位置 | 状态 |
|---|---|---|
| 多连接房间（TCP） | `NetServer` + `NetRoom` | 实装，真实双连接验收 |
| **Steam P2P 传输** | `NetSteam`（`INetLink` 抽象） | 实装，免端口转发，靠 Steam 中继 |
| 房间密码 / 封禁 / 踢人 | `NetSession` 握手 + `NetAdmin` | 实装，封禁按 Steam 号持久化 |
| 每座位殖民地 / 钱包 / 基地 | `NetCoop` / `NetTreasury` / `NetBases` | 实装 |
| 尸潮按 owner 分流 | `NetBases.TargetOwner` | 实装（原先只有 1v1 两支） |
| 难度随人数 | `NetDifficulty` | 实装，`1 + 0.5×(N-1)`，上限 4× |
| PvP（原生战斗） | `NetPvp`（`EnemiesProvider.IsEnemy`） | 实装 |
| 掠夺（站基地旁搬资源） | `NetPvp.Tick` | 实装 |
| 围城夺基地 | `NetWar`（5 分钟压制） | 实装 |
| 实体车队贸易 + 伏击 | `NetTrade` | 实装，货在图上，可被玩家/尸群劫 |
| 区域产物差异 | `NetRegions`（5 种辖区） | 实装，每小时产出/消耗 |
| 全房任务（合作目标） | `NetObjective`（3 天一轮） | 实装，全房分奖励 |
| 多页签联机 UI | `NetMenus`（房间/玩家/贸易/管理/关系） | 实装 |

**仍未做**：专用服务器、跨版本兼容、9 人以上（带宽 O(N²) 未解决）、
Steam 大厅的"好友列表一键加入"（当前用房间号/Steam 号手动加入）、自动重连。

**上限口径**：房间容量为 8 人总计，含房主（直连、Steam P2P、中继都经 `MaxPeers=8` 准入）；
远征队模式（共享世界每人一队）可 16 人，但那条线仍未实现。

---

## 八、玩法改造（2026-11-19）

- **默认合作**：`NetPact` 保存的是「战争」而不是「停战」。进房即和平，宣战是一次显式动作；
  贸易目标与和战目标各用自己的光标，互不干扰。
- **事件可追溯**：`NetEvents`（`NetMsg.Event=18`）把袭击者、受害者、数量发到每台机器；
  围城按 5 游戏秒广播 `0/300` 进度，围攻方和防守方都能在面板上看到数字。
- **车队可定制**：货物/数量/回程要求/护送小队/收货人都能在贸易页循环选择；
  护送 handle 走命令附加字段，旧客户端缺字段时按自动选择处理。
- **五辖区闭环**：农 → 油 → 林 → 工 → 医 → 农，每个缺口只有一个供应辖区；
  提示直接写出「缺 X → Y 区的 某玩家」。态势板用 F/O/W/M/D 标记基地所在地。
- **尸潮配额**：不再把一波分给所有基地（`GuestShare` 已失效）。每座基地一份波次，
  轮转分配；`AmountMultiplier = bases × (1 + 0.25×(seats-1))`，上限 12×，
  于是人越多每座基地受到的压力越大，而不是被摊薄。
- **房间结局**：按原版走。2026-11-24 起删掉了自造的「守 21 天 + 3 单胜利」——
  原版 `GameOverController` 自己判 HQ 失守 / 全灭 / 饥饿 / 暗杀 / 清区，
  `NetBasesPatches.HandleHqFallenPrefix` 把「HQ 失守」放宽成「最后一个基地失守」，
  这样一个人家没了不会替全房结束。mod 这边只留战绩统计（天数、任务数、分数），
  在「战报」页查看，不再广播结局页。

---

## 九、哪些 mod UI 伪装成原版、何时可见（2026-11-19 核查）

玩家实际配置 `Multiplayer.Enabled=true`。逐条核对可见性：

| 元素 | 伪装载体 | 出现时机 | 是否受 Multiplayer.Enabled 控制 |
|---|---|---|---|
| 主菜单「联机模式」按钮 | 接管原版被隐藏的 bugReportBtn（原版 MenuButton 外观/字体/交互） | 打开主菜单即可见 | **否** — MenuInject.Apply() 无条件 |
| 暂停菜单「联机」按钮 | 克隆原版 settingsBtn | 游戏内 Esc | 是（在 NetPatches.Apply 内） |
| 时钟面板下的联机状态行 | 注入原生 TimePanelCanvas 的 parent | 联机中、Init 成功后 | 是（NetPatches 写 line） |
| 两个联机面板 | 挂进原生 panelsParent，用 NativeSkin 的原版 sprite/字体/配色 | 点按钮才创建，默认不存在 | 是 |
| 自建 HUD（节气/警告） | 无伪装，自绘 ScreenSpaceOverlay | 进游戏且 Hud.Enabled | 否（独立开关） |

**已修正（用户决定，commit 见 Stage 72）**：主菜单按钮现在跟随 Multiplayer.Enabled。
关掉时 MenuInject.Apply(false) 完全不 patch，原版 ShowPanel() 会隐藏 bugReportBtn，视觉彻底消失；
RemoveAll 还会把借用的按钮文字还原成 prefab 原文并 SetActive(false)，热重载也不残留。

---

## 十、战斗表现同步 / 多基地波次 / 每座位批量化（2026-11-22）

### P2.2 战斗表现一致

新增 `NetMsg.Combat=20`（`NetCombat.cs`）。主机以 5 Hz 发送**变化过**的伤口，满量 96 条/包：
角色 id + `hp/maxHp`（1 byte）+ 死亡位。未变化的角色不发，因此带宽跟交火走，不跟人口走；
每 8 个游戏秒做一次全量校正，防止丢包后永久漂移。

客机按同一 `Character.Id` 找本地角色：掉血走游戏自己的 `Health.SubtractHp`（保留受击表现），
回血走 `SetHp`，死亡走 `Health.Kill`（保留死亡动画与掉落）。主机仍是唯一权威，
客机本地战斗模拟的误差会在下一次同步被覆盖，不再出现「一边流血一边满血」或尸体站着不动。

### P3 多基地尸潮统一结算

`WaveGroup` 增加 `TargetOwner`，随 `NetMsg.Wave` 按座位槽位下发。主机在
`StartAttackingHqPrefix` 把每组指向各自基地后，**再次广播同一波**（`NetHorde.Report`）；
客机 `ApplyWave` 对已见过的波次不再丢弃，而是按 `TargetOwner` 用 `TargetHandler.SetTarget`
把重建的组指向同一个座位基地。这样多基地房间的「谁挨打」由主机统一决定，
不会出现客机把尸潮拉回自己总部的分叉。

### 每座位批量化

- `NetBuild.Site` / `NetAdopt.Claim` 增加 `Owner`，`Tick` 只推进当前座位自己的工地/接管。
  之前每个座位都会遍历全部工地，8 人房等于同一工地被推进 8 次；现在一次只算一次。
- `NetLabor.BeginFrame()` 每帧只反射一次工人位置，`Near()` 改用这份快照。
  过去每个工地 × 每个座位都要重新扫描一遍工人名单，8 人房是 N×S 次反射；现在每帧 1 次。
- `PendingFor(owner)` 供自检/诊断读取每个座位在途的工地与接管数。

回归：Stage 83（战斗同步 6 条）、Stage 84（波次 owner 2 条 + 契约）、Stage 85（批量化 2 条 + 契约），
全量 **381/381**；`compat_check.py` 对 0.26.10.21 通过。

---

## 十一、每帧一次扫描，而不是每人一次（2026-11-22 续）

上一轮把「工地/接管按 Owner 归属」修好了：一个工地只会被推进一次，不再被每个座位各推进一次。
但**扫描**还是 N 份——每个座位都从列表头走到尾，把别人的行 `continue` 掉。8 人房等于同一张表读 8 遍。

现在 `NetBuild.Tick` / `NetAdopt.Tick` 都是单趟：遍历一次，按行自带的 `Owner` 处理，
工地完工时临时切到该座位的钱包把库房并进去，再切回来（调用方可能正处在自己的座位上下文里）。
`NetCoop.CompleteNative` 相应改成「哪个殖民地有这个任务就销哪个」，不再依赖当前座位。

殖民地任务队列仍然按座位跑（`TickJobs` 需要座位上下文），但只在 `NetCoop.HasPendingJobs`
为真时才进这个循环；空房间每帧只多一次字典遍历。

代价与边界：`Tick` 的签名不变（仍返回完工 handle 列表），所以老调用点与断言不用改。
新增 Stage 88（3 条宿主断言 + 1 条源码契约）：两个座位的任务在第三个座位下也能正确销账、
空闲房间 `HasPendingJobs` 为假、`CompleteNative` 不再只查当前殖民地。
全量回归 **385/385**；两次变异（恢复每座位过滤、`CompleteNative` 退回只查当前殖民地）都变红后还原。

## 十二、尸潮随人数变强（已有能力，复核确认）

`NetDifficulty` 早就在 `SwarmSpawner.CreateSwarm` 上挂了前缀：每多一个座位按比例加尸体数
（`PerExtraPlayer`），上限 `MaxMultiplier`；小队数量另按基地数放大（`AmountMultiplier`）。

**2026-11-25 重做了曲线**：原来的 0.5/4 倍和 0.25/12 是**乘法叠加**——4 人 2 基地实际面对
`2.5 × 3.5 = 8.75` 倍单人波次，第 6 天左右就打不动了。现在是 0.12/2.2 和 0.05/1.5，
每基地压力：4 人 ≈ 1.56 倍、8 人 ≈ 2.48 倍。人群靠覆盖和配合变难，而不是靠堆尸体。
宿主断言同时钉住单点值和「每基地不超过 2.6 倍」这条上界。

---

## 十三、让玩家看得懂：三处界面改动（1.2.3）

1. **决策不再靠键位。** 派系诉求、夜间卡片、差事结算原来用「按住 Alt 按数字」，可 Alt 是游戏的
   ClickModifier3、数字是编队键，提示语还写着「放着不管就按最麻烦的算」。
   现在改用游戏自带的 `DecisionPopup`（`DecisionPopupController.Show(text, PopupButtonSettings[], label)`）：
   每条选项一个原生按钮，鼠标点或用游戏自己的数字处理器；另加「按默认处理」，把"不选"变成一个
   明说的选择，而不是威胁。`DecisionPanel` 里已经没有任何 `Input.GetKey*`。
2. **诱饵从 Alt+D 改成按钮。** HUD 左下角会出现「布诱饵」/「撤销诱饵」，只有在选中小队或诱饵进行中
   才出现。按钮是真 uGUI Button（Image + Button + Text），点击回调走 `Delegate.CreateDelegate` 绑
   `UnityAction`，和暂停菜单的按钮同一套做法。
3. **贸易页每个选择器都有 ◀ ▶。** 原来单向循环，值走过了要再点一整圈；现在前后各一键，
   `Wrap()` 负责环绕（-1 → 末项），`StepTradeTarget` 同样支持反向跳过自己。

配套的界面文字：
- 房间页状态行对房主给出三步（复制房间号 → 发给朋友 → 他们自行加入），不再是开房后就消失的空状态引导；
- 态势板去掉辖区字母（原来和实体字母 P/B/Z/H 叠成两套字母表），别人的基地统一用 `#`，
  辖区改成一行「辖区 · 张三=油料区」的白话；
- 尸潮压力从 `x1.4` 改成 `1.4 倍（开局 1.0）`，给出基准。

回归：Stage 89 六条（宿主 4 条：看板单字母表/弹窗文案无键位/按默认处理生效/环绕取模；
契约 2 条：无按键读取 + 双向选择器）。全量 **387/387**。

---

## 十四、第一次实机日志暴露的四个问题（1.2.4）

2026-11-22 16:42 的一次真实启动（bootstrap 1.2.3）留下的日志，每条问题都有时间戳可查：

1. **点「开始联机」之后什么也没发生。** 16:45:47 队列了 host 会话，16:49 城市加载完，
   但日志里始终没有 `hosting on port 7777`。根因：`MapFingerprint()` 用
   `FindType("Gameplay.Map")` 找地图，而真实类型是 **`MapEssentials.Map`**，取不到实例就返回 0，
   而 `TryPendingSession` 用 `MapFingerprint() == 0` 当"城市还没生成"，于是永远等下去，且**一声不吭**。
   现在直接读 `MapEssentials.Map` 的**静态** `Coordinate` / `Bound`（`Map.cs:211/225`），
   不需要容器解析；并且排队超过 10 秒会明确提示"城市还没准备好"，不再让玩家干等。
2. **工地脊柱一直 `incomplete`，每 2 秒重绑一次。** `NetBuild.Bind()` 把 `Structure.StateMachine`
   当属性取（它是字段）、把 `AdjustToTerrain` 在基类上取（它只在 `PlaceableProductionObject`）、
   按"参数个数 == 1"找 `ChangeTo`（实际两个参数）。三条都让 `_bound` 为假 → B 侧工地全部被拒。
   与 1.2.1 修 `NetWorld` 时是同一族错误，这次把 `NetBuild` 补齐（含按实例类型解析地形贴合）。
3. **暂停菜单的「联机」按钮每 3 秒被重新注入一次。** `TickPlace()` 把 `_pendingClone` 置空后，
   存活检查 `Alive(_pendingClone)` 得到 null → 认为按钮死了 → 重新注入。现在把已入位的克隆记在
   `_placedClone`，存活检查读它。
4. **原生时钟行是方块字，字号也没生效。** 日志两条：`fontSize <- Int32, got Single`（TMP 的
   fontSize 是 float，传了 int）和 `no TMP font asset`（运行时 `CreateFontAsset` 构造失败）。
   改成 14f，并优先**借用同一面板里原生文本的字体资产**——那才是确定含本语言字形的资产。

顺带把面板状态行补成"等待开局（房主）/已在监听：端口 N · 还没人进来"，不再只有一句"未连接"。

回归：Stage 90 三条契约（指纹走静态成员且新名优先、工地按字段读状态机、时钟行 float 字号 + 借字体），
全量 **390/390**，兼容门禁 PASS。变异：把指纹换回旧类型名 → 兼容门禁与契约变红；把
`StateMachine` 退回 `GetProperty` → Stage 90 变红。均逐字节还原。

---

## 十五、同一份日志里另外四处（1.2.5）

1. **俯瞰/塔楼视距整层是死的。** 日志 `overwatch unavailable: view-range consumer not found`。
   根因不在"消费者"：`OverwatchSystem` 用 `GetMethod("GetHeight", Public|Instance)` 找
   `Structure.GetHeight()`，而它是 **protected virtual**（`Structure.cs:771`）→ 返回 null →
   `PrepareMembers()` 为假 → 白昼/夜间视距加成和塔楼加成从未挂上。
   改成 `Public|NonPublic|Instance`，整层才能 armed。
2. **联机面板所有文字都是默认字号。** 日志 `ui: label size did not take | fontSize <- Int32, got Single`。
   `NetMenus` 给 TMP 的 `fontSize` 传了 int（`MenuInject` 早就转了 float，这里漏了）。
3. **一进房就被宣布"交战"。** HUD 和态势板读的是 `NetPact.Truce`（全局开关，默认 false），
   而真正的判定是配对矩阵 `WarPairs`（默认为空 = 和平）。于是两个朋友刚连上就看到"交战"，
   实际上互不攻击。新增 `NetPact.AtPeace`（矩阵为空），HUD 改读它。
4. **开房失败没有任何反馈。** 端口被占用时只写一行 WARN 就 return，玩家以为"点了没反应"。
   现在弹提示「端口 N 没开成（可能被占用）」并更新状态行。

另外把 `ready` 行里的 `hud=0` 改成 `hud=pending/on`：HUD 是在进图后才创建的，
原来那行会让日志读起来像"HUD 没起来"。

Stage 91：宿主 3 条（新房间=和平 / 宣战翻转 / 恢复和平）+ 契约 2 条（俯瞰绑定可见性、
面板字号与开房失败提示、HUD 读矩阵）。全量 **393/393**。变异：`GetHeight` 退回 public-only、
HUD 退回全局开关，两次都变红后还原。

---

## 十六、把联机配置砍到最少，并修掉一批"看着能用其实骗人"的 UI（1.2.6）

用户反馈：开房和加入都太复杂，联机 UI 还有误导。查下来不是"步骤多"，而是**收集了四个输入框，
其中两个根本没有消费者**：

1. **房间密码是 placebo。** `NetSession` 有 `RequiredPasswordHash` / "wrong password" 的协议结构，
   但全工程没有任何 `SetPassword()` 调用链。玩家填了密码，房间其实谁都能进。
2. **房主 Steam 号是 placebo。** `NetMenuConfig.Refusal()` 还会因为填了 Steam 号就**豁免 IP 校验**，
   可 `JoinRoom()` 永远 `NetSession.Join(HostIp, Port)` 走 TCP。填了合法 Steam 号的玩家会被放行，
   然后连到默认的 `127.0.0.1`——自己的机器，必然连不上。
3. **房主分享的"房间号"根本 dial 不通。** 有 Steam 时给 Steam id（不是地址）；没 Steam 时给
   `HostIp:Port`，而 `HostIp` 默认 `127.0.0.1`（在客人机器上是回环）。主菜单和暂停菜单都写着
   「复制房间号发给朋友」，这句话从一开始就是假的。
4. **客人看到的"房间号"是自己的座位名。** `RoomCode` 在非房主分支返回
   `NetPeerRegistry.NameOf(_session.MyOwner)`，客人复制自己的名字发给朋友，当然进不来。

修法不是加说明，是删掉假能力：

- `NetMenuConfig.Draft` 删除 `Password` / `SteamId`，删除 `ValidSteamId()`；
  `Refusal()` 对加入一律要求合法 IPv4；`Mutations()` 只写 `Enabled` / `HostIp`（客人）/ `Port` /
  `PlayerName`。游戏配置里残留的两个死键也已清掉（备份 `modpack.json.pre-simplify`）。
- `MenuInject`：面板从四个输入框减到两个，且**按角色显隐**——开房只看到端口（一般不用改），
  加入才看到地址与局域网发现。给出的提示就是「开房不用填，只有加入时才需要」。
  「用找到的房间」现在**一次填入 IP 和端口**（原来只填 IP，端口还得手填）。
- `NetPatches.RoomCode`：房主用 `Dns.GetHostAddresses` 取首个非回环 IPv4，拼成 `IP:端口`；
  客人直接返回空，暂停菜单改为「你是加入者：房间号向房主要，不用复制」。

同批修掉的其他误导：

- 态势板/HUD 的"和平"不再写成"休战"（新房间不是停战，是本来就没打）；态势板也改读
  `NetPact.AtPeace`，不再用默认 false 的全局开关，单人房不会显示"交战"。
- 客人掉线提示由「检查网络后重新开房」改为「回主菜单重新加入房间」——客人本来就不能开房。
- 自动加载房主城市失败时补提示，不再让玩家对着「正在加载…」一直等。
- 自检页：静态占位「扫描中」改为「已接管原版建造层」；删掉内部代号「B 的钱袋」「句柄 N」；
  人数补「（含你）」；「斜杠项」改为与实际符号一致的「－ 号项」。
- 暂停菜单房间页原来「基地」和「房间号」两行几乎重叠，重排了行距；房主不再显示会被拒绝的
  「态势板」和「认领」按钮；关系页行内按钮由「和战」（点一下直接宣战）改为「选为对手」
  （只选中），宣战/停战统一由下方按钮执行。
- 任何 `PushNotice`（含开房失败）现在也会出现在联机面板的状态行，不再被阶段状态覆盖。

回归：新增 Stage 51 一条（按角色显隐 + 发现填两边）、Stage 66 两条（死字段不得回来）、
Stage 93 三条（房间号可 dial、误导文案清除、加载失败/掉线提示）。改写 Stage 45/31/51/66/91
中受影响的旧断言。全量 **402/402**，HARNESS PASS，兼容门禁 PASS。

变异测试（每项都先变红再逐字节还原）：

| 变异 | 变红的断言 |
| --- | --- |
| `Mutations()` 重新写回 `Password`/`SteamId` | Stage 51 mut51 + Stage 66 ×2 + harness，共 4 条 |
| `Refresh()` 不再按角色隐藏字段 | Stage 51「host sees no guest fields」 |
| `RoomCode` 退回 Steam id / 自己座位名 | Stage 93「room code is dialable」 |
| 态势板退回 `NetPact.Truce` | Stage 91「room reads as peace」 |
| `NetView` 退回「休战」 | harness Stage 31 |

部署：`--force` 重装的 DLL md5 由 `0b6b6863` 变为 `55c89b53`（与 `bin/` 一致），
`--verify PASS`，配置 `NpcAi` 段保留、Multiplayer 只剩 6 个有效键。

---

## 十七、把服务器从备份盘改成联机大厅（1.2.7）

用户诉求：那台海外服务器不再用来备份；开房后给一个房间号/房间名，客人打开联机页能直接搜到并加入。

**架构**：服务器只做目录，不中转游戏数据。`POST /api/room` 存「房间名/房间号 → 房主地址:端口」，
`GET /api/rooms?q=` 供客人搜索；客人拿到地址后仍走原有 TCP 直连房主。服务器 347ms 延迟只影响查房，
不影响战斗手感。TTL 90 秒 + 30 秒心跳保活，token 防别人踢房，每 IP 最多 3 房。

**部署**：`modpack/tools/lobby_server.py`（纯 Python 标准库）→ 服务器 `/root/ifz-lobby/`，
tmux `ifz-lobby`。服务器 8080 被平台 HTTPS/Bearer 网关占用（HTTP 400/401），
改用出站 `cloudflared tunnel --url http://127.0.0.1:8080`，tmux `ifz-tunnel`，
公网地址 `https://forgotten-bacterial-dealers-person.trycloudflare.com`。
这是 **quick tunnel 临时 URL，重启可能变化**；长期稳定需要 named tunnel/固定域名。

**客户端**：`modpack/src/NetLobby.cs` 负责注册/搜索/心跳/注销，全程 fail-open；
`MenuInject` 加入房间名输入、房间号显示、搜索框和 5 行房间列表；
`NetPatches` 在开房成功后注册、关房时注销。配置 `Multiplayer.RoomName` / `LobbyEnabled` / `LobbyUrl`
可覆盖大厅地址，无需重编译。

**本轮实测的关键坑**：quick tunnel **不透传 `CF-Connecting-IP`**，服务端看到的来源是 `127.0.0.1`，
导致所有房间都登记成回环地址，客人搜到后连的是自己。修法是客户端上报自己首个非回环 IPv4
（`NetLobby.DialableIp(LanAddress())`），服务端仅在来源为回环时采信 `body.ip`
（正常直连的来源地址仍不可伪造）。本地带 header 测试曾返回正确公网 IP，但经隧道无效，
所以不能依赖 Cloudflare 头。

**边界**：大厅只告诉客人房主地址；房主在 NAT 后且未做端口映射时，客人仍无法直连。
彻底解决需要 relay 或 STUN/TURN，当前未做。配置默认值即语义，大厅不可达时房间仍可在局域网被发现。

**验收**：回归 **409/409**（新增 Stage 94 共 15 条）；公网端到端 10 步全过
（注册→按名字搜→按号码搜→心跳→人数/城市更新→错误 token 拒绝→注销→列表清空）；
> **后续更新**：quick tunnel 已死亡，2026-11-23 改用平台分配的固定端口直连，见第十八节。
> 本节的 Cloudflare URL 与 8080 网关说明已过时，仅供历史追溯。

变异测试两处（回环校验、地址上报）共 3 条断言变红后逐字节还原。
**另一个坑**：`config/modpack.json` 是 `build_presets.py` 生成的，回归每次都会重新生成，
手改模板必被覆盖。正确修法是改生成器 `MULTIPLAYER` 字典（四个 profile 都加
`RoomName`/`LobbyEnabled`/`LobbyUrl`），并加契约断言防回退；改完配置**必须重编译**，
因为配置是 DLL 嵌入资源。最终 DLL md5 `52aea5503de0d81b771bae990fbc08dc`，游戏目录与 `bin/` 完全一致。
按用户意图删除了 `lan-backup` 的 `Taixu-SG` profile，备份只保留本地 `C:\\backup`。

## 十八、固定端口直连大厅（1.2.7，2026-11-23）

quick tunnel（临时 URL）重启即失效，最终实测 HTTP 000 死亡。named tunnel 需要账号证书，
且 Cloudflare 免费域名在国内有 DNS 污染，部分玩家不开加速器就到不了。改走**平台分配的固定端口**。

**沙箱真相**：这台服务器不是普通云主机，而是 proot 沙箱 + 自定义 `altare-sshd`
（`/etc/hosts` 为 `sandbox`，内网 `172.18.x`，公网 `109.122.207.140`）。关键机制：
- `SERVER_PORT` 环境变量决定 SSH 监听端口，是**建实例/重启时才写入**；面板"网络"页改主端口后
  **必须重启实例**才生效（改完立刻查 env/进程仍是旧端口，不是缓存，是没重启）。
- 面板只能分配"对外门牌"，**没有**"外部端口→内部目标端口"的配置项。
- 8080 被平台 HTTPS 网关占用；新端口在未放行前返回 `upstream connect failed ... os error 10061`。

**突破**：用户把主端口从 31531 改到 28401 并重启实例后，`SERVER_PORT=28401`，SSH 迁到 28401，
**31531 空出来且网关直通**。实测在 31531 起 HTTP 服务，外网 `http://sg-sgp12.tryaltare.ai:31531/`
与 `http://109.122.207.140:31531/` 都直接命中内部服务。于是大厅服务改用
`IFZ_LOBBY_PORT=31531 python3 /root/ifz-lobby/lobby_server.py`，tmux `ifz-lobby`，
对外固定 URL = `http://sg-sgp12.tryaltare.ai:31531`（**注意是 http，不是 https**）。

**公网端到端全过**：注册（返回房间号）→ 按号搜 → 心跳（body 带 token，人数 1→3 更新）
→ 删除 → 列表清空 → health。服务端 `lobby_server.py` md5 与本地一致
（`d3f2eadd5fa906f07db93cce0f9d56f7`）。中文房间名用 Windows curl 直发会失败（GBK 编码），
游戏客户端走 UTF-8 不受影响。

**配置与 DLL 同步**：大厅 URL 三处改动——`NetLobby.DefaultUrl`、`build_presets.py` 的
`LOBBY_URL`、游戏目录 `IFZ.ModPack/modpack.json`；版本号 `ModPackInfo.Version` 统一为 1.2.7
（原源码 1.2.5 与文档 1.2.7 不一致，验收脚本会报出来）。回归 **409/409** 全绿
（Stage 94 URL 断言从旧 Cloudflare URL 改为新固定 URL）；新 DLL md5
`4cca20b52129d23b49ad8767bea5fb90`，游戏目录与 `bin/` 一致。

**重大部署坑（务必记住）**：`install.py --force --sync-config --verify` 报 `VERIFY: PASS`，
但游戏目录 DLL 与配置**根本没被覆盖**（md5 仍是旧值、URL 仍是死的 Cloudflare）。
提权重跑也一样——不是沙箱写重定向。根因在 install.py 的 `--force` 分支：先 `uninstall(args)`
还原旧文件，再 `install(args)`，但 copy 未真正生效。**最终用手动 `cp -f` 才同步成功**。
结论：`--verify PASS` 后**必须 md5 复核**，不一致就直接手动 copy DLL + 同步 `modpack.json`。
此 bug 待修。

**沙箱无开机自启**：tini + entrypoint，无 cron/systemd/rc.local，服务器重启后大厅服务不会自动拉起。
重启后需手动执行 `IFZ_LOBBY_PORT=31531 python3 /root/ifz-lobby/lobby_server.py`。

**验收脚本**：`modpack/tools/check_live_log.py` 只读日志、只看最后一次 bootstrap 之后的信号，
避免多次启动叠加造成假绿。默认路径 `%USERPROFILE%\AppData\LocalLow\JutsuGames\Infection Free Zone\IFZ.ModPack.log`
（Unity persistentDataPath 在 LocalLow，不是 LOCALAPPDATA）。支持 `--log/--expect/--role host|guest|solo`；
大厅项缺失标注"环境未就绪，非代码 bug"。已双向验证（旧日志报红、合成 1.2.7 日志报绿）。

## 十九、座位绑定身份，不再按名字认人（1.2.8，2026-11-23）

**问题**：座位表只按显示名字复用。生产环境 `NetSession.PlayerLabelSource` 从未赋值，所有客人都叫
`survivor`。两个真人在线时第二个会顶掉第一个（已由「只复用离线座位」堵住）；但只要有人掉线，
下一个同名新人仍会接手他的钱包、基地和兵，掉线者回来反而被分配到新座位。

**修法**：座位除名字外再记一个 `Key`（稳定身份）。

- `SteamBridge.Identity(dir)`：有 Steam id 就用 Steam id；没有（离线或非 Steam 启动）就在
  `IFZ.ModPack/client-id.txt` 生成并持久化一个 `c<guid>`，重连读回同一个值。
- `NetSession.Hello` 尾部追加 `ClientKey`；主机 `HandleHello` 优先取 steamId、否则取 clientId，
  作为 `SeatFor(name, identity)` 的第二个参数。
- `NetPeerRegistry.JoinLocked` 只按 `Key` 认人：同 Key 回原位（允许改名）；完全没有 Key 的老客户端
  才退回「离线且无主」的同名座位。带 Key 的新人永远拿新座位。
- `NetCmd.EncRoster` 在停战对之后追加一段座位 `Key`；`DecRoster` 先按 wire 顺序读完全部条目再过滤
  空位，避免尾部错位。旧版本读到这里就停，本身不会错位，但版本号升到 **1.2.8** 强制两端一致，
  防止不带身份的旧客机混进房间。

**验证**：宿主新增三条断言——新人不能继承掉线座位（变异后报 `alice=p0 newcomer=p0`）、
同身份改名重连回原位（变异后报 `back=p2`）、roster 往返保留 Key（变异后报 `keys=,`）。
契约四条覆盖 SeatFor 签名 / Hello 尾部 / roster 尾部 / 版本号。回归 **419/419**。
新 DLL md5 `8eff0f439d931185cc9a48a9c8e32357`，已手动部署到游戏目录并复核一致。

**仍未覆盖**：完全没有 Steam、且 `IFZ.ModPack` 目录不可写时，`Identity` 退化为进程内随机 id，
该次会话重连会拿新座位——但不会串到别人家当。

## 二十、Steam P2P 接线：开房不再需要端口映射（1.2.8，2026-11-23）

**背景**：联机大厅只做地址簿，数据是客机直连房主。房主在 NAT 后面又没做端口映射时，客人进不来——
这就是"有大厅为什么还要配 NAT"的答案。主流游戏"开房即连"靠的不是大厅，而是中继/打洞：
Steam 游戏用的是 Valve 的 SDR，主机不用碰路由器。

**零件本来就有，只是没接**：`SteamBridge`（反射绑定 Steamworks 的 P2P API）、
`SteamP2P`（分块/重组/心跳/RTT/按 SteamID 分发）、`SteamLink : INetLink`，
并且 `AllowP2PPacketRelay(true)` 已开——打洞失败会自动走 Valve 中继。但 `HostRoom` 只监听 TCP、
`JoinRoom` 只拨 ip:port，所以这套代码一直是死代码，表现为"必须配端口映射"。

**接线**：

- `NetPatches.Tick` 每帧 `SteamP2P.Pump()`，两个角色都要（链路超时和 RTT 都靠它）。
- `ServiceSteamAccepts()`：主机把 `TakePending()` 拿到的 Steam 链路包成 `NetSession`，
  与 TCP accept 共用同一套座位分配（`SeatForPeer`）。
- `JoinRoom`：地址栏是 SteamID（15~20 位数字）且 Steam 可用 → `SteamP2P.Connect` + `JoinOn`；
  否则仍走 TCP，Steam 不可用或连接失败时自动回退。
- 大厅：注册带 `steam` 字段（服务端 `_clean_steam` 校验），搜索返回；点「选」时若本机也有 Steam，
  优先填 SteamID 而不是 IP。
- 地址栏接受 IP 或 SteamID，仍拒绝 `127.0.0.1` 和垃圾输入。

**效果**：双方都是正版 Steam 时，房主开房后朋友在联机大厅搜到、点「选」、进游戏即连，
房主不用在路由器上开端口。Steam 打洞失败时自动走 Valve 中继（延迟略高但能连）。

**限制（必须说清）**：

- 只对 Steam 版有效。盗版/离线启动 `SteamBridge.Available=false`，仍走 TCP，需要端口映射或同一局域网。
- 双方都要有 Steam 且已登录。
- 中继流量走 Valve 的免费网络，极少数情况下会被限速。

**验证**：回归 **439/439**；`Stage 97` 六条契约钉住 Pump / accept / join / relay / lobby / UI 六处接线，
并用变异测试确认（断开任一处，对应契约变红）。服务端已部署到 `sg-sgp12.tryaltare.ai:31531`
（md5 `962110e22f5e5fe71fbf6b4c982f0535`），公网 E2E：注册带 steam → 搜索返回 steam →
乱填 steam 被丢弃 → 删除，全过。

## 二十一、两台大厅 + 8 人中继：没 Steam、也开不了端口时的兜底（1.3.0，2026-11-24）

**为什么还要做**：Steam P2P 只覆盖正版，端口映射只覆盖愿意折腾路由器的房主。
剩下的人（盗版 + 不会开端口）此前只能挤在同一 WiFi 下。

**为什么能在这台机器上做**：沙箱只开放一个端口（31531），中继不能另起裸 TCP 端口，
只能复用 HTTP 的 `CONNECT` 隧道。实测网关放行：`CONNECT /relay?room=CODE&role=host` 返回 200
之后，这条 socket 就是双向裸 TCP，帧格式与直连完全一致（`NetLink` 原样复用，上层无感）。

**多节点选路**。客户端通过 `GET /api/servers` 获取允许的节点，用 `NetLobby.DefaultUrl` 引导和兜底。

- 房主在各大厅登记同一个房间。各台使用不同的租约和房间号，房主生成的中转码相同。搜房、查座、登记、保活和注销共用 HTTP 连接池。
- 客户端按 `world_id` 和 `room_id` 合并房间。`GET /api/rooms` 的 `relay_free` 只统计本节点已就绪且未配对的通道。空位提示与响应耗时按节点保留 10 秒，有空位时优先尝试响应最快的一台。
- 只有一条线路时直接发起 CONNECT。多线路下手填码、旧目录、重连或没有新鲜可用提示时，并行查询 `/api/relay?room=CODE`。第一台确认有空位即可发起 CONNECT。握手期间继续接收备用节点的查座结果，失败时优先切换到已确认有座的节点。每次只建立一个客人隧道，接通或退出即取消剩余查询。
- 房主每 30 秒保活，人数或中转线路改变会提前触发更新。最多同时更新三台大厅。某台故障时，只有原登记大厅均未回应的旧房间才保留为待核对，最长保留 90 秒。点击后须先重新确认开房身份。
- 90 秒内连续两次 HTTP 超时会将节点降权 60 秒。收到响应后立即恢复，玩家取消查询不计入超时。大厅查询耗时和实际对局 RTT 分别统计。

**结构（slot 模型，避免多路复用）**：

- 房主最多向三台大厅各预留 7 条 host 隧道。每台服务器由 `IFZ_RELAY_SEATS` 限制通道数量，默认 7 条。
- 客人用 `role=guest` 连同一个码，服务端按顺序挑一个还没配对的 host 槽位，1:1 配对。
- 配对后两个方向各一个线程搬运（`_relay_pump`），任一端断开就把两端一起 `shutdown`。
- 收到首条客人消息后房主才为该 `NetLink` 分配 `NetSession`。TCP 写线程优先处理握手、心跳、指令和聊天，最多连续处理 8 帧后为排队的世界数据留出发送机会。世界数据和 `BaselineReady` 保持先后顺序，已开始传输的单帧会写完再切换。

**人数上限是协议，不是带宽**：

- 每个客人的 delta 上限是 400 单位 × 14 字节 × 10Hz ≈ **56KB/s**，而且世界单位总量固定、
  不随人数增长；7 个客人合计约 3.1Mbps，两台分摊后每台 1.5~2Mbps。
- 真正的天花板是 `NetPeerRegistry.MaxPeers = 8`（含房主），也就是 **7 个客人、8 人局**。
- 想再往上必须改座位表和广播逻辑，加服务器解决不了。

**UI**：

- 地址栏接受三种：IP、Steam 号、6 位房间号（中转码）。
- 大厅列表标记 `Steam` 或 `可中转`；点「选」按 Steam → 中转 → IP 的顺序自动填。
- 开房提示：大厅可用给房间号；大厅不可用给中转码或 Steam 号。

**限制**：

- 最多 8 人（房主 + 7），这是协议上限。
- 延迟多一程：国内 → 新加坡/瑞典 → 房主。
- 中转码随机 6 位，房主重启会变；只有大厅不可用时才需要手动发给朋友。
- 盗版可用，前提是双方都能连到两台中的至少一台。
- **服务器出站不是瓶颈，中国出口才是**：晚高峰本机到两台都只有 10~25KB/s，而容器自己
  下载 Cloudflare 有 75Mbps。人数上限要按时段看，不能拿一次白天测量当承诺。

**验证**：

- 单机 Python E2E（`relay_seats_e2e.py`）：4 座位、第 5 条 host 409、第 5 个 guest 404、
  双向转发、槽间隔离、房主退出清理，16/16。
- 跨机 E2E（`dual_host_e2e.py`）：两台各 2 座位、同码、占掉 A 后新客人按空位排到 B、
  字节过隧道、关掉 A 只影响 A，14/14。
- 客户端 `Stage 99`：`TunnelSync` 对一个本地假 relay 完成握手与帧往返。
- 契约 `Stage 98` 七条 + `Stage 100` 七条；三个变异（排序方向、只开第一台、只试第一台）
  都让对应契约变红后才还原。
- 回归 **453/453**；服务端 md5 `6fa5129b265c68b4472b2505f532c02e`；DLL md5
  `92a818b9ab02cd7cba8f91930d633453`。

**踩到的坑（已修）**：房主在客人来之前关掉游戏时，服务端 `ready.wait(300)` 不会被唤醒，
座位要占满 5 分钟——表现为「房主早关了，客人还能 200 连进去然后卡死」。
现在等待期间每秒用 `MSG_PEEK` 看一眼 socket，读到 EOF 立刻释放座位（`Stage 98` 有契约钉住）。

---

## 二十二、难度重做 + 全房里程碑 + 开局保护（1.3.0，2026-11-25）

**为什么**：难度被反馈过高；而删掉自造的 21 天胜利之后，房间也没有继续玩下去的理由了。

**难度（三个数字，不重写系统）**：

| 项 | 原值 | 现值 | 理由 |
| --- | --- | --- | --- |
| 每组尸体数随人数增长 | 0.5/座位 | **0.12/座位** | 和下一项是乘法叠加 |
| 每基地小队数增长 | 0.25/座位 | **0.05/座位** | 叠起来 4 人 = 8.75 倍单人波次 |
| 夜袭概率（complete） | 18%/小时 | **12%/小时** | 6 小时窗口约 55% 每晚来一次 |
| 夜袭概率（hardcore） | 30% | **22%** | 硬核仍明显更硬 |
| 枪声热度对夜袭的加成 | 0.004/点，上限 0.30 | **0.003，上限 0.20** | 打得多不等于必然被围 |

结果：4 人每基地 **1.56 倍**、8 人 **2.48 倍**（原来 4.4 / 4.6 倍）。

**全房里程碑**（`NetMilestone`）：第 3/7/14/21 天，全房每人一份补给。

- 走 `NetCoop.Gain`，和全房任务同一条发放路径，不另养一套经济代码。
- 通过 `NetEvents`（`Event=18`，新 kind `Milestone=10`）广播；**旧客户端走 default 分支照样能读**，所以不动协议版本。
- `Tick(day)` 返回本次跨过的**所有**里程碑：读档从第 2 天跳到第 9 天会补发第 3 和第 7 天——少发一个看起来就像 bug。
- 进度存进殖民地存档（`CoopSave.Milestone`），否则读档能反复领补给。
- 房间页把它和全房任务挤在同一行，不新增布局。

**开局保护**：本局前 **48 游戏小时**不排夜袭、也不触发「安静太久强制来一波」。
基准是游戏时间本身，所以读档到第 5 天不会重新拿到缓冲。

**验证**：回归 **461/461**。Stage 65 改成温和曲线并加「每基地不超过 2.6 倍」上界，
Stage 102 新增 7 条里程碑断言，Stage 11/13/77 的时间轴推过保护窗口（断言本身没放宽）。
三个变异（曲线改回 0.5、保护改 0 小时、里程碑不发奖励）都让对应契约变红后还原。
DLL `bfd6774d1a61fbf8b218d1bc2b7001dd`。

---

## 二十三、车队围困与救援 + 车库决定运力（1.3.0，2026-11-25）

**为什么**：车队原来一见面就扣 30% 货，玩家看到提示时已经结束了，除了事后骂一句什么也做不了；
而「车辆」在整个 mod 里一次都没被读过——`VehiclesController` 零引用，车队其实是步兵小队在走路。

**围困—救援（新玩法）**：

- 敌对小队靠近只**开围**，不动货（`StartSiege`）。
- 被围 **45 秒**（`RescueWindow`）内，任何友军小队——自己的或接货方的，不含车队本身——
  进入 **90 米**（`RescueRadius`）就破围：货一件不少，加 6 点战功，全房广播。
- 没人来，撑过窗口才按老规矩扣 30%（`Seize`）。
- 被围状态写进存档：读档回来还在窗口里，就还有时间赶过去。
- 事件走 `NetEvents`（`Besiege=11` / `Rescued=12`），提示里带**坐标**，队友知道往哪跑。

结果：伏击从「抽税」变成「一次要应约的战斗」。老玩家现在会问「谁去接应」，
而不是「又被扣了多少」。

**车库决定运力（车辆系统第一次真正参与）**：

- `Dispatch` 通过反射读 `Controllers.VehiclesController` 的 `Vehicles`，
  数出**基地 150 米内**、没被遗弃（`Owner != null`）的车。
- 有车：一趟最多 `MaxCargo`（500）。没车：`FootCapacity`（150），提示「造一辆车，或者分两趟」。
- **读不到车库就按整车放行**（返回 -1）。一次反射失败绝不能把所有人的贸易砍成徒步——
  这条降级路径有契约（`Stage 103 an unknown garage never halves trade`）。

**一个设计错误的记录**：最初想在 `Escort` 上做「护卫减免」（有护卫只丢一成）。
实现时才发现 `Dispatch` 指定 escort 后**只在 escort 里挑运输队**——护卫和车队是同一支，
减免永远走不到（有护卫的每次伏击都变成毫发无损）。所以删掉 `EscortShare`，
把保护的含义改成「另派一队去接应」，这也更符合玩法直觉。`EscortGuard` 字段保留只为旧存档可读。

**验证**：回归 **461/461**。Stage 67 三条重写成「围困期不扣 / 友军救回 / 无人来才扣」，
Stage 103 六条覆盖开围、救援、扣货、运力降级。变异「`RescueWindow` 改 0」让前两条立刻变红
（货被秒扣到 70），还原后恢复。DLL `e7b6702e9b4b43662587a2ff16f1c731`。

---

## 二十四、联机层四处补强（1.3.0，2026-11-25）

**断线自动重连**：客人链路断掉后按 **2/4/6 秒**退避重试，最多 3 次；服务端本来就保留断线席位
（`NetPeerRegistry` 按身份认人），缺的只是客户端这一半。原来掉线只能退回主菜单重新搜房进图。
主动退出（`Leave(..., byPlayer: true)`）、换图、mod 重载都不触发；`_hosting` 在拆解前捕获
（`wasHost`），否则房主会把自己当客人重连。

**delta 三档距离**：过去只有两档——基地 **300 米**内每 tick、其余每 3 tick。
现在多一档 **600 米**内每 2 tick，近处流畅、中距离够用、远处省带宽。

**delta 强度随帧预算**（`TuneForFrame`）：>33ms → 远处每 8 tick、一包 220 单位；
>25ms → 5 / 300；>20ms → 4 / 360；否则 3 / 400。
**基础 10Hz 刻意不动**：接收端插值按固定 `SendInterval` 推算，改间隔会让预测抖成橡皮筋。
能省的只有「单位集合」，不是时间轴。

**大厅列表带延迟**：`Request` 用 `Stopwatch` 记往返，`Search` 把结果写进每个 `Room.Ping`，
行文案变成 `3人 · 46ms · 可中转`，超过 200ms 标「慢」。玩家原本是盲选房间、连上才知道卡。

**验证**：回归 **473/473**（+12）。行为断言直接测 `TuneForFrame` 三档与 `BuildDelta` 的降频：
远处 `sent=2/6`、中距离 `sent=3/6`。两个变异（阈值改 999、`tier` 恒 0）分别让对应断言变红
（后者 `sent=6/6`），用文件备份还原而非 `git checkout`。
DLL `ba49c5979a4f77d0c48f2137648e1cd0`。

---

## 二十五、掉线不拆家 + 三处溢出（1.3.0，2026-11-25）

**最严重的那个**：`HandlePeerLeft` 在链路断掉的瞬间就 `NetBases.Abandon` + `NetPact.Forget`，
把客人的基地和停战全拆了。也就是说——**重连功能本来是白做的**，接回来是个空座位。

现在断线走宽限：`ReconnectGrace = 90s`，只摘连接，席位/基地/停战都留着；
客人自己的重连循环（2/4/6 秒，最多三次）几乎总能赶在窗口内。
超时才 `RetireSeat`（真正清理），回来的人在 `OnActivated` 里撤销计时。
区分「掉线」和「主动走」靠 `IsDrop(reason)` 的前缀判断（`connection lost` / `could not reach peer`）。

**重连 HUD 卡死**：成功后没有任何代码清那行，屏幕上会永久挂着「正在重连 3/3…」。
现在成功即清、提示「重连成功」，断开原因跟着每次尝试一起显示，不再被下一帧覆盖。

**大厅行与按钮重叠 90px**：文字框从 -160 铺到 270，按钮却在 190 起——文字盖住半个「选」。
加延迟列后更糟（实测 507px）。现在文字收到 270、按钮让到 280 并缩到 60 宽，
房名截 4 字、分隔符用空格代替「·」，最宽一行（长名 + 240ms慢 + 中转）**403px / 430px**。

**座位行溢出**：名字是玩家自填的，8 字名字加里程碑会撑到 572px 以上（容器 520）。
名字截 6 字，里程碑文案缩成 `里程碑 7天`，实测 **442px / 520px**。

**验证**：回归 **479/479**（+6 条 Stage 105，覆盖宽限保留、到期清理、回归撤销、HUD 收尾、两处布局坐标）。
DLL `fa2d5308838e370ccc35fdc9d6d6eee7`。
