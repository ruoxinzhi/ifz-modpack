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
import hashlib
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
from typing import NamedTuple

MOD = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(MOD / "tools"))
from build_presets import strip_trailing_commas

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


def compact_json(value):
    return json.dumps(value, separators=(",", ":"), ensure_ascii=False).encode("utf-8")


def injected_boot(path, original):
    # Also reconstruct what the pre-fingerprint installer would have written.
    doc = validate_boot_json(path, original)
    added = []
    if path.name == "ScriptingAssemblies.json":
        for dll in DLLS:
            if dll.name not in doc["names"]:
                doc["names"].append(dll.name)
                doc["types"].append(16)
                added.append(dll.name)
    elif not any(e.get("assemblyName") == INIT_ENTRY["assemblyName"] for e in doc["root"]):
        doc["root"].append(INIT_ENTRY)
        added.append(INIT_ENTRY)
    return (compact_json(doc) if added else original), added


def rollback_boot(path, original, action):
    installed, added = injected_boot(path, original)
    digest = hashlib.sha256(installed).hexdigest()
    if action.get("installed_sha256", digest) != digest or action.get("added", added) != added:
        raise ValueError("boot receipt does not match its original")
    if not path.exists():
        return original
    current = path.read_bytes()
    if current == installed:
        return original
    # Steam or a later mod changed this file. Do not restore a stale document,
    # and do not assume the entries are still at the end or even still present.
    doc = validate_boot_json(path, current)
    changed = False
    for entry in added:
        if path.name == "ScriptingAssemblies.json":
            indices = [i for i, name in enumerate(doc["names"]) if name == entry]
            if not indices:
                continue
            i = indices[0]
            if len(indices) != 1 or doc["types"][i] != 16:
                raise ValueError("ambiguous assembly entry: " + entry)
            del doc["names"][i], doc["types"][i]
        else:
            matches = [item for item in doc["root"] if item.get("assemblyName") == entry["assemblyName"]]
            if not matches:
                continue
            if matches != [entry]:
                raise ValueError("ambiguous bootstrap entry")
            doc["root"].remove(entry)
        changed = True
    return compact_json(doc) if changed else current


def validate_biome(path, content, action=None):
    if action and "original_sha256" in action:
        if hashlib.sha256(content).hexdigest() != action["original_sha256"]:
            raise ValueError("biome original fingerprint mismatch: " + str(path))
    # Some shipped biomes have trailing commas. Parse like the preset builder,
    # but never normalize the bytes that will actually be restored.
    text = content.decode("utf-8-sig")
    if not isinstance(json.loads(strip_trailing_commas(text)), dict):
        raise ValueError("invalid biome object: " + str(path))


def biome_overlay(profile):
    return MOD / "data" / ("Biomes-aggressive" if profile == "performance-first" else "Biomes")


def matches_installed_biome(dst, action, profile):
    # A game update may replace an overlay, remove that biome or supply a file
    # where none existed before. A stale backup cannot identify today's owner.
    if dst.is_symlink() or not dst.is_file():
        return False
    if "installed_sha256" in action:
        return hashlib.sha256(dst.read_bytes()).hexdigest() == action["installed_sha256"]
    # Older receipts only identified the template by profile and file name.
    if profile not in PROFILE_FILES:
        return False
    src = biome_overlay(profile) / dst.name
    return src.is_file() and src.read_bytes() == dst.read_bytes()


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
    # Even the old "balanced" overlay replaces version-specific scenery files.
    # Leave them alone unless explicitly requested, regardless of selected preset.
    if not getattr(args, "legacy_biomes", False):
        return []
    overlay = biome_overlay(args.profile)
    if not overlay.is_dir():
        raise SystemExit("missing biome overlay: " + str(overlay))
    files = sorted(overlay.glob("*.json"))
    for src in files:
        validate_biome(src, src.read_bytes())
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


class RollbackPlan(NamedTuple):
    manifest: Path
    actions: list
    prepared: list
    protected_biomes: set


