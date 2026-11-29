#!/usr/bin/env python3
"""In-game overlay layout oracle — HUD, verb buttons, decision plate.

ui_preview.py only understands MenuInject/NetMenus (menu panels drawn with absolute
coordinates). The gameplay overlays are built through `Rect(go, anchorMin, anchorMax,
pivot, pos, size)` and therefore have no "x,y" anywhere in the source, which is
exactly why nobody checked them.

This tool reads the real `Rect(...)` calls out of ModPackHud.cs, resolves the
expressions against the values in modpack.json, and lays every overlay out on a
1280x720 and a 1920x1080 canvas. It then reports overlaps between overlays and
anything that leaves the screen.

Run:
    python modpack/tools/ui_game_preview.py
Output:
    modpack/tools/ui-game-preview.html
Exit code 1 when an audit fails, so the regression can gate on it.
"""
import ast
import html
import json
import os
import re
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.abspath(os.path.join(HERE, ".."))
SRC = os.path.join(ROOT, "src", "ModPackHud.cs")
PATCHES = os.path.join(ROOT, "src", "NetPatches.cs")
CFG = os.path.join(ROOT, "config", "modpack.json")

# Rect() argument order, after the GameObject.
PARAMS = ["aminx", "aminy", "amaxx", "amaxy",
          "pivotx", "pivoty", "posx", "posy", "sizex", "sizey"]

# Which node each Rect() call lays out, in source order, and its parent.
# The files build exactly these; a change in that shape must be reviewed here.
LAYOUT = [
    ("panel", "root", "HUD 底板"),
    ("hudlabel", "panel", "HUD 文字"),
    ("decision", "root", "诉求弹窗底板"),
    ("accent", "decision", "诉求左侧竖条"),
    ("decisionlabel", "decision", "诉求文字"),
    ("action", "root", "动作按钮 1"),
    ("actionlabel", "action", "按钮 1 文字"),
    ("action2", "root", "动作按钮 2"),
    ("action2label", "action2", "按钮 2 文字"),
]

# 自检页是一整页，排序在 HUD 之上，压住别的东西是设计而不是缺陷。
BOARD_LAYOUT = [
    ("boardbg", "root", "自检页底板"),
    ("boardlabel", "root", "自检页文字"),
]
BOARD_COVERS = {"boardbg", "boardlabel"}


def split_args(text):
    """Split on commas that are not inside parentheses."""
    out, depth, start = [], 0, 0
    for i, ch in enumerate(text):
        if ch in "([":
            depth += 1
        elif ch in ")]":
            depth -= 1
        elif ch == "," and depth == 0:
            out.append(text[start:i].strip())
            start = i + 1
    out.append(text[start:].strip())
    return out


def rect_calls(src):
    """Every Rect( ... ) call in source order, as raw argument strings.
    The `private static void Rect(...)` declaration is not a call."""
    calls = []
    for m in re.finditer(r"(?<![A-Za-z_])Rect\(", src):
        if src[max(0, m.start() - 12):m.start()].rstrip().endswith("void"):
            continue
        depth, i = 0, m.end() - 1
        while i < len(src):
            if src[i] == "(":
                depth += 1
            elif src[i] == ")":
                depth -= 1
                if depth == 0:
                    break
            i += 1
        calls.append(split_args(src[m.end():i]))
    return calls


def evaluate(expr, symbols):
    """Tiny whitelist evaluator: numbers, named symbols, + - * /, Math.Max/Min."""
    # C# float literals carry an `f` suffix (0f, 80f); Python does not.
    expr = re.sub(r"(?<=[0-9])f(?![A-Za-z0-9_])", "", expr.strip())
    # `section.ScreenX` is a member access, not a Python name: paste the configured
    # value in first, longest key first so `section.Width` cannot eat `section.W…`.
    for key in sorted(symbols, key=len, reverse=True):
        expr = expr.replace(key, "(%s)" % repr(float(symbols[key])))
    tree = ast.parse(expr, mode="eval").body

    def walk(node):
        if isinstance(node, ast.Constant) and isinstance(node.value, (int, float)):
            return float(node.value)
        if isinstance(node, ast.Name):
            if node.id in symbols:
                return float(symbols[node.id])
            raise KeyError("unknown symbol: " + node.id)
        if isinstance(node, ast.UnaryOp) and isinstance(node.op, ast.USub):
            return -walk(node.operand)
        if isinstance(node, ast.BinOp):
            a, b = walk(node.left), walk(node.right)
            if isinstance(node.op, ast.Add):
                return a + b
            if isinstance(node.op, ast.Sub):
                return a - b
            if isinstance(node.op, ast.Mult):
                return a * b
            if isinstance(node.op, ast.Div):
                return a / b
            raise ValueError("operator not allowed: " + type(node.op).__name__)
        if isinstance(node, ast.Call):
            fn = node.func
            name = getattr(fn, "attr", "")
            if name == "Max" and len(node.args) == 2:
                return max(walk(node.args[0]), walk(node.args[1]))
            if name == "Min" and len(node.args) == 2:
                return min(walk(node.args[0]), walk(node.args[1]))
            raise ValueError("call not allowed")
        raise ValueError("expression not allowed: " + type(node).__name__)

    return walk(tree)


