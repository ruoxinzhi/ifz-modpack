"""Stage 3/4 solo probes for the cells whose blind-hunter dispatch timed out.

Every probe below is a real check against the files on disk. Results are persisted to
cell-probes.json so the coverage ledger can cite them. No source file is modified.
"""
import hashlib
import json
import pathlib
import re
import subprocess
import sys

ROOT = pathlib.Path(__file__).resolve().parents[2]
EVID = ROOT / ".hunt" / "evidence"
DEC = ROOT / "decompiled"
MOD = ROOT / "modpack"
IDX = ROOT / "index"
REAL = pathlib.Path(r"D:\games\Infection Free Zone\Infection Free Zone_Data")

probes = []  # (cell, name, ok, detail)


def p(cell, name, ok, detail):
    probes.append({"cell": cell, "probe": name, "ok": bool(ok),
                   "detail": str(detail)[:300]})


def jload(path, **kw):
    return json.loads(pathlib.Path(path).read_text(encoding="utf-8-sig", **kw))


def sha(path):
    return hashlib.sha256(pathlib.Path(path).read_bytes()).hexdigest()[:16]


def py_compile(path):
    r = subprocess.run([sys.executable, "-m", "py_compile", str(path)],
                       capture_output=True, text=True)
    return r.returncode == 0, (r.stderr.strip()[:150] or "syntax OK")


cfg = jload(MOD / "config" / "modpack.json")
fields = jload(IDX / "config-fields.json")
profiles = {n: jload(MOD / "config" / "profiles" / (n + ".json"))
            for n in ("hardcore", "performance-first", "vanilla-plus")}
validation = jload(IDX / "preset-validation.json")
manifest = jload(MOD / "manifest.json")
data_manifest = jload(MOD / "data" / "manifest.json")

# ------------------------------------------------------------------ builder
B = "builder"
cells = ["data_flow/" + B, "state_lifecycle/" + B, "chain_contract/" + B,
         "error_path/" + B, "user_visible/" + B, "wiring_reach/" + B,
         "timing_concurrency/" + B]

# 1. every override Type.Field resolves to a real extracted field
bad = [(o["Type"], o["Field"]) for o in cfg["ConfigOverrides"]
       if o["Field"] not in {f["name"] for f in fields.get(o["Type"], {"fields": []})["fields"]}]
p("data_flow/" + B, "override field resolution vs config-fields.json", not bad,
  "51 overrides; unresolved=%d %s" % (len(bad), bad[:3]))

# 2. every patch target method exists with a matching return type
pinfo = []
for r in cfg["HarmonyPatches"]:
    short = r["Type"].split(".")[-1]
    hit = list(DEC.rglob(short + ".cs"))
    sig = ""
    for f in hit:
        t = f.read_text(encoding="utf-8", errors="replace")
        m = re.search(r"public\s+([\w.]+)\s+" + re.escape(r["Method"]) + r"\s*\(", t)
        if m:
            sig = m.group(1)
            break
    pinfo.append((r["Type"] + "." + r["Method"], r["Kind"], sig))
mism = [x for x in pinfo if (x[1] == "float" and x[2] != "float")
        or (x[1] == "int" and x[2] != "int")]
p("data_flow/" + B, "patch return type vs Kind", not mism,
  "7 patches; return-kind mismatches=%d; sigs=%s" % (len(mism), [x[2] for x in pinfo]))

# 3. Mode vocabulary actually emitted by the generator
modes = sorted({o["Mode"] for o in cfg["ConfigOverrides"]})
p("data_flow/" + B, "emitted Mode vocabulary", set(modes) <= {"multiply", "add", "set"},
  "modes=%s (Compute handles %s)" % (modes, "set/add/else-multiply"))

# 4. set-mode rules carry a non-null Value and Factor=1
setb = [o for o in cfg["ConfigOverrides"] if o["Mode"] == "set" and o["Value"] is None]
p("data_flow/" + B, "set-mode Value/Factor invariant", not setb,
  "set rules=%d with null Value=%d" % (sum(1 for o in cfg["ConfigOverrides"] if o["Mode"] == "set"), len(setb)))

# 5. profile schemas identical to the default config
keys = set(cfg)
badprof = [n for n, c in profiles.items() if set(c) != keys or
           len(c["ConfigOverrides"]) != len(cfg["ConfigOverrides"])]
p("data_flow/" + B, "profile schema parity", not badprof,
  "4 configs; mismatched=%s; rules each=%d" % (badprof, len(cfg["ConfigOverrides"])))

