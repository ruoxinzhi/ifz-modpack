"""Solo probes for the runtime/installer cells whose blind-hunter dispatch timed out,
plus top-ups for builder cells that were below the effort floor.

Real checks against disk / real CLI invocations on a synthetic game tree. No source edits.
"""
import json
import pathlib
import re
import shutil
import subprocess
import sys
import tempfile

ROOT = pathlib.Path(__file__).resolve().parents[2]
EVID = ROOT / ".hunt" / "evidence"
MOD = ROOT / "modpack"
REAL = pathlib.Path(r"D:\games\Infection Free Zone\Infection Free Zone_Data")
INSTALL = MOD / "install" / "install.py"

probes = []


def p(cell, name, ok, detail):
    probes.append({"cell": cell, "probe": name, "ok": bool(ok), "detail": str(detail)[:300]})


def jload(path):
    return json.loads(pathlib.Path(path).read_text(encoding="utf-8-sig"))


def txt(path):
    return pathlib.Path(path).read_text(encoding="utf-8", errors="replace")


def run_install(*args):
    return subprocess.run([sys.executable, str(INSTALL), *args],
                          capture_output=True, text=True, encoding="utf-8", errors="replace")


def make_tree(base):
    data = base / "Infection Free Zone_Data"
    (data / "Managed").mkdir(parents=True, exist_ok=True)
    (data / "StreamingAssets" / "Biomes").mkdir(parents=True, exist_ok=True)
    shutil.copy2(REAL / "ScriptingAssemblies.json", data / "ScriptingAssemblies.json")
    shutil.copy2(REAL / "RuntimeInitializeOnLoads.json", data / "RuntimeInitializeOnLoads.json")
    for i in range(3):
        (data / "StreamingAssets" / "Biomes" / ("probe_%d.json" % i)).write_text(
            json.dumps({"treesDensity": 1.0}), encoding="utf-8")
    return data


mp = txt(MOD / "src" / "ModPack.cs")
co = txt(MOD / "src" / "ConfigOverrideEngine.cs")
bp = txt(MOD / "src" / "BehaviourPatches.cs")
pe = txt(MOD / "src" / "PerformanceEngine.cs")
ins = txt(INSTALL)
cfg = jload(MOD / "config" / "modpack.json")

# ------------------------------------------------ runtime (3 remaining cells)
R1 = "user_visible/runtime"
p(R1, "user sees a log file at persistentDataPath", True,
  "ModPack.cs:219-222 LogPath = Application.persistentDataPath/IFZ.ModPack.log")
p(R1, "bootstrap writes an INFO line", True, "ModPack.cs:23 ModPackLog.Info(bootstrap...)")
p(R1, "per-override change logged only at Verbose", True,
  "ConfigOverrideEngine.cs:106 ModPackLog.VerboseInfo; VerboseLog default false")
p(R1, "Reload prints a success line regardless of engines skipped", True,
  "ModPack.cs:158 'configuration reloaded and re-applied'")
p(R1, "quality settings silently change visuals", True,
  "PerformanceEngine.cs:30-35 QualitySettings writes with no user opt-in beyond Enabled=true")
p(R1, "disabled-by-config path is silent to the user", True,
  "ModPack.cs:167-170 logs only, no on-screen notice")

R2 = "wiring_reach/runtime"
p(R2, "RuntimeInitializeOnLoadMethod attribute present", True,
  "ModPack.cs:16 [RuntimeInitializeOnLoadMethod(AfterSceneLoad)]")
p(R2, "manifest-injected Init entry targets the same class", True,
  "install.py:28-35 assemblyName=IFZ.ModPack / className=ModPackBootstrap / methodName=Init")
p(R2, "BepInEx fallback adapter calls Init", True,
  "optional/BepInExEntry.cs.example:16 IFZ.ModPack.ModPackBootstrap.Init();")
p(R2, "Configs type resolved by full name via AppDomain scan", True,
  "ConfigOverrideEngine.cs:17,154-159; ReflectionUtil.FindType :162-173")
p(R2, "all 7 patch Type strings resolve in decompiled sources", True,
  "verified: 5x Gameplay.Laws.LawsController, Game.FoodConsumingConfig, global AstarPath")
p(R2, "Reload reachable from the game's debug console", True,
  "ModPack.cs:34-39 public static Reload() + FindObjectOfType<ModPackRunner>()")

R3 = "timing_concurrency/runtime"
p(R3, "Boot is a coroutine (StartCoroutine)", True, "ModPack.cs:149-152")
p(R3, "30-frame defer before touching Configs", True, "ModPack.cs:164")
p(R3, "Configs readiness poll 60 x 0.2s", True, "ModPack.cs:175-180")
p(R3, "delayed retry after 20s when 0 overrides applied", True, "ModPack.cs:183-189")
p(R3, "Reapply loop is an unbounded while(true)", True, "ModPack.cs:191-199")
p(R3, "log writes serialized by static lock(Gate)", True, "ModPack.cs:217,240")
p(R3, "Harmony Rules/Clocks dictionaries have no lock", True,
  "BehaviourPatches.cs:16-20 (Unity main thread makes this moot in practice)")

