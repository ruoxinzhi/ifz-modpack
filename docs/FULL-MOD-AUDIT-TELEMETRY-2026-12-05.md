# 1.3.6 遥测持久化专项审计

## 范围与链路

- 调用入口：`ModPack.Tick -> Telemetry.Tick -> Flush`、`Telemetry.Error -> Flush(true)`、`ModPack.OnDisable/OnApplicationQuit -> Shutdown`。
- 数据路径：采集队列、上传中批次、本地诊断记录、未确认事件快照、失败退避、上传确认、退出落盘。
- 审计状态：截至2026-12-06 09:14 +08:00，主会话最新专项26/26通过，包含强杀、真实重启、日志轮转和上传积压恢复。全量候选编译、背景安全与总回归继续集中执行。

## 已确认根因

1. `Flush`、`Shutdown` 持有采集 `Gate` 时同步调用 `WriteLocal` 和 `SavePending`。上传虽然已放后台，但写盘仍阻塞调用线程，且后台上传完成写盘会持锁阻塞后续采集。
2. `WriteUnloggedLocked` 在尝试写盘之前将事件加入 `LocallyWritten`。临时磁盘/目录故障后，即使下一次写盘恢复，事件也会被永久当作已记录，导致本地诊断缺失。
3. 仅写本地时上传批次未移出队列，而每次仅选择最前面的 96 KiB。超过第一批的事件长期无法写入本地诊断文件，直至被队列上限淘汰。
4. `ModPack.Apply` 每次重载配置都会调用 `Boot`，但 `Boot` 已启动时直接返回。因此运行时关闭遥测上传、更换Endpoint实际均不生效；本地记录保留是配置明确支持的行为，不应当作问题。

## 验证设计

- 使用真实 Windows NTFS batch oplock 暂停打开本地日志文件，收到操作系统 break 信号后检查 Flush、Event、Shutdown 的可观察响应。测试不增加生产测试钩子。初版命名管道方案在 .NET Framework 能阻塞，但 .NET 8 的 Append 路径会连接后提前失败，已舍弃该证据；不得将跨运行时探针结果当作验收。
- 使用暂时不存在的存储目录触发真实文件写入失败，恢复目录后验证事件补写且只记录一次，同时 pending 保留。
- 本地写失败后执行真实上传完成回调，验证远端确认不能清除尚未完成的本地记录；即使上传队列已空也可补写。
- 本地模式排入六条各 24 KiB 事件，验证超过一个上传批次的最后事件仍能落盘。
- 沿用现有上传失败重试、退出包含上传中与新事件、旧确认不得删除新事件、队列有界测试。

## 已实现机制

单个串行持久化工作线程承担磁盘操作；采集锁只保护内存状态。请求可合并但不能丢本地事件；本地未写候选独立保留且最多400条，只有实际写入成功后移出。上传确认也通过同一工作线程更新最新 pending，避免旧快照反写。退出仅有界等待持久化，磁盘阻塞时后台继续完成，不让采集/游戏主线程一起阻塞。

## 探针校正记录

- 第一轮命名管道测试的阻塞三项实际为绿；不能将已连接等同于仍在写，未用作主线程修复的失败证据。其余真实文件/配置路径四项失败。
- 第一版oplock测试错误地将.NET异步FileStream的IOCP handle与自行分配的native OVERLAPPED混用，触发测试进程AccessViolation；这是测试夹具错误，不是产品失败。已改raw CreateFile持有未绑定IOCP的handle，通过native Event与GetOverlappedResult管理IO完成和内存生命周期。该探针仍待主会话重新运行。
- 主会话在raw CreateFile探针上实际执行到9条断言：8红1绿。慢盘下Flush/Event/Shutdown均未返回，可靠证明持锁同步I/O；本地恢复、ack后补写、本地超批次、配置重载等失败亦被观察。
- 第一候选10项8绿2红：慢盘响应和释放后pending保留已绿；本地恢复出现2次记录，后续强刷仍重复。已追到JToken加入已有父节点的JArray时会自动克隆，worker错误将pending快照clone视为新事件。修复为本地工作仅收集Queue/inFlight真实引用，pending显式DeepClone独立快照，待重跑。

## 验收条件

