r"""Game-update compatibility gate for IFZ.ModPack (pure Python, no .NET needed).

Every layer of the mod reaches into the game by reflection, so a game update that renames
or re-signs a member compiles fine and fails silently at runtime. This tool reads the game's
assemblies directly (ECMA-335 metadata) and answers, before anything is built:

  1. Does every reflection target named in modpack.json still exist?
     (ConfigOverrides Type.Field, HarmonyPatches Type.Method, Performance.FrameSkips)
  2. Did any game member the C# sources reference change its signature or disappear
     since the recorded baseline (compat-baseline.json)?
  3. Which FindType("...") names no longer resolve at all?

Usage:
  python modpack/tools/compat_check.py                      # binaries/managed vs baseline
  python modpack/tools/compat_check.py --game "D:\SteamLibrary\steamapps\common\Infection Free Zone"
  python modpack/tools/compat_check.py --update-baseline    # after reviewing a new game build
  python modpack/tools/compat_check.py --diff OLD_MANAGED NEW_MANAGED   # full API diff

Exit code 0 = compatible with the baseline, 1 = something the mod uses changed (review it).
"""
import argparse
import json
import re
import struct
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
MOD = ROOT / "modpack"
SRC = MOD / "src"
MANAGED = ROOT / "binaries" / "managed"
BASELINE = Path(__file__).resolve().parent / "compat-baseline.json"
CONFIGS = [MOD / "config" / "modpack.json"] + sorted((MOD / "config" / "profiles").glob("*.json"))
# Game assemblies whose members the mod reflects into. Unity/system assemblies are only used
# for type resolution (FindType of UnityEngine.* names).
GAME_ASSEMBLIES = ["Ifz.dll", "MapOperator.dll", "Assembly-CSharp.dll", "Assembly-CSharp-firstpass.dll",
                   "JutsuGamesConfig.dll"]
