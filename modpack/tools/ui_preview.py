#!/usr/bin/env python3
"""Offline UI layout preview — no Unity, no game restart.

Parses the UI-construction calls inside MenuInject.Show() and NetMenus.Open(), then
renders a 1:1 SVG of the panel with every control at its real anchoredPosition/size.
Also reports controls that leave the card bounds or overlap each other.

Run:
    python modpack/tools/ui_preview.py
Output:
    modpack/tools/ui-preview.html   (open in a browser / preview panel)

This is a layout oracle, not a runtime test: it proves geometry and text, not clicks,
fonts or focus. Use it to kill the "change one coordinate -> restart the game ->
screenshot -> discover it is still wrong" loop.
"""
import html
import os
import re
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.abspath(os.path.join(HERE, ".."))
SRC = os.path.join(ROOT, "src")

FLOAT = r"-?\d+(?:\.\d+)?f?"
NUM = r"(" + FLOAT + r")"
HOST = r"(?:panel|_searchRow|_lobbyList|_findRow)"
# 可选的末尾对齐参数：Text(..., "Center")
ALIGN = r"(?:\s*,\s*\"[A-Za-z]+\")?"


def num(s):
    return float(s.replace("f", "")) if s else 0.0


# Calls we care about; each matcher yields (kind, args, text labels).
PATTERNS = [
    ("panel",   re.compile(r"Rect\(panel,\s*" + NUM + r",\s*" + NUM + r",\s*" + NUM + r",\s*" + NUM + r"\)")),
    ("text",    re.compile(r"Text\(" + HOST + r",\s*\"((?:[^\"\\]|\\.)*)\",\s*" + NUM + r",\s*"
                           + NUM + r",\s*" + NUM + r",\s*" + NUM + r",\s*" + NUM
                           + ALIGN + r"\)")),
    ("rule",    re.compile(r"Rule\(" + HOST + r",\s*" + NUM + r",\s*" + NUM + r",\s*" + NUM + r"\)")),
    ("big",     re.compile(r"BigButton\(" + HOST + r",\s*\"((?:[^\"\\]|\\.)*)\",\s*"
                           + NUM + r",\s*" + NUM + r",\s*" + NUM + r",\s*" + NUM
                           + ALIGN + r"\s*,")),
    ("small",   re.compile(r"SmallButton\(" + HOST + r",\s*\"((?:[^\"\\]|\\.)*)\",\s*"
                           + NUM + r",\s*" + NUM + r",\s*" + NUM + r",\s*" + NUM
                           + ALIGN + r"\s*,")),
    ("card",    re.compile(r"CardButton\(" + HOST + r",\s*\"((?:[^\"\\]|\\.)*)\",\s*"
                           + r"\"((?:[^\"\\]|\\.)*)\",\s*"
                           + NUM + r",\s*" + NUM + r",\s*" + NUM + r",\s*" + NUM
                           + ALIGN + r"\s*,")),
    ("input",   re.compile(r"Input\(panel,\s*\"((?:[^\"\\]|\\.)*)\",\s*"
                           + r"\"((?:[^\"\\]|\\.)*)\",\s*"
                           + NUM + r",\s*" + NUM + r",\s*" + NUM + r"\)")),
    # Generic Button(panel, label, x, y, w, h, onClick) — 4 numbers then the delegate.
    ("button",  re.compile(r"(?<![A-Za-z])Button\(" + HOST + r",\s*\"((?:[^\"\\]|\\.)*)\",\s*"
                           + NUM + r",\s*" + NUM + r",\s*" + NUM + r",\s*" + NUM
                           + r"\s*,")),
]


# InputRow 把标签和输入框放在行内部的固定偏移上；它们不是 Text(panel,...) 调用，
# 靠通用正则永远查不到。这里按行容器反推两个子控件的矩形。
# 捕获赋值目标是为了分层：_roomRow 只看开房，_ipRow 只看加入，两者互斥不该算重叠。
ROW_PAT = re.compile(r"(_roomRow|_ipRow|_portRow)\s*=\s*InputRow\(" + HOST
                     + r",\s*\"((?:[^\"\\]|\\.)*)\",\s*\"((?:[^\"\\]|\\.)*)\",\s*"
                     + NUM + r",\s*" + NUM + r",\s*" + NUM)
