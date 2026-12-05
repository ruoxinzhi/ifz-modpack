# 1.3.6 功能、UI 与性能复核收尾

## 候选与范围

- 基线：`main` / `98db1cf`。承接上一轮留下的运输回归测试，完成已确认的 5 处缺陷修复。
- 版本保持 `1.3.6`，联机协议保持 `6`；对照现有 `decompiled/Ifz`、游戏 `0.26.11.21 10 BETA`，没有重新反编译。
- 覆盖运输派遣与双程装货、施工人员快照、和平与战争围攻更新、房间聊天分页及阅读状态。三个只读代理分别复核运输、性能与聊天链路，主会话负责全部修改、构建和集成。

## 功能修复

| 玩家遇到的问题 | 根因与证据 | 修复结果 |
| --- | --- | --- |
| 没有车仍能按整车载量派出运输队 | `VehiclesController` 是场景容器中的 `SerializableType` 普通类，旧实现却用 Unity 场景对象查找；车辆 `Position` 返回的 Vector3 坐标又被当成属性读取。原生依据为 `Controllers/VehiclesController.cs`、`Serialization/SerializableType.cs`、`Installers/GameInstaller.cs` 和 `Gameplay/Vehicles/Vehicle.cs` | `NetTrade.VehiclesNear` 使用现有 `GameBridge.Resolve/Member` 和 Vector3 字段，已知空车库正确采用 150 徒步上限，附近有效车辆采用 500；废弃车辆和半径外车辆不计入 |
| 徒步队能送出少量物资后带回 500 | `Dispatch` 只用实际运力检查去程，返程只受全局 500 限制 | 同一次派遣计算一次运力，去程和返程均在扣款、建立车队和移动前验证，拒绝时保留库存且不发出移动指令 |

车辆层确实不可用时保留原有 500 兼容处理；本次没有更改按基地附近车辆估算运力的既有设计，也不在途中重新改变已经派出队伍的承载条件。

## 性能修复与工作量

- `NetLabor.BeginFrame` 原先每个主机帧都遍历工人并反射位置，即使没有工地或接管任务；现在只作失效清理，第一次 `Near` 查询建立当帧快照，其他工地和席位复用。`NearEntry` 改为值类型，取消逐工人的快照对象分配。
- `NetWar.Tick` 原先在全房和平时仍调用绑定到 `NetGroups.Collect(true)` 的强制群组扫描，并构造建筑视图、执行建筑与小队的交叉检查；现在和平分支跳过围攻采样和占领计算，继续执行已有产权清理。
- 停战会清除围攻压力和攻击者，不清战功；暂停不采样、不推进；重新宣战仍需完整 300 游戏秒，同盟成员代战和守军打断规则保持有效。

实际运行的回归工作量：

| 场景 | 观察到的结果 |
| --- | --- |
| 8 个席位、1000 名工人、连续 120 个无查询帧 | 位置读取 0 次 |
| 同一批人员在一个活动帧内接受 64 次工地查询 | 总计读取位置 1000 次，跨席位人员筛选正确 |
| 两名工人、连续两个有查询帧 | 每帧各读一次，同帧其他席位复用；下一帧能观察到人员移出范围 |
| 全房和平或围攻后停战 | 强制群组快照调用 0 次，压力清空 |
| 和平期间受控建筑损毁 | 从产权导出中移除，归属修订号增加，世界状态标脏 |

这些数字是回归宿主中的实际调用计数；没有换算成游戏帧率、CPU 百分比或内存 MB 收益。

## UI 检查与修复

检查了聊天的完整性、实际文本宽高测量、单词换行、紧凑画布、组合字符与表情、历史冻结和缩放定位。复用既有原生字体、控件、皮肤与布局，不改变界面视觉设计。

| Before | After | Why |
| --- | --- | --- |
| 先用字符宽度估算分页，再对整页按实际字体截断；8 条长消息只有 5 条可完整取回 | 分页统一调用 `NativeTypography.Fits`，已经容纳的整页直接显示 | 截掉的消息尾部原本不会进入相邻页，属于真实内容丢失 |
| 单条合法长消息在紧凑画布中被截尾 | 仅对超页单条消息按完整文本元素切片，所有片段均可翻阅 | 保留完整正文、组合字符和代理项，不用省略号替代尾文 |
| 历史锚点只记录消息编号 | 锚点记录消息编号与片段偏移 | 同一条消息跨多页时，缩放后仍能找到原来正在阅读的位置 |

