#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
check_live_log.py — 实机日志一键验收(问题 2)。

用户实机跑一轮后, 用它对着 IFZ.ModPack.log 一眼看出:
  - Mod 是否启动, 日志中的 Mod 版本是否符合预期
  - 开房链路有没有真的起来 (hosting / discovery / lobby)
  - NPC AI 层有没有挂上
  - 有没有报错

关键设计: 日志是追加写的, 多次启动会叠在一起。本脚本只看"最后一次 bootstrap"
之后的信号, 否则旧的 1.0.0 / 1.2.3 记录会造成假绿。

大厅相关判据会单独标注: 当前大厅入口(服务器)环境未就绪, 缺失不算代码 bug。

用法:
    python check_live_log.py                       # 自动找默认日志路径
    python check_live_log.py --log "路径/IFZ.ModPack.log"
    python check_live_log.py --expect <version>    # 覆盖期望版本
    python check_live_log.py --role host           # host=按开房流程验收(默认)
    python check_live_log.py --role guest          # guest=按加入流程验收
    python check_live_log.py --role solo           # solo=只看启动, 不要求开房信号
"""

import argparse
import os
from pathlib import Path
import re
import sys

# Windows Unity persistentDataPath = %USERPROFILE%\AppData\LocalLow\<公司>\<产品>
# 注意 LocalLow 是 Local 的兄弟目录, 不是子目录; 用 USERPROFILE 拼最稳。
DEFAULT_LOG = os.path.join(
    os.environ.get("USERPROFILE", os.path.expanduser("~")),
    "AppData", "LocalLow", "JutsuGames", "Infection Free Zone", "IFZ.ModPack.log",
)

def source_version():
    """Read the version constant embedded in the plugin bootstrap banner."""
    source = Path(__file__).resolve().parents[1] / "src" / "ModPack.cs"
    text = source.read_text(encoding="utf-8")
    match = re.search(r'public const string Version = "([^"]+)"', text)
    if match is None:
        raise RuntimeError("ModPackInfo.Version not found in " + str(source))
    return match.group(1)


SOURCE_VERSION = source_version()

# 每条判据: (key, 大白话标题, 匹配用的子串(可多个或), 分类, 角色门槛)
# 分类 core/net/lobby 仅用于分组显示。
# 角色门槛: 任何角色都要求=any; 仅 host=host; 仅 guest=guest; 永不硬要求=hint
CHECKS = [
    ("bootstrap", "Mod 已启动", ["bootstrap: IFZ.ModPack"], "core", "any"),
    ("npcai", "NPC AI 层已挂载", ["npc ai layer armed"], "core", "any"),
    ("hosting", "开房成功(监听端口)", ["hosting on port"], "net", "host"),
    ("beacon", "局域网发现已开启", ["discovery beacon started"], "net", "host"),
    ("lobby_reg", "房间登记到大厅", ["lobby registered"], "lobby", "host"),
    ("lobby_hb", "大厅心跳已启动", ["lobby heartbeat started"], "lobby", "host"),
    ("join", "已进入有效联机会话", ["net active | role=Client"], "net", "guest"),
    ("scan", "扫描/搜索房间", ["discovery scan started", "lobby search", "search"], "net", "hint"),
]

ERROR_MARKERS = ["[ERROR", "Exception", "NullReference", "bootstrap failed",
                 "failed:", "失败", "异常"]
NOTICE_MARKERS = ["[WARN"]


def find_last_bootstrap(lines):
    """返回最后一次 bootstrap 行的下标; 找不到返回 -1。"""
    last = -1
    for i, ln in enumerate(lines):
        if "bootstrap: IFZ.ModPack" in ln:
            last = i
    return last


def parse_version(line):
    marker = "bootstrap: IFZ.ModPack"
    if marker in line:
        return line.split(marker, 1)[1].strip()
    return ""


def segment_for_role(check, role):
    """这条判据在当前角色下是否硬性要求。"""
    gate = check[4]
    if gate == "any":
        return "required"
    if gate == "host":
        return "required" if role == "host" else "skip"
    if gate == "guest":
        return "required" if role == "guest" else "skip"
    return "hint"


def main():
    ap = argparse.ArgumentParser(description="实机日志一键验收(问题 2)")
    ap.add_argument("--log", default=DEFAULT_LOG, help="IFZ.ModPack.log 路径")
    ap.add_argument("--expect", default=SOURCE_VERSION, help="期望版本号(默认源码常量)")
    ap.add_argument("--role", default="host", choices=["host", "guest", "solo"],
                    help="本次实机验证的角色(默认 host)")
    args = ap.parse_args()

    path = os.path.expanduser(args.log)
    print("=" * 68)
    print("IFZ Mod · 实机日志验收")
    print("=" * 68)
    print("日志文件 :", path)
    print("验收角色 :", args.role)
    print("期望版本 :", args.expect, "(源码常量 %s)" % SOURCE_VERSION)
    print()

    if not os.path.exists(path):
        print("[X] 找不到日志文件。先启动游戏并开一局, 再跑本脚本。")
        print("    如果日志在别处, 用 --log 指定完整路径。")
        return 2

    with open(path, "r", encoding="utf-8", errors="replace") as f:
        all_lines = f.read().splitlines()

    boot_idx = find_last_bootstrap(all_lines)
    if boot_idx < 0:
        print("[X] 日志里没有任何 bootstrap 行 —— DLL 根本没被加载。")
        print("    检查: IFZ.ModPack.dll 是否放进 Managed/ 目录, 游戏是否从正确目录启动。")
        return 2

    boot_line = all_lines[boot_idx]
    seen_version = parse_version(boot_line)
    seg = all_lines[boot_idx:]  # 只看最后一次启动之后的信号

    print("--- 版本核对 ---")
    if seen_version == args.expect:
        print("[OK] bootstrap 版本 = %s (与期望一致)" % seen_version)
        version_ok = True
    else:
        print("[X] bootstrap 版本 = %s, 期望 %s —— Mod 版本不匹配。" %
              (seen_version, args.expect))
        print("    版本号不相同；同版本不同候选仍需另外核对 DLL SHA256。")
        version_ok = False
    print()

    print("--- 启动后的信号 (只看最后一次 bootstrap) ---")
    results = {}
    for key, title, needles, cat, gate in CHECKS:
        mode = segment_for_role((key, title, needles, cat, gate), args.role)
        hit = any(any(n in ln for n in needles) for ln in seg)
        if mode == "skip":
            results[key] = ("skip", hit)
            print("[ - ] %-24s 本次角色不要求" % title)
        elif hit:
            results[key] = ("ok", hit)
            print("[OK] %s" % title)
        elif cat == "lobby":
            results[key] = ("env", hit)
            print("[! ] %-24s 未出现 —— 大厅入口当前环境未就绪, 不算代码 bug" % title)
        elif mode == "hint":
            results[key] = ("hint", hit)
            print("[ - ] %-24s 未出现(提示)" % title)
        else:
            results[key] = ("missing", hit)
            required = "(硬性要求)" if mode == "required" else "(提示)"
            print("[X] %-24s 未出现 %s" % (title, required))
    print()

    print("--- 报错扫描 (最后一次启动之后) ---")
    errs = []
    for ln in seg:
        if any(m in ln for m in ERROR_MARKERS):
            errs.append(ln.strip())
    # 去重保序
    uniq = []
    for e in errs:
        if e not in uniq:
            uniq.append(e)
    if uniq:
        for e in uniq[:10]:
            print("   !", e[:150])
        if len(uniq) > 10:
            print("   ... 还有 %d 条, 打开日志看全文" % (len(uniq) - 10))
    else:
        print("   未发现明显 ERROR/异常行。")
    print()

    # 结论
    print("=" * 68)
    print("大白话结论")
    print("=" * 68)
    if not version_ok:
        print(">> 日志中的 Mod 版本与期望不一致。")
        return 1

    core_bad = [k for k in ("bootstrap", "npcai") if results.get(k, ("x",))[0] == "missing"]
    if core_bad:
        print(">> Mod 已启动, 但有核心层没挂上(见上面 [X])。把报错行发我。")
        return 1

    if args.role == "host":
        host_bad = [k for k in ("hosting", "beacon") if results.get(k, ("x",))[0] == "missing"]
        if host_bad:
            print(">> Mod 和 AI 已启动, 但没有看到房主监听/发现信号(缺 hosting/beacon)。")
            print("   可能没走到开房那一步, 或开房失败 —— 看上面报错行, 或直接把日志发我。")
            return 1
        else:
            print(">> Mod、AI 和本机开房监听已启动。")
            lobby_missing = all(results.get(k, ("x",))[0] == "env"
                                for k in ("lobby_reg", "lobby_hb"))
            if lobby_missing:
                print("   但大厅(公网搜房间)没登记上 —— 这是服务器入口没就绪,")
                print("   局域网内直接连 IP:端口 仍可用; 异地联机要等稳定入口。")
    elif args.role == "guest":
        net_bad = ["join"] if results.get("join", ("x",))[0] == "missing" else []
        if net_bad:
            print(">> 没有进入有效联机会话：找房成功或开始连接都不等于握手完成。")
            print("   查找握手期间的日志；成功时应出现 net active | role=Client。")
            return 1
        else:
            print(">> 客机已进入有效联机会话。")
    else:
        print(">> Mod 和 NPC AI 层已启动(本次只验启动, 没验开房/加入)。")

    print()
    print("说明: 本脚本只读日志、不改任何文件; 大厅项缺失=环境问题, 不是代码回归。")
    return 0


if __name__ == "__main__":
    sys.exit(main())
