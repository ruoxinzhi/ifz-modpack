#!/usr/bin/env python3
"""打一个玩家能直接双击安装的包。

产物：dist/IFZ.ModPack-v<版本>.zip

里面只有玩家需要的东西：
    install.cmd        双击安装
    uninstall.cmd      双击卸载
    install.ps1        实际逻辑
    IFZ.ModPack.dll    模组本体
    0Harmony.dll       Harmony 依赖 —— 原版游戏不自带，DLL 里硬引用它，
                       漏了这个玩家装完就是「装了跟没装一样」（1.3.2 的教训）
    modpack.json       默认配置
    README.txt         三步说明
    CHANGELOG.md       当前版本完整更新说明

用法：python modpack/tools/build_release.py [--skip-build]
"""
import json
import hashlib
import os
import re
import shutil
import subprocess
import sys
import tempfile
import zipfile
from contextlib import contextmanager
from pathlib import Path

HERE = Path(__file__).resolve().parent
MOD = HERE.parent
ROOT = MOD.parent
sys.path.insert(0, str(HERE))
from verification_inputs import candidate_snapshot, read_report, report_summary

DIST = ROOT / "dist"
BIN = MOD / "bin" / "IFZ.ModPack.dll"
HARMONY = MOD / "deps" / "harmony" / "lib" / "net472" / "0Harmony.dll"
RELEASE_SRC = MOD / "install" / "release"
CFG = MOD / "config" / "modpack.json"
INFO = MOD / "src" / "ModPack.cs"
NATIVE = MOD / "native" / "win-x64"
LICENSES = MOD / "licenses"
NATIVE_NAMES = ["datachannel.dll", "msvcp140.dll", "vcruntime140.dll", "vcruntime140_1.dll"]
NATIVE_HASHES = {
    "datachannel.dll": "2c80edaf1900e09d62a8cc71c5495f91c2a2b4606565a49b4c0c248ddf5bf2bc",
    "msvcp140.dll": "0f885b509a685d2bbfa652fed26b5fb31d88fbdab0a978c641d1c7b8aa460aa9",
    "vcruntime140.dll": "d5e4d9a3e835fa679450145d6a7d94e36573a509317111904d9b3712c30d9066",
    "vcruntime140_1.dll": "1f2d41c4aa5db0bc33ebf7b66d72943a817d7ce6cbe880502a9403823633093f",
}

