# 居民与战斗名单缓存专项

- 审查`NetUnits.CachedRoster/Roster/Collect/CollectFull/RebuildIndex/CombatRoster`及正式`HostBroadcast`的10Hz位置、20Hz伤害调用。
- 对照原生居民/工人名单、敌方和玩家组名单、`Group.Characters`及人数/交换事件，核对出生、死亡、转职、转组、增删群组、掉线重连和Unbind的存活与清理边界。
- 先对千居民与大量感染者测量实际成员访问和当前线程分配；仅在确认重复工作后修复。不得改变居民死亡终态、墓碑、镜像生成或伤害公平性。
- 生产写入仅`NetUnits.cs`；正式回归`FullAuditUnitRosterScaleRegressionTests.cs`；隔离证据在`.hunt/full-mod-audit-136-20261205/unit-roster/`。不修改其他分线、共享入口、正式产物或版本，不运行并发全量harness。

## 已核实调用机制

房主每0.1秒调用位置采样，每0.05秒调用伤害采样；两者复用`CachedRoster`，它每0.5秒枚举居民、工人并无条件展开全部敌方和玩家组成员。即使调用者仅需居民索引，也构建战斗名单。

原生`Group.Characters`直接返回`_characters`；AddCharacter通过HandleCharacterAdded在列表修改后发布CharactersNumberChanged，RemoveCharacter在移除后发布，SwapTwoMembers发布OnCharactersSwaped。名单增减与交换可用于使战斗缓存失效；缺少事件的绑定仍需有界轮询。

## 复现、根因与修复

1. 原缓存把位置名单和战斗名单一起构建。只有居民索引或位置采样需求时，也每0.5秒展开全部敌组/玩家组。拆开后，位置采样仅刷新居民；战斗组列表维持0.5秒有界发现，成员由原生事件立即失效。
2. 首版事件缓存使用一个全局脏标志。1000居民、100组各200感染者，120次20Hz采样每次仅一个组发生增员、减员或交换，仍展开2,400,040名成员；旧0.5秒缓存为240,004次，变化场景扩大约10倍。
3. 只增加逐组原生成员缓存仍不充分：成员访问降到24,040次，但每次完整合并去重，身份哈希累计2,544,040次；相关红测19/20。测量总时长高于旧缓存，故未将该中间实现作为最终结果。
4. 最终实现为逐组成员缓存、成员首次来源归属表和按源顺序排列的可见片段。只有脏组重新读原生成员、比较其身份变化并更新受影响片段。成员从较早来源移除时检查其余组的缓存集合；居民、转组期间的重复来源仍只出现一次。成员枚举和归属哈希集中在变化组的成员；更新顺序片段仍需遍历G个群组确定偏移，对单个被移除成员搜索替代来源；List.RemoveRange/InsertRange会搬移变化片段之后的整段名单。因此单个减员仍有O(G+尾部长度)成本，多成员移除会重复搜索来源且多次搬移尾部；不能把完整轮询成本描述为仅与脏组成员数有关。交换只改对应片段；居民变化或组拓扑变化才完整重建合并表。
5. 冷启动边界发现片段偏移错误：位置名单先缓存两人，一人销毁，首次战斗合并过滤该人后仅剩一人前缀；下一次组交换若仍按居民缓存长度定位，会索引越界。正式回归复现20/21，最后改为保存实际合并的居民前缀长度。

成员列表写入机制已对照 `decompiled/Ifz/Gameplay/Units/Group.cs`：`Characters`（474行）直接返回列表；`AddCharacter/HandleCharacterAdded`（1247—1288行）在写入后通知；`RemoveCharacter`（1517—1546行）在移除后通知；`SwapTwoMembers`（2809—2815行）在交换后通知。`OnDestroy`（894—904行）会清空事件，是销毁生命周期，不能视为池复用。

缺少完整人数/交换事件的绑定只在原有0.5秒边界刷新该组，不连带展开其他组。组退役、销毁与Unbind清除订阅及成员引用。原有死亡终态、墓碑、镜像生成、基线流和伤害环形采样逻辑保留。

