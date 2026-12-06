# Main 回归门禁收尾（1.3.6）

## 范围与基线

- 工作树：`C:/Users/Administrator/Desktop/IFZ/ifz-mod-dev`，分支 `main`，HEAD `5cae287`；共享树已有大量本轮协调的未提交修改，全部保留。
- 本轮仅修改 `modpack/tests/run_regression.py`、`modpack/tests/NetRegressionTests.cs` 和本报告；聚焦探针及日志集中在 `.hunt/full-mod-audit-136-20261205/main-gate29/`。
- 未改生产 C#、`RuntimeHarness.cs`、协议或产品版本。未提交、合并、部署、推送；统一 compile、完整 regression 和 manifest 由主会话执行。
- 接续旧 `main_gate_closeout28` 时，目标阻断尚存在。已有候选绑定、构建顺序、Stage 49 向导和 Stage 121 安装行为验证等改动原样保留；已有签名握手及 Steam epoch 测试更新也保留。

## 根因与调整

| 阻断 | 已确认根因 | 调整 |
|---|---|---|
| Stage 48 后直接异常退出 | Stage 49 准备段仍读取已在文档整合中删除的根目录 `怎么联机.txt` | 使用现行玩家指南 `ROOT / "README.md"`，检查交付文件存在性；不再用旧文案关键词判断人类指南 |
| Stage 15 / F-009 | 断言依赖旧全局物流字段和 `GameBridge.ConsumeResource` 直接调用文本；当前生产实现按殖民地结算，通过 `GameplayColonies` 路由资源 | 引用实际执行的所属殖民地燃料扣款、供暖效率、食物热损、寒湿感染系数和禁用物流后的寒冷惩罚用例；感染系统消费环境系数的检查保留 |
| Stage 20 | 让步支付已通过 `GameplayColonies.Consume`，旧断言仍只认直接 `GameBridge` 调用 | 验证派系资源选择、客人回答本人诉求且只扣本人库存、重复回答拒绝 |
| Stage 21 两条 | 实际放置校验已拆至 `BuildPlacementGates`，旧断言仍在 `BuildFreedom.cs` 寻找整体校验钩子和 `RawBound` 文本 | 引用坡度后继续拒绝水域/室内、独立间距与枯竭规则、自交拒绝、默认物理规则、地图边缘、深水及 NPC 隔离的运行结果 |
| Stage 47 两条 | 原生释放会先清理 cursor；当前实现捕获前置状态、释放后转发。大建筑完整点击须保留确切建筑身份及 share=1，近满拖拽须保留原比例 | 验证真实 wire 往返、清理后转发、长度/旋转保留、完整点击和近满拖拽；移除旧 `value >= 0.995f` 分支文本要求 |
| C# 客人停战同步 | `Host()` 只完成签名握手。`NetPatches.Wire` 的命令处理在 `!s.WorldSynchronized` 时返回拒绝；旧用例直接调用 `OnCommand`，未发送 `WorldReady`、未完成基线 | 先经传输队列验证同步前命令明确拒绝且关系不变，再让双方发送真实 `WorldReady` 并有界泵送至基线结束，最后经真实命令分发并解码双方 roster 验证停战 |

停战测试新增两条可观察契约：同步前拒绝且不广播关系变化；双方收到交战基线和完成标记后才允许提交命令。原停战断言还从“消息类型存在”加强为“双方名单包含相关玩家，且战争边已从实际 wire 数据移除”。

旧日志中的 `HARNESS: FAIL (1 failures)` 和随后 `HARNESS: PASS (0 failures)` 不是同一用例重跑：前者是完整 C# harness，失败又被 Python 汇总为一条 `harness assertion`；后者是独立的 `--ui-art-only`，执行 395 条 UI 断言，不运行停战用例。因此 UI 通过不能覆盖主 harness 失败。

## 实际验证

运行日期为 **2026-12-07，UTC+08:00**。C# 聚焦红验开始于 **05:29:46.877**，绿验开始于 **05:32:29.072**；时间来自探针运行日志。

| 检查 | 实际结果 | 证据 |
|---|---|---|
| 修改前当前网络组 | **57/58**；唯一失败为原停战广播用例 | `net-red.log` |
| 修改前八条目标 gate 表达式 | **0/8**；另记录旧指南读取的 FileNotFoundError | `gates-red.log` |
| 最终聚焦构建 | **0 错误，22 个现有测试/桩警告** | `build-green.log` |
| 最终 C# 聚焦检查 | **106/106**：选取旧 Stage 行为 6、Owner gameplay 13、Build gates 20、Partial cursor 7、Net regression 60 | `focused-green.log` |
| 当前 `run_regression.py` 的八条实际 check 表达式 | **8/8**；输入为上述 fresh 聚焦输出 | `gates-green.log` |
| Python 语法、两份测试文件 diff 空白检查 | **通过** | 本轮终端记录 |

探针初次准备曾因入口类型误写为 `RuntimeHarness` 而构建失败；改为文件实际声明的 `Program` 后才运行红验。旧全量日志为 UTF-16，聚焦表达式执行器先修正解码再取得表中红验。两项均为探针准备问题，未修改正式代码处理它们。

再生成命令（从仓库根目录运行；只执行聚焦路径）：

```powershell
tools/dotnet-sdk/dotnet.exe build .hunt/full-mod-audit-136-20261205/main-gate29/MainGateProbe.csproj -c Release --nologo -p:UseSharedCompilation=false -v:quiet
tools/dotnet-sdk/dotnet.exe .hunt/full-mod-audit-136-20261205/main-gate29/bin/Release/net8.0/MainGateProbe.dll
python -u -X utf8 -B .hunt/full-mod-audit-136-20261205/main-gate29/check_gate.py .hunt/full-mod-audit-136-20261205/main-gate29/focused-green.log
```

`MainGateProbe` 直接编译当前正式源码和现有测试，关闭遥测，使用合成临时路径；`check_gate.py` 执行当前 runner 的目标 AST 表达式，未复制 gate 判定条件、未启动完整工具链。选取的旧 Stage 小检查在探针中重现相同生产调用，最终完整 harness 仍由其原入口验证。

## 冻结与交接

两份测试文件已在聚焦绿验后通知主会话冻结，随后仅写本报告；精确通知时间未单独落盘。

| 文件 | SHA256 |
|---|---|
| `modpack/tests/run_regression.py` | `891064B52785A2F8B55994588D2232C708156D81A720E27B6D6F686B97F44EFD` |
| `modpack/tests/NetRegressionTests.cs` | `B4808B9E97866947856118AF190A21A9E2C37A264C03A426421E16DEA99C3013` |
| 聚焦 `MainGateProbe.dll` | `449FFFCDC3BFC0CD267DD1D77346DB6A7A63440D0FF4C91E52F9FFEFC0717BC4` |

以上是受影响门禁的聚焦证据，不代表共享主线最终候选已通过完整回归。主会话应在其他并行工作冻结后统一执行全量；其候选绑定和最终结果优先于这里的聚焦产物。指南 fingerprint 输入由主会话另行从旧指南更新为 `README.md`。
