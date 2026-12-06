# 客机入房与外交/合作权限交叉审查 25

## 审查基线和范围

- 日期：2026-12-06；审查代码来自 `C:/Users/Administrator/Desktop/IFZ/ifz-mod-dev` 当前共享工作树。起始 HEAD 为 `5cae287`，工作树已有大量未提交协作修改；本报告只描述本轮实际读取和编译的当前树。
- 路径：主菜单加入 → `NetSession` Hello/签名证明/Welcome → 自动加载房主城市 → WorldReady/初始基线 → 总部选择/房主确认 → 客机可操作门禁；以及命令授权 → 房主执行/反馈 → 房间或殖民地状态。
- 交叉检查：总部丢失/替换期间的确认状态；结盟、全房管理操作、单向赠送和往返贸易的客机权限；聊天广播、拒绝回执和旧房间回执隔离。
- 原料：仓库现有 `decompiled/Ifz` 与 Steamworks 语料；未重新反编译，没有访问游戏安装、Steam、真实服务器或玩家存档。
- 文件：未修改任何生产源码。只新增本报告、`.hunt/full-mod-audit-136-20261205/guest-cross25/GuestCross25Probe.cs` 和它独立的工程、日志；没有改 `RuntimeHarness`、公共回归入口、`NetUnits`、共享构建产物、manifest 或版本号。没有提交或推送。

## 确认缺陷

### GX25-01 / HIGH：车队命令能在收件人不知情时扣走其物资

- **位置：** `modpack/src/NetCmd.cs:1277` 的 Trade 分支；`modpack/src/NetTrade.cs:172` `Dispatch`、`:379` `ArriveOutbound`。
- **可达链：** 已签名的客机发送 Trade(target, cargo, wantResource, wantAmount) → `Wire` 按该连接 owner 进入 `NetCoop` → `Dispatch` 只验证资产存在、运输队/余额与数量 → 车队送达后先将 sender 货物加给 target，再把 target 的 `wantResource` 扣出并装入回程车。命令没有检查 target 在线或确认交易的状态。UI 的“带回货物”只是请求方单方选择。
- **根因：** 单边 Trade 命令同时携带双方的扣款与收款决定；接收资源扣款发生于发件人控制的运输到达回调，不经接收人的命令或授权。登录身份签名只证明发件人身份，没有证明收件人同意。
- **玩家结果：** 对在线或离线玩家的独立库存发起交易，在对方没有点击、确认或当前不在线时直接扣款。重建的生产命令探针中，收件人的 `res_ammo` 从 500 降为 0，发件人回程收到 500；一次送出物资为 1。
- **最小红测：** 用普通已签名客机经 `NetSession`/`Wire` 提交一笔 request；分别让收件人在货物送达时在线和离线，断言在对方授权/确认前其 purse 不变、发件人没有收到 return cargo。当前独立红测两个可达分支都失败。
- **修复边界：** 在执行回程取款前建立由 target 本人授权的可验证步骤；仅依据 UI 隐藏按钮不足以授权。离线接收人的策略需要同样明确，不能由发件人代其确认。
- **置信度：** 高。生产状态机和跨命令账户余额变化由独立探针执行。商品交易应否协商是产品语义，但当前链确实由单一收件人以外的身份消耗其余额。

### GX25-02 / HIGH：客机能把房主方向的 Gift 改成提取房主库存

- **位置：** `modpack/src/NetCmd.cs:1146` Gift 分支、`modpack/src/NetCoop.cs:606` `Gift`、`modpack/src/NetPatches.cs:3173` 已认证客机命令接收边界。
- **可达链：** 已签名客机发送 `Gift(resource, amount, toClient: true)` → 房主根据 socket owner 建立客机 purse 上下文 → Gift 分支信任命令里的方向 bool → `GameBridge.ConsumeResource` 扣房主原生库存 → `NetCoop.Gain` 把物资记到该客机。房主 UI 隐藏了反方向操作，但房主命令接收端没有从 owner 推导方向。
- **根因：** 权限方向属于连接/调用方身份，却由不受信任的请求字段决定。`NetCoop.Gift` 的房主向客人分支具有读取并支出的房主库存权限，该权限在 `NetCmd.Execute` 未与 sender owner 配对。
- **玩家结果：** 客机无需房主请求或点击，直接从房主原生 stockroom 取物资。真实签名命令探针收到成功回执，房主口粮由 50 降到 30，客机 purse 由 0 增加到 20。
- **最小红测：** 经实际 `Wire` 发送 `toClient=true`，断言拒绝并确保房主和客人两边库存不变；再用受支持的客机到房主方向执行有效 `false`，确认合法赠送仍有效。当前独立红测的提取分支失败。
- **修复边界：** 从已验证的发送方与目标决定方向；或让不同方向走独立、明确授权的命令。不能将新的权限留给 payload bool。
- **置信度：** 高。探针使用生产 `NetSession`、签名握手、`NetCmd.Execute`、`NetCoop.Gift` 和 `GameBridge` 原生库存桩；当前新候选未在真实游戏中运行。

