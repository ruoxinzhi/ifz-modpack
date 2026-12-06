# 实体身份、伤害与退休链深查

本报告延续 22 域总范围，覆盖 `NetGroups`、`NetUnits`、`NetHorde` 与 `NetCombat` 的实际交叉契约。实体专项已完成离线红绿验证；实际游戏渲染与双机验收由总审计统一执行。

## E01：非玩家群组的人物身份未贯通伤害同步

- 原生 `Character.Factory` 对新角色调用 `CharacterInfo.SetCharacterId`，`Character.Id` 读取该 ID。客机通过 `GroupBuilder` 新建敌人，不能假设其随机角色 ID 与房主相同。
- 修前房主 `NetCombat.Collect` 读取包括敌方群组的 CombatRoster，以房主个人 ID 发伤害；`NetGroups.Describe` 却只为有玩家 owner 的小队填写 CharacterIds；`NetUnits.RebuildIndex/Find` 只覆盖居民/工人。
- 客机 `NetCombat.Apply` 把房主个人 ID 交给 `NetUnits.Find`，新生成敌人无法命中。既有感染者用例验证了波、组数和渲染启用，没有穿过个人伤害消费者。
- 已验证：生产 Collect → wire → Apply → Combat.Apply 命中随机本地原生身体，原生人物 ID 保持不变；成员减少时杀死被房主名单省略的具体身体，保留指定存活者及其血量。共享存档已有的同名原生身份先匹配，再为剩余房主 ID 分配随机本地身体。
- 新增成员由原生 GroupBuilder 构建后通过 Character.AssignGroup 加入原组；同人数替换或全员替换都先加入再杀旧成员，避免中途触发 Group.OnEmpty 和 Swarm.TryDestroy。

## E02：群组从原生名单消失没有对应的实体退休消息

- 修前 `NetGroups.Collect` 完整扫描后只删除 LastSentState；名单变空直接清表。没有向客机发 Members=0 的群组状态。
- `NetDelta` 的 gone 只删除自己的插值 `_tracks`，没有杀死/注销实际原生群组。`NetHorde` 的波退休覆盖尸潮，但不能替代普通匪徒、军方、移民或玩家小队链路。
- 已实现独立的已展示组登记，私人快照不推进普通变更基线，但其展示过的组仍能在消失后发送一次退休。退休与普通组状态共享 MaxPerMessage 上限，余下退休保留到后续批次。
- 已验证最后一组移除、私人快照后消失、2 条/批的 5 组退休、重复退休、新建同 ID 组，以及原生组、handle、目标位置缓存和人物映射一起清理。
- 玩家小队 Members=0 仍通过 Character.AssignGroup(null) 解散，居民保持存活；实际死亡由 Combat 通道处理。NPC 退休调用原生 KillAllCharacters；原生调用失败时保留 PendingGroups 与映射，恢复成功后才清理。

## E03：Unity 已销毁的居民仍被当作可用镜像

- 修前 `NetUnits.Apply/Find` 使用普通 object null 检查；Unity 对象已销毁但 managed wrapper 仍非 null。Index 可以继续命中已销毁实例，跳过重建并把权威状态写向旧实例。
- Apply、Find、重建索引和名单采集改用已有 GameBridge.Alive。已验证已 Destroy 的缓存项按权威 definition 重建，Find 返回新实例；只有 HP=0、尚处死亡动画中的有效 wrapper 则保持原身体，不重复构建。

## 其他已核对与继续项

- 已读 NetGroups 的全部收发、原生构建、成员调和、位置去重、handle 索引和生命周期。
- 已读 NetUnits 的全部收发、definition/role、环形采样、缓存和 combat roster。
- 已读 NetHorde 的完整波快照、virtual→physical、原生可见性、native Add、退休及 Bind。已验证已销毁 MirrorWave/Physical 的重建；重建 Swarm 会复用仍有效的原生实体组。
- 原生 `Swarm.GroupDefeated → TryDestroy` 会在最后一个成员消失时注销并延迟 Destroy 波；`Group.RemoveCharacter` 同时更新原生事件和群组状态。修复必须沿这些原生生命周期，不直接伪造可见标记。

