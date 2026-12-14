"""End-to-end installer test against an isolated temporary synthetic game tree.

Never touches the real game directory. Verifies install -> verify -> uninstall restores
every byte of every modified file.
"""
import hashlib
import io
import json
import shutil
import subprocess
import sys
import tempfile
from contextlib import redirect_stdout
from pathlib import Path
from unittest import mock

import install as installer

MOD = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(MOD / "tools"))
from verification_inputs import candidate_snapshot

INSTALL = Path(__file__).resolve().parent / "install.py"
DATA_NAME = "Infection Free Zone_Data"
MOCK = None  # 仅在 main() 的 TemporaryDirectory 内赋值。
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
    proc = subprocess.run([sys.executable, "-B", str(INSTALL), "--game", str(MOCK), *args],
                          capture_output=True, text=True, encoding="utf-8", errors="replace")
    return proc.returncode, (proc.stdout or "") + (proc.stderr or "")


def check(label, condition, detail=""):
    print(("PASS  " if condition else "FAIL  ") + label + ("" if not detail else " | " + detail))
    return bool(condition)


def tree_state():
    return {str(path.relative_to(MOCK)): sha(path) if path.is_file() else None
            for path in MOCK.rglob("*")}


def run_in_process(*args):
    output = io.StringIO()
    with mock.patch.object(sys, "argv", [str(INSTALL), "--game", str(MOCK), *args]):
        with redirect_stdout(output):
            try:
                return installer.main(), output.getvalue()
            except SystemExit as exc:
                return exc.code, output.getvalue() + str(exc)


