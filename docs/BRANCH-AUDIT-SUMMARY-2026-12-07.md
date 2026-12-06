# 1.3.6 原生结算页专项修复

本轮在 `fix/ui-consolidation-136` 工作树修复结算入口的三项已确认缺陷。版本保持 1.3.6；未提交、合并或部署。主仓库只新增本报告，生产代码仍在隔离工作树。

## 修复结果

| 修复前 | 修复后 | 原因 |
| --- | --- | --- |
| 将 `sendFeedbackBtn.onClick` 替换为联机战报，官方反馈回调丢失 | 反馈按钮的事件和文案原样保留；统计页复用原生隐藏的 `okBtn` 提供独立战报动作 | 原生 `OpenForm` 负责打开问卷和反馈统计，必须保留独立入口 |
| 区域清空统计页原本隐藏的反馈按钮被强制显示；卸载只恢复事件与文案 | 不改变反馈、退出、退出游戏或迁移按钮；保存并恢复战报所用按钮的事件、全部文案、`activeSelf` 和 `interactable` | 原生区域清空页只显示迁移入口，不能沿用失败页的显示策略 |
| 离房后仍显示无响应的联机战报，直到再次打开原生页面才恢复 | `NetEnding.ResetTransport()` 立即调用 `ResetBindings()`，撤销当前页面绑定而保留原生安装钩子 | 离房已走运输状态重置，适配器必须在同一生命周期释放页面绑定 |
| 独立战报直接显现后，与原生退出/继续按钮重叠 | 在共同原生 Footer 中按父宽协调活动按钮；退出、离房、卸载时恢复所有受影响的矩形状态 | 资源中的 `okBtn`、退出主菜单和继续迁移按钮原本共用中心 `(0,-25)` |

`ShowNextPanel` 在原生逻辑执行前恢复旧绑定，执行后按本次原生状态重新捕获。`ShowPanel`、`ShowZoneClearedPanel`、退出主菜单、退出游戏、继续迁移和 `OnDestroy` 执行前都恢复绑定。卸载会恢复页面并卸下钩子；会话重置只恢复页面。

## 原生流程核对

语料为项目已有 `decompiled/Ifz/UI/InfoPanels/GameSummaryPanel.cs` 和 `decompiled/Ifz/Controllers/GameOverController.cs`，未重复反编译。对应本地游戏构建标记为 `0.26.11.21 10 BETA`。

1. 原生失败或迁移流程关闭游戏界面并切换到空键盘控制器，因此战报不能依赖 Esc。
2. 封面显示 `okBtn`，该按钮原生事件进入 `ShowNextPanel`；原生随后隐藏 `okBtn`、显示统计页，并分别选择失败页反馈/退出动作或区域清空页迁移动作。
3. 之后的原生淡入动画只更改 `mainCanvasGroup` 的透明度，不会异步重写这些按钮的显示状态。
4. `OnDestroy` 会移除原生按钮监听器。本修复先恢复原事件实例，再让原生释放监听器。
5. 离房路径 `NetPatches.ResetRoomTransient()` 已调用 `NetEnding.ResetTransport()`；本轮没有修改 `NetPatches` 或 `NetSession`。

主会话读取真实资源后，确认 `sharedassets4.assets` 的 `GameSummaryPanel`（组件 34830，GameObject 5404）为 800×600，Footer（10853 / RectTransform 30954）宽 800、高约 50.025。`okBtn` 位于 Footer，并不位于被隐藏的 GameOverImage 子树，但它与退出主菜单、继续迁移原本共用 `(0,-25)`，尺寸均为 185×25。反馈和退出游戏原本位于 `(-250,-25)`、`(250,-25)`。资源结果保存在 `asset-summary-layout.json`。

修复在共同父空间内排列活动按钮，最多使用 250 的槽宽，并以父宽除以活动按钮数限制槽宽。失败页四枚按钮中心为 `-300/-100/100/300`；区域清空页两枚按钮中心为 `-125/125`。800 宽 Footer 保留原生 185×25 按钮尺寸，最外边界为 ±392.5。640 宽父容器验证中，按钮宽度随槽位收窄，仍保持非重叠且不越出父容器。没有克隆按钮、重绘控件或改动原生字体。

适配器保存每枚受影响按钮的 `anchorMin`、`anchorMax`、`pivot`、`anchoredPosition` 和 `sizeDelta`，恢复时逐值还原；按钮父级原样保留。本专项未启动游戏，未证明实机字体像素效果或 Unity/Harmony 真机执行结果。