## 测量口径与已保存结果

每次变化测量均为1000居民、100组各200感染者，120次采样、游戏时间每次推进0.05秒。每组三次操作为加一人、移除该人、交换前两人，依次作用于40个组。先构建一次缓存，再测完整120次调用，包括居民轮询、成员读取、合并/去重、必要区段移动和受测输入变动；不只测原生读取。`member visits`是原生成员枚举次数，`identity hashes`是测试人物身份哈希调用次数，`bytes`是当前线程分配字节，`ms`是整个变化循环实测时长。

| 候选/记录 | 下一次采样可见 | 成员访问次数 | 身份哈希调用次数 | 分配字节 | 循环毫秒 |
|---|---:|---:|---:|---:|---:|
| 旧0.5秒缓存，`churn-baseline-run.log` | 36/120 | 240,004 | 未记录 | 102,240 | 276.088 |
| 全局事件失效，`churn-red-run.log` | 120/120 | 2,400,040 | 未记录 | 879,840 | 1,868.452 |
| 逐组成员缓存但完整合并，`churn-merge-red-run.log` | 120/120 | 24,040 | 2,544,040 | 24,480 | 1,359.126 |
| 片段合并、偏移修复前，`resident-offset-red-run.log` | 120/120 | 24,040 | 124,320 | 45,136 | 20.507 |
| 最终候选，`final-lifecycle-run.log` | 120/120 | 24,040 | 124,320 | 44,752 | 81.157 |
| 最终候选5次短测中位数，`final-repeat-run.log` | 每次120/120 | 每次24,040 | 每次124,320 | 每次44,752 | 17.076 |

前两次探针尚未加入身份哈希计数，明确不补造该列。单次耗时受到机器并行工作和JIT影响，不据此声称游戏帧率提升。确定性证据是每次变化仍下一次采样可见，而原生成员读取和去重工作均不再随全部20,000名感染者乘以120次采样。

偏移修复前一行仍是红样本：变化压力测试通过，冷启动销毁边界失败。最终5次短测均为21/21，通过范围为15.271—32.618毫秒；最终稳定场景120次采样不再访问原生成员，线程分配17,896字节。最终首次战斗合并测得5,005,160字节冷分配，包含建立逐组集合、归属和可见片段；该冷成本没有混入变化循环。

## 固定种子顺序差分

追加的独立探针仅位于 .hunt/full-mod-audit-136-20261205/unit-roster/UnitRosterRandom.cs，由独立 UnitRosterRandomProbe.csproj 包含真实 NetUnits.cs 与原有测试替身源编译。参考实现直接遍历居民、工人、敌组、玩家组的实际列表，使用引用相等集合按源次序构建完整结果；每轮将生产缓存返回值逐项以 ReferenceEquals 比较，并报告第一个不等位置及两侧全名单。共24批：12个固定32位XorShift种子，各600轮成员变动专测和600轮混合生命周期变动，共14,400个poll、52,182条命令和14,424次完整顺序比较，全部通过。成员专测累计触发39,397个人数事件、5,182次交换，7,901轮中同poll有多个群组事件；混合批覆盖居民出生/同计数替换/角色迁移/死亡，群组创建注册/重排/退休/销毁，以及同poll群间转组与重复成员。可影响居民和群组拓扑的轮次将模拟时间推进0.551秒，随后对齐既有0.5秒发现/居民刷新；仅群成员变化按下一次0.051秒poll即时对比。未发现生产差异，无最小失败轨迹，不改生产代码。完整批次和seed-by-seed结果在 random-diff-final-run.log，强制重建在 random-diff-final-build.log，首轮纯成员批次记录在 random-diff-run.log。

## 版本与重演

差分探针源 SHA256：6F4C98C68BA593F70685BCEEFE3FE3F22A046EFADF3889805D2B727A9B770045。差分探针 DLL SHA256：E36D928C8653D8FD6F04088DF5B464E8160CD79A0AAEAA215C1457F2CDDF5407。该DLL是离线测试探针，不是发布Mod DLL；探针源码也不进入Mod源码或正式RuntimeHarness。