def failure_regressions(results):
    data = build_mock()
    rc, _ = run("--profile", "complete")
    results.append(check("force failure fixture installed", rc == 0))
    before = tree_state()
    missing = MOCK.parent / "missing-build.dll"
    with mock.patch.object(installer, "DLLS", [installer.DLLS[0], missing]):
        rc, out = run_in_process("--force")
    results.append(check("force missing DLL rejected before uninstall", rc != 0 and "missing build output" in out))
    results.append(check("force missing DLL preserves complete install", tree_state() == before))
    with mock.patch.dict(installer.PROFILE_FILES, {"complete": missing}):
        rc, out = run_in_process("--force")
    results.append(check("force missing profile preserves complete install",
                         rc != 0 and "missing profile" in out and tree_state() == before))

    real_copy = shutil.copy2
    for force in (False, True):
        data = build_mock()
        if force:
            rc, _ = run()
        else:
            (data / "Managed" / "0Harmony.dll").write_bytes(b"existing assembly")
        before = tree_state()
        saw_partial = []

        def fail_mid_copy(src, dst, *args, **kwargs):
            dst = Path(dst)
            if dst.parent == data / "StreamingAssets" / "Biomes":
                saw_partial.append("IFZ.ModPack.dll" in installer.read_json(data / "ScriptingAssemblies.json")["names"])
                dst.write_bytes(b"partial overlay")
                raise OSError("injected install copy failure")
            return real_copy(src, dst, *args, **kwargs)

        failed = False
        with mock.patch.object(installer.shutil, "copy2", side_effect=fail_mid_copy):
            try:
                run_in_process("--force" if force else "--sync-config")
            except OSError as exc:
                failed = "injected" in str(exc)
        label = "force reinstall" if force else "fresh install"
        results.append(check(label + " failure injected after boot JSON edits", failed and saw_partial == [True]))
        results.append(check(label + " failure restores exact target and backup tree", tree_state() == before))

    data = build_mock()
    locked = data / "Managed" / "0Harmony.dll"
    locked.write_bytes(b"existing locked assembly")
    before = tree_state()
    real_write_bytes = Path.write_bytes

    def fail_locked_copy(src, dst, *args, **kwargs):
        if Path(dst) == locked:
            raise PermissionError("injected locked assembly")
        return real_copy(src, dst, *args, **kwargs)

    def reject_locked_write(path, content):
        if path == locked:
            raise PermissionError("rollback must not write unchanged locked assembly")
        return real_write_bytes(path, content)

    failed = False
    with mock.patch.object(installer.shutil, "copy2", side_effect=fail_locked_copy):
        with mock.patch.object(Path, "write_bytes", reject_locked_write):
            try:
                run_in_process()
            except PermissionError as exc:
                failed = "injected locked" in str(exc)
    results.append(check("locked unchanged target does not interrupt rollback",
                         failed and tree_state() == before))

    for mode in ("base64", "base64-missing-backup", "json", "backup-json"):
        data = build_mock()
        rc, _ = run()
        p = installer.paths(MOCK)
        manifest = installer.read_json(p["manifest"])
        first_json = next(action for action in manifest["actions"] if action["kind"] == "json")
        if mode.startswith("base64"):
            first_json["original_b64"] = "%%%not-base64%%%"
            if mode == "base64-missing-backup":
                Path(first_json["backup"]).unlink()
        elif mode == "json":
            first_json["original_b64"] = "bm90IGpzb24="
            Path(first_json["backup"]).unlink()
        else:
            Path(first_json["backup"]).write_bytes(b"not json")
        installer.write_json(p["manifest"], manifest)
        before = tree_state()
        rc, out = run("--uninstall")
        results.append(check("invalid " + mode + " aborts uninstall before any target change",
                             rc != 0 and "ABORTED" in out and tree_state() == before))
        writes = []
        real_write_bytes = Path.write_bytes

        def record_write(path, content):
            writes.append(path)
            return real_write_bytes(path, content)

        with mock.patch.object(Path, "write_bytes", record_write):
            rc, out = run_in_process("--force")
        results.append(check("invalid " + mode + " rejects force without any write",
                             rc != 0 and "ABORTED" in out and not writes and tree_state() == before))

    for keep_backup in (False, True):
        data = build_mock()
        pristine = manifest_hashes(data)
        rc, _ = run()
        p = installer.paths(MOCK)
        p["manifest"].unlink()
        if not keep_backup:
            shutil.rmtree(p["backup"])
        expected = pristine if keep_backup else manifest_hashes(data)
        rc, _ = run("--force")
        manifest = installer.read_json(p["manifest"])
        json_actions = [action for action in manifest["actions"] if action["kind"] == "json"]
        recorded = {Path(action["dst"]).name: hashlib.sha256(
            installer.base64.b64decode(action["original_b64"], validate=True)).hexdigest()
                    for action in json_actions}
        label = "with retained backups" if keep_backup else "without backups"
        results.append(check("missing manifest records both existing boot entries " + label,
                             rc == 0 and len(json_actions) == 2 and recorded == expected))
        rc, _ = run("--uninstall")
        results.append(check("recorded boot originals restored " + label,
                             rc == 0 and manifest_hashes(data) == expected))

    data = build_mock()
    pristine = manifest_hashes(data)
    rc, _ = run()
    p = installer.paths(MOCK)
    icon = p["mod_dir"] / "assets" / "solar-term.png"
    backup = p["backup"] / "assets" / icon.name
    icon.parent.mkdir(parents=True, exist_ok=True)
    backup.parent.mkdir(parents=True, exist_ok=True)
    icon.write_bytes(b"customized icon")
    backup.write_bytes(b"pre-install icon")
    previous = installer.read_json(p["manifest"])
    previous["actions"].append({"kind": "copy", "dst": str(icon), "backup": str(backup), "existed": True})
    installer.write_json(p["manifest"], previous)
    rc_force, _ = run("--force")
    results.append(check("upgrade keeps the legacy HUD file and its original backup intact",
                         rc_force == 0 and icon.is_file() and icon.read_bytes() == b"customized icon"
                         and backup.is_file() and backup.read_bytes() == b"pre-install icon"))
    json_actions = [action for action in installer.read_json(p["manifest"])["actions"] if action["kind"] == "json"]
    rc_uninstall, _ = run("--uninstall")
    results.append(check("explicit uninstall honors the legacy HUD backup after upgrade",
                         rc_uninstall == 0 and icon.is_file() and icon.read_bytes() == b"pre-install icon"))
    results.append(check("force reinstall keeps both JSON actions and original bytes",
                         rc == rc_force == rc_uninstall == 0 and len(json_actions) == 2
                         and manifest_hashes(data) == pristine))

    data = build_mock()
    p = installer.paths(MOCK)
    p["bepinex_core"].parent.mkdir(parents=True)
    p["bepinex_core"].write_bytes(b"framework")
    p["doorstop"][0].write_bytes(b"doorstop")
    for installed in (False, True):
        if installed:
            with mock.patch.object(installer, "build_bepinex_adapter", return_value=b"MZ test adapter"):
                rc, _ = run_in_process("--bepinex")
            results.append(check("BepInEx failure fixture installed", rc == 0))
        before = tree_state()
        real_write = installer.write_json

        def fail_manifest(path, value, *args, **kwargs):
            if path == p["plugins_manifest"]:
                path.write_bytes(b"partial manifest")
                raise OSError("injected manifest failure")
            return real_write(path, value, *args, **kwargs)

        failed = False
        with mock.patch.object(installer, "write_json", side_effect=fail_manifest), \
                mock.patch.object(installer, "build_bepinex_adapter", return_value=b"MZ test adapter"):
            try:
                run_in_process("--bepinex", "--force")
            except OSError as exc:
                failed = "injected" in str(exc)
        results.append(check("BepInEx manifest failure rolls back " + ("existing" if installed else "fresh") + " install",
                             failed and tree_state() == before))


def run_selftests():
    candidate_before = candidate_snapshot(MOD.parent)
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
    results.append(check("native HUD requires no installed graphics or icon setting",
                         not (MOCK / "IFZ.ModPack" / "assets").exists()
                         and "IconPng" not in installer.read_json(MOCK / "IFZ.ModPack" / "modpack.json")["Hud"]))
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

    failure_regressions(results)
    candidate = candidate_snapshot(MOD.parent)
    stable = candidate_before == candidate and candidate.get("plugin_sha256") is not None
    results.append(check("installer verification inputs stayed unchanged", stable))
    report = {"passed": sum(results), "total": len(results), "all_passed": all(results),
              "candidate": candidate, "inputs_stable": stable}
    (MOD / "install" / "selftest-report.json").write_text(
        json.dumps(report, indent=2), encoding="utf-8")
    print("\nSELFTEST:", "PASS" if all(results) else "FAIL",
          report["passed"], "/", report["total"])
    return 0 if all(results) else 1


def main():
    global MOCK
    with tempfile.TemporaryDirectory(prefix="ifz-install-selftest-") as temporary:
        MOCK = Path(temporary) / "Infection Free Zone"
        return run_selftests()


if __name__ == "__main__":
    sys.exit(main())
