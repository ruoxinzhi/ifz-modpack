#!/usr/bin/env python3
"""Run the controls, geometry and input checks against the actual UI builders.

This entry point used to generate an HTML approximation from source coordinates.
It now runs the same production-source UI fixture that gates the candidate.
"""

import subprocess
import sys
from pathlib import Path


ROOT = Path(__file__).resolve().parents[2]
DOTNET = ROOT / "tools" / "dotnet-sdk" / "dotnet.exe"
TESTS = ROOT / "modpack" / "tests"


def main():
    if not DOTNET.is_file():
        print("Local .NET SDK missing: " + str(DOTNET), file=sys.stderr)
        return 1
    result = subprocess.run(
        [str(DOTNET), "build", str(TESTS / "IFZ.ModPack.Tests.csproj"),
         "-c", "Release", "--nologo", "-v:quiet"], cwd=ROOT)
    if result.returncode:
        return result.returncode
    return subprocess.run(
        [str(DOTNET), str(TESTS / "bin" / "Release" / "net8.0" / "IFZ.ModPack.Tests.dll"),
         "--ui-art-only"], cwd=ROOT).returncode


if __name__ == "__main__":
    sys.exit(main())
