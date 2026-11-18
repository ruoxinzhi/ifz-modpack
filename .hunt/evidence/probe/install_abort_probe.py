"""Stage-4 probe: inject a mid-install write failure on a SYNTHETIC game tree.

Never touches the real game directory. Everything written lives under .hunt/evidence/probe/_tree.
"""
import argparse, json, shutil, sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[3]          # ifz-mod-dev
sys.path.insert(0, str(ROOT / "modpack" / "install"))
import install as inst                               # noqa: E402

TREE = Path(__file__).resolve().parent / "_tree" / "Infection Free Zone"
DATA = TREE / "Infection Free Zone_Data"
PRISTINE = ROOT / "modpack" / "install" / "_pristine"
BIOMES_SRC = ROOT / "modpack" / "data" / "_source" / "Biomes"


def build_tree():
    if TREE.parent.exists():
        shutil.rmtree(TREE.parent)
    (DATA / "Managed").mkdir(parents=True)
    (DATA / "StreamingAssets" / "Biomes").mkdir(parents=True)
    for name in ("ScriptingAssemblies.json", "RuntimeInitializeOnLoads.json"):
        shutil.copy2(PRISTINE / name, DATA / name)
    for src in (ROOT / "modpack" / "data" / "Biomes").glob("*.json"):
        original = BIOMES_SRC / src.name
        if original.exists():
            shutil.copy2(original, DATA / "StreamingAssets" / "Biomes" / src.name)


def args(**kw):
    base = dict(game=TREE, bepinex=False, force=False, dry_run=False,
                profile="complete", sync_config=False, uninstall=False, verify=False)
    base.update(kw)
    return argparse.Namespace(**base)


def main():
    build_tree()
    real_copy = shutil.copy2
    counter = {"n": 0}

    def failing_copy(src, dst, *a, **k):
        counter["n"] += 1
        if counter["n"] == 4:
            raise OSError("simulated disk full at write #4")
        return real_copy(src, dst, *a, **k)

    inst.shutil.copy2 = failing_copy
    try:
        inst.install(args())
        result = "install returned normally (failure injection did not fire)"
    except Exception as e:
        result = "%s: %s" % (type(e).__name__, e)
    finally:
        inst.shutil.copy2 = real_copy

    paths = inst.paths(TREE)
    manifest_exists = paths["manifest"].exists()
    dll_copied = (DATA / "Managed" / "IFZ.ModPack.dll").exists()
    sa_text = (DATA / "ScriptingAssemblies.json").read_text(encoding="utf-8-sig")
    sa_injected = "IFZ.ModPack.dll" in sa_text
    try:
        inst.uninstall(args(uninstall=True))
        rollback = "uninstall returned normally"
    except SystemExit as e:
        rollback = "SystemExit: " + str(e)
    except Exception as e:
        rollback = type(e).__name__ + ": " + str(e)

    print("PROBE install.abort_reason     =", result)
    print("PROBE install.copy_calls       =", counter["n"])
    print("PROBE install.manifest_written =", manifest_exists)
    print("PROBE install.dll_copied       =", dll_copied)
    print("PROBE install.sa_json_injected =", sa_injected)
    print("PROBE uninstall.result         =", rollback)
    half_installed = (not manifest_exists) and (dll_copied or sa_injected)
    unrecoverable = "no installation manifest" in rollback
    print("PROBE-PASS half-install + no rollback path" if half_installed and unrecoverable
          else "PROBE-FAIL half-install + no rollback path",
          "| half_installed=%s unrecoverable=%s" % (half_installed, unrecoverable))
    return 0 if half_installed and unrecoverable else 1

if __name__ == "__main__":
    raise SystemExit(main())
