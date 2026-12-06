# 历史身份 UI 规模审查

执行日期：2026-12-06；实际运行时间及 `+08:00` 时区见每份日志首行。项目候选保持 `1.3.6`。本分线只修改 `NetMenus.cs`、新增回归和隔离探针；保留其余协作修改，不构建共享产物或部署。结束时读取的 HEAD 为 `5cae287f7bdf2e16eb388861f94137c71b94a4f4`，不是宣称工作树干净。

## UI-PERF-R03：确认并修复二次方签名复制

- 支持条件：每房最多 8 个在线身份；历史身份和殖民地保留，注册表上限为 16,384。500 / 5,000 历史身份和 8 在线不是超出承诺的输入。
- 生产调用链：`NetPatches.Update → NetMenus.Tick → TickRefresh → TabSignature`。结构检查间隔为 **1 秒**；重新打开面板和重建 body 时也构造签名。态势图 `BoardRefreshDue` 是独立的 **0.25 秒**间隔，不能将二者混为一谈。
- 根因：玩家 / 外交页每次扫描整张历史表，`s += ...` 反复复制已有前缀；外交页还在每个身份后第二次追加 offer 标记。前台 8 行分页不约束后台签名大小。
- 失败证据：旧代码在 5,000 身份的玩家签名中分配 844,267,760 bytes、耗时 2,692.579 ms；外交签名分配 2,285,496,920 bytes、耗时 3,584.095 ms。18 次断言中 4 次规模断言按预期失败，分页等 14 次行为断言通过。此为实际 CLR 生产方法调用测量，不能转换为游戏 FPS 或 Unity 分配值。
- 修复：使用一个 `StringBuilder` 构造完整签名，并直接追加长度前缀及字段。保留全部历史身份、所有原字段和失效语义；不新增缓存，不降低刷新频率，不修改布局、原生素材或文案。

| 检查 | 旧行为 | 修复后 | 原因 / 保留约束 |
|---|---:|---:|---|
| 玩家页：500 身份分配 | 8,576,280 bytes | 369,480 bytes | 消除累计前缀复制 |
| 玩家页：5,000 身份分配 | 844,267,760 bytes | 3,571,848 bytes | 全历史仍参加失效检测 |
| 外交页：500 身份分配 | 22,836,872 bytes | 421,256 bytes | 保留双向邀请标记 |
| 外交页：5,000 身份分配 | 2,285,496,920 bytes | 4,204,128 bytes | 保留关系与在线状态检测 |

修复后两次运行中，5,000 身份玩家签名为 10.659 / 7.791 ms，外交签名为 52.134 / 31.439 ms。时间随运行负载变化，回归门槛针对分配的线性增长和单次 32 MiB 上界，不以毫秒抖动判失败。当前仍逐身份查询关系；这是剩余线性成本，不声称刷新零成本。

## 行为与原生机制核对

- 对照 `decompiled/Ifz/UI/EscMenuCanvas.cs` 的原生菜单父节点和 `UI/EscMenu/MenuButton.cs` 的 TMP 文字 / 原生点击路线。修复未更换该路线；测试使用现有 typed UI 双件调用真实 `NetMenus` builder，不作为截图。
- 500 / 5,000 身份均保留完整人数，当前玩家在首位，其余在线玩家优先；仅前 8 个为在线。
- 玩家页末页可达：500 身份第 63 页有 4 行，5,000 身份第 625 页有 8 行；末尾殖民地原生身份控件存在，下一页不可点击。
- 外交选中 `p400` / `p4500` 后，该身份重新上线从后页移动到首页，选择仍绑定同一 owner。
- 概览、玩家、外交、聊天各经历 4 个 1 秒刷新区间，数据不变时沿用同一 body；历史身份改名后玩家 body 会重建。未复现稳定房间不停重建。
- 房主在 5,000 身份下仍可达“交还离线殖民地”；丢失房主角色后自动回到概览，管理及恢复控件消失；客机概览显示当前身份核对码。
- 恢复操作继续由 `NetPatches.ShowLegacyRecovery` 校验房主与房间代际，收件人确认继续核对原会话引用和身份核对码。`DecisionPanel.ShowActions` 在原生弹窗中分页，不把全部恢复动作同时绘制。这里核对调用链，未进行真实联网身份交还。

