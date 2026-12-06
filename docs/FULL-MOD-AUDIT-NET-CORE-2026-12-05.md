# 联机底层与入房链路审查

基线：main / `35db30dcc8a71aba4338266bd0992e9704d3cb90`，候选 `1.3.6`。本轮逐文件读源码、调用方、已有测试及 `decompiled/Ifz` / Steamworks 语料，未运行游戏、未重复反编译、未构建或改发布物。以下是静态确认的生产根因，运行验证另记。

## 确认缺陷

### NC-01 / HIGH：Hello 身份能冒用房主和活跃玩家

- 位置：NetSession.cs HandleHello（281、313、329行），NetPeerRegistry.cs JoinLocked（223行），NetPatches.cs SeatForPeer（2248行）、OnActivated（2893行）、OnCommand（3053行）。
- 可达输入：Steam 账户 A 的真实 SteamLink 在 Hello 声明房主公开的 SteamID H；TCP/中转也可声明 H。房间未满即可到握手。
- 根因：Begin 保存真实 Remote，但 HandleHello 只用载荷 steamId 做封禁、SeatFor。JoinLocked 同 Key 直接复用活跃身份，包括 p0。OnActivated 把新连接绑定该 owner 并替换旧客人；OnCommand 从连接 owner 进入该殖民地资源/所有权上下文。
- 玩家表现：攻击连接操作房主殖民地；冒用客人可挤掉其原连接；修改声明还可绕过按 SteamID 封禁。
- 保护为何不足：协议、构建 MVID/游戏版本、密码和房间身份只检验兼容及房间，不证明账号；8在线人数不阻止复用 p0。
- 修复：Steam 声明绑定真实 Remote；来宾绝不取得 p0；未认证 TCP 不可替换活跃同 Key。离线强认证仍见 NC-02。
- 回归：不同 Remote 冒用须在选座前拒绝；真实 Remote 加入/重连成功；TCP p0/活跃同 Key 拒绝，离线同身份重连和无 Steam 新玩家保留。置信高。

### NC-02 / HIGH：恢复 Key 广播给所有客人，离线身份可被冒领

- 位置：NetSteam.cs Identity/LocalId（87、104行），NetCmd.cs EncRoster identity tail（459行），NetPeerRegistry.cs JoinLocked。
- 可达输入：正常入房，读取 Roster 任意历史 Key，等待目标离线，用 TCP/中转提交该 Key。Steam Key 是公开 SteamID；无 Steam 的 cGUID 也随 Roster 发送。
- 根因：同字段既是公开镜像身份，又是重连授权；Hello 没有票据、证明或仅本人持有的秘密。任意已入房客人能收集在线与历史离线 Key。
- 玩家表现：攻击者恢复离线玩家总部、居民和资源并执行命令。挡住 p0/活跃连接不能保护离线来宾。密码只限制入房者。
- 状态：本轮按文末已确认的 RSA 方案实施；保留 TCP/中转。基础身份矩阵及第二轮失败边界已由主会话强制重建验证，新增迁移来源列表检查待闭环。
- 现有能力：decompiled/com.rlabrecque.steamworks.net/Steamworks/SteamUser.cs:91/97/103 有 GetAuthSessionTicket、BeginAuthSession、EndAuthSession，ValidateAuthTicketResponse_t 和结果枚举齐全；NetSteam 未包装认证。
- 回归：公开状态不能恢复别人的离线殖民地；本人跨重启/断线/换传输仍恢复；失败、取消、失效票据释放占用。置信高。

### NC-03 / HIGH：房主总部固定登记到世界原点

- 位置：NetWorld.cs Bind（62行）、HqPosition（129行）；NetPatches.cs RegisterHostBase（3365行）。
- 输入：非零位置的正常总部开房/客人加入。decompiled/Ifz/Controllers/HqController.cs:94 的 MainHq 是实例，:106 的 MainHeadquarter 才静态；Bind 用 Static 查 MainHq 得到 null，但 Bound 不要求它。
- 根因链：HqPosition 返回 false/0,0，RegisterHostBase 忽略 bool，以正确 HQ 对象和零坐标登记，已有记录也被更新。
- 玩家表现：NetWar.cs:162 围攻、NetRegions.cs:129/198 辖区与交易、NetPatches.cs:798 基地同步分档按原点而非真实总部计算。
- 保护为何不足：NetHost.PlayerHq 能正确取对象，但坐标使用另一套错误反射；失败未阻止登记。
- 修复/回归：从已取得的权威对象复用 NetPick.PositionOf，失败不覆盖旧坐标；非零总部经过生产登记得到真实 X/Z，缺对象返回失败。置信高。

