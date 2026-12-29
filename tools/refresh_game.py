"""Sync the development tree to the installed game after a game update.

What it does, in order (each step prints what it touched):
  1. finds the game (--game, %IFZ_GAME%, or the usual Steam libraries) and reads its build
  2. keeps the previous reference set: binaries/managed -> binaries/managed-<old build>
     and decompiled -> decompiled-<old build> (renamed, never deleted)
  3. copies the game's Managed/*.dll (+ .pdb) into binaries/managed and stamps GAME_VERSION.txt
  4. regenerates index/assemblies.json, the decompiled corpus and the API index
     (tools/inventory.py, tools/decompile_all.py, tools/build_api_index.py)
  5. prints the API diff old -> new for the game assemblies and runs the compatibility gate

Usage:
  python tools/refresh_game.py                  # everything
  python tools/refresh_game.py --no-decompile   # skip the slow ILSpy step
  python tools/refresh_game.py --dry-run        # show the plan only
"""
import argparse
import os
import re
import shutil
import subprocess
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
MANAGED = ROOT / "binaries" / "managed"
DEC = ROOT / "decompiled"
DATA = "Infection Free Zone_Data"
CANDIDATES = [
    Path(r"D:\SteamLibrary\steamapps\common\Infection Free Zone"),
    Path(r"C:\Program Files (x86)\Steam\steamapps\common\Infection Free Zone"),
    Path(r"E:\SteamLibrary\steamapps\common\Infection Free Zone"),
    Path(r"D:\games\Infection Free Zone"),
]


def find_game(arg):
    if arg:
        return Path(arg)
    env = os.environ.get("IFZ_GAME", "").strip().strip('"')
    if env:
        return Path(env)
    for c in CANDIDATES:
        if (c / DATA / "Managed" / "Ifz.dll").exists():
            return c
    raise SystemExit("game not found - pass --game <folder> or set IFZ_GAME")


def game_build(game):
    ggm = game / DATA / "globalgamemanagers"
    if not ggm.exists():
        return "unknown"
    m = re.search(rb"\d+\.\d+\.\d+\.\d+ \d+ [A-Z]+|\d+\.\d+\.\d+\.\d+", ggm.read_bytes())
    return m.group(0).decode() if m else "unknown"


def stamp_of(managed):
    s = managed / "GAME_VERSION.txt"
    return s.read_text(encoding="utf-8").strip() if s.exists() else "previous"


def slug(version):
    return re.sub(r"[^0-9A-Za-z.]+", "_", version).strip("_") or "previous"


def run(cmd):
    print("  $", " ".join(str(c) for c in cmd), flush=True)
    return subprocess.run([str(c) for c in cmd], cwd=str(ROOT)).returncode


def main(argv=None):
    ap = argparse.ArgumentParser(description="sync binaries/decompiled/index with the installed game")
    ap.add_argument("--game")
    ap.add_argument("--no-decompile", action="store_true")
    ap.add_argument("--dry-run", action="store_true")
    args = ap.parse_args(argv)

    game = find_game(args.game)
    src = game / DATA / "Managed"
    if not (src / "Ifz.dll").is_file():
        raise SystemExit("incomplete game installation: missing " + str(src / "Ifz.dll"))
    new = game_build(game)
    if new == "unknown":
        raise SystemExit("cannot identify the installed game build; references unchanged")
    old = stamp_of(MANAGED) if MANAGED.exists() else "none"
    print("game:", game)
    print("build: %s -> %s" % (old, new))
    if old == new:
        print("binaries/managed already matches this build; re-copying anyway")

    # Switching back and forth between supported builds may have already used
    # this archive name. Never overlay a different build on a live directory.
    suffix = slug(old)
    for sequence in range(1, 10000):
        label = suffix if sequence == 1 else f"{suffix}-{sequence}"
        keep_managed = ROOT / "binaries" / ("managed-" + label)
        keep_dec = ROOT / ("decompiled-" + label)
        if not keep_managed.exists() and not keep_dec.exists():
            break
    else:
        raise SystemExit("no free reference archive name; references unchanged")
    dlls = sorted(p for p in src.iterdir() if p.suffix.lower() in (".dll", ".pdb"))
    # our own files must never become "game references"
    dlls = [p for p in dlls if p.name not in ("IFZ.ModPack.dll", "0Harmony.dll")]
    print("plan:")
    if MANAGED.exists() and old != new:
        print("  keep  binaries/managed -> %s" % keep_managed.relative_to(ROOT))
    print("  copy  %d files from %s" % (len(dlls), src))
    if not args.no_decompile:
        if DEC.exists() and old != new:
            print("  keep  decompiled -> %s" % keep_dec.relative_to(ROOT))
        print("  run   inventory / decompile_all / build_api_index")
    print("  run   compat_check (diff + gate)")
    if args.dry_run:
        return 0

    if MANAGED.exists() and old != new:
        MANAGED.rename(keep_managed)
    MANAGED.mkdir(parents=True, exist_ok=True)
    for p in dlls:
        shutil.copy2(p, MANAGED / p.name)
    (MANAGED / "GAME_VERSION.txt").write_text(new, encoding="utf-8")
    print("copied %d files, stamped %s" % (len(dlls), new))

    py = sys.executable
    rc = run([py, ROOT / "tools" / "inventory.py"])
    if not args.no_decompile:
        if DEC.exists() and old != new:
            DEC.rename(keep_dec)
        rc |= run([py, ROOT / "tools" / "decompile_all.py"])
        rc |= run([py, ROOT / "tools" / "build_api_index.py"])

    checker = ROOT / "modpack" / "tools" / "compat_check.py"
    if keep_managed.exists():
        print("\nAPI diff %s -> %s:" % (old, new))
        run([py, checker, "--diff", keep_managed, MANAGED])
    print("\ncompatibility gate:")
    gate = run([py, checker])
    if gate != 0:
        print("\nThe game changed something the mod uses. Fix the listed members, then run\n"
              "  python modpack/tools/compat_check.py --update-baseline\n"
              "to record the reviewed build as the new baseline.")
    return 1 if (rc or gate) else 0


if __name__ == "__main__":
    sys.exit(main())
