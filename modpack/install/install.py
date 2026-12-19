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
import re
import shutil
import subprocess
import sys
import tempfile
from contextlib import contextmanager
from datetime import datetime
from pathlib import Path

MOD = Path(__file__).resolve().parents[1]
_version = re.search(r'public const string Version = "([^"]+)"',
                     (MOD / "src" / "ModPack.cs").read_text(encoding="utf-8"))
if _version is None:
    raise SystemExit("missing ModPackInfo.Version in modpack/src/ModPack.cs")
PLUGIN = "IFZ.ModPack " + _version.group(1)
ADAPTER_NAME = "IFZ.ModPack.BepInEx.dll"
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
NATIVE_SOURCE = MOD / "native" / "win-x64"
NATIVE_FILES = [
    NATIVE_SOURCE / "datachannel.dll",
    NATIVE_SOURCE / "msvcp140.dll",
    NATIVE_SOURCE / "vcruntime140.dll",
    NATIVE_SOURCE / "vcruntime140_1.dll",
]
LICENSE_SOURCE = MOD / "licenses"
LICENSE_FILES = sorted(path for path in LICENSE_SOURCE.rglob("*") if path.is_file())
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
        "native": game / "IFZ.ModPack" / "native" / "win-x64",
        "licenses": game / "IFZ.ModPack" / "licenses",
        "scripting": data / "ScriptingAssemblies.json",
        "init": data / "RuntimeInitializeOnLoads.json",
        "biomes": data / "StreamingAssets" / "Biomes",
        "mod_dir": game / "IFZ.ModPack",
        "backup": game / "IFZ.ModPack" / "backup",
        "manifest": game / "IFZ.ModPack" / MANIFEST,
        # BepInEx layout (industry-standard plugin loading)
        "bepinex_dir": game / "BepInEx",
        "bepinex_core": game / "BepInEx" / "core" / "BepInEx.dll",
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


def validate_boot_json(path, content):
    value = json.loads(content)
    if path.name == "ScriptingAssemblies.json":
        if (not isinstance(value, dict) or not isinstance(value.get("names"), list)
                or not isinstance(value.get("types"), list)
                or len(value["names"]) != len(value["types"])):
            raise ValueError("invalid scripting assemblies: " + str(path))
    elif (not isinstance(value, dict) or not isinstance(value.get("root"), list)
          or not all(isinstance(entry, dict) for entry in value["root"])):
        raise ValueError("invalid runtime initializers: " + str(path))
    return value


def install_inputs(args, p):
    if args.profile not in PROFILE_FILES:
        raise SystemExit("unknown profile: " + args.profile)
    for dll in DLLS:
        if not dll.is_file():
            raise SystemExit("missing build output: " + str(dll))
        dll.read_bytes()
    for native in NATIVE_FILES:
        if not native.is_file():
            raise SystemExit("missing native build output: " + str(native))
        native.read_bytes()
    for notice in LICENSE_FILES:
        if not notice.is_file():
            raise SystemExit("missing third-party notice: " + str(notice))
        notice.read_bytes()
    cfg = PROFILE_FILES[args.profile]
    if not cfg.is_file():
        raise SystemExit("missing profile: " + str(cfg))
    read_json(cfg)
    if args.bepinex:
        return []
    for key in ("scripting", "init"):
        validate_boot_json(p[key], p[key].read_bytes())
    overlay = MOD / "data" / ("Biomes-aggressive" if args.profile == "performance-first" else "Biomes")
    if not overlay.is_dir():
        raise SystemExit("missing biome overlay: " + str(overlay))
    files = sorted(overlay.glob("*.json"))
    for src in files:
        read_json(src)
    return files


