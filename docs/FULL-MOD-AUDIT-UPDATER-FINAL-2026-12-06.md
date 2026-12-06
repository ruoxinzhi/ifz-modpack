# 更新器特殊路径与测试进程收尾复核

## 结论与边界

- 已确认并修复真实安装器的特殊路径启动缺陷：目录中的 `^` 被 CALL 的再次解析改变；已定义环境变量形式的 `%NAME%` 被命令行展开。纯 Unicode 与原 `!path` 用例在旧启动命令下通过，不能笼统归因为 Unicode 或感叹号。
- 已确认并修复测试超时后的进程收尾缺陷：只 Kill 根 cmd 不会终止它的 ping；Kill 整棵树并只等待根 cmd，仍不能保证子进程目录句柄已经释放。
- 原全量记录中的首次 `!path` 超时触发原因本次未复现，没有认定为压力，也没有宣称已经查明或根除。原退出断言、字节一致断言、暂存删除断言及 10000 ms 成功等待上限均保留。主会话仍需完成最终全量门禁；若同一超时再现，新测试会留下 result、暂存状态及相关进程 PID。
- 生产写入仅 `modpack/src/AutoUpdate.cs`；回归写入仅 `modpack/tests/FullAuditAsyncLifecycleRegressionTests.cs`。未修改共享 RuntimeHarness、其他生产文件、共享构建产物、版本或清单；未提交、发布、部署、启动游戏或操作用户安装。

## 基线与受测环境

- 仓库：`C:/Users/Administrator/Desktop/IFZ/ifz-mod-dev`；分支 `main`，HEAD `5cae287f7bdf2e16eb388861f94137c71b94a4f4`，沿用原有脏树。候选版本仍为 1.3.6。
- 最终验证：2026-12-06 20:10:01.1113851 至 20:11:06.1388910，UTC+08:00，系统时区 `China Standard Time`。
- SDK：仓库 `tools/dotnet-sdk/dotnet.exe`，8.0.427；隔离目标 net8.0。全部 src/tests 顶层 C# 文件通过专用项目编译，StartupObject 为 `UpdaterFinal`；仅执行本报告列出的专项。
- 临时输出：`.hunt/full-mod-audit-136-20261205/updater-final/`。该目录内的脚本和进程只使用唯一命名的系统临时目录。

## 产品路径根因与修复

实际链路为 `DownloadWorker -> WriteApplyScript -> LaunchInstaller -> cmd -> apply-update.cmd -> copy/delete`。旧启动器先用 .NET 检查脚本存在，然后将完整安装路径插入 `/c call "完整路径"`。这项文件存在检查不能保护 cmd 对 `%...%` 的展开或 CALL 的再次解析；脚本内部的 DisableDelayedExpansion 也晚于脚本文件定位。

旧命令在受控目录中返回退出码 1，目标仍为旧字节，暂存 DLL 仍存在，没有 last-result。最终红灯分别使用含 `^` 的混合路径与仅含已定义 `%IFZ_UPDATER_LITERAL_PATH%` 的百分号路径；后者在测试前设定固定安全值，并在 finally 恢复原环境值，避免依赖机器原环境。

启动器改用 `/d /v:off /c apply-update.cmd`，安装目录仅经 ProcessStartInfo.WorkingDirectory 传递，命令行只含固定 ASCII 文件名。`LaunchInstaller` 返回真实 Process 句柄：生产调用立即 Dispose 自己的句柄，继续保留游戏退出后的安装进程；测试持有该句柄验证退出与收尾。没有更改安装脚本正文、重试次数或重试间隔。

回归现在通过真实 LaunchInstaller 启动，而不复制另一套启动命令。四类路径为原 `!path`、纯 Unicode、Unicode/空格/括号/`&^!` 混合目录、已定义 `%NAME%` 的字面目录。每类仍要求正常退出码 0、完整字节一致、暂存文件删除。

## 超时、重试与目录句柄

原测试超时后立即 `process.Kill()`，未等待退出便递归删除临时目录。真实更新脚本失败重试时会启动 `ping -n 4`，子进程继承 update 工作目录，杀死 cmd 不会释放仍存活 ping 持有的目录句柄。

受控试验锁住目标 DLL，给实际生成脚本的 sleep 前增加仅用于观察的 marker。确认 copy 已进入重试后：

1. 旧 Kill 根进程方案，即使额外等待根进程，也复现与原记录相同的 update 目录占用 IOException。
2. 中间方案 Kill(true) 并等待根进程仍复现该异常，证实不能把根进程退出等同于全部子进程退出。
3. 最终 StopInstaller 在终止前保留父 PID 与该 cmd 相符的 ping 进程句柄，终止树，分别等待根和所保留子进程退出并 Dispose；其后执行原来的严格目录删除。等待失败或目录删除失败都会继续报错。