### NC-04 / MEDIUM：空 delta 使静止标记持续回跳

- 位置：NetDelta.cs ApplyDelta、Apply、TryRender；NetPatches.cs:2994、3953。
- 输入：单单位快照 X=0，下一 delta 到 X=1，此后静止且后续10Hz包没有 moved 条目。
- 根因：_latestTick 仅在 Apply(unit) 前移，空包不推进；调用者每包重置 sinceArrival=0。track 总落在最新 sample pair 分支，每100ms从旧坐标重播到新坐标。
- 玩家表现：联机面板/地图标记停止后仍往返抖动；不扩大为全部原生人物模型问题。20cm阈值与远距离降频主动产生空包，外插上限不防重播。
- 修复/回归：消息时钟单调推进，保留真实前后取样tick，按取样间隔插值，拒绝旧包回写。验证移动后空包稳定、3/8tick采样不放大速度、旧包/快照不倒退。置信高。

### NC-05 / HIGH：未握手连接绕过人数上限并无限累计资源

- 位置：NetServer.cs AcceptLoop（99/119行），NetPatches.cs TrackHostSession（1254行）、ServiceAccepts（2225行）、ServiceSteamAccepts（2320行）；NetLink.cs Attach（248行）。
- 输入：有空位时持续 TCP connect 但不发 Hello。十秒握手超时前不断追加，不占 ActiveCount。
- 根因：OS backlog16 仅限未Accept连接；接受后 Pending 无限；每帧取4个仅限制速度，每连接立即建reader/writer两线程并入无限_hostSessions。每链路字节上限不限制总存活量。
- 玩家表现：房主被低流量连接风暴耗尽线程、句柄、内存并卡死。Steam pending 也缺房间级预算，但真实来源账号限制降低制造多远端的便利性。
- 修复/回归：明确有限等待队列与房间级握手预算，覆盖TCP/Steam/中转；超时/断线/关闭释放，正常8人和重连不被历史席位阻挡；超预算快速拒绝，连续开关房无泄漏。置信高；未做资源耗尽实测。

## 逐文件覆盖

| 文件 | 全文件审查结果 |
|---|---|
| NetProto | 长度、UTF-8、varint、截断、定点位置，未新增确认项。 |
| NetLink | 连接/隧道取消、队列计量、线程、EOF/Bye、flush timer；NC-05。备用Listen取消需补证。 |
| NetServer | accept generation/full/pending/stop；NC-05。 |
| NetHost | 群组、归属、句柄、反射/HQ，未新增确认项；长期句柄规模需测量。 |
| NetSession | 全状态机/房间确认/加载/WorldReady/基线/心跳/拒绝/关闭；NC-01/02。实际ModVersion含MVID与游戏版本，未误报仅版本准入。 |
| NetPeerRegistry | 8在线/16384历史、离线补位、Key恢复/旧身份交还/wire slot；NC-01/02。 |
| NetSteam | 反射/身份/callback、分片/计量/重组/超时/关闭；NC-01/02/05。跨frame顺序需真实Steam证据。 |
| NetLobby | 目录校验、超时、注册/搜索/心跳/注销generation，未新增确认项；HTTP响应体总长度无界另待边界复核。 |
| NetDiscovery | 编解码/过期、线程关闭、主线程快照、并发book，未新增确认项；多网卡/防火墙待实测。 |
| NetServers | 域名/URL、缓存时效、刷新、回退/路径，未新增确认项；DNS与节点非静态结论。 |
| NetRoom | 映射/替换/移除/广播，NC-01是上游授权缺口。 |
| NetWorld | 生成/移动/绑定/坐标；NC-03。 |
| NetDelta | 公平游标/限额/压缩/死亡队列/快照/插值；NC-04。 |
| NetSync | 七类容器、geometry、差分优先级/dropped ops；未新增确认项，调用方重试需交叉复核。 |
| NetFreeze | speed绑定/记忆/guard/thaw，未新增确认项。 |
| NetClock | 输入路由/房主速度/setter/follow/correction，未新增确认项；完整模拟隔离依赖其他补丁。 |
| NetPredict | 请求/preview绑定、回执/Key采用、超时删除，未新增确认项。 |
| NetPerf | 采样/累计/清理，未新增确认项；不是游戏FPS/CPU改善证据。 |
| NetInputGuard | restricted/cansend/HQ/native-routing能力，未新增确认项；原生输入分线复核完整性。 |
| NetPick | 捕获/Position fallback/重置，未新增确认项，PositionOf可复用。 |
| NetHeadquarters | 开局抑制、镜像/选址/回执/完成/取消、home、重试上限/故障恢复，未新增确认项；原生UI/雾/键盘需游戏。 |
| NetDifficulty | 房主门禁、copy列表、防复乘、座位/基地缩放，未新增确认项；多历史基地难度体验未实测。 |