- 新专项全部通过，包括430条输入仅保留最新400条且去重。
- 原BackgroundUnitySafety上传失败重试、旧确认不删新pending、退出落盘、记录轮换用例仍通过；异步持久化的断言等待磁盘工作完成，不能只等HTTP的busy位。
- 主会话最终生产编译和全量回归通过，manifest按最终候选刷新。

## 第一候选后继续核对的真实边界

- worker写盘期间到达的新事件，不能被纳入尚未持久化的HTTP批次。已有受控oplock + 本地TCP接收方测试；等待主会话观察失败后调整预留顺序。
- 上次进程/磁盘写中断留下的半行JSON，不能与下一完整batch粘成不可解析行。已有真实文件fixture，等待观察失败后在后台文件写边界修复。
- 主会话实跑13项11绿2红，确认`uploadedLater=True/persistedLater=False`以及`recoverableBatch=False`。已将上传批次预留移至worker初始内存快照阶段，写盘期间新到事件留在队列；后台本地文件写入读取末字节，只有缺少行分隔时补换行再追加完整JSON。下一轮验收尚待执行。
- 主会话最终专项运行13/13通过：慢盘三项响应和释放后pending保留、本地失败恢复且不重复、ack不清内存中的未写local、本地超过批次及400条上限、先持久化后上传、半行JSON恢复、配置启用/目标重载及session保留均绿。
- 本子任务最终`git diff --check -- modpack/src/Telemetry.cs modpack/tests/BackgroundUnitySafetyRegressionTests.cs`退出0，仅提示仓库CRLF转换，无空白错误。

## 待总审计核对的其他边界

- `ModPackLog.Write`仍在自己的Gate里同步追加一般日志文件；不属于本子任务拥有的Telemetry源文件，已交主会话继续排查。
- 关闭上传保留本地是配置明示行为；已删除不受实现支持的`IFZ_TELEMETRY=0`注释，未增加新环境开关。
- 跨进程本地恢复已在后续真实子进程红测确认缺陷，修复及验收进度见下文。

## 跨进程恢复补审（进行中）

- 采用真实子进程而非仅清空静态字段：父测试锁定local文件、保持目录可写，本地TCP收集器实际接收并确认上传；第一子进程Boot/Event/Flush/Shutdown后退出，解锁local，第二与第三子进程分别Boot/Flush/Shutdown。检查local目标事件恰好1次、收集器该事件始终只收到1次。
- 主会话实际执行15项：原13项通过；真实capture/recover/recover三个子进程均正常退出，远端只收1份，local为0份，确认仅内存PendingLocal无法跨进程恢复。日志：`.hunt/full-mod-audit-136-20261205/telemetry-restart-red-15.log`。
- 新增同值事件边界：local pending含3条完全同值event，upload pending含其中2条，运行两个真实恢复子进程。主会话17项红测为15绿2红：前述local为0，同值恢复local为2（应为3）；远端不重传两项分别为1份与2份均通过。日志：`.hunt/full-mod-audit-136-20261205/telemetry-restart-red-17.log`。
- 根因：本地追加与远端确认是独立完成条件，却共用只代表未上传事件的磁盘pending。远端ack删除上传pending后，进程退出就把未记录local的唯一内存副本丢掉。简单恢复两份列表会重复写共有事件；按值集合去重又会误删合法同值事件。
- 已实现独立`IFZ.Telemetry.local.pending.jsonl`，复用每行event JSON及原子替换。串行worker先保存本地待写快照，再尝试追加；仅追加成功后清除对应内存事件并更新剩余快照。upload pending保持原格式/含义。所有磁盘I/O继续位于采集锁外。
- Boot分别读取本地与上传backlog，每个文件最多512KiB、400条；local只进入PendingLocal，upload逐条匹配尚未匹配的同值local并共享引用，每个出现次数单独保留。没有对应local的旧upload pending继续沿用原有兼容补写行为。主会话统一构建并实跑17/17通过，日志`.hunt/full-mod-audit-136-20261205/telemetry-restart-green-17.log`：ack后重启补写local为1份，同值恢复local为3份、远端为2份。
- 此处最初未实施事件标识与恢复扫描，后续由下文强杀测试证实该缺口，已按有界策略修复。

