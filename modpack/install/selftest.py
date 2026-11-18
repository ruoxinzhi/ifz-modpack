"""End-to-end installer test against a synthetic game tree inside the workspace.

Never touches the real game directory. Verifies install -> verify -> uninstall restores
every byte of every modified file.
"""
import hashlib
import json
import shutil
import subprocess
import sys
from pathlib import Path

MOD = Path(__file__).resolve().parents[1]
INSTALL = Path(__file__).resolve().parent / "install.py"
DATA_NAME = "Infection Free Zone_Data"
MOCK = Path(__file__).resolve().parent / "_selftest" / "Infection Free Zone"
# Pristine sources are captured in the workspace. Reading the real (now installed) game
# directory would test an already-injected manifest and an already-scaled biome overlay.
PRISTINE = Path(__file__).resolve().parent / "_pristine"
BIOMES_SRC = MOD / "data" / "_source" / "Biomes"


def sha(path):
    return hashlib.sha256(Path(path).read_bytes()).hexdigest()


def build_mock():
    if MOCK.exists():
        shutil.rmtree(MOCK)
    data = MOCK / DATA_NAME
    (data / "Managed").mkdir(parents=True)
    (data / "StreamingAssets" / "Biomes").mkdir(parents=True)
    for name in ("ScriptingAssemblies.json", "RuntimeInitializeOnLoads.json"):
        shutil.copy2(PRISTINE / name, data / name)
    overlay = MOD / "data" / "Biomes"
    for src in overlay.glob("*.json"):
        original = BIOMES_SRC / src.name
        if original.exists():
            shutil.copy2(original, data / "StreamingAssets" / "Biomes" / src.name)
    return data


def snapshot(data):
    files = {}
    for p in [data / "ScriptingAssemblies.json", data / "RuntimeInitializeOnLoads.json"]:
        files[str(p)] = sha(p)
    for p in sorted((data / "StreamingAssets" / "Biomes").glob("*.json")):
        files[str(p)] = sha(p)
    return files


def manifest_hashes(data):
    return {p.name: sha(p) for p in
            (data / "ScriptingAssemblies.json", data / "RuntimeInitializeOnLoads.json")}


def run(*args):
    proc = subprocess.run([sys.executable, str(INSTALL), "--game", str(MOCK), *args],
                          capture_output=True, text=True, encoding="utf-8", errors="replace")
    return proc.returncode, (proc.stdout or "") + (proc.stderr or "")


def check(label, condition, detail=""):
    print(("PASS  " if condition else "FAIL  ") + label + ("" if not detail else " | " + detail))
    return bool(condition)


