# 全房任务与里程碑奖励结算审查

## 范围与当前状态

- 覆盖 `NetObjective.Complete/Tick`、`NetMilestone` 奖励入口、`NetCoop.GrantReward` 与同一协作存档中的欠付/钱包数据，以及 `NetTreasury.Deposit/ForceGain`。保留既有并行改动，不修改版本，不提交、发布或部署。
- 专项测试为 `modpack/tests/FullAuditRewardSettlementRegressionTests.cs`，由独立 `.hunt/full-mod-audit-136-20261205/RewardsBoundaryProbe/` 反射加载明确指定的测试 DLL。测试不依赖生产专用入口。
- 首轮 8 项为 2 通过、6 失败（`rewards-red-08.log`）；核心修复后 7 通过、1 失败（`rewards-green-08-01.log`）。补充保存/重进/跨世界用例后为 11 通过、1 失败（`rewards-green-12-01.log`、最新 `rewards-green-12-02.log`）。剩余项为 `NetPatches.PayMilestone` 消费者尚未转接至新的持久化批次入口，不能宣称里程碑全链已完成。
- 相关 `ObjectivePersistenceRegressionTests`、`FunctionalSettlementRegressionTests`、`GameplayAuditRegressionTests`、`CoopNativeSaveRegressionTests`、`FunctionalRoomAuditRegressionTests` 合计 965 条断言，最终全部通过（`rewards-related-02.log`）。

## 已确认根因

1. `NetObjective.Complete` 在逐人发奖励前设置 `Done` 并累加 `Completed`；某人入库失败只记录 WARN。后续 Tick 不会再次完成，保存也没有欠付记录，因此该人的奖励永久丢失。`NetPatches.PayMilestone` 的逐资源发放有同样缺口，且对应 `Reached` 已前移。
2. 既有 `decompiled/Ifz/Gameplay/GameResources/ResourcesContainer.cs:319` 的 `ForceAddResource` 顺序为资源字典增加、容量记账、`OnResourceAdded`、`OnResourcesUpdated`。末端事件异常不是资源拒绝，旧 `Deposit` 却将整次调用返回 false。直接针对 false 重试会重复发放已到账部分。
3. `MainResourcesContainer.cs:54` 在调用基类后继续记录采集/生产统计和口粮保质期。仅用异常后的余额差额猜成功，或在基类首次通知时视为整次原生调用完成，都不能覆盖这段后置原生记账。
4. 原生通知可以重入保存。若余额先变、欠付标记在整个调用返回后才清除，通知中的存档会同时保存“已到账钱包”和“仍欠付任务”，读档后再次发放。必须让提交和欠付状态在向外通知前保持一致。

## 本轮实现

- `NetTreasury.Deposit` 在同步原生入库期间临时延后两个资源通知；原生入库（包括派生容器的保质期记账）完成并恢复原始订阅后，先调用内部提交回调，再逐个通知原有监听者。一个监听者异常只记录通知失败，不改变已提交入库的成功结果，也不阻断后续监听者。原始订阅在通知前恢复，监听者在通知中增删订阅不会被覆盖。
- 普通 `Gain` 保留原生容量拒绝；奖励和精确退回沿用 `ForceGain`。原生写入前拒绝仍返回 false，不触发已到账标记。该调整以现有原生 `ResourcesContainer/MainResourcesContainer` 的两项事件形状和主线程同步调用路径为依据。
- `NetCoop` 以奖励批次键冻结完成时领取者与每笔资源。每笔记录资源、数量、领取者、已付标记和已尝试次数；成功标记在资源提交回调中完成，早于任何原生通知。成功者不会随其他人的失败再领一次；重复调度同一批次不会重新生成领取权益。
- 自动入库最多尝试五次，每次间隔五秒，每次处理最多检查十六笔。耗尽后保留欠付，显示“重试补给发放”；人工重试只重新启用未付项。尝试次数随存档保留，运行时截止时间在加载后重新锚定。按钮闭包检查世界代次，旧世界按钮不能处理新世界任务。
- 批次与钱包一起由 `NetCoop.CaptureSaveSnapshot` 捕获，沿用现有原生快照标识校验与原子 sidecar 替换。后续实时补发不能改变已经冻结的保存内容。加载为无记录的旧 sidecar 不会凭空重建历史奖励。
- `ResetSaveState`、新世界和 guest 切图所用的 `Reset` 清除当前内存批次和按钮；保存过的欠付随对应快照重新加载。欠付领取者进入既有恢复资产保留集合，退出重进仍保留原领取身份。已全部付清的旧任务批次在下一任务开始时清理；里程碑最多四个常规批次，保留作为重复调用凭据。
- 任务完成、里程碑通知现在可以区分“已全部到账”和“已到账 X/Y 笔，未到账部分已保留”。客机/旧存档没有批次详情时，任务行仅显示已完成，不捏造已付状态。

## 消费者接入要求