ROW_GROUP = {"_roomRow": "host", "_ipRow": "join", "_portRow": None}


def cut_offline_branch(body):
    """Drop the `if (!live) { ... return; }` block: those controls are never on screen
    at the same time as the live ones, so counting both fabricates overlaps."""
    marker = "if (!live)"
    i = body.find(marker)
    if i < 0:
        return body
    j = body.find("return;", i)
    if j < 0:
        return body
    k = body.find("\n                }", j)
    if k < 0:
        return body
    return body[:i] + body[k + len("\n                }"):]


def function_body(src, name):
    """Return the text between `static void Name(` and its matching closing brace."""
    m = re.search(r"(?:public|private)\s+static\s+void\s+" + re.escape(name) + r"\s*\(", src)
    if not m:
        return ""
    depth = 0
    started = False
    for i in range(m.end() - 1, len(src)):
        ch = src[i]
        if ch == "{":
            depth += 1
            started = True
        elif ch == "}":
            depth -= 1
            if started and depth == 0:
                return src[m.end():i]
    return ""


def player_row_controls(source):
    """Expand the six data-driven rows using the real loop constants and control calls."""
    body = re.sub(r"\s*\n\s*", " ", function_body(source, "BuildPlayers"))
    page_size_match = re.search(r"private const int ListPageSize = (\d+);", source)
    y_start_match = re.search(r"float y\s*=\s*(" + FLOAT + r")", body)
    y_step_match = re.search(r"y\s*-\s*=\s*(" + FLOAT + r")", body)
    text_match = re.search(r"Text\(panel,\s*PlayerRowText\(who,\s*p\.Active,\s*rel\),\s*"
                           + NUM + r",\s*" + NUM + r",\s*y,\s*" + NUM + r",\s*"
                           + NUM + r"\)", body)
    kick_match = re.search(r'SmallButton\(panel,\s*"踢",\s*' + NUM + r",\s*y,\s*"
                           + NUM + r",\s*" + NUM, body)
    ban_match = re.search(r'SmallButton\(panel,\s*"封",\s*' + NUM + r",\s*y,\s*"
                          + NUM + r",\s*" + NUM, body)
    missing = [name for name, found in (
        ("page-size", page_size_match), ("row-start", y_start_match),
        ("row-step", y_step_match), ("row-text", text_match),
        ("kick-button", kick_match), ("ban-button", ban_match)) if not found]
    if missing:
        raise SystemExit("BuildPlayers row layout changed; update player_row_controls(): "
                         + ", ".join(missing))

    count = int(page_size_match.group(1))
    y_start, y_step = num(y_start_match.group(1)), num(y_step_match.group(1))
    font, tx, tw, th = (num(v) for v in text_match.groups())
    controls = []

    def add(kind, label, x, y, w, h, size=13, branch=None):
        controls.append(dict(kind=kind, label=label, x=x - w / 2, y=y - h / 2,
                             w=w, h=h, size=size, group=None, branch=branch,
                             fill=None, skinned=kind in ("button", "small")))

    kx, kw, kh = (num(v) for v in kick_match.groups())
    bx, bw, bh = (num(v) for v in ban_match.groups())
    for row in range(count):
        y = y_start - row * y_step
        add("text", "玩家姓名（状态与关系）", tx, y, tw, th, int(font), "players")
        # At the maximum page size every row can represent a guest on the host view.
        add("small", "踢", kx, y, kw, kh, branch="players")
        add("small", "封", bx, y, bw, bh, branch="players")
    return controls