@contextmanager
def installation_transaction(targets, dry):
    if dry:
        yield
        return
    originals = {}
    created_dirs = set()
    for target in set(targets):
        originals[target] = (target.read_bytes(), target.stat()) if target.exists() else None
        parent = target.parent
        while not parent.exists():
            created_dirs.add(parent)
            parent = parent.parent
    try:
        yield
    except BaseException as failure:
        problems = []
        for target, original in reversed(list(originals.items())):
            try:
                if original is None:
                    if target.exists():
                        target.unlink()
                else:
                    content, stat = original
                    if not target.exists() or target.read_bytes() != content:
                        target.parent.mkdir(parents=True, exist_ok=True)
                        target.write_bytes(content)
                    current = target.stat()
                    if current.st_mode != stat.st_mode:
                        os.chmod(target, stat.st_mode)
                    if current.st_mtime_ns != stat.st_mtime_ns:
                        os.utime(target, ns=(stat.st_atime_ns, stat.st_mtime_ns))
            except OSError as exc:
                problems.append(str(target) + ": " + str(exc))
        for directory in sorted(created_dirs, key=lambda item: len(item.parts), reverse=True):
            try:
                if directory.exists():
                    directory.rmdir()
            except OSError as exc:
                problems.append(str(directory) + ": " + str(exc))
        if problems:
            raise RuntimeError("installation failed; rollback incomplete:\n  "
                               + "\n  ".join(problems)) from failure
        raise


def install(args):
    p = paths(args.game)
    require_game(p)
    if args.bepinex:
        require_bepinex(p)
    manifest_path = p["plugins_manifest"] if args.bepinex else p["manifest"]
    if manifest_path.exists() and not args.force and not args.dry_run:
        raise SystemExit("already installed. Use --force or --uninstall.\nmanifest: " + str(manifest_path))
    biomes = install_inputs(args, p)
    adapter = build_bepinex_adapter(p) if args.bepinex else None
    rollback = (prepare_uninstall(args) if args.force
                and not args.dry_run and manifest_path.exists() else None)
    retained = []
    targets = [manifest_path]
    for dll in DLLS:
        targets.extend([(p["plugins"] if args.bepinex else p["managed"]) / dll.name,
                        p["backup"] / ("plugins" if args.bepinex else "Managed") / dll.name])
    for native in NATIVE_FILES:
        targets.extend([p["native"] / native.name,
                        p["backup"] / "native" / "win-x64" / native.name])
    for notice in LICENSE_FILES:
        targets.append(p["licenses"] / notice.relative_to(LICENSE_SOURCE))
    if args.bepinex:
        targets.extend([p["plugins"] / ADAPTER_NAME,
                        p["backup"] / "plugins" / ADAPTER_NAME,
                        p["mod_dir"] / "modpack.json", p["backup"] / "modpack.json"])
    else:
        targets.extend([p["scripting"], p["init"], p["backup"] / p["scripting"].name,
                        p["backup"] / p["init"].name, p["mod_dir"] / "modpack.json",
                        p["backup"] / "modpack.json"])
        for src in biomes:
            targets.extend([p["biomes"] / src.name, p["backup"] / "Biomes" / src.name])
        if rollback is not None:
            # --force normally uninstalls first. Leave legacy artwork untouched during
            # upgrades and carry its original receipt forward for an explicit uninstall.
            retired_icon = (p["mod_dir"] / "assets" / "solar-term.png").absolute()
            restore = []
            for action, original in rollback[2]:
                if action.get("kind") == "copy" and Path(action["dst"]).absolute() == retired_icon:
                    retained.append(action)
                else:
                    restore.append((action, original))
            rollback = manifest_path, rollback[1], restore
    if rollback is not None:
        targets.extend(Path(a["dst"]) for a, _ in rollback[2])
    with installation_transaction(targets, args.dry_run):
        if rollback is not None:
            uninstall(args, rollback)
        if args.bepinex:
            install_bepinex(args, p, adapter)
        else:
            install_user_assemblies(args, p, biomes, retained)


def record_boot_json(path, backup_root, dry, actions, already_present):
    bak = backup_root / path.name
    if already_present and bak.is_file():
        original = bak.read_bytes()
        validate_boot_json(path, original)
    else:
        original = path.read_bytes()
        backup(path, backup_root, path.name, dry, actions)
    actions.append({"kind": "json", "dst": str(path), "backup": str(bak),
                    "existed": True, "original_b64": base64.b64encode(original).decode("ascii")})


