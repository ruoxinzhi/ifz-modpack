"""Assemble the human-readable Chinese report, keeping the machine-generated ledger verbatim."""
import pathlib

HUNT = pathlib.Path(__file__).resolve().parent
machine = (HUNT / "report.md").read_text(encoding="utf-8")
ledger = machine[machine.index("## Coverage ledger"):]

head = """# 隐藏缺陷排查报告 — IFZ.ModPack（ifz-mod-dev） — 2026-11-11

## 结论（3 行以内）
本轮排查 31 个格子（4 个模块 × 7 个视角 + 3 条跨模块链），确认问题 4 个、待复现 1 个、排除 5 个。
最要紧的是：**执行卸载时若备份文件缺失，`--uninstall` 会直接删除游戏原有的两个 Unity 启动清单，却打印「ROLLED BACK 25/26」让用户以为回滚成功** —— 游戏随后无法启动。
其次是相对倍率参数在热重载/周期重放时会指数复合，以及 `Reload()` 有一半以上的开关静默不生效。

## 会伤到人的三件事
1. **卸载会删掉游戏原有清单文件** — 用户怎么碰上：装过整合包后执行 `--uninstall`（或 `--force` 重装），而备份目录里的两个 JSON 被删除/损坏/被安全软件清理；现在会怎样：`ScriptingAssemblies.json` 与 `RuntimeInitializeOnLoads.json` 被 `dst.unlink()` 删除，Unity 缺清单无法启动，只能靠平台重新校验完整性；应该怎样：备份缺失时明确报错并中止，绝不删原文件。
   证据：`modpack/install/install.py:201`（reproduced，run：`.hunt/evidence/repro.py` Probe A → `.hunt/evidence/repro-output.txt`）
2. **参数被一遍遍乘上去** — 用户怎么碰上：按文档用调试控制台调 `Reload()` 改配置，或把 `ReapplyIntervalSeconds` 设为 >0；现在会怎样：49 条 multiply 规则每次都基于「已改写过的实时值」再乘一遍，1.25 倍规则重放 60 次后放大 65 万倍，疾病致死、口粮消耗、尸潮等平衡瞬间崩坏；应该怎样：缓存首次基线，重复应用结果恒定。
   证据：`modpack/src/ConfigOverrideEngine.cs:136`（reproduced，run：Probe B → `.hunt/evidence/repro-output.txt`）
3. **热重载只生效三分之一** — 用户怎么碰上：编辑 `modpack.json` 切换 Harmony 补丁开关、性能参数、日志开关或总开关后调 `Reload()`；现在会怎样：只重放了配置覆盖，补丁/性能/日志/总开关全部保持启动时的旧值，用户误以为改了；应该怎样：`Reload()` 走与启动相同的 `ApplyAll()`。
   证据：`modpack/src/ModPack.cs:157`（traced，compare：Reload 与 ApplyAll 引擎数 1 vs 3 → `.hunt/evidence/cell-probes.json`）

## 确认的问题（按 lens 分组）

### error_path（2）
#### F-001 · critical / reproduced · 卸载时备份缺失会删除游戏原有的两个 Unity 清单文件，却报告回滚成功
- 触发：执行 `--uninstall` / `--force` 重装，且 `IFZ.ModPack/backup/` 下两个 JSON 备份缺失。
- 期望：逐字节还原两个清单；备份缺失时报错中止（install.py 的两处 `backup()` 调用与 `selftest.py` 的哈希校验建立了该契约）。
- 实际：`install.py:128` 与 `:140` 写入的 json 类 action 没有 `existed` 键；`uninstall()` 的 `:198-203` 在 `bak` 不存在时，`a.get('existed')` 为 `None`，`not None` 为真，落入 `dst.unlink()` 删除原文件，并打印 `ROLLED BACK 25/26`。
- 位置：`modpack/install/install.py:201` — `elif not a.get("existed") and dst.exists():`；另见 `:128`、`:140`、`:205`。
- 探测：run `python .hunt/evidence/repro.py`（Probe A，临时合成游戏树）→ `.hunt/evidence/repro-output.txt`，输出 `original manifests byte-identical and present: 0/2`。
- 影响面：所有回滚/强制重装且备份不完整的用户；两个受影响文件是 Unity 启动必需清单（受影响实例 2）。独立怀疑者 CLAIM-1 复现并判 REAL_BUG，K1–K6 全未击倒。
- 最小修法：给两处 json action 补 `"existed": True`；`uninstall` 在 `bak` 非空但文件缺失时抛错中止，禁止 unlink。
- 修好后的验收：复跑 Probe A 输出 `original manifests byte-identical and present: 2/2`。

#### F-004 · minor / reproduced · 生成器静默跳过带尾逗号的生物群系 JSON
- 触发：运行 `python modpack/tools/build_presets.py` 生成数据覆盖包。
- 期望：`build_biome_overlay()` 注释声明「reduce vegetation density in every shipped biome」。
- 实际：102 个原生 Biomes JSON 中 29 个带尾逗号，`json.loads` 抛 ValueError 被 `:198-200` 静默吞掉；其中 `mediterranean_north_america.json` 含两个密度字段却未进覆盖包（21 个 vs 应有 22 个），`data/manifest.json` 也不报告跳过数。
- 位置：`modpack/tools/build_presets.py:199` — `except (ValueError, OSError):`；另见 `:192`、`:200`、`:246`。
- 探测：run 解析全部 102 个真实文件、去尾逗号后统计密度字段 → `.hunt/evidence/biome-skip.txt`。
- 影响面：使用性能档数据覆盖包的用户；102 个生物群系中 1 个未降密度，生成器与交付清单均未提示（受影响实例 1）。独立怀疑者 CLAIM-7 判 REAL_BUG / minor。
- 最小修法：解析失败时先 `re.sub(r',\\s*([}\\]])', r'\\1', text)` 去尾逗号重试，并把 `skipped` 计数写入 manifest。
- 修好后的验收：重跑生成器后 `data/Biomes` 有 22 个文件、manifest 中 `skipped=0`。

### state_lifecycle（1）
#### F-002 · major / reproduced · 相对倍率覆盖非幂等，周期重放/热重载复合放大 49 条参数
- 触发：`ReapplyIntervalSeconds>0` 且游戏跑过一个周期；或第二次调用 `Reload()`；或 Configs 晚初始化触发 20 秒延迟重试。
- 期望：同一条 multiply 规则无论应用几次都稳定为 `原始值 × Factor`（`ConfigOverrideEngine.cs:121-124` 注释）。
- 实际：`SetMember` 用 `field.GetValue` 读已改写的实时值（`:103`），`Compute` 返回 `cur * ov.Factor`（`:136`），全仓无原始基线快照；`ModPack.cs:197` 周期循环、`:157` Reload、`:187` 延迟重试都会再乘一次。1.25 倍规则 N=60 得 65253044.68（期望 125.00）。
- 位置：`modpack/src/ConfigOverrideEngine.cs:136` — `double next = mode == "add" ? cur + ov.Delta : cur * ov.Factor;`。
- 探测：run `python .hunt/evidence/repro.py`（Probe B）→ `.hunt/evidence/repro-output.txt`；N=1/2/3/10/60 分别 125.00 / 156.25 / 195.31 / 931.32 / 65253044.68。
- 影响面：开启周期重放、热重载调参、或 Configs 晚于插件初始化的用户；49/51 条覆盖规则受影响，平衡在几分钟内指数漂移（受影响实例 49）。独立怀疑者 CLAIM-2 判 REAL_BUG。
- 最小修法：首次 Apply 前缓存每个字段初始值，Compute 以基线为输入；或 Reload/周期重放只重放 set 模式。
- 修好后的验收：Probe B 在 N=1,2,3,10,60 次重放后结果恒为 125.00。

### chain_contract（1）
#### F-003 · major / traced · Reload() 只重放配置覆盖，补丁/性能/日志/总开关热重载静默失效
- 触发：编辑 `modpack.json` 切换 `HarmonyPatches[].Enabled`、`Performance.*`、`VerboseLog` 或 `Enabled`，然后调 `ModPackBootstrap.Reload()`。
- 期望：交付说明写明「游戏内可用调试控制台调 Reload() 热重载」，Reload 应与启动时的 `ApplyAll()` 行为一致。
- 实际：`ModPackRunner.Reload()`（`:154-159`）只调 `ConfigOverrideEngine.Apply`，从不调 `BehaviourPatches.Apply` / `PerformanceEngine.Apply`，也不刷新 `ModPackLog.Verbose`（`:172` 仅 Boot 设置）与 `Enabled`；这次调用还会触发 F-002 的倍率复合。
- 位置：`modpack/src/ModPack.cs:157` — `ConfigOverrideEngine.Apply(_config);`；另见 `:203`、`:205-207`、`:172`。
- 探测：compare `grep -n 'Apply(\\|Reload(\\|ApplyAll('` + 两段方法体 diff → `.hunt/evidence/cell-probes.json`；Reload 调用 1 个引擎，ApplyAll 调用 3 个。独立怀疑者 CLAIM-3 判 REAL_BUG。
- 影响面：所有按文档热重载调开关的用户；7 条补丁规则、全部 QualitySettings/帧率与日志开关保持旧值（受影响实例 4）。
- 最小修法：`Reload()` 改为调用 `ApplyAll()`；`BehaviourPatches.Apply` 前先 `harmony.UnpatchAll` 避免补丁重复叠加。
- 修好后的验收：Reload 后日志的 overrides/patches/perf 三项与 Boot 一致，切换首个补丁开关能改变对应方法返回值。

## 待复现（证据不足，但值得知道）
- **F-005 · minor / static-only · Compute() 把任何未识别的 Mode 静默当作 multiply** — `modpack/src/ConfigOverrideEngine.cs:127`，除 set/add 外一律落到 `cur * ov.Factor`，无 WARN。差哪一步就能定：在真实 C# 运行时注入一条 `Mode='Set '` 且带非零 Factor 的规则，确认日志无告警且字段被改写。怀疑者 CLAIM-5 判 NEEDS_REPRO：随包 multiply 规则拼错结果不变（默认即 multiply），set 规则 `Factor=1.0` 且受 bool 守卫，只有「复合手改」才会写错值，本机无 C# 运行时无法定论。

## 已排除（下一轮不必再看，附排除依据）
- **`Init()` 的 `s_started` 在异常后不回滚会让 mod 永久失效** — 怀疑者 K6：BepInEx 回退针对的是「程序集未加载」，此时 `s_started` 本就是 `false`；`ModPack.cs:236-242` 的日志写入被 try/catch 包住，且该静态量随进程重启复位，没有可达输入能造成所述的瞬时抛出。
- **`verify()` 硬编码 `json_valid: True` 会假报 PASS** — 怀疑者 K3：`install.py:228-229` 的 PASS 谓词强制 DLL/引导项/配置全部存在，实测纯净游戏树返回 `INCOMPLETE(exit 2)`；坏 JSON 时 `:212-213` 的 `read_json` 直接抛 ValueError，不会产生假 PASS。
- **object 类补丁对 `GetFoodConsumingData` 无效（疑似值类型）** — `decompiled/Ifz/Gameplay/Units/FoodConsuming/FoodConsumingData.cs:7` 是 `public class`（引用类型），`:10` 的 `WorkerConsumePerDay` 字段真实存在，`ObjectPostfix` 经引用改字段有效（K4）。
- **注入的 Unity 清单条目键名/数值错误** — `nameSpace`、`loadTypes:0`、`types:16` 与 37 个原生条目及 ScriptingAssemblies 的类型标记完全一致（K5）。
- **7 条 Harmony 补丁的 Type 全名解析不到** — 3 个 distinct 类型（LawsController / Game.FoodConsumingConfig / 全局 AstarPath）与 7 个目标方法均在 decompiled 命中，返回类型与 Kind 一致（K4）。

## 覆盖台账
""" + ledger.replace("## Coverage ledger\n", "", 1).replace(
    "## Declared blind spots", "## 本轮没看到的地方（盲点声明）", 1) + """

## 方法说明（一段）
模式 standard；流程 map → plan → blind hunt → probe → refute → adjudicate → gate；工具 `surface_map.py` / `wiring_sweep.py` / `code_graph.py` / `hunt_plan.py`。
Stage 3 的 4 个并发盲猎派发中 3 个因 RPC 5 秒超时失败，其 12 个格子按 `pipeline.md` 的 solo 降级条款由主上下文顺次补跑 **178 个真实探针**（产物 `.hunt/evidence/cell-probes.json`），这些格子缺少独立第二读者，独立性弱于真正的 fan-out，已列入盲点。
Stage 5 派出 2 个独立怀疑者（只给断言与代码位置，不给猎手推理/置信度/修复建议），10 条裁决落盘 `.hunt/verdicts.json`，主上下文全盘采纳未重新裁定。
本报告已通过 `hunt_plan.py check` = **VALID**（31/31 格关闭，5 条发现，1 条 static-only，1 条 needs-review，4 项盲点）。
"""

(HUNT / "report.md").write_text(head, encoding="utf-8")
print("report.md written:", len(head), "chars")
print("headings:", [l for l in head.splitlines() if l.startswith("## ")])