def install(args):
    p = paths(args.game)
    require_game(p)
    other = p["manifest"] if args.bepinex else p["plugins_manifest"]
    if other.exists() or (p["mod_dir"] / "install-record.json").exists():
        raise SystemExit("another IFZ.ModPack installation owns the shared files; "
                         "uninstall it with its original installer first")
    if args.bepinex:
        require_bepinex(p)
    manifest_path = p["plugins_manifest"] if args.bepinex else p["manifest"]
    if manifest_path.exists() and not args.force and not args.dry_run:
        raise SystemExit("already installed. Use --force or --uninstall.\nmanifest: " + str(manifest_path))
    biomes = install_inputs(args, p)
    adapter = build_bepinex_adapter(p) if args.bepinex else None
    rollback = prepare_uninstall(args) if args.force and manifest_path.exists() else None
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
        protected = rollback.protected_biomes if rollback else set()
        biomes = [src for src in biomes if src.name.casefold() not in protected]
        # Preview and execution plan against the same post-rollback bytes before
        # the first write, including any updates made since the last install.
        prior = {Path(a["dst"]): data for a, data in rollback.prepared} if rollback else {}
        try:
            boots = [plan_boot_json(p[key], p["backup"], prior, not manifest_path.exists())
                     for key in ("scripting", "init")]
            for src in biomes:
                dst = p["biomes"] / src.name
                if dst not in prior and dst.exists():
                    validate_biome(dst, dst.read_bytes())
        except (OSError, ValueError) as exc:
            raise SystemExit("installation ABORTED - invalid original: " + str(exc)) from exc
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
            for action, original in rollback.prepared:
                if action.get("kind") == "copy" and Path(action["dst"]).absolute() == retired_icon:
                    retained.append(action)
                else:
                    restore.append((action, original))
            rollback = rollback._replace(prepared=restore)
            biome_dir = p["biomes"].resolve()
            old = [(Path(a["dst"]), data) for a, data in restore
                   if Path(a["dst"]).parent.resolve() == biome_dir]
            print(("DRY  " if args.dry_run else "PLAN ") + "biomes: restore={} remove={} keep={} write={}".format(
                sum(data is not None for _, data in old),
                sum(data is None and dst.exists() for dst, data in old), len(protected), len(biomes)))
    if rollback is not None:
        targets.extend(Path(a["dst"]) for a, _ in rollback.prepared)
    with installation_transaction(targets, args.dry_run):
        if rollback is not None:
            uninstall(args, rollback)
        if args.bepinex:
            install_bepinex(args, p, adapter)
        else:
            install_user_assemblies(args, p, biomes, retained, rollback, boots)


def plan_boot_json(path, backup_root, prior, recover):
    bak = backup_root / path.name
    original = prior[path] if path in prior else path.read_bytes()
    installed, added = injected_boot(path, original)
    # A lost receipt can be recovered only when replaying the retained backup
    # exactly explains the existing installation, not merely a shared Harmony DLL.
    if recover and not added and bak.is_file():
        saved = bak.read_bytes()
        replay, entries = injected_boot(path, saved)
        if replay == original:
            original, added = saved, entries
    doc = validate_boot_json(path, installed)
    if path.name == "ScriptingAssemblies.json":
        if any(doc["names"].count(d.name) != 1 for d in DLLS):
            raise ValueError("duplicate mod assembly: " + str(path))
    elif [e for e in doc["root"] if e.get("assemblyName") == INIT_ENTRY["assemblyName"]] != [INIT_ENTRY]:
        raise ValueError("ambiguous bootstrap entry: " + str(path))
    return path, bak, original, installed, added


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


def install_user_assemblies(args, p, biomes, actions, rollback, boots):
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

    # 2-3. Both Unity startup lists use the same original/installed receipt.
    for path, bak, original, installed, added in boots:
        if not dry:
            bak.write_bytes(original)
            if path.read_bytes() != installed:
                path.write_bytes(installed)
        actions.append({"kind": "json", "dst": str(path), "backup": str(bak), "existed": True,
                        "original_b64": base64.b64encode(original).decode("ascii"), "added": added,
                        "installed_sha256": hashlib.sha256(installed).hexdigest()})
        print(("DRY  " if dry else "OK   ") + path.name + ": +" + str(len(added)) + " entries")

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
            action = {"kind": "copy", "dst": str(dst), "backup": bak, "existed": existed}
            if existed:
                content = Path(bak).read_bytes()
                validate_biome(dst, content)
                action["original_sha256"] = hashlib.sha256(content).hexdigest()
            shutil.copy2(src, dst)
            action["installed_sha256"] = hashlib.sha256(dst.read_bytes()).hexdigest()
            actions.append(action)
    if biomes:
        overlay_name = biome_overlay(args.profile).name
        print(("DRY  " if dry else "OK   ") + "biome overlay: " + str(len(biomes)) + " files from " + overlay_name)
    elif not rollback:
        print("KEEP native biomes")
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
    if rollback and rollback.protected_biomes:
        # Exclusions confer no ownership: never restore or delete these on uninstall.
        manifest["protected_biomes"] = sorted(rollback.protected_biomes)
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

    print("KEEP native biomes")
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
        try:
            prepare_uninstall(args)
            report["profile"] = read_json(p["plugins_manifest"]).get("profile")
        except (OSError, ValueError, SystemExit) as exc:
            print("VERIFY: INCOMPLETE - " + str(exc))
            return 2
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
    if not actions or not all(isinstance(action, dict) for action in actions):
        raise SystemExit("rollback ABORTED - invalid installation actions: " + str(manifest_path))
    restorable = [a for a in actions if not a.get("keep_on_uninstall")]
    critical = {str(p["scripting"]).lower(), str(p["init"]).lower()}
    biome_dir = p["biomes"].resolve()
    exclusions = manifest.get("protected_biomes", [])
    if not isinstance(exclusions, list) or not all(
            isinstance(name, str) and name and Path(name).name == name for name in exclusions):
        raise SystemExit("rollback ABORTED - invalid protected biome names: " + str(manifest_path))
    protected = {name.casefold() for name in exclusions}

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
            target = Path(dst)
            target.resolve().relative_to(p["game"].resolve())
            if bak:
                Path(bak).resolve().relative_to(p["backup"].resolve())
            biome = a.get("kind") == "copy" and target.parent.resolve() == biome_dir
            if biome and (target.name.casefold() in protected
                          or not matches_installed_biome(target, a, manifest.get("profile"))):
                protected.add(target.name.casefold())
                if not getattr(args, "verify", False):
                    print("KEEP changed, missing or unrecognized biome: " + dst)
                continue
            boot = a.get("kind") == "json" or dst.lower() in critical
            original = None
            if a.get("original_b64") is not None:
                original = base64.b64decode(a["original_b64"], validate=True)
            if bak and Path(bak).is_file():
                stored = Path(bak).read_bytes()
                if boot and original is not None and stored != original:
                    raise ValueError("boot backup and embedded original disagree")
                original = stored
            elif original is None:
                if bak or a.get("existed") is not False or boot or "original_sha256" in a:
                    raise ValueError("missing backup " + str(bak or "(none)")
                                     + " and no embedded original")
            if boot:
                original = rollback_boot(target, original, a)
            if biome and original is not None:
                validate_biome(target, original, a)
            prepared.append((a, original))
        except (OSError, ValueError, TypeError) as exc:
            problems.append(dst + " -> " + str(exc))
    if problems:
        raise SystemExit(
            "rollback ABORTED - no file was changed, incomplete backup or conflicting changes:\n  "
            + "\n  ".join(problems)
            + "\nRestore the files under " + str(p["backup"])
            + " and retry, or repair the game files manually."
            + "\nRefusing to delete originals (ScriptingAssemblies.json / "
            + "RuntimeInitializeOnLoads.json are required for the game to start).")
    return RollbackPlan(manifest_path, actions, prepared, protected)