### GX25-03 / HIGH：已入席客机在基线就绪前可改房间外交

- **位置：** `modpack/src/NetSession.cs:760` `Dispatch`；`modpack/src/NetPatches.cs:3173` `Wire` 的 `s.OnCommand`、`:3181` 活跃 peer gate；`modpack/src/NetPact.cs:243` `TryOfferAlliance`。
- **可达链：** 客机通过 RSA 身份证明并收到 Welcome 后，host `OnActivated` 即把 peer 置为 Active；此时客机可能还在房间确认、加载地图或等待初始基线。命令方向门只限制 host 上不能反向写世界状态；`OnCommand` 只检查 `_hosting`、`s.Active` 和 `peer.Active`，不检查本 session 的 `WorldSynchronized`。因此已入席的恶意或提前发送客机可在地图准备完成之前让 `TryOfferAlliance` 创建并保存同盟邀请。
- **根因：** 准入/在线状态被错误当作“初始房间世界已经就绪并可提交带持久化副作用命令”。`NetSession` 虽区分 WorldReady、BaselineReady 和 `WorldSynchronized`，但 host command 执行边界没有消费这个同步状态。
- **玩家结果：** 客机在正式加载并接收初始状态以前改变外交，影响正式房间 roster 与保存关系。相同未隔离命令入口也必须为其他客机命令逐项审查，但本报告的确认红测限于外交 offer。
- **最小红测：** 构建真实签名和入席 host session，但不调用 `BeginBaseline`；用真实 `NetCmd.EncAlliance(OfferAlliance,...)` 入队并 `Tick`，断言关系不变且未返回成功；随后完成 baseline，重发相同玩家命令，断言它可正常处理。当前前半红测失败。
- **修复边界：** 在 host 接受命令的统一边界校验 session 的世界同步完成状态，并以实际发送 session 校验世界就绪；保留基线前必须允许的纯传输控制消息。
- **置信度：** 高。探针通过真实认证、`NetSession.Tick`、消息方向门和生产 `Wire` handler；离线/进入菜单后仍留存的对象没有作为复现前提。

### GX25-04 / HIGH：任何客机都能调用房主管理用的尸潮压力控制

- **位置：** `modpack/src/NetCmd.cs:1044` Tide 分支和 `modpack/src/NetPatches.cs:3793` 管理命令 Environment。
- **可达链：** 已签名并完成同步的客机发送合法 Tide 命令 → `NetCmd.Execute` 验证范围后调用 `Env.SetTide` → 房主端直接运行 `NetPact.SetTide` → 变更服务端全房 `NetPact.Tide` 并下次同步给其他玩家。可见房主 UI 把按钮置于管理标签，但命令执行边界没有检查 socket owner 是否为房主。
- **根因：** 把客户端 UI 可见性当作授权。Tide 是房间级的全局管理状态，owner 未参与策略判定。
- **玩家结果：** 任意客机可将全房尸潮压力设为允许范围内的任意值，包含最高 `3x`，未经房主同意影响所有席位。
- **最小红测：** 通过正常签名、同步客机命令请求 `3x`，断言 host 的 Tide 不变且收到拒绝；同一 host 本地管理操作仍成功。当前独立探针显示 guest 命令成功、Tide 由 1 变 3。
- **修复边界：** 在 host 权威执行侧约束管理权限，不能只依赖 `NetMenus` 隐藏控件。
- **置信度：** 高。测的是生产 host `Wire`/`NetCmd.Execute`/管理 Environment 路径。

### GX25-05 / MEDIUM：总部确认期间目标失效会把客机留在待确认总部选择

