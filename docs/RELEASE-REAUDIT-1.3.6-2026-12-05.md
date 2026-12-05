# 1.3.6 存档、建筑同步与客机权限复审

## 候选身份

- 开发根目录：C:/Users/Administrator/Desktop/IFZ/ifz-mod-dev。
- 基线：29a8437c6aa689a1fc30271dfccedc2e4ea6093d；修复分支：fix/release-reaudit-136-20261205。
- 产品版本保持 1.3.6；内部网络协议由 5 改为 6。
- 对照现有 decompiled/Ifz/ 语料，游戏版本 0.26.11.21 10 BETA；没有重复反编译。
- 本地候选 DLL：modpack/bin/IFZ.ModPack.dll，902144 bytes。
- SHA256：fb32c53e27b6d52513fbff06943438c10dda76cb191e5bb426b995fc50d0ae06。
- 最终清单生成时间：2026-12-05T13:26:14+08:00（北京时间）。跨会话任务的精确起始时间未记录。

## 玩家可见问题与根因

| 问题 | 根因 | 修复后的行为 |
| --- | --- | --- |
| 客机掉线、等待重连时，可以在本地发出移动、队伍意图、返回总部、生产或维修操作 | 若干入口把会话暂时不活跃当成单机，绕过客机权限 | 客机恢复期间继续保留客机身份与操作门禁；收到权威镜像仍可应用；明确离房后恢复真正单机行为 |
| 晚加入时城门、塔楼和农田看似建好，原生功能没有完成初始化 | 镜像只改状态，没有调用原生虚方法 OnConstructionDone | 静默完成镜像建造，再调用实际派生完成回调，保留城门动画、塔楼容量和农田订阅；不执行付费完工和障碍移除 |
| 耗尽的建筑被镜像成普通完工建筑 | 网络状态中缺少 Depleted | 增加独立耗尽状态并按原生状态机应用 |
| 客机维修费用、剩余用料、已消耗用料与房主不一致 | 只同步维修百分比，没有同步原生维修账本 | 同步实际费用、剩余量、总量和已消耗量，账本变化独立触发增量 |
| 材料送到建筑后，客机原生维修面板仍显示未送达 | 原生显示用量是 UsedResources 加 ResourcesContainer 中的箱子数量，旧镜像只有前者 | 另传房主箱子展示数；只替换原生面板的显示参数，不修改客机实物容器、搬运、消耗和退款 |
| 镜像结束或取消维修时，客机可能获得未实际支付过的材料退款 | 原生 DeleteWork 会退还 UsedResources，镜像账本却来自房主 | 退出旧维修前清空镜像已用账本；绑定具体建筑及维修任务的显示缓存随退出、重置或对象退场清除 |
| 原版存档已更新，但模组文件被占用，读档后旧差事奖励或旧联机物资再次恢复 | 原生存档和两个 sidecar 没有共同代际标识 | 原生临时存档内先写入本次 GUID；玩法、联机 sidecar 记录同一 GUID；读档拒绝错代数据，避免把旧奖励或钱包覆盖进新世界 |
| 原生覆盖存档时，旧目录已删而新目录移动失败，最后清理连新候选也删掉 | 原生顺序为删旧、移动新档、finally 清临时目录，缺少替换失败恢复 | 正式替换前同盘暂存完整旧目录；新候选移动失败立即恢复旧档；原生落位后报告失败也尝试恢复，失败时保留材料并记录确切路径 |
| 模组进度保存失败只有日志，玩家以为全部保存成功 | 失败没有传到可见 UI；原生弹窗临时不可用时提示又被消耗 | 后台只发布错误，主线程用原生消息说明；弹窗不可用时保留提示，间隔 5 秒、最多尝试 3 次，并使用现有通知行；后续完整保存成功清除过期提示 |
| 客机自动存档覆盖自己之前同城市的单机或房主存档 | 原生自动存档槽以城市和日期等命名，不区分当前联机身份；旧保护只管模组 sidecar | 已连接和重连中的客机在 SaveGame 前被拒绝；自动保存消费待执行标志，手动保存先用原生弹窗解释；房主、单机保持原生保存 |
| 客机从远征中心点击迁徙后锁住暂停和键盘 | 原生先进入迁徙确认、锁时间与键盘，再等待自动存档回调；客机存档被拒绝后没有完成事件 | 在原生迁徙入口前拒绝客机单独切图并解释原因，不进入锁定和保存等待；房主与单机仍可进入原生流程 |

## 存档与协议约定

