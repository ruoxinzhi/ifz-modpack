# 降级施工、原生建造类型与管理链审查

## 范围和根因

- 当前候选 1.3.6 / wire 7，审查 NetLabor、NetKinds 全文，以及 NetBuild.Tick、NetDiag、NetNative、NetCatalogue 的实际消费者；使用现有 decompiled/Ifz 与 binaries/managed/Ifz.dll。
- NetLabor 不是所有施工的常态模拟器。NetPopulation.Authoritative=true 时，NetBuild.Tick 让原生独立居民分配负责施工；仅原生人口绑定未齐、真实工地仍存在时才走 BuilderSource → NetLabor.Near → ConstructableWork.Execute(Character)。专项实际从 NetBuild.Tick 驱动该可达降级路径。
- 旧帧快照冻结了成员资格和 owner，且扫描只判断 CLR null。Unity 对象销毁、Group.IsDestroying、人物死亡、AssignGroup 退出/转组、同帧归属修正后，旧成员仍可出现在 Near；在该帧 Enlist/Discharge 也不失效已构建快照。结果是退场或死亡角色继续施工、旧主人为新主人施工，以及施工队人数虚高。

## 修复

位置继续每帧懒采样一次；每次使用快照时检查活对象、原生死亡状态、当前 IGroup 和实时小队 owner。Enlist/Discharge 只在真实成员集合变化时失效快照，重复 Enlist 保持幂等；名单按对象去重。正常 Authoritative 路径仍不额外执行降级施工。

## 类型与排除项

- NetKinds 的七种可放置对象、单独接管入口、控制器和工厂均与现有 Ifz.dll 匹配；Building 和 ConvoyStructure 不被错误当成普通放置建造。未改生产映射。
- 几个旧分组名只影响当前没有生产 UI 消费者的兼容分页展示，不作为本轮缺陷。
- NetAdmin 已只读核对管理按钮、握手检查和持久化入口；沿用用户此前对封禁语义的排除，不擅自改变封禁策略。

## 实际证据

证据目录：`.hunt/full-mod-audit-136-20261205/labor-kinds/`。

- red-run.log：2026-12-06T18:33:43.5736850+08:00 开始，23 项中 8 项预期失败，包含真实工地执行已销毁组/人物、同帧死亡和退出、owner 修正及 Enlist/Discharge。
- final-run.log：2026-12-06T18:38:27.3865039+08:00 结束，25/25；native-final-run.log：18:40:04.7556207 至 18:40:05.0398835 +08:00，20 个真实程序集契约通过。原生边界包括 IGroup、死亡和位置，以及 ConstructableWork.Execute(Character)。
- 原有千人快照检查同时保留：120 个空闲帧不读位置，64 次工地查询合计只采样 1,000 次位置。
- 独立 final-full.log 不是通过结果：两项 Combat 提示红测当时尚未修复；独立入口未转发遥测子进程参数还造成四项遥测失败。主会话已修正该临时入口，并接入正式 RuntimeHarness；没有为这些结果弱化产品准入或遥测断言。
- 主会话强制 Rebuild 后 `integration-17-full-audit-labor-kinds-only.log` 25/25、exit0；正式完整入口 `harness-integration-17.log` 2798 PASS / 0 FAIL、exit0。该全量结果对应本次构建快照，后续协作源码变化仍需重建。

生产 NetLabor.cs SHA256：`A75CDF6223AA186CB2B1CE336711121D6F1F7E56E5DFF3302DAC93AC195ABB61`。
专项测试 SHA256：`D205E4008E4CB06DF30E70EC16B0A060DDBFD7786DBE44298C1608EB96D9E22D`。

正式复现入口：强制 Rebuild `modpack/tests/IFZ.ModPack.Tests.csproj` 后，执行测试 DLL 的 `--full-audit-labor-kinds-only`。本证据验证真实生产逻辑及原生程序集形状；实际 Unity 游戏调用仍随整体验收继续。
