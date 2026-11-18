"""Stage 4 probes, re-run after the Stage 8 fixes.

Probe A: uninstall() with a missing backup -> are the game's original JSON manifests preserved?
Probe B: real C# runtime replay (stubbed Unity host) -> do relative multipliers stay constant?
Probe C: Harmony 'object' patch vs a value-type return (informational, was dismissed).
Probe D: biome overlay coverage -> are all shipped biomes with density fields covered?

Pre-fix output is preserved in repro-output-pre-fix.txt.
"""
import json
import pathlib
import shutil
import subprocess
import sys
import tempfile

ROOT = pathlib.Path(__file__).resolve().parents[2]
EVID = ROOT / ".hunt" / "evidence"
INSTALL = ROOT / "modpack" / "install" / "install.py"
REGRESSION = ROOT / "modpack" / "tests" / "run_regression.py"
REAL = pathlib.Path(r"D:\games\Infection Free Zone\Infection Free Zone_Data")
out = []


def say(s):
    print(s, flush=True)
    out.append(str(s))


def make_tree(base):
    data = base / "Infection Free Zone_Data"
    (data / "Managed").mkdir(parents=True, exist_ok=True)
    (data / "StreamingAssets" / "Biomes").mkdir(parents=True, exist_ok=True)
    shutil.copy2(REAL / "ScriptingAssemblies.json", data / "ScriptingAssemblies.json")
    shutil.copy2(REAL / "RuntimeInitializeOnLoads.json", data / "RuntimeInitializeOnLoads.json")
    for i in range(3):
        (data / "StreamingAssets" / "Biomes" / ("probe_biome_%d.json" % i)).write_text(
            json.dumps({"treesDensity": 1.0}), encoding="utf-8")
    return data


def run(*args):
    return subprocess.run([sys.executable, str(INSTALL), *args],
                          capture_output=True, text=True, encoding="utf-8", errors="replace")


# ---------------- Probe A ----------------
say("=== PROBE A: uninstall with missing JSON backups (post-fix) ===")
tmp = pathlib.Path(tempfile.mkdtemp(prefix="ifz-audit-"))
try:
    data = make_tree(tmp)
    sa, rio = data / "ScriptingAssemblies.json", data / "RuntimeInitializeOnLoads.json"
    before = {"sa": sa.read_bytes(), "rio": rio.read_bytes()}
    r = run("--game", str(tmp), "--profile", "complete")
    say("install exit=%s" % r.returncode)
    say("install stdout tail: " + " | ".join(r.stdout.strip().splitlines()[-3:]))
    assert r.returncode == 0, "install failed: " + r.stderr

    bak = tmp / "IFZ.ModPack" / "backup"
    removed = []
    for name in ("ScriptingAssemblies.json", "RuntimeInitializeOnLoads.json"):
        f = bak / name
        if f.exists():
            f.unlink()
            removed.append(name)
    say("deleted backups: " + ", ".join(removed))

    r2 = run("--game", str(tmp), "--uninstall")
    say("uninstall exit=%s" % r2.returncode)
    say("uninstall stdout: " + " | ".join(r2.stdout.strip().splitlines()))
    say("AFTER uninstall -> ScriptingAssemblies.json exists = %s" % sa.exists())
    say("AFTER uninstall -> RuntimeInitializeOnLoads.json exists = %s" % rio.exists())
    intact = sum(1 for k, f in (("sa", sa), ("rio", rio))
                 if f.exists() and f.read_bytes() == before[k])
    say("original manifests byte-identical and present: %d/2" % intact)
    say("RESULT: " + ("no divergence - embedded originals restored byte-for-byte"
                      if intact == 2 else "BUG REPRODUCED - original game manifests were deleted"))
finally:
    shutil.rmtree(tmp, ignore_errors=True)

# ---------------- Probe B ----------------
say("")
say("=== PROBE B: relative multiply replay against the real C# engine (post-fix) ===")
cfg = json.loads((ROOT / "modpack" / "config" / "modpack.json").read_text(encoding="utf-8"))
mults = [o for o in cfg["ConfigOverrides"] if (o.get("Mode") or "multiply") == "multiply" and o.get("Enabled")]
f = mults[0]["Factor"]
say("enabled multiply rules: %d (e.g. %s=%s)" % (
    len(mults), mults[0]["Type"].split(".")[-1] + "." + mults[0]["Field"], f))
say("running stubbed .NET 8 host compiled from modpack/src/*.cs ...")
h = subprocess.run([sys.executable, str(REGRESSION), "--harness-only"],
                   cwd=str(ROOT), capture_output=True, text=True, encoding="utf-8", errors="replace")
replays = [l for l in h.stdout.splitlines() if l.startswith("REPLAY after")]
for l in replays:
    say("  " + l)
harness_ok = h.returncode == 0 and "HARNESS: PASS" in h.stdout
values = [l.split(": ")[-1] for l in replays]
say("harness exit=%s, HARNESS PASS=%s, expected 125.00 at every N" % (h.returncode, harness_ok))
if h.returncode != 0:
    say("harness stderr: " + h.stderr[-800:])
say("RESULT: " + ("no divergence - baseline snapshot keeps every re-apply at 125.00"
                  if harness_ok and len(values) == 5 and all(v == "125.00" for v in values)
                  else "BUG REPRODUCED - re-apply still compounds"))

# ---------------- Probe C ----------------
say("")
say("=== PROBE C: object-kind Harmony patch vs value-type return ===")
rules = cfg.get("HarmonyPatches", [])
say("patch rules: %d" % len(rules))
for r in rules:
    say("  kind=%-9s %s.%s" % (r.get("Kind"), r.get("Type"), r.get("Method")))
hits = list((ROOT / "decompiled").rglob("FoodConsumingData.cs"))
for h in hits[:2]:
    txt = h.read_text(encoding="utf-8", errors="replace")
    decl = [l.strip() for l in txt.splitlines() if "class FoodConsumingData" in l or "struct FoodConsumingData" in l]
    say("FoodConsumingData declaration in %s: %s" % (h.relative_to(ROOT).as_posix(), decl[:1]))

# ---------------- Probe D ----------------
say("")
say("=== PROBE D: biome overlay coverage (post-fix) ===")
real = {p.name for p in (REAL / "StreamingAssets" / "Biomes").glob("*.json")}
manifest = json.loads((ROOT / "modpack" / "data" / "manifest.json").read_text(encoding="utf-8"))
for label in ("Biomes", "Biomes-aggressive"):
    ov = {p.name for p in (ROOT / "modpack" / "data" / label).glob("*.json")}
    say("  %-18s overlay=%3d real=%3d intersection=%3d overlay-only=%3d" % (
        label, len(ov), len(real), len(ov & real), len(ov - real)))
    if ov - real:
        say("    overlay-only sample: " + ", ".join(sorted(ov - real)[:5]))
say("  manifest skipped=%s parse_repairs=%d mediterranean_north_america=%s" % (
    manifest["skipped"], len(manifest["parse_repairs"]["balanced"]),
    (ROOT / "modpack" / "data" / "Biomes" / "mediterranean_north_america.json").exists()))

(EVID / "repro-output.txt").write_text("\n".join(out) + "\n", encoding="utf-8")