def install_native_files(p, dry, actions):
    """Keep WebRTC binaries isolated; native DLLs must never enter ScriptingAssemblies."""
    if not dry:
        p["native"].mkdir(parents=True, exist_ok=True)
    for src in NATIVE_FILES:
        dst = p["native"] / src.name
        existed = dst.exists()
        bak = backup(dst, p["backup"], "native/win-x64/" + src.name, dry, actions) if existed else None
        if not dry:
            shutil.copy2(src, dst)
        actions.append({"kind": "copy", "dst": str(dst), "backup": bak, "existed": existed})
        print(("DRY  " if dry else "OK   ") + "native -> " + str(dst))


def install_license_files(p, dry):
    for src in LICENSE_FILES:
        dst = p["licenses"] / src.relative_to(LICENSE_SOURCE)
        if not dry:
            dst.parent.mkdir(parents=True, exist_ok=True)
            shutil.copy2(src, dst)
    print(("DRY  " if dry else "OK   ") + "third-party licenses -> " + str(p["licenses"]))


def install_user_assemblies(args, p, biomes, actions):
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
    already_present = any(dll.name in names for dll in DLLS)
    record_boot_json(p["scripting"], p["backup"], dry, actions, already_present)
    for dll in DLLS:
        if dll.name not in names:
            names.append(dll.name)
            types.append(16)  # user assembly, matches the shipped list
            sa_changed = True
    if sa_changed and not dry:
        write_json(p["scripting"], sa)
    print(("DRY  " if dry else "OK   ") + "ScriptingAssemblies.json: +2 assemblies"
          + ("" if sa_changed else " (already present)"))

    # 3. RuntimeInitializeOnLoads.json
    rio = read_json(p["init"])
    root = rio["root"]
    already_present = any(e.get("assemblyName") == "IFZ.ModPack" for e in root)
    record_boot_json(p["init"], p["backup"], dry, actions, already_present)
    if not already_present:
        root.append(INIT_ENTRY)
        if not dry:
            write_json(p["init"], rio)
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
    for src in biomes:
        dst = p["biomes"] / src.name
        existed = dst.exists()
        bak = backup(dst, p["backup"], "Biomes/" + src.name, dry, actions) if existed else None
        if not dry:
            shutil.copy2(src, dst)
        actions.append({"kind": "copy", "dst": str(dst), "backup": bak, "existed": existed})
    overlay_name = "Biomes-aggressive" if args.profile == "performance-first" else "Biomes"
    print(("DRY  " if dry else "OK   ") + "biome overlay: " + str(len(biomes)) + " files from " + overlay_name)
    install_native_files(p, dry, actions)
    install_license_files(p, dry)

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


def build_bepinex_adapter(p):
    """Compile against this game's installed framework without changing its files."""
    root = MOD.parent
    sdk = root / "tools" / "dotnet-sdk"
    compiler = next((sdk / "sdk").glob("*/Roslyn/bincore/csc.dll"), None)
    framework = MOD / "deps" / "ref472" / "build" / ".NETFramework" / "v4.7.2"
    source = MOD / "optional" / "BepInExEntry.cs"
    references = [framework / name for name in ("mscorlib.dll", "System.dll")]
    references += [p["bepinex_core"], DLLS[0],
                   p["managed"] / "UnityEngine.dll",
                   p["managed"] / "UnityEngine.CoreModule.dll"]
    missing = [str(path) for path in [sdk / "dotnet.exe", source] + references
               if not path.is_file()]
    if compiler is None or missing:
        raise SystemExit("cannot build BepInEx 5 bootstrap; missing compiler/references:\n  "
                         + "\n  ".join(missing or [str(sdk / "sdk")]))
    with tempfile.TemporaryDirectory(prefix="ifz-bepinex-build-") as directory:
        output = Path(directory) / ADAPTER_NAME
        command = [str(sdk / "dotnet.exe"), str(compiler), "/noconfig", "/nostdlib+",
                   "/target:library", "/langversion:7.3", "/optimize+", "/deterministic+",
                   "/nowarn:1701,1702", "/out:" + str(output)]
        command += ["/r:" + str(path) for path in references]
        command.append(str(source))
        result = subprocess.run(command, capture_output=True, text=True,
                                encoding="utf-8", errors="replace")
        if result.returncode or not output.is_file():
            raise SystemExit("BepInEx 5 (Unity Mono) bootstrap compilation failed; no game files changed.\n"
                             + ((result.stdout or "") + (result.stderr or ""))[-4000:])
        return output.read_bytes()


