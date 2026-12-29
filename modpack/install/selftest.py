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


def biome_snapshot(data):
    return {str(p): sha(p) for p in (data / "StreamingAssets" / "Biomes").glob("*.json")}


def snapshot(data):
    files = biome_snapshot(data)
    for p in [data / "ScriptingAssemblies.json", data / "RuntimeInitializeOnLoads.json"]:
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


def biome_rollback_regressions(results):
    for profile, command, legacy in (("performance-first", "--force", True),
                                     ("complete", "--uninstall", True),
                                     ("performance-first", "--uninstall", False)):
        build_mock()
        p = installer.paths(MOCK)
        changed, removed, replaced, created, untouched = sorted(p["biomes"].glob("*.json"))[:5]
        original = untouched.read_bytes()
        # Two files were absent from the game when the overlay was installed.
        replaced.unlink()
        created.unlink()
        rc, _ = run_in_process("--profile", profile, "--legacy-biomes")
        receipt = installer.read_json(p["manifest"])
        actions = [a for a in receipt["actions"] if Path(a["dst"]).parent == p["biomes"]]
        label = ("legacy " if legacy else "hashed ") + profile + " " + command
        if legacy:
            for action in actions:
                action.pop("installed_sha256", None)
            installer.write_json(p["manifest"], receipt)
        else:
            results.append(check("overlay receipt fingerprints installed bytes",
                                 actions and all(a.get("installed_sha256") == sha(a["dst"]) for a in actions)))
        # Another preset's payload is not the one recorded for this installation.
        update = ((MOD / "data" / "Biomes" / changed.name).read_bytes()
                  if profile == "performance-first" else b'{"updated":true}')
        changed.write_bytes(update)
        removed.unlink()
        replaced.write_bytes(b'{"new":true}')
        # A future release might no longer ship the same templates. A fingerprint
        # must work independently; an old receipt uses its own profile, not the CLI.
        sources = MOD if legacy else MOCK.parent / "no-templates"
        with mock.patch.object(installer, "MOD", sources):
            rc2, _ = run_in_process(command)
        results.append(check(label + " restores or removes only untouched overlays",
                             rc == rc2 == 0 and untouched.read_bytes() == original and not created.exists()))
        results.append(check(label + " keeps updated, missing and newly supplied game files",
                             changed.read_bytes() == update and not removed.exists()
                             and replaced.is_file() and replaced.read_bytes() == b'{"new":true}'))
        if command == "--force":
            receipt = installer.read_json(p["manifest"])
            results.append(check("upgraded receipt releases all old biome paths",
                                 not any(Path(a["dst"]).parent == p["biomes"] for a in receipt["actions"])))

    data = build_mock()
    p = installer.paths(MOCK)
    rc, _ = run_in_process("--legacy-biomes")
    # If an old template disappears, restoring the backup is no longer safe.
    receipt = installer.read_json(p["manifest"])
    for action in receipt["actions"]:
        action.pop("installed_sha256", None)
    installer.write_json(p["manifest"], receipt)
    before = biome_snapshot(data)
    with mock.patch.object(installer, "MOD", MOCK.parent / "no-templates"):
        rc2, _ = run_in_process("--force")
    results.append(check("unknown legacy overlay contents are preserved",
                         rc == rc2 == 0 and biome_snapshot(data) == before))

    build_mock()
    rc, _ = run_in_process("--legacy-biomes")
    next((p["backup"] / "Biomes").glob("*.json")).unlink()
    before = tree_state()
    preview_rc, preview = run_in_process("--force", "--dry-run")
    results.append(check("force preview rejects incomplete backups without touching the installation",
                         preview_rc != 0 and "ABORTED" in preview and tree_state() == before))
    rc2, out = run_in_process("--force")
    results.append(check("missing original biome backup aborts upgrade before any changes",
                         rc == 0 and rc2 != 0 and "ABORTED" in out and tree_state() == before))

    for legacy in (True, False):
        build_mock()
        files = sorted(p["biomes"].glob("*.json"))
        edited, deleted, created, untouched = files[:4]
        original = untouched.read_bytes()
        created.unlink()
        rc, _ = run_in_process("--legacy-biomes")
        receipt = installer.read_json(p["manifest"])
        if legacy:
            for action in receipt["actions"]:
                action.pop("installed_sha256", None)
            installer.write_json(p["manifest"], receipt)
        edited.write_bytes(b'{"custom":true}')
        deleted.unlink()
        backups = [p["backup"] / "Biomes" / f.name for f in (edited, deleted)]
        saved = [sha(f) for f in backups]
        label = "legacy receipt" if legacy else "hashed receipt"
        for step, options in enumerate((("--legacy-biomes",), (), ("--legacy-biomes", "--profile", "performance-first"))):
            before = tree_state()
            plan = "biomes: restore={} remove={} keep=2 write={}".format(
                len(files) - 3 if step < 2 else 0, int(step < 2), len(files) - 2 if options else 0)
            dry_rc, dry = run_in_process("--force", "--dry-run", *options)
            preview_ok = dry_rc == 0 and tree_state() == before and plan in dry
            force_rc, output = run_in_process("--force", *options)
            claimed = {Path(a["dst"]) for a in installer.read_json(p["manifest"])["actions"]}
            results.append(check(label + " force #" + str(step + 1) + " honors preview and protected files",
                                 rc == force_rc == 0 and preview_ok and plan in output
                                 and not claimed.intersection({edited, deleted})
                                 and edited.read_bytes() == b'{"custom":true}' and not deleted.exists()
                                 and [sha(f) for f in backups] == saved and (created in claimed) == bool(options)
                                 and created.exists() == bool(options) and (untouched in claimed) == bool(options)))
        rc, _ = run_in_process("--uninstall")
        results.append(check(label + " leaves released paths untouched after repeated upgrades and uninstall",
                             rc == 0 and edited.read_bytes() == b'{"custom":true}' and not deleted.exists()
                             and not created.exists() and untouched.read_bytes() == original
                             and [sha(f) for f in backups] == saved))


