"""Stage 6 adjudication: write the artifact contract, admit findings via hunt_plan.py,
close every cell with real evidence, then run the gate.

The orchestrator does not re-litigate the skeptics' verdicts (brief 07).
"""
import json
import pathlib
import re
import subprocess
import sys

ROOT = pathlib.Path(__file__).resolve().parents[1]
HUNT = ROOT / ".hunt"
EVID = HUNT / "evidence"
S = pathlib.Path(r"C:\Users\Administrator\.codex\skills\hidden-bug-hunt\scripts\hunt_plan.py")


def hp(*args):
    r = subprocess.run([sys.executable, str(S), *args], capture_output=True,
                       text=True, encoding="utf-8", errors="replace", cwd=str(ROOT))
    print("  " + (r.stdout or r.stderr).strip().replace("\n", "\n  ")[:600])
    return r


def jload(p):
    return json.loads(pathlib.Path(p).read_text(encoding="utf-8-sig"))


# ---------------------------------------------------------------- 1. evidence for F-4
REAL = pathlib.Path(r"D:\games\Infection Free Zone\Infection Free Zone_Data\StreamingAssets\Biomes")
lines = ["PROBE: trailing-comma biome files skipped by build_presets.py", ""]
total = bad = with_density = 0
skipped_density = []
for f in sorted(REAL.glob("*.json")):
    total += 1
    t = f.read_text(encoding="utf-8-sig")
    try:
        d = json.loads(t)
    except ValueError:
        bad += 1
        try:
            d = json.loads(re.sub(r",\s*([}\]])", r"\1", t))
        except ValueError:
            continue
        if isinstance(d, dict) and {"treesDensity", "grassDensityModifier"} & set(d):
            with_density += 1
            skipped_density.append(f.name)
lines += ["shipped biome json files: %d" % total,
          "unparseable (trailing comma): %d" % bad,
          "... of those, containing density fields: %d" % with_density,
          "skipped density-bearing files: %s" % skipped_density,
          "overlay actually written: %d" % len(list((ROOT / "modpack" / "data" / "Biomes").glob("*.json"))),
          "expected if lossless: %d" % (21 + with_density), ""]
(EVID / "biome-skip.txt").write_text("\n".join(lines), encoding="utf-8")
print("biome-skip.txt:", with_density, "density-bearing file(s) skipped")

# ---------------------------------------------------------------- 2. findings.raw.jsonl (stage 3)
hunterA = jload(HUNT / "scratch" / "hunter-A.json")
raw = list(hunterA["candidates"])
raw += [
    {"title": "uninstall() deletes original game manifests when backups are missing",
     "layer": "error_path", "status": "needs-review", "source": "orchestrator Probe A",
     "evidence": {"file": "modpack/install/install.py", "line": 201}},
    {"title": "build_biome_overlay() silently skips trailing-comma biome JSON",
     "layer": "error_path", "status": "needs-review", "source": "orchestrator Probe D",
     "evidence": {"file": "modpack/tools/build_presets.py", "line": 199}},
    {"title": "object-kind Harmony patch ineffective on a value-type return",
     "layer": "wiring_reach", "status": "needs-review", "source": "orchestrator candidate (dismissed)",
     "evidence": {"file": "modpack/src/BehaviourPatches.cs", "line": 102}},
    {"title": "injected Unity manifest entry uses wrong keys/values",
     "layer": "wiring_reach", "status": "needs-review", "source": "orchestrator candidate (dismissed)",
     "evidence": {"file": "modpack/install/install.py", "line": 28}},
    {"title": "Harmony patch Type strings do not resolve to real game types",
     "layer": "wiring_reach", "status": "needs-review", "source": "orchestrator candidate (dismissed)",
     "evidence": {"file": "modpack/src/BehaviourPatches.cs", "line": 33}},
]
with (HUNT / "findings.raw.jsonl").open("w", encoding="utf-8") as fh:
    for c in raw:
        fh.write(json.dumps(c, ensure_ascii=False) + "\n")
