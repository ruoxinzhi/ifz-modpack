# MAP — 2026-11-15 审计范围（Stage 30 落地后重跑）

## 范围决定（先读这段）

上一轮 `.hunt/plan.json` 误把 `plan . --areas 6` 生成的 42 个 cell 全部指向
`decompiled/Ifz#1..6/8`（1938 个第三方反编译文件），**自研代码覆盖率 0**。
本轮把 plan 的 root 改为 `modpack/`，10 areas x 7 lenses = 70 cells，覆盖
`src/`(34 .cs) / `tools/`(4 .py) / `install/`(2 .py) / `tests/`(3) / `deps`(1)，
共 40 个自研代码文件、约 18,400 行。旧台账归档在 `.hunt/history/`。

`decompiled/`（5132 .cs）与 `binaries/` 是**第三方只读语料**，不是被测对象；
它们只用于核实「挂点是否真有消费者」。这一事实必须写进报告的盲区。

### SKIPPED CORPUS（surface_map/wiring_sweep 原文转录）
```
SKIPPED CORPUS (declare these as blind spots in any report built on this run): 1298 code files not examined
       638  decompiled/MapOperator/MapOperator
       261  decompiled/Zenject/Zenject
       110  decompiled/Rewired/Rewired
        58  decompiled/FMODUnity/FMODUnity
        32  decompiled/BurstTriangulator/andywiecko/BurstTriangulator
        26  decompiled/AmplifyImpostors/AmplifyImpostors
```
外加本轮主动排除：整个 `decompiled/` 其余 3834 文件、`binaries/managed/*.dll`。
`surface_map.py` 的 ENTRY POINTS 段 791 条全是反编译 MonoBehaviour，对自研代码无意义。

## 入口与注册面（自研）
- BepInEx 插件入口 `modpack/src/ModPack.cs: Boot()` / `Reload()` / `Update()`；
  `Update()` 里 14 个 `SafeTick(...)`（:361-:390）是唯一的每帧驱动。
- 配置 `ModPackConfig.Load()` `modpack/src/ModPack.cs:278`，经
  `EmbeddedResources.ExtractAll()`(:283) 释放嵌入资源；配置文件
  `modpack/config/modpack.json` + `config/profiles/*.json`，由
  `tools/build_presets.py` 生成（4 profile + 57 ConfigOverrides）。
- Harmony patch：每层自己的 `xxxPatches.Apply(cfg)`，反射 `FindType` 在
  `modpack/src/ConfigOverrideEngine.cs:444`（`asm.GetType(fullName)`）。
- 安装/回滚：`modpack/install/install.py`（`--profile/--sync-config/--force/--uninstall`），
  清单 `IFZ.ModPack/install-manifest.json`；`install/selftest.py` 在合成游戏树上验收。
- 编译：`modpack/tools/compile.py`（net472 / C# 7.3 / Roslyn）；
  回归 `modpack/tests/run_regression.py` → 宿主 `RuntimeHarness.cs`(3010 行, 71 断言)
  + `UnityStubs.cs` + selftest + 预设 + 静态契约。

## 持久化面
- `IFZ.ModPack/Story/state.json`（剧情撤销后的孤儿文件，本轮不测）
- `IFZ.ModPack/backup/*` 与 `install-manifest.json`（回滚依据）
- `BepInEx/config` 下的 `modpack.json`（用户手改，Load 不覆盖已有键）
- 进程内静态状态：各 `xxxControl` / `Deck` / `Board` 的静态字段与游标
  （`_lastDay` / `_lastNow` / `NextCardDay` / `NextIssueDay` / `Active`）
- 宿主测试可写 `Controllers.Time.TimeController.GameplayTime` 来复现读档

## 玩家可见输出
- `modpack/src/ModPackHud.cs`：3 行状态 + 决策文本 + 动效；`StatusLine()`(:79)。
- `modpack/src/DecisionPanel.cs`：非阻塞卡片队列（Push/Tick/Expire/Choose）。
- HUD 文案经本轮改写后**不得出现** `res_*`、系数、层开关、`mod |`、`帧预算`。
- ready 日志行 `modpack/src/ModPack.cs`（`ready | overrides=... patches=... night=... chores=...`）
  是唯一运维可见面。

## 最热未测区（按风险）
1. `src/NightEvents.cs` + `src/Contracts.cs`（本轮新增 714 行，断言同为新增，有假绿前科）
2. `src/DecisionPanel.cs` 与三个推卡层的跨模块契约（谁驱动 Expire）
3. `src/ModPack.cs` 的 Apply/Tick/teardown 对称性（历史 F-003）
4. `tools/build_presets.py` 生成配置与 C# 字段的 parity（历史缩进损坏事故）
5. `install/install.py` 的备份/回滚失败分支（历史 F-001 critical）
