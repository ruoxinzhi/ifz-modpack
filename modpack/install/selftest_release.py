"""发布版安装器（install.ps1）的干净环境自检。

为什么单独写：`selftest.py` 测的是开发用的 `install.py`，而且它造的假游戏目录里
**预先塞了 0Harmony.dll**（`write_bytes(b"existing assembly")`）——断言验的是「装完之后
它还在」。于是「发布包漏了 Harmony」这种错，测一辈子都是绿的。1.3.2 就是这么发出去的：
玩家干净机器上 DLL 加载失败，主菜单没有联机模式，只有 IFZ.ModPack/modpack.json。

这个自检从**没有 Harmony 的树**开始（玩家的真实起点），验的是「装完能不能加载」：

  * 干跑不落盘
  * 干净树安装：两个 DLL 到位、两条注册都在、自检报告结论 OK
  * 重复安装幂等：登记不会重复
  * 卸载：两个 DLL 消失、两个 json 逐字节还原、配置保留、台账清掉
  * 玩家原本有别的 Harmony：备份后替换，卸载还原
  * 安装包缺 Harmony：直接拒绝，一个文件都不写
"""
import hashlib
import json
import shutil
import subprocess
import sys
import tempfile
from pathlib import Path

MOD = Path(__file__).resolve().parents[1]
RELEASE = MOD / "install" / "release"
PRISTINE = MOD / "install" / "_pristine"
HARMONY_SRC = MOD / "deps" / "harmony" / "lib" / "net472" / "0Harmony.dll"
CFG = MOD / "config" / "modpack.json"
NATIVE = MOD / "native" / "win-x64"
NATIVE_NAMES = ("datachannel.dll", "msvcp140.dll", "vcruntime140.dll", "vcruntime140_1.dll")
DATA_NAME = "Infection Free Zone_Data"

results = []


def sha(path):
    return hashlib.sha256(Path(path).read_bytes()).hexdigest()


def check(label, condition, detail=""):
    print(("PASS  " if condition else "FAIL  ") + label + ("" if not detail else " | " + detail))
    results.append(bool(condition))
    return bool(condition)


def decode(raw):
    for enc in ("utf-8", "gbk"):
        try:
            return raw.decode(enc)
        except UnicodeDecodeError:
            continue
    return raw.decode("utf-8", errors="replace")


def ps(script, *args):
    proc = subprocess.run(["powershell", "-NoProfile", "-ExecutionPolicy", "Bypass",
                           "-File", str(script), *args],
                          capture_output=True)
    return proc.returncode, decode(proc.stdout or b"") + decode(proc.stderr or b"")


def make_package(root, with_harmony=True):
    """伪造一个解压后的发布包：脚本 + 两个 DLL + 配置。"""
    pkg = root / "package"
    pkg.mkdir(parents=True)
    for name in ("install.cmd", "uninstall.cmd", "install.ps1"):
        shutil.copy2(RELEASE / name, pkg / name)
    (pkg / "IFZ.ModPack.dll").write_bytes(b"MZ fake modpack assembly")
    if with_harmony:
        shutil.copy2(HARMONY_SRC, pkg / "0Harmony.dll")
    shutil.copy2(CFG, pkg / "modpack.json")
    shutil.copytree(NATIVE, pkg / "native" / "win-x64")
    shutil.copytree(MOD / "licenses", pkg / "licenses")
    (pkg / "README.txt").write_text("stub", encoding="utf-8")
    return pkg


def unzip_package(root, zip_path):
    """按玩家实际流程：把发布包解压出来，用里面的脚本装。"""
    import zipfile
    pkg = root / "unzipped"
    pkg.mkdir(parents=True)
    with zipfile.ZipFile(zip_path) as zf:
        zf.extractall(pkg)
    return pkg


def make_game(root, harmony=None):
    """干净的游戏目录：有托管目录和两个启动清单，但没有 Harmony。"""
    game = root / "Infection Free Zone"
    data = game / DATA_NAME
    (data / "Managed").mkdir(parents=True)
    (data / "StreamingAssets" / "Biomes").mkdir(parents=True)
    (data / "Managed" / "Assembly-CSharp.dll").write_bytes(b"MZ game assembly")
    for name in ("ScriptingAssemblies.json", "RuntimeInitializeOnLoads.json"):
        shutil.copy2(PRISTINE / name, data / name)
    if harmony is not None:
        (data / "Managed" / "0Harmony.dll").write_bytes(harmony)
    return game


def tree(game):
    return {str(p.relative_to(game)): sha(p) for p in game.rglob("*") if p.is_file()}


def names(data):
    return json.loads((data / "ScriptingAssemblies.json").read_text(encoding="utf-8-sig"))["names"]


def entry_count(data):
    root = json.loads((data / "RuntimeInitializeOnLoads.json").read_text(encoding="utf-8-sig"))["root"]
    return sum(1 for e in root if e.get("assemblyName") == "IFZ.ModPack")