子进程识别仅存在测试内，通过 NtQueryInformationProcess 读取当前 ping 候选的父 PID，不终止其他任务的 ping。日志记录自己的 root/ping PID 及退出结果。成功用例的 10000 ms 上限不变，另有 5000 ms 终止后等待上限。超时时先完成收尾再读取目标文件，避免与未结束的 copy 并发读取。

同一锁定试验在释放目标后，生产脚本按原有机制重试成功，退出码 0、完整复制且删除暂存。试验只观察现有 sleep，未缩短重试或替换复制行为。目录占用红灯中的孤立受控 ping 在其有限 sleep 结束后清理，原失败断言保留为失败，不折算为绿灯。

## 原失败产物复核与未决项

原记录为 `war-pact/workforce-final-full.log`，在 updater 的 exited=False/code=timeout/bytesMatch=True 后因目录占用中止。原清单所列真实受测 DLL 是 `war-pact/integration-bin/net8.0/WorkforceIntegration.dll`，不是该目录另一个 WarPactProbe.dll。

复核时 DLL SHA256 仍为 `B8101DF87EAA0DCD18B6629F2B9037FEED14F73F80A5367E63929F04CA648AC7`，与原清单一致。直接加载此 DLL，其 ApplyScript 与当前脚本完全一致；仅反射调用原 `!path` 私有用例连续 20 次通过。此外，修改前按当时共享源码重建的同一用例也连续 20 次通过。

这些观察排除了本次复验中的脚本正文漂移，并证明该路径并非稳定复现的解析失败；它们不证明原超时不存在，也不证明压力就是原因。没有重跑共享全量，首次超时的具体阻塞位置仍待主会话门禁及必要时的新诊断确认。

## 红绿与最终验证

下列路径均相对于 `.hunt/full-mod-audit-136-20261205/updater-final/`。

| 证据 | 检查结果 | 含义 |
|---|---:|---|
| `baseline-original.log` | 20/20 通过 | 修改前原 !path 用例 |
| `failure-artifact-repeat.log` | 21/21 通过 | 原 DLL 的脚本一致性及 20 次原用例 |
| `legacy/final-red.log` | 9/11 通过、2 失败 | 最终测试仅恢复旧启动命令，两类路径分别失败 |
| `cleanup-legacy-red.log` | 1/2 通过、1 失败 | 只杀根 cmd，目录仍被子进程占用 |
| `cleanup-tree-only-red.log` | 1/2 通过、1 失败 | 杀树但只等待根进程仍不足 |
| `final-00-suite.log` | 11/11 通过 | 四路径、旧代际检查/下载、缺失脚本错误及下载重载 |
| `final-01-baseline.log` | 20/20 通过 | 最终候选原 !path 重复 |
| `final-02-retry.log` | 2/2 通过 | 真实写锁重试及释放后恢复 |
| `final-03` 至 `final-12` cleanup 日志 | 20/20 通过 | 10 次根/子进程退出与严格目录删除 |

最终候选累计 **53/53 检查通过**。`build-final.log` 重编译为 0 错误、22 警告，完整警告明细保留于该日志。234 个编译输入在最终验证前后哈希无变化，完整列表见 final-inputs-before.json 与 final-inputs-after.json。

重建与运行使用 `-t:Rebuild -p:UseSharedCompilation=false -c Release`。复验入口：

```powershell
& '.hunt/full-mod-audit-136-20261205/updater-final/Verify-Final.ps1'
```

红灯工程在 `legacy/LegacyLaunch.csproj`，Prepare-LegacyLaunch.ps1 从当前 AutoUpdate 机械生成副本，只恢复启动命令；原生产文件不回退。红灯工程输出与最终工程输出完全分开。

## 最终哈希

| 文件 | SHA256 |
|---|---|
| `modpack/src/AutoUpdate.cs` | `F7764A86FFA1EE54995957DD97C37C97763D55259615D35B54C0ACE3CE8D2F3F` |
| `modpack/tests/FullAuditAsyncLifecycleRegressionTests.cs` | `0E4A91D9320B58643806FAA60B9E7CC8A580BD4E386B37C122E9CA784881955C` |
| `updater-final/bin/Release/net8.0/UpdaterFinal.dll` | `75049F5F72E0D92B71DA8734035E83CE4AE2F93C6C0A0E89366503917C491BF5` |

final-evidence.json 记录时区、命令所用入口、基线、各次退出码与计数。报告及红绿日志的冻结哈希另存 frozen-hashes.json。此分线完成后不再修改受测文件，等待主会话集成与全量门禁。