1. 原生标识文件为正式存档根目录中的 IFZ.ModPack.snapshot，内容是 32 字符 GUID。标识在原生 try 内、删除旧档之前写入临时目录，临时根目录来自真实 SaveHandler.SavesTempPath。
2. gameplay.json 和 coop.json 分别提交；一项写入失败不阻止另一项尝试。读取时只接受与原生标识一致的快照，拒绝后不继续使用已反序列化的旧联机数据。
3. 旧存档双方都没有标识时保留历史玩法和殖民地数据；未绑定代际的活动差事在迁移时取消一次，避免无法判定奖励是否已入账而重复支付。下一次成功原生保存写入新标识。
4. 旧原生目录暂存于 TempSaves/.ifz-previous-<GUID>，不出现在正式存档列表。只有原生保存及应写的 sidecar 均成功后才清理。部分 sidecar 失败时保留旧原生材料；这不代表两个 sidecar 会自动回滚。
5. 若旧材料清理自身失败，记录路径，当前新存档与匹配 sidecar 仍有效；清理可能已删除部分旧材料，不承诺该残留仍为完整备份。
6. 建筑包增加耗尽状态和精确维修账本，因此内部协议必须升为 6。同为 1.3.6 但协议或构建不一致的客户端不能混用；握手会给出协议不一致提示。
7. 收包先解码并验证整包，再应用。资源条目有数量上限、原生枚举检查、非负有限值检查、去重及剩余加已用等于总量的宽整数校验；坏的后续记录不会导致前面的记录先被部分应用。

## 复现与独立复核

完整本地记录位于 .hunt/release-reaudit-136-20261205/；维修箱子展示的早期专项记录位于 .hunt/repair-crate-display-*.log。

| 失败记录 | 复现内容 |
| --- | --- |
| guest-recovery-red.log | 8 项断线客机门禁断言失败 |
| native-save-red2.log | 模组文件占用后的存档不一致；已付 30 的奖励读档后变为 60 |
| snapshot-atomic-red.log | 5 项原生临时准备及标识失败边界断言失败 |
| coop-checkpoint-red.log | 4 项联机存档代际断言失败 |
| native-replace-red.log | 3 项替换失败断言失败，包括旧档与候选同时丢失 |
| notice-retry-red.log | 4 项保存失败可见提示恢复断言失败 |
| guest-save-authority-red.log | 4 项客机原生保存权限断言失败，房主和单机对照通过 |
| guest-migration-red.log | 已连接、重连客机进入迁徙等待的两项断言失败 |

原生替换失败测试使用真实 Windows 目录句柄阻止重命名，执行对应原生 finally 清理后检查旧原生数据和 sidecar。维修测试覆盖晚加入的虚方法完成、耗尽状态、面板初次及再次打开、持续刷新、仅箱子变化的增量、取消不退款以及整包拒绝。

三项独立只读复核分别检查了原生保存替换与标识、建筑同步与客机恢复门禁、客机原生保存入口。迁徙等待卡死由独立复核确认后补测、修复并复核，其余没有确认新的缺陷。共享构建、最终回归和提交由主会话执行。

## 最终验证

测试宿主以 --no-incremental 重新构建；行为回归执行真实模组 C#，使用 .NET 8 Unity/Harmony 桩。正式 DLL 以游戏程序集引用编译为 net472、C# 7.3。

| 命令或检查 | 最终结果 | 本地记录 |
| --- | --- | --- |
| tools/dotnet-sdk/dotnet.exe build modpack/tests/IFZ.ModPack.Tests.csproj -c Release --no-incremental --nologo -v:quiet | 成功，0 错误、11 警告 | final-harness-build.log |
| IFZ.ModPack.Tests.dll --coop-native-save-only | 48 项通过 | final-coop-native-save.log |
| IFZ.ModPack.Tests.dll --functional-gameplay-only | 75 项通过 | final-functional-gameplay.log |
| IFZ.ModPack.Tests.dll --functional-structure-only | 48 项通过 | final-functional-structure.log |
| IFZ.ModPack.Tests.dll --guest-flow-only | 75 项通过 | final-guest-flow.log |
| IFZ.ModPack.Tests.dll --functional-infection-report-only | 21 项通过 | final-functional-infection-report.log |
| python -X utf8 -B modpack/tools/compile.py | 111 个源码文件，编译成功，0 错误、7 警告 | final-production-compile.log |
| python -X utf8 -B modpack/tests/run_regression.py | 569/569 顶层门禁，1779 项运行时断言通过 | final-full-regression-rerun.log |
| 安装器合成游戏树自检 | 46/46，通过 | modpack/manifest.json |
| python -X utf8 -B modpack/tools/build_manifest.py | 全量通过后刷新；DLL SHA256 与实物一致 | final-manifest.log |
| python -X utf8 -B modpack/tests/test_live_log.py | 7/7，通过 | final-live-log-tests.log |
| git diff --check | 通过 | 终端记录 |

首次全量结果 final-full-regression.log 中，钩子返回值断言还要求 7、而安装数量断言已要求 10，导致一项运行时断言失败；已统一按真实十个钩子检查，没有删门禁或降低条件。最终以 rerun 记录为准。表中五个专项数量互有包含，不与全量断言相加。

另外尝试过脱离 Unity 的真实 Harmony 挂钩实验：net8 宿主为 0/19，实际 Framework 4.7.2 宿主为 6/19，受 ILGenerator/默认接口与 Unity ECall 运行环境不匹配阻断。这两份探索记录不是通过证据，未计入上述门禁；对应 native-hook-smoke.log 与 native-framework-hooks.log 为 UTF-16LE。

本记录描述本地修复候选和自动化结果，没有进行游戏启动、线上部署、推送或替换现有发布标签及附件。