## E04：尸潮部分构建失败与原生 Add 回滚

- 原生 Swarm.Add(VirtualGroup) 在已有实体组时拒绝加入且不抛错。修前虚拟组构建失败后仍加入实体组，后续虚拟组重试因此被永久挡住。
- 现在仅在虚拟批次完成后推进实体批次，Add 后确认原生名单确实含目标对象，再记录镜像缓存。
- 原生 Add 在挂接后抛错时，退休新组、移除原生名单中的部分挂接、清除相关目标映射；后续权威快照可重试。红测曾得到 virtual=0/physical=1 与 rollback=False/physical=2，绿测分别为 virtual=1/physical=1 和 rollback=True/physical=1。
- Wave 先于 Groups 到达时，后到的组名单绑定 Wave 已建的同一原生身体，个人伤害随即命中；既有感染者用例保留 Groups 先到的采用路径。

## 证据与复验

全部实体构建与日志独立写入 .hunt/full-mod-audit-136-20261205/entities-deep/，未修改共享构建输出、manifest、版本、部署或发布状态。

| 阶段 | 日志 | 结果 |
| --- | --- | --- |
| 原始 7 项 | initial-red.log | 7 个预期失败 |
| 扩展身份、退休、销毁缓存 | expanded-red.log | 16 个预期失败 |
| 同组全员替换事件顺序 | swap-red.log | 空组事件红测；另记录线协议血量量化后的预期调整 |
| 共享存档身份与 owned 解散 | shared-owned-red.log | 2 个预期失败 |
| 原生 Add 失败边界 | native-add-red.log / native-add-green.log | 2 红后 22 项全绿 |
| 原生退休失败恢复 | retirement-retry-red.log | 1 个预期失败，其余 24 项通过 |
| 最终实体专项 | final-entity.log | 25/25 通过 |
| 既有移动兼容 | final-movement-compat.log | 8/8 通过 |
| 既有原生操作兼容 | final-native-compat.log | 4/4 通过 |
| 完整运行时回归 | full-harness-final.log | 2431 条 PASS，0 条 FAIL，HARNESS: PASS |

最终测试程序集为独立目录 bin/IFZ.ModPack.Tests.dll，SHA256=D465807DD876FC97E0A1262F9C82E7C4C60AC81704E132B9B939E1E2B4005F24。这是 net8 运行时测试程序集，不是发布插件 DLL。final-build.log 为 0 错误、12 项现存非实体警告的实际构建输出。

最终结果核对时间为实际命令输出 2026-12-06T10:14:19.3484076+08:00。source-hashes-before-tests.txt 与 source-hashes-after-tests.txt 中 NetGroups、NetUnits、NetHorde 及本专项测试的 SHA256 完全相同；该次测试没有把并行变化后的新源码误当作已测内容。首次完整回归 full-harness-first.log 的 9 项失败属于中间候选，其中玩家解散问题已由本分工修正，其他入房基线消费问题由主线并行工作修正；最终全量结果取 full-harness-final.log。

复验从仓库根目录执行，构建使用 modpack/tests/IFZ.ModPack.Tests.csproj、Release、BaseIntermediateOutputPath 指向上述独立目录的 obj/、OutputPath 指向 bin/，避免改写共享输出。随后通过 tools/dotnet-sdk/dotnet.exe 运行该 bin/IFZ.ModPack.Tests.dll：参数 --full-audit-entity-lifecycle-only 为 25 项专项；--functional-movement-only 为 8 项兼容；--functional-native-only 为 4 项兼容；不带参数为完整运行时回归。

当前证据属于原生契约由既有游戏语料核对、生产同步代码在离线 Unity 测试宿主运行的结果。没有重新反编译，没有在本分工内启动游戏或执行双机验收；实际渲染、延迟销毁的帧时序及最终整合候选仍由总审计验收。