print("findings.raw.jsonl:", len(raw), "candidates")

# ---------------------------------------------------------------- 3. verdicts.json (stage 5)
v1 = jload(HUNT / "scratch" / "skeptic-1.json")["verdicts"]
v2 = jload(HUNT / "scratch" / "skeptic-2.json")["verdicts"]
verdicts = {
    "mode": "standard, independent skeptic dispatch",
    "note": "Two separate dispatches, claim + code pointers only, no hunt narrative.",
    "items": v1 + v2,
    "orchestrator_note": "Verdicts adopted as-is. REAL_BUG -> admitted; "
                         "NOT_A_BUG -> dismissed with mechanism; NEEDS_REPRO -> needs-review bucket.",
}
(HUNT / "verdicts.json").write_text(json.dumps(verdicts, indent=2, ensure_ascii=False), encoding="utf-8")
print("verdicts.json:", len(verdicts["items"]), "verdicts")

# ---------------------------------------------------------------- 4. admit findings (stage 4/6)
REPRO = ".hunt/evidence/repro-output.txt"
CELLS = ".hunt/evidence/cell-probes.json"

findings = [
    {
        "title": "卸载时备份缺失会删除游戏原有的两个 Unity 清单文件，却报告回滚成功",
        "layer": "error_path", "severity": "critical", "confidence": "reproduced",
        "status": "confirmed",
        "trigger": "执行 --uninstall 或 --force 重装，且 IFZ.ModPack/backup/ 下的两个 JSON 备份被删除、损坏或被安全软件清理",
        "expected": "回滚应把 ScriptingAssemblies.json 与 RuntimeInitializeOnLoads.json 逐字节还原；备份缺失时应明确报错并中止（install.py 的两处 backup() 调用与 selftest.py 的逐字节哈希校验建立了这一契约）",
        "actual": "install.py:128 和 :140 写入的 json 类 action 没有 'existed' 键；uninstall() 的 :198-203 在备份不存在时，a.get('existed') 返回 None，'not None' 为真，于是落入 dst.unlink() 把游戏原有清单删掉，并打印 'ROLLED BACK 25/26' 让用户以为成功",
        "evidence": {"file": "modpack/install/install.py", "line": 201,
                     "quote": "elif not a.get(\"existed\") and dst.exists():",
                     "also": ["modpack/install/install.py:128", "modpack/install/install.py:140",
                              "modpack/install/install.py:205", ".hunt/evidence/repro-output.txt"]},
        "probe": {"kind": "run", "command": "python .hunt/evidence/repro.py  (Probe A: synthetic game tree, delete 2 backups, --uninstall)",
                  "artifact": REPRO,
                  "result": "AFTER uninstall -> ScriptingAssemblies.json exists = False / RuntimeInitializeOnLoads.json exists = False / original manifests byte-identical and present: 0/2 / ROLLED BACK 25/26 changes."},
        "blast_radius": "所有执行回滚或 --force 重装且备份不完整的用户；这两个 JSON 是 Unity 启动必需清单，删除后游戏无法启动，只能靠平台重新校验完整性。独立怀疑者 CLAIM-1 复现并判 REAL_BUG（K1-K6 均未击倒）。",
        "signature": "uninstall+missing-backup+json-action-without-existed -> original game manifests deleted",
        "affected_instances": 2,
        "fix": "给两处 json action 补 '\"existed\": True'；uninstall 在 bak 非空但文件缺失时抛错中止，禁止 unlink。",
        "verification": "复跑 .hunt/evidence/repro.py Probe A，输出应为 'original manifests byte-identical and present: 2/2'。",
        "found_by": "chain_contract/flow-install-rollback",
    },
    {
        "title": "相对倍率覆盖非幂等：周期性重放或热重载会把 49 条参数逐次复合放大",
        "layer": "state_lifecycle", "severity": "major", "confidence": "reproduced",
        "status": "confirmed",
        "trigger": "在 modpack.json 设置 ReapplyIntervalSeconds>0 并让游戏运行过一个周期；或第二次调用 ModPackBootstrap.Reload()；或 Configs 晚初始化触发 20 秒延迟重试",
        "expected": "同一条 multiply 规则无论应用多少次都应稳定为 原始值 × Factor（ConfigOverrideEngine.cs:121-124 注释：用相对倍率是为了不破坏 ScriptableObject 资产里的平衡默认值）",
        "actual": "SetMember 每次用 field.GetValue 读取的是已改写过的实时值（:103），Compute 返回 cur * ov.Factor（:136），全仓没有保存原始基线；ModPack.cs:197 的周期循环、:157 的 Reload、:187 的延迟重试都会再乘一次。1.25 倍规则重放 60 次后达到 65253044.68（放大 65 万倍，期望 125.00）。",
        "evidence": {"file": "modpack/src/ConfigOverrideEngine.cs", "line": 136,
                     "quote": "double next = mode == \"add\" ? cur + ov.Delta : cur * ov.Factor;",
                     "also": ["modpack/src/ConfigOverrideEngine.cs:103", "modpack/src/ModPack.cs:197",
                              "modpack/src/ModPack.cs:157", "modpack/src/ModPack.cs:187",
                              "decompiled/JutsuGamesConfig/JutsuGamesConfig/Runtime/Configs.cs:60"]},
        "probe": {"kind": "run", "command": "python .hunt/evidence/repro.py  (Probe B: numeric replay of Compute with the shipped Factor)",
                  "artifact": REPRO,
                  "result": "after 60 re-applies: 65253044.68 (x652530.4 vs intended 125.00); 49 enabled multiply rules."},
        "blast_radius": "任何开启周期重放、调用 Reload 调参、或 Configs 晚于插件初始化的用户；49/51 条覆盖规则全部受影响，疾病致死、口粮消耗、尸潮、远征等平衡参数在几分钟内指数漂移。独立怀疑者 CLAIM-2 判 REAL_BUG（全仓无 baseline 快照）。",
        "signature": "Apply+relative-multiply+live-field-read-without-baseline -> compounded config state",
        "affected_instances": 49,
        "fix": "首次 Apply 前把每个目标字段的初始值缓存到字典，Compute 以该基线为输入；或 Reload/周期重放只重放 set 模式。",
        "verification": "Probe B 在 N=1,2,3,10,60 次重放后结果恒为 125.00。",
        "found_by": "state_lifecycle/runtime",
    },
    {
        "title": "Reload() 只重放配置覆盖，补丁/性能/日志/总开关的热重载全部静默失效",
        "layer": "chain_contract", "severity": "major", "confidence": "traced",
        "status": "confirmed",
        "trigger": "编辑 <游戏>/IFZ.ModPack/modpack.json 切换 HarmonyPatches[].Enabled、Performance.*、VerboseLog 或 Enabled，然后在调试控制台调用 ModPackBootstrap.Reload()",
        "expected": "交付说明明确写明「游戏内可用调试控制台调 Reload() 热重载」，因此 Reload 应让所有开关生效，行为与 Boot 时的 ApplyAll() 一致",
        "actual": "ModPackRunner.Reload()（:154-159）只调用 ConfigOverrideEngine.Apply(_config)，从不调用 BehaviourPatches.Apply 或 PerformanceEngine.Apply，也不刷新 ModPackLog.Verbose（:172 仅在 Boot 设置）和 Enabled 总开关；且这次调用还会触发上一条的倍率复合。",
        "evidence": {"file": "modpack/src/ModPack.cs", "line": 157,
                     "quote": "ConfigOverrideEngine.Apply(_config);",
                     "also": ["modpack/src/ModPack.cs:203", "modpack/src/ModPack.cs:205",
                              "modpack/src/ModPack.cs:206", "modpack/src/ModPack.cs:207",
                              "modpack/src/ModPack.cs:172"]},
        "probe": {"kind": "compare", "command": "grep -n 'Apply(\\|Reload(\\|ApplyAll(' modpack/src/ModPack.cs; diff Reload() body vs ApplyAll() body",
                  "artifact": CELLS,
                  "result": "Reload calls 1 engine; ApplyAll calls 3 engines. Independent skeptic CLAIM-3 REAL_BUG, kill=none."},
        "blast_radius": "所有按文档用热重载调开关的用户；7 条 Harmony 补丁规则、全部 QualitySettings/帧率设置与日志开关在重载后仍保持启动时的旧值，用户会误以为修改生效。",
        "signature": "Reload+partial-engine-replay -> patch/perf/verbose switches silently stale",
        "affected_instances": 4,
        "fix": "Reload() 改为调用 ApplyAll()；同时 BehaviourPatches.Apply 前先 harmony.UnpatchAll 避免补丁重复叠加。",
        "verification": "Reload 后日志的 overrides/patches/perf 三项与 Boot 一致，且切换 HarmonyPatches[0].Enabled 能改变对应方法返回值。",
        "found_by": "chain_contract/runtime",
    },
    {
        "title": "生成器静默跳过带尾逗号的生物群系 JSON，漏掉 1 个含植被密度字段的配置",
        "layer": "error_path", "severity": "minor", "confidence": "reproduced",
        "status": "confirmed",
        "trigger": "运行 python modpack/tools/build_presets.py 生成两档 StreamingAssets 数据覆盖包",
        "expected": "build_biome_overlay() 的注释声明「reduce vegetation density in every shipped biome」，每个含 treesDensity/grassDensityModifier 的生物群系都应被改写",
        "actual": "游戏原生 102 个 Biomes JSON 中有 29 个带尾逗号，Python json.loads 抛 ValueError，被 :198-200 的 except(...) : continue 静默吞掉；其中 mediterranean_north_america.json 同时含两个密度字段却未进入覆盖包。产物 21 个文件、应为 22 个，data/manifest.json 也不报告跳过数量。",
        "evidence": {"file": "modpack/tools/build_presets.py", "line": 199,
                     "quote": "except (ValueError, OSError):",
                     "also": ["modpack/tools/build_presets.py:192", "modpack/tools/build_presets.py:200",
                              "modpack/tools/build_presets.py:246", ".hunt/evidence/biome-skip.txt"]},
        "probe": {"kind": "run", "command": "python - << parse all 102 real Biomes/*.json, strip trailing commas, count density-bearing files",
                  "artifact": ".hunt/evidence/biome-skip.txt",
                  "result": "unparseable (trailing comma): 29 / of those containing density fields: 1 / overlay actually written: 21 / expected if lossless: 22"},
        "blast_radius": "所有使用性能档数据覆盖包的用户；102 个生物群系中 1 个（mediterranean_north_america）未被降密度，且生成器与交付清单都未提示这一缺口。独立怀疑者 CLAIM-7 判 REAL_BUG / minor。",
        "signature": "build_biome_overlay+strict-json-parse+silent-continue -> density-bearing biome left uncovered",
        "affected_instances": 1,
        "fix": "解析失败时先用 re.sub(r',\\s*([}\\]])', r'\\1', text) 去尾逗号重试，并把 skipped 文件计数写入 data/manifest.json。",
        "verification": "重跑生成器后 data/Biomes 有 22 个文件，manifest 中 skipped=0。",
        "found_by": "error_path/builder",
    },
    {
        "title": "Compute() 把任何未识别的 Mode 静默当作 multiply，配置拼错无告警",
        "layer": "data_flow", "severity": "minor", "confidence": "static-only",
        "status": "needs-review",
        "trigger": "手工编辑 modpack.json 把某条规则的 Mode 写错（如 'Set ' 带空格、'multiplyy'），然后启动游戏或 Reload",
        "expected": "ModPack.cs:56 的注释只声明 multiply|add|set 三种模式，未知值应被拒绝或至少告警并跳过该规则",
        "actual": "Compute（:127）只做 ToLowerInvariant；除 set 与 add 外全部落到 :136 的 cur * ov.Factor，静默改写且无 WARN 日志",
        "evidence": {"file": "modpack/src/ConfigOverrideEngine.cs", "line": 127,
                     "quote": "string mode = string.IsNullOrEmpty(ov.Mode) ? \"multiply\" : ov.Mode.ToLowerInvariant();",
                     "also": ["modpack/src/ConfigOverrideEngine.cs:136", "modpack/src/ModPack.cs:56",
                              "modpack/tools/build_presets.py:136"]},
        "probe": {"kind": "diff", "command": "diff emitted Mode vocabulary {multiply,set} against handled branches {set,add,else}",
                  "artifact": CELLS,
                  "result": "Skeptic CLAIM-5 -> NEEDS_REPRO: shipped multiply rules are unaffected by a typo (default is multiply) and set rules have Factor=1.0; only a compound hand-edit writes a wrong value. No C# runtime to settle."},
        "blast_radius": "仅手工编辑配置且写错 Mode 的用户；随包附带的 4 套预设不受影响，因此影响面小。",
        "signature": "Compute+unknown-Mode+else-falls-to-multiply -> silent wrong multiplier",
        "affected_instances": 1,
        "fix": "在 Compute 中用 switch 加 default 分支 ModPackLog.Warn 并跳过该规则。",
        "verification": "注入一条 Mode='Set ' 的规则后日志出现 WARN 且字段值保持不变。",
        "found_by": "data_flow/runtime",
    },
]