# Members used without a string literal next to their type (constructors, shells).
EXTRA_MEMBERS = [
    ("Gameplay.GameResources.MainResourcesContainer", ".ctor"),
    ("Controllers.StockroomsController", ".ctor"),
    ("Controllers.StockroomsController", "CanStoreResource"),
    ("Gameplay.Production.ProductionWork", "IsTooColdToFarm"),
    ("Gameplay.Production.ProductionWork", "IsTooHotToFarm"),
    ("Gameplay.ObjectOnMap.MapObjectValidator", "IsInWater"),
    ("Gameplay.ObjectOnMap.MapObjectValidator", "GetBoundingBox"),
    ("Controllers.Weather.WeatherController", "get_CurrentTemperature"),
]
# These ownership and persistence boundaries are mandatory even on the first baseline. A missing
# reflection target must not silently disappear from the discovered member set.
REQUIRED_NATIVE_MEMBERS = [
    ("Controllers.CharacterLogic.CitizensController", "AddCitizen"),
    ("Controllers.CharacterLogic.CitizensController", "MakeBabies"),
    ("Controllers.CharacterLogic.CitizensController", "ConsumeMedicine"),
    ("Controllers.CharacterLogic.CitizensController", "SpawnChild"),
    ("Gameplay.Units.Player.Workers.WorkersController", "CreateWorker"),
    ("Gameplay.Units.Player.Workers.WorkersController", "CreateNewWorkers"),
    ("Gameplay.Units.Characters.CharactersConverter", "ConvertToWorker"),
    ("Gameplay.Units.Characters.CharactersConverter", "ConvertToSoldier"),
    ("Gameplay.Units.Characters.CharactersConverter", "_stockroomsController"),
    ("Gameplay.Units.Workers.WorkSystem.WorkController", "AssignWorker"),
    ("Gameplay.Units.Workers.WorkSystem.WorkController", "GetWorkerForSquad"),
    ("Gameplay.Units.Player.Workers.WorkSystem.WorkBase", "AddWorker"),
    ("Gameplay.Units.Workers.WorkSystem.WorksPriorityManager", "FindWork"),
    ("Gameplay.Units.Workers.WorkSystem.WorksPriorityManager", "GetLeastNeededWorker"),
    ("Gameplay.Units.Workers.WorkSystem.WorksPriorityManager", "RealignWorkers"),
    ("Gameplay.Units.Workers.WorkSystem.WorksPriorityManager", "_prioritiesWorks"),
    ("Gameplay.Units.Workers.WorkSystem.PriorityWorkGroup", "_works"),
    ("Gameplay.Units.Workers.WorkSystem.PriorityWorkGroup", "_stockroomsController"),
    ("Gameplay.Buildings.HouseAssigner", "AssignHouse"),
    ("Gameplay.Buildings.HouseRequest", "AssignFoundHouse"),
    ("Gameplay.Buildings.HouseRequest", "_character"),
    ("Gameplay.Buildings.HouseRequest", "_houseAssigner"),
    ("Gameplay.Units.Player.HouseData", "AssignHouse"),
    ("Gameplay.Units.Player.HouseData", "_character"),
    ("Gameplay.Units.SquadsCreator", "GetCharactersForSquad"),
    ("Gameplay.Units.SquadsCreator", "GetWorkersForReplenish"),
    ("Gameplay.Units.SquadsCreator", "SelectBestWorkersToSquad"),
    ("Gameplay.Units.SquadsCreator", "ReplenishGroup"),
    ("Gameplay.Units.SquadsCreator", "TransformCiviliansToSquadAtBuilding"),
    ("Gameplay.Units.FoodConsuming.FoodConsumer", "TryToConsume"),
    ("Gameplay.Units.FoodConsuming.FoodConsumer", "TryToConsumeVaccine"),
    ("Gameplay.Units.FoodConsuming.FoodConsumer", "_owner"),
    ("Controllers.Sickness.CharacterSickness", "TryToConsumeMedicines"),
    ("Gameplay.Units.Characters.Character", "AssignGroup"),
    ("Gameplay.Units.Characters.Character", "DestroyCharacter"),
    ("Gameplay.GameResources.ResourcesContainer", "add_OnResourcesUpdated"),
    ("Gameplay.GameResources.ResourcesContainer", "remove_OnResourcesUpdated"),
    ("Gameplay.GameResources.MainResourcesContainer", "LoadResourceExpirations"),
    ("Gameplay.GameResources.MainResourcesContainer", "GetFoodRationsExpirations"),
    ("Gameplay.GameResources.MainResourcesContainer", "GetMeatRationsExpirations"),
    ("Gameplay.GameResources.MainResourcesContainer", "GetCorpsesRationsExpirations"),
    ("Gameplay.GameResources.MainResourcesContainer", "AddResourceStat"),
    ("Gameplay.GameResources.MainResourcesContainer", "ResourcesProducedInLast24H"),
    ("Gameplay.GameResources.MainResourcesContainer", "ResourcesScavengedInLast24H"),
    ("Gameplay.GameResources.MainResourcesContainer", "ResourcesUsedInLast24H"),
    ("Gameplay.GameResources.MainResourcesContainer", "ResourcesProducedPreviousDay"),
    ("Gameplay.GameResources.MainResourcesContainer", "ResourcesScavengedPreviousDay"),
    ("Gameplay.GameResources.MainResourcesContainer", "ResourcesUsedPreviousDay"),
    ("Controllers.StockroomsController", "RemoveStockroom"),
    ("Controllers.StockroomsController", "OnStockroomCapacityUpdate"),
]
# 0.26.12 expands the demolition flag to include rubble. Production prefers the
# new property and only falls back when it is absent, not when its shape is wrong.
REQUIRED_BOOL_PROPERTY_ALTERNATIVES = [
    ("Gameplay.Buildings.Building", ("IsDemolishedOrRubble", "IsDemolished")),
    ("Gameplay.Rebuilding.Structure", ("IsDemolishedOrRubble", "IsDemolished")),
]
# Types whose whole instance-field list matters (NetTreasury builds an uninitialised shell
# of StockroomsController: a new reference field is a new thing that can be null).
FIELD_SHAPES = ["Controllers.StockroomsController", "Gameplay.GameResources.MainResourcesContainer"]


# ------------------------------------------------------------------ metadata reader