def main():
    data = build_mock()
    before = snapshot(data)
    print("mock tree built:", len(before), "tracked files")
    results = []

    rc, out = run("--dry-run")
    results.append(check("dry-run exits 0", rc == 0))
    results.append(check("dry-run writes nothing",
                         not (MOCK / "IFZ.ModPack").exists() and
                         not (data / "Managed" / "IFZ.ModPack.dll").exists()))

    rc, out = run("--profile", "complete")
    results.append(check("install exits 0", rc == 0, out.strip().splitlines()[-1] if out.strip() else ""))
    results.append(check("both DLLs installed",
                         (data / "Managed" / "IFZ.ModPack.dll").exists() and
                         (data / "Managed" / "0Harmony.dll").exists()))
    sa = json.loads((data / "ScriptingAssemblies.json").read_text(encoding="utf-8-sig"))
    results.append(check("ScriptingAssemblies aligned",
                         len(sa["names"]) == len(sa["types"]) and
                         "IFZ.ModPack.dll" in sa["names"] and "0Harmony.dll" in sa["names"]))
    rio = json.loads((data / "RuntimeInitializeOnLoads.json").read_text(encoding="utf-8-sig"))
    results.append(check("bootstrap registered",
                         any(e.get("assemblyName") == "IFZ.ModPack" for e in rio["root"])))
    results.append(check("config written", (MOCK / "IFZ.ModPack" / "modpack.json").exists()))
    sample = next((data / "StreamingAssets" / "Biomes").glob("*.json"))
    original = BIOMES_SRC / sample.name
    a = json.loads(original.read_text(encoding="utf-8-sig"))
    b = json.loads(sample.read_text(encoding="utf-8-sig"))
    results.append(check("biome density scaled",
                         isinstance(a.get("treesDensity"), (int, float)) and
                         abs(b["treesDensity"] - round(a["treesDensity"] * 0.85, 6)) < 1e-9))

    rc, out = run("--verify")
    results.append(check("verify PASS", rc == 0 and "PASS" in out, [l for l in out.splitlines() if "VERIFY" in l][:1].__str__()))

    rc, out = run("--uninstall")
    results.append(check("uninstall exits 0", rc == 0))
    after = snapshot(data)
    results.append(check("every original file byte-identical", before == after,
                         "tracked=" + str(len(after))))
    results.append(check("DLLs removed",
                         not (data / "Managed" / "IFZ.ModPack.dll").exists() and
                         not (data / "Managed" / "0Harmony.dll").exists()))
    results.append(check("user config kept after rollback",
                         (MOCK / "IFZ.ModPack" / "modpack.json").exists()))
    results.append(check("manifest removed", not (MOCK / "IFZ.ModPack" / "install-manifest.json").exists()))

    # F-001 regression A: backups deleted -> embedded originals still restore byte-for-byte.
    data = build_mock()
    pristine = manifest_hashes(data)
    rc, out = run("--profile", "complete")
    results.append(check("F-001 install for missing-backup case", rc == 0))
    backup_dir = MOCK / "IFZ.ModPack" / "backup"
    for name in ("ScriptingAssemblies.json", "RuntimeInitializeOnLoads.json"):
        f = backup_dir / name
        if f.exists():
            f.unlink()
    rc, out = run("--uninstall")
    results.append(check("F-001 rollback succeeds without backup files",
                         rc == 0, out.strip().splitlines()[:1].__str__()))
    results.append(check("F-001 original manifests byte-identical 2/2",
                         manifest_hashes(data) == pristine))

    # F-001 regression B: legacy/corrupt manifest with NO backup and NO embedded original
    # must abort instead of deleting the game's boot manifests.
    data = build_mock()
    pristine = manifest_hashes(data)
    rc, out = run("--profile", "complete")
    results.append(check("F-001 install for legacy-manifest case", rc == 0))
    for name in ("ScriptingAssemblies.json", "RuntimeInitializeOnLoads.json"):
        f = backup_dir / name
        if f.exists():
            f.unlink()
    mf = MOCK / "IFZ.ModPack" / "install-manifest.json"
    legacy = json.loads(mf.read_text(encoding="utf-8"))
    for a in legacy["actions"]:
        a.pop("original_b64", None)
    mf.write_text(json.dumps(legacy), encoding="utf-8")
    rc, out = run("--uninstall")
    results.append(check("F-001 incomplete rollback aborts",
                         rc != 0 and "ABORTED" in out, out.strip().splitlines()[:1].__str__()))
    results.append(check("F-001 boot manifests still exist and parse",
                         all((data / n).exists() and
                             json.loads((data / n).read_text(encoding="utf-8-sig")) is not None
                             for n in ("ScriptingAssemblies.json", "RuntimeInitializeOnLoads.json"))))
    results.append(check("F-001 manifest preserved for retry", mf.exists()))

    report = {"passed": sum(results), "total": len(results), "all_passed": all(results)}
    (Path(__file__).resolve().parent / "selftest-report.json").write_text(
        json.dumps(report, indent=2), encoding="utf-8")
    print("\nSELFTEST:", "PASS" if all(results) else "FAIL",
          report["passed"], "/", report["total"])
    return 0 if all(results) else 1


if __name__ == "__main__":
    sys.exit(main())