def install_bepinex(args, p, adapter):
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

    dst = p["plugins"] / ADAPTER_NAME
    existed = dst.exists()
    bak = backup(dst, p["backup"], "plugins/" + ADAPTER_NAME, dry, actions) if existed else None
    if not dry:
        dst.write_bytes(adapter)
    actions.append({"kind": "copy", "dst": str(dst), "backup": bak, "existed": existed})
    print(("DRY  " if dry else "OK   ") + "BepInEx bootstrap -> " + str(dst))

    config = p["mod_dir"] / "modpack.json"
    if not config.exists() or args.sync_config:
        existed = config.exists()
        bak = backup(config, p["backup"], "modpack.json", dry, actions) if existed else None
        if not dry:
            config.parent.mkdir(parents=True, exist_ok=True)
            shutil.copy2(PROFILE_FILES[args.profile], config)
        actions.append({"kind": "copy", "dst": str(config), "backup": bak,
                        "existed": existed, "keep_on_uninstall": True})
        print(("DRY  " if dry else "OK   ") + "config (" + args.profile + ") -> " + str(config))
    else:
        print("KEEP existing config " + str(config))

    # Biome overlays are NOT handled here: they are loader-independent install.py payloads
    # and the game reads StreamingAssets/Biomes before our Init runs (timing-sensitive).
    # Use the user-assembly installer for the performance-first biome optimization, or copy
    # data/Biomes-aggressive manually. The complete profile does not need a biome overlay.
    print("SKIP biome overlay (use user-assembly install for performance-first biomes)")
    install_native_files(p, dry, actions)
    install_license_files(p, dry)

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
        "native": {n.name: (p["native"] / n.name).is_file() for n in NATIVE_FILES},
        "licenses": {str(n.relative_to(LICENSE_SOURCE)): (p["licenses"] /
            n.relative_to(LICENSE_SOURCE)).is_file() for n in LICENSE_FILES},
        "bootstrap": (p["plugins"] / ADAPTER_NAME).is_file(),
        "config": (p["mod_dir"] / "modpack.json").exists(),
    }
    if report["installed"]:
        report["profile"] = read_json(p["plugins_manifest"]).get("profile")
    print(json.dumps(report, indent=2, ensure_ascii=False))
    ok = (framework and report["installed"] and all(report["dlls"].values())
          and all(report["native"].values())
          and all(report["licenses"].values())
          and report["bootstrap"] and report["config"])
    print("VERIFY:", "PASS" if ok else "INCOMPLETE")
    return 0 if ok else 2


def uninstall_bepinex(args):
    uninstall(args)
    print("BepInEx framework, player settings and unrecorded files left intact.")