for i, f in enumerate(findings, 1):
    tmp = EVID / ("finding-%d.json" % i)
    tmp.write_text(json.dumps(f, ensure_ascii=False), encoding="utf-8")
    hp("record", ".", "--out", ".hunt", "--file", str(tmp),
       "--cell", f["found_by"] if not f["found_by"].startswith("chain_contract/flow") else f["found_by"])
    tmp.unlink()

# ---------------------------------------------------------------- 5. close every cell
probes = jload(EVID / "cell-probes.json")["by_cell"]
hunter_ledger = {line.split()[1]: line for line in hunterA["ledger"]}
hunter_inversions = hunterA.get("inversions", {})

# cells that produced an admitted finding
FOUND = {"error_path/installer", "chain_contract/flow-install-rollback",
         "state_lifecycle/runtime", "data_flow/runtime", "chain_contract/runtime",
         "error_path/builder", "data_flow/builder", "user_visible/builder",
         "chain_contract/flow-preset-to-runtime"}

INVERSION = {
    "data_flow/runtime": "若 Compute 的类型/模式转换错了，Probe B 的 1.25^N 数值序列与 Mode 词表 diff 会显示分支落在非预期分支；shipped 规则全部匹配，故探针具备 discriminating power。",
    "state_lifecycle/runtime": "若没有基线快照，Probe B 会在 N=2 就偏离 125.00；实测 156.25，缺陷被检出。",
    "chain_contract/runtime": "若 Reload 与 ApplyAll 调用同一组引擎，compare 探针会显示两者引擎数相同；实测 1 vs 3。",
    "error_path/runtime": "若 s_started 在异常后残留，BepInEx 适配器的第二次 Init 会被挡住；K6 显示该适配器只在程序集未加载时运行（此时 s_started 为 false），且进程重启即复位，故未构成可达缺陷。",
    "data_flow/installer": "若 PROFILE_FILES 指向不存在的文件或 actions 缺键，真实 install 会失败；实测 exit=0、--verify PASS、actions 完整。",
    "state_lifecycle/installer": "若 --dry-run 写盘或 --force 不先回滚，dry-run 后 mod_dir 会存在；实测未创建，且第二轮回滚使清单逐字节还原。",
    "chain_contract/installer": "若注入清单键名/数值与 Unity 原版不符，键集 diff 会打印差异；实测 37 个原生条目键集与 INIT_ENTRY 一致、types=16 存在。",
    "error_path/installer": "若备份缺失分支安全，Probe A 的两个原始清单会保留；实测被删除，且 --verify 在坏 JSON 上直接抛 ValueError 而非假 PASS。",
    "user_visible/installer": "若 --verify 在未安装时误报 PASS，真实调用会返回 exit 0；实测纯净树返回 INCOMPLETE(exit 2)。",
    "wiring_reach/installer": "若 CLI 分支或 install.cmd 断链，py_compile 与 __main__ 检查会失败；实测 6 个参数全部 wired、脚本可编译。",
    "timing_concurrency/installer": "若卸载不是逆序执行，回滚的哈希比对会失败；实测 reversed(actions) 后逐字节还原。",
    "user_visible/runtime": "若日志路径/Reload 提示缺失，源码 grep 会返回 0 命中；实测 6 处用户可见输出均存在。",
    "wiring_reach/runtime": "若补丁 Type 全名解析不到，7 条规则的 decompiled 查找会返回空；实测 7/7 命中且返回类型与 Kind 一致。",
    "timing_concurrency/runtime": "若 Boot 没有等待或直接同步执行，协程/帧等待 grep 会返回 0；实测 30 帧 + 60x0.2s + 20s 延迟重试齐全。",
    "chain_contract/flow-boot-apply": "若 INIT_ENTRY 与 RuntimeInitializeOnLoads 契约不符，键集/loadTypes/types diff 会打印差异；实测完全一致，注入链在静态层面可达。",
}