def report_ok(game):
    p = game / "IFZ.ModPack" / "install-report.txt"
    if not p.exists():
        return False, "报告文件不存在"
    text = p.read_text(encoding="utf-8-sig")
    return ("结论: OK" in text), ("ok" if "结论: OK" in text else text.strip().splitlines()[-1:])


def ownership_checks(root, pkg):
    game = make_game(root / "ownership", harmony=b"original framework")
    dll = game / DATA_NAME / "Managed" / "0Harmony.dll"
    script = pkg / "install.ps1"
    rc, _ = ps(script, "-GamePath", str(game))
    dll.unlink()  # e.g. game file repair removed the injected copy
    repair, _ = ps(script, "-GamePath", str(game))
    remove, _ = ps(script, "-GamePath", str(game), "-Uninstall")
    check("repair of missing Harmony retains ownership of the original backup",
          rc == repair == remove == 0 and dll.is_file() and dll.read_bytes() == b"original framework")

    game = make_game(root / "lost-original", harmony=b"existing framework")
    rc, _ = ps(script, "-GamePath", str(game))
    (game / "IFZ.ModPack" / "backup" / "0Harmony.dll.orig").unlink()
    before = tree(game)
    repair, _ = ps(script, "-GamePath", str(game))
    check("repair refuses a lost original Harmony backup before writing", rc == 0 and repair != 0 and tree(game) == before)

    game = make_game(root / "unmanaged", harmony=b"other framework")
    (game / DATA_NAME / "Managed" / "IFZ.ModPack.dll").write_bytes(b"external assembly")
    before = tree(game)
    ps(script, "-GamePath", str(game), "-Uninstall")
    check("uninstall without any install records preserves unmanaged files", tree(game) == before)