class Assembly:
    """Minimal ECMA-335 reader: types, fields, methods (with signatures), properties."""

    PRIM = {1: "void", 2: "bool", 3: "char", 4: "sbyte", 5: "byte", 6: "short", 7: "ushort",
            8: "int", 9: "uint", 0xA: "long", 0xB: "ulong", 0xC: "float", 0xD: "double",
            0xE: "string", 0x16: "TypedRef", 0x18: "IntPtr", 0x19: "UIntPtr", 0x1C: "object"}

    def __init__(self, path):
        self.d = Path(path).read_bytes()
        d = self.d
        pe = struct.unpack_from("<I", d, 0x3C)[0]
        nsec = struct.unpack_from("<H", d, pe + 6)[0]
        opt = struct.unpack_from("<H", d, pe + 20)[0]
        o = pe + 24
        magic = struct.unpack_from("<H", d, o)[0]
        dd = o + (96 if magic == 0x10B else 112)
        cli_rva = struct.unpack_from("<I", d, dd + 14 * 8)[0]
        if not cli_rva:
            raise ValueError("not a managed assembly")
        self.secs = []
        so = o + opt
        for i in range(nsec):
            vs, va, rs, rp = struct.unpack_from("<IIII", d, so + i * 40 + 8)
            self.secs.append((va, vs, rp, rs))
        cli = self._off(cli_rva)
        md_rva = struct.unpack_from("<I", d, cli + 8)[0]
        m = self._off(md_rva)
        vlen = struct.unpack_from("<I", d, m + 12)[0]
        p = m + 16 + vlen
        nstreams = struct.unpack_from("<H", d, p + 2)[0]
        p += 4
        self.streams = {}
        for _ in range(nstreams):
            off, size = struct.unpack_from("<II", d, p)
            p += 8
            e = d.index(b"\0", p)
            name = d[p:e].decode()
            p = (e + 4) & ~3
            self.streams[name] = (m + off, size)
        self._tables()

    def _off(self, rva):
        for va, vs, rp, rs in self.secs:
            if va <= rva < va + max(vs, rs):
                return rva - va + rp
        raise ValueError("rva outside sections")

    def s(self, i):
        o = self.streams["#Strings"][0] + i
        return self.d[o:self.d.index(b"\0", o)].decode("utf-8", "replace")

    def blob(self, i):
        o = self.streams["#Blob"][0] + i
        b = self.d[o]
        if b & 0x80 == 0:
            return self.d[o + 1:o + 1 + b]
        if b & 0xC0 == 0x80:
            n = ((b & 0x3F) << 8) | self.d[o + 1]
            return self.d[o + 2:o + 2 + n]
        n = ((b & 0x1F) << 24) | (self.d[o + 1] << 16) | (self.d[o + 2] << 8) | self.d[o + 3]
        return self.d[o + 4:o + 4 + n]

    def _tables(self):
        d = self.d
        o = (self.streams.get("#~") or self.streams.get("#-"))[0]
        hs = d[o + 6]
        S = 4 if hs & 1 else 2
        G = 4 if hs & 2 else 2
        B = 4 if hs & 4 else 2
        valid = struct.unpack_from("<Q", d, o + 8)[0]
        p = o + 24
        R = [0] * 64
        for i in range(64):
            if valid >> i & 1:
                R[i] = struct.unpack_from("<I", d, p)[0]
                p += 4

        def ix(t):
            return 4 if R[t] >= 0x10000 else 2

        def cx(ts):
            bits = (len(ts) - 1).bit_length()
            mx = max(R[t] if t is not None else 0 for t in ts)
            return 2 if mx < (1 << (16 - bits)) else 4

        TDR = cx([2, 1, 0x1B]); HC = cx([4, 8, 0x17])
        HCA = cx([6, 4, 1, 2, 8, 9, 0xA, 0, 0xE, 0x17, 0x1A, 0x11, 0x1B, 0x20, 0x23, 0x26, 0x27,
                  0x28, 0x2A, 0x2C, 0x2B])
        HFM = cx([4, 8]); HDS = cx([2, 6, 0x20]); MRP = cx([2, 1, 0x1A, 6, 0x1B]); HS = cx([0x14, 0x17])
        MDO = cx([6, 0xA]); MF = cx([4, 6]); IMPL = cx([0x26, 0x23, 0x27]); CAT = cx([None, None, 6, 0xA, None])
        RS = cx([0, 0x1A, 0x23, 1]); TOMD = cx([2, 6])
        sch = {0: [2, S, G, G, G], 1: [RS, S, S], 2: [4, S, S, TDR, ix(4), ix(6)], 3: [ix(4)], 4: [2, S, B],
               5: [ix(6)], 6: [4, 2, 2, S, B, ix(8)], 7: [ix(8)], 8: [2, 2, S], 9: [ix(2), TDR],
               0xA: [MRP, S, B], 0xB: [2, HC, B], 0xC: [HCA, CAT, B], 0xD: [HFM, B], 0xE: [2, HDS, B],
               0xF: [2, 4, ix(2)], 0x10: [4, ix(4)], 0x11: [B], 0x12: [ix(2), ix(0x14)], 0x13: [ix(0x14)],
               0x14: [2, S, TDR], 0x15: [ix(2), ix(0x17)], 0x16: [ix(0x17)], 0x17: [2, S, B],
               0x18: [2, ix(6), HS], 0x19: [ix(2), MDO, MDO], 0x1A: [S], 0x1B: [B], 0x1C: [2, MF, S, ix(0x1A)],
               0x1D: [4, ix(4)], 0x1E: [4, 4], 0x1F: [4], 0x20: [4, 2, 2, 2, 2, 4, B, S, S], 0x21: [4],
               0x22: [4, 4, 4], 0x23: [2, 2, 2, 2, 4, B, S, S, B], 0x24: [4, ix(0x23)],
               0x25: [4, 4, 4, ix(0x23)], 0x26: [4, S, B], 0x27: [4, 4, S, S, IMPL], 0x28: [4, 4, S, IMPL],
               0x29: [ix(2), ix(2)], 0x2A: [2, 2, TOMD, S], 0x2B: [MDO, B], 0x2C: [ix(0x2A), TDR]}
        self.T = {}
        for t in range(64):
            if not R[t]:
                continue
            cols = sch[t]
            rows = []
            for _ in range(R[t]):
                row = []
                for c in cols:
                    row.append(struct.unpack_from("<H" if c == 2 else "<I", d, p)[0])
                    p += c
                rows.append(row)
            self.T[t] = rows
        self._nest = {r[0] - 1: r[1] - 1 for r in self.T.get(0x29, [])}

    def tdname(self, i):
        r = self.T[2][i]
        n, ns = self.s(r[1]), self.s(r[2])
        if i in self._nest:
            return self.tdname(self._nest[i]) + "/" + n
        return (ns + "." if ns else "") + n

    def tdr(self, ci):
        tag, i = ci & 3, ci >> 2
        if i == 0:
            return ""
        if tag == 0:
            return self.tdname(i - 1)
        if tag == 1:
            r = self.T[1][i - 1]
            ns = self.s(r[2])
            return (ns + "." if ns else "") + self.s(r[1])
        if tag == 2:
            return self.sig_type(self.blob(self.T[0x1B][i - 1][0]), 0)[0]
        return "?"

    @staticmethod
    def cu(b, p):
        x = b[p]
        if x & 0x80 == 0:
            return x, p + 1
        if x & 0xC0 == 0x80:
            return ((x & 0x3F) << 8) | b[p + 1], p + 2
        return ((x & 0x1F) << 24) | (b[p + 1] << 16) | (b[p + 2] << 8) | b[p + 3], p + 4

    def sig_type(self, b, p):
        e = b[p]
        p += 1
        if e in self.PRIM:
            return self.PRIM[e], p
        if e in (0x11, 0x12):
            ci, p = self.cu(b, p)
            return self.tdr(ci), p
        if e in (0x0F, 0x10, 0x1D):
            t, p = self.sig_type(b, p)
            return t + {0x0F: "*", 0x10: "&", 0x1D: "[]"}[e], p
        if e == 0x14:
            t, p = self.sig_type(b, p)
            rank, p = self.cu(b, p)
            n, p = self.cu(b, p)
            for _ in range(n):
                _, p = self.cu(b, p)
            n, p = self.cu(b, p)
            for _ in range(n):
                _, p = self.cu(b, p)
            return t + "[" + "," * (rank - 1) + "]", p
        if e == 0x15:
            t, p = self.sig_type(b, p)
            n, p = self.cu(b, p)
            args = []
            for _ in range(n):
                a, p = self.sig_type(b, p)
                args.append(a)
            return t + "<" + ",".join(args) + ">", p
        if e in (0x13, 0x1E):
            n, p = self.cu(b, p)
            return ("!" if e == 0x13 else "!!") + str(n), p
        if e in (0x1F, 0x20):
            _, p = self.cu(b, p)
            return self.sig_type(b, p)
        if e in (0x41, 0x45):
            return self.sig_type(b, p)
        if e == 0x1B:
            return "fnptr", len(b)
        return "e%x" % e, p

    def method_sig(self, b):
        p = 1 if not (b[0] & 0x10) else self.cu(b, 1)[1]
        n, p = self.cu(b, p)
        ret, p = self.sig_type(b, p)
        params = []
        for _ in range(n):
            t, p = self.sig_type(b, p)
            params.append(t)
        return ret, params

    def model(self):
        T = self.T
        tds = T.get(2, [])
        nf, nm, npar = len(T.get(4, [])), len(T.get(6, [])), len(T.get(8, []))
        prop_map = sorted((r[0] - 1, r[1] - 1) for r in T.get(0x15, []))
        prop_start = dict(prop_map)
        prop_next = {}
        for k, (owner, start) in enumerate(prop_map):
            prop_next[owner] = prop_map[k + 1][1] if k + 1 < len(prop_map) else len(T.get(0x17, []))
        out = {}
        for i, r in enumerate(tds):
            name = self.tdname(i)
            fs, fe = r[4] - 1, (tds[i + 1][4] - 1) if i + 1 < len(tds) else nf
            ms, me = r[5] - 1, (tds[i + 1][5] - 1) if i + 1 < len(tds) else nm
            fields = {}
            for j in range(fs, fe):
                fr = T[4][j]
                fields[self.s(fr[1])] = {"type": self.sig_type(self.blob(fr[2]), 1)[0],
                                         "static": bool(fr[0] & 0x10)}
            methods = {}
            for j in range(ms, me):
                mr = T[6][j]
                ret, params = self.method_sig(self.blob(mr[4]))
                ps, pe = mr[5] - 1, (T[6][j + 1][5] - 1) if j + 1 < nm else npar
                names = [self.s(T[8][k][2]) for k in range(ps, pe) if T[8][k][1] > 0]
                methods.setdefault(self.s(mr[3]), []).append(
                    {"params": params, "names": names, "returns": ret, "static": bool(mr[2] & 0x10)})
            props = {}
            if i in prop_start:
                for j in range(prop_start[i], prop_next[i]):
                    pr = T[0x17][j]
                    sig = self.blob(pr[2])
                    _, q = self.cu(sig, 1)
                    props[self.s(pr[1])] = self.sig_type(sig, q)[0]
            for v in methods.values():
                v.sort(key=lambda m: (len(m["params"]), m["params"]))
            out[name] = {"base": self.tdr(r[3]) if r[3] else "", "fields": fields,
                         "methods": methods, "props": props}
        return out