- **位置：** `modpack/src/NetHeadquarters.cs:150` `Tick` 待确认 guard、`:229` `BeginSelection`、`:316` `OnResult`。
- **可达链：** guest WorldReady 和 roster 已到 → 原生总部 picker 发出 claim → 收到房主成功回执，`_pending=true`、`_accepted=true` → 确认前总部被摧毁/失活，或同步的新权威总部 key 与 `_pendingKey` 不同 → `Tick` 命中 `_pending && (!_accepted || mine.Key != _pendingKey)` 后直接返回。离开旧选择的总部替换分支只处理 `!_pending`，因此永不处理该状态；`BeginSelection` 又在 `_pending` 时拒绝开始新选择。
- **根因：** 待执行原生流程锁依赖待确认的同一个 HQ 永远保留；接收权威 roster 的 home 更新未废止已经确认但目标已过时的旧 request。收到成功 CmdResult 后，`Wire` 已从 `_pendingOrders` 移除该命令；因此通用 30 秒命令回执截止也不会释放 Headquarters 的独立 `_pending`。
- **玩家结果：** 真实运行取决于与 HQ 销毁/替换重合的时序。在独立生产类状态机中，即使总部已 Fallen 或 owner 收到其他 HQ，15 秒后 `_pending` 和 `_selecting` 仍为 true，`DenyPrefix` 持续吞掉原生确认，玩家无法提交新的总部，也没有这条已成功请求对应的自动超时或恢复提示；需要离开/重置联机状态释放。
- **最小红测：** 建立真实总部 picker 并经 `ConfirmPrefix` 发请求、接收成功回执；在 `NetBases` 中让该总部 Fallen 或换成不同 key，推进总部 `Tick` 并调用 `BeginSelection`。应该退出旧 pending/selecting，能够重新选择；当前状态机两种变化都维持锁定。另断言 host 成功 CmdResult 已从 `_pendingOrders` 移除，确保不会误依赖通用命令超时恢复。
- **修复边界：** roster/result 协调时检查对应 `pendingKey` 是否仍是本地 seat 的已存活权威 HQ；过时后清理这次原生选择请求，并用现有拒绝/重试路径结束暂停和选址状态，不撤销房主已完成的世界副作用。
- **置信度：** 中。状态机和失败结果可在生产代码离线复现；真实同帧物件销毁、原生 UI 与暂停表现尚需匹配游戏运行证据。

## 已审且本轮无确认缺陷

- Hello 到签名 proof、Welcome、人工房间确认、客机地图加载、WorldReady/按序 baseline、WorldSynchronized 操作门、HQ 权威 claim 回执与原生完成之间的正常序列，已有专项测试覆盖，当前邻接运行通过。未把上一轮 NET-CORE 的覆盖当作本轮命令权限结论。
- 联盟邀请仍是双方确认：目标在线、邀请人与接收人校验、对方不能代收不属于自己的 offer；与战争、共同防御、关系图及持久化邻接测试通过。
- 聊天 sender 取自已认证 socket/owner，而不是显示名；accepted/rejected receipt 只发给 originating guest，其他连接只收到广播文本。guest 方向只能发 chat，旧 connection 的聊天回调因 `_session` 实例不符被忽略，不会串写到新房记录。`ChatReceiptRegressionTests` 与本轮邻接聊天、外交测试通过。

## 红测、邻接和证据

- 独立工程：`.hunt/full-mod-audit-136-20261205/guest-cross25/GuestCross25Probe.csproj`，仅将编译输出置于其 `obj/` 和 `bin/`；强制 `Rebuild`，显式 `UseSharedCompilation=false`，引用当前 `modpack/src/*.cs` 和 `modpack/tests/*.cs`。
- 独立红测：`red-build.log` 观测到 **0 errors、22 warnings**；`red.log` 是本次当前树的真实生产边界执行，**3/12 条件通过、9 条确认断言失败**。3 条通过为 HQ 设置前置状态 x2、host 本地管理操作仍有效；9 条失败对应 HQ 失效 x2、同步前外交、客机全房 Tide、客机伪造 Gift 方向、Trade 未经目标授权（在线/离线）及两条未经同意的回程收货结果。预期失败均为状态值/余额改变，并非匹配源码文本。
- 邻接回归：同一独立工程 `--neighbors` 运行 guest flow、connection journey、chat receipts、总部家庭、外交/资源/聊天和外交存档检查，观察 **135/135 通过**，退出码 0，记录 `neighbors.log`。
- 命令（Windows PowerShell；均为独立工程目录，无共享 harness 输出）：

```powershell
$probe = 'C:\Users\Administrator\Desktop\IFZ\ifz-mod-dev\.hunt\full-mod-audit-136-20261205\guest-cross25'
C:\Users\Administrator\Desktop\IFZ\ifz-mod-dev\tools\dotnet-sdk\dotnet.exe build (Join-Path $probe 'GuestCross25Probe.csproj') -c Release --nologo -t:Rebuild -p:UseSharedCompilation=false -clp:ErrorsOnly
C:\Users\Administrator\Desktop\IFZ\ifz-mod-dev\tools\dotnet-sdk\dotnet.exe (Join-Path $probe 'bin\Release\net8.0\GuestCross25Probe.dll')
C:\Users\Administrator\Desktop\IFZ\ifz-mod-dev\tools\dotnet-sdk\dotnet.exe (Join-Path $probe 'bin\Release\net8.0\GuestCross25Probe.dll') --neighbors
```

**验证限制：**本轮没有改或验证修复，没跑全量 build/regression/manifest，没运行真实游戏/Steam/中转/8 人房；三项命令权限缺陷可由独立生产路径证明但其实际原生房间效果未现场部署。报告为修复前红测证据，不是候选验收或全模审查完成声明。