def config_values():
    cfg = json.load(open(CFG, encoding="utf-8"))
    hud = cfg.get("Hud", {})
    return {
        "section.ScreenX": float(hud.get("ScreenX", 12.0)),
        "section.ScreenY": float(hud.get("ScreenY", 12.0)),
        "section.Width": float(hud.get("Width", 430.0)),
        "section.Height": float(hud.get("Height", 56.0)),
        "DecisionBaseY": 170.0,
        "hudH": max(96.0, float(hud.get("Height", 56.0))),
    }


def place(call, parent_rect, screen):
    """Resolve one Rect() call against its parent rect (x, y, w, h, from bottom-left)."""
    raw = call[1:]
    if len(raw) != 10:
        raise ValueError("Rect() takes 10 numbers after the target, got %d" % len(raw))
    v = [evaluate(x, SYMBOLS) for x in raw]
    a = dict(zip(PARAMS, v))
    pw, ph = parent_rect[2], parent_rect[3]
    w = (a["amaxx"] - a["aminx"]) * pw + a["sizex"]
    h = (a["amaxy"] - a["aminy"]) * ph + a["sizey"]
    # uGUI measures anchoredPosition from the CENTRE of the anchor span: when the axis
    # is stretched (anchorMin != anchorMax) posX=0 means "centred", not "pinned to min".
    refx = (a["aminx"] + a["amaxx"]) * 0.5
    refy = (a["aminy"] + a["amaxy"]) * 0.5
    x = parent_rect[0] + refx * pw + a["posx"] - a["pivotx"] * w
    y = parent_rect[1] + refy * ph + a["posy"] - a["pivoty"] * h
    return (x, y, w, h)


def method_body(src, name):
    """Text inside `static void name()` — brace matched, so multi-line calls are kept."""
    m = re.search(r"static\s+void\s+" + re.escape(name) + r"\s*\(\s*\)", src)
    if not m:
        return ""
    depth, started = 0, False
    for i in range(m.end(), len(src)):
        if src[i] == "{":
            depth += 1
            started = True
        elif src[i] == "}":
            depth -= 1
            if started and depth == 0:
                return src[m.end():i]
    return ""


def class_block(src, name):
    i = src.find("class " + name)
    return "" if i < 0 else src[i:]


def layout(calls, table, screen_w, screen_h):
    # 2026-11-29: 自建 UI 已全部撤掉，源码里不再有 Rect() 调用。
    # 没有控件可量时返回空布局，让工具正常出图并报告 0 个浮层。
    if not calls:
        return []
    if len(calls) != len(table):
        raise SystemExit("Rect() 调用数变了（%d != %d）——先更新本工具的 LAYOUT 表"
                         % (len(calls), len(table)))
    rects = {"root": (0.0, 0.0, float(screen_w), float(screen_h))}
    out = []
    for (name, parent, label), call in zip(table, calls):
        r = place(call, rects[parent], (screen_w, screen_h))
        rects[name] = r
        out.append(dict(name=name, parent=parent, label=label,
                        x=r[0], y=r[1], w=r[2], h=r[3]))
    return out


def overlap(a, b):
    ox = min(a["x"] + a["w"], b["x"] + b["w"]) - max(a["x"], b["x"])
    oy = min(a["y"] + a["h"], b["y"] + b["h"]) - max(a["y"], b["y"])
    return ox, oy


# Nodes allowed to sit inside another one; everything else overlapping is a defect.
NESTED = {("hudlabel", "panel"), ("accent", "decision"), ("decisionlabel", "decision"),
          ("actionlabel", "action"), ("action2label", "action2"),
          ("boardlabel", "boardbg")}


def audit(nodes, screen_w, screen_h):
    issues = []
    for n in nodes:
        if n["x"] < -0.5 or n["y"] < -0.5 or \
           n["x"] + n["w"] > screen_w + 0.5 or n["y"] + n["h"] > screen_h + 0.5:
            issues.append("OUT OF SCREEN: %s %.0fx%.0f at (%.0f,%.0f)"
                          % (n["label"], n["w"], n["h"], n["x"], n["y"]))
    for i in range(len(nodes)):
        for j in range(i + 1, len(nodes)):
            a, b = nodes[i], nodes[j]
            if (a["name"], b["name"]) in NESTED or (b["name"], a["name"]) in NESTED:
                continue
            # 自检页是压在最上面的一整页，被它盖住不算缺陷。
            if a["name"] in BOARD_COVERS or b["name"] in BOARD_COVERS:
                continue
            ox, oy = overlap(a, b)
            if ox > 1 and oy > 1:
                issues.append("OVERLAP %.0fx%.0f: %s + %s"
                              % (ox, oy, a["label"], b["label"]))
    # 子控件必须装在父控件里，否则「看起来没重叠」也可能压在父框外面。
    by_name = {n["name"]: n for n in nodes}
    for child, parent in NESTED:
        # 官方界面路线下自建浮层已清零，这些嵌套关系不再存在；跳过即可。
        if child not in by_name or parent not in by_name:
            continue
        c, p = by_name[child], by_name[parent]
        if c["x"] < p["x"] - 0.5 or c["y"] < p["y"] - 0.5 or \
           c["x"] + c["w"] > p["x"] + p["w"] + 0.5 or c["y"] + c["h"] > p["y"] + p["h"] + 0.5:
            issues.append("CHILD ESCAPES PARENT: %s 超出 %s" % (c["label"], p["label"]))
    return issues