def load_api(managed, names=GAME_ASSEMBLIES):
    api = {}
    for n in names:
        p = Path(managed) / n
        if p.exists():
            api.update(Assembly(p).model())
    return api


def all_type_names(managed):
    """Every type name in every managed assembly (for FindType resolution)."""
    names = set()
    for p in sorted(Path(managed).glob("*.dll")):
        try:
            a = Assembly(p)
            names.update(a.tdname(i).replace("/", "+") for i in range(len(a.T.get(2, []))))
        except Exception:
            continue
    return names


# ------------------------------------------------------------------ what the mod uses

LIT = re.compile(r'"((?:[^"\\]|\\.)*)"')
NAME = re.compile(r"[A-Za-z_][\w`]*(?:\.[\w`]+)*(?:[/+][\w`]+)?")


def source_literals():
    found = {}
    for f in sorted(SRC.glob("*.cs")):
        text = f.read_text(encoding="utf-8", errors="replace")
        for m in LIT.finditer(text):
            s = m.group(1)
            if NAME.fullmatch(s):
                found.setdefault(s, set()).add(f.name)
    return found


def find_type_literals():
    """FindType("X") names -> files, split by *call site*, not by name.

    A name used as `?? FindType("old")` is a fallback and may legitimately be dead on a new
    build. The same name used as the only lookup somewhere else is NOT covered by that
    exemption. Tracking the two per-site avoids one good fallback masking one bad primary
    (0.26.10: NetUnits fell back to Gameplay.Units.Character while NetLabor used it alone,
    leaving NetLabor.Bind() permanently unbound and the compat gate silently green).
    """
    out, fallbacks, primaries = {}, set(), set()
    for f in sorted(SRC.glob("*.cs")):
        text = f.read_text(encoding="utf-8", errors="replace")
        for m in re.finditer(r'(\?\?\s*)?(?:ReflectionUtil\.)?FindType\(\s*"([^"]+)"\s*\)', text):
            name = m.group(2)
            out.setdefault(name, set()).add(f.name)
            (fallbacks if m.group(1) else primaries).add(name)
    return out, fallbacks, primaries


