# 占领后的原生劳工交接

## 范围与受测对象

- 目录：`C:/Users/Administrator/Desktop/IFZ/ifz-mod-dev`；候选版本保持 1.3.6。保留全部协作改动，本分线不修改 NetBases、NetCoop 或共享 RuntimeHarness。
- 本轮生产补充仅在 NetEconomy.StructureTransfer.ReleaseWorkers；沿用此前已实现的 Treasury 交接提交、原生工作枚举与经济绑定。NetTreasury 本轮未新增生产改动。
- 最终隔离工程将主会话的最新 NetBases、NetCoop 复制为 IntegratedNetBases、IntegratedNetCoop，复制时核对源文件 SHA256 一致；其余生产与测试文件从协作树编译。输出、红测变体与证据均在 `.hunt/full-mod-audit-136-20261205/war-pact/`。
- 最终正式专项和相邻用例于 2026-12-06 19:32:02--19:32:29 +08:00 运行。真实 DLL 合同读取现有 `binaries/managed/Ifz.dll`，并对照 `decompiled/Ifz/` 既有语料；未重新反编译、启动游戏、发布、推送、部署或关机。

## 根因与修复

原生 AggregateWorkWithBuilding.RemoveWorker(int) 先调用 AggregateWork.RemoveWorker；后者先退订子工作重分配事件，再执行 WorkBase.RemoveWorker，移除父名单并通知 OnWorkerRemoved，随后调用 WorkModule.UnassignWork(false)。最外层最后才执行 SetParentWork(null)。

因此，OnWorkerRemoved 在名单已经移除后抛异常时，CurrentWork、子工作和资源 dispatcher 可以经后备原生解绑完成清理，但 ParentWork 留在旧对象上。旧后备调用 UnassignWork(true) 再次走父名单 IndexOf；居民已经不在名单，父 RemoveWorker 不会再进入，SetParentWork(null) 永远不会发生。

修复在原生解绑之后重新读取 GetParentWork。仅在父对象属于本次捕获工作集合、且父 Workers 名单已经不含该居民时调用原生 SetParentWork(null)，最后再次检查 CurrentWork 和 ParentWork。通知中已分配到无关新工作的居民保持新分配；SetParentWork 已写入空值后其通知再抛异常，也按实际状态完成核对。

## 夹具与断言检测力

- Module 增加原生形态的 SetParentWork，并同步分配、移除和通知顺序；资源 dispatcher 从 WorkModule.UnassignWork 路径解绑，避免夹具提前释放资源而掩盖异常。
- Fixture 为 p3 配置真实可用的原生钱包；重入断言使用 `nestedAccepted |= ...`，检测任意一次嵌套成功。旧写法把 p3 的钱包缺失当作重入被拦截，且布尔累计方式会掩盖部分成功。
- 父通知异常在活动子工作与闲置子工作两条路径均复现，检查父子名单、dispatcher、CurrentWork、ParentWork、资源请求状态以及父解绑通知次数。另覆盖最终父解绑通知抛异常、通知期间进入无关新工作。
- 新增普通建筑和总部无法启动原生解绑的失败夹具。实际生产调用方必须抛出明确已提交异常，不能返回 false 让上层误以为旧主人仍持有建筑；核对新归属、新钱包和库房成员关系仍已提交。此用例验证错误传播，不声称能恢复拒绝解绑的原生模块。

## 实际验证

- `workforce-parent-red-build.log`：23 warning / 0 error；`workforce-parent-red.log`：25/27，活动和闲置父工作异常两项预期失败，均为父指针残留。
- `workforce-parent-green-build.log`：23 warning / 0 error；`workforce-parent-green.log`：27/27。
- `workforce-lock-mutation-build.log`：22 warning / 0 error；`workforce-lock-mutation.log`：26/27。仅隔离副本移除 Treasury 转移锁后，重入被接受，实际 owner=p3，回归准确失败。原生产锁始终保留。
- 最终 30 项夹具再次验证两个单变量隔离副本：`workforce-lock-final-mutation.log` 为 29/30，仅重入失败且 owner=p3；`workforce-parent-final-mutation.log` 为 27/30，活动、闲置及最终父通知异常三项均准确检测父指针残留。两个副本各自输出到独立目录，不修改生产代码或正式隔离 DLL。
- 最终两个变体初次使用 `--no-restore` 时因独立中间目录尚无 assets 各报 NETSDK1004，日志 `workforce-*-final-mutation-build.log` 保留；补还原后的 `workforce-*-final-restored-build.log` 均为 22 warning / 0 error、exit 0，分别耗时 4:53.71 和 5:05.74。该构建准备失败不计为行为断言失败。
- `workforce-final-build.log`：23 warning / 0 error；`workforce-final-workforce.log`：30/30，exit 0。
- `workforce-final-neighbors.log`：66/66，exit 0；包含战争外交 18 项和相邻占领、登记、外交保存及聊天 48 项。
- `native-workforce-build.log`：1 warning / 0 error；`native-workforce-contracts.log`：真实 Ifz.dll 的 13/13 契约与 IL 顺序检查，exit 0。
- `workforce-final-full.log`：2026-12-06 19:32:08--19:37:08 +08:00 执行隔离全量 C# 入口，记录 1,946 个 PASS 和 1 个 FAIL，随后异常终止，exit -532462766，不能作为全量通过。失败为 `Updater lifecycle: an exclamation mark in the install path remains literal during replacement`，实际 `exited=False code=timeout bytesMatch=True`；之后 `FullAuditAsyncLifecycleRegressionTests.UpdaterLiteralPath` 第 201 行删除临时目录时因 update 目录仍被进程占用抛 IOException。该用例及 AutoUpdate 不在本分线写入范围内；失败及原始栈完整保留，交主会话归因。

