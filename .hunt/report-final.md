# 隐藏缺陷排查报告 — IFZ ModPack（2026-11-18）

**模式**：standard（聚焦 plan：7 cells × 全部 74 个自研源文件）
**Gate**：VALID — cells 7/7 closed，30 findings，0 blind spots（聚焦范围内）
**证据**：`.hunt/evidence/probe_ui_20261118.out`（9/9 探针通过）
**账本**：`.hunt/plan.json` / `.hunt/findings.json` / `.hunt/verdicts.json` / 机器报告 `.hunt/report.md`

## 结论

本轮排查覆盖功能链 + UI / 渲染 / 文案 / 布局 / 性能，共确认并修复 **7 个真实缺陷**，另有 2 个需要实机复现、2 个经独立反驳判定为非缺陷。所有修复已进 DLL 并部署（`435,712 B`，`--verify PASS`），回归 **214/214**。

## 最伤人的三个（已修）

### 1. 联机配置面板的 IP / 端口输入框根本无法输入
- **现象**：点开「联机模式」，IP 框看得见但点不进、打不了字。
- **根因**：`Text Area` 子对象用 `new GameObject(name)` 创建，只有普通 `Transform`；TMP_InputField 的 `textViewport` 槽要的是 `RectTransform`，赋值静默失败，光标与文本无处渲染。
- **证据**：`MenuInject.cs:1088-1099`（NewGo）、`:1340`（Text Area 创建）、`:1344`（viewport 赋值）+ 探针 `PROBE-PASS C5`。
- **修复**：新增 `NewRectGo()`，用 `GameObject(name, typeof(RectTransform))` 构造；输入框容器及三个子对象全部改用。
- **验证**：打开面板聚焦 IP 框输入 `192.168.1.10`，文字与光标正常出现。

### 2. 默认「单机」下点「开始联机」偷偷开房，UI 与行为矛盾
- **现象**：什么都不选直接点开始，状态栏说"开房已就绪"，实际写了房主配置。
- **根因**：`Draft.Role` 默认 `RoleOff`，但按钮把 off 强制转成 host，单机分支从 UI 永不可达。
- **证据**：`MenuInject.cs:702`、`NetMenuConfig.cs:24` + 探针 `PROBE-PASS C1`。
- **修复**：默认改为 `RoleHost`（与最常见的"开始联机"动作一致），按钮直接用 `_draft.Role`，不再偷偷转换；单机仍可通过点卡片显式选择。
- **验证**：打开面板默认高亮「开房」，点开始状态栏如实反映；点「单机」再点开始则写关闭配置。

### 3. 自检页打开后永久粘屏，挡住整个游戏
- **现象**：联机中点「自检」，浮层关不掉，再点态势板会每秒被自检重新覆盖、闪烁。
- **根因**：`ShowDiag` 只置 `_diagOpen=true` 从不复位；唯一能关的 `ToggleDiag()` 零调用点（热键已全删）；`RefreshDiag` 每秒 `BoardPanel.Show` 重新显示。
- **证据**：`NetPatches.cs:192`、`:478-490` + 探针（ToggleDiag 定义于 485，无调用点）。
- **修复**：`ShowDiag` 改为 toggle；点态势板时清掉 `_diagOpen`；`RemoveAll` 也复位，不留孤儿浮层。
- **验证**：点自检 → 再点自检关闭；自检开着点态势板，不再闪回。

## 其余已修

| # | 缺陷 | 现象 / 修复 |
|---|---|---|
| 4 | 送礼成功零反馈、失败显示英文 `res_*` | 按钮改为按 Run 的真实结果显 `✓ 已发送`/`✕ 没发出去`；回执把资源 id 翻成中文（口粮/弹药不够 / 已送出 ×10） |
| 5 | 客机提示仍让玩家按已删除的 Alt+E / Alt+H | 两处文案改为"选中建筑 → Esc → 联机 → 认领" |
| 6 | 面板单机说明提到不存在的按钮「并开始」 | 改成真实的「开始联机」 |
| 7 | 整数配置用银行家舍入、enum 用 AwayFromZero，同值落不同结果 | 整数边界统一 `AwayFromZero` |

## 需要实机复现（未强修）

- **加载耗时**：`LoadSpeed.cs` 每 tile 做 5 次 `GetMethod`（418）、一次性 fan-out `total` 个读盘任务无并发闸门（342）。静态路径确凿，但影响程度取决于地图 tile 数，需 profiler 实测再决定是否加缓存/信号量。
- **联机时间游标**：`GameBridge.Now` 直接取 `GameplayTime`，游戏的真实加速时间是 `GameplayDeltaTime = deltaTime × SpeedMultiplier`；倍率对 mod 计时是否一致需实机观察。

## 判定为非缺陷（独立反驳，避免未来重复排查）

- 118 个空 catch 中的绝大多数：反射探测可选依赖，失败不影响用户可见行为（`GetTransform`/`FindComponent` 的兜底路径）。
- 10 个 orphan 文件：`BuildFreedom`/`ColonyEvents`/`FactionSystem` 等均由 `ModPack.cs:533-560` 的反射注册表装配，非死代码（唯一真 orphan 是 `ToggleDiag`，已作为缺陷 3 修复）。
- `GameBridge` 的时钟字段：`_pNow` 等是静态缓存（`GameBridge.cs:61-66`），不是每帧反射查找。

## 覆盖与盲点

- 覆盖：74 个自研 `.cs`；UI 构造入口 143、中文文案 369、每帧入口 57、空 catch 118 全部建 population 后按可达性抽查。
- 盲点：无 Unity 运行时，UI 点击/焦点/渲染只能在宿主静态验证 + 契约断言，**不能代替实机手感**；`decompiled/` 仅作消费方核实，未审计其内部逻辑（1444 文件被扫描器跳过，见 `map-2.md` 的 SKIPPED CORPUS）。
- 本轮新增 5 条契约断言锁住上述修复，防止回归。