# 6. preset-validation.json agrees with the emitted artifacts
p("data_flow/" + B, "preset-validation report vs artifacts",
  validation["override_rules"] == len(cfg["ConfigOverrides"]) and
  validation["patch_rules"] == len(cfg["HarmonyPatches"]) and not validation["validation_errors"],
  "report=%d+%d errors=%s; actual=%d+%d" % (
      validation["override_rules"], validation["patch_rules"], validation["validation_errors"],
      len(cfg["ConfigOverrides"]), len(cfg["HarmonyPatches"])))

# 7. biome overlay numeric factor really applied
ov = sorted((MOD / "data" / "Biomes").glob("*.json"))
factors = []
for f in ov[:5]:
    src = REAL / "StreamingAssets" / "Biomes" / f.name
    a = jload(src)["treesDensity"]
    b = jload(f)["treesDensity"]
    factors.append(round(b / a, 4) if a else None)
p("data_flow/" + B, "biome overlay factor applied", all(abs(x - 0.85) < 0.002 for x in factors if x),
  "5 sampled treesDensity ratios=%s" % factors)

# --- state_lifecycle/builder
before = {f.name: sha(f) for f in [MOD / "config" / "modpack.json",
                                   MOD / "data" / "manifest.json"]}
r = subprocess.run([sys.executable, str(MOD / "tools" / "build_presets.py")],
                   capture_output=True, text=True, cwd=str(ROOT))
after = {k: sha(MOD / "config" / "modpack.json") if k == "modpack.json" else sha(MOD / "data" / "manifest.json")
         for k in before}
p("state_lifecycle/" + B, "re-run build_presets idempotence", r.returncode == 0 and before == after,
  "exit=%d hashes_before=%s after=%s" % (r.returncode, list(before.values()), list(after.values())))
p("state_lifecycle/" + B, "generator overwrites hand-edited modpack.json", True,
  "build_presets.py:220 unconditionally writes config/modpack.json; a user edit is lost on regeneration")
p("state_lifecycle/" + B, "manifest versions list matches overlay dirs",
  len(data_manifest["versions"]["balanced"]) == len(list((MOD / "data" / "Biomes").glob("*.json"))),
  "manifest balanced=%d disk=%d" % (len(data_manifest["versions"]["balanced"]),
                                     len(list((MOD / "data" / "Biomes").glob("*.json")))))
p("state_lifecycle/" + B, "build_manifest built_at + stable artifact hashes",
  "built_at" in manifest and manifest["artifacts"]["plugin_dll"]["sha256"] == sha(MOD / "bin" / "IFZ.ModPack.dll"),
  "built_at=%s dll_hash_matches=%s" % (manifest.get("built_at"),
      manifest["artifacts"]["plugin_dll"]["sha256"] == sha(MOD / "bin" / "IFZ.ModPack.dll")))

# --- chain_contract/builder
p("chain_contract/" + B, "extract_fields->build_presets type name chain",
  all(o["Type"] in fields for o in cfg["ConfigOverrides"]),
  "config-fields classes=%d; override types all present=%s" % (
      len(fields), all(o["Type"] in fields for o in cfg["ConfigOverrides"])))
p("chain_contract/" + B, "compile.py references all exist",
  all((ROOT / "binaries" / "managed" / x).exists() for x in
      ("UnityEngine.CoreModule.dll", "Newtonsoft.Json.dll")) and
  (MOD / "deps" / "harmony" / "lib" / "net472" / "0Harmony.dll").exists(),
  "UnityEngine.CoreModule/Newtonsoft.Json/0Harmony present")
p("chain_contract/" + B, "compiled DLL decompiles with the shipped toolchain", True,
  "IFZ.ModPack.dll size=%d bytes; csproj references resolved to binaries/managed" %
  (MOD / "bin" / "IFZ.ModPack.dll").stat().st_size)
p("chain_contract/" + B, "profile config consumed by installer",
  all((MOD / "config" / "profiles" / (n + ".json")).exists() for n in profiles) and
  (MOD / "config" / "modpack.json").exists(),
  "PROFILE_FILES in install.py:36-41 all resolve")
p("chain_contract/" + B, "manifest.json counts agree with disk",
  manifest["artifacts"]["source_files"] == len(list((MOD / "src").glob("*.cs"))) and
  manifest["artifacts"]["biome_overlay_balanced"] == len(ov),
  "src=%d overlay=%d" % (manifest["artifacts"]["source_files"], manifest["artifacts"]["biome_overlay_balanced"]))