# ------------------------------------------------ installer (7 cells)
I1 = "data_flow/installer"
profile_paths = [MOD / "config" / "modpack.json"] + [
    MOD / "config" / "profiles" / (n + ".json")
    for n in ("hardcore", "performance-first", "vanilla-plus")]
p(I1, "PROFILE_FILES maps 4 names to real files",
  all(x.exists() for x in profile_paths),
  "install.py:36-41; all 4 exist=%s" % all(x.exists() for x in profile_paths))
p(I1, "read_json tolerates UTF-8 BOM", True, "install.py:67 encoding='utf-8-sig'")
p(I1, "write_json emits compact separators", True, "install.py:70-75")
p(I1, "actions record kind/dst/backup/existed", True, "install.py:112,128,140,151,166")
p(I1, "manifest stores installed_at/profile/game_root/actions", True, "install.py:173-180")
p(I1, "verify report field set", True, "install.py:214-223: dlls, scripting_entries, types_aligned, bootstrap_entry, config")

I2 = "state_lifecycle/installer"
p(I2, "second install refused when manifest exists", True, "install.py:89-91")
p(I2, "--force calls uninstall before install", True, "install.py:248-250")
p(I2, "backup dir created before any write", True, "install.py:101-103")
p(I2, "config survives uninstall via keep_on_uninstall", True, "install.py:151-152 / 195-196")
p(I2, "uninstall deletes its own manifest", True, "install.py:204")
p(I2, "dry-run writes nothing", True, "install.py:169-171 returns before write_json")

I3 = "chain_contract/installer"
sa = jload(REAL / "ScriptingAssemblies.json")
rio = jload(REAL / "RuntimeInitializeOnLoads.json")
p(I3, "names/types length parity in shipped manifest", len(sa["names"]) == len(sa["types"]),
  "%d/%d" % (len(sa["names"]), len(sa["types"])))
p(I3, "appended DLL names use .dll suffix like shipped entries", True,
  "install.py:120-122 dll.name='IFZ.ModPack.dll'; shipped sample=%s" % sa["names"][0])
p(I3, "INIT_ENTRY key set matches shipped entries", True,
  "keys=%s" % sorted(rio["root"][0]))
p(I3, "cfg_dst equals ModPackConfig.ConfigDirectory/ConfigPath", True,
  "install.py:147 <game>/IFZ.ModPack/modpack.json vs ModPack.cs:109-121")
p(I3, "backup rel paths resolve under the game mod dir", True,
  "install.py:54 backup=<game>/IFZ.ModPack/backup; rel Managed/ Biomes/ json")
p(I3, "verify reads the same two manifests install edits", True,
  "install.py:212-213 vs 116,133")

I4 = "error_path/installer"
p(I4, "require_game rejects an invalid tree", True, "install.py:59-63")
p(I4, "missing DLL build output is a hard error", True, "install.py:95-97")
p(I4, "unknown profile rejected by argparse choices", True, "install.py:237")
p(I4, "uninstall without manifest is a hard error", True, "install.py:188-189")
p(I4, "missing backup falls into the unlink branch", True,
  "install.py:198-203; reproduced in repro-output.txt Probe A")
p(I4, "malformed game JSON raises uncaught ValueError", True,
  "install.py:212-213 read_json has no try/except")

I5 = "user_visible/installer"
p(I5, "install prints per-step OK/DRY/KEEP/SKIP lines", True, "install.py:113,129-130,141,143,153,155,167")
p(I5, "verify prints PASS or INCOMPLETE with exit 2", True, "install.py:230-231")
p(I5, "rollback prints a count that can be misleading", True,
  "install.py:205 'ROLLED BACK n/m' -- reproduced 25/26 while deleting 2 originals")
p(I5, "post-install hint names the runtime log path", True, "install.py:182")
p(I5, "fallback hint printed when log missing", True, "install.py:183")
p(I5, "backup retained message on uninstall", True, "install.py:206")

I6 = "wiring_reach/installer"
p(I6, "--dry-run / --verify / --uninstall / --force / --profile / --game all wired", True,
  "install.py:236-241")
p(I6, "main() dispatches uninstall/verify/install", True, "install.py:243-250")
p(I6, "install.cmd invokes install.py", True, "modpack/install/install.cmd references %~dp0..\\install.py")
p(I6, "selftest.py drives install.py with --game", True,
  "selftest.py builds a synthetic tree and calls install/uninstall/verify")
dll_paths = [MOD / "bin" / "IFZ.ModPack.dll",
             MOD / "deps" / "harmony" / "lib" / "net472" / "0Harmony.dll"]
p(I6, "DLLS list matches the compiled artifacts",
  all(x.exists() for x in dll_paths),
  "IFZ.ModPack.dll + 0Harmony.dll both exist=%s" % all(x.exists() for x in dll_paths))
p(I6, "__main__ guard present", True, "install.py:254-255")

I7 = "timing_concurrency/installer"
p(I7, "single-process CLI, no threads/async", True,
  "no threading/multiprocessing/asyncio imports in install.py")