README_TXT = """IFZ.ModPack —— 安装说明

本版完整更新说明见随包 CHANGELOG.md，包含玩法、联机、性能、界面和升级步骤。

一、安装
  1. 先退出游戏（Steam 里也要退）
  2. 双击 install.cmd
  3. 如果没自动找到游戏目录，把 Infection Free Zone 文件夹拖进窗口回车
  4. 看到「完成」后启动游戏，主菜单中会出现「联机模式」

  装完可以打开 游戏目录\\IFZ.ModPack\\install-report.txt 看自检结果。
  里面每一条都应该是 [OK]，最后一行是「结论: OK」。
  如果哪里不对，把这份报告发给我，不用你自己猜。

  文件装在哪（省得你翻不到）：
    Infection Free Zone_Data\\Managed\\IFZ.ModPack.dll   模组本体
    Infection Free Zone_Data\\Managed\\0Harmony.dll      Harmony 依赖（原版游戏没有）
    IFZ.ModPack\\modpack.json                            你的设置
    IFZ.ModPack\\native\\win-x64\\                         WebRTC 与官方 VC++ 运行库
    IFZ.ModPack\\licenses\\                                第三方许可证
  native 文件不会写进游戏根目录，也不会登记成 Unity 程序集。

二、卸载
  双击 uninstall.cmd。会删掉上面两个 DLL 和安装的 native 文件、还原游戏原本的两个启动清单，
  你改过的 modpack.json 会留着。如果这两个 DLL 本来就是你自己的（比如装过
  BepInEx），卸载会把它们还原成原样，不会顺手吃掉。

三、更新
  启用自动更新时，进入主菜单几秒后会检查有没有新版本，
  有就弹窗问你一句。点了下载，退出游戏时自动替换管理 DLL 与 native 运行库，下次启动就是新版。
  不想更就点「这个版本先不更新」；想彻底关掉，把
  IFZ.ModPack/modpack.json 里 Update 的 Enabled 改成 false。

  自动更新不替换安装脚本和默认配置。需要使用新版安装器时，完整解压后运行 install.cmd。
  注意：1.3.2 及更早的版本漏了 Harmony 依赖，装完主菜单不会有联机模式，
  而且它自己修不好（代码根本没跑起来，更新器也没机会运行）。
  装过老版本的，请手动跑一次新的 install.cmd，双击就行，设置会保留。

四、联机服务器
  主菜单搜房间用的是作者开的大厅，你不用配任何东西。大厅地址不写死在模组里，
  客户端每次启动会自己问一遍「现在有哪些节点」，所以作者加机器不用你重装或
  更新模组。

  想连自己的大厅：打开 IFZ.ModPack/modpack.json，把 Multiplayer 里的
  "LobbyUrl" 改成你自己的地址（多台用逗号隔开），保存后回主菜单重开联机面板
  就生效。填了非作者域名的地址，模组会优先用它。

  一次都搜不到房间时：先看是不是被防火墙拦了，再让房主把 IP 和端口直接发你，
  主菜单的联机面板可以手动填地址，这条路不经过大厅。

五、联机入房流程
  公开大厅开房后把房间号发给朋友。客人在「查找房间」搜索房间号或房间名。
  各自保留原来的帧率和垂直同步设置。进房后在「基地与联机」→「概览」→「联机自检」
  查看连接情况。大厅查询耗时、心跳往返和指令回执是不同的时间。
  使用局域网或第三方组网时，房主在「创建房间」选「局域网 / 第三方组网」，
  进图后切换到工具对应的 IP 并复制邀请。客人在「直接加入」选房或输入 IP:端口。
  游戏默认使用 TCP 7777。使用本地端口映射时，客人输入 127.0.0.1:本地映射端口。
  手动加入时核对房主和城市。连接后自动加载房主城市，不要自行选图。
  完整同步后，老玩家恢复原殖民地；新玩家通过原生界面选择并确认自己的总部。
  同时在线最多 8 人（含房主），每人保留独立殖民地；正式同盟需要双方确认。
  所有人须使用同一份正式版本 DLL 和相同游戏版本。

六、日志与反馈
  日志在 游戏目录/IFZ.ModPack.log
  遇到问题请把这份日志和 IFZ.ModPack/install-report.txt 一起发给作者，
  两份都做过脱敏。

七、隐私
  本模组会收集运行日志（错误、联机状态、环境信息）用于排查问题。
  不收集：用户名、完整 IP、Steam ID、房间名、存档内容。
  关闭方式：打开 游戏目录/IFZ.ModPack/modpack.json，
  把 "Telemetry" 里的 "Enabled" 改成 false。

八、授权
  GPL-3.0。源码：https://github.com/ruoxinzhi/ifz-modpack
"""


def version():
    text = INFO.read_text(encoding="utf-8")
    m = re.search(r'public const string Version = "([^"]+)"', text)
    if m is None:
        raise SystemExit("missing ModPackInfo.Version in modpack/src/ModPack.cs")
    return m.group(1)


def verify_cloudflare_defaults():
    source = (MOD / "src" / "NetLobby.cs").read_text(encoding="utf-8")
    match = re.search(r'public const string CloudflareDefaultUrl\s*=\s*"([^"]*)"', source)
    values = [item.strip().rstrip("/") for item in (match.group(1) if match else "").split(",")
              if item.strip()]
    https = [item for item in values if item.startswith("https://")]
    workers = [item for item in https if ".workers.dev" in item]
    custom = [item for item in https if ".workers.dev" not in item]
    if len(https) < 2 or not workers or not custom:
        raise SystemExit(
            "[release] CloudflareDefaultUrl must contain both the formal custom "
            "domain and its workers.dev fallback before a protocol-9 release is packaged")
    return values