def prepare_uninstall(args):
    p = paths(args.game)
    manifest_path = p["plugins_manifest"] if args.bepinex else p["manifest"]
    if not manifest_path.exists():
        raise SystemExit("no installation manifest found at " + str(manifest_path))
    manifest = read_json(manifest_path)
    if not isinstance(manifest, dict) or not isinstance(manifest.get("actions"), list):
        raise SystemExit("rollback ABORTED - invalid installation manifest: " + str(manifest_path))
    actions = manifest.get("actions", [])
    if not all(isinstance(action, dict) for action in actions):
        raise SystemExit("rollback ABORTED - invalid installation actions: " + str(manifest_path))
    restorable = [a for a in actions if not a.get("keep_on_uninstall")]
    critical = {str(p["scripting"]).lower(), str(p["init"]).lower()}

    # Pre-flight: a rollback is all-or-nothing. If any backup is missing we must NOT
    # touch the game tree - in particular never unlink a pre-existing file just because
    # an old/corrupt manifest forgot its "existed" flag. F-001.
    problems = []
    prepared = []
    for a in restorable:
        dst = str(a.get("dst", ""))
        bak = a.get("backup")
        try:
            # A copied/moved game tree still contains absolute paths in old receipts.
            # Never apply that receipt to a different installation or follow links out.
            Path(dst).resolve().relative_to(p["game"].resolve())
            if bak:
                Path(bak).resolve().relative_to(p["backup"].resolve())
            original = None
            if a.get("original_b64") is not None:
                original = base64.b64decode(a["original_b64"], validate=True)
                if a.get("kind") == "json" or dst.lower() in critical:
                    validate_boot_json(Path(dst), original)
            if bak and Path(bak).is_file():
                original = Path(bak).read_bytes()
                if a.get("kind") == "json" or dst.lower() in critical:
                    validate_boot_json(Path(dst), original)
            elif original is None:
                if bak or a.get("existed") or dst.lower() in critical:
                    raise ValueError("missing backup " + str(bak or "(none)")
                                     + " and no embedded original")
            prepared.append((a, original))
        except (OSError, ValueError, TypeError) as exc:
            problems.append(dst + " -> " + str(exc))
    if problems:
        raise SystemExit(
            "rollback ABORTED - no file was changed, backup set is incomplete:\n  "
            + "\n  ".join(problems)
            + "\nRestore the files under " + str(p["backup"])
            + " and retry, or repair the game files manually."
            + "\nRefusing to delete originals (ScriptingAssemblies.json / "
            + "RuntimeInitializeOnLoads.json are required for the game to start).")
    return manifest_path, actions, prepared


def uninstall(args, rollback=None):
    p = paths(args.game)
    manifest_path, actions, prepared = rollback if rollback is not None else prepare_uninstall(args)
    if args.dry_run:
        print("DRY RUN COMPLETE - would restore " + str(len(prepared)) + " recorded changes; nothing was written.")
        return
    critical = {str(p["scripting"]).lower(), str(p["init"]).lower()}
    restored = 0
    targets = [Path(action["dst"]) for action, _ in prepared] + [manifest_path]
    with installation_transaction(targets, False):
        for a, original in reversed(prepared):
            dst = Path(a["dst"])
            if original is not None:
                dst.parent.mkdir(parents=True, exist_ok=True)
                dst.write_bytes(original)
                restored += 1
            elif not a.get("existed"):
                # Only recorded installer-created files may be removed.
                if str(dst).lower() in critical:
                    raise SystemExit("rollback ABORTED - refusing to delete " + str(dst))
                if dst.exists():
                    dst.unlink()
                    restored += 1
            else:
                raise SystemExit("rollback ABORTED - pre-existing file has no backup: " + str(dst))
        manifest_path.unlink()
    kept = len(actions) - len(prepared)
    print("ROLLED BACK " + str(restored) + "/" + str(len(prepared)) + " changes"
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
        "native": {n.name: (p["native"] / n.name).is_file() for n in NATIVE_FILES},
        "licenses": {str(n.relative_to(LICENSE_SOURCE)): (p["licenses"] /
            n.relative_to(LICENSE_SOURCE)).is_file() for n in LICENSE_FILES},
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
    ok = (all(report["dlls"].values()) and all(report["native"].values())
          and all(report["licenses"].values())
          and all(report["scripting_entries"])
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
                   help="load via BepInEx 5 (Unity Mono): builds the loader adapter and copies "
                        "the plugin into BepInEx/plugins/IFZ.ModPack, no Managed/JSON edits")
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
        install(args)
    return 0


if __name__ == "__main__":
    sys.exit(main())
