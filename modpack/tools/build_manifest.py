"""Produce modpack/manifest.json: machine-readable delivery manifest with hashes."""
import hashlib
import json
import re
import sys
from datetime import datetime
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from verification_inputs import candidate_snapshot, read_report, report_summary

ROOT = Path(__file__).resolve().parents[2]
MOD = ROOT / "modpack"
IDX = ROOT / "index"
VERSION_SOURCE = MOD / "src" / "ModPack.cs"
GAME_VERSION_SOURCE = ROOT / "binaries" / "managed" / "GAME_VERSION.txt"


def sha(path):
    return hashlib.sha256(Path(path).read_bytes()).hexdigest()


def version():
    text = VERSION_SOURCE.read_text(encoding="utf-8")
    match = re.search(r'public const string Version = "([^\"]+)"', text)
    if not match:
        raise RuntimeError("ModPackInfo.Version not found in " + str(VERSION_SOURCE))
    return match.group(1)


def verified_build():
    if not GAME_VERSION_SOURCE.exists():
        raise RuntimeError("game build stamp missing: " + str(GAME_VERSION_SOURCE))
    build = GAME_VERSION_SOURCE.read_text(encoding="utf-8").strip()
    if not build or build == "?":
        raise RuntimeError("game build stamp is empty or unknown: " + str(GAME_VERSION_SOURCE))
    return build


def load(name):
    return read_report(IDX / name)


def count(pattern):
    return len(list(MOD.glob(pattern)))