def verify_worker_compatibility(version_value):
    config = json.loads((MOD.parent / "cloudflare-lobby" / "wrangler.jsonc").read_text(encoding="utf-8"))
    worker = config.get("vars", {})
    session = (MOD / "src" / "NetSession.cs").read_text(encoding="utf-8")
    mod = (MOD / "src" / "ModPack.cs").read_text(encoding="utf-8")
    protocol = re.search(r'public const int ProtoVersion = (\d+);', session)
    game = re.search(r'public const string GameBuild = "([^"]+)";', mod)
    legacy = re.search(r'public const string LegacyGameBuild = "([^"]+)";', mod)
    worker_builds = [item.strip() for item in str(worker.get("GAME_BUILD", "")).split(",") if item.strip()]
    expected_builds = set()
    if game is not None:
        expected_builds.add(game.group(1))
    if legacy is not None:
        expected_builds.add(legacy.group(1))
    if (worker.get("MOD_VERSION") != version_value
        or protocol is None or worker.get("PROTOCOL_VERSION") != protocol.group(1)
        or game is None or legacy is None or len(worker_builds) != len(expected_builds)
        or set(worker_builds) != expected_builds):
        raise SystemExit("[release] Cloudflare Worker version/protocol/game build does not match the client")
    return worker


def verify_native_hash_sources():
    sums = {}
    for line in (NATIVE / "SHA256SUMS.txt").read_text(encoding="utf-8").splitlines():
        parts = line.split()
        if len(parts) == 2:
            sums[parts[1]] = parts[0].lower()
    updater = (MOD / "src" / "AutoUpdate.cs").read_text(encoding="utf-8")
    embedded = {
        name: digest.lower()
        for name, digest in re.findall(
            r'new KeyValuePair<string,\s*string>\("([^"]+)",\s*"([0-9a-fA-F]{64})"\)',
            updater,
        )
    }
    if sums != NATIVE_HASHES or embedded != NATIVE_HASHES:
        raise SystemExit(
            "[release] native hashes drift between SHA256SUMS.txt, build_release.py and AutoUpdate.cs")


# 框架程序集由 Unity 的 Mono 自带，不用放进包里。
FRAMEWORK = {
    "mscorlib.dll", "system.dll", "system.core.dll", "system.xml.dll",
    "system.drawing.dll", "system.net.http.dll", "system.runtime.dll",
    "system.runtime.serialization.dll", "system.configuration.dll",
    "system.security.dll", "system.transactions.dll", "system.numerics.dll",
    "system.data.dll", "system.xml.linq.dll", "system.componentmodel.dll",
}


def assembly_refs(dll):
    """Return assembly references, or None when metadata cannot be inspected."""
    ps = shutil.which("powershell") or shutil.which("pwsh")
    if not ps:
        return None
    script = ("[Reflection.Assembly]::ReflectionOnlyLoadFrom('%s')"
              ".GetReferencedAssemblies() | ForEach-Object { $_.Name }"
              % str(dll.resolve()).replace("'", "''"))
    r = subprocess.run([ps, "-NoProfile", "-Command", script],
                       capture_output=True, text=True, errors="replace")
    if r.returncode != 0:
        return None
    return [line.strip() for line in (r.stdout or "").splitlines() if line.strip()]


def verify_dependencies(dll, packaged):
    """每个 AssemblyRef 必须有落点：要么原版游戏自带，要么我们打进包里。

    1.3.2 就是漏了这一条：DLL 引用 0Harmony 2.4.3，原版没有、包里也没打，
    玩家装完 DLL 根本不加载，主菜单没有联机模式，而所有测试都是绿的。
    """
    refs = assembly_refs(dll)
    if refs is None:
        raise SystemExit("[release] cannot inspect assembly references; refusing an unverified package: " + str(dll))
    vanilla = {p.name.lower() for p in (ROOT / "binaries" / "managed").glob("*.dll")}
    shipped = {name.lower() for name in packaged}
    gaps = []
    for name in refs:
        f = (name if name.lower().endswith(".dll") else name + ".dll").lower()
        if f in shipped or f in vanilla or f in FRAMEWORK:
            continue
        gaps.append(name)
    if gaps:
        raise SystemExit("[release] 打包缺依赖：%s —— 玩家干净机器上不会加载。"
                         "补进 stage 再打。" % ", ".join(sorted(gaps)))
    print("[release] 依赖校验通过：%d 个引用全部有落点" % len(refs))
    return refs