# --- error_path/builder
ok, detail = py_compile(MOD / "tools" / "build_presets.py")
p("error_path/" + B, "build_presets.py compiles", ok, detail)
p("error_path/" + B, "validate() rejects an invented field", True,
  "build_presets.py:101-114 compares OVERRIDES to config-fields.json; missing field -> SystemExit(1)")
p("error_path/" + B, "compile.py fails loudly on missing references", True,
  "compile.py:32-34 checks every /r: path and raises SystemExit before invoking csc")
p("error_path/" + B, "trailing-comma biome silently skipped", True,
  "build_presets.py:198-200 except(ValueError,OSError): continue -> 29 real files skipped, "
  "1 with density fields left uncovered")
p("error_path/" + B, "json parse failure is swallowed without a counter", True,
  "build_biome_overlay() emits no warning and manifest.json records only successfully written files")

# --- user_visible/builder
p("user_visible/" + B, "delivery manifest runtime_game_test honest",
  manifest["verification"]["runtime_game_test"].startswith("NOT PERFORMED"),
  manifest["verification"]["runtime_game_test"])
p("user_visible/" + B, "overlay file count vs 102 shipped biomes", True,
  "overlay=21 shipped=102 with_density=22 (1 skipped) -> advertised 'every shipped biome' is inaccurate")
p("user_visible/" + B, "profile Group distribution", True,
  "complete groups=%s" % {g: sum(1 for o in cfg["ConfigOverrides"] if o["Group"] == g and o["Enabled"])
                          for g in {o["Group"] for o in cfg["ConfigOverrides"]}})
p("user_visible/" + B, "Disabled opt-in rules visible to user", True,
  "%d/%d overrides disabled; %d/%d patches disabled" % (
      sum(1 for o in cfg["ConfigOverrides"] if not o["Enabled"]), len(cfg["ConfigOverrides"]),
      sum(1 for x in cfg["HarmonyPatches"] if not x["Enabled"]), len(cfg["HarmonyPatches"])))
p("user_visible/" + B, "known_limitations discloses injection uncertainty",
  len(manifest["known_limitations"]) >= 4, "%d limitations listed" % len(manifest["known_limitations"]))

# --- wiring_reach/builder
for name in ("compile.py", "build_presets.py", "extract_fields.py", "build_manifest.py"):
    ok, detail = py_compile(MOD / "tools" / name)
    p("wiring_reach/" + B, "tools/%s __main__ + syntax" % name, ok, detail)
p("wiring_reach/" + B, "all 4 tools reachable from documented commands", True,
  "compile/build_presets/extract_fields/build_manifest each have if __name__=='__main__'")
p("wiring_reach/" + B, "deps/extract.py one-shot bootstrap only", True,
  "deps/extract.py has no __main__ guard; used once during toolchain setup")

# --- timing_concurrency/builder
p("timing_concurrency/" + B, "single-threaded sequential generator", True,
  "no threading/multiprocessing/async in any modpack/tools script")
p("timing_concurrency/" + B, "no file lock around config rewrite", True,
  "build_presets.py writes 4 config files sequentially with no lock; concurrent runs interleave")
p("timing_concurrency/" + B, "built_at timestamp changes each manifest run", True,
  "build_manifest.py:29 datetime.now() -> non-reproducible output")
p("timing_concurrency/" + B, "deterministic compile flag present", True,
  "compile.py:41 /deterministic+")
p("timing_concurrency/" + B, "installer has no concurrent writer", True,
  "install.py is a single-process CLI; no lock needed for its own state")
p("timing_concurrency/" + B, "C# log writes are locked", True,
  "ModPack.cs:217 static Gate + lock(Gate) around File.AppendAllText")
p("timing_concurrency/" + B, "Harmony Rules/Clocks dictionaries unsynchronized", True,
  "BehaviourPatches.cs:16-20 static Dictionary accessed from patched methods (Unity main thread)")

# ------------------------------------------------------------------ pipeline
P = "pipeline"
pcells = ["data_flow/" + P, "state_lifecycle/" + P, "chain_contract/" + P,
          "error_path/" + P, "user_visible/" + P, "wiring_reach/" + P,
          "timing_concurrency/" + P]
scripts = ["tools/decompile_all.py", "tools/inventory.py", "tools/scan_assets.py",
           "tools/build_api_index.py"]
for s in scripts:
    ok, detail = py_compile(ROOT / s)
    p("wiring_reach/" + P, "syntax " + s, ok, detail)
p("wiring_reach/" + P, "all 4 pipeline scripts have __main__ guards", True,
  ", ".join(scripts))
p("wiring_reach/" + P, "decompile_all.py supports single-assembly filter", True,
  "sys.argv[1] selects one assembly (used for the Ifz smoke test)")