该文件不占用另一代理负责的 `NetPatches` 编辑区域。已准备好以下接口，仍需其消费者集成后重跑专项：

- `NetPatches.PayMilestone(string[] pairs)` 的函数体转调 `NetMilestone.Pay(pairs)`，替换当前直接循环 `GrantReward` 的实现。保留这个既有私有签名，现有原生奖励专项也通过它验证保证入库。常规奖励可直接调用 `NetMilestone.Pay(day)`，两种入口共享相同批次身份。
- `NetObjective.OnComplete` 的玩家通知使用 `NetObjective.CompletionNotice(state)`；房间事件详情也应采用实际结算状态，不能继续无条件声称每人已得到一份补给。
- `NetObjective.Tick` 已驱动公共欠付重试，不需要再加一条重复轮询。`NetMilestone.NoticeText(day)` 已按对应批次显示准确状态。

## 验证方式与边界

- 独立构建只写 `.hunt/full-mod-audit-136-20261205/rewards-obj/` 和 `rewards-bin/`，日志 `rewards-red-build.log`、`rewards-green-build-01.log`、`rewards-green-build-02.log`、最新 `rewards-green-build-03.log` 均为 12 警告、0 错误。共享 harness 入口及 manifest 留给主会话登记。
- 构建使用 `dotnet build modpack/tests/IFZ.ModPack.Tests.csproj -c Release -p:BaseIntermediateOutputPath=<repo>/.hunt/full-mod-audit-136-20261205/rewards-obj/ -p:OutputPath=<repo>/.hunt/full-mod-audit-136-20261205/rewards-bin/ --nologo`，首次还原后可加 `--no-restore`。
- 本机只有 .NET 10.0.15 运行时，执行 net8.0 测试使用 `dotnet --roll-forward Major <repo>/.hunt/full-mod-audit-136-20261205/RewardsBoundaryProbe/bin/Release/net8.0/RewardsBoundaryProbe.dll <repo>/.hunt/full-mod-audit-136-20261205/rewards-bin/IFZ.ModPack.Tests.dll FullAuditRewardSettlementRegressionTests`。运行器首行打印实际程序集路径，避免静态引用加载旧候选。
- 既有 `AdoptionBoundaryProbe` 因静态引用旧 `IFZ.ModPack.Tests.dll`，不适用于验证新增测试类型；第一次奖励尝试出现 TypeLoadException，不算红灯证据。上一轮 HQ 的 108 项关联回归已用本轮无静态依赖运行器重验通过，日志 `hq-deep-related-green-reflection.log`。
- 首次扩大关联回归的 `rewards-related-01.log` 为 964 通过、1 失败，唯一失败名为 `Background logging: workers keep the cached path and defer Unity sinks to the main thread`，实际 `pumped=False`。核对后确认运行器未按完整 harness 约定启动本地 Telemetry 队列，故 `Telemetry.Queued` 不递增；只给独立运行器增加 `Telemetry.Boot(emptyEndpoints, null, false)`，保持上传关闭后，同一候选重验得到上述 965/965。该首次失败没有隐去，也不作为奖励生产缺陷。
- 当前证据是离线真实生产入口与精确资源事件形状；真实游戏资源监听者、保存/加载和客户端反馈仍需主会话按最终候选统一验收。

## 主会话消费者集成复验

- 保留私有 `PayMilestone(string[])` 的既有入口，函数体统一转调 `NetMilestone.Pay`，不再直接循环发奖。任务完成的弹窗和房间事件使用同一模块生成的真实结算内容，欠付时不声称全部到账。
- 公共 RuntimeHarness 已登记 `FullAuditRewardSettlementRegressionTests`，新增 `--full-audit-rewards-only` 并接入完整运行时门禁。
- 主会话独立观察 `rewards-root-red.log`：11 通过/1 失败，唯一失败是里程碑消费者没有保留失败领取者的权益。接入后 `rewards-root-green.log`：**12/12**，实际覆盖该私有消费者、存档往返、重入通知、重连及旧按钮代次。
- 当前仍是中间候选；最终全量门禁、真实原生事件兼容检查及受测哈希统一由总范围验收继续，不以本专项替代。

## 原生通知订阅顺序复查

- 后续独立检查发现：`OnResourceAdded` 的监听者可以替换下一事件 `OnResourcesUpdated` 的订阅。若延后通知固定使用入库前保存的两份委托，就会调用原生本不会再调用的旧监听者，并漏掉新监听者。
- `rewards-notification-order-red.log` 实际为 12 通过/1 失败。发布每个事件时读取其当前字段，再固定该事件的调用列表逐一执行，保留原生跨事件的订阅修改顺序。
- `rewards-notification-order-green.log` **13/13**，包含新订阅顺序、异常监听隔离、重入存档与补发等既有路径。
- `native-build-performance-integration-05.log` 基于重新编译的插件和实际游戏 DLL，验证资源写入/容量记账先于 added/updated 事件，以及食物容器派生记账位于基类入库之后。
