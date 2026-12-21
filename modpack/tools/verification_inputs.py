"""Bind executable verification reports to the files actually under test."""
import hashlib
import json
from pathlib import Path

LEGACY_MANAGED = "binaries/managed-0.26.12.2_14_BETA"

# Generated reports, manifests, build outputs and human documentation are excluded.
# Their consumers and fixtures are included, as are runtime assets and game references.
SOURCE_PATTERNS = (
    "modpack/src/*.cs", "modpack/optional/*.cs",
    "modpack/tests/*.cs", "modpack/tests/*.py", "modpack/tests/*.csproj",
    "modpack/tests/fixtures/**/*", "modpack/install/*.py", "modpack/install/*.cmd",
    "modpack/install/release/*", "modpack/install/_pristine/*",
    "modpack/tools/*.py", "modpack/tools/*.ps1", "modpack/tools/**/*.cs",
    "modpack/tools/**/*.csproj", "modpack/tools/compat-baseline.json",
    "modpack/config/**/*.json",
    "modpack/assets/*.png", "modpack/data/**/*.json",
    "modpack/native/**/*", "modpack/licenses/**/*",
    "cloudflare-lobby/src/**/*.ts", "cloudflare-lobby/test/**/*.ts",
    "cloudflare-lobby/wrangler.jsonc", "cloudflare-lobby/package.json",
    "cloudflare-lobby/package-lock.json", "cloudflare-lobby/vitest.config.ts",
    "modpack/deps/harmony/lib/net472/0Harmony.dll",
    "modpack/deps/ref472/build/.NETFramework/v4.7.2/*.dll",
    "modpack/deps/ref472/build/.NETFramework/v4.7.2/Facades/*.dll",
    "binaries/managed/*.dll", "binaries/managed/GAME_VERSION.txt",
    f"{LEGACY_MANAGED}/*.dll", f"{LEGACY_MANAGED}/GAME_VERSION.txt",
    "index/config-fields.json", "NET-SETUP.bat", "README.md", "tools/refresh_game.py",
)


def file_sha(path):
    digest = hashlib.sha256()
    with Path(path).open("rb") as source:
        for block in iter(lambda: source.read(65536), b""):
            digest.update(block)
    return digest.hexdigest()


def source_fingerprint(root):
    root = Path(root)
    paths = {path for pattern in SOURCE_PATTERNS for path in root.glob(pattern)
             if path.is_file() and "__pycache__" not in path.parts
             and "obj" not in path.relative_to(root).parts
             and "bin" not in path.relative_to(root).parts
             and path != root / "modpack/data/manifest.json"}
    files = {path.relative_to(root).as_posix(): file_sha(path)
             for path in sorted(paths, key=lambda entry: entry.relative_to(root).as_posix())}
    encoded = json.dumps(files, sort_keys=True, separators=(",", ":")).encode("utf-8")
    return {"sha256": hashlib.sha256(encoded).hexdigest(), "files": len(files)}


def candidate_snapshot(root, include_harness=False):
    root = Path(root)
    dll = root / "modpack/bin/IFZ.ModPack.dll"
    snapshot = {"schema": 1, "sources": source_fingerprint(root),
                "plugin_sha256": file_sha(dll) if dll.is_file() else None}
    if include_harness:
        harness = root / "modpack/tests/bin/Release/net8.0/IFZ.ModPack.Tests.dll"
        snapshot["harness_sha256"] = file_sha(harness) if harness.is_file() else None
        presets = root / "index/preset-validation.json"
        snapshot["preset_report_sha256"] = file_sha(presets) if presets.is_file() else None
    return snapshot


def read_report(path):
    try:
        value = json.loads(Path(path).read_text(encoding="utf-8-sig"))
        return value if isinstance(value, dict) else {}
    except (OSError, ValueError):
        return {}


def report_summary(report, current):
    passed, total = report.get("passed"), report.get("total")
    counts_valid = (type(passed) is int and type(total) is int and 0 <= passed <= total
                    and total > 0 and type(report.get("all_passed")) is bool
                    and report["all_passed"] == (passed == total))
    if "checks" in report:
        checks = report["checks"]
        counts_valid = (counts_valid and isinstance(checks, list) and len(checks) == total
                        and all(isinstance(check, dict) and type(check.get("passed")) is bool
                                for check in checks)
                        and sum(check["passed"] for check in checks) == passed)
    binding = report.get("candidate")
    if not counts_valid:
        reason = "missing or invalid result counts"
    elif not isinstance(binding, dict):
        reason = "legacy report has no candidate binding"
    elif report.get("inputs_stable") is not True:
        reason = "verification inputs changed during the run"
    elif (binding != current or current.get("plugin_sha256") is None
          or ("harness_sha256" in current and current["harness_sha256"] is None)):
        reason = "report belongs to different candidate inputs"
    else:
        reason = "matched tested candidate inputs"
    fresh = reason == "matched tested candidate inputs"
    return {"passed": passed if fresh else None, "total": total if fresh else None,
            "all_passed": report.get("all_passed") if fresh else False,
            "freshness": {"matches_candidate": fresh, "reason": reason},
            "historical": {"passed": passed, "total": total,
                           "all_passed": report.get("all_passed")}}
