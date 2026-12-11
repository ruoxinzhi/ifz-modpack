"""Extract real field names from every JutsuGamesConfig.Runtime.Config subclass.

Output: index/config-fields.json  (used to validate the modpack presets)
"""
import json
import re
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from compat_check import Assembly

ROOT = Path(__file__).resolve().parents[2]
DEC = ROOT / "decompiled"
MANAGED = ROOT / "binaries" / "managed"
OUT = ROOT / "index" / "config-fields.json"

NS_RE = re.compile(r"\bnamespace\s+([\w.]+)")
CLASS_RE = re.compile(r"\b(?:public|internal|sealed|abstract|\s)*class\s+([\w`]+)\s*:\s*([^{\n]+)")
FIELD_RE = re.compile(
    r"^\s*(public|private|protected|internal)\s+"
    r"((?:static\s+|readonly\s+|const\s+|volatile\s+)*)"
    r"([\w<>\[\],.?]+)\s+([\w]+)\s*(?:=\s*([^;]+))?\s*;"
)


def main():
    result = {}
    assemblies = {}
    for path in sorted(DEC.rglob("*.cs")):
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
        relative = path.relative_to(DEC)
        assembly_name = relative.parts[0]
        native_path = MANAGED / (assembly_name + ".dll")
        if not native_path.is_file():
            continue
        if assembly_name not in assemblies:
            try:
                native = Assembly(native_path)
                access = {}
                definitions = native.T.get(2, [])
                native_fields = native.T.get(4, [])
                for index, row in enumerate(definitions):
                    start = row[4] - 1
                    end = definitions[index + 1][4] - 1 if index + 1 < len(definitions) else len(native_fields)
                    access[native.tdname(index)] = {native.s(native_fields[field][1]): native_fields[field][0] & 7
                                                   for field in range(start, end)}
                assemblies[assembly_name] = (native.model(), access)
            except Exception as error:
                raise SystemExit("cannot validate config fields against " + str(native_path) + ": " + str(error)) from error
        model, access = assemblies[assembly_name]
        if full not in model:
            continue
        hints = {}
        for line in lines:
            if "=>" in line:
                continue
            match = FIELD_RE.match(line)
            if match:
                _, _, _, field_name, default = match.groups()
                hints.setdefault(field_name, []).append((default or "").strip()[:60])
        fields = []
        collection_fields = {}
        for field_name, native_field in model[full]["fields"].items():
            if native_field["static"] or field_name.startswith("<"):
                continue
            defaults = hints.get(field_name, [])
            fields.append({
                "name": field_name,
                "type": native_field["type"],
                "access": {1: "private", 2: "private protected", 3: "internal",
                           4: "protected", 5: "protected internal", 6: "public"}.get(access[full][field_name], "private"),
                "default": defaults[0] if len(defaults) == 1 else "",
            })
            field_type = native_field["type"]
            match = re.fullmatch(r"System[.]Collections[.]Generic[.]List`1<(.+)>", field_type)
            element = field_type[:-2] if field_type.endswith("[]") else match.group(1) if match else None
            if element in model:
                members, visited = [], set()
                while element in model and element not in visited and len(visited) < 20:
                    visited.add(element)
                    for member, definition in model[element]["fields"].items():
                        if not definition["static"] and not member.startswith("<") and member not in members:
                            members.append(member)
                    element = model[element]["base"]
                collection_fields[field_name] = members
        if fields:
            if full in result:
                raise SystemExit("ambiguous current config type: " + full + " in "
                                 + result[full]["file"] + " and " + relative.as_posix())
            result[full] = {
                "name": name,
                "namespace": namespace,
                "file": relative.as_posix(),
                "fields": fields,
                "collection_fields": collection_fields,
            }

    if not result:
        raise SystemExit("no current config declarations matched the managed reference assemblies; index unchanged")
    OUT.parent.mkdir(parents=True, exist_ok=True)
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