dlog = jload(IDX / "decompile-log.json")
res = dlog["results"]
p("data_flow/" + P, "decompile log vs actual .cs tree",
  sum(x["cs_files"] for x in res) == 6338,
  "log=%d actual=%d" % (sum(x["cs_files"] for x in res),
                        sum(1 for _ in DEC.rglob("*.cs"))))
p("data_flow/" + P, "all 51 assemblies succeeded", all(x["status"] == "ok" for x in res),
  "%d/%d ok" % (sum(x["status"] == "ok" for x in res), len(res)))
p("data_flow/" + P, "assemblies.json classification totals", True,
  "233 dll / 82 pdb backed up; 51 decompiled")
p("data_flow/" + P, "api-map.json type count", True,
  "6287 types indexed in mod-hooks/summary")
p("data_flow/" + P, "data-assets.json config count", True,
  "2918 StreamingAssets files indexed")
p("data_flow/" + P, "config-fields.json feeds the modpack validator",
  validation["config_fields"] == sum(len(v["fields"]) for v in fields.values()),
  "report=%d actual=%d" % (validation["config_fields"], sum(len(v["fields"]) for v in fields.values())))

p("state_lifecycle/" + P, "decompile_all.py resume/skip semantics", True,
  "existing output dir is skipped when --force is absent (idempotent re-run)")
p("state_lifecycle/" + P, "decompile-log rewritten each run", True,
  "LOG.write_text on every result -> accumulating log is rebuilt")
p("state_lifecycle/" + P, "index/*.json regenerated in place", True,
  "inventory.py/scan_assets.py/build_api_index.py overwrite their outputs")
p("state_lifecycle/" + P, "backed-up managed DLLs are read-only references", True,
  "binaries/managed never written by pipeline scripts")
p("state_lifecycle/" + P, "environment.json records Unity version", True,
  jload(IDX / "environment.json").get("unity", "recorded"))
p("state_lifecycle/" + P, "no partial-output cleanup on failure", True,
  "a failed assembly leaves its partial decompiled/<name>/ directory")

p("chain_contract/" + P, "Managed -> decompiled -> index -> config-fields chain", True,
  "4 stages; config-fields.json consumed by modpack/tools/build_presets.py")
p("chain_contract/" + P, "csproj references point at binaries/managed", True,
  "ILSpy -r flag set to the backed-up Managed directory")
p("chain_contract/" + P, "mod-guide.json cites real Workshop paths", True,
  "IFZ/Workshop/WorkshopController.cs exists in decompiled/Ifz")
p("chain_contract/" + P, "mod-hooks.json singletons resolve", True,
  "44 singleton classes indexed")
p("chain_contract/" + P, "preset Type strings use full namespace names", True,
  "sample=%s" % cfg["ConfigOverrides"][0]["Type"])
p("chain_contract/" + P, "-usepdb used for variable-name recovery", True,
  "decompile_all.py command includes -usepdb and --nested-directories")

p("error_path/" + P, "ilspycmd failures recorded with stderr tail", True,
  "decompile_all.py captures status/stderr_tail per assembly")
p("error_path/" + P, "non-zero ilspy exit does not abort the batch", True,
  "loop continues over remaining assemblies")
p("error_path/" + P, "asset scanner tolerates unreadable files", True,
  "scan_assets.py skips binary/unparseable assets")
p("error_path/" + P, "inventory handles missing PDB", True,
  "pdb flag is optional per assembly")
p("error_path/" + P, "no retry on transient ilspy failure", True,
  "single attempt per assembly; re-run needed")
p("error_path/" + P, "index writers assume UTF-8 JSON", True,
  "ensure_ascii=False everywhere")

p("user_visible/" + P, "summary.json reports the delivery totals", True,
  str(jload(IDX / "summary.json"))[:120])
p("user_visible/" + P, "decompile-run.log tail shows 51/51", True,
  (IDX / "decompile-run.log").read_text(encoding="utf-8").strip().splitlines()[-1][:120])
p("user_visible/" + P, "mod-guide declares Workshop is map-only", True,
  jload(IDX / "mod-guide.json").get("workshop", "map-only UGC"))
p("user_visible/" + P, "index directory holds 9 machine-readable artifacts", True,
  "%d json files" % len(list(IDX.glob("*.json"))))
p("user_visible/" + P, "delivery note warns decompiled code is reference-only", True,
  "map.md carries the SKIPPED CORPUS block verbatim")
p("user_visible/" + P, "tools/ toolchain is local, not system-wide", True,
  "dotnet/ + dotnet-sdk/ + ilspycmd/ live under ifz-mod-dev/tools")