## 路径和证据边界

已贯通选房/JoinRoom → TCP/Steam/relay → Hello/分席/Welcome → 房间确认/地图 → WorldReady → 有序 SendInitialState → BaselineReady → HQ镜像/选址/Claim回执 → 可操作；离房/超时保留历史、重连及新身份补位。加载期间丢弃早到世界包，由WorldReady重发；基线后才启用客机输入；断线回调比较具体session防旧连接关闭新连接。

未运行真实游戏、Steam callback/丢包、中转节点、8台客机、HQ原生界面、存档加载或长期规模。需跨人口/建筑/原生权威/生命周期分线复核。历史测试结果未当本候选验收。

## 修复与验证记录

主会话先运行独立 `--full-audit-net-core-only`，旧实现13条按预期失败。修复后主会话强制Rebuild再跑，20/20通过：身份拒绝、非零总部坐标、空delta/3tick取样/旧包、TCP pending=8/refused=16、握手tracked=8/refused=4。一次增量构建沿用中间DLL的结果已被强制构建排除，最终以主会话强制构建输出归档为准。本分线未自行构建，未把测试host当真实游戏。

已改：NetSession在Ban/Seat前验证Steam Remote，加入AdmissionCheck与p0末端拒绝；NetWorld复用实际HQ对象坐标，RegisterHostBase失败不写0；NetDelta独立推进单调消息时钟并保留真实取样tick；NetServer排队最多8，Steam pending最多8，NetPatches所有传输按最多8握手、7+8总session准入。NC-02继续设计，未宣称认证全部完成。

## NC-02 认证方案研究及兼容契约

### 已查清的存量契约

- SteamBridge.Identity优先SteamID，因为现有设计希望跨改名、TCP/中转/Steam切路仍落同owner；无Steam才读取安装目录 IFZ.ModPack/client-id.txt，缺失则创建cGUID。此本地ID当前是每安装而非每世界。文件读取/写入失败仍给内存ID，重启后会变人。
- HostRoom把同一Identity写进p0；JoinRoom同时把MySteamIdText和Identity写进Hello。Steam玩家在非Steam传输下的两字段实际都是同一个公开SteamID。
- NetCoop.CaptureSaveSnapshot把NetPeerRegistry.Snapshot完整写到coop侧车Players；Load以RestoreHistory还原Key、owner、离线状态。世界WorldId跟原生存档checkpoint一起持久化；每次开房RoomId重建。现有保存原子替换可承载认证记录，不能再旁路写另一个互相脱节的身份表。
- EncRoster给所有入房者广播完整历史Key；DecRoster恢复到客机镜像。调用方找人/归属/外交主要用owner，未证明需要秘密Key。新方案必须分别定义公开玩家资料与房主持久化身份，不再复用NetPeer一个字段作为二者。
- 旧非Steam Key已经公开，不存在密码学手段从它区分原本人和冒领者。自动首次认领/先到先得/按显示名迁移都会继续漏洞。既有RestoreLegacyIdentity只允许空Key旧seat；须扩展成显式需要迁移的历史seat，并由房主确认。

### 目标与协议

保持产品1.3.6，协议版本需要升级并保留明确不兼容提示；当前ModVersion已包含DLL MVID，同候选不同DLL本来也不可混房。不能把旧安全协议按新身份语义自动降级。保留TCP直连、中转、Steam、无Steam和离线重连能力。