## 具体剩余问题：历史总部态势图

已检查 `NetPatches.SituationBoard → NetView.BuildBoard → DistrictWords → NetPeerRegistry.NameOf`。态势详情保留全部历史总部和辖区说明，但 `DistrictWords` 对每个总部调用线性的注册表 `Of / NameOf`。5,000 个保留总部会重复查表，复杂度随总部和身份数量乘积增长；当前分线没有 `NetView.cs` 写入权，未越界修改。

受控输入为 8 在线、500 / 5,000 历史身份及同数 Alive 总部；总部坐标在地图显示范围内，本地总部去重。实际从菜单 `TickRefresh(.25)` 连续调用四次，结果：

| 历史总部 | 四次刷新分配 | 首次测量总耗时 | 相邻回归测量总耗时 | 完整详情长度 |
|---|---:|---:|---:|---:|
| 500 | 1,562,184 bytes | 14.163 ms | 9.865 ms | 11,371 UTF-16 chars |
| 5,000 | 13,477,336 bytes | 486.825 ms | 356.258 ms | 91,508 UTF-16 chars |

地图计数、首尾殖民地辖区与“详细态势”入口均通过。上述时间覆盖真实 board 生产代码及现有 UI 双件，约 89–122 ms / 次说明后续应消除逐总部重复查表；没有测量当前候选在游戏中的实际帧耗时。回调还未包含真实网络 `_delta` 遍历及 `TradeHintLine` 成本。建议主会话接管该文件后，以一次注册表快照提供 owner → name 查询，保留所有历史总部与详情内容，先补可检测重复查表的失败用例。

## 证据与再生成

- 新增入口：`FullAuditHistoricalUiScaleRegressionTests.Run(check)`；公共 `RuntimeHarness` 登记交给主会话。
- 独立工程：`.hunt/full-mod-audit-136-20261205/historical-ui/HistoricalUiProbe.csproj`，输出和 obj 独占此目录。它编译当次生产源码及项目测试，目标 net8.0，实际运行时为 .NET 10.0.15（RollForward Major）。
- `historical-ui-red.log`：2026-12-06T12:03:22.1267455+08:00，18 次断言 / 4 次预期失败；旧 `NetMenus.cs` SHA256 `EBDDFB9330EC15BFA7FD88EE25279EFA9F28ACFA7A8D633EB8396D1B84F5CCB5`。
- `historical-ui-green.log`：2026-12-06T12:05:55.2194346+08:00，**20 / 20**；修复后源码 SHA256 `7E7E389506F80E1B484F2EBD9741FDFD3940FADFA85FFD3332A52E6B8D25AD11`。比红测增加两项态势图保留内容的特征检查；原 4 项失败在绿测通过。
- `historical-ui-adjacent.log`：2026-12-06T12:06:54.5159833+08:00，**301 次断言 / 0 失败**，同一 `NetMenus.cs` SHA256。含新专项、`UiArtAuditRegressionTests` 调用链及额外直接调用一次 UI polish；次数不是去重后的用例数。
- 编译有已有的重复 using、过时 API、未用字段 / 事件、harness 引用比较警告，未出现编译错误。`git diff --check -- modpack/src/NetMenus.cs modpack/tests/FullAuditHistoricalUiScaleRegressionTests.cs` exit 0。

复验新专项：

```powershell
dotnet run --project .hunt/full-mod-audit-136-20261205/historical-ui/HistoricalUiProbe.csproj --configuration Release -- .hunt/full-mod-audit-136-20261205/historical-ui/historical-ui-green.log
```

复验相邻原生 UI 链：在上述命令末尾追加 `adjacent`。红测源为修复前的同一工作树候选，不可用旧游戏安装代替。完整项目门禁、正式插件编译及最终候选哈希由主会话统一串行执行。未操作真实游戏；没有当前候选画面、鼠标 / 键盘实机、8 人真实房间或游戏 FPS 证据。