def main():
    zip_mode = None
    if "--zip" in sys.argv:
        zip_mode = Path(sys.argv[sys.argv.index("--zip") + 1])
        if not zip_mode.is_file():
            raise SystemExit("找不到发布包：%s" % zip_mode)

    with tempfile.TemporaryDirectory(prefix="ifz-release-selftest-") as tmp:
        root = Path(tmp)

        # --- 干净树：安装前的样子 ---------------------------------------
        game = make_game(root / "clean")
        data = game / DATA_NAME
        if zip_mode is not None:
            pkg = unzip_package(root / "clean", zip_mode)
        else:
            pkg = make_package(root / "clean")
        before_jsons = {n: sha(data / n) for n in
                        ("ScriptingAssemblies.json", "RuntimeInitializeOnLoads.json")}
        before_tree = tree(game)

        rc, out = ps(pkg / "install.ps1", "-GamePath", str(game), "-DryRun")
        check("dry-run exits 0", rc == 0, out.strip().splitlines()[-1] if out.strip() else "")
        check("dry-run writes nothing",
              tree(game) == before_tree and not (game / "IFZ.ModPack").exists())

        rc, out = ps(pkg / "install.ps1", "-GamePath", str(game))
        check("clean install exits 0", rc == 0, out.strip().splitlines()[-1] if out.strip() else "")
        managed = data / "Managed"
        check("mod assembly lands in _Data/Managed",
              (managed / "IFZ.ModPack.dll").exists())
        check("harmony dependency is installed on a clean machine",
              (managed / "0Harmony.dll").exists()
              and sha(managed / "0Harmony.dll") == sha(HARMONY_SRC),
              "1.3.2 就是漏了这个：玩家机器上没有 0Harmony，DLL 直接不加载")
        native = game / "IFZ.ModPack" / "native" / "win-x64"
        check("WebRTC native runtime and app-local VC libraries land outside Managed",
              all((native / name).is_file() and sha(native / name) == sha(NATIVE / name)
                  for name in NATIVE_NAMES))
        check("third-party WebRTC and Microsoft notices are installed beside the runtime",
              (game / "IFZ.ModPack" / "licenses" / "libdatachannel" / "LICENSE").is_file()
              and (game / "IFZ.ModPack" / "licenses" / "microsoft-vc-runtime" / "NOTICE.txt").is_file())
        n = names(data)
        check("both assemblies registered in ScriptingAssemblies",
              "IFZ.ModPack.dll" in n and "0Harmony.dll" in n
              and not any(name in n for name in NATIVE_NAMES))
        sa = json.loads((data / "ScriptingAssemblies.json").read_text(encoding="utf-8-sig"))
        check("assembly names/types stay aligned", len(sa["names"]) == len(sa["types"]))
        check("bootstrap hook registered", entry_count(data) == 1)
        check("default config written", (game / "IFZ.ModPack" / "modpack.json").exists())
        ok, detail = report_ok(game)
        check("install report says OK", ok, str(detail))
        mf = json.loads((game / "IFZ.ModPack" / "install-record.json").read_text(encoding="utf-8-sig"))
        check("manifest records that harmony was ours", mf["harmony"]["installed"] is True)

        # --- 重复安装：不许登记两遍 -------------------------------------
        rc, out = ps(pkg / "install.ps1", "-GamePath", str(game))
        n2 = names(data)
        check("re-install exits 0 and stays idempotent",
              rc == 0 and n2.count("0Harmony.dll") == 1 and n2.count("IFZ.ModPack.dll") == 1
              and entry_count(data) == 1,
              "names=%d" % len(n2))

        # --- 卸载：还原到安装前 -----------------------------------------
        rc, out = ps(pkg / "install.ps1", "-GamePath", str(game), "-Uninstall")
        check("uninstall exits 0", rc == 0, out.strip().splitlines()[-1] if out.strip() else "")
        check("both dlls removed",
              not (managed / "IFZ.ModPack.dll").exists()
              and not (managed / "0Harmony.dll").exists())
        check("WebRTC native files removed on uninstall",
              not any((native / name).exists() for name in NATIVE_NAMES))
        check("boot manifests restored byte-for-byte",
              {k: sha(data / k) for k in before_jsons} == before_jsons)
        check("player config survives uninstall",
              (game / "IFZ.ModPack" / "modpack.json").exists())
        check("manifest and report cleaned up",
              not (game / "IFZ.ModPack" / "install-record.json").exists()
              and not (game / "IFZ.ModPack" / "install-report.txt").exists())
        ownership_checks(root, pkg)

        # --- 玩家原本就有别人的 Harmony（BepInEx）：替换后要能还原 ------
        game = make_game(root / "bepinex", harmony=b"someone else's harmony 2.3")
        data = game / DATA_NAME
        foreign = (data / "Managed" / "0Harmony.dll").read_bytes()
        rc, out = ps(pkg / "install.ps1", "-GamePath", str(game))
        check("foreign harmony install exits 0", rc == 0)
        check("foreign harmony replaced by 2.4.3",
              sha(data / "Managed" / "0Harmony.dll") == sha(HARMONY_SRC))
        mf = json.loads((game / "IFZ.ModPack" / "install-record.json").read_text(encoding="utf-8-sig"))
        check("manifest records the replacement", mf["harmony"]["replaced"] is True)
        rc, out = ps(pkg / "install.ps1", "-GamePath", str(game), "-Uninstall")
        check("foreign harmony restored on uninstall",
              rc == 0 and (data / "Managed" / "0Harmony.dll").read_bytes() == foreign,
              "玩家自己的 mod 框架不能被卸载流程吃掉")

        # --- native 版本升级：旧文件由本安装器安装，不能误记成玩家原件 --------
        game = make_game(root / "native-upgrade")
        data = game / DATA_NAME
        rc, out = ps(pkg / "install.ps1", "-GamePath", str(game))
        check("native upgrade fixture installs package A", rc == 0)
        upgraded = game / "IFZ.ModPack" / "native" / "win-x64" / "datachannel.dll"
        upgraded.write_bytes(b"installer-owned native version A")
        old_harmony = data / "Managed" / "0Harmony.dll"
        old_harmony.write_bytes(b"installer-owned harmony version A")
        rc, out = ps(pkg / "install.ps1", "-GamePath", str(game))
        manifest = json.loads((game / "IFZ.ModPack" / "install-record.json")
                              .read_text(encoding="utf-8-sig"))
        record = next(item for item in manifest["native"] if item["name"] == "datachannel.dll")
        saved_old = game / "IFZ.ModPack" / "backup" / "native" / "win-x64" / "datachannel.dll.orig"
        check("native package upgrade keeps installer ownership instead of backing up its own old file",
              rc == 0 and sha(upgraded) == sha(NATIVE / "datachannel.dll")
              and record["installed"] is True and record["replaced"] is False
              and not saved_old.exists())
        rc, out = ps(pkg / "install.ps1", "-GamePath", str(game), "-Uninstall")
        check("uninstall after native package upgrade removes the runtime",
              rc == 0 and not upgraded.exists() and not saved_old.exists())
        check("uninstall after Harmony upgrade removes the installer-owned runtime",
              rc == 0 and not old_harmony.exists())

        # --- 安装包缺 Harmony：必须当场拒绝，且一个文件都不写 ----------
        game = make_game(root / "broken")
        data = game / DATA_NAME
        complete_pkg = pkg
        pkg = root / "broken" / "package"
        shutil.copytree(complete_pkg, pkg, ignore=shutil.ignore_patterns("0Harmony.dll"))
        before_tree = tree(game)
        rc, out = ps(pkg / "install.ps1", "-GamePath", str(game))
        check("package without harmony is rejected",
              rc != 0 and "0Harmony.dll" in out,
              [l for l in out.splitlines() if "0Harmony" in l][:1].__str__())
        check("rejected install writes nothing", tree(game) == before_tree)

        # --- 选错目录：不许乱写 -----------------------------------------
        wrong = root / "not-a-game"
        wrong.mkdir()
        (wrong / "readme.txt").write_text("x", encoding="utf-8")
        rc, out = ps(complete_pkg / "install.ps1", "-GamePath", str(wrong))
        check("wrong folder is refused", rc != 0 and not (wrong / "IFZ.ModPack").exists())

    passed = sum(results)
    print("\nRELEASE SELFTEST:", "PASS" if passed == len(results) else "FAIL",
          passed, "/", len(results))
    return 0 if passed == len(results) else 1


if __name__ == "__main__":
    sys.exit(main())