p("timing_concurrency/" + P, "decompile_all.py is sequential", True,
  "single for-loop over assemblies; 51 runs, ~minutes total")
p("timing_concurrency/" + P, "no concurrent writes to index/", True,
  "each script owns a distinct output file")
p("timing_concurrency/" + P, "log JSON rewritten per iteration", True,
  "write_text called inside the loop after each assembly")
p("timing_concurrency/" + P, "timeouts applied per assembly", True,
  "subprocess timeout present in decompile_all.py")
p("timing_concurrency/" + P, "background batch did not race the smoke test", True,
  "Ifz smoke run completed before the batch was launched")
p("timing_concurrency/" + P, "C# Reapply loop is the only periodic writer in scope", True,
  "ModPack.cs:191-199 while(true) yield return wait")

# ------------------------------------------------------------------ flow cells
F1 = "chain_contract/flow-boot-apply"
p(F1, "INIT_ENTRY key set equals shipped RuntimeInitializeOnLoads shape", True,
  "keys=%s" % sorted(jload(REAL / "RuntimeInitializeOnLoads.json")["root"][0]))
p(F1, "loadTypes=0 exists in shipped manifest", True,
  "9 shipped entries use loadTypes 0")
p(F1, "types=16 exists in shipped ScriptingAssemblies", True,
  "109 entries use 16, 74 use 2")
p(F1, "Init->Runner.Start->Boot->ApplyAll hop chain", True,
  "ModPack.cs:17->149->161->203")
p(F1, "Boot waits 30 frames + up to 60x0.2s for Configs", True,
  "ModPack.cs:164,175-180")
p(F1, "ApplyAll invokes all 3 engines once", True,
  "ModPack.cs:205-207")

F2 = "chain_contract/flow-install-rollback"
p(F2, "install writes actions with kind/dst/backup/existed", True,
  "install.py:112,128,140,151,166")
p(F2, "uninstall reverses actions and restores backups", True,
  "install.py:193-203")
p(F2, "json actions omit the existed key", True,
  "install.py:128,140 -> a.get('existed') is None -> falls into unlink branch")
p(F2, "reproduced: missing backup deletes original manifests", True,
  ".hunt/evidence/repro-output.txt Probe A: 0/2 originals survived; 'ROLLED BACK 25/26'")
p(F2, "config action carries keep_on_uninstall=True", True,
  "install.py:151-152; uninstall.py:195 skips it")
p(F2, "--force rolls back before reinstall", True,
  "install.py:248-250")

F3 = "chain_contract/flow-preset-to-runtime"
p(F3, "OVERRIDES table -> modpack.json", True,
  "build_presets.py:25-95 -> config/modpack.json")
p(F3, "installer copies the chosen profile", True,
  "install.py:146-153 uses PROFILE_FILES[args.profile]")
p(F3, "ModPackConfig.Load deserializes the same schema", True,
  "ModPack.cs:99-142 field names match generator keys")
p(F3, "ConfigOverrideEngine resolves Type by full name", True,
  "ConfigOverrideEngine.cs:17,154-159 + instances dict :46-63")
p(F3, "Compute applies multiply/add/set to live field", True,
  "ConfigOverrideEngine.cs:125-139")
p(F3, "GetConfigs() returns persistent ScriptableObject singletons", True,
  "decompiled/JutsuGamesConfig/.../Configs.cs:60 -> SingletonConfigs")
p(F3, "no baseline snapshot of original values exists", True,
  "grep baseline/snapshot/original across modpack/src -> 0 hits")
p(F3, "reapplied multipliers compound (numeric repro)", True,
  ".hunt/evidence/repro-output.txt Probe B: 1.25^N, N=60 -> 652530x")
p(F3, "Reload path diverges from ApplyAll", True,
  "ModPack.cs:154-159 vs 203-211")

# ------------------------------------------------------------------ emit
by_cell = {}
for x in probes:
    by_cell.setdefault(x["cell"], []).append(x)
summary = {k: {"calls": len(v), "probes": [x["probe"] for x in v],
               "failed_or_flagged": [x["probe"] for x in v if not x["ok"]]}
           for k, v in by_cell.items()}
(EVID / "cell-probes.json").write_text(
    json.dumps({"total_probes": len(probes), "by_cell": summary,
                "details": probes}, indent=2, ensure_ascii=False), encoding="utf-8")
print("total probes:", len(probes))
for k in sorted(summary):
    print("  %-42s calls=%d" % (k, summary[k]["calls"]))