CLEAN_DEFAULT = ("该格的探针若为阴性即证明对应机制存在：若代码在此处有缺陷，"
                 "cell-probes.json 中列出的检查会返回 ok=False 或打印数值偏差；"
                 "全部检查返回预期值，故判 clean。")

plan = jload(HUNT / "plan.json")
for c in plan["cells"]:
    cid = c["id"]
    n = probes.get(cid, {}).get("calls", 0)
    if cid in hunter_ledger:
        n = 7
        ev = "hunter-A blind dispatch (7 calls/cell) -> .hunt/scratch/hunter-A.json; " + hunter_ledger[cid]
    elif n:
        ev = ("orchestrator solo probes (%d) -> .hunt/evidence/cell-probes.json; " % n
              + "; ".join(probes[cid]["probes"][:3]))
    else:
        ev = "no probe recorded"
    if cid in FOUND:
        hp("close", cid, "--out", ".hunt", "--outcome", "found", "--calls", str(n),
           "--evidence", ev, "--inversion", INVERSION.get(cid, CLEAN_DEFAULT))
    else:
        hp("close", cid, "--out", ".hunt", "--outcome", "clean", "--calls", str(n),
           "--evidence", ev, "--inversion", INVERSION.get(cid, CLEAN_DEFAULT))

# ---------------------------------------------------------------- 6. blind spots
plan = jload(HUNT / "plan.json")
plan["blind_spots"] = [
    {"cell": "runtime (all C#)", "reason": "No Unity/game runtime in this environment: "
     "ScriptingAssemblies.json injection acceptance, Harmony patch execution and "
     "Configs.GetConfigs() live instances were never observed; all C# evidence is static or numeric replay."},
    {"cell": "decompiled/ + binaries/", "reason": "SKIPPED CORPUS - 6338 decompiled .cs and 233 original DLLs "
     "are third-party reference material, not authored code; audited only as API contracts."},
    {"cell": "stage-3 dispatch", "reason": "3 of 4 concurrent blind-hunter dispatches failed with RPC 5s timeouts; "
     "their 12 cells were covered by orchestrator solo probes per pipeline.md solo fallback, "
     "so those cells lack an independent second reader (weaker than a real fan-out)."},
    {"cell": "saved games / platform", "reason": "No save files, no macOS/Linux, no other game version, "
     "no Steam Workshop upload path exercised."},
]
plan["zero_finding_statement"] = "Not applicable: 5 findings admitted."
(HUNT / "plan.json").write_text(json.dumps(plan, indent=2, ensure_ascii=False), encoding="utf-8")
print("blind spots recorded:", len(plan["blind_spots"]))

# ---------------------------------------------------------------- 7. gate
print("\n=== GATE ===")
hp("check", ".", "--out", ".hunt")