1. 公开资料：owner、name、online及经验证的公开SteamID（确有UI/封禁用途时）。Roster不传安装GUID、恢复私钥/秘密、身份持久化原件。
2. Steam主体：Hello只能声明SteamID并提交Steam票据；房主在票据异步最终OK之前不调用SeatFor、不发Welcome/世界状态。SteamLink还要求声明等于真实Remote；TCP/中转须通过票据证明。不可把成功Begin当最终通过。
3. 非Steam主体：为每WorldId生成并持久化独立RSA私钥，房主保存公钥/指纹与owner。房主发送CSPRNG 32字节nonce，客户端签名有域分隔的(worldId,roomId,nonce,requestedOwner,publicKeyFingerprint)。nonce仅属于当前session，一次使用，10秒整体截止；旧房间、旧连接、旧签名不可重放。私钥从不出本机。RSA签名使用成熟System.Security.Cryptography API，不自制算法。
4. 每世界私钥也给已认证Steam玩家留作离线/后端故障时恢复凭据；从Steam身份迁移/绑定此key必须先通过票据或房主确认，不能凭公开SteamID绑定。Steam可用时票据仍优先，票据失败不悄悄降成信任公开ID；只有已经绑定的私钥证明可恢复。
5. 房主密钥/证书与WorldId持久化；新世界/不同房主克隆不能静默接受已有凭据。客户端路径按固定格式WorldId索引，禁止远端给任意路径；新凭据原子写成功后才发送证明，写失败不进入临时身份导致下次丢殖民地。

### 数据通道与中转边界

只增加签名可避免把恢复秘密发给其他玩家或被动观察者，但明文TCP/中转仍允许主动中转转发一次认证后注入命令；Steam票据本身也不能作为通用bearer明文交给不可信中转。因此完整中转信任闭环应使用成熟TLS通道，避免自制“RSA加AES”协议。

- TCP/CONNECT隧道建立后、NetLink开始帧读写前使用SslStream TLS1.2；每World持久化房主证书，客户端按WorldId pin证书指纹。首次手输或首次目录加入用原生确认界面绑定；后续指纹改变必须显式提示并由房主恢复流程解决，不能自动重置pin。
- 先做游戏实际Mono运行时的SslStream/TLS1.2及RSA-SHA256签名能力探针，核实游戏所带托管库与系统加密提供器；net8 harness通过不能代替Mono验证。证书签发/加载也应使用平台支持成熟API，不能假定新版CertificateRequest存在。
- 若主会话决定本轮只防其他已入房玩家而暂缓TLS，必须把主动中转注入明确保留未验收，不能把NC-02标完全修复。

### Steam票据生命周期

现有旧版三参数GetAuthSessionTicket(byte[],int,out uint)可反射调用，返回HAuthTicket；当前官方文档示例有新增remote identity参数，不能照抄替代语料签名。HAuthTicket.Invalid=0。推荐票据上限独立设16KiB并拒绝负长/越界/base64超长；票据和私钥永不写日志/Telemetry/Roster。

- 客户端：调用GetAuthSessionTicket，保存handle并等待GetAuthSessionTicketResponse_t（k163）的EResult成功；generation/handle匹配才发票据，拒绝空票据；连接结束、取消、生成失败与超时都CancelAuthTicket一次。
- 房主：BeginAuthSession返回OK只登记pending验证，等ValidateAuthTicketResponse_t(k143)的SteamID匹配当前pending且response=OK，才建立主体并选座。非OK即时拒绝；重复请求不能结束另一活跃连接的认证；同身份并发只保留一个有明确session所有权的pending。
- 票据最终拒绝、取消、吊销、离线/超时：不留seat；已经活跃则关闭对应session并保留殖民地。迟到callback必须核对认证lease/generation，不能误关重连后的新session。Steam callback不携带ticket token，必须为同SteamID序列化End/Begin，不能在旧认证未清理时盲开第二个。
- 房主在拒绝/取消/离房/停用/换房调用EndAuthSession；客户端CancelAuthTicket。正常两端结束的迟到Canceled callback忽略。Steam后端网络不通时官方允许callback无限延后，本项目仍按有界握手拒绝或使用已绑定私钥恢复，不提前给殖民地权限。
- 原生语料：SteamUser.cs:91/97/103/109；ValidateAuthTicketResponse_t字段SteamID、response、OwnerSteamID；GetAuthSessionTicketResponse_t字段handle、EResult。公开资料保存SteamID而非FamilySharing OwnerSteamID来决定实际玩家，封禁策略与授权账号须明确定义，不能意外把一家共享库用户合并同owner。