真实 DLL 检查覆盖 WorkBase、Work、AggregateWork、AggregateWorkWithBuilding 的 indexed RemoveWorker 继承/override；GetParentWork、SetParentWork、UnassignWork(bool) 契约；父字段先于通知写入；父名单先于通知移除；按居民移除依赖名单 IndexOf；aggregate 先退订子工作重分配监听；建筑父指针清除位于基类通知之后；CurrentWork 置空、当前名单移除、dispatcher 解绑、资源需求重置及最终通知的顺序。

本轮没有运行实机居民 AI、资源搬运或联机呈现。上述生产入口使用原生语义夹具，真实 DLL 检查读取实际方法与 IL，不把它们作为实机运行证据。项目正式 compile、Python 全回归、清单与跨分线最终验收由主会话在集成候选上集中执行。

## 复现与冻结

```text
tools/dotnet-sdk/dotnet.exe build .hunt/full-mod-audit-136-20261205/war-pact/WorkforceIntegration.csproj -c Release --nologo --no-restore -t:Rebuild -clp:ErrorsOnly -p:UseSharedCompilation=false
tools/dotnet-sdk/dotnet.exe .hunt/full-mod-audit-136-20261205/war-pact/integration-bin/net8.0/WorkforceIntegration.dll --workforce
tools/dotnet-sdk/dotnet.exe .hunt/full-mod-audit-136-20261205/war-pact/integration-bin/net8.0/WorkforceIntegration.dll --neighbors
tools/dotnet-sdk/dotnet.exe .hunt/full-mod-audit-136-20261205/war-pact/integration-bin/net8.0/WorkforceIntegration.dll --full
tools/dotnet-sdk/dotnet.exe build .hunt/full-mod-audit-136-20261205/war-pact/NativeCaptureWorkforceContracts.csproj -c Release --nologo -t:Rebuild -clp:ErrorsOnly -p:UseSharedCompilation=false
tools/dotnet-sdk/dotnet.exe .hunt/full-mod-audit-136-20261205/war-pact/native-workforce-bin/net8.0/NativeCaptureWorkforceContracts.dll C:/Users/Administrator/Desktop/IFZ/ifz-mod-dev
tools/dotnet-sdk/dotnet.exe build .hunt/full-mod-audit-136-20261205/war-pact/WorkforceIntegration.csproj -c Release --nologo -t:Rebuild -clp:ErrorsOnly -p:UseSharedCompilation=false -p:NetTreasurySource=UnlockedNetTreasury.cs -p:OutputPath=lock-final-bin/ -p:BaseIntermediateOutputPath=lock-final-obj/
tools/dotnet-sdk/dotnet.exe .hunt/full-mod-audit-136-20261205/war-pact/lock-final-bin/WorkforceIntegration.dll --workforce
tools/dotnet-sdk/dotnet.exe build .hunt/full-mod-audit-136-20261205/war-pact/WorkforceIntegration.csproj -c Release --nologo -t:Rebuild -clp:ErrorsOnly -p:UseSharedCompilation=false -p:NetEconomySource=BeforeParentCleanupNetEconomy.cs -p:OutputPath=parent-final-bin/ -p:BaseIntermediateOutputPath=parent-final-obj/
tools/dotnet-sdk/dotnet.exe .hunt/full-mod-audit-136-20261205/war-pact/parent-final-bin/WorkforceIntegration.dll --workforce
```

- NetEconomy.cs SHA256：`468BFFFA37D31C6D3525E9EFDE31C344B48111B2B9040063CEC731C22C7EBF18`。
- NetTreasury.cs SHA256：`5821F2AE8DE7B3FD679F953237FAE493ACE750C176BC7AD944E95343C3333F71`。
- FullAuditCaptureWorkforceRegressionTests.cs SHA256：`AAA66EA08D3AFD1E39B6637631A910528D38302E1A005F214289FD11C856205A`。
- 受测调用方快照 NetCoop SHA256：`8959488BF135DCDFC3277AFF12F7E8346E7FDCDBD902244F123488036A47297A`；NetBases SHA256：`EC5574701447FACF168E25095E0E36B1266E752F775306788D7C6993C12DFFE7`。
- 真实 Ifz.dll SHA256：`42CEFA0649388AAADE602399123D2D33D1FB12FC184C4F91EE3CA5EBFB276720`。
- 受测隔离 WorkforceIntegration.dll SHA256：`B8101DF87EAA0DCD18B6629F2B9037FEED14F73F80A5367E63929F04CA648AC7`。

分线冻结后不再改动上述生产及测试文件；主会话继续整合前应核对哈希，并在其最终候选上执行共享入口验收。