基线提交 `5cae287f7bdf2e16eb388861f94137c71b94a4f4`，在共享main已有协调未提交修改上继续。没有恢复整份HEAD源码；`Build-CacheBaseline.ps1`仅从HEAD提取旧名单缓存方法生成隔离对照，保留当时已有的死亡/镜像/发送状态修复。正式生产写入仅 `modpack/src/NetUnits.cs`；正式测试写入仅 `modpack/tests/FullAuditUnitRosterScaleRegressionTests.cs`。版本1.3.6、wire7不变。未部署、发布、关机或提交。

最终NetUnits SHA256：`4B6B3EBA617C911A69700E5AFEC0A32F7741001BB2E6C0CF7222A2DC44303B60`。
正式名单测试 SHA256：`9713D0572BFBA038C54CFA4EBF5D51A24A4B9A5F921747190FFD6452B7E6BF77`。

所有记录位于 `.hunt/full-mod-audit-136-20261205/unit-roster/`。日志真实运行日期为2026-12-06，探针首行记录`+08:00`时间；原生语料、Unity/Harmony测试替身与真实NetUnits代码共同构成离线验证。使用.NET SDK 10.0.404，安装的运行时10.0.15；net8探针通过`--roll-forward Major`运行。最初直接按net8运行失败，原因是机器未安装.NET8运行时。

```powershell
dotnet build .hunt/full-mod-audit-136-20261205/unit-roster/UnitRosterFocused.csproj -t:Rebuild -p:UseSharedCompilation=false --nologo -v:q
dotnet --roll-forward Major .hunt/full-mod-audit-136-20261205/unit-roster/focused-bin/net8.0/UnitRosterFocused.dll lifecycle
```

使用 `-p:RosterSource=NetUnits.CacheBaseline.cs` 可重演旧缓存对照；该对照应在即时可见、订阅和压力断言上失败。`NetUnits.EventSnapshot.cs`保存全局失效红样本，`NetUnits.GroupCacheSnapshot.cs`保存完整合并红样本，`NetUnits.SegmentOffsetRed.cs`保存偏移红样本。原生/引用/运行环境差异都在对应构建与运行日志中保留。

窄化探针编译曾因遗漏共享测试替身依赖失败，未涉及生产缺陷；最终复用全部既有测试文件进行编译，仅运行指定套件。相关失败见`focused-fixture-incomplete-build.log`。`RosterRecheck.csproj`只重编译正式名单测试并引用已构建的片段候选，用于快速建立冷启动偏移红证据；该运行的生产快照是`NetUnits.SegmentOffsetRed.cs`。

## 最终验证

固定种子差分重演：

    dotnet build .hunt/full-mod-audit-136-20261205/unit-roster/UnitRosterRandomProbe.csproj -t:Rebuild -p:UseSharedCompilation=false --nologo -v:q
    dotnet --roll-forward Major .hunt/full-mod-audit-136-20261205/unit-roster/random-bin/net8.0/UnitRosterRandomProbe.dll 600

差分强制重建0错误、22项测试替身既有警告；运行24批均通过。

生产与正式名单测试已冻结为上述SHA256，测试后重新核对一致。2026-12-06 21:02:08 +08:00开始的最终定向运行124/124通过，含21项名单回归、死亡交付、人口镜像及网络回归；会话51283已退出0。`final-build.log`为强制Rebuild，22项既有警告、0错误；`final-lifecycle-run.log`保存完整断言。21:02:52—21:02:54 +08:00追加的5次短测均21/21，见`final-repeat-run.log`。`git diff --check -- modpack/src/NetUnits.cs`通过。

隔离探针DLL SHA256为`DFD4EE4BED11101469D7A2F2DF28CC5A8A609A527A0C460233B2636F9BE29EF4`，它是离线探针，不是发布Mod DLL。共享RuntimeHarness、正式bin、manifest均未改动；共享全量harness、原生门禁及实际游戏/多人渲染验收由主线统一执行。本专项没有运行中的测试进程，也没有待集成分支或额外提交。