### 旧存档迁移

| 旧seat状态 | 安全恢复路径 |
|---|---|
| Key为SteamID，票据最终OK | 验证相同SteamID后保留owner/全部资产，建立认证记录及该世界客户端公钥；旧Key此后只作公开Steam标识。 |
| Key为SteamID，但Steam/认证后端不可用 | 旧Key本身不够；本人以新密钥连入未分资产的迁移候选，房主在原生确认中把指定离线owner绑定该已证明私钥持有者。之后可完全离线恢复。 |
| Key为cGUID或空Key | 按上述房主确认迁移，明确显示旧owner/原玩家名/总部位置与新连接名，并要求双方同一次连接的短验证码核对；不允许先到先得。 |
| 新玩家/新世界 | 生成每世界私钥并证明持有；服务器给新owner，存认证记录后才Welcome。 |
| 已迁移但丢本机私钥 | 使用经验证Steam主体（若绑定）或房主显式恢复；禁止因文件丢失自动回退旧公开Key。 |

迁移候选不取得旧基地和世界写权限，不消耗一个新的永久殖民地owner；使用同一有限握手/迁移预算并有界超时。房主拒绝/取消/候选断线时不修改历史owner。确认后原子替换绑定，必要保存失败则保留旧身份且清晰告知，不发成功Welcome。原生恢复UI复用现有旧殖民地交还入口，但避免先创建新殖民地再清空Key造成历史垃圾。

### 持久化与回归矩阵

- 房主侧保存schema明确AuthVersion、SubjectKind、SteamId、PublicKey和迁移状态；不把私钥写入coop存档、Roster、公共诊断或可下载报告。客户端保存每World私钥与房主pin，并分开公开目录缓存。已有客户端ID只保留为迁移提示，不能授权。
- 不把save回滚当作“密钥被盗”：客户端私钥稳定，房主公钥跟随保存；迁移授权的持久化需可在加载旧native save时一致恢复，不能只落新旁车导致旧checkpoint被整份丢弃。跨存档克隆保留同WorldId时需明确“同世界分支”行为，不默认复用不同房主pin。
- 单元/生产边界：票据即时拒绝/最终拒绝/迟到OK/取消/超时/同ID并发；Steam真实Remote不符；RSA错误key/旧nonce/旧room/跨world/重复proof/畸形key/签名；任何失败前不调用SeatFor、不发Roster/Welcome。
- 多客人隔离：A收到所有公开Roster，无法恢复B离线owner；A提交B旧GUID/SteamID只进入需要迁移或拒绝；A自己的有效证明仍获本人。
- 真实TCP/relay集成：认证前命令/基线拒绝；TLS证书pin保持、改变拒绝；CONNECT后TLS；中转抓包无票据或私密恢复数据；正常无Steam与Steam双方断线重连/换路/8在线/离线补位。
- 存档：新schema保存/加载、旧Steam安全自动迁移、旧非Steam人工迁移、拒绝/取消/磁盘失败不改变owner和钱、同人多world密钥隔离、损坏文件不回退公开Key。
- 生命周期：回主菜单、换图、停用mod、host关闭/重开、Steam重启；callback计数和handle清理、认证Pending上限与超时释放，最终真实Mono/TLS/Steam验证再完整项目门禁。

### 本轮实施范围（主会话已决策）

本轮先闭环普通同房客人利用广播Key越权的已证实路径：所有传输统一执行每世界RSA挑战签名；房主持久化公钥，本机持久化私钥；Roster不再广播旧Key/认证秘密。旧Steam记录仅在真实Steam Remote匹配时自动迁移，TCP/中转声明SteamID不能自动迁移；其余旧seat由现有原生房主交还确认流程迁移，保留旧owner/资产，不允许p0交还。产品版本仍1.3.6，协议明确升级，旧候选在握手前明确拒绝，不隐式降级。

当前既有中转属于受信任项目运维通道；本轮不声称抵御主动MITM，不因此阻塞已确认同房越权修复。TLS与Steam票据完整生命周期保留后续独立边界，不作为本轮RSA实施前提。

## NC-02 实施与第二轮复核