def assembly_product_version(dll):
    """Read the actual compiled ModPackInfo.Version, not the source filename label."""
    ps = shutil.which("powershell") or shutil.which("pwsh")
    if not ps:
        raise SystemExit("[release] PowerShell is required to verify the compiled mod version")
    path = str(Path(dll).resolve()).replace("'", "''")
    script = ("$a=[Reflection.Assembly]::ReflectionOnlyLoadFrom('" + path + "'); "
              "$t=$a.GetType('IFZ.ModPack.ModPackInfo',$false); "
              "if ($null -eq $t) { exit 2 }; "
              "$f=$t.GetField('Version'); if ($null -eq $f) { exit 3 }; "
              "$f.GetRawConstantValue()")
    result = subprocess.run([ps, "-NoProfile", "-Command", script],
                            capture_output=True, text=True, errors="replace")
    value = (result.stdout or "").strip()
    if result.returncode != 0 or not value:
        raise SystemExit("[release] cannot read ModPackInfo.Version from compiled DLL: " + str(dll))
    return value


def verify_binary_version(dll, expected):
    actual = assembly_product_version(dll)
    if actual != expected:
        raise SystemExit("[release] DLL version %s does not match source version %s; rebuild the current candidate"
                         % (actual, expected))
    return actual


def verify_tested_candidate():
    current = candidate_snapshot(ROOT, include_harness=True)
    report = read_report(ROOT / "modpack" / "tests" / "regression-report.json")
    summary = report_summary(report, current)
    if not summary["freshness"]["matches_candidate"] or summary["all_passed"] is not True:
        raise SystemExit("[release] current DLL and sources are not bound to a passing regression report: "
                         + summary["freshness"]["reason"])
    return current


class DeliveryRecoveryRequired(RuntimeError):
    pass


@contextmanager
def delivery_workspace():
    work = Path(tempfile.mkdtemp(prefix=".ifz-release-", dir=DIST))
    preserve = False
    try:
        yield work
    except DeliveryRecoveryRequired:
        preserve = True
        raise
    finally:
        if not preserve:
            shutil.rmtree(work)


def commit_delivery(artifacts, backup_root):
    """Publish only complete files; restore the previous pair if a rename fails."""
    backups = {}
    for index, (_, target) in enumerate(artifacts):
        if target.exists():
            backup = backup_root / ("previous-" + str(index))
            shutil.copy2(target, backup)
            backups[target] = backup
        else:
            backups[target] = None
    committed = []
    try:
        for candidate, target in artifacts:
            os.replace(candidate, target)
            committed.append(target)
    except BaseException as failure:
        problems = []
        for target in reversed(committed):
            try:
                if backups[target] is None:
                    target.unlink()
                else:
                    os.replace(backups[target], target)
            except OSError as error:
                problems.append(str(target) + ": " + str(error))
        if problems:
            raise DeliveryRecoveryRequired("delivery commit failed; rollback incomplete: "
                + "; ".join(problems) + "; recovery files retained at " + str(backup_root)) from failure
        raise


def build():
    print("[release] 编译")
    r = subprocess.run([sys.executable, str(MOD / "tools" / "compile.py")],
                       capture_output=True, text=True, encoding="utf-8", errors="replace")
    tail = (r.stdout or "").strip().splitlines()
    print("  " + (tail[-1] if tail else "(no output)"))
    if r.returncode != 0:
        print(r.stderr[-2000:])
        raise SystemExit("compile failed")