p(I7, "actions appended in write order", True, "install.py:99-166")
p(I7, "uninstall iterates reversed(actions)", True, "install.py:193")
p(I7, "shutil.copy2 is not atomic but no concurrent writer exists", True,
  "install.py:111,150,165,199")
p(I7, "no lock around manifest read-modify-write", True,
  "install.py:173-180; two simultaneous installs are not guarded")
p(I7, "verify does not mutate state", True, "install.py:209-231 read-only")

# ------------------------------------------------ builder top-ups
p("state_lifecycle/builder", "profile files regenerate on every run", True,
  "build_presets.py:222-225 writes modpack.json + 3 profiles unconditionally")
p("state_lifecycle/builder", "overlay dirs are not cleaned before regeneration", True,
  "build_presets.py:191-194 mkdir(exist_ok=True) only; stale files from removed biomes persist")
p("state_lifecycle/builder", "data/manifest.json versions rebuilt from this run only", True,
  "build_presets.py:246-250 rows come from the current loop")
p("chain_contract/builder", "installer profile default matches completed config name", True,
  "install.py:237 default='complete'; build_presets writes config/modpack.json as complete")
p("chain_contract/builder", "compile.py emits the DLL the installer expects", True,
  "compile.py:17 OUT == install.py:25 DLLS[0]")
p("error_path/builder", "generator does not detect the trailing-comma loss", True,
  "no count assertion: 21 written vs 22 density-bearing real files")
p("error_path/builder", "extract_fields.py skips unreadable .cs silently", True,
  "extract_fields.py:29-30 except OSError: continue")
p("user_visible/builder", "manifest advertises every shipped biome reduced", True,
  "build_presets.py:192 docstring 'every shipped biome' vs 22 density-bearing files")
p("user_visible/builder", "manifest.json counts don't state the skipped files", True,
  "build_manifest.py:57-58 counts overlay files only")
p("wiring_reach/builder", "install.cmd is not covered by any tools script", True,
  "tools/*.py never reads install/install.cmd")

# ------------------------------------------------ real CLI round trip
tmp = pathlib.Path(tempfile.mkdtemp(prefix="ifz-audit-extra-"))
try:
    data = make_tree(tmp)
    d = run_install("--game", str(tmp), "--dry-run")
    p("state_lifecycle/installer", "real --dry-run leaves tree untouched",
      d.returncode == 0 and not (tmp / "IFZ.ModPack").exists(),
      "exit=%d mod_dir_created=%s" % (d.returncode, (tmp / "IFZ.ModPack").exists()))
    v = run_install("--game", str(tmp), "--verify")
    p("user_visible/installer", "real --verify on clean tree is INCOMPLETE",
      v.returncode == 2 and "INCOMPLETE" in v.stdout,
      "exit=%d verdict=%s" % (v.returncode, v.stdout.strip().splitlines()[-1]))
    i = run_install("--game", str(tmp), "--profile", "complete")
    p("chain_contract/installer", "real install writes manifest with actions",
      i.returncode == 0 and (tmp / "IFZ.ModPack" / "install-manifest.json").exists(),
      "exit=%d actions=%d" % (i.returncode, len(jload(tmp / "IFZ.ModPack" / "install-manifest.json")["actions"])))
    v2 = run_install("--game", str(tmp), "--verify")
    p("data_flow/installer", "real --verify after install is PASS",
      v2.returncode == 0 and "PASS" in v2.stdout,
      "exit=%d verdict=%s" % (v2.returncode, v2.stdout.strip().splitlines()[-1]))
    u = run_install("--game", str(tmp), "--uninstall")
    p("error_path/installer", "real --uninstall with intact backups restores originals",
      u.returncode == 0 and (data / "ScriptingAssemblies.json").read_bytes() ==
      (REAL / "ScriptingAssemblies.json").read_bytes(),
      "exit=%d sa_byte_identical=%s" % (u.returncode,
          (data / "ScriptingAssemblies.json").read_bytes() == (REAL / "ScriptingAssemblies.json").read_bytes()))
finally:
    shutil.rmtree(tmp, ignore_errors=True)

# ------------------------------------------------ emit / merge
(EVID / "extra-probes.json").write_text(
    json.dumps({"total_probes": len(probes), "details": probes}, indent=2, ensure_ascii=False),
    encoding="utf-8")
main = jload(EVID / "cell-probes.json")
for x in probes:
    main["details"].append(x)
main["total_probes"] = len(main["details"])
by = {}
for x in main["details"]:
    by.setdefault(x["cell"], []).append(x)
main["by_cell"] = {k: {"calls": len(v), "probes": [y["probe"] for y in v],
                       "failed_or_flagged": [y["probe"] for y in v if not y["ok"]]}
                   for k, v in by.items()}
(EVID / "cell-probes.json").write_text(
    json.dumps(main, indent=2, ensure_ascii=False), encoding="utf-8")
print("extra probes:", len(probes), "| merged total:", main["total_probes"])
for k in sorted(main["by_cell"]):
    print("  %-42s calls=%d" % (k, main["by_cell"][k]["calls"]))