def biome_integrity_regressions(results):
    p = installer.paths(MOCK)
    for legacy, damage in ((True, b'{"broken":'), (True, b'[]'), (False, b'{"edited":true}')):
        build_mock()
        dst = p["biomes"] / "alps_mountains.json"
        original = dst.read_bytes()
        rc, _ = run_in_process("--legacy-biomes")
        receipt = installer.read_json(p["manifest"])
        if legacy:
            for action in receipt["actions"]:
                action.pop("installed_sha256", None)
                action.pop("original_sha256", None)
                action.pop("added", None)
            installer.write_json(p["manifest"], receipt)
        bak = p["backup"] / "Biomes" / dst.name
        bak.write_bytes(damage)
        before = tree_state()
        refused = all("ABORTED" in run_in_process(*opts)[1] and before == tree_state()
                      for opts in [("--force", "--dry-run"), ("--force",), ("--uninstall",)])
        rejected = run_in_process("--verify")[0] == 2 and before == tree_state()
        bak.write_bytes(original)
        results.append(check("biome recovery rejects damaged backup and accepts repaired original: " + repr(damage),
                             rc == 0 and refused and rejected and run_in_process("--force")[0] == 0
                             and dst.read_bytes() == original and run_in_process("--verify")[0] == 0))


def updated_game_regressions(results):
    p = installer.paths(MOCK)
    for legacy in (True, False):
        for replaced in (True, False):
            build_mock()
            # Harmony belonged to another component before this installation.
            sa = installer.read_json(p["scripting"])
            sa["names"].append("0Harmony.dll")
            sa["types"].append(16)
            installer.write_json(p["scripting"], sa)
            rio = installer.read_json(p["init"])
            rc, _ = run_in_process()
            receipt = installer.read_json(p["manifest"])
            if legacy:
                for action in receipt["actions"]:
                    action.pop("installed_sha256", None)
                    action.pop("added", None)
                installer.write_json(p["manifest"], receipt)
            # A full update removes the injection. An incremental edit keeps it
            # but moves the installed entries away from the ends of their lists.
            for key, expected in (("scripting", sa), ("init", rio)):
                current = installer.read_json(p[key]) if not replaced else expected
                for doc in ([expected] if replaced else [current, expected]):
                    doc["extra"] = "keep"
                    if key == "scripting":
                        doc["names"].append("New.dll")
                        doc["types"].append(32)
                    else:
                        doc["root"].append({"assemblyName": "New", "methodName": "Start"})
                installer.write_json(p[key], current, compact=False)
            before = tree_state()
            preview, _ = run_in_process("--force", "--dry-run")
            unchanged = before == tree_state()
            force, _ = run_in_process("--force")
            verified, _ = run_in_process("--verify")
            after = installer.read_json(p["scripting"])
            hooks = installer.read_json(p["init"])["root"]
            remove, _ = run_in_process("--uninstall")
            results.append(check(f"update preserves later entries and shared Harmony: legacy={legacy}, replaced={replaced}",
                                 rc == preview == force == verified == remove == 0 and unchanged
                                 and after["names"].count("IFZ.ModPack.dll") == 1 and "New.dll" in after["names"]
                                 and installer.INIT_ENTRY in hooks and rio["root"][-1] in hooks
                                 and installer.read_json(p["scripting"]) == sa and installer.read_json(p["init"]) == rio))

    for kind in ("duplicate", "type", "initializer", "backup mismatch"):
        build_mock()
        run_in_process()
        target = p["init"] if kind == "initializer" else p["scripting"]
        if kind == "backup mismatch":
            target = p["backup"] / target.name
        current = installer.read_json(target)
        if kind == "initializer":
            current["root"][-1]["methodName"] = "Different"
        elif kind == "type":
            current["types"][-1] = 32
        else:
            current["names"].append("IFZ.ModPack.dll")
            current["types"].append(16)
        installer.write_json(target, current)
        before = tree_state()
        results.append(check("ambiguous startup list rejected before any change: " + kind,
                             all("ABORTED" in run_in_process(*opts)[1] and before == tree_state()
                                 for opts in [("--force", "--dry-run"), ("--force",), ("--uninstall",)])))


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
                run_in_process("--force" if force else "--sync-config", "--legacy-biomes")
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