def member_of(api, type_name, member):
    """Signature record for type.member, walking base types. None when missing."""
    t = type_name.replace("+", "/")
    seen = 0
    while t in api and seen < 20:
        v = api[t]
        if member in v["methods"]:
            return {"kind": "method", "owner": t, "overloads": v["methods"][member]}
        if member in v["fields"]:
            return {"kind": "field", "owner": t, "type": v["fields"][member]["type"]}
        if member in v["props"]:
            return {"kind": "property", "owner": t, "type": v["props"][member]}
        t = v["base"]
        seen += 1
    return None


def referenced_pairs(api, lits):
    """(type, member) pairs: a type literal and a member literal in the same source file."""
    by_file = {}
    for s, files in lits.items():
        for f in files:
            by_file.setdefault(f, set()).add(s)
    pairs = set(EXTRA_MEMBERS + REQUIRED_NATIVE_MEMBERS)
    for f, names in by_file.items():
        types = [n for n in names if n.replace("+", "/") in api]
        members = [n for n in names if "." not in n and "/" not in n]
        for t in types:
            for m in members:
                if member_of(api, t, m) is not None:
                    pairs.add((t.replace("+", "/"), m))
    return sorted(pairs)


def check_required_members(api, pairs=None):
    required = REQUIRED_NATIVE_MEMBERS if pairs is None else pairs
    return ["required native member missing: " + t + "::" + m
            for t, m in required if member_of(api, t, m) is None]