def main():
    presets = load("preset-validation.json")
    summary = load("summary.json")
    selfreport = MOD / "install" / "selftest-report.json"
    selftest = read_report(selfreport)
    regreport = MOD / "tests" / "regression-report.json"
    regression = read_report(regreport)
    current = candidate_snapshot(ROOT, include_harness=True)
    installer_current = dict(current)
    installer_current.pop("harness_sha256", None)
    installer_current.pop("preset_report_sha256", None)
    regression_summary = report_summary(regression, current)
    installer_summary = report_summary(selftest, installer_current)
    checks = regression.get("checks")
    runtime_checks = ([check for check in checks if isinstance(check, dict)
                       and str(check.get("name", "")).startswith("C# runtime harness")]
                      if isinstance(checks, list) else [])
    runtime_verified = (regression_summary["freshness"]["matches_candidate"]
                        and bool(runtime_checks)
                        and all(check.get("passed") is True for check in runtime_checks))
    current_checks = (checks if regression_summary["freshness"]["matches_candidate"]
                      and isinstance(checks, list) else [])
    compiled_verified = any(check.get("name") == "net472 plugin compile"
                            and check.get("passed") is True for check in current_checks)
    override_count, patch_count = presets.get("override_rules"), presets.get("patch_rules")
    preset_count = (override_count + patch_count if type(override_count) is int
                    and type(patch_count) is int and override_count >= 0 and patch_count >= 0 else None)
    preset_errors = presets.get("validation_errors")
    presets_verified = (preset_count is not None and preset_errors == []
                        and any(check.get("name") == "preset generator"
                                and check.get("passed") is True for check in current_checks))
    dll = MOD / "bin" / "IFZ.ModPack.dll"
    harmony = MOD / "deps" / "harmony" / "lib" / "net472" / "0Harmony.dll"
    native_dir = MOD / "native" / "win-x64"
    native_names = ("datachannel.dll", "msvcp140.dll", "vcruntime140.dll", "vcruntime140_1.dll")

    manifest = {
        "name": "IFZ.ModPack",
        "version": version(),
        "built_at": datetime.now().astimezone().isoformat(timespec="seconds"),
        "target_game": {
            "title": "Infection Free Zone",
            "unity": "6000.0.26f1 (Unity 6)",
            "backend": "Mono",
            "root": r"D:\SteamLibrary\steamapps\common\Infection Free Zone",
            # the build this delivery was checked against (signature diff + compat gate)
            "verified_build": verified_build(),
            "compat_gate": "python modpack/tools/compat_check.py",
        },
        "verification": {
            "compiled": compiled_verified,
            "plugin_present": dll.is_file(),
            "compiler": "localized .NET 8.0.427 SDK Roslyn, net472, C# 7.3",
            "preset_rules_validated": preset_count if presets_verified else None,
            "preset_validation_errors": preset_errors if presets_verified else None,
            "historical_preset_validation": {"rules": preset_count, "errors": preset_errors},
            "candidate": current,
            "installer_selftest": installer_summary,
            "regression_gate": regression_summary,
            "csharp_runtime_harness": {
                "passed": runtime_verified,
                "report": "modpack/tests/regression-report.json",
                "environment": "stubbed Unity/Harmony .NET 8 host compiled from src/*.cs",
            },
            "runtime_game_test": "NOT PERFORMED - requires launching the game",
        },
        "artifacts": {
            "plugin_dll": {"path": "modpack/bin/IFZ.ModPack.dll", "sha256": current["plugin_sha256"]},
            "harmony_dll": {"path": "modpack/deps/harmony/lib/net472/0Harmony.dll",
                            "sha256": sha(harmony) if harmony.exists() else None},
            "webrtc_native": {
                name: {"path": "modpack/native/win-x64/" + name,
                       "sha256": sha(native_dir / name) if (native_dir / name).is_file() else None}
                for name in native_names
            },
            "third_party_licenses": "modpack/licenses/",
            "source_files": count("src/*.cs"),
            "config_profiles": count("config/profiles/*.json"),
            "biome_overlay_balanced": count("data/Biomes/*.json"),
            "biome_overlay_aggressive": count("data/Biomes-aggressive/*.json"),
        },
        "structure": {
            "bin": "compiled plugin + runtime dependency",
            "src": "C# plugin sources: bootstrap, configuration, gameplay, networking, native UI and performance",
            "config": "modpack.json + 3 switchable profiles (hardcore / performance-first / vanilla-plus)",
            "data": "Optional vegetation overlays (install.py --legacy-biomes only)",
            "install": "install.py (install / --verify / --uninstall / --dry-run), selftest.py, install.cmd",
            "tools": "compile.py, build_presets.py, extract_fields.py, build_manifest.py, "
                     "compat_check.py (game-update gate); ../tools/refresh_game.py syncs a new game build",
            "tests": "run_regression.py + UnityStubs.cs + RuntimeHarness.cs (real C# runtime checks)",
            "optional": "BepInExEntry.cs - compiled against installed BepInEx 5 by install.py --bepinex",
        },
        "how_to_use": [
            "python modpack/install/install.py --dry-run",
            "python modpack/install/install.py --profile complete",
            "python modpack/install/install.py --verify",
            "python modpack/install/install.py --uninstall",
            "python modpack/tests/run_regression.py  # full post-fix regression gate",
        ],
        "runtime_log": "persistentDataPath/IFZ.ModPack.log",
        "known_limitations": [
            "Assembly injection relies on Unity honouring ScriptingAssemblies.json additions; confirm by starting the game and checking the log. Fallback adapter is provided.",
            "Config values are ScriptableObject assets; overrides are applied in memory at runtime, not written back to save files.",
            "Optional throttle patch on AstarPath.FlushGraphUpdates is disabled by default because it can affect pathfinding responsiveness.",
            "No in-game runtime test was possible in this environment; C# logic is verified by a stubbed .NET 8 host, installer by a synthetic game tree, and everything else is compile-time/static.",
        ],
        "legal": "Personal interoperability / mod development only. Do not redistribute original game code or assets; respect the EULA.",
    }
    (MOD / "manifest.json").write_text(
        json.dumps(manifest, indent=2, ensure_ascii=False), encoding="utf-8")
    print("manifest written:", manifest["verification"]["preset_rules_validated"], "validated rules,",
          "selftest", installer_summary["passed"], "/", installer_summary["total"],
          "-", installer_summary["freshness"]["reason"])


if __name__ == "__main__":
    main()