def receipt_regressions(results):
    build_mock()
    p = installer.paths(MOCK)
    rc, _ = run_in_process()
    record = installer.read_json(p["manifest"])
    action = next(a for a in record["actions"] if a["kind"] == "copy" and not a["existed"])
    del action["existed"]
    installer.write_json(p["manifest"], record)
    before = tree_state()
    results.append(check("missing ownership flag cannot authorize removal or reinstall",
                         rc == 0 and all(run_in_process(*args)[0] != 0 and tree_state() == before
                                         for args in [("--verify",), ("--force",), ("--uninstall",)])))
    for first, second in [((), ("--bepinex",)), (("--bepinex",), ())]:
        build_mock()
        p["bepinex_core"].parent.mkdir(parents=True)
        p["bepinex_core"].write_bytes(b"framework")
        p["doorstop"][0].write_bytes(b"doorstop")
        with mock.patch.object(installer, "build_bepinex_adapter", return_value=b"MZ test adapter"):
            rc, _ = run_in_process(*first)
            before = tree_state()
            switch, _ = run_in_process(*second, "--force")
            results.append(check("second loader must not take ownership of shared files: " + str(second),
                                 rc == 0 and switch != 0 and before == tree_state()))
            if first:
                manifest = installer.read_json(p["plugins_manifest"])
                manifest["actions"] = None
                installer.write_json(p["plugins_manifest"], manifest)
                results.append(check("BepInEx verify rejects broken rollback receipt",
                                     run_in_process(*first, "--verify")[0] == 2))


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
    native_biomes = {p: digest for p, digest in before.items() if Path(p).parent.name == "Biomes"}
    results.append(check("complete preserves all native biomes",
                         bool(native_biomes) and native_biomes == biome_snapshot(data)))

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

    for profile, factor in (("complete", 0.85), ("performance-first", 0.70)):
        data = build_mock()
        sample = next((data / "StreamingAssets" / "Biomes").glob("*.json"))
        a = installer.read_json(sample)
        rc, _ = run("--profile", profile, "--legacy-biomes")
        b = installer.read_json(sample)
        results.append(check(profile + " scales biome density only on request", rc == 0 and
                             abs(b["treesDensity"] - round(a["treesDensity"] * factor, 6)) < 1e-9))
        rc, _ = run("--profile", profile, "--force")
        receipt = installer.read_json(MOCK / "IFZ.ModPack" / "install-manifest.json")
        results.append(check(profile + " upgrade restores original biomes and relinquishes ownership",
                             rc == 0 and native_biomes == biome_snapshot(data) and
                             not any(Path(act["dst"]).parent.name == "Biomes" for act in receipt["actions"])))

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

    biome_rollback_regressions(results)
    biome_integrity_regressions(results)
    updated_game_regressions(results)
    failure_regressions(results)
    receipt_regressions(results)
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
