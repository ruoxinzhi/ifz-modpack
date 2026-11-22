"""IFZ.ModPack installer / rollback / verifier.

The script NEVER runs automatically. All products stay in the workspace until you run it.

  python modpack/install/install.py --dry-run
  python modpack/install/install.py --profile complete
  python modpack/install/install.py --verify
  python modpack/install/install.py --uninstall
  python modpack/install/install.py --force --sync-config   # update rules after a rebuild

Optional: --game "D:\\SteamLibrary\\steamapps\\common\\Infection Free Zone" --force
Without --game the installer uses %IFZ_GAME%, then the first Steam library that has the game.
"""
import argparse
import base64
import json
import os
import shutil
import sys
from datetime import datetime
from pathlib import Path

MOD = Path(__file__).resolve().parents[1]
PLUGIN = "IFZ.ModPack 1.2.2"
GAME_FOLDER = "Infection Free Zone"
# Where Steam usually puts the game; the first one that exists wins.
GAME_CANDIDATES = [
    Path(r"D:\SteamLibrary\steamapps\common") / GAME_FOLDER,
    Path(r"C:\Program Files (x86)\Steam\steamapps\common") / GAME_FOLDER,
    Path(r"E:\SteamLibrary\steamapps\common") / GAME_FOLDER,
    Path(r"D:\games") / GAME_FOLDER,
]


def detect_game():
    """%IFZ_GAME% first, then the usual Steam libraries; falls back to the first candidate."""
    env = os.environ.get("IFZ_GAME", "").strip().strip('"')
    if env:
        return Path(env)
    for candidate in GAME_CANDIDATES:
        if (candidate / DATA_DIR).is_dir():
            return candidate
    return GAME_CANDIDATES[0]


DEFAULT_GAME = None  # resolved lazily by detect_game(); kept for importers
DATA_DIR = "Infection Free Zone_Data"
MANIFEST = "install-manifest.json"

DLLS = [
    MOD / "bin" / "IFZ.ModPack.dll",
    MOD / "deps" / "harmony" / "lib" / "net472" / "0Harmony.dll",
]
INIT_ENTRY = {
    "assemblyName": "IFZ.ModPack",
    "nameSpace": "IFZ.ModPack",
    "className": "ModPackBootstrap",
    "methodName": "Init",
    "loadTypes": 0,
    "isUnityClass": False,
}
PROFILE_FILES = {
    "complete": MOD / "config" / "modpack.json",
    "hardcore": MOD / "config" / "profiles" / "hardcore.json",
    "performance-first": MOD / "config" / "profiles" / "performance-first.json",
    "vanilla-plus": MOD / "config" / "profiles" / "vanilla-plus.json",
}


def paths(game):
    data = game / DATA_DIR
    return {
        "game": game,
        "data": data,
        "managed": data / "Managed",
        "scripting": data / "ScriptingAssemblies.json",
        "init": data / "RuntimeInitializeOnLoads.json",
        "biomes": data / "StreamingAssets" / "Biomes",
        "mod_dir": game / "IFZ.ModPack",
        "backup": game / "IFZ.ModPack" / "backup",
        "manifest": game / "IFZ.ModPack" / MANIFEST,
        # BepInEx layout (industry-standard plugin loading)
        "bepinex_dir": game / "BepInEx",
        "bepinex_core": game / "BepInEx" / "BepInEx.dll",
        "doorstop": [game / "winhttp.dll", game / "version.dll"],
        "plugins": game / "BepInEx" / "plugins" / "IFZ.ModPack",
        "plugins_manifest": game / "BepInEx" / "plugins" / "IFZ.ModPack" / MANIFEST,
    }


def require_bepinex(p):
    """BepInEx framework must already be installed (one-time, by the user)."""
    absent = []
    if not p["bepinex_dir"].is_dir():
        absent.append(str(p["bepinex_dir"]))
    if not p["bepinex_core"].exists():
        absent.append(str(p["bepinex_core"]))
    if not any(d.exists() for d in p["doorstop"]):
        absent.append("winhttp.dll / version.dll (doorstop injector)")
    if absent:
        raise SystemExit(
            "BepInEx not detected in this game directory. Install BepInEx 5 (Unity Mono)\n"
            "first (https://docs.bepinex.dev/), then re-run with --bepinex.\n"
            "Missing:\n  " + "\n  ".join(absent))