def uninstall(args, rollback=None):
    p = paths(args.game)
    manifest_path, actions, prepared, _ = rollback if rollback is not None else prepare_uninstall(args)
    if args.dry_run:
        restore = sum(original is not None for _, original in prepared)
        remove = sum(original is None and Path(a["dst"]).exists() for a, original in prepared)
        print("DRY  rollback: restore={} remove={} keep={}".format(restore, remove, len(actions) - len(prepared)))
        if rollback is None:
            print("DRY RUN COMPLETE - nothing was written.")
        return
    critical = {str(p["scripting"]).lower(), str(p["init"]).lower()}
    restored = 0
    targets = [Path(action["dst"]) for action, _ in prepared] + [manifest_path]
    with installation_transaction(targets, False):
        for a, original in reversed(prepared):
            dst = Path(a["dst"])
            if original is not None:
                dst.parent.mkdir(parents=True, exist_ok=True)
                if not dst.exists() or dst.read_bytes() != original:
                    dst.write_bytes(original)
                restored += 1
            elif a.get("existed") is False:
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
    try:
        sa = validate_boot_json(p["scripting"], p["scripting"].read_bytes())
        rio = validate_boot_json(p["init"], p["init"].read_bytes())
        if p["manifest"].exists():
            plan = prepare_uninstall(args)
            for action, _ in plan.prepared:
                dst = Path(action["dst"])
                if dst.parent == p["biomes"]:
                    validate_biome(dst, dst.read_bytes())
    except (OSError, ValueError, SystemExit) as exc:
        print("VERIFY: INCOMPLETE - " + str(exc))
        return 2
    report = {
        "game_root": str(p["game"]),
        "installed": p["manifest"].exists(),
        "dlls": {d.name: (p["managed"] / d.name).exists() for d in DLLS},
        "native": {n.name: (p["native"] / n.name).is_file() for n in NATIVE_FILES},
        "licenses": {str(n.relative_to(LICENSE_SOURCE)): (p["licenses"] /
            n.relative_to(LICENSE_SOURCE)).is_file() for n in LICENSE_FILES},
        "scripting_entries": [sa["names"].count(d.name) == 1 for d in DLLS],
        "scripting_types_aligned": len(sa["names"]) == len(sa["types"]),
        "bootstrap_entry": [e for e in rio["root"] if e.get("assemblyName") == "IFZ.ModPack"] == [INIT_ENTRY],
        "config": (p["mod_dir"] / "modpack.json").exists(),
        "json_valid": True,
    }
    if report["installed"]:
        report["profile"] = read_json(p["manifest"]).get("profile")
        report["managed_changes"] = len(read_json(p["manifest"]).get("actions", []))
    print(json.dumps(report, indent=2, ensure_ascii=False))
    ok = (report["installed"] and all(report["dlls"].values()) and all(report["native"].values())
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
    ap.add_argument("--legacy-biomes", action="store_true",
                    help="opt in to the old reduced vegetation density (user-assembly install only)")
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
    if args.legacy_biomes and args.bepinex:
        ap.error("--legacy-biomes is only supported by the user-assembly installer")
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