## 上传确认后的限流与历史键生命周期（继续审查）

- 实际调用路径：`ModPackLog.Error -> Telemetry.Error -> Add -> Flush -> HTTP ack -> CompleteUpload`。当前Add用Recent确认key出现过，但计数只扫描Queue；事件移入上传批次或确认后已离开Queue，因此下一条同名错误又得到新额度。动态WarnOnce标签还会不断进入Recent，而旧key从不清除。
- 新增真实TCP收集器测试：连续调用6次生产Error，每次等待真实上传确认与持久化完成，要求本地及远端均仅3份；模拟历史时间戳过期后应再接受1份。另用430个真实Event名称建立历史，再模拟61秒过期并采集新事件，检查旧key已释放且新事件仍保留。主会话实跑20项：17绿3红，remote/local均6份（应3），过期后remote7份（应4），动态key仍431个。日志`.hunt/full-mod-audit-136-20261205/telemetry-rate-red-20.log`。
- 同链继续发现：Error在Add拒绝后仍无条件Flush，会再次启动磁盘worker；WarnSeen超过200项时整表清除，会让其他key未满60秒的抑制立即失效。新增两条生产行为测试：第四个应被抑制的Error不能触碰受NTFS oplock保护的local.pending；首条WarnOnce经过201个其他名称后再次调用，真实TCP及local仍只应1份。主会话实跑22项为17绿5红，新增结果为`diskTouched=True/remote=4`以及`remote=2/local=2`。日志`.hunt/full-mod-audit-136-20261205/telemetry-rate-red-22.log`。
- 已实现：Recent用每key至多3个独立时间戳维护滚动60秒窗口，上传确认和队列淘汰不再重置额度；创建新key时释放过期记录。Add返回是否真正采集，Error仅接受后Flush；WarnSeen仅释放过期key，不再整表清除活跃抑制。不会为了无证据的极端输入增加吞掉新错误的全局硬上限。主会话统一构建并实跑22/22通过，日志`.hunt/full-mod-audit-136-20261205/telemetry-rate-green-22.log`：ack后remote为3，过期后为4，过期历史只余新key，受抑制Error的`diskTouched=False`，WarnOnce只1份。

## 追加完成但积压清理中断（确定性进程中止测试）

- 旧正常Shutdown/restart测试不证明此窗口。本次以两个真实NTFS oplock控制顺序：父测试先阻塞子进程追加local；此时local.pending已经持久化，再对该原件设置oplock；释放追加后，等pending清理触发break，此时local已追加成功，上传尚未开始。仅终止测试自行创建的capture子进程，再恢复两次。所有文件位于独立临时fixture目录，不涉及用户日志或游戏进程。
- StorageStall新增可选`initialize=false`，以只持有现有原件，不覆盖待恢复内容；默认初始化行为及公共logger测试复用不变。
- 新断言先要求确实到达append/cleanup边界、子进程已终止、pending仍保留及目标local已有1份，再要求恢复后local仍为1、远端始终1。旧实现24项中1失败：before=1/after=2，远端仍为1，证据telemetry-crash-red-24.log。
- 实现会话标识加锁内递增序号的稳定id。只有恢复积压时在后台读取当前日志及单个轮转文件，每文件最多2.5MiB；完整JSON且id和值都相符才证明已追加。无id旧记录继续保留既有同值出现次数，不做集合去重。telemetry-crash-integration-24.log实跑24/24通过。

## 只有上传积压时的重启与轮转

- 进一步沿LoadPending核对：local.pending已经清理、upload.pending尚存时，也可能已经完成本地追加。原恢复标志只取local.Count，导致同一事件每次重启再次写入。
- 新增真实offline-capture/recover/recover子进程，分别从当前日志以及轮转日志加不完整尾行恢复；先验证本地积压确已清理、上传积压确仍保留。旧行为两条失败，local均1变2，远端均1。证据telemetry-upload-backlog-red-26.log。
- 修复LoadPending恢复条件，上传积压同样触发有界本地追加核对；不删除上传队列或把本地待写变成上传。telemetry-upload-backlog-green-26.log实跑26/26通过，当前/轮转日志均始终1份，远端1份。
