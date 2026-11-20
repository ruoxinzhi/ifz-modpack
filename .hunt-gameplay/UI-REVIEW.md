# UI 层复查报告 — 2026-11-20

范围：`MenuInject.cs`、`NetMenus.cs`、`NativeSkin.cs`、`NativeMount.cs`、`NativePanelInject.cs`、`ModPackHud.cs`、`DecisionPanel.cs`。
只读复查，本轮不改代码。已排除上一轮修过的 IP/端口 RectTransform、联机入口、自检页 toggle、语言守卫、原生树挂载。

## 候选问题（已交给独立反驳，结论见下节）

### U-1 决策提示离局后不复位
- 位置：`ModPackHud.cs:232,357`、`ModPack.cs:347,466`、`DecisionPanel.cs:67-72,87-98`。
- 猎手主张：`Reset()` 只清 `_line1..3` 和 `_decisionPanelActive`，`Hide()` 路径不清 `_decision`；离局再进局时旧决策提示可能残留，或待答决策按超时结算却看不到面板。

### U-2 Alt+数字与原生 Rewired 热键冲突
- 位置：`DecisionPanel.cs:77,80-83,146`、`GameKeysController.cs:212-215,257-261,419-500`（`:499` 注释提到 ClickModifier3）。
- 猎手主张：UI 提示「按住 Alt 按数字选」，但 Alt 与数字键分别被原生小队/手动瞄准动作占用，回答诉求时可能同时切小队或触发其它动作。这与玩法审计里的 F-004 是同一类问题，但这里指的是 UI 提示与热键布局的冲突面。

### U-3 被拒绝的命令仍闪成功
- 位置：`NetMenus.cs:851-855,1221-1222,1252-1254`、`NetPatches.cs:464-468,481-497,276-283,320-347,358-364`。
- 猎手主张：按钮的 `bool ok = Run(onClick)` 只表示「委托没抛异常」，不表示命令成功；部分委托用 `PushNotice` 报告拒绝而不返回失败，于是 UI 写「✓ 已发送」。

## 独立反驳结论

| 候选 | 判定 | 理由 |
|---|---|---|
| U-1 离局决策残留 | **NEEDS_REPRO** | `DecisionPanel.Reset()` 只在配置关闭（`ModPack.cs:466`）与 `FactionPatches.RemoveAll()`（`:504`）调用；离局走 `MaybeCreateHud` 的 `ModPackHud.RemoveAll()`，它清自己的 `_decision` 但不清 `DecisionPanel._current`。不过是否真有「未答决策跨场景残留」取决于原版场景切换时序，静态无法坐实。缺的检查：真机有诉求时直接退出到主菜单再开局，看是否出现无法回答却按超时结算的卡。 |
| U-2 Alt+数字与原生热键冲突 | **REAL_BUG / needs-review**（与 F-004 同源） | UI 文案（`DecisionPanel.cs:146`）明确要求 Alt+数字，但 Alt 守卫只加在 legacy `UnityEngine.Input` 侧（`:77`）；Rewired 的 `GetGroupN`（GameKeysController.cs:257-261）无 Alt 过滤。同帧两次副作用成立，是否实际触发取决于 Rewired 键位表的修饰键配置——需实机按键确认。 |
| U-3 被拒绝的命令仍闪成功 | **REAL_BUG**（minor） | `NetMenus.cs:1253` 的 `bool ok = Run(onClick)` 只表示「委托没抛异常」。例如 `NetPatches.cs:464-468` 的 `SendConvoy` 在没有收货人时 `PushNotice(...)` 后直接 `return`，委托没有失败返回通道，于是按钮照常写「✓ 已发送」。同型入口还有 `:481-497` 等。修法：把委托统一改成 `Func<bool>` 或在 PushNotice 拒绝路径上设置共享的「上次动作结果」供按钮读取。 |

**结论：UI 复查只有 1 条静态可确认的缺陷（U-3）、1 条与 F-004 同源待实机（U-2）、1 条不可用静态证据坐实（U-1）。**

**修复状态（2026-11-20 续）**：U-3 已修——`NetMenus.ActionFailed` + `NetPatches.Refuse(...)`，被拒绝的委托现在会让按钮显示「✕ 没发出去」；Stage 81 新增 2 条宿主断言 + 1 条契约，回归 368/368。U-2 仍与 F-004 一起等实机确认；U-1 仍为 NEEDS_REPRO。

## 盲点
- 无真机 Unity 渲染验证：原生克隆按钮的实际布局层次、TMP sprite/字体在用户机器上的表现只能靠反射契约与 `ui_preview.py` 静态检查（当前 43 controls / 0 issues）。
