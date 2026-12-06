#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
IFZ 联机一键向导

只改 IFZ.ModPack/modpack.json 里的 Multiplayer 段，功能内核一行不碰。
  - 房主：开启联机 + 把本机局域网 IP 亮出来，报给客机
  - 客机：填房主 IP -> 校验 -> 写入配置
  - 单机：关闭联机
每次改动前自动备份；写回前校验 JSON；原子替换，写坏也能回滚。

用法：
  python net_setup.py                          交互式向导
  python net_setup.py --game "D:\\games\\Infection Free Zone" --role host
  python net_setup.py --game ... --role join --ip 192.168.1.10
  python net_setup.py --game ... --role off
"""

import argparse
import json
import os
import re
import shutil
import socket
import subprocess
import sys
import tempfile
from datetime import datetime
from pathlib import Path

DEFAULT_GAME = Path(r"D:\games\Infection Free Zone")
CFG_REL = Path("IFZ.ModPack") / "modpack.json"
EXE_NAME = "Infection Free Zone.exe"
IPV4 = re.compile(r"^(\d{1,3})\.(\d{1,3})\.(\d{1,3})\.(\d{1,3})$")

if hasattr(sys.stdout, "reconfigure"):
    try:
        sys.stdout.reconfigure(encoding="utf-8")
    except Exception:
        pass


def lan_ips():
    """本机所有局域网 IPv4，按‘最可能是出口网卡’排前面。"""
    ips = []
    try:
        s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        s.connect(("8.8.8.8", 80))  # UDP connect 不发包，只问系统选哪张网卡
        ip = s.getsockname()[0]
        s.close()
        if ip and not ip.startswith("127."):
            ips.append(ip)
    except Exception:
        pass
    try:
        for ip in socket.gethostbyname_ex(socket.gethostname())[2]:
            if ip and not ip.startswith("127.") and ip not in ips:
                ips.append(ip)
    except Exception:
        pass
    return ips


def valid_ip(text):
    m = IPV4.match((text or "").strip())
    return bool(m) and all(0 <= int(x) <= 255 for x in m.groups())


def config_path(game):
    return Path(game) / CFG_REL


def read_cfg(path):
    with path.open("r", encoding="utf-8-sig") as fh:
        value = json.load(fh)
    if not isinstance(value, dict):
        raise ValueError("configuration root must be an object")
    return value


def backup(path):
    # 秒级时间戳同一秒内会撞名互相覆盖，加毫秒 + 序号确保每份都留得住
    stamp = datetime.now().strftime("%Y%m%d-%H%M%S-%f")[:-3]
    bak = path.with_name(path.name + ".bak-" + stamp)
    n = 1
    while bak.exists():
        bak = path.with_name(path.name + ".bak-" + stamp + "-" + str(n))
        n += 1
    shutil.copy2(path, bak)
    return bak


def write_cfg(path, cfg):
    """校验后原子替换，避免中途写坏配置文件。"""
    text = json.dumps(cfg, ensure_ascii=False, indent=2)
    json.loads(text)                      # 写盘前先自证合法
    descriptor, name = tempfile.mkstemp(prefix=".ifz-config-", dir=path.parent)
    tmp = Path(name)
    try:
        with os.fdopen(descriptor, "w", encoding="utf-8", newline="\n") as output:
            output.write(text)
        read_cfg(tmp)                     # 落盘后再读一遍确认
        os.replace(str(tmp), str(path))
    finally:
        tmp.unlink(missing_ok=True)


def apply(game, role, ip=None):
    """返回 (ok, message, multiplayer_before)。"""
    path = config_path(game)
    if not path.exists():
        return False, "找不到配置文件：" + str(path), None
    try:
        cfg = read_cfg(path)
    except Exception as exc:
        return False, "配置文件读不了（可能已经被改坏）：" + str(exc), None

    mp = cfg.get("Multiplayer")
    if not isinstance(mp, dict):
        mp = {}
        cfg["Multiplayer"] = mp
    before = dict(mp)

    if role == "join":
        if not valid_ip(ip):
            return False, "IP 格式不对，要写成 192.168.x.x 这样四个数字", before
        mp["HostIp"] = ip.strip()
    mp["Enabled"] = (role != "off")

    try:
        bak = backup(path)
    except OSError as exc:
        return False, "备份失败，原配置未改动：" + str(exc), before
    try:
        write_cfg(path, cfg)
    except Exception as exc:
        return False, "写入失败，原配置未改动：" + str(exc), before
    return True, "已备份到 " + bak.name, before


def launch(game):
    exe = Path(game) / EXE_NAME
    if not exe.is_file():
        return False, "找不到游戏程序：" + str(exe)
    try:
        subprocess.Popen([str(exe)], cwd=str(game))
    except OSError as exc:
        return False, "游戏启动失败：" + str(exc)
    return True, "游戏已启动"


def banner(game, mp):
    print("=" * 46)
    print("  IFZ 联机向导")
    print("=" * 46)
    print("游戏目录：" + str(game))
    print("配置状态：" + ("联机已开" if mp and mp.get("Enabled") else "联机未开")
          + "   房主地址 " + str((mp or {}).get("HostIp", "-")))
    ips = lan_ips()
    if ips:
        print("本机地址：" + " / ".join(ips))
    else:
        print("本机地址：没自动查到，可在 cmd 里敲 ipconfig 看")
    print()


def ask(prompt, default=""):
    try:
        value = input(prompt).strip()
    except EOFError:
        value = ""
    return value or default


def interactive(game):
    path = config_path(game)
    mp = read_cfg(path).get("Multiplayer") if path.exists() else None
    while True:
        banner(game, mp)
        print("  1  我要开房（房主）")
        print("  2  我要加入（客机）")
        print("  3  还原成单机")
        print("  0  退出")
        choice = ask("请输入 1 / 2 / 3 / 0：", "0")

        if choice == "0":
            return 0
        if choice not in ("1", "2", "3"):
            print("没看懂，请输入 1、2、3 或 0。\n")
            continue

        role = {"1": "host", "2": "join", "3": "off"}[choice]
        ip = None
        if role == "join":
            ips = lan_ips()
            hint = ("（对方发给你的地址，例：" + ips[0] + "）") if ips else ""
            ip = ask("请输入房主的 IP 地址 " + hint + "：")

        ok, msg, _ = apply(game, role, ip)
        print(("完成：" if ok else "失败：") + msg)

        if role == "host":
            ips = lan_ips()
            if ips:
                print("把这串地址告诉客机，让对方填进向导： " + " / ".join(ips))
            print("进游戏后按 Alt+O 开房；客机按 Alt+I 加入。")

        if ok and ask("现在启动游戏吗？（y/N）：", "n").lower().startswith("y"):
            ok, message = launch(game)
            print(message)

        if path.exists():
            mp = read_cfg(path).get("Multiplayer")
        print()
        if ask("还要继续吗？（y/N）：", "n").lower().startswith("y"):
            continue
        return 0 if ok else 1


def main(argv=None):
    ap = argparse.ArgumentParser(description="IFZ 联机一键向导")
    ap.add_argument("--game", default=str(DEFAULT_GAME), help="游戏安装目录")
    ap.add_argument("--role", choices=("host", "join", "off"), help="非交互模式：角色")
    ap.add_argument("--ip", help="非交互模式：房主 IP（role=join 时必填）")
    ap.add_argument("--launch", action="store_true", help="改完配置后启动游戏")
    args = ap.parse_args(argv)

    if not args.role:
        path = config_path(args.game)
        if not path.exists():
            print("找不到游戏配置：" + str(path))
            print("请先运行安装器：python modpack/install/install.py --profile complete --sync-config")
            return 2
        try:
            return interactive(args.game)
        except (OSError, ValueError) as exc:
            print("配置文件读不了：" + str(exc))
            return 2

    ok, msg, _ = apply(args.game, args.role, args.ip)
    print(("完成：" if ok else "失败：") + msg)
    if not ok:
        return 1
    if args.role == "host":
        ips = lan_ips()
        if ips:
            print("本机地址：" + " / ".join(ips))
    if args.launch:
        started, message = launch(args.game)
        print(message)
        if not started:
            return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