- 新增 `NetIdentity.cs`：每世界 2048 位 RSA 凭据，SHA-256 / PKCS#1 标准签名。世界 ID 经 SHA-256 转成文件名，远端不能拼接本地路径。私钥仅落在本机 `IFZ.ModPack/identities/`，唯一临时文件刷盘后原子移动；已存在文件损坏或写入失败直接拒绝，不以临时身份继续。公钥用有限长二进制参数编码，拒绝不规范数据，不使用 XML 或外部实体解析。
- 签名绑定域、世界、开房实例、随机 nonce、公钥及 Hello 身份声明。Host 在 proof 成功前不选座、不发 Welcome。重复 Hello、旧 nonce、其他开房实例、错误签名、取消和超时均不赋予殖民地权限；Diagnostic 仅抑制遥测，没有认证旁路。协议明确为 **7**，产品仍为 **1.3.6**。
- `NetPeerRegistry.JoinAuthenticated` 仅按已证明公钥恢复；公开旧 Key 仅为迁移提示。真正的 Steam Remote 可绑定尚未认证的同 Steam 旧席位；已经证明的公钥不能被 Steam 声明或新公钥静默覆盖。房主原生确认能显式恢复旧版或丢钥殖民地，拒绝 p0、离线接收者、已变化连接。
- `NetPeer` 的 AuthVersion/PublicKey/SteamId 跟随原有 coop 玩家历史 JSON 保存，不另建与存档脱节的房主身份文件。Snapshot/RestoreHistory 复制和校验认证记录；Roster 的保留身份槽写空，不传播旧恢复 Key 或凭据。
- 满房判断从 TCP accept 移至证明后的分席；有限等待队列仍为 8，同公钥的活跃旧连接可替换，新身份不能成为第九人。Steam 请求回调现在立即创建 Pending 链路，只有 callback、没有首包的原生会话也受相同预算及握手超时控制。
- 自检使用独立临时世界和私钥执行真实 TCP 签名握手，结束清理临时凭据，不添加真实玩家或复用真实身份。
- 恢复确认显示连接的八位身份核对码，确认动作核对同一连接；客机联机房间页复用现有原生标签长期显示此码，避免首条提示被地图基线通知覆盖。

### 主会话实际验证

- 原身份实现：公开 Roster 泄露旧 Key、缺证明边界，两条按预期红灯。
- 基础实现：强制重建后身份 21 绿、Steam callback-only 两红（accepted=24、pending=0、links=0）。补齐 callback 预留后身份 **23/23**、底层原有专项 **20/20** 通过。
- 第二轮新增矩阵：主会话强制重建后 **37/37** 通过，覆盖损坏私钥、已认证 Steam 席位拒绝静默换钥、房主确认丢钥恢复、重复 Hello、超时、客机世界/房间/身份声明变化和取消，以及真实 NetServer/TCP 满房本人恢复与新身份拒绝。
- 测试兼容调整使用生产签名接口和实际 IdentityChallenge/IdentityProof 帧。`SignedHandshake` 假链路包装只服务不涉及认证的旧功能夹具；身份攻击矩阵及真实 TCP 准入不使用自动应答包装，不直接写 Active 等私有状态。
- 新增 9 项迁移来源名单用例待跑：只有空且明确作为恢复来源的历史席位才应隐藏；被毁总部、居民、小队、建筑、物资、工地及在途货物必须保留。当前生产尚未实施此过滤。

### 未扩大的保证

本轮解决同房其他玩家利用公开身份冒领殖民地的可达越权路径。项目中转仍处于受信任运维模型；未把签名当成 TLS，也没有声称可抵御主动控制中转或本机私钥文件的攻击者。真实 Steam 网络和游戏 Mono 的运行结果以主会话后续集中验证记录为准。

## NC-07 Steam 突断重连复用旧传输

