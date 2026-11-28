#!/usr/bin/env python3
"""打一个玩家能直接双击安装的包。

产物：dist/IFZ.ModPack-v<版本>.zip

里面只有玩家需要的东西：
    install.cmd        双击安装
    uninstall.cmd      双击卸载
    install.ps1        实际逻辑
    IFZ.ModPack.dll    模组本体
    modpack.json       默认配置
    README.txt         三步说明

用法：python modpack/tools/build_release.py [--skip-build]
"""
import json
import os
import re
import shutil
import subprocess
import sys
import zipfile
from pathlib import Path

HERE = Path(__file__).resolve().parent
MOD = HERE.parent
ROOT = MOD.parent
DIST = ROOT / "dist"
BIN = MOD / "bin" / "IFZ.ModPack.dll"
RELEASE_SRC = MOD / "install" / "release"
CFG = MOD / "config" / "modpack.json"
INFO = MOD / "src" / "ModPack.cs"

README_TXT = """IFZ.ModPack —— 安装说明

一、安装
  1. 先退出游戏（Steam 里也要退）
  2. 双击 install.cmd
  3. 如果没自动找到游戏目录，把 Infection Free Zone 文件夹拖进窗口回车
  4. 看到「完成」后启动游戏

二、卸载
  双击 uninstall.cmd，会把游戏目录里改动过的文件还原。

三、更新
  装好之后不用再手动下包。主菜单起来几秒会自己问一次有没有新版本，
  有就弹窗问你一句。点了下载，退出游戏时自动替换，下次启动就是新版。
  不想更就点「这个版本先不更新」；想彻底关掉，把
  IFZ.ModPack/modpack.json 里 Update 的 Enabled 改成 false。

四、日志与反馈
  日志在 游戏目录/IFZ.ModPack.log
  遇到问题请把这份日志发给作者，它已经做过脱敏。

五、隐私
  本模组会收集运行日志（错误、联机状态、环境信息）用于排查问题。
  不收集：用户名、完整 IP、Steam ID、房间名、存档内容。
  关闭方式：打开 游戏目录/IFZ.ModPack/modpack.json，
  把 "Telemetry" 里的 "Enabled" 改成 false。

六、授权
  GPL-3.0。源码：https://github.com/ruoxinzhi/ifz-modpack
"""


def version():
    text = INFO.read_text(encoding="utf-8")
    m = re.search(r'public const string Version = "([^"]+)"', text)
    return m.group(1) if m else "0.0.0"


def build():
    print("[release] 编译")
    r = subprocess.run([sys.executable, str(MOD / "tools" / "compile.py")],
                       capture_output=True, text=True, encoding="utf-8", errors="replace")
    tail = (r.stdout or "").strip().splitlines()
    print("  " + (tail[-1] if tail else "(no output)"))
    if r.returncode != 0:
        print(r.stderr[-2000:])
        raise SystemExit("compile failed")


def main():
    skip = "--skip-build" in sys.argv
    if not skip:
        build()
    if not BIN.is_file():
        raise SystemExit("缺少 %s" % BIN)

    ver = version()
    DIST.mkdir(exist_ok=True)
    for name in ("install.cmd", "uninstall.cmd", "install.ps1"):
        src = RELEASE_SRC / name
        if not src.is_file():
            raise SystemExit("缺少 modpack/install/release/%s" % name)

    stage = DIST / "stage"
    if stage.exists():
        shutil.rmtree(stage)
    stage.mkdir()

    shutil.copy2(BIN, stage / "IFZ.ModPack.dll")
    shutil.copy2(CFG, stage / "modpack.json")
    for name in ("install.cmd", "uninstall.cmd", "install.ps1"):
        shutil.copy2(RELEASE_SRC / name, stage / name)
    (stage / "README.txt").write_text(README_TXT, encoding="utf-8-sig", newline="\r\n")

    zip_path = DIST / ("IFZ.ModPack-v%s.zip" % ver)
    if zip_path.exists():
        zip_path.unlink()
    with zipfile.ZipFile(zip_path, "w", zipfile.ZIP_DEFLATED) as z:
        for f in sorted(stage.iterdir()):
            z.write(f, arcname=f.name)
    shutil.rmtree(stage)

    size = zip_path.stat().st_size
    print("[release] %s  (%.1f KB, %d 个文件)" % (zip_path.name, size / 1024.0, 6))
    print("[release] 内容: install.cmd / uninstall.cmd / install.ps1 / "
          "IFZ.ModPack.dll / modpack.json / README.txt")

    # 裸 DLL 一起放进 dist：游戏内更新器优先拉它（不用解包），README 里也让人能
    # 手动替换。发布时两个附件都传上去。
    bare = DIST / "IFZ.ModPack.dll"
    shutil.copy2(BIN, bare)
    print("[release] %s  (%.1f KB, 更新器直接取这个)"
          % (bare.name, bare.stat().st_size / 1024.0))
    return 0


if __name__ == "__main__":
    sys.exit(main())
