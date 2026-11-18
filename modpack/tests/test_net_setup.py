#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""net_setup 向导的真实断言：在合成游戏树上跑，绝不碰真游戏目录。"""
import importlib.util
import json
import shutil
import sys
import tempfile
from pathlib import Path

HERE = Path(__file__).resolve().parent
TOOL = HERE.parent / "tools" / "net_setup.py"
SPEC = importlib.util.spec_from_file_location("net_setup", str(TOOL))
ns = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(ns)

passed = 0
failed = 0


def check(name, cond, detail=""):
    global passed, failed
    if cond:
        passed += 1
        print("PASS " + name)
    else:
        failed += 1
        print("FAIL " + name + "  " + detail)


def make_game(root):
    d = root / "IFZ.ModPack"
    d.mkdir(parents=True)
    cfg = {
        "Enabled": True,
        "Profile": "complete",
        "Gameplay": {"NightRaids": True},
        "Multiplayer": {
            "Enabled": False, "Port": 7777, "HostIp": "127.0.0.1",
            "PlayerName": "", "CommandedFraction": "Bandits", "TideStep": 0.25,
        },
    }
    (d / "modpack.json").write_text(json.dumps(cfg, ensure_ascii=False, indent=2), encoding="utf-8")
    return d / "modpack.json"


with tempfile.TemporaryDirectory() as td:
    root = Path(td)
    cfgp = make_game(root)
    original = ns.read_cfg(cfgp)

    # 1) IP 校验：合法 / 越界 / 乱写
    check("合法 IPv4 通过", ns.valid_ip("192.168.10.6") and ns.valid_ip("10.0.0.1"))
    check("越界 IP 拒绝", not ns.valid_ip("256.1.1.1") and not ns.valid_ip("1.2.3"))
    check("空 IP 拒绝", not ns.valid_ip("") and not ns.valid_ip(None) and not ns.valid_ip("abc"))

    # 2) 房主：开启联机、不动 IP、自动备份
    ok, msg, _ = ns.apply(root, "host")
    host_cfg = ns.read_cfg(cfgp)
    baks = list(cfgp.parent.glob("modpack.json.bak-*"))
    check("房主写入成功并备份", ok and len(baks) == 1, msg)
    check("房主开启联机且不动 HostIp",
          host_cfg["Multiplayer"]["Enabled"] is True
          and host_cfg["Multiplayer"]["HostIp"] == "127.0.0.1")

    # 3) 客机：填 IP、仍开启、其他段一个字节不改
    ok, msg, _ = ns.apply(root, "join", "192.168.10.5")
    join_cfg = ns.read_cfg(cfgp)
    check("客机写入成功", ok, msg)
    check("客机 HostIp 正确", join_cfg["Multiplayer"]["HostIp"] == "192.168.10.5")
    check("客机仍开启联机", join_cfg["Multiplayer"]["Enabled"] is True)
    check("其他配置段不受影响",
          join_cfg["Gameplay"] == original["Gameplay"]
          and join_cfg["Profile"] == original["Profile"]
          and join_cfg["Multiplayer"]["Port"] == original["Multiplayer"]["Port"])

    # 4) 非法 IP 不改配置
    ok, msg, _ = ns.apply(root, "join", "999.1.1.1")
    check("非法 IP 被拒", not ok and "IP" in msg, msg)
    check("非法 IP 不留痕", ns.read_cfg(cfgp)["Multiplayer"]["HostIp"] == "192.168.10.5")

    # 5) 单机：关闭联机
    ok, msg, _ = ns.apply(root, "off")
    check("单机模式关闭联机", ok and ns.read_cfg(cfgp)["Multiplayer"]["Enabled"] is False)

    # 6) 幂等：重复跑不炸、不重复堆备份之外的破坏
    n_before = len(list(cfgp.parent.glob("modpack.json.bak-*")))
    ok1, _, _ = ns.apply(root, "host")
    ok2, _, _ = ns.apply(root, "host")
    check("重复执行幂等", ok1 and ok2 and ns.read_cfg(cfgp)["Multiplayer"]["Enabled"] is True)
    check("每次改动各留一份备份", len(list(cfgp.parent.glob("modpack.json.bak-*"))) == n_before + 2)

    # 7) 缺配置 / 坏配置不崩
    empty = root / "nowhere"
    ok, msg, _ = ns.apply(empty, "host")
    check("缺配置返回失败而非异常", not ok and "找不到" in msg, msg)
    cfgp.write_text("{this is broken", encoding="utf-8")
    ok, msg, _ = ns.apply(root, "host")
    check("坏配置返回失败而非异常", not ok and "读不了" in msg, msg)

    # 8) 灾备还原：坏配置后仍能从最近备份恢复
    baks = sorted(cfgp.parent.glob("modpack.json.bak-*"))
    check("坏配置仍有备份可回滚", len(baks) >= 1)

print("NET-SETUP: %d passed, %d failed" % (passed, failed))
sys.exit(1 if failed else 0)