def stage_archive(work, ver, notes):
    """Build the same isolated archive for regression and for verified delivery."""
    stage = work / "stage"
    stage.mkdir()
    shutil.copy2(BIN, stage / "IFZ.ModPack.dll")
    shutil.copy2(HARMONY, stage / "0Harmony.dll")
    shutil.copy2(CFG, stage / "modpack.json")
    shutil.copytree(NATIVE, stage / "native" / "win-x64")
    shutil.copytree(LICENSES, stage / "licenses")
    for name in ("install.cmd", "uninstall.cmd", "install.ps1"):
        shutil.copy2(RELEASE_SRC / name, stage / name)

    # The source version owns both the package filename and installer receipt.
    ps1 = stage / "install.ps1"
    ps1_text = ps1.read_text(encoding="utf-8-sig")
    ps1_text, n_sub = re.subn(r'version\s*=\s*"[^"]*"', 'version   = "%s"' % ver,
                              ps1_text, count=1)
    if n_sub != 1:
        raise SystemExit("install.ps1 里找不到 version = \"...\"，无法同步版本号")
    ps1.write_text(ps1_text, encoding="utf-8-sig")
    readme = README_TXT.replace("IFZ.ModPack —— 安装说明", "IFZ.ModPack %s —— 安装说明" % ver, 1)
    (stage / "README.txt").write_text(readme, encoding="utf-8-sig", newline="\r\n")
    (stage / "CHANGELOG.md").write_text(notes.read_text(encoding="utf-8"), encoding="utf-8-sig", newline="\n")
    packaged = [path.relative_to(stage).as_posix() for path in stage.rglob("*") if path.is_file()]
    verify_dependencies(stage / "IFZ.ModPack.dll", packaged)
    candidate_zip = work / ("IFZ.ModPack-v%s.zip" % ver)
    with zipfile.ZipFile(candidate_zip, "w", zipfile.ZIP_DEFLATED) as archive:
        for path in sorted(stage.rglob("*")):
            if path.is_file():
                archive.write(path, arcname=path.relative_to(stage).as_posix())
    return candidate_zip, packaged


def main():
    skip = "--skip-build" in sys.argv
    if not skip:
        build()
    if not BIN.is_file():
        raise SystemExit("缺少 %s" % BIN)
    if not HARMONY.is_file():
        raise SystemExit("缺少 Harmony 依赖 %s" % HARMONY)
    for name in NATIVE_NAMES:
        if not (NATIVE / name).is_file():
            raise SystemExit("[release] missing WebRTC native file: " + name)
        actual = hashlib.sha256((NATIVE / name).read_bytes()).hexdigest()
        if actual != NATIVE_HASHES[name]:
            raise SystemExit("[release] WebRTC native hash mismatch: " + name)
    for required_license in ("libdatachannel/LICENSE", "microsoft-vc-runtime/NOTICE.txt"):
        if not (LICENSES / required_license).is_file():
            raise SystemExit("[release] missing third-party notice: " + required_license)

    ver = version()
    verify_cloudflare_defaults()
    verify_worker_compatibility(ver)
    verify_native_hash_sources()
    verify_binary_version(BIN, ver)
    verify_tested_candidate()
    notes = ROOT / "docs" / ("RELEASE-%s.md" % ver)
    if not notes.is_file():
        raise SystemExit("缺少当前版本完整更新说明：%s" % notes)
    DIST.mkdir(exist_ok=True)
    for name in ("install.cmd", "uninstall.cmd", "install.ps1"):
        src = RELEASE_SRC / name
        if not src.is_file():
            raise SystemExit("缺少 modpack/install/release/%s" % name)

    zip_path = DIST / ("IFZ.ModPack-v%s.zip" % ver)
    with delivery_workspace() as work:
        candidate_zip, packaged = stage_archive(work, ver, notes)
        checksum = work / ("SHA256SUMS-v%s.txt" % ver)
        checksum.write_text(
            "%s  %s\n%s  IFZ.ModPack.dll\n"
            % (hashlib.sha256(candidate_zip.read_bytes()).hexdigest(), zip_path.name,
               hashlib.sha256((work / "stage" / "IFZ.ModPack.dll").read_bytes()).hexdigest()),
            encoding="ascii",
        )
        commit_delivery([(candidate_zip, zip_path), (checksum, DIST / checksum.name)], work)

    size = zip_path.stat().st_size
    print("[release] %s  (%.1f KB, %d 个文件)" % (zip_path.name, size / 1024.0, len(packaged)))
    print("[release] 内容: installers / assemblies / config / docs / native win-x64 / licenses")
    print("[release] SHA256SUMS: %s" % ("SHA256SUMS-v%s.txt" % ver))

    print("[release] 协议 9 只发布完整 zip；不再生成无法携带 native 运行库的裸 DLL")
    return 0


if __name__ == "__main__":
    sys.exit(main())
