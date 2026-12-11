"""Compile IFZ.ModPack.dll with the localized .NET 8 SDK Roslyn, offline.

No NuGet restore, no system-wide install, no MSBuild project needed.
Usage: python modpack/tools/compile.py
"""
import subprocess
import sys
from pathlib import Path

# The compiler can emit replacement characters when its diagnostics contain
# bytes that do not match the Windows console code page.  Configure the runner
# streams up front so a diagnostic is reported instead of hiding the real
# compile result behind UnicodeEncodeError.
for _stream in (sys.stdout, sys.stderr):
    try:
        _stream.reconfigure(encoding="utf-8", errors="replace")
    except AttributeError:
        pass

ROOT = Path(__file__).resolve().parents[2]
MOD = ROOT / "modpack"
SDK = ROOT / "tools" / "dotnet-sdk" / "dotnet.exe"
CSC = next((ROOT / "tools" / "dotnet-sdk" / "sdk").glob("*/Roslyn/bincore/csc.dll"), None)
REF = MOD / "deps" / "ref472" / "build" / ".NETFramework" / "v4.7.2"
MANAGED = ROOT / "binaries" / "managed"
HARMONY = MOD / "deps" / "harmony" / "lib" / "net472" / "0Harmony.dll"
OUT = MOD / "bin" / "IFZ.ModPack.dll"


def main():
    if CSC is None:
        raise SystemExit("Roslyn compiler not found under tools/dotnet-sdk/sdk")
    OUT.parent.mkdir(parents=True, exist_ok=True)

    framework = ["mscorlib.dll", "System.dll", "System.Core.dll",
                 "System.Runtime.Serialization.dll", "System.Xml.dll",
                 "System.Numerics.dll", "Facades/netstandard.dll"]
    references = [REF / f for f in framework]
    # Assembly-CSharp is needed for the build layer: its Harmony postfixes must declare the
    # game's own `out BuildBlockReason` parameter, which cannot be expressed through reflection.
    references += [HARMONY,
                   MANAGED / "UnityEngine.CoreModule.dll",
                   MANAGED / "UnityEngine.PhysicsModule.dll",
                   MANAGED / "UnityEngine.InputLegacyModule.dll",
                   MANAGED / "System.Net.Http.dll",
                   MANAGED / "Newtonsoft.Json.dll",
                   MANAGED / "Ifz.dll"]
    missing = [str(p) for p in references if not p.exists()]
    if missing:
        raise SystemExit("missing references: " + ", ".join(missing))

    sources = sorted((MOD / "src").glob("*.cs"))
    if not sources:
        raise SystemExit("no source files")

    cmd = [str(SDK), str(CSC), "/noconfig", "/nostdlib+", "/target:library",
           "/langversion:7.3", "/optimize+", "/debug-", "/deterministic+",
           "/nowarn:1701,1702,0436,0618", "/out:" + str(OUT)]
    cmd += ["/r:" + str(p) for p in references]
    # self-contained delivery: embed config + HUD art as managed resources so a plain
    # "drop the DLL into BepInEx/plugins" install needs no separate file copies.
    resources = [MOD / "config" / "modpack.json"]
    resources += sorted((MOD / "assets").glob("*.png"))
    for res in resources:
        rel = res.relative_to(MOD).as_posix()      # e.g. config/modpack.json, assets/x.png
        logical = "IFZ.ModPack.Resources." + rel.replace("/", ".")
        cmd.append("/resource:" + str(res) + "," + logical)
    cmd += [str(p) for p in sources]

    print("compiling", len(sources), "sources ->", OUT.name)
    proc = subprocess.run(cmd, capture_output=True, text=True,
                          encoding="utf-8", errors="replace")
    output = (proc.stdout or "") + "\n" + (proc.stderr or "")
    print(output.strip()[:8000])
    if proc.returncode != 0:
        print("FAILED with exit code", proc.returncode)
        return proc.returncode
    print("OK:", OUT, OUT.stat().st_size, "bytes")
    return 0


if __name__ == "__main__":
    sys.exit(main())
