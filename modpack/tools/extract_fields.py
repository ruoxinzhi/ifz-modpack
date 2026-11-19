"""Extract real field names from every JutsuGamesConfig.Runtime.Config subclass.

Output: index/config-fields.json  (used to validate the modpack presets)
"""
import json
import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
DEC = ROOT / "decompiled"
OUT = ROOT / "index" / "config-fields.json"

NS_RE = re.compile(r"\bnamespace\s+([\w.]+)")
CLASS_RE = re.compile(r"\b(?:public|internal|sealed|abstract|\s)*class\s+([\w`]+)\s*:\s*([^{\n]+)")
FIELD_RE = re.compile(
    r"^\s*(public|private|protected|internal)\s+"
    r"((?:static\s+|readonly\s+|const\s+|volatile\s+)*)"
    r"([\w<>\[\],.?]+)\s+([\w]+)\s*(?:=\s*([^;]+))?\s*;"
)
SKIP_TYPES = {"void", "class", "return", "new", "override"}


def main():
    result = {}
    for path in DEC.rglob("*.cs"):
        if "UnitySourceGeneratedAssemblyMonoScriptTypes" in path.name:
            continue
        try:
            lines = path.read_text(encoding="utf-8-sig", errors="replace").splitlines()
        except OSError:
            continue
        head = "\n".join(lines[:120])
        cm = CLASS_RE.search(head)
        if not cm or "Config" not in cm.group(2):
            continue
        name = cm.group(1)
        nm = NS_RE.search(head)
        namespace = nm.group(1) if nm else ""
        full = (namespace + "." + name) if namespace else name
        fields = []
        for line in lines:
            if line.lstrip().startswith("[") or "(" in line or "=>" in line:
                continue
            fm = FIELD_RE.match(line)
            if not fm:
                continue
            access, mods, ftype, fname, default = fm.groups()
            if ftype in SKIP_TYPES or "static" in (mods or ""):
                continue
            fields.append({
                "name": fname,
                "type": ftype,
                "access": access,
                "default": (default or "").strip()[:60],
            })
        if fields:
            result[full] = {
                "name": name,
                "namespace": namespace,
                "file": path.relative_to(DEC).as_posix(),
                "fields": fields,
            }

    OUT.write_text(json.dumps(result, indent=2, ensure_ascii=False), encoding="utf-8")
    print("config classes:", len(result), "fields:", sum(len(v["fields"]) for v in result.values()))
    for key in sorted(result):
        if any(k in key.lower() for k in ("sickness", "food", "weather", "game", "performance",
                                          "swarm", "fight", "farm", "research", "worker",
                                          "vendor", "expedition", "fraction", "event", "building")):
            fields = result[key]["fields"]
            numeric = [f["name"] + ":" + f["type"] for f in fields
                       if f["type"] in ("float", "int", "bool", "double")]
            if numeric:
                print("\n" + key + "  (" + result[key]["file"] + ")")
                print("  " + ", ".join(numeric[:28]))


if __name__ == "__main__":
    main()