def check_native_alternatives(api):
    """Validate the first present alias; return errors and verified baseline keys."""
    errors, verified = [], set()
    for type_name, aliases in REQUIRED_BOOL_PROPERTY_ALTERNATIVES:
        for name in aliases:
            rec = member_of(api, type_name, name)
            if rec is not None:
                break
        else:
            errors.append("required native bool property missing: " + type_name + "::"
                          + " or ".join(aliases))
            continue
        getters = api[rec["owner"]]["methods"].get("get_" + name, [])
        if (rec["kind"] != "property" or rec["type"] != "bool"
                or not any(g["params"] == [] and g["returns"] == "bool" and not g["static"]
                           for g in getters)):
            errors.append("required native bool property invalid: " + type_name + "::" + name
                          + " (expected readable instance property bool)")
            continue
        verified.update(type_name + "::" + alias for alias in aliases)
    return errors, verified


def snapshot(api, lits, tracked_members=()):
    pairs = set(referenced_pairs(api, lits))
    pairs.update((type_name, name) for type_name, aliases in REQUIRED_BOOL_PROPERTY_ALTERNATIVES
                 for name in aliases)
    # A source refactor can move type/member literals into different files. Keep
    # reading every baseline target from the assembly instead of treating an
    # undiscovered pair as a removed native API. Actual removals still yield None.
    pairs.update(tuple(key.split("::", 1)) for key in tracked_members)
    members = {}
    for t, m in sorted(pairs):
        rec = member_of(api, t, m)
        members[t + "::" + m] = rec
    shapes = {}
    for t in FIELD_SHAPES:
        if t in api:
            shapes[t] = {k: v["type"] for k, v in api[t]["fields"].items() if not v["static"]}
    return {"members": members, "field_shapes": shapes}


def game_version(game_or_managed):
    """Application.version string stored in globalgamemanagers, when a game folder is known."""
    p = Path(game_or_managed)
    for cand in (p / "Infection Free Zone_Data" / "globalgamemanagers",
                 p.parent / "globalgamemanagers"):
        if cand.exists():
            m = re.search(rb"\d+\.\d+\.\d+\.\d+ \d+ [A-Z]+|\d+\.\d+\.\d+\.\d+", cand.read_bytes())
            if m:
                return m.group(0).decode()
    stamp = p / "GAME_VERSION.txt"
    return stamp.read_text(encoding="utf-8").strip() if stamp.exists() else "?"


# ------------------------------------------------------------------ checks

def resolve_path_field(api, type_name, path):
    """ConfigOverrides fields can be 'list[].member'; walk element types."""
    t = type_name.replace("+", "/")
    for part in path.split("."):
        is_list = part.endswith("[]")
        name = part[:-2] if is_list else part
        rec = member_of(api, t, name)
        if rec is None or rec["kind"] == "method":
            return False
        ft = rec["type"]
        if is_list:
            m = re.search(r"<(.+)>$", ft)
            ft = m.group(1) if m else ft.rstrip("[]")
            ft = ft[:-2] if ft.endswith("[]") else ft
        t = ft
    return True


