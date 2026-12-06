# 居民与尸潮规模链专项

本专项延续 1.3.6、wire 7 的全 mod 根因审计；独占修改 `NetUnits.cs`，新增 `FullAuditPopulationScaleRegressionTests.cs`。没有发布、部署或修改原生模拟频率。

## 已复现并修正

1. 私人居民基线的首次 `MoveNext` 调用 `CachedRoster(true)`，在首次分帧前清理全人口 ID 缓存并构建全部战斗名单。1000 居民加 1000 感染者时首次读取 1064 次 ID、遍历 1000 名感染者；8000 加 8000 时分别为 8064 和 8000。现在先复制居民、工人原生列表中的 managed 引用，再以每 32 个候选推进，两个来源按对象去重。读取属性、存活检查、定义序列化与 wire 编码均发生在分批路径；私人基线不推进共享名单缓存。
2. 普通位置采样每 0.5 秒刷新名单时，`PruneSentState` 通过反射重新读取全部居民 ID。8000 人的一个 400 人窗口为此读取 8800 次 ID。现在记录每个已发送 ID 对应的对象，并使用本次 Gather 已建立的居民对象集合移除退休状态，窗口 ID 读取为 800 次（Describe 与归属各一次）。删除状态时同时清理定义与时间戳。
3. 原生对象在名单缓存有效期内销毁后，旧 `Describe` 仍能读取 managed 字段并发送位置和创建定义。现先使用既有 `GameBridge.Alive` 判定；不把 HP=0 的有效 wrapper 等同于已销毁对象，不改变伤害、组成员或角色转换规则。

原生契约已核对 `decompiled/Ifz/Controllers/CharacterLogic/CitizensController.cs:76`、`Gameplay/Units/Player/Workers/WorkersController.cs:71` 与 `Gameplay/Units/Group.cs:474`：属性返回现有 `List<Character>` 或其 IReadOnlyList 视图。复制引用避免分帧期间的招募、死亡或转职使原生枚举器失效。

## 证据

目录为 `.hunt/full-mod-audit-136-20261205/population-scale/`。

- `red-final.log`：2026-12-06T11:51:53.4750354+08:00 至 11:51:56.0906731+08:00，7/11 通过；四项预期失败覆盖上述三条根因。
- `green-first-run.log`：2026-12-06T11:54:27.6119350+08:00 至 11:54:28.3746751+08:00，11/11 通过。8000 居民首次与后续推进均为 64 次 ID 读取、首次感染者遍历为 0；普通窗口为 800 次 ID 读取，完整战斗名单仍为 16000 人。
- 增补用例覆盖两条同时枚举的私人快照、普通采样交错、原生名单中途变更、居民/工人重复、取消后重入、正常环形公平性及离开后同 ID 返回时重新发送定义。
- 第一次完整宿主运行 `green-full-run.log` 共 10 项失败，其中 8 项伤害绑定失败来自专项夹具只执行 Unbind、未还原 `_characterType` 等反射字段，使后续用例选中不含 Health 的测试类型；另两项为结构工作显示退休的 `UnassignCalls` 断言。已修正夹具还原；该轮不是最终全量结论。
- 全局 `dotnet` 仅有 10.0.15 runtime，第一次执行 net8 宿主失败，保留于 `red.log`；后续全部使用仓库 `tools/dotnet-sdk/dotnet.exe`。`red-executed.log` 的首次 1000 人夹具受 JSON 首次加载导致反射类型缓存失效影响，已预热序列化后重跑；红测结论取 `red-final.log`。

上述毫秒数是 .NET 8 离线宿主的调用耗时，包含运行环境与 JIT 噪声，不能换算为游戏 FPS 或宣称原生游戏帧率提升。实际游戏主线程、Unity 原生对象与双机时序尚未在本专项运行。

最终专项运行位于 `verified-full-run.log` 开头：2026-12-06T12:00:28.5666637+08:00 至 12:00:29.1197092+08:00，13/13 通过。`verified-build.log` 构建为 0 错误、22 项既有告警。受测内容 SHA256：

| 文件 | SHA256 |
| --- | --- |
| `modpack/src/NetUnits.cs` | `546C448BF2FA47227CA928B809BFDD5829D06373EA99B970EB86CF1C7ACE6342` |
| `modpack/tests/FullAuditPopulationScaleRegressionTests.cs` | `E48F3FE74C8080231CB42311158319F9628F2A69156DD1B711F516E8D6191D23` |
| `verified-bin/PopulationScaleProbe.dll` | `400B07AFB14A7308FACB67C760DE3A72126FBC706E90EBB2DA8D930EC0C434FB` |

此 DLL 为独立离线测试宿主，不是待发布游戏 mod DLL。`final-input-hashes.json` 和 `verified-hashes.json` 保存上述源码测试前后的相同哈希。

