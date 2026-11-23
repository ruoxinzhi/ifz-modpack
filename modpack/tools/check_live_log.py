#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
check_live_log.py — 实机日志一键验收(问题 2)。

用户实机跑一轮后, 用它对着 IFZ.ModPack.log 一眼看出:
  - 到底加载的是不是最新版 DLL (bootstrap 版本)
  - 开房链路有没有真的起来 (hosting / discovery / lobby)
  - NPC AI 层有没有挂上
  - 有没有报错

关键设计: 日志是追加写的, 多次启动会叠在一起。本脚本只看"最后一次 bootstrap"
之后的信号, 否则旧的 1.0.0 / 1.2.3 记录会造成假绿。

大厅相关判据会单独标注: 当前大厅入口(服务器)环境未就绪, 缺失不算代码 bug。

用法:
    python check_live_log.py                       # 自动找默认日志路径
    python check_live_log.py --log "路径/IFZ.ModPack.log"
    python check_live_log.py --expect 1.2.7        # 覆盖期望版本
    python check_live_log.py --role host           # host=按开房流程验收(默认)
    python check_live_log.py --role guest          # guest=按加入流程验收
    python check_live_log.py --role solo           # solo=只看启动, 不要求开房信号
"""

import argparse
import os
import sys

# Windows Unity persistentDataPath = %USERPROFILE%\AppData\LocalLow\<公司>\<产品>
# 注意 LocalLow 是 Local 的兄弟目录, 不是子目录; 用 USERPROFILE 拼最稳。
DEFAULT_LOG = os.path.join(
    os.environ.get("USERPROFILE", os.path.expanduser("~")),
    "AppData", "LocalLow", "JutsuGames", "Infection Free Zone", "IFZ.ModPack.log",
)

# 源码里 ModPack.cs 的版本常量才是 DLL 真正会打印的值。
# 文档/git 叫 1.2.7, 但源码常量目前是 1.2.5, 这个不一致脚本会报出来。
SOURCE_VERSION = "1.2.5"
DOC_VERSION = "1.2.7"

# 每条判据: (key, 大白话标题, 匹配用的子串(可多个或), 分类, 角色门槛)
# 分类 core/net/lobby 仅用于分组显示。
# 角色门槛: 任何角色都要求=any; 仅 host=host; 仅 guest=guest; 永不硬要求=hint
CHECKS = [
    ("bootstrap", "启动了 Mod(版本横幅)", ["bootstrap: IFZ.ModPack"], "core", "any"),
    ("npcai", "NPC AI 层已挂载", ["npc ai layer armed"], "core", "any"),
    ("hosting", "开房成功(监听端口)", ["hosting on port"], "net", "host"),
    ("beacon", "局域网发现已开启", ["discovery beacon started"], "net", "host"),
    ("lobby_reg", "房间登记到大厅", ["lobby registered"], "lobby", "host"),
    ("lobby_hb", "大厅心跳已启动", ["lobby heartbeat started"], "lobby", "host"),
    ("join", "加入房间(握手/接受连接)",
     ["joining", "accepted a guest connection", "join room", "connected to host"], "net", "guest"),
    ("scan", "扫描/搜索房间", ["discovery scan started", "lobby search", "search"], "net", "guest"),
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
    print("期望版本 :", args.expect, "(源码常量 %s / 文档 %s)" % (SOURCE_VERSION, DOC_VERSION))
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
        print("[X] bootstrap 版本 = %s, 期望 %s —— 跑的不是这次编译的 DLL!" %
              (seen_version, args.expect))
        print("    这是实机最常见的坑: 代码改了但游戏目录里的 DLL 还是旧的。")
        print("    修法: 重编译 -> install.py --force -> 核对 md5。")
        version_ok = False
    if SOURCE_VERSION != DOC_VERSION:
        print("[!] 注意: 源码版本常量是 %s, 文档/git 叫 %s, 两者不一致。" %
              (SOURCE_VERSION, DOC_VERSION))
        print("    日志会打印源码常量(%s), 所以本脚本按它判断。" % SOURCE_VERSION)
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
        print(">> 还没验到最新版: 游戏跑的是旧 DLL。先重新编译 + 强部署 + 对齐 md5,")
        print("   然后再实机跑一轮, 本脚本会重新验收。")
        return 1

    core_bad = [k for k in ("bootstrap", "npcai") if results.get(k, ("x",))[0] == "missing"]
    if core_bad:
        print(">> 最新版加载了, 但有核心层没挂上(见上面 [X])。把报错行发我。")
        return 1

    if args.role == "host":
        host_bad = [k for k in ("hosting", "beacon") if results.get(k, ("x",))[0] == "missing"]
        if host_bad:
            print(">> 最新版和 AI 都活了, 但你没有成功开房(缺 hosting/beacon)。")
            print("   可能没走到开房那一步, 或开房失败 —— 看上面报错行, 或直接把日志发我。")
        else:
            print(">> 最新版 + AI + 开房都通了! 房间也建起来了。")
            lobby_missing = all(results.get(k, ("x",))[0] == "env"
                                for k in ("lobby_reg", "lobby_hb"))
            if lobby_missing:
                print("   但大厅(公网搜房间)没登记上 —— 这是服务器入口没就绪,")
                print("   局域网内直接连 IP:端口 仍可用; 异地联机要等稳定入口。")
    elif args.role == "guest":
        net_bad = [k for k in ("join", "scan") if results.get(k, ("x",))[0] == "missing"]
        if net_bad:
            print(">> 最新版加载了, 但加入/搜索房间的信号没出现。")
            print("   把日志发我, 看是没找到房间还是握手失败。")
        else:
            print(">> 加入房间的链路通了!")
    else:
        print(">> 最新版和 NPC AI 层都正常加载了(本次只验启动, 没验开房/加入)。")

    print()
    print("说明: 本脚本只读日志、不改任何文件; 大厅项缺失=环境问题, 不是代码回归。")
    return 0


if __name__ == "__main__":
    sys.exit(main())
