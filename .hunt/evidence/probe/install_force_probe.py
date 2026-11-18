"""Stage-4 probe: delete the manifest, --force reinstall, then uninstall.

Synthetic tree only. Answers skeptic-install claim 2 (NEEDS_REPRO).
"""
import argparse, json, shutil, sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[3]
sys.path.insert(0, str(ROOT / "modpack" / "install"))
import install as inst  # noqa: E402

TREE = Path(__file__).resolve().parent / "_tree2" / "Infection Free Zone"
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


def a(**kw):
    base = dict(game=TREE, bepinex=False, force=False, dry_run=False,
                profile="complete", sync_config=False, uninstall=False, verify=False)
    base.update(kw)
    return argparse.Namespace(**base)


def main():
    build_tree()
    p = inst.paths(TREE)
    # 1. a normal, complete install
    inst.install(a())
    sa_before = (DATA / "ScriptingAssemblies.json").read_text(encoding="utf-8-sig")
    first = json.loads(p["manifest"].read_text(encoding="utf-8"))
    kinds1 = sorted(set(str(x.get("dst", "")).split("\\")[-1] for x in first["actions"]))
    print("PROBE first_manifest.actions      =", len(first["actions"]))
    print("PROBE first_manifest.sa_recorded  =",
          any("ScriptingAssemblies.json" in str(x.get("dst", "")) for x in first["actions"]))

    # 2. manifest disappears (user deletes it / a mid-install abort never wrote it)
    p["manifest"].unlink()

    # 3. --force reinstall (main() would roll back first, but with no manifest there is
    #    nothing to roll back, so install() runs straight through)
    inst.install(a(force=True))
    second = json.loads(p["manifest"].read_text(encoding="utf-8"))
    sa_recorded = any("ScriptingAssemblies.json" in str(x.get("dst", "")) for x in second["actions"])
    rio_recorded = any("RuntimeInitializeOnLoads.json" in str(x.get("dst", "")) for x in second["actions"])
    print("PROBE second_manifest.actions     =", len(second["actions"]))
    print("PROBE second_manifest.sa_recorded =", sa_recorded)
    print("PROBE second_manifest.rio_recorded=", rio_recorded)

    # 4. uninstall and check whether the two boot manifests were restored
    sa_injected = (DATA / "ScriptingAssemblies.json").read_text(encoding="utf-8-sig")
    try:
        inst.uninstall(a(uninstall=True))
        rollback = "returned normally"
    except SystemExit as e:
        rollback = "SystemExit: " + str(e)
    sa_after = (DATA / "ScriptingAssemblies.json").read_text(encoding="utf-8-sig")
    restored = sa_after == (PRISTINE / "ScriptingAssemblies.json").read_text(encoding="utf-8-sig")
    print("PROBE uninstall.result            =", rollback)
    print("PROBE sa.still_injected_after     =", "IFZ.ModPack.dll" in sa_after)
    print("PROBE sa.byte_restored            =", restored)

    broken = (not sa_recorded or not rio_recorded) and ("IFZ.ModPack.dll" in sa_after)
    print(("PROBE-PASS" if broken else "PROBE-FAIL"),
          "force-reinstall leaves boot manifests unrecorded and unrestored",
          "| sa_recorded=%s rio_recorded=%s restored=%s" % (sa_recorded, rio_recorded, restored))
    return 0 if broken else 1


if __name__ == "__main__":
    raise SystemExit(main())