- 真实链路：`SteamP2P.Pump` 仅以 Remote SteamID 查找 `Links`；旧 host session 仍为 Active 时，新客机 Hello 进入旧 session。`NetSession.Tick` 忽略 Active 下的 Hello，却重置 `_sinceLastRecv`；新客机同时响应旧 Ping，使旧会话继续存活，新会话没有挑战可答。
- 底层缺失：Steam 原生会话按账号而不是模组连接实例分流；原分片只携 frameId/index/count，重启客机后 frameId 也从 1 开始。既不能区分重连 Hello 与同连接重复包，也不能区分旧 Bye/心跳和新连接。只缩短超时或收到 Hello 就踢旧玩家均不能恢复这个契约。
- 关联释放链：`NetSession.DisposeLink` 只传 Remote 给 `SteamP2P.Forget`；若先替换 Remote 字典，旧会话迟到清理会删新链路、向新客机发旧 Bye，并关闭共享原生 Steam 会话。修复必须同时管理具体链路实例的拥有权。
- 失败用例：`FullAuditSteamReconnectRegressionTests` 通过双端 API 数据队列运行真实分片、Pump 和 RSA 握手；测试旧 host 未超时的客机突断恢复、证明前旧会话保留、迟到 Bye 隔离、旧释放不关闭新会话，并保留正常大包与同连接重复 Hello 行为。首次夹具误用超过 64KiB 上限的 Chat 被真实协议拒绝，已改为二进制 Snapshot；该次串联失败不作为缺陷红灯证据。
- 红灯：修正夹具后主会话强制重建，首连、98,321 字节分片、同连接重复 Hello、未证明不驱逐这四项通过；新连接卡 Handshaking、旧 Bye 误伤、恢复会话保留及两项身份中文反馈共五项失败。
- 修复：Steam 分片头增加每次 guest Connect 生成的非零随机连接 epoch。它只用于传输实例隔离，不提供身份权限。旧 Active 仍保留，新 epoch 只能用单片且不超过 4KiB 的 Hello 进入单一候选；每 Remote 最多一候选，全局候选及 pending 均有 8 个预算，仍受普通 10 秒握手截止约束。候选 proof、准入和 owner 均确认后才 Promote。不同 epoch 的旧心跳、Bye、数据与残片不进入新连接，也不刷新旧连接活动时间。
- 释放：Dispose 按具体 SteamLink 实例核对 Links/Candidates；共享同一原生会话的旧 link 或失败候选放弃原生关闭权。证明成功的交接先关闭旧模组 link 的发送与队列，再移交映射；旧会话迟到 Dispose 不发 Bye、不删除新 link、不关闭新原生会话。
- 绿灯：主会话强制重建后 **13/13** 通过，除上述链路还覆盖坏 proof 不驱逐旧玩家、同账号 24 个 epoch 仅保留一候选、候选超时及迟到清理。正常分片预算、空 payload 和攻击矩阵的旧手工夹具已按新 16 字节头更新，没有放宽攻击断言。候选协议仍为 **7**，mod 仍为 **1.3.6**。
- 新变更自审：`TakePending` 跳过提前 Closed 的 link 会使该 link 没有 NetSession 接管，因而无人调用 Forget；提前收件队列超限时映射和原生 Steam 会话不会释放。新增第 17 项用例以 1,025 个真实小 Ping 分片触发队列拒收，再调用 TakePending 验证释放链。主会话强制重建观察 **16 绿 / 1 红**，失败为 `mapped=True pending=0 nativeCloses=0`，记录 `.hunt/full-mod-audit-136-20261205/steam-reconnect-red-17.log`。修复为跳过关闭项时立即按具体 link 调用 Forget；先 RemoveAt 再 Pending.Remove 只是无匹配返回，不按第二次索引操作。最终 17 项复验待主会话。

## NC-08 本地身份拒绝被当成网络掉线重试

- 调用链：客机 `HandleIdentityChallenge` 的凭据磁盘失败或坏挑战 → `Reject` → `Fail(peerLeft=false)` → `OnPeerLeft("could not reach peer: ...")` → `NetPatches.IsDrop` → 自动重试及 Steam 中转切路。
- 根因：明确的协议/本地身份拒绝与传输断线复用同一种失败通知；重连策略只能看前缀，因此把不可通过网络重试修复的错误当作临时连接故障。中文提示本身不能阻止错误恢复动作。
- 红灯：主会话实际运行新增矩阵 **14 绿 / 2 红**；让 IdentityDirectory 指向现存普通文件，真实凭据写失败后 IsDrop 返回 true；257 字符世界挑战也同样触发重试。真正静默握手超时的恢复检查通过。
- 修复：Reject 明确传递 refused 类型，通知使用 `join refused`，保留 Reason/Bye 原文；普通运输失败、超时仍使用原可重试类别。密码、版本、取消及重复挑战等明确拒绝不冒充网络掉线。
- 复验：主会话强制重建后的 **17 项** 专项中，两项永久身份拒绝与真实静默超时恢复均通过；唯一红灯来自上述新暴露的 closed-pending 释放，已修后待最后复验。未自行运行构建，未提交。
