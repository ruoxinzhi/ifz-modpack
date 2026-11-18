"""Stage-4 probe for the 2026-11-18 UI hunt. Read-only: asserts each candidate's
cited site exists and that the claimed divergent predicate is present in source.
Run: python .hunt/evidence/probe_ui_20261118.py
"""
import json
import os
import sys

ROOT = os.path.abspath(os.path.join(os.path.dirname(__file__), "..", ".."))
SRC = os.path.join(ROOT, "modpack", "src")


def read(rel):
    path = os.path.join(SRC, rel)
    if not os.path.isfile(path):
        raise AssertionError("missing file: " + rel)
    with open(path, encoding="utf-8") as fh:
        return fh.read().splitlines()


def has(rel, needle, near=None):
    lines = read(rel)
    hits = [i + 1 for i, line in enumerate(lines) if needle in line]
    if not hits:
        raise AssertionError("%s does not contain %r" % (rel, needle))
    if near is not None and not any(abs(h - near) <= 6 for h in hits):
        raise AssertionError("%s: %r at %s, expected near line %d" % (rel, needle, hits, near))
    return hits


results = []

# C1 — default RoleOff is silently turned into RoleHost at the action site.
hits = has("MenuInject.cs", "StartMode(_draft.Role == NetMenuConfig.RoleOff ? NetMenuConfig.RoleHost", 702)
default = has("NetMenuConfig.cs", "public string Role = RoleOff;", 24)
results.append(("C1 default-singleplayer-forces-host", True,
                "action=%s default=%s" % (hits, default)))

# C2 — stale button name in in-game guide.
hits = has("NetMenus.cs", "点「并开始」", 560)
has("MenuInject.cs", 'BigButton(panel, "开始联机"')
results.append(("C2 stale-button-name", True, "guide=%s" % hits))

# C3 — unconditional success feedback.
hits = has("NetMenus.cs", 'SetText(txt, "✓ 已发送")', 929)
results.append(("C3 unconditional-sent-feedback", True, "sites=%s" % hits))

# C4 — night event expiry hint vs OptionB.
has("NightEvents.cs", "按最麻烦的那种算", 259)
has("NightEvents.cs", "DisturbancePatches.Settle(card.Kind, false", 271)
results.append(("C4 night-expiry-hint", True, "both predicate and expiry branch present"))

# C5 — Text Area is created as a bare GameObject: no RectTransform can exist.
lines = read("MenuInject.cs")
newgo_body = "\n".join(lines[1087:1099])
assert "Activator.CreateInstance(_goType" in newgo_body
assert "typeof(RectTransform)" not in newgo_body
has("MenuInject.cs", 'object area = NewGo("Text Area", go);', 1340)
has("MenuInject.cs", 'SetChecked(input, "textViewport", areaT', 1344)
results.append(("C5 input-textarea-no-recttransform", True,
                "NewGo creates bare GameObject; viewport assigned from its Transform"))

performance = [
    # C6 — decoy per-frame reflection. GameBridge's clock fields ARE cached statically
    # (GameBridge.cs:61-66), so only the IsEmpty Invoke + status string stand.
    ("C6 per-frame-decoy-reflection",
     [("DecoySystem.cs", "SquadAlive()", 328),
      ("DecoySystem.cs", "_isEmpty.Invoke", 407),
      ("DecoySystem.cs", "DecoyControl.StatusLine()", 332)]),
    # C7 — per-tile reflection in load path.
    ("C7 per-tile-reflection",
     [("LoadSpeed.cs", 'cacheType.GetMethod("GetCachePath"', 418),
      ("LoadSpeed.cs", "reads.Add(ReadTile", 343)]),
    # C8 — unbounded IO fan-out.
    ("C8 unbounded-io-fanout",
     [("LoadSpeed.cs", "new List<Task<TileBlob>>(total)", 342),
      ("LoadSpeed.cs", "Task.WhenAll(reads)", 0)]),
    # C9 — per-tick allocation. NetBuild reuses a static List (NetBuild.cs:45), but
    # NetAdopt allocates a fresh List<BuildingOp> on every tick (NetAdopt.cs:298).
    ("C9 per-tick-allocation",
     [("NetPatches.cs", "finishedSites = NetBuild.Tick", 385),
      ("NetAdopt.cs", "var finished = new List<BuildingOp>()", 298)]),
]
for name, checks in performance:
    found = []
    for rel, needle, near in checks:
        try:
            found.extend(has(rel, needle, near if near else None))
        except AssertionError as exc:
            results.append((name, False, str(exc)))
            break
    else:
        results.append((name, True, "lines=%s" % found))

for name, ok, detail in results:
    print(("PROBE-PASS " if ok else "PROBE-FAIL ") + name + " | " + detail)

failed = [n for n, ok, _ in results if not ok]
print("PROBE SUMMARY %d/%d settled" % (len(results) - len(failed), len(results)))
sys.exit(1 if failed else 0)