def relation_row_controls(source):
    """Expand the six simultaneous relationship rows and their conditional actions."""
    body = re.sub(r"\s*\n\s*", " ", function_body(source, "BuildRelations"))
    page_size_match = re.search(r"private const int ListPageSize = (\d+);", source)
    y_start_match = re.search(r"float y\s*=\s*(" + FLOAT + r")", body)
    y_step_match = re.search(r"y\s*-\s*=\s*(" + FLOAT + r")", body)
    text_match = re.search(
        r'Text\(panel,\s*PlayerRowTextForWidth\(NetPeerRegistry\.NameOf\(who\),\s*p\.Active,\s*'
        r'"[^"]*"\s*\+\s*NetPact\.RelationLine\(mine,\s*who\),\s*(?:' + FLOAT + r')'
        + r"\),\s*" + NUM + r",\s*" + NUM + r",\s*y,\s*" + NUM + r",\s*" + NUM, body)
    action_matches = list(re.finditer(
        r'SmallButton\(panel,\s*"(接受|退出|邀请|选对手|贸易|送粮|送弹)",\s*'
        + NUM + r",\s*y,\s*" + NUM + r",\s*" + NUM, body))
    missing = [name for name, found in (
        ("page-size", page_size_match), ("row-start", y_start_match),
        ("row-step", y_step_match), ("row-text", text_match)) if not found]
    if missing or len(action_matches) < 3:
        raise SystemExit("BuildRelations row layout changed; update relation_row_controls(): "
                         + ", ".join(missing or ["row-actions"]))

    count = int(page_size_match.group(1))
    y_start, y_step = num(y_start_match.group(1)), num(y_step_match.group(1))
    font, tx, tw, th = (num(v) for v in text_match.groups())
    actions = {}
    for match in action_matches:
        label, x, w, h = match.groups()
        actions[label] = (num(x), num(w), num(h))
    controls = []

    def add(kind, label, x, y, w, h, size=12):
        controls.append(dict(kind=kind, label=label, x=x - w / 2, y=y - h / 2,
                             w=w, h=h, size=size, group=None, branch="relations",
                             fill=None, skinned=kind == "small"))

    for row in range(count):
        y = y_start - row * y_step
        add("text", "玩家姓名与关系", tx, y, tw, th, int(font))
        # Exercise incoming-offer, allied, and new-offer states; each displays one
        # diplomacy action alongside the always-visible war and trade selectors.
        alliance = ("邀请", "接受", "退出")[row % 3]
        for label in (alliance, "选对手", "贸易"):
            if label in actions:
                x, w, h = actions[label]
                add("small", label, x, y, w, h)
        if row == 0:
            # A guest's first row is p0 (the host), which also receives both gifts.
            for label in ("送粮", "送弹"):
                if label in actions:
                    x, w, h = actions[label]
                    add("small", label, x, y, w, h)
    return controls


def parse(source, panel_w, panel_h):
    """Extract controls in source order with absolute (top-left) coordinates."""
    # 跨行书写的调用（字符串拼接、参数换行）以前一条都匹配不到，等于漏检。
    source = re.sub(r"\s*\n\s*", " ", source)
    controls = []
    for kind, pat in PATTERNS:
        for m in pat.finditer(source):
            g = m.groups()
            if kind == "panel":
                c = dict(kind="panel", x=-panel_w / 2, y=-panel_h / 2,
                         w=num(g[0]), h=num(g[1]), label="")
            elif kind == "text":
                size = num(g[1])
                c = dict(kind=kind, x=num(g[2]), y=num(g[3]), w=num(g[4]),
                         h=num(g[5]), label=g[0], size=size)
            elif kind == "rule":
                c = dict(kind=kind, x=num(g[0]), y=num(g[1]), w=num(g[2]),
                         h=1.5, label="")
            elif kind in ("big", "small", "button"):
                c = dict(kind=kind, x=num(g[1]), y=num(g[2]), w=num(g[3]),
                         h=num(g[4]), label=g[0])
            elif kind == "card":
                c = dict(kind=kind, x=num(g[2]), y=num(g[3]), w=num(g[4]),
                         h=num(g[5]), label=g[0], hint=g[1])
            else:  # input
                c = dict(kind=kind, x=num(g[2]), y=num(g[3]), w=num(g[4]),
                         h=40, label=g[0], placeholder=g[1])
            # Rect()/anchoredPosition use the control CENTRE. Convert to top-left.
            if kind != "panel":
                c["x"] -= c["w"] / 2
                c["y"] -= c["h"] / 2
            # 角色分组：开房行与加入行互斥显示，位置重合是设计而非 bug。
            # 只看调用本身 + 前 60 字符，足以认出 _roomCodeText / _lobbyList 这类宿主。
            ctx = m.group(0) + source[max(0, m.start() - 60):m.start()]
            if "_roomCodeText" in ctx or "_roomRow" in ctx:
                c["group"] = "host"
            elif ("_searchRow" in ctx or "_lobbyList" in ctx or "_findRow" in ctx
                  or "_ipRow" in ctx):
                c["group"] = "join"
            else:
                c["group"] = None
            # Keep mutually exclusive if/else arms distinct in the offline oracle.
            before = source[max(0, m.start() - 220):m.start()]
            if re.search(r"\bif\s*\(hosting\)\s*$", before):
                c["branch"] = "hosting"
            elif re.search(r"\bif\s*\(shown\s*==\s*0\)\s*$", before):
                c["branch"] = "empty"
            elif re.search(r"\belse\b[^{}]{0,220}$", before):
                c["branch"] = "guest-hosting-else"
            else:
                c["branch"] = None
            # Real fallback colour: the SetColor call nearest before this control.
            cols = real_colours(source[:m.start()])
            c["fill"] = rgba(cols[-1]) if cols else None
            # Every one of these control kinds runs a NativeSkin.Skin*Image call in its
            # builder, so at runtime they all take the native sprite when available.
            c["skinned"] = kind in ("big", "small", "button", "card", "input", "panel")
            controls.append(c)
    for m in ROW_PAT.finditer(source):
        var, label, ph, x, y, w = m.groups()
        x, y, w = num(x), num(y), num(w)
        grp = ROW_GROUP.get(var)
        controls.append(dict(kind="rowlabel", x=x - w / 2, y=y + 30 - 11, w=w, h=22,
                             label=label, size=13, fill=None, skinned=False, group=grp))
        controls.append(dict(kind="rowinput", x=x - w / 2, y=y - 8 - 20, w=w, h=40,
                             label=ph, size=14, fill=None, skinned=True, group=grp))
    controls.sort(key=lambda c: (round(c["y"], 1), round(c["x"], 1)))
    return controls


