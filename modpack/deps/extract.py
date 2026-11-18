import zipfile
from pathlib import Path

for pkg, out in [("libharmony.nupkg", "harmony"), ("roslyn.nupkg", "roslyn"), ("ref472.nupkg", "ref472")]:
    with zipfile.ZipFile(pkg) as z:
        z.extractall(out)
    print(pkg, "->", out, len(list(Path(out).rglob("*"))), "entries")

print("\nHARMONY DLLS:")
for p in sorted(Path("harmony").rglob("*.dll")):
    print(" ", p.as_posix())

print("\nCOMPILER CORE:")
for p in sorted(Path("roslyn").rglob("*.dll")):
    if "bincore" in p.as_posix():
        print(" ", p.as_posix())

print("\nNET472 REFERENCE ASSEMBLIES (sample):")
refs = sorted(Path("ref472").rglob("*.dll"))
print(" count:", len(refs))
for p in refs[:12]:
    print(" ", p.as_posix())