def require_game(p):
    missing = [p["managed"], p["scripting"], p["init"], p["biomes"]]
    absent = [str(x) for x in missing if not x.exists()]
    if absent:
        raise SystemExit("invalid game directory, missing:\n  " + "\n  ".join(absent))


def read_json(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def write_json(path, obj, compact=True):
    if compact:
        text = json.dumps(obj, separators=(",", ":"), ensure_ascii=False)
    else:
        text = json.dumps(obj, indent=2, ensure_ascii=False)
    path.write_text(text, encoding="utf-8")


def backup(src, backup_root, rel, dry, actions):
    dst = backup_root / rel
    if not dry:
        dst.parent.mkdir(parents=True, exist_ok=True)
        shutil.copy2(src, dst)
    return str(dst)


def install(args):
    p = paths(args.game)
    require_game(p)
    if args.bepinex:
        install_bepinex(args, p)
        return
    if p["manifest"].exists() and not args.force and not args.dry_run:
        raise SystemExit("already installed. Use --force (rolls back first) or --uninstall.\n"
                         "manifest: " + str(p["manifest"]))
    if args.profile not in PROFILE_FILES:
        raise SystemExit("unknown profile: " + args.profile)

    for dll in DLLS:
        if not dll.exists():
            raise SystemExit("missing build output: " + str(dll))

    actions = []
    dry = args.dry_run
    if not dry:
        p["mod_dir"].mkdir(parents=True, exist_ok=True)
        p["backup"].mkdir(parents=True, exist_ok=True)

    # 1. plugin assemblies
    for dll in DLLS:
        dst = p["managed"] / dll.name
        existed = dst.exists()
        bak = backup(dst, p["backup"], "Managed/" + dll.name, dry, actions) if existed else None
        if not dry:
            shutil.copy2(dll, dst)
        actions.append({"kind": "copy", "dst": str(dst), "backup": bak, "existed": existed})
        print(("DRY  " if dry else "OK   ") + "assembly -> " + str(dst))

    # 2. ScriptingAssemblies.json
    sa = read_json(p["scripting"])
    names, types = sa["names"], sa["types"]
    sa_changed = False
    for dll in DLLS:
        if dll.name not in names:
            names.append(dll.name)
            types.append(16)  # user assembly, matches the shipped list
            sa_changed = True
    if sa_changed:
        # Keep the exact original bytes in the manifest as a second restoration source:
        # if the backup folder is cleaned by antivirus/a user, rollback still works. F-001.
        original = base64.b64encode(p["scripting"].read_bytes()).decode("ascii") if not dry else None
        bak = backup(p["scripting"], p["backup"], "ScriptingAssemblies.json", dry, actions)
        if not dry:
            write_json(p["scripting"], sa)
        # These two Unity manifests always pre-exist (require_game checked them).
        # Record that fact so uninstall can never mistake them for files we created.
        actions.append({"kind": "json", "dst": str(p["scripting"]), "backup": bak,
                        "existed": True, "original_b64": original})
    print(("DRY  " if dry else "OK   ") + "ScriptingAssemblies.json: +2 assemblies"
          + ("" if sa_changed else " (already present)"))

    # 3. RuntimeInitializeOnLoads.json
    rio = read_json(p["init"])
    root = rio["root"]
    if not any(e.get("assemblyName") == "IFZ.ModPack" for e in root):
        original = base64.b64encode(p["init"].read_bytes()).decode("ascii") if not dry else None
        bak = backup(p["init"], p["backup"], "RuntimeInitializeOnLoads.json", dry, actions)
        root.append(INIT_ENTRY)
        if not dry:
            write_json(p["init"], rio)
        actions.append({"kind": "json", "dst": str(p["init"]), "backup": bak,
                        "existed": True, "original_b64": original})
        print(("DRY  " if dry else "OK   ") + "RuntimeInitializeOnLoads.json + bootstrap entry")
    else:
        print("SKIP bootstrap entry already present")

    # 4. config file (never overwrite a user-edited config unless --sync-config is explicit)
    cfg_src = PROFILE_FILES[args.profile]
    cfg_dst = p["mod_dir"] / "modpack.json"
    if args.sync_config and cfg_dst.exists():
        if not dry:
            # Keep the old user config in the backup set, then install the rebuilt rules.
            bak = backup(cfg_dst, p["backup"], "modpack.json", dry, actions)
            shutil.copy2(cfg_src, cfg_dst)
            actions.append({"kind": "copy", "dst": str(cfg_dst), "backup": bak,
                            "existed": True, "keep_on_uninstall": True})
        print(("DRY  " if dry else "OK   ") + "config synced from profile "
              + args.profile + " -> " + str(cfg_dst))
    elif not cfg_dst.exists():
        if not dry:
            shutil.copy2(cfg_src, cfg_dst)
        actions.append({"kind": "copy", "dst": str(cfg_dst), "backup": None,
                        "existed": False, "keep_on_uninstall": True})
        print(("DRY  " if dry else "OK   ") + "config (" + args.profile + ") -> " + str(cfg_dst))
    else:
        print("KEEP existing config " + str(cfg_dst))

    # 5. StreamingAssets biome overlay
    overlay = MOD / "data" / ("Biomes-aggressive" if args.profile == "performance-first" else "Biomes")
    files = sorted(overlay.glob("*.json"))
    for src in files:
        dst = p["biomes"] / src.name
        existed = dst.exists()
        bak = backup(dst, p["backup"], "Biomes/" + src.name, dry, actions) if existed else None
        if not dry:
            shutil.copy2(src, dst)
        actions.append({"kind": "copy", "dst": str(dst), "backup": bak, "existed": existed})
    print(("DRY  " if dry else "OK   ") + "biome overlay: " + str(len(files)) + " files from " + overlay.name)

    # 6. HUD art. These are plain PNGs turned into Sprites at runtime by ModPackHud -
    # no game asset is replaced, so rollback is just a file delete.
    art_src = MOD / "assets"
    art_files = sorted(art_src.glob("*.png")) if art_src.exists() else []
    if art_files:
        art_dir = p["mod_dir"] / "assets"
        if not dry:
            art_dir.mkdir(parents=True, exist_ok=True)
        for src in art_files:
            dst = art_dir / src.name
            existed = dst.exists()
            bak = backup(dst, p["backup"], "assets/" + src.name, dry, actions) if existed else None
            if not dry:
                shutil.copy2(src, dst)
            actions.append({"kind": "copy", "dst": str(dst), "backup": bak, "existed": existed})
        print(("DRY  " if dry else "OK   ") + "HUD art: " + str(len(art_files)) + " png -> IFZ.ModPack/assets")

    if dry:
        print("\nDRY RUN COMPLETE - nothing was written.")
        return

    manifest = {
        "installed_at": datetime.now().isoformat(timespec="seconds"),
        "profile": args.profile,
        "game_root": str(p["game"]),
        "plugin": PLUGIN,
        "actions": actions,
    }
    write_json(p["manifest"], manifest, compact=False)
    print("\nINSTALLED. manifest: " + str(p["manifest"]))
    print("Start the game, then check %APPDATA%/../LocalLow/JutsuGames/Infection Free Zone/IFZ.ModPack.log")
    print("If the log is missing, the assembly was not loaded - see the delivery notes for the BepInEx fallback.")


def install_bepinex(args, p):
    require_bepinex(p)
    if p["plugins_manifest"].exists() and not args.force and not args.dry_run:
        raise SystemExit("already installed (BepInEx mode). Use --force or --uninstall.\n"
                         "manifest: " + str(p["plugins_manifest"]))
    if args.profile not in PROFILE_FILES:
        raise SystemExit("unknown profile: " + args.profile)
    for dll in DLLS:
        if not dll.exists():
            raise SystemExit("missing build output: " + str(dll))

    actions = []
    dry = args.dry_run
    if not dry:
        p["plugins"].mkdir(parents=True, exist_ok=True)

    # 1. plugin assemblies -> BepInEx/plugins/IFZ.ModPack/  (no Managed, no JSON edits)
    for dll in DLLS:
        dst = p["plugins"] / dll.name
        existed = dst.exists()
        bak = backup(dst, p["backup"], "plugins/" + dll.name, dry, actions) if existed else None
        if not dry:
            shutil.copy2(dll, dst)
        actions.append({"kind": "copy", "dst": str(dst), "backup": bak, "existed": existed})
        print(("DRY  " if dry else "OK   ") + "plugin -> " + str(dst))

    # 2. config + HUD art are NO LONGER copied here - they are embedded in the DLL and
    #    released at runtime by EmbeddedResources. Install = drop the two DLLs into plugins.
    print("SKIP config/art (embedded, auto-released on first run)")

    # Biome overlays are NOT handled here: they are loader-independent install.py payloads
    # and the game reads StreamingAssets/Biomes before our Init runs (timing-sensitive).
    # Use the user-assembly installer for the performance-first biome optimization, or copy
    # data/Biomes-aggressive manually. The complete profile does not need a biome overlay.
    print("SKIP biome overlay (use user-assembly install for performance-first biomes)")

    if dry:
        print("\nDRY RUN COMPLETE - nothing was written.")
        return

    manifest = {
        "installed_at": datetime.now().isoformat(timespec="seconds"),
        "profile": args.profile,
        "game_root": str(p["game"]),
        "loader": "bepinex",
        "plugin": PLUGIN,
        "actions": actions,
    }
    write_json(p["plugins_manifest"], manifest, compact=False)
    print("\nINSTALLED (BepInEx mode). manifest: " + str(p["plugins_manifest"]))
    print("Start the game - BepInEx auto-loads the plugin, no JSON/Managed edits needed.")
    print("Then check %APPDATA%/../LocalLow/JutsuGames/Infection Free Zone/IFZ.ModPack.log")


def verify_bepinex(args):
    p = paths(args.game)
    require_game(p)
    framework = p["bepinex_core"].exists() and any(d.exists() for d in p["doorstop"])
    report = {
        "game_root": str(p["game"]),
        "loader": "bepinex",
        "bepinex_framework": framework,
        "installed": p["plugins_manifest"].exists(),
        "dlls": {d.name: (p["plugins"] / d.name).exists() for d in DLLS},
        "config": (p["mod_dir"] / "modpack.json").exists(),
    }
    if report["installed"]:
        report["profile"] = read_json(p["plugins_manifest"]).get("profile")
    print(json.dumps(report, indent=2, ensure_ascii=False))
    # config is released at runtime from the DLL; its absence at install time is expected.
    ok = framework and report["installed"] and all(report["dlls"].values())
    print("VERIFY:", "PASS" if ok else "INCOMPLETE")
    return 0 if ok else 2


def uninstall_bepinex(args):
    p = paths(args.game)
    plugins = p["plugins"]
    runtime = p["mod_dir"]
    if not plugins.exists() and not runtime.exists():
        raise SystemExit("nothing to uninstall (BepInEx mode): "
                         + str(plugins) + " and " + str(runtime) + " are absent")
    if plugins.exists():
        shutil.rmtree(plugins)
        print("removed " + str(plugins))
    if runtime.exists():
        shutil.rmtree(runtime)
        print("removed " + str(runtime) + " (runtime-released config/art)")
    print("UNINSTALLED (BepInEx mode). BepInEx framework left intact.")


def uninstall(args):
    p = paths(args.game)
    manifest_path = p["plugins_manifest"] if args.bepinex else p["manifest"]
    if not manifest_path.exists():
        raise SystemExit("no installation manifest found at " + str(manifest_path))
    manifest = read_json(manifest_path)
    actions = manifest.get("actions", [])
    restorable = [a for a in actions if not a.get("keep_on_uninstall")]
    critical = {str(p["scripting"]).lower(), str(p["init"]).lower()}

    # Pre-flight: a rollback is all-or-nothing. If any backup is missing we must NOT
    # touch the game tree - in particular never unlink a pre-existing file just because
    # an old/corrupt manifest forgot its "existed" flag. F-001.
    problems = []
    for a in restorable:
        dst = str(a.get("dst", ""))
        bak = a.get("backup")
        if bak and Path(bak).exists():
            continue
        if a.get("original_b64"):
            continue  # exact original bytes are embedded in the manifest
        if not bak and not a.get("existed") and dst.lower() not in critical:
            continue  # a file the installer created - safe to remove
        problems.append(dst + " -> missing backup " + str(bak or "(none)")
                        + " and no embedded original")
    if problems:
        raise SystemExit(
            "rollback ABORTED - no file was changed, backup set is incomplete:\n  "
            + "\n  ".join(problems)
            + "\nRestore the files under " + str(p["backup"])
            + " and retry, or repair the game files manually."
            + "\nRefusing to delete originals (ScriptingAssemblies.json / "
            + "RuntimeInitializeOnLoads.json are required for the game to start).")

    restored = 0
    for a in reversed(restorable):
        dst = Path(a["dst"])
        bak = a.get("backup")
        if bak and Path(bak).exists():
            dst.parent.mkdir(parents=True, exist_ok=True)
            shutil.copy2(bak, dst)
            restored += 1
        elif a.get("original_b64"):
            dst.parent.mkdir(parents=True, exist_ok=True)
            dst.write_bytes(base64.b64decode(a["original_b64"]))
            restored += 1
        elif not a.get("existed"):
            # Only files the installer created (DLLs / overlays) may be removed, and
            # never the two Unity boot manifests.
            if str(dst).lower() in critical:
                raise SystemExit("rollback ABORTED - refusing to delete " + str(dst))
            if dst.exists():
                dst.unlink()
                restored += 1
        else:
            raise SystemExit("rollback ABORTED - pre-existing file has no backup: " + str(dst))
    manifest_path.unlink()
    kept = len(actions) - len(restorable)
    print("ROLLED BACK " + str(restored) + "/" + str(len(restorable)) + " changes"
          + (" (" + str(kept) + " kept by design)" if kept else "") + ".")
    print("Backup kept at " + str(p["backup"]) + " (user config kept on purpose).")


def verify(args):
    p = paths(args.game)
    require_game(p)
    sa = read_json(p["scripting"])
    rio = read_json(p["init"])
    report = {
        "game_root": str(p["game"]),
        "installed": p["manifest"].exists(),
        "dlls": {d.name: (p["managed"] / d.name).exists() for d in DLLS},
        "scripting_entries": [d.name in sa["names"] for d in DLLS],
        "scripting_types_aligned": len(sa["names"]) == len(sa["types"]),
        "bootstrap_entry": any(e.get("assemblyName") == "IFZ.ModPack" for e in rio["root"]),
        "config": (p["mod_dir"] / "modpack.json").exists(),
        "json_valid": True,
    }
    if report["installed"]:
        report["profile"] = read_json(p["manifest"]).get("profile")
        report["managed_changes"] = len(read_json(p["manifest"]).get("actions", []))
    print(json.dumps(report, indent=2, ensure_ascii=False))
    ok = (all(report["dlls"].values()) and all(report["scripting_entries"])
          and report["bootstrap_entry"] and report["config"] and report["scripting_types_aligned"])
    print("VERIFY:", "PASS" if ok else "INCOMPLETE")
    return 0 if ok else 2


def main():
    ap = argparse.ArgumentParser(description="IFZ.ModPack installer")
    ap.add_argument("--game", type=Path, default=None,
                    help="game folder (default: %%IFZ_GAME%% or the Steam library that has it)")
    ap.add_argument("--profile", default="complete", choices=sorted(PROFILE_FILES))
    ap.add_argument("--dry-run", action="store_true")
    ap.add_argument("--force", action="store_true")
    ap.add_argument("--sync-config", action="store_true",
                    help="replace IFZ.ModPack/modpack.json with the selected profile "
                         "(backs up the previous config first)")
    ap.add_argument("--uninstall", action="store_true")
    ap.add_argument("--verify", action="store_true")
    ap.add_argument("--bepinex", action="store_true",
                   help="load via BepInEx/plugins (industry standard): only copies the two "
                        "DLLs into BepInEx/plugins/IFZ.ModPack, no Managed/JSON edits")
    args = ap.parse_args()
    if args.game is None:
        args.game = detect_game()
        print("game folder:", args.game)
    if args.uninstall:
        if args.bepinex:
            uninstall_bepinex(args)
        else:
            uninstall(args)
        return 0
    elif args.verify:
        return verify_bepinex(args) if args.bepinex else verify(args)
    else:
        if not args.bepinex and args.force and not args.dry_run and paths(args.game)["manifest"].exists():
            uninstall(args)
        install(args)
    return 0


if __name__ == "__main__":
    sys.exit(main())