def check_configs(api, type_names):
    errors = []
    for cfg_path in CONFIGS:
        if not cfg_path.exists():
            continue
        cfg = json.loads(cfg_path.read_text(encoding="utf-8-sig"))
        label = cfg_path.relative_to(ROOT).as_posix()

        def known(t):
            return t.replace("+", "/") in api or t in type_names

        for o in cfg.get("ConfigOverrides", []):
            if not known(o["Type"]):
                errors.append("%s: override type %s missing" % (label, o["Type"]))
            elif o["Type"].replace("+", "/") in api and not resolve_path_field(api, o["Type"], o["Field"]):
                errors.append("%s: override field %s.%s missing" % (label, o["Type"], o["Field"]))
        rules = list(cfg.get("HarmonyPatches", [])) + list(cfg.get("Performance", {}).get("FrameSkips", []))
        for r in rules:
            if not known(r["Type"]):
                errors.append("%s: patch type %s missing" % (label, r["Type"]))
            elif r["Type"].replace("+", "/") in api and member_of(api, r["Type"], r["Method"]) is None:
                errors.append("%s: patch target %s.%s missing" % (label, r["Type"], r["Method"]))
    return errors


def fmt(rec):
    if rec is None:
        return "MISSING"
    if rec["kind"] == "method":
        return " | ".join("(" + ", ".join("%s %s" % (t, n) for t, n in
                                          zip(o["params"], o["names"] + [""] * len(o["params"]))).strip()
                          + ") -> " + o["returns"] for o in rec["overloads"])
    return rec["kind"] + " " + rec["type"]


def compare(base, now, lits, verified_alternatives=()):
    problems = []
    for key, old in base.get("members", {}).items():
        new = now["members"].get(key)
        if old is None:
            continue            # was absent in the baseline game: nothing of ours can break
        # Only the explicitly validated aliases may migrate between supported
        # game builds. Other targets and malformed baseline records still compare.
        if key in verified_alternatives and old["kind"] == "property" and old["type"] == "bool":
            continue
        if json.dumps(old, sort_keys=True) != json.dumps(new, sort_keys=True):
            t, m = key.split("::", 1)
            files = sorted(lits.get(m, set()) | lits.get(t, set()) | lits.get(t.replace("/", "+"), set()))
            problems.append({"member": key, "was": fmt(old), "now": fmt(new), "files": files})
    for t, fields in base.get("field_shapes", {}).items():
        new = now["field_shapes"].get(t, {})
        if fields != new:
            added = sorted(set(new) - set(fields))
            removed = sorted(set(fields) - set(new))
            problems.append({"member": t + " (instance fields)",
                             "was": "removed: " + ", ".join(removed) if removed else "",
                             "now": "added: " + ", ".join("%s %s" % (new[a], a) for a in added),
                             "files": ["NetTreasury.cs"]})
    return problems


def supported_profiles(base):
    """All exact game-build profiles accepted by the compatibility gate."""
    if not base:
        return []
    primary = {key: base[key] for key in ("game_version", "members", "field_shapes") if key in base}
    profiles = [primary]
    for item in base.get("supported_builds", []):
        if isinstance(item, dict) and "members" in item:
            profiles.append({key: item[key] for key in ("game_version", "members", "field_shapes") if key in item})
    return profiles


def tracked_member_keys(base):
    keys = set()
    for profile in supported_profiles(base):
        keys.update(profile.get("members", {}).keys())
    return tuple(sorted(keys))


def compare_supported(base, now, lits, verified_alternatives=()):
    """Compare against each supported exact build; one complete match is a pass."""
    best = None
    for profile in supported_profiles(base):
        problems = compare(profile, now, lits, verified_alternatives)
        if not problems:
            return [], profile
        if best is None or len(problems) < len(best[0]):
            best = (problems, profile)
    return best if best is not None else ([], None)


def api_diff(old_dir, new_dir):
    a, b = load_api(old_dir), load_api(new_dir)
    noise = re.compile(r"<|\$|__\d|DisplayClass|PrivateImplementationDetails")
    lines = []
    for t in sorted(set(a) - set(b)):
        if not noise.search(t):
            lines.append("- type " + t)
    for t in sorted(set(b) - set(a)):
        if not noise.search(t):
            lines.append("+ type " + t)
    for t in sorted(set(a) & set(b)):
        if noise.search(t):
            continue
        x, y = a[t], b[t]
        if x["base"] != y["base"]:
            lines.append("~ base %s: %s -> %s" % (t, x["base"], y["base"]))
        for kind in ("fields", "methods", "props"):
            for m in sorted(set(x[kind]) | set(y[kind])):
                if noise.search(m):
                    continue
                if json.dumps(x[kind].get(m), sort_keys=True) != json.dumps(y[kind].get(m), sort_keys=True):
                    sign = "-" if m not in y[kind] else "+" if m not in x[kind] else "~"
                    lines.append("%s %s %s::%s" % (sign, kind[:-1], t, m))
    return lines