同一最终宿主随后执行完整 `Program.Main`，`verified-full-run.log` 最后一行为 `HARNESS: PASS (0 failures)`，原有宿主的 `PASS  ` 行共 2620 条；加上开头专项 13 条，总计 2633 条通过。进程退出 0，结果核对时间为实际命令输出 `2026-12-06T12:02:43.5661844+08:00`，宿主没有记录精确的全量结束时刻。先前中间候选的 10 项失败均未在该最终宿主重现；未为通过本专项修改任何共享测试断言。`verified-after-run-hashes.json` 再次核对 NetUnits、专项测试、NetCombat 与该宿主 DLL 的哈希。

共享 `RuntimeHarness.cs` 未由本分工修改。主线应将 `FullAuditPopulationScaleRegressionTests.Run(Check)` 接入专项与全量入口；本次独立 Probe 已显式运行该专项，再调用完整宿主。由于其他分工继续修改共享源码，这个哈希只标识受测的离线候选，最终整合仍由主线验收。

## 需要主线继续处理的正确性问题

`death-loss-red.log` 已独立复现：2026-12-06T11:57:39.1129832+08:00 至 11:57:39.1988662+08:00，先通过生产 `NetCombat.Collect` 发送 1 个存活居民；房主 HP 归零、从原生居民名单移除并销毁后，在缓存刷新时间调用生产 Collect、编码、解码、ApplyTo，死亡状态为 0 条，客机仍为 100 HP。

最终宿主再次独立复现于 `death-loss-verified-red.log`：2026-12-06T12:01:38.3864600+08:00 至 12:01:38.5567555+08:00，读数相同。受测未修改 `NetCombat.cs` 的 SHA256 为 `24E9A445DC7768FA8AD6602D8CB62B9848391FD3D815DF7C094BD3F151458483`。

来源链为 `Character.OnCharacterDeath:1287 → DestroyCharacter:1169 → OnCharacterDestroyed:1236`，居民 `RemoveCitizen:241` 与工人 `RemoveWorker:260` 立即移出原生名单；`NetCombat.Collect` 仅采样当前 `CombatRoster`。规模越大，游标到达前发生移除的窗口越大；即使单居民也能在刷新边界复现。NPC 组成员退休已有身份链处理，普通居民没有相应死亡墓碑。

本专项未擅自修改 `NetCombat` 或补一个限时保留尸体的兜底。应由主线在原生死亡边界捕获可靠身份与死亡状态，并让有上限的待发送死亡队列进入既有伤害 wire；还需区分死亡、转职、解散和换图，且不可在普通居民位置刷新中推断“消失即死亡”。独立复现入口：`PopulationScaleProbe.dll --death-loss`，预期退出 1 表示缺陷仍存在。

## 剩余规模链

- 普通 `CachedRoster` 仍每 0.5 秒完整枚举居民/工人并展开敌方与玩家组成员；8000 加 8000 的窗口仍会遍历 8000 名感染者。本次只消除了额外全 ID 读取，没有声称所有名单构建均受分帧预算约束。若进一步分帧，需要保留名单变更与伤害的及时可见性，先解决上面的死亡事件遗漏。
- `NetCombat.BaselineStream` 首次仍调用完整 `NetUnits.CombatRoster`；本次私人居民流已经解除其提前调用，但伤害基线自身仍存在完整名单准备成本。
- `NetHost.AttributePlayerSquads` 从每帧 `HostBroadcast` 被调用，对所有玩家小队及成员重新读归属；它还在统一初始流开头调用。这条链由主线负责，不能只因已有 owner 就跳过，因为存档 handle 复用和原生成员归属变化仍是支持行为。
- `NetStructureOrders.RefreshCandidates` 的 0.75 秒刷新仍完整扫描已有结构、所有权、身份与工作清理，需另做实际规模测量。主线在本报告交接时已另行红测 BaselineStream 首次筛过 4097 个未认领建筑才返回，并将其修改为 `Structures(false)` 引用快照、每 128 个候选让步后再过滤 owner；这部分属于主线证据与主线改动，不计入本分工受测宿主的通过范围。

## 再现命令

```powershell
tools/dotnet-sdk/dotnet.exe build .hunt/full-mod-audit-136-20261205/population-scale/PopulationScaleProbe.csproj --no-restore -v:q
tools/dotnet-sdk/dotnet.exe .hunt/full-mod-audit-136-20261205/population-scale/bin/Debug/net8.0/PopulationScaleProbe.dll
tools/dotnet-sdk/dotnet.exe .hunt/full-mod-audit-136-20261205/population-scale/bin/Debug/net8.0/PopulationScaleProbe.dll --full
tools/dotnet-sdk/dotnet.exe .hunt/full-mod-audit-136-20261205/population-scale/bin/Debug/net8.0/PopulationScaleProbe.dll --death-loss
```

最终复验使用相同项目并指定 `-p:OutputPath=verified-bin/`，执行文件为 `.hunt/full-mod-audit-136-20261205/population-scale/verified-bin/PopulationScaleProbe.dll`；该输出路径没有 `net8.0` 子目录。