def est_width(text, size):
    """粗估文本宽度：中文按 1 个字宽，ASCII 按 0.55。TMP 会折行，所以宽度本身
    不致命；真正会出事的是「折行后高度不够，末行被裁掉」。"""
    total = 0.0
    for ch in text:
        total += size if ord(ch) > 0x2E80 else size * 0.55
    return total


DEFAULT_SIZE = {"big": 20, "small": 14, "button": 15, "card": 20, "text": 14,
                "rowlabel": 13}


def audit_wrap(controls):
    """折行后装不下就是会被裁掉的字，和越界一样属于玩家可见缺陷。"""
    import math
    issues = []
    for c in controls:
        label = c.get("label") or ""
        if not label or "\\n" in label:
            continue
        size = c.get("size") or DEFAULT_SIZE.get(c["kind"], 14)
        avail = max(1.0, c["w"] - 4)
        lines = max(1, int(math.ceil(est_width(label, size) / avail)))
        need = lines * size * 1.25
        if need > c["h"] + 2:
            issues.append("TEXT OVERFLOW: '%s' %d 行需要 %.0fpx，框只有 %.0fpx"
                          % (label[:24], lines, need, c["h"]))
    return issues


def audit(controls, panel_w, panel_h):
    """Find controls leaving the card and overlapping pairs (excluding the card itself)."""
    left, right = -panel_w / 2, panel_w / 2
    top, bottom = -panel_h / 2, panel_h / 2
    issues = []
    items = [c for c in controls if c["kind"] != "panel"]
    for c in items:
        if c["x"] < left - 0.5 or c["x"] + c["w"] > right + 0.5 or \
           c["y"] < top - 0.5 or c["y"] + c["h"] > bottom + 0.5:
            issues.append("OUT OF CARD: %s '%s' at (%.0f,%.0f) %.0fx%.0f" %
                          (c["kind"], c["label"], c["x"], c["y"], c["w"], c["h"]))
    for i in range(len(items)):
        for j in range(i + 1, len(items)):
            a, b = items[i], items[j]
            ga, gb = a.get("group"), b.get("group")
            if ga and gb and ga != gb:
                continue          # 开房行与加入行互斥，位置重合是设计
            ba, bb = a.get("branch"), b.get("branch")
            if ba and bb and ba != bb:
                continue
            ox = min(a["x"] + a["w"], b["x"] + b["w"]) - max(a["x"], b["x"])
            oy = min(a["y"] + a["h"], b["y"] + b["h"]) - max(a["y"], b["y"])
            if ox > 2 and oy > 2:
                issues.append("OVERLAP %.0fx%.0f: '%s' + '%s'" %
                              (ox, oy, a["label"] or a["kind"], b["label"] or b["kind"]))
    return issues