def svg(nodes, screen_w, screen_h, issues):
    scale = 480.0 / screen_w
    W, H = int(screen_w * scale), int(screen_h * scale)
    parts = ['<svg xmlns="http://www.w3.org/2000/svg" width="%d" height="%d" '
             'viewBox="0 0 %d %d" style="background:#1b232c;border-radius:6px">'
             % (W, H, W, H)]
    parts.append('<text x="10" y="20" fill="#7f97a8" font-size="12" '
                 'font-family="sans-serif">%dx%d</text>' % (screen_w, screen_h))
    for n in nodes:
        # Unity y grows up; SVG y grows down.
        x = n["x"] * scale
        y = (screen_h - n["y"] - n["h"]) * scale
        w, h = n["w"] * scale, n["h"] * scale
        fill = {"panel": "#0b1016", "hudlabel": "#1c2a36", "decision": "#0b1016",
                "accent": "#e0b64a", "decisionlabel": "#1c2a36",
                "action": "#2a4763", "action2": "#4d3826",
                "boardbg": "#0b1016", "boardlabel": "#1e2833"}.get(n["name"], "#333")
        parts.append('<rect x="%.1f" y="%.1f" width="%.1f" height="%.1f" fill="%s" '
                     'fill-opacity="0.85" stroke="#8fb6d6" stroke-width="1"/>'
                     % (x, y, w, h, fill))
        parts.append('<text x="%.1f" y="%.1f" fill="#cfe0ec" font-size="10" '
                     'font-family="sans-serif">%s</text>'
                     % (x + 3, y + 12, html.escape(n["label"])))
    parts.append("</svg>")
    return "\n".join(parts)


def main():
    chunks = ["<!doctype html><meta charset='utf-8'><title>IFZ 游戏内 UI 布局</title>",
              "<style>body{background:#0a0d11;color:#cfe0ec;font-family:sans-serif;"
              "margin:16px}h2{color:#8fb6d6}pre{background:#111820;padding:10px;"
              "border-radius:6px}.row{display:flex;gap:16px;flex-wrap:wrap}</style>",
              "<h1>游戏内 UI 离线布局</h1>",
              "<p>矩形来自 ModPackHud.cs 里真实的 Rect(锚点…) 调用，配置值读 modpack.json。"
              "这里量的是几何，不是贴图：颜色/字体仍需进游戏确认。</p>"]
    all_issues = []
    overlay_count = 0
    for w, h in ((1280, 720), (1920, 1080)):
        nodes = layout(rect_calls(SRC_TEXT), LAYOUT, w, h)
        nodes += layout(rect_calls(method_body(class_block(PATCHES_TEXT, "BoardPanel"),
                                               "Create")), BOARD_LAYOUT, w, h)
        overlay_count = len(nodes)
        issues = audit(nodes, w, h)
        all_issues += ["[%dx%d] %s" % (w, h, i) for i in issues]
        chunks.append("<h2>%dx%d</h2>" % (w, h))
        chunks.append("<div class='row'>" + svg(nodes, w, h, issues) + "</div>")
        chunks.append("<pre>%s</pre>" %
                      (html.escape("\n".join(issues)) if issues else "几何检查：无越界、无重叠"))
        detail = []
        for n in nodes:
            detail.append("%-14s x=%6.1f y=%6.1f w=%6.1f h=%6.1f  (%s)"
                          % (n["name"], n["x"], n["y"], n["w"], n["h"], n["label"]))
        chunks.append("<pre>" + html.escape("\n".join(detail)) + "</pre>")

    out = os.path.join(HERE, "ui-game-preview.html")
    open(out, "w", encoding="utf-8").write("\n".join(chunks))
    for line in all_issues:
        print("LAYOUT " + line)
    print("PREVIEW %s | overlays=%d | issues=%d"
          % (out, overlay_count, len(all_issues)))
    return 1 if all_issues else 0


SRC_TEXT = open(SRC, encoding="utf-8").read()
PATCHES_TEXT = open(PATCHES, encoding="utf-8").read()
SYMBOLS = config_values()

if __name__ == "__main__":
    sys.exit(main())