def main(argv=None):
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument("--game", type=Path, help="read the installed game's Managed folder directly")
    ap.add_argument("--managed", type=Path, default=MANAGED)
    ap.add_argument("--update-baseline", action="store_true")
    ap.add_argument("--diff", nargs=2, metavar=("OLD", "NEW"))
    args = ap.parse_args(argv)

    if args.diff:
        lines = api_diff(*args.diff)
        print("\n".join(lines))
        print("%d API differences" % len(lines))
        return 0

    managed = args.managed
    version_src = managed
    if args.game:
        managed = args.game / "Infection Free Zone_Data" / "Managed"
        version_src = args.game
    if not (managed / "Ifz.dll").exists():
        print("Ifz.dll not found in", managed)
        return 2
    version = game_version(version_src)
    print("game build:", version, "|", managed)

    api = load_api(managed)
    lits = source_literals()
    base = json.loads(BASELINE.read_text(encoding="utf-8")) if BASELINE.exists() else None
    now = snapshot(api, lits, tracked_member_keys(base) if base is not None else ())
    now["game_version"] = version

    type_names = all_type_names(managed)
    alternative_errors, verified_alternatives = check_native_alternatives(api)
    errors = check_configs(api, type_names) + check_required_members(api) + alternative_errors

    if not args.update_baseline and base is not None:
        problems, matched = compare_supported(base, now, lits, verified_alternatives)
        print("baseline: game", base.get("game_version", "?"), "| %d supported builds | %d members tracked"
              % (len(supported_profiles(base)), len(base["members"])))
        if matched is not None:
            print("matched supported game profile:", matched.get("game_version", "?"))
        if not args.game and version != base.get("game_version"):
            print("note: binaries/managed is %s, the baseline is %s - if the game was updated,\n"
                  "      run  python tools/refresh_game.py  first (or pass --game to read it directly)"
                  % (version if version != "?" else "an unstamped older copy", base.get("game_version")))
        for p in problems:
            print("CHANGED  %s\n    was: %s\n    now: %s\n    used in: %s"
                  % (p["member"], p["was"], p["now"], ", ".join(p["files"]) or "?"))
            errors.append("signature changed: " + p["member"])
    elif not args.update_baseline:
        print("no baseline yet - run with --update-baseline once the build is verified")

    literals, fallbacks, primaries = find_type_literals()
    unresolved = sorted(n for n in literals if n not in type_names
                        and n.replace("+", "/") not in api
                        and not n.startswith(("Ifz.", "IFZ.ModPack.")))
    primary = [n for n in unresolved if n in primaries]
    if primary:
        print("FAIL: %d primary FindType names resolve in no assembly of this build "
              "(the code behind them does not run):" % len(primary))
        for n in primary:
            print("    %s  <- %s" % (n, ", ".join(sorted(literals[n]))))
        # A primary lookup that never resolves is a silent feature kill at runtime, not a
        # cosmetic warning: refuse to call the tree compatible until it is fixed or guarded.
        errors.extend("unresolved primary FindType: " + n for n in primary)
    dead = [n for n in unresolved if n in fallbacks and n not in primaries]
    if dead:
        print("info: %d legacy fallback names do not resolve (expected): %s"
              % (len(dead), ", ".join(dead)))

    if args.update_baseline and not errors:
        if base is not None:
            previous = supported_profiles(base)
            current_key = json.dumps({key: now.get(key) for key in ("game_version", "members", "field_shapes")},
                                     sort_keys=True)
            preserved = []
            seen = set()
            for profile in previous:
                key = json.dumps(profile, sort_keys=True)
                if key == current_key or key in seen:
                    continue
                seen.add(key)
                preserved.append(profile)
            if preserved:
                now["supported_builds"] = preserved
        BASELINE.write_text(json.dumps(now, indent=1, ensure_ascii=False, sort_keys=True), encoding="utf-8")
        print("baseline written:", BASELINE.relative_to(ROOT), "(%d members)" % len(now["members"]))

    for e in errors:
        print("FAIL  " + e)
    print("COMPAT: " + ("PASS" if not errors else "FAIL (%d)" % len(errors)))
    return 0 if not errors else 1


if __name__ == "__main__":
    sys.exit(main())