# --- real colours from source (not invented) ---------------------------------------
# The panels skin at runtime by borrowing native sprites. When no native menu exists
# (single-player, old build) the hard-coded SetColor calls are what actually shows.
# Reading those values makes this preview honest about the fallback look.
COLOR_RE = re.compile(r"SetColor\(\s*\w+\s*,\s*\"color\"\s*,\s*"
                      + NUM + r"\s*,\s*" + NUM + r"\s*,\s*" + NUM + r"\s*,\s*" + NUM + r"\s*\)")
SKIN_RE = re.compile(r"if\s*\(\s*!\s*NativeSkin\.Skin\w+Image\(")


def rgba(values):
    """Unity Color floats -> #rrggbb, alpha folded over a dark panel for display."""
    r, g, b, a = values
    r = max(0.0, min(1.0, r))
    g = max(0.0, min(1.0, g))
    b = max(0.0, min(1.0, b))
    a = max(0.0, min(1.0, a))
    bg = (0.07, 0.09, 0.12)  # approximate what sits behind an alpha button
    r = r * a + bg[0] * (1 - a)
    g = g * a + bg[1] * (1 - a)
    b = b * a + bg[2] * (1 - a)
    return "#%02x%02x%02x" % (int(r * 255), int(g * 255), int(b * 255))


def real_colours(source):
    """All SetColor(...,"color",r,g,b,a) tuples in source order."""
    return [tuple(num(x) for x in m.groups()) for m in COLOR_RE.finditer(source)]


def skin_marks(source):
    """Byte offsets of skin calls, so a control can be tagged 'native sprite at runtime'."""
    return [m.start() for m in SKIN_RE.finditer(source)]


COLORS = {
    "panel":   ("#121820", "#8fb6d6"),
    "text":    ("transparent", "#d8e2ea"),
    "rule":    ("#4a6a82", "#4a6a82"),
    "big":     ("#1f85b8", "#ffffff"),
    "small":   ("#2e3d4d", "#d8e2ea"),
    "card":    ("#1a222c", "#d8e2ea"),
    "input":   ("#0b1017", "#8fa6b8"),
}


def svg_for(controls, title, panel_w, panel_h):
    left, top = -panel_w / 2, -panel_h / 2
    W, H = panel_w + 80, panel_h + 80
    ox, oy = 40 - left, 40 - top
    parts = [
        '<svg xmlns="http://www.w3.org/2000/svg" width="%d" height="%d" '
        'viewBox="0 0 %d %d" style="background:%s">' % (W, H, W, H, "#0a0d11"),
        '<text x="40" y="28" fill="#96b7cf" font-size="18" '
        'font-family="sans-serif">%s — %dx%d</text>' %
        (html.escape(title), panel_w, panel_h),
        '<g transform="translate(%d,%d)">' % (ox, oy),
    ]
    for c in controls:
        fill, stroke = COLORS.get(c["kind"], ("#223", "#fff"))
        if c.get("fill"):
            fill = c["fill"]
        x, y = c["x"], c["y"]
        parts.append('<rect x="%.1f" y="%.1f" width="%.1f" height="%.1f" '
                     'fill="%s" stroke="%s" stroke-width="1.2" rx="4"/>' %
                     (x, y, c["w"], c["h"], fill, stroke))
        if c.get("skinned") and c["kind"] in ("big", "small", "button", "card", "input", "panel"):
            parts.append('<circle cx="%.1f" cy="%.1f" r="3.5" fill="#e0b64a" opacity="0.85"/>'
                         % (x + c["w"] - 8, y + 8))
        size = c.get("size", 15 if c["kind"] in ("big", "small", "card", "input") else 13)
        label = c.get("label", "")
        if c["kind"] == "card":
            label = "%s\n%s" % (c["label"], c.get("hint", ""))
        elif c["kind"] == "input":
            label = "%s: %s" % (c["label"], c.get("placeholder", ""))
        if label:
            lines = label.split("\n")
            parts.append('<text x="%.1f" y="%.1f" fill="%s" font-size="%.0f" '
                         'font-family="sans-serif">' % (x + 8, y + size + 6, stroke, size))
            for k, line in enumerate(lines):
                parts.append('<tspan x="%.1f" dy="%.1f">%s</tspan>' %
                             (x + 8, 0 if k == 0 else size + 4, html.escape(line)))
            parts.append("</text>")
    parts.append("</g></svg>")
    return "\n".join(parts)