## 验证与证据

证据目录：`.hunt/branch-convergence-136-20261206/summary/`。时间取自运行日志，时区为 `+08:00`。

| 检查 | 实际结果 | 证据 |
| --- | --- | --- |
| 前序结算审查探针 | 2026-12-06 23:12:51，5/8；确认反馈丢失、区域页状态不恢复、离房残留三项失败 | `red.log`、`SummaryReviewProbe.cs` |
| 本轮生命周期红测，修复前 | 2026-12-07 05:28:30，3/15，退出码 1；12 项行为断言失败 | `lifecycle-red.log`、`lifecycle-red-build.log` |
| 本轮生命周期绿测，修复后 | 2026-12-07 05:31:02，15/15，退出码 0 | `lifecycle-green.log`、`lifecycle-green-build.log` |
| 布局补测前的生命周期及既有结算入口专项 | 2026-12-07 05:33:55，18/18，退出码 0；包含新 15 项及既有结算入口 3 项 | `native-settlement-green.log`、`native-settlement-green-build.log` |
| 真实资源布局红测 | 2026-12-07 05:39:54，21/25，退出码 1；失败页/区域清空页重叠、重复刷新和 640 宽父容器断言失败 | `layout-red.log`、`layout-red-build.log`、`pre-layout-NetSummaryView.cs` |
| 最终真实资源布局及生命周期专项 | 2026-12-07 05:42:12，25/25，退出码 0；包括 22 项专项及既有结算入口 3 项 | `layout-green.log`、`layout-green-build.log` |
| 修改文件空白检查 | `git diff --check` 通过；Git 提示既有测试文件后续写回使用 CRLF | 终端记录 |

专项编译和运行命令：

```powershell
& C:/Users/Administrator/Desktop/IFZ/ifz-mod-dev/tools/dotnet-sdk/dotnet.exe build C:/Users/Administrator/Desktop/IFZ/ifz-mod-dev/.hunt/branch-convergence-136-20261206/summary/SummaryLifecycleProbe.csproj -c Release --nologo -v:quiet
& C:/Users/Administrator/Desktop/IFZ/ifz-mod-dev/tools/dotnet-sdk/dotnet.exe C:/Users/Administrator/Desktop/IFZ/ifz-mod-dev/.hunt/branch-convergence-136-20261206/summary/bin/Release/net8.0/SummaryLifecycleProbe.dll
```

专项宿主编译工作树实际生产类和既有 Unity/Harmony 替身，执行真实的 `NetEnding.Reset()`、`ResetTransport()` 及结算适配器。覆盖独立反馈与战报、原生封面翻页、区域清空、禁用交互恢复、离房即时清理、安装钩子保留、同一页面重开、重复刷新、三种关闭动作和场景销毁重绑。布局夹具采用真实资源的父级和矩形数据，独立计算活动按钮的实际边界与交叠，并检查默认及非默认矩形值的完整恢复。它不等同于 Unity 游戏进程验证。

测试新增 `modpack/tests/NetSummaryViewRegressionTests.cs`，并从既有 `UiConsolidationRegressionTests` 接入；旧的“战报应吞掉反馈”断言改为独立反馈行为。前序 `SummaryReviewProbe` 保留原始红测定义，用于历史追溯；其“一次点击同时触发反馈和战报”期待未作为最终入口契约。

专项宿主构建有 13 条既有编译警告，未出现编译错误。按主会话协调，本工作树不再单独运行全量 compile/regression；集成后的生产编译、全量回归、清单哈希更新及 DLL 身份记录由主会话统一执行。

## 交接范围

仅交接以下工作树文件，其余并行修改原样保留：

- `modpack/src/NetSummaryView.cs`
- `modpack/src/NetEnding.cs`：本轮增加一次 `ResetBindings()` 调用；保留已有安装/卸载调用。
- `modpack/tests/NetSummaryViewRegressionTests.cs`
- `modpack/tests/UiConsolidationRegressionTests.cs`：仅结算夹具、原生入口断言及专项接入。

本报告和 `.hunt` 探针/日志位于主仓库。原始红测发生在本轮生产编辑前，但未单独保存修复前源码快照；重演时须使用修复前候选，不能以当前绿色源码重跑历史红测。

最终冻结后的四文件 SHA256 及版本号记录在同目录的 `frozen-files.log`；05:35 的初次冻结因发现资源重叠而撤销。几何红测前已保留 `pre-layout-NetSummaryView.cs`，可结合当前布局夹具重新验证覆盖问题。主会话随后执行集成门禁。