8 条长单词消息已全部按原顺序、无重复地取回；183 个 UTF-16 单位的合法格式化 Unicode 消息在紧凑布局分成 2 页，拼回后与输入完全一致，每页通过字体测量。历史滚动更新不替换正在阅读的快照，明确返回最新页后恢复实时消息。UI 结论来自生产构建器与 TMP 测量边界夹具，本轮没有启动游戏。

## 复现、反向检验与修正记录

证据目录：`.hunt/functional-ui-perf-136-20261205/`。

- `labor-red.log`、`war-red.log` 分别记录惰性快照与和平早退修复前的 3 项、2 项预期失败。
- 初始运输夹具没有同步 `ReflectionUtil._assemblyCount`，映射会被自动清空，早期 `transport-red.log` 不单独作为最终因果证据。修正夹具并获得绿色后，临时恢复旧车辆查找，`reverse-vehicle-red.log` 在控制器实际可解析的前提下重新出现 5 项预期失败。
- 单独撤掉返程限重时，`reverse-return-red.log` 仅返程超载断言失败，其余运输边界保持通过。
- 恢复旧聊天分页函数时，`reverse-chat-red.log` 出现 4 项预期失败；仅忽略片段偏移时，`reverse-anchor-red.log` 的历史冻结和缩放定位 2 项失败。上述临时改动均已恢复。
- 早期完整红灯探索中，两条占领测试用了无法完成原生交接的空总部，已改用受支持的普通受控建筑交接路径；既有真实总部仓库成功／拒绝交接测试保留。另一次长 Unicode 夹具原先实际可以单页容纳，已换成合法的 180 单位正文来验证真正超页情况。
- 一次构建与已运行的宿主重叠，发生输出 DLL 锁重试，重试后构建成功。后续均等待宿主退出后再构建。
- 独立复核指出新增 `Unbind` 测试应恢复诊断字段 `_why`，已补齐测试状态恢复。

## 最终验证

验证日期：2026-12-05，Asia/Shanghai。精确核验时间、文本与 DLL 哈希、各专项断言数量见 `final-integrity.json`。

| 检查 | 结果 | 证据 |
| --- | --- | --- |
| 完整回归汇总门禁 | 571/571，退出码 0 | `final-regression.log`、`modpack/tests/regression-report.json` |
| 主 C# 运行宿主 | 2084 项通过，0 失败 | `final-regression.log` |
| UI 专项宿主 | 393 项通过，0 失败 | `final-ui.log`、完整门禁报告中的 UI 数量 |
| 运输、殖民地、围攻专项 | 全部通过 | `final-room.log`、`final-labor.log`、`final-war.log` |
| 安装器自检 | 46/46 | 完整门禁、`modpack/install/selftest-report.json` |
| 游戏程序集兼容性 | PASS；目标 0.26.11.21 10 BETA | `final-compat.log` |
| 日志工具测试 | 7/7，退出码 0 | `final-live-log.log` |
| net472 游戏插件与 Release 测试工程 | 构建成功，0 错误 | 完整门禁、`restored-build.log` |
| 变更文本编码与交付完整性 | 14 个文本文件严格 UTF-8，通过且 U+FFFD 为 0；DLL 与清单一致，版本／协议正确，差异检查通过 | `final-integrity.json` |

主宿主、专项宿主与汇总门禁的覆盖重叠，数量不相加。测试工程保留基线已有的 10 个编译警告；兼容工具保留原有 317 成员 API 基线，并列出 8 个预期不解析的旧备用名称，没有重写兼容基线。

生产 DLL SHA256：`2fc8d9c0742e75903b2913ab9b5d38f200c7071631a6febf988d07940e9f7045`。交付清单在最终完整门禁完成后重新生成。

复现命令：

```powershell
python -X utf8 -B modpack/tests/run_regression.py
python -X utf8 -B modpack/tools/build_manifest.py
python -X utf8 -B modpack/tools/compat_check.py
python -X utf8 -B modpack/tests/test_live_log.py
./tools/dotnet-sdk/dotnet.exe modpack/tests/bin/Release/net8.0/IFZ.ModPack.Tests.dll --room-audit-only
./tools/dotnet-sdk/dotnet.exe modpack/tests/bin/Release/net8.0/IFZ.ModPack.Tests.dll --colony-session-only
./tools/dotnet-sdk/dotnet.exe modpack/tests/bin/Release/net8.0/IFZ.ModPack.Tests.dll --war-capture-only
git diff --check
```