def main():
    menu = open(os.path.join(SRC, "MenuInject.cs"), encoding="utf-8").read()
    pause = open(os.path.join(SRC, "NetMenus.cs"), encoding="utf-8").read()

    # NetMenus.Open() is only an entry point; the controls are built in Show(live).
    panels = [
        ("MenuInject.Show / 联机配置面板", function_body(menu, "Show"), 680, 720),
        ("NetMenus.Open / 暂停联机面板", cut_offline_branch(function_body(pause, "Open")), 620, 780),
        ("NetMenus.BuildConnecting / 正在加入", function_body(pause, "BuildConnecting"), 620, 780),
        # Tab bodies live in their own methods now; they share the same card coordinates,
        # so they get checked separately instead of being invisible to the oracle.
        ("NetMenus.BuildRoom / 房间页", function_body(pause, "BuildRoom"), 620, 780),
        ("NetMenus.BuildPlayers / 玩家页", function_body(pause, "BuildPlayers"), 620, 780),
        ("NetMenus.BuildTrade / 贸易页", function_body(pause, "BuildTrade"), 620, 780),
        ("NetMenus.BuildAdmin / 管理页", function_body(pause, "BuildAdmin"), 620, 780),
        ("NetMenus.BuildRelations / 关系页", function_body(pause, "BuildRelations"), 620, 780),
        ("NetMenus.BuildSituation / 态势页", function_body(pause, "BuildSituation"), 620, 780),
        ("NetMenus.BuildChat / 聊天页", function_body(pause, "BuildChat"), 620, 780),
    ]

    chunks = ["<!doctype html><meta charset='utf-8'><title>IFZ UI layout preview</title>",
              "<style>body{background:#0a0d11;color:#cfe0ec;font-family:sans-serif;"
              "margin:16px}h2{color:#8fb6d6}pre{background:#111820;padding:12px;"
              "border-radius:6px;color:#cfe0ec}</style><h1>IFZ UI 离线布局预览</h1>",
              "<p>坐标 1:1 来自源码；按钮/卡片底色读取真实 SetColor（皮肤未命中时的实际显示）。"
              "<span style='color:#e0b64a'>●</span> 黄点 = 运行时会改用游戏原生 sprite/字体（离线无法还原贴图，"
              "需进游戏确认那一层）。文字为近似字体，不代表真实 TMP 字形/点击/焦点。</p>"]
    all_issues = []
    control_total = 0
    for title, body, w, h in panels:
        cs = parse(body, w, h)
        if title.startswith("NetMenus.BuildPlayers"):
            cs.extend(player_row_controls(pause))
        if title.startswith("NetMenus.BuildRelations"):
            cs.extend(relation_row_controls(pause))
        if title.startswith("NetMenus.BuildChat"):
            chat = re.sub(r"\s*\n\s*", " ", function_body(pause, "BuildChat"))
            input_match = re.search(
                r'ChatInputBox\(panel,\s*"([^"]*)",\s*' + NUM + r",\s*"
                + NUM + r",\s*" + NUM + r"\)", chat)
            if not input_match:
                raise SystemExit("BuildChat input layout changed; update ui_preview.py")
            placeholder, x, y, width = input_match.groups()
            cs.append(dict(kind="input", x=num(x) - num(width) / 2,
                           y=num(y) - 21, w=num(width), h=42, label="消息",
                           placeholder=placeholder, size=14, fill=None, skinned=True,
                           group=None, branch=None))
        control_total += len(cs)
        issues = audit(cs, w, h) + audit_wrap(cs)
        all_issues += ["[%s] %s" % (title, i) for i in issues]
        chunks.append("<h2>%s</h2>" % html.escape(title))
        chunks.append(svg_for(cs, title, w, h))
        chunks.append("<pre>%s</pre>" %
                      (html.escape("\n".join(issues)) if issues else "布局检查：无越界、无重叠"))

    out = os.path.join(HERE, "ui-preview.html")
    with open(out, "w", encoding="utf-8") as fh:
        fh.write("\n".join(chunks))

    for line in all_issues:
        print("LAYOUT " + line)
    print("PREVIEW %s | controls=%d | issues=%d" %
          (out, control_total, len(all_issues)))
    return 1 if all_issues else 0


if __name__ == "__main__":
    sys.exit(main())
