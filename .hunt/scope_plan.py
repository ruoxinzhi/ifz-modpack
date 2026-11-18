"""Stage 2 scope definition.

The skill's `plan` subcommand picks the largest top-level areas, which here are the
5,132 vendored/decompiled game files. That would make the ledger describe code we
explicitly declared out of scope. So we build the SAME plan schema through
hunt_plan.py's own helpers, but with the audited (authored) corpus as the areas,
plus three cross-area chain cells as the pipeline requires.

Run from the repo root:
    python .hunt/scope_plan.py
    python <skill>/scripts/hunt_plan.py cells --out .hunt
"""
import importlib.util
import os
from datetime import date
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
SKILL = Path(r"C:\Users\Administrator\.codex\skills\hidden-bug-hunt\scripts\hunt_plan.py")
spec = importlib.util.spec_from_file_location("hunt_plan", SKILL)
hp = importlib.util.module_from_spec(spec)
spec.loader.exec_module(hp)

AREAS = {
    "runtime": [
        "modpack/src/ModPack.cs",
        "modpack/src/ConfigOverrideEngine.cs",
        "modpack/src/BehaviourPatches.cs",
        "modpack/src/PerformanceEngine.cs",
        "modpack/optional/BepInExEntry.cs.example",
    ],
    "installer": [
        "modpack/install/install.py",
        "modpack/install/selftest.py",
        "modpack/install/install.cmd",
        "modpack/install/selftest-report.json",
    ],
    "builder": [
        "modpack/tools/build_presets.py",
        "modpack/tools/extract_fields.py",
        "modpack/tools/compile.py",
        "modpack/tools/build_manifest.py",
        "modpack/deps/extract.py",
        "modpack/config/modpack.json",
        "modpack/config/profiles/hardcore.json",
        "modpack/config/profiles/performance-first.json",
        "modpack/config/profiles/vanilla-plus.json",
        "modpack/data/manifest.json",
        "modpack/manifest.json",
    ],
    "pipeline": [
        "tools/decompile_all.py",
        "tools/inventory.py",
        "tools/scan_assets.py",
        "tools/build_api_index.py",
    ],
}

FLOWS = {
    "flow-boot-apply": [
        "modpack/install/install.py", "modpack/src/ModPack.cs",
        "modpack/src/ConfigOverrideEngine.cs", "modpack/src/BehaviourPatches.cs",
        "modpack/src/PerformanceEngine.cs", "modpack/config/modpack.json",
    ],
    "flow-install-rollback": [
        "modpack/install/install.py", "modpack/install/selftest.py",
        "modpack/install/selftest-report.json", "modpack/manifest.json",
    ],
    "flow-preset-to-runtime": [
        "modpack/tools/build_presets.py", "modpack/tools/extract_fields.py",
        "index/config-fields.json", "modpack/config/modpack.json",
        "modpack/src/ModPack.cs", "modpack/src/ConfigOverrideEngine.cs",
    ],
}


def floor(files):
    nbytes = sum((ROOT / f).stat().st_size for f in files if (ROOT / f).exists())
    return max(6, min(30, nbytes // 60_000 + 6)), nbytes


def main():
    cells = []
    for lane, focus in hp.LANES:
        for area, files in AREAS.items():
            f, nbytes = floor(files)
            cells.append({
                "id": f"{lane}/{area}", "lane": lane, "area": area,
                "files": files, "focus": focus + " [scope: authored code only]",
                "tool_call_floor": f, "status": "UNTESTED", "evidence": "",
                "inversion": "", "calls": 0, "findings": [],
                "bytes": nbytes,
            })
    for flow, files in FLOWS.items():
        f, nbytes = floor(files)
        cells.append({
            "id": f"chain_contract/{flow}", "lane": "chain_contract",
            "area": flow, "files": files,
            "focus": "producer/consumer contract across the whole chain; every boundary hop",
            "tool_call_floor": f, "status": "UNTESTED", "evidence": "",
            "inversion": "", "calls": 0, "findings": [], "bytes": nbytes,
        })
    plan = {
        "root": str(ROOT), "created": str(date.today()),
        "mode": "standard",
        "scope_note": ("areas curated to the authored corpus; decompiled/ (5132 files), "
                       "binaries/, tools/dotnet*/, modpack/deps/ref472/ are SKIPPED CORPUS "
                       "and recorded as blind spots, see .hunt/map.md"),
        "cells": cells,
        "blind_spots": [],
        "zero_finding_statement": None,
    }
    hp.save(str(ROOT / ".hunt"), "plan.json", plan)
    print(f"PLAN {len(cells)} cells = {len(AREAS)} areas x {len(hp.LANES)} lenses "
          f"+ {len(FLOWS)} chain cells")
    for area, files in {**AREAS, **FLOWS}.items():
        print(f"  {area:<24} {len(files):>3} files  {floor(files)[1] // 1000:>5} KB")


if __name__ == "__main__":
    main()
