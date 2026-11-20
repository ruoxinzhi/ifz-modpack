# MAP — 玩法层缺陷审计（2026-11-20）

**模式**：standard（范围 = modpack/src 中 33 个玩法源文件，5 区域 × 7 透镜 = 35 cells）
**只读语料**：`decompiled/`（6338 .cs，与 `binaries/managed/Ifz.dll` 同 sha256），**不是审计对象**。
**排除**：UI/布局（MenuInject、NetMenus、NativeSkin、NativeMount）、传输/协议（NetLink/NetSession/NetCmd/NetDelta）、
性能（FrameBudget/PerformanceEngine）、加载（LoadSpeed/DownloadRetry）。这些属于上一轮与上一任务范围。
PvP / 贸易 / 战争只在「玩法规则」意义上纳入， polymerization 的 TCP/座位编排不在范围内。

## 扫描器诚实声明

`wiring_sweep.py` 对 C# + Harmony 栈只稳定触发 2/14 类：`swallowed_error`（153 条）与 `orphan_file`（17 条）。
- 153 条 empty catch 绝大多数是**有意为之的反射软失败**（游戏类型改名后让原版逻辑接管），逐条查证才有效，不计入发现。
- 17 条 orphan_file 是 Harmony 反射注册导致的静态扫描假阳性（例如 BuildFreedom.cs 被 ModPack.cs 以字符串引用）。
- `code_graph.py` 只解析出 2 条边，同样不代表模块真的孤立。

**盲点**：扫描器看不到 C# 的调用边；覆盖靠 35 个 cell 的人工追踪，不能声称「扫描通过 = 没有缺陷」。

## 入口与持久化表面

- 统一入口 `ModPack.ApplyAll`（ModPack.cs:528）依次 Apply 各玩法层；`RemoveAll` 成对卸载。
- 配置 `LoadSpeedSection` 等 30+ section（`modpack/config/modpack.json`），热重载走 `ConfigOverrideEngine.Apply`。
- 钩子入口全部是 Harmony patch（反射按名字绑定），游戏方法改名 → 该层静默退化。
- 持久化：`purse.<owner>.txt`、admin.json、configs、存档；玩法层大量计数器是**静态内存态**（跨场景/读档是否重置是高风险面）。

## 用户可见输出

伤害/血量、食物与效率、尸潮规模与时间、派系罢工、建筑可否放置、远征战利品与伤势、
联机敌我关系、停战/宣战、战功、订单奖励、结局判定、HUD/态势板文案。

## 5 个最热、最未被实机验证的区域

1. `CombatPatches` — 7 个钩子叠加，伤害被多层 postfix 连乘；失血重入闸门只在宿主断言里验证过。
2. `ExpeditionSystem` — 6 个钩子，深度 = HQ 到格子距离；HQ 解析失败退化路径只在 host 侧断言。
3. `FactionSystem` + `DecisionPanel` — 8 天诉求 / 忠诚阈值 / 按 Id 分桶拒战，跨场景静态态未实机跑过。
4. `NetPvp` + `NetWar` + `NetObjective` + `NetEnding` — 敌我覆盖与结局广播无两真机联调。
5. `BuildFreedom` — 5 个 validator 与 `BuildBlockReason` out 参数契约；Unity fake-null 只能在宿主桩里测。
