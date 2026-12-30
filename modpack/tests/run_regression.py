"""Post-fix regression gate for IFZ.ModPack.

Runs the real C# sources under a stubbed Unity/Harmony .NET 8 host, plus the installer
self-test, the offline Roslyn build, the preset generator and static source assertions.

  python modpack/tests/run_regression.py
  python modpack/tests/run_regression.py --harness-only   # used by .hunt/evidence/repro.py Probe B
"""
import ast
import hashlib
import json
import os
import re
import subprocess
import sys
import tempfile
import zipfile
from pathlib import Path

# Windows Chinese consoles commonly expose GBK, while regression names and
# evidence details can contain symbols such as "✓". Keep the test runner
# running after decoding child-process output instead of crashing in print().
for _stream in (sys.stdout, sys.stderr):
    try:
        _stream.reconfigure(encoding="utf-8", errors="replace")
    except AttributeError:
        pass

ROOT = Path(__file__).resolve().parents[2]
TESTS = Path(__file__).resolve().parent
MOD = ROOT / "modpack"
SDK = ROOT / "tools" / "dotnet-sdk" / "dotnet.exe"
PROJ = TESTS / "IFZ.ModPack.Tests.csproj"
HARNESS_DLL = TESTS / "bin" / "Release" / "net8.0" / "IFZ.ModPack.Tests.dll"
REPORT = TESTS / "regression-report.json"
sys.path.insert(0, str(MOD / "tools"))
from verification_inputs import LEGACY_MANAGED, candidate_snapshot, file_sha, source_fingerprint


REQUIRED_FIX_ASSERTIONS = {
    "multi-host registration, per-host heartbeat and lease recovery": (
        "联机大厅：房主的实际登记流程为每台大厅保存独立房间号和令牌",
        "联机大厅：两台真实登记大厅都收到各自租约的心跳",
        "联机全流程：新房间启动后旧心跳不复活且不触碰下一份旧租约",
        "联机全流程：远端注销等待最后一条旧心跳结束后再删除所有租约",
        "联机大厅：404 租约使用原房间描述重新登记并替换 code/token",
    ),
    "save guard and private purse persistence": (
        "Guest authority: an in-flight native save rejects resource-changing guest commands",
        "Private purse snapshot: physical and virtual balances are captured separately",
        "Private purse snapshot: resource age buckets survive save and load",
        "Private purse snapshot: native production statistics survive restoration without invented usage",
        "Private purse snapshot: historical flat purse saves retain their physical balances",
    ),
    "combined global-disable telemetry reload": (
        "F-013 global disable also retires the already booted telemetry uploader",
    ),
    "updater loader target resolution": (
        "Stage 117 the swap script finds the game relative to itself",
    ),
    "large colony population scan reuse": (
        "Gameplay colonies: repeated population and owner reads reuse the same 1000-person scan",
        "Gameplay colonies: untracked population changes refresh within the bounded cache interval",
        "Gameplay colonies: replacing the captured citizen controller invalidates immediately",
        "Gameplay colonies: an empty live roster does not resurrect tracked residents",
    ),
    "night event settlement, click feedback and clear copy": (
        "Decisions: a default click during a save restores the original prompt without settling it",
        "Night events: a shortage names the required wood without attempting a native removal",
        "Night events: an unaffordable default releases the queue without charging Rats",
        "Night events: an unaffordable default releases the queue without charging Trader",
        "Night events: an unpaid expiry retires once without leaving a permanent modal",
        "Night events: a failed delivery explains the refund on screen and permits one retry",
        "Night event settlement: a successful exchange commits both stock changes and receipts",
        "Night event settlement: failed incoming goods refund prior payment and emit no success receipt",
        "Night event settlement: an incoming-resource shortfall tells the player the shortage and refund outcome",
        "Night event settlement: a later resource failure rolls back every earlier payment",
        "Night event copy: every card has two concrete player-facing choices and no internal resource ids",
        "Night event copy: configured percentages, duration, population, and resource choice match actual effects",
        "Night event copy: every resource trade and timed consequence is disclosed in the decision body",
        "夜间事件：点击原生选项只结算一次、关闭原事件并反馈实际影响",
        "夜间事件：资源不足时保留选择并解释失败，不伪装成已完成",
    ),
    "room joining credential, admission and failed native load recovery": (
        "Identity credential: the saved schema contains a complete 2048-bit private key across runtimes",
        "Identity credential: moving storage preserves an existing installation credential",
        "Multi-room: production joining stores private credentials under the local user profile",
        "Multi-room: production joining completes a proved TCP handshake when installation credential storage is blocked",
        "UI title lobby: a cached full room still queues identity verification for a returning player",
        "UI title lobby: a full LAN beacon preserves its identity verification action",
        "Guest city recovery: the native main menu releases the failed join for a new attempt False",
        "Guest city recovery: the native main menu releases the failed join for a new attempt True",
    ),
}
CURRENT_FIX_ASSERTIONS = {key: value for key, value in REQUIRED_FIX_ASSERTIONS.items()
                         if key != "multi-host registration, per-host heartbeat and lease recovery"}


def has_passed_assertion(output, name):
    prefix = "PASS  " + name
    return any(line == prefix or line.startswith(prefix + " | ")
               for line in output.splitlines())


def current_fix_assertions(output):
    return {group: all(has_passed_assertion(output, name) for name in names)
            for group, names in REQUIRED_FIX_ASSERTIONS.items()}


def env():
    e = os.environ.copy()
    e.update({
        "DOTNET_CLI_TELEMETRY_OPTOUT": "1",
        "DOTNET_NOLOGO": "1",
        "DOTNET_SKIP_FIRST_TIME_EXPERIENCE": "1",
    })
    return e


def _decode(raw):
    """子进程用什么编码输出，不能假设。

    harness 是 .NET 程序，在 Windows 管道下按系统代码页写中文（中文系统是 GBK），
    Python 子进程在被重定向时同样走 locale 编码。写死 UTF-8 会把中文测试名解成
    U+FFFD，verified() 按中文名去匹配通过行就永远匹配不到——那不是测试失败，
    是测不出：真实的失败也会被同一条路径咽掉。
    """
    if not raw:
        return ""
    for enc in ("utf-8", "gbk"):
        try:
            return raw.decode(enc)
        except UnicodeDecodeError:
            continue
    return raw.decode("utf-8", "replace")


def run(cmd, cwd=ROOT):
    p = subprocess.run(cmd, cwd=str(cwd), env=env(), capture_output=True)
    return subprocess.CompletedProcess(p.args, p.returncode,
                                       _decode(p.stdout), _decode(p.stderr))


def build_harness():
    if not SDK.exists():
        raise SystemExit("local .NET SDK missing: " + str(SDK))
    p = run([str(SDK), "build", str(PROJ), "-c", "Release", "--nologo", "-t:Rebuild",
             "-p:UseSharedCompilation=false", "-v:quiet"])
    return p.returncode == 0, ((p.stdout or "") + (p.stderr or "")).strip()


def run_harness():
    p = run([str(SDK), str(HARNESS_DLL)])
    return p.returncode == 0, (p.stdout or "") + (p.stderr or "")


def finish_report(results, harness_output, ui_output, source_before, plugin_tested, harness_tested,
                  preset_tested=None):
    candidate = candidate_snapshot(ROOT, include_harness=True)
    stable = (source_before == candidate["sources"] and plugin_tested is not None
              and harness_tested is not None and plugin_tested == candidate["plugin_sha256"]
              and harness_tested == candidate["harness_sha256"]
              and preset_tested == candidate["preset_report_sha256"])
    bound_results = list(results) + [{
        "name": "Verification inputs remained unchanged throughout the run",
        "passed": stable,
        "detail": "content hashes bind sources, references and tested assemblies",
    }]
    passed = sum(1 for result in bound_results if result["passed"])
    report = {"checks": bound_results, "passed": passed, "total": len(bound_results),
              "all_passed": passed == len(bound_results), "candidate": candidate,
              "inputs_stable": stable, "harness_output": harness_output, "ui_output": ui_output}
    REPORT.write_text(json.dumps(report, indent=2, ensure_ascii=False), encoding="utf-8")
    return report


def source_precedes(source, first, second):
    left, right = source.find(first), source.find(second)
    return left >= 0 and right >= 0 and left < right


def main():
    harness_only = "--harness-only" in sys.argv
    source_before = source_fingerprint(ROOT)
    ok, build_out = build_harness()
    if not ok:
        print("HARNESS BUILD FAILED:\n" + build_out[:4000])
        return 1
    harness_tested = file_sha(HARNESS_DLL)
    ok, harness_out = run_harness()
    print(harness_out.rstrip())
    if harness_only:
        missing = [group for group, passed in current_fix_assertions(harness_out).items() if not passed]
        if missing:
            print("FAIL current fix behavior assertions missing: " + ", ".join(missing))
        return 0 if ok and not missing else 1

    results = []

    def check(name, passed, detail=""):
        results.append({"name": name, "passed": bool(passed), "detail": detail})
        print(("PASS  " if passed else "FAIL  ") + name + ((" | " + detail) if detail else ""))

    def verified(name):
        return has_passed_assertion(harness_out, name)

    for group, passed in current_fix_assertions(harness_out).items():
        check("Current fix behavior: " + group, passed,
              "each named production-behavior assertion ran in the current runtime harness")

    check("C# runtime harness (F-002/F-003/F-005/F-008/F-009 + Stage 9/11/12/13/14/15/16)", ok,
          "HARNESS: PASS" if ok else "HARNESS: FAIL")
    for line in harness_out.splitlines():
        if line.startswith("FAIL"):
            check("harness assertion", False, line)

    ui = run([str(SDK), str(HARNESS_DLL), "--ui-art-only"])
    ui_out = (ui.stdout or "") + (ui.stderr or "")
    print(ui_out.rstrip())

    def ui_verified(name):
        return has_passed_assertion(ui_out, name)

    check("Native UI presentation and interaction regression",
          ui.returncode == 0 and "HARNESS: PASS (0 failures)" in ui_out,
          "%d executed assertions" % sum(line.startswith("PASS  ") for line in ui_out.splitlines()))

    p = run(["cmd.exe", "/d", "/c", "npm test -- --run"],
            cwd=ROOT / "cloudflare-lobby")
    worker_out = (p.stdout or "") + (p.stderr or "")
    worker_tail = [line.strip() for line in worker_out.splitlines()
                   if "Tests" in line and "passed" in line]
    worker_count = re.search(r"Tests\s+(\d+) passed", worker_out)
    check("Cloudflare Worker control-plane runtime",
          p.returncode == 0 and worker_count is not None and int(worker_count.group(1)) >= 11,
          worker_tail[-1] if worker_tail else worker_out[-1000:])

    p = run([sys.executable, "-B", str(TESTS / "test_lobby_room_identity.py")])
    check("multi-room lobby identity HTTP / restart / validation", p.returncode == 0,
          ((p.stdout or "") + (p.stderr or ""))[-1400:] if p.returncode else "3 / 3")
    for name in (
        "Multi-room: changed room never starts loading another world",
        "Multi-room: stale full room cannot hide a new room at the same address",
        "Multi-room: leave discards stale building deltas and displayed stock",
        "Multi-room: occupied port does not replace or activate the saved host identity",
        "Multi-room: native initialization of an offered host city keeps the guest connection",
        "Multi-room: the production reconnect carries its pinned identity into the new handshake",
        "Multi-room: same save restores world identity and a fresh world gets another",
        "Multi-room: native confirmation approve affects only its live offer",
        "Multi-room: native confirmation stale affects only its live offer",
        "Multi-room: unavailable native confirmation stops joining with a visible explanation",
        "Multi-room: a bare address join installs native room confirmation",
    ):
        check(name, verified(name), "executed production behavior")

    # Install and tool checks must consume the freshly compiled candidate.
    p = run([sys.executable, str(MOD / "tools" / "compile.py")])
    co = (p.stdout or "") + (p.stderr or "")
    check("net472 plugin compile", p.returncode == 0 and "OK:" in co,
          [line for line in co.splitlines() if line.startswith("OK:")][:1].__str__())
    plugin = MOD / "bin" / "IFZ.ModPack.dll"
    plugin_tested = file_sha(plugin) if p.returncode == 0 and plugin.is_file() else None

    legacy_managed = ROOT / LEGACY_MANAGED
    native_targets = [("Native game contracts: building IL, NPC isolation, native consumption and movement boundaries", [])]
    if legacy_managed.is_dir():
        native_targets.append(("Native game contracts: 0.26.12.2 14 BETA", [str(legacy_managed)]))
    native_dll, build_error = None, "current plugin compilation failed"
    if plugin_tested is not None:
        native_project = MOD / "tools" / "NativeBuildGateProbe" / "NativeBuildGateProbe.csproj"
        native_build = run([str(SDK), "build", str(native_project), "-c", "Release", "--nologo",
                            "-t:Rebuild", "-p:UseSharedCompilation=false", "-v:quiet"])
        build_error = (native_build.stdout or "") + (native_build.stderr or "")
        if native_build.returncode == 0:
            native_dll = native_project.parent / "bin" / "Release" / "net8.0" / "NativeBuildGateProbe.dll"
    # Load each game's assemblies in a fresh process, against the same compiled plugin.
    for label, args in native_targets:
        if native_dll is None:
            check(label, False, build_error[-1800:])
            continue
        native_result = run([str(SDK), str(native_dll), str(ROOT), *args])
        native_out = (native_result.stdout or "") + (native_result.stderr or "")
        print(native_out.rstrip())
        check(label, native_result.returncode == 0, native_out[-1800:])

    # Installer end-to-end (includes both F-001 rollback scenarios).
    p = run([sys.executable, str(MOD / "install" / "selftest.py")])
    st = (p.stdout or "") + (p.stderr or "")
    tail = [l for l in st.splitlines() if l.startswith("SELFTEST:")]
    check("installer selftest", p.returncode == 0 and "SELFTEST: PASS" in st,
          tail[-1] if tail else "no SELFTEST line")

    # The tool suite consumes generated field and preset indexes. Rebuild them
    # before the isolated tool tests and before the delivery manifest; a clean
    # checkout must not depend on stale generated files from an earlier run.
    p = run([sys.executable, str(MOD / "tools" / "extract_fields.py")])
    check("config field index", p.returncode == 0 and "config classes:" in ((p.stdout or "") + (p.stderr or "")),
          ((p.stdout or "") + (p.stderr or ""))[-1200:])
    p = run([sys.executable, str(MOD / "tools" / "build_presets.py")])
    preset_out = (p.stdout or "") + (p.stderr or "")
    check("preset generator", p.returncode == 0 and "skipped: 0" in preset_out
          and "22 balanced / 22 aggressive" in preset_out,
          preset_out.strip().splitlines()[-1] if preset_out.strip() else "")
    preset_report = ROOT / "index" / "preset-validation.json"
    preset_tested = file_sha(preset_report) if p.returncode == 0 and preset_report.is_file() else None

    p = run([sys.executable, "-m", "unittest", "modpack.tests.test_full_audit_tools",
             "modpack.tests.test_verification_evidence", "modpack.tests.test_field_index", "-v"])
    tools_out = (p.stdout or "") + (p.stderr or "")
    full_tools_ok = p.returncode == 0 and re.search(r"Ran [1-9][0-9]* tests?", tools_out) is not None
    check("Full audit tools: installation rollback, relay admission and log validation",
          full_tools_ok,
          tools_out[-1800:] if p.returncode else next(
              (line for line in tools_out.splitlines() if line.startswith("Ran ")), "no tests executed"))

    # Inventory is refreshed after generated indexes exist and before checks
    # that consume their candidate hashes.
    p = run([sys.executable, str(MOD / "tools" / "build_manifest.py")])
    check("delivery manifest matches the freshly compiled candidate", p.returncode == 0,
          "refreshed after compile" if p.returncode == 0 else ((p.stdout or "") + (p.stderr or ""))[-1200:])

    m = json.loads((MOD / "data" / "manifest.json").read_text(encoding="utf-8"))
    check("biome overlay coverage", m["skipped"] == 0
          and m["balanced"]["files"] == 22 and m["aggressive"]["files"] == 22
          and (MOD / "data" / "Biomes" / "mediterranean_north_america.json").exists(),
          "skipped=%s balanced=%s aggressive=%s" %
          (m["skipped"], m["balanced"]["files"], m["aggressive"]["files"]))
    check("trailing-comma repairs recorded", len(m["parse_repairs"]["balanced"]) == 29,
          "repaired=%d" % len(m["parse_repairs"]["balanced"]))

    # Static contract checks on the shipped sources.
    install = (MOD / "install" / "install.py").read_text(encoding="utf-8")
    cfg = (MOD / "src" / "ConfigOverrideEngine.cs").read_text(encoding="utf-8")
    runner = (MOD / "src" / "ModPack.cs").read_text(encoding="utf-8")
    patches = (MOD / "src" / "BehaviourPatches.cs").read_text(encoding="utf-8")
    perf = (MOD / "src" / "PerformanceEngine.cs").read_text(encoding="utf-8")
    gameplay = (MOD / "src" / "GameplayPatches.cs").read_text(encoding="utf-8")
    hooks = (MOD / "src" / "PerformanceHooks.cs").read_text(encoding="utf-8")
    builder = (MOD / "tools" / "build_presets.py").read_text(encoding="utf-8")
    check("F-001 rollback guards", install.count('"existed": True') >= 2
          and "original_b64" in install and "rollback ABORTED" in install)
    check("F-002 baseline snapshot", "Baselines" in cfg and "Value = current" in cfg
          and "public static int Restore()" in cfg)
    check("F-005 strict mode validation", "NormalizeMode" in cfg
          and "unknown override mode" in cfg)
    check("F-003 full hot reload", "ApplyAll();" in runner
          and "BehaviourPatches.RemoveAll()" in runner
          and "PerformanceEngine.Restore()" in runner)
    check("F-003 patch/idempotency", "UnpatchAll(HarmonyId)" in patches
          and "public static int Restore()" in perf)
    check("F-004 parser repair", "strip_trailing_commas" in builder and "parse_failures" in builder)
    check("biome generator uses pristine workspace source",
          '"data" / "_source" / "Biomes"' in builder
          and (MOD / "data" / "_source" / "Biomes").is_dir(),
          "avoids re-scaling installed overlays")
    check("Stage 9 generator asset discovery",
          "AddGeneratorAssets" in cfg and "FindObjectsOfTypeAll" in cfg
          and "MapGeneratorConfigs" in cfg)
    check("Stage 9 nested collection paths + struct write-back",
          "researchBonuses[].researchBonusValue" in builder
          and "collection[].member" in cfg and "WriteBack" in cfg
          and "array.SetValue" in cfg)
    check("Stage 9 unresolved-rule retry in Boot",
          "MissingTargets" in cfg and "MissingTargets" in runner)
    check("config sync path for rebuilt rules",
          '"--sync-config"' in install and "config synced from profile" in install)

    # Stage 11: real mechanics + real frame budget (not config numbers).
    check("Stage 11 mechanic layer hooks the game's hour tick",
          "ThreatDirector" in gameplay and "OnHourChanged" in gameplay
          and "SpawnSwarm" in gameplay and "QuietEscalation" in gameplay
          and "NightRaid" in gameplay)
    check("Stage 11 frame-budget hooks are code-level",
          "FrameSkipPrefix" in hooks and "ShouldRun" in hooks
          and "Time.frameCount" in hooks and "Harmony.Patch" in hooks)
    check("Stage 11 config schema exposes mechanics + frame skips",
          "GameplaySection" in runner and "FrameSkipRule" in runner
          and "FrameSkips" in runner and "GameplayPatches.Apply" in runner
          and "PerformanceHooks.Apply" in runner)
    check("placebo PerformanceConfig rules removed",
          '"howOffenCheckBuildingDetect"' not in builder
          and '"howOffenSetTargetGrapResorces"' not in builder
          and '"Gameplay.PerformanceConfig"' not in builder,
          "no consumer in the decompiled game")
    check("presets emit mechanics + frame skips",
          '"Gameplay": GAMEPLAY_MECHANICS[profile]' in builder
          and '"FrameSkips":' in builder and "FRAME_SKIPS" in builder)

    # Stage 12: combat depth layer (hit zones, bleeding, suppression, reload, last stand,
    # escalation). Every hook must exist in real decompiled code, not just in our config.
    combat_src = (MOD / "src" / "CombatPatches.cs").read_text(encoding="utf-8")
    check("Stage 12 combat layer patches real game methods",
          all(token in combat_src for token in (
              '"GetDamage"', '"SubtractHp"', '"Attack"', '"CanAttackThisFrame"',
              '"TryRemoveAmmo"', '"ReceiveDamage"', '"GetAggroPoints"')),
          "7 hooks resolved by name at runtime")
    check("Stage 12 combat hooks target decompiled members",
          not any("missing combat" in e for e in
                  json.loads((ROOT / "index" / "preset-validation.json")
                             .read_text(encoding="utf-8"))["validation_errors"]),
          "validated against the decompiled corpus")
    check("Stage 12 combat config schema exposed",
          "CombatSection" in runner and "CombatPatches.Apply" in runner
          and "CombatPatches.Tick" in runner and "CombatPatches.RemoveAll" in runner)
    check("Stage 12 presets emit a combat section per profile",
          '"Combat": COMBAT[profile]' in builder and "COMBAT_TARGETS" in builder
          and all(k in builder for k in ("HeadMultiplier", "BleedMaxStacks",
                                         "StaggerAttacks", "MagazineShots",
                                         "LastStandCooldownHours", "MaxAggroMultiplier")))
    check("Stage 12 no placeholder combat code",
          "TODO" not in combat_src and "NotImplementedException" not in combat_src)

    # Stage 13: colony systems (noise/heat, infection, veterancy, rationing, event deck).
    sys_src = "\n".join((MOD / "src" / name).read_text(encoding="utf-8") for name in (
        "NoiseSystem.cs", "InfectionSystem.cs", "VeterancySystem.cs",
        "RationingSystem.cs", "ColonyEvents.cs", "GameBridge.cs"))
    check("Stage 13 systems patch real game methods",
          all(token in sys_src for token in (
              '"TryRemoveAmmo"', '"GetAggroPoints"', '"GetDamage"',
              '"WorkerEfficiencyModifier"', '"OnSuccessfulAttack"', '"ReceiveDamage"',
              '"CanAttackThisFrame"', '"GetConsumptionModifier"', '"OnHourChanged"',
              '"OnSwarmDestroyed"')),
          "10 targets resolved by name at runtime")
    check("Stage 13 hooks target decompiled members",
          not any("missing system hook" in e for e in
                  json.loads((ROOT / "index" / "preset-validation.json")
                             .read_text(encoding="utf-8"))["validation_errors"]),
          "validated against the decompiled corpus")
    check("Stage 13 config schema exposes the new systems",
          all(k in runner for k in ("NoiseSection", "InfectionSection", "VeterancySection",
                                    "RationingSection", "EventSection"))
          and all(k in runner for k in ("NoisePatches.Apply", "InfectionPatches.Apply",
                                        "VeterancyPatches.Apply", "RationingPatches.Apply",
                                        "ColonyEventPatches.Apply"))
          and all(k in runner for k in ("NoisePatches.Tick", "InfectionPatches.Tick",
                                        "VeterancyPatches.Tick", "RationingPatches.Tick")),
          "5 sections wired into apply / tick / teardown")
    check("Stage 13 presets emit a system section per profile",
          all('"%s": %s[profile]' % (name, name.upper()) in builder
              for name in ("Noise", "Infection", "Veterancy", "Rationing", "Events"))
          and "SYSTEM_TARGETS" in builder
          and "missing system hook" in builder,
          "all 4 profiles carry the system blocks")

    # Stage 14: territory security (cleared lairs -> rating) and survivor specialisation.
    sec_src = (MOD / "src" / "SecuritySystem.cs").read_text(encoding="utf-8")
    spec_src = (MOD / "src" / "SpecializationSystem.cs").read_text(encoding="utf-8")
    check("Stage 14 new systems patch real game methods",
          all(t in sec_src for t in (
              "Gameplay.Units.Enemy.Hideouts.HideoutsController", '"OnHideoutClearedOut"',
              '"GetAllClearedHideoutsCount"', '"GetAggroPoints"',
              '"GetCurrentWorkersEfficiencyModifier"'))
          and all(t in spec_src for t in ('"GetDamage"', '"OnSuccessfulAttack"',
                                          '"ReceiveDamage"', '"Characters"')),
          "lair clearing, colony efficiency, kill credit, squad scan")
    check("Stage 14 hooks target decompiled members",
          "OnHideoutClearedOut" in json.loads(
              (ROOT / "index" / "preset-validation.json")
              .read_text(encoding="utf-8"))["system_hook_targets"],
          "validated against the decompiled corpus")
    check("Stage 14 config schema exposes security + specialisation",
          all(k in runner for k in ("SecuritySection", "SpecializationSection",
                                    "SecurityPatches.Apply", "SecurityPatches.Tick",
                                    "SecurityPatches.RemoveAll",
                                    "SpecPatches.Apply", "SpecPatches.RemoveAll"))
          and "TryAbsorbRaid" in gameplay and "NotifyBreach" in gameplay,
          "both sections wired into apply / tick / teardown; raids can be absorbed")
    check("Stage 14 presets emit both sections per profile",
          '"Security": SECURITY[profile]' in builder
          and '"Specialization": SPECIALIZATION[profile]' in builder
          and "SECURITY = {" in builder and "SPECIALIZATION = {" in builder,
          "all 4 profiles carry security + specialisation")

    # Stage 15: weather / environment model and the supply chain it drives.
    weather_src = (MOD / "src" / "WeatherSystem.cs").read_text(encoding="utf-8")
    env_src = (MOD / "src" / "EnvironmentModel.cs").read_text(encoding="utf-8")
    log_src = (MOD / "src" / "LogisticsSystem.cs").read_text(encoding="utf-8")
    check("Stage 15 weather layer reads the live weather model",
          all(t in weather_src for t in ("Controllers.Weather.WeatherController",
                                         '"GetAggroPoints"', '"CanAttackThisFrame"'))
          and all(t in env_src for t in ("Cold", "Heat", "Storm", "InfectionRisk",
                                         "CurrentWeather", "SunriseHour", "Regime")),
          "temperature / storm / wind derive gameplay values")
    check("Stage 15 supply chain moves real resources",
          verified("Owner gameplay heating: paying host fuel does not heat the empty guest fuel store")
          and verified("Owner gameplay heating: guest fuel is settled independently while the host is short")
          and verified("Owner gameplay spoilage: heat affects each colony's own perishable inventory")
          and verified("Stage 15 wet cold raises the infection risk")
          and "EnvironmentModel.InfectionRisk" in
          (MOD / "src" / "InfectionSystem.cs").read_text(encoding="utf-8"),
          "executed per-colony fuel debits, cold relief, spoilage and wet-cold risk")
    check("Stage 15 no placebo weather numbers",
          "howOffen" not in weather_src
          and '"maxTemperatureAffectingEfficiency", "multiply"' not in builder
          and '"minTemperatureAffectingEfficiency", "multiply"' not in builder,
          "vanilla efficiency thresholds have no consumer - the layer supplies one")
    check("Stage 15 config schema exposes weather + logistics",
          all(k in runner for k in ("WeatherSection", "LogisticsSection",
                                    "WeatherPatches.Apply", "LogisticsPatches.Apply",
                                    "WeatherPatches.Tick", "LogisticsPatches.Tick",
                                    "WeatherPatches.RemoveAll", "LogisticsPatches.RemoveAll")))
    check("Stage 15 presets emit weather + supply per profile",
          '"Weather": WEATHER[profile]' in builder
          and '"Logistics": LOGISTICS[profile]' in builder
          and "WEATHER = {" in builder and "LOGISTICS = {" in builder,
          "all 4 profiles carry both blocks")

    # Stage 16: the three findings from the 2026-11-11 audit re-run.
    cursor_files = ["CombatPatches.cs", "NoiseSystem.cs", "InfectionSystem.cs",
                    "VeterancySystem.cs", "RationingSystem.cs", "LogisticsSystem.cs"]
    cursor_src = {f: (MOD / "src" / f).read_text(encoding="utf-8") for f in cursor_files}
    security_src = (MOD / "src" / "SecuritySystem.cs").read_text(encoding="utf-8")
    check("F-008 every per-hour cursor re-anchors when GameplayTime rewinds",
          all("if (dt <= 0f) return;" not in s for s in cursor_src.values())
          and all(re.search(r"if \(dt <= 0f\) \{ _last\w+ = now; return; \}", s)
                  for s in cursor_src.values())
          and "if (day < _lastDecayDay) { _lastDecayDay = day; return; }" in security_src,
          "an older save resets GameplayTime to 0; a stale cursor froze six layers for the session")
    check("F-009 no heating settlement reads as no heat, not as full heat",
          verified("F-009 disabling the supply layer keeps the cold penalty alive | no settlement = no heat"),
          "executed disabled-supply coverage and resulting cold work penalty")
    check("F-010 tick failures reach the log instead of vanishing in an empty catch",
          "SafeTick(" in runner and 'ModPackLog.Warn("tick failed: ' in runner
          and "TickFailures" in runner
          and runner.count("catch (Exception) { }") == 0
          and "catch (Exception) { /* never let a combat tick break the game loop */ }" not in runner,
          "eight silent catches made a dead layer indistinguishable from a disabled one")

    budget = (MOD / "src" / "FrameBudget.cs").read_text(encoding="utf-8")
    check("Stage 17 adaptive frame budget is driven from Update, not just configured",
          "FrameBudget.Sample();" in runner and 'SafeTick("perf"' in runner
          and "EffectiveInterval" in budget and "ForceScale" in budget
          and verified("Stage 17 the budget raises the scale under load and lowers it again")
          and verified("Stage 17 a frameCount rewind re-anchors instead of freezing the scheduler")
          and verified("Performance cadence: adaptive budget releases throttling after a frame rewind")
          and verified("Performance cadence: large intervals remain throttled when the budget scales up")
          and "_smoothMs > TargetMs * 1.25f" in budget
          and "_smoothMs < TargetMs * 0.85f" in budget,
          "EMA frame cost -> scale -> every throttled interval; hysteresis + rewind guard")
    check("Stage 17 CPU knobs target real game code | unit divider, repath, rescan",
          "UpdateFrameProvider" in perf and '"MaxFrames"' in perf
          and "RepathDebouncePrefix" in hooks and '"Repath"' in hooks
          and "SweepHeavyComponents" in perf and "LastRescanTime" in perf
          and "Priority" in runner,
          "vanilla MaxFrames=15 has real consumers; only nested PathFinder requests may be debounced")
    frame_skip_specs = next(ast.literal_eval(node.value) for node in ast.parse(builder).body
                            if isinstance(node, ast.Assign)
                            and any(isinstance(target, ast.Name) and target.id == "FRAME_SKIPS"
                                    for target in node.targets))
    frame_skip_targets = {(rule[0], rule[1]) for rule in frame_skip_specs}
    safe_pollers = {
        ("Gameplay.Notifications.Notificator", "CustomUpdate"),
        ("Controllers.InputTips.InputTipsConditionsHandler", "CustomUpdate"),
        ("Gameplay.Units.Spawning.SwarmGroupsToLairConverter", "CustomUpdate"),
        ("Gameplay.Units.Movements.Paths.WorkerInfoPath", "CustomUpdate"),
        ("Gameplay.Units.Movements.Paths.WorkerInfoPathController", "CustomUpdate"),
        ("Gameplay.Units.Player.PlayerGroupStatusHandler", "CustomUpdate"),
    }
    protected_types = {
        "EventsSystem.EventsLimiter", "Gameplay.Immigrants.ImmigrantsSpawner",
        "Gameplay.Mood.MoodController", "Gameplay.FogOfWar.FogOfWarDetectable",
        "Gameplay.Vehicles.MachineGunHandler", "Controllers.Birds.BirdsController",
        "UI.Effects.BlipCanvas", "Analytics.AnalyticsSender", "Achievements.AchievementsManager",
        "Achievements.EcoAchievementTrigger",
        "Gameplay.Units.Movements.OnMoveValueUpdate",
    }
    frame_skip_profiles = [MOD / "config" / "modpack.json",
                           MOD / "config" / "profiles" / "hardcore.json",
                           MOD / "config" / "profiles" / "performance-first.json"]
    check("Stage 17 throttle presets retain safe polling and preserve native timing/handshakes",
          safe_pollers <= frame_skip_targets
          and not any(type_name in protected_types for type_name, _ in frame_skip_targets)
          and all({(rule["Type"], rule["Method"]) for rule in
                   json.loads(path.read_text(encoding="utf-8"))["Performance"]["FrameSkips"]}
                  == frame_skip_targets for path in frame_skip_profiles),
          "whitelist size is not a safety contract; protect delta timers, fog results and per-frame counters")
    check("Stage 17 presets carry the full CPU tuning for all four profiles",
          all(k in builder for k in ("CharacterUpdateDivider", "MinRepathIntervalGts",
                                     "AdaptiveFrameBudget", "BudgetMaxScale",
                                     "HeavyComponentRescanSeconds", "PERFORMANCE_TUNING"))
          and '"Priority": p' in builder and '"FrameSkips":' in builder,
          "complete/hardcore/performance-first/vanilla-plus all tune the CPU side")

    # Explicit switches for modules that alter vanilla behavior even when their own
    # UI is absent.  A profile must be able to turn these off independently.
    vanilla_plus = json.loads((MOD / "config" / "profiles" / "vanilla-plus.json").read_text(
        encoding="utf-8"))
    complete = json.loads((MOD / "config" / "modpack.json").read_text(encoding="utf-8"))
    gameplay_sections = ("Minefield", "BaseDamage", "Morale", "NpcAi")
    check("Stage 17 gameplay modules have explicit profile switches",
          all(k in runner for k in ("NpcAiSection NpcAi", "MinefieldSection Minefield",
                                    "BaseDamageSection BaseDamage", "MoraleSection Morale"))
          and all(k in source for source, k in (
              ((MOD / "src" / "MinefieldSystem.cs").read_text(encoding="utf-8"),
               "cfg.Minefield == null || !cfg.Minefield.Enabled"),
              ((MOD / "src" / "BaseDamageSystem.cs").read_text(encoding="utf-8"),
               "cfg.BaseDamage == null || !cfg.BaseDamage.Enabled"),
              ((MOD / "src" / "MoraleView.cs").read_text(encoding="utf-8"),
               "cfg.Morale == null || !cfg.Morale.Enabled"),
              ((MOD / "src" / "NpcAiSystem.cs").read_text(encoding="utf-8"),
               "if (s == null || !s.Enabled)")))
          and all(k in builder for k in ('"Minefield":', '"BaseDamage":',
                                         '"Morale":', '"NpcAi":'))
          and all(vanilla_plus.get(k, {}).get("Enabled") is False for k in gameplay_sections)
          and all(complete.get(k, {}).get("Enabled") is True for k in gameplay_sections),
          "vanilla-plus must not silently enable mod-only mine, repair, morale, or NPC AI")

    solar = (MOD / "src" / "SolarTermPatches.cs").read_text(encoding="utf-8")
    terms = (MOD / "src" / "SolarTerms.cs").read_text(encoding="utf-8")
    hud = (MOD / "src" / "ModPackHud.cs").read_text(encoding="utf-8")
    check("Stage 18 solar terms hook real production consumers, as postfixes",
          '"GetCurrentTemperatureEfficiency"' in solar and '"GetProfitPairs"' in solar
          and "GrowthPostfix" in solar and "ProfitPostfix" in solar
          and "new HarmonyMethod(growth)" in solar and "new HarmonyMethod(profit)" in solar
          and "Harmony.Patch(efficiency, null," in solar and "Harmony.Patch(pairs, null," in solar
          and "SOLAR_TERM_TARGETS" in builder,
          "F-006: a prefix writing __result would be overwritten by the original")
    check("Stage 18 the 365-day calendar drives a real agronomy curve",
          "DaysPerYear = 365" in terms and '"DayOfYearInGame"' in solar
          and "FrostFactor" in terms and "IndexForDay" in terms
          and "GreenhouseImmune" in solar and "CropResourceIds" in solar
          and '"SolarTerms":' in builder and '"Hud":' in builder,
          "24 terms, frost, greenhouse immunity, crop-only scaling")
    check("Stage 18 HUD is pure data; every display surface is an official control",
          "ModPackHud.Apply" in runner and "ModPackHud.RemoveAll" in runner
          and "ScreenSpaceOverlay" not in hud
          and "UnityEngine.UI.Text" not in hud
          and "Activator.CreateInstance" not in hud
          and "LoadSpriteFromPng" not in hud and "TryReplaceSprite" not in hud,
          "no self-built canvas: the game's popup / hover panel / notices carry the text")
    builds = [(MOD / "tools" / name).read_text(encoding="utf-8") for name in ("compile.py", "build.ps1")]
    check("Stage 18 the native clock needs no packaged HUD graphics",
          'art_src = MOD / "assets"' not in install and '"IconPng"' not in builder
          and "solar-term.png" not in builder and "IconPng" not in runner
          and all(build.count("/resource:") == 1 and ",IFZ.ModPack.Resources.config.modpack.json" in build
                  for build in builds)
          and "EnsureAssets(" not in (MOD / "src" / "EmbeddedResources.cs").read_text(encoding="utf-8"),
          "new installations and first launch leave the user's graphics untouched")

    expedition = (MOD / "src" / "ExpeditionSystem.cs").read_text(encoding="utf-8")
    check("Stage 19 expedition layer hooks the real world-map loop",
          all(token in expedition for token in (
              '"OnSquadEnterTile"', '"SpawnHorde"', '"GetRandomHordeMembersCount"',
              '"GetScavengeWorkVolume"', '"OnScavengeFinished"', '"AddResourceWithIcon"'))
          and "EXPEDITION_TARGETS" in builder,
          "depth -> horde chance/size, sweep time, wounds, loot")
    check("Stage 19 depth is measured against the real HQ, not a fake origin",
          '"Position"' in expedition and "Controllers.HqController" in expedition
          and "TileWorldSize" in expedition and "ExpeditionMath.DepthSteps" in expedition,
          "HqController.MainHq.Position / ExpeditionGrid.TileWorldSize")
    check("Stage 19 wounds and infection use the existing layers",
          '"SubtractHp"' in expedition and "InfectionControl.Infect" in expedition
          and "VeterancyControl.Get" in expedition,
          "no parallel health system; veterans reduce the injury roll")
    check("Stage 19 config schema + presets expose the layer",
          "ExpeditionSection" in runner and "ExpeditionPatches.Apply" in runner
          and "ExpeditionPatches.RemoveAll" in runner
          and '"Expedition": EXPEDITION[profile]' in builder
          and "EXPEDITION =" in builder,
          "all four profiles carry the expedition block")

    faction = (MOD / "src" / "FactionSystem.cs").read_text(encoding="utf-8")
    decision = (MOD / "src" / "DecisionPanel.cs").read_text(encoding="utf-8")
    check("Stage 20 faction politics hooks real colony state",
          '"WorkerEfficiencyModifier"' in faction and '"CanAttackThisFrame"' in faction
          and "CharacterInfo" in faction and "FACTION_TARGETS" in builder,
          "loyalty -> work speed; soldiers may refuse to fire")
    check("Stage 20 demands are real resource decisions, not mood text",
          verified("Stage 20 each bloc demands a real resource and shows a human name")
          and verified("Owner gameplay politics: a guest can answer its own pending demand and only its colony pays")
          and verified("Owner gameplay politics: a stale repeated demand answer cannot charge or raise loyalty twice"),
          "executed resource selection, authenticated colony debit and repeated-answer refusal")
    check("Stage 20 the decision prompt answers through the game's own popup",
          "DecisionPanel" in decision
          and "DecisionPopup.DecisionPopupController" in decision
          and "PopupButtonSettings" in decision
          and "GetKeyDown(KeyCode.Alpha" not in decision
          and "GetKey(KeyCode.LeftAlt)" not in decision
          and "ExpiresOnDay" in decision and "OnExpire" in decision
          and "CreateDecisionPanel" not in hud
          and verified("决策恢复：失败后的重试与关闭是可执行操作")
          and verified("决策恢复：原生窗口恢复后只结算一次")
          and "decision popup unavailable" in decision
          and "<b>" in decision and "<color=#E8C47A>" in decision
          and "<color=#8FA3B0>" in decision,
          "native popup answers decisions; failed windows expose working native-menu recovery")
    check("Stage 20 native windows control their own motion across a settings upgrade",
          verified("Stage 20 old UI preferences keep visibility while leaving native controls in charge")
          and "HudMotion" not in hud and "CreateDecisionPanel" not in hud
          and "ShowRecovery(" in decision,
          "old position and animation fields cannot override native presentation or its recovery window")
    check("Stage 20 config schema + presets expose the layer",
          "FactionSection" in runner and "FactionPatches.Apply" in runner
          and "FactionPatches.RemoveAll" in runner
          and '"Faction": FACTION[profile]' in builder and "FACTION =" in builder,
          "all four profiles carry the faction block")

    build = (MOD / "src" / "BuildFreedom.cs").read_text(encoding="utf-8")
    build_gates = (MOD / "src" / "BuildPlacementGates.cs").read_text(encoding="utf-8")
    check("Stage 21 build freedom overrides the real placement validators",
          verified("Build gates: no total-result postfix can skip later native validation")
          and verified("Build gates: ignoring a slope continues to the native water rejection")
          and verified("Build gates: ignoring a slope continues to the native building-interior rejection")
          and verified("Build gates: allowing depleted pits leaves an ordinary spacing violation blocked")
          and verified("Build gates: allowing ordinary spacing leaves a depleted resource violation blocked")
          and verified("Build gates: ignoring custom collision still rejects a self-intersecting shape"),
          "executed individual placement gates and preserved later native rejections")
    check("Stage 21 physical limits stay opt-in so the map keeps working",
          verified("Stage 21 design limits lift, physical limits do not")
          and verified("Stage 21 the outer 2.5% ring uses RawBound, not the shrunk Bound")
          and verified("Build gates: shallow-water permission keeps the separate deep-water restriction")
          and verified("Build gates: an actual NPC farmland keeps the native map boundary")
          and verified("Build gates: fisherman water restrictions remain enabled by default"),
          "executed default physical gates, raw map bounds, deep water and NPC isolation")
    check("Stage 21 config schema + presets expose the layer",
          "BuildSection" in runner and "BuildPatches.Apply" in runner
          and "BuildPatches.RemoveAll" in runner
          and '"Build": BUILD[profile]' in builder and "BUILD =" in builder,
          "all four profiles carry the build block")

    decoy = (MOD / "src" / "DecoySystem.cs").read_text(encoding="utf-8")
    check("Stage 22 the decoy steers the real target machinery",
          all(token in decoy for token in (
              '"Add"', '"StartAttackingHq"', '"SetTarget"', '"TargetHandler"',
              '"_groups"', "Gameplay.Units.Swarms.Swarm"))
          and "DECOY_TARGETS" in builder,
          "Swarm.Add postfix + StartAttackingHq prefix, aimed through TargetHandler.SetTarget")
    gameplay22 = (MOD / "src" / "GameplayPresentation.cs").read_text(encoding="utf-8")
    check("Stage 22 the decoy costs something real and can fail",
          "DecoyPatches.TryStartAt(target, owner, position" in gameplay22
          and 'GameplayColonies.Consume(owner, "res_ammo", amount)' in gameplay22
          and "CooldownHours" in decoy and "StopReason" in decoy
          and verified("Stage 22 one hour of decoy burns one hour of ammunition")
          and verified("Stage 22 an empty stockroom stops the decoy and starts a cooldown")
          and verified("Stage 22 a GameplayTime rewind re-anchors instead of freezing")
          and verified("Decoy placement: coordinates outside RawBound are rejected before target creation or payment")
          and verified("Decoy placement: a selected squad can bait at any map coordinate"),
          "the native map placement routes through the host owner-scoped resource debit; "
          "executed checks cover cost, refusal, expiry, clock rewind, and remote-owner isolation")

    loadspeed = (MOD / "src" / "LoadSpeed.cs").read_text(encoding="utf-8")
    check("Stage 22 load speed cuts waits structurally, no caches",
          all(token in loadspeed for token in (
              '"PlayIntro"', '"MarkIntroToBeSkipped"', '"LoadFromFile"', "Task.WhenAll"))
          and "LOADSPEED_TARGETS" in builder
          and "MaxObjectsInstantiatePerFrame" in builder,
          "intro skip + parallel tile reads + the game's own per-frame budget knobs")

    night = (MOD / "src" / "NightEvents.cs").read_text(encoding="utf-8")
    chores = (MOD / "src" / "Contracts.cs").read_text(encoding="utf-8")
    hud = (MOD / "src" / "ModPackHud.cs").read_text(encoding="utf-8")
    faction = (MOD / "src" / "FactionSystem.cs").read_text(encoding="utf-8")
    panel = (MOD / "src" / "DecisionPanel.cs").read_text(encoding="utf-8")
    check("Stage 30 night hooks target real vanilla consumers",
          all(k in night for k in ('"GetCurrentWorkersEfficiencyModifier"',
                                   '"GetConsumptionModifier"', '"GetAggroPoints"',
                                   "GameBridge.ConsumeResource", "GameBridge.AddResource"))
          and "AddObjective" not in night,
          "worker efficiency / food burn / horde size all have downstream readers")
    check("Stage 30 both layers are wired into apply / tick / teardown",
          all(k in runner for k in ("DisturbancePatches.Apply(_config)",
                                    "ContractPatches.Apply(_config)",
                                    'SafeTick("disturbance"', 'SafeTick("contracts"',
                                    "DisturbancePatches.RemoveAll()",
                                    "ContractPatches.RemoveAll()",
                                    "DecisionPanel.Reset()")),
          "hot reload tears the queued cards down too")
    replay_loop = runner.split("if (_config.ReapplyIntervalSeconds > 0)")[1].split(
        "private int ApplyAll")[0]
    check("Stage 30 periodic replay is in-memory, not a file poll",
          "ConfigOverrideEngine.Apply(_config);" in replay_loop
          and "PerformanceEngine.Replay(_config.Performance);" in replay_loop
          and "ModPackConfig.Load()" not in replay_loop,
          "the interval loop keeps already-loaded values applied when the game rewrites "
          "its own Configs; Reload() is the one path that re-reads modpack.json and "
          "reapplies every layer")
    check("Stage 30 presets emit both sections per profile",
          all(k in builder for k in ("DISTURBANCE = {", "CONTRACTS = {",
                                     '"Disturbance": DISTURBANCE[profile]',
                                     '"Contracts": CONTRACTS[profile]'))
          and all(json.loads(((MOD / "config" / "modpack.json") if pr == "complete"
                  else (MOD / "config" / "profiles" / (pr + ".json"))).read_text(
                  encoding="utf-8")).get("Disturbance", {}).get("Enabled") == (pr != "vanilla-plus")
                  for pr in ("complete", "hardcore", "performance-first", "vanilla-plus")),
          "all 4 profiles carry both blocks; vanilla-plus keeps them off")
    check("Stage 30 chores read live probes and never pay on an unknown reading",
          "if (eligible == 0) return null;" in chores
          and "bool[] ok = { true, food >= 0f, ammo >= 0f, wood >= 0f, lairs >= 0 };" in chores
          and "Active = null;" in chores
          and "NextIssueDay = day + Math.Max(1, s.DaysBetween);" in chores
          and "GameBridge.ResourceQuantity" in chores
          and "SecurityControl.LairsCleared" in chores,
          "F-009 safe branch: an unreadable stockroom cannot hand out free supplies")
    check("Stage 30 player-facing text carries no internal vocabulary",
          '"mod |' not in hud and "帧预算 x" not in hud
          and "忠诚 +" not in faction and "忠诚 -" not in faction
          and "res_" not in hud and "res_" not in panel
          and "默认拒绝" not in panel,
          "no ids, coefficients, layer switches or raw keys on screen")

    # Stage 31: the multiplayer layer ships disabled everywhere; hosting or
    # joining is an explicit player act. The net pipeline is exercised by the
    # Stage 31 host assertions (real localhost TCP handshake, delta codec,
    # order execution, session paper).
    net = (MOD / "src" / "NetPatches.cs").read_text(encoding="utf-8")
    link = (MOD / "src" / "NetLink.cs").read_text(encoding="utf-8")
    proto = (MOD / "src" / "NetProto.cs").read_text(encoding="utf-8")
    view = (MOD / "src" / "NetView.cs").read_text(encoding="utf-8")
    check("Stage 31 the net layer is wired into apply / tick / teardown",
          all(k in runner for k in ("public MultiplayerSection Multiplayer = new MultiplayerSection();",
                                    'SafeTick("net"', 'NetPatches.Apply(_config)',
                                    'NetPatches.RemoveAll()', '" net=" + net')),
          "same Apply/Tick/RemoveAll symmetry every other layer follows")
    shutdown_body = runner.split("private void ShutdownRuntime()", 1)[1].split(
        "private static void TryCleanup", 1)[0]
    check("Stage 31 runtime shutdown closes multiplayer before sinks stop",
          'TryCleanup("multiplayer", NetPatches.RemoveAllForShutdown);' in runner
          and "Telemetry.Shutdown();" in shutdown_body
          and "ModPackLog.Shutdown();" in shutdown_body
          and shutdown_body.index("NetPatches.RemoveAllForShutdown")
          < shutdown_body.index("Telemetry.Shutdown()")
          < shutdown_body.index("ModPackLog.Shutdown()")
          and "internal static void RemoveAllForShutdown()" in net
          and 'RemoveNetworkHooks(false, "game ended", true)' in net
          and "if (!transportCleared) CloseSessionTransport(shutdown, shutdown);" in net
          and 'TryTransportCleanup("lobby lease", delegate { LobbyUnregister(waitForRelease, shutdown); });' in net
          and "LobbyReleases.Add(finished.Task)" in net
          and "WaitForLobbyRelease(remaining);" in net
          and "CloseSessionTransport(true, true);" in net
          and 'TryTransportCleanup("leave", delegate' in net
          and 'TryTransportCleanup("menu hooks", NetMenus.RemoveAll);' in net
          and "DiscardPostedWork" not in net
          and "NetServers.Reset();" in runner.split("private IEnumerator Boot()", 1)[1][:800],
          "application quit must send Bye, unregister leases and stop listeners even if one cleanup step throws")
    # The generated profiles used to say Enabled = false while the C# field defaults to
    # true. A fresh install copies the profile, so the menu entry vanished and co-op was
    # unreachable - the generator, not the runtime, decided whether the feature existed.
    check("Stage 31 the shipped default profile matches the runtime default",
          all(json.loads(((MOD / "config" / "modpack.json") if pr == "complete"
              else (MOD / "config" / "profiles" / (pr + ".json"))).read_text(
              encoding="utf-8")).get("Multiplayer", {}).get("Enabled") is True
              for pr in ("complete", "hardcore", "performance-first"))
          and "public bool Enabled = true;" in net
          and json.loads((MOD / "config" / "profiles" / "vanilla-plus.json").read_text(
              encoding="utf-8"))["Multiplayer"]["Enabled"] is False,
          "the default profile must not hide the entry the C# default exposes")
    check("Stage 31 the wire format is framed, varint-symmetric, fixed-point",
          'MaxFrameBytes' in link and '_w.Write((byte)(x | 0x80))' in proto
          and 'result |= (uint)(b & 0x7F) << shift' in proto
          and 'FromMeters' in proto and 'ToMeters' in proto,
          "hand-rolled LEB128 both ways; centimetre integers, no float drift")
    check("Stage 31 the client never touches world state directly",
          'NetCmd.Execute(m, BuildEnv())' in net
          and 'NetHost.GroupByHandle(handle)' in net,
          "commands execute on the host; results ride back as CmdResult")
    coop = (MOD / "src" / "NetCoop.cs").read_text(encoding="utf-8")
    world = (MOD / "src" / "NetWorld.cs").read_text(encoding="utf-8")
    check("Stage 32 native construction rejects unready requests and preserves paid legacy jobs",
          verified("Stage 32 a new site without native construction is refused without charging or queuing")
          and verified("Stage 32 a refused site cannot partially spend the ledger")
          and verified("Stage 32 an already paid legacy site completes once after its game-hours without charging again")
          and verified("Native paid legacy completion: native placement completes once with saved geometry and no second resource payment")
          and 'NetBuild.CompletePaidLegacy' in world and 'SpawnSquadAt' in world,
          "new requests need native construction; previously paid jobs complete through native placement")
    check("Stage 31 player-facing net text stays in plain words",
          'res_' not in view and 'CommandedFraction' not in view
          and '房里说' in view and '延迟' in view and '交战' in view,
          "peer, latency, pact and chat never leak ids or enum names")

    # Stage 33: B's colony runs on the game's own objects - the same sites, the
    # same costs, the same production sink, the same catalogue. These contracts
    # pin the reflection spine so a refactor cannot quietly fall back to a
    # mod-side imitation.
    treasury = (MOD / "src" / "NetTreasury.cs").read_text(encoding="utf-8")
    build = (MOD / "src" / "NetBuild.cs").read_text(encoding="utf-8")
    labor = (MOD / "src" / "NetLabor.cs").read_text(encoding="utf-8")
    catalogue = (MOD / "src" / "NetCatalogue.cs").read_text(encoding="utf-8")
    check("Stage 33 B's purse is a real stockroom, not a mod counter",
          'MainResourcesContainer' in treasury
          and 'TryRemoveResource' in treasury and 'Gain' in treasury
          and 'k__BackingField' in treasury,
          "native containers behind a StockroomsController shell, ledger only offline")
    check("Stage 33 B's sites are vanilla construction sites",
          'ConstructingState' in build and 'NetTreasury.Purse' in build
          and 'PlaceNative(structure, draft, kind)' in build and 'BuildWork' in build
          and 'AdjustToTerrain' in build
          and verified("Native build placement: controller initialization and native placement register the tower for native saving")
          and verified("Native build load: a restored native work keeps its progress and gets the correct owner wallet"),
          "native placement owns the state transition; restored work keeps its progress and purse")
    check("Stage 33 B's workers build, A's never get drafted",
          'WorkController' in build and 'DetachFromAssigner' in build
          and 'RemoveAllWorkers' in build and 'Execute' in build
          and 'NetLabor.Enlist' in (MOD / "src" / "NetWorld.cs").read_text(encoding="utf-8"),
          "site removed from the host assigner; B's corps drives the native step")
    check("Stage 33 production and the catalogue are the game's own",
          'ProductionWork' in build and 'RebindProduction' in build
          and 'BuildingMenuSectionCount' in catalogue and 'GetBuildingMenuSection' in catalogue
          and 'GetNameBuilding' in catalogue and 'ConstructionCosts' in catalogue,
          "B's factories pay and fill B's containers; the menu is the real menu")
    check("Stage 33 the native path never charges twice",
          build.count('NetTreasury.Purse') >= 2
          and 'native site refused' in (MOD / "src" / "NetCoop.cs").read_text(encoding="utf-8")
          and verified("Native build command ACK: a successful real command returns its exact host structure identity")
          and verified("Native paid legacy completion: native placement completes once with saved geometry and no second resource payment"),
          "native work owns the cost; paid legacy completion never charges again")

    # Stage 34: the peer's world shows the same structures, B's menu is the vanilla
    # menu, and B's warehouses feed B's capacity.
    kinds = (MOD / "src" / "NetKinds.cs").read_text(encoding="utf-8")
    sync = (MOD / "src" / "NetSync.cs").read_text(encoding="utf-8")
    patches = (MOD / "src" / "NetPatches.cs").read_text(encoding="utf-8")
    proto = (MOD / "src" / "NetProto.cs").read_text(encoding="utf-8")
    cmd = (MOD / "src" / "NetCmd.cs").read_text(encoding="utf-8")
    check("Stage 34 the kinds table matches the vanilla menu dispatch",
          '"Farm"' in kinds and '"Tower"' in kinds and '"Wall"' in kinds
          and '"Gate"' in kinds and '"Minefield"' in kinds
          and '"FishermanStructure"' in kinds and '"ClayPitStructure"' in kinds
          and '"Building"' not in kinds and '"AdoptBuilding"' in kinds
          and 'IsAdopt' in kinds,
          "city buildings stay unbuildable, exactly like the vanilla button")
    check("Stage 34 the world diff is pure and the scan is a thin shell",
          'public static List<BuildingOp> Diff(' in sync
          and 'PlaceableObjectsController' in sync and 'GetMethod("GetId"' in sync,
          "diff asserted offline; scan reads the same public surfaces the UI reads")
    check("Stage 34 the peer draws real structures, not markers",
          'SpawnReplica' in (MOD / "src" / "NetBuild.cs").read_text(encoding="utf-8")
          and 'SetReplicaProgress' in (MOD / "src" / "NetBuild.cs").read_text(encoding="utf-8")
          and 'FinishReplica' in (MOD / "src" / "NetBuild.cs").read_text(encoding="utf-8")
          and 'DropReplica' in (MOD / "src" / "NetBuild.cs").read_text(encoding="utf-8")
          and 'case BuildingOp.OpCreate:' in patches,
          "create / progress / complete / remove all land on native objects")
    check("Stage 34 the building channel has its own message and codec",
          'Buildings = 13' in proto and 'EncBuildings' in cmd and 'DecBuildings' in cmd
          and 'NetMsg.Buildings' in (MOD / "src" / "NetSession.cs").read_text(encoding="utf-8"),
          "no piggy-backing on the unit delta")
    check("Stage 34 B's warehouses grow B's real capacity",
          'TryAddStockroom' in treasury and '_stockrooms' in treasury
          and 'AdoptStockroom' in (MOD / "src" / "NetBuild.cs").read_text(encoding="utf-8"),
          "the same private call the host controller uses, on B's own purse")

    # Stage 35: adoption is the vanilla adapt flow on B's purse, not a private copy.
    adopt = (MOD / "src" / "NetAdopt.cs").read_text(encoding="utf-8")
    check("Stage 35 B adopts through the native adaptation call",
          'StartFullAdapt' in adopt and 'CanBeFullyAdapted' in adopt
          and 'IsClaimedByPlayer' in adopt and 'MarkAsClaimedByPlayer' in adopt
          and 'NetBuild.AttachPurse' in adopt,
          "same Constructing state, same purse injection as a new site")
    check("Stage 35 adoption is offered as a menu entry, not a placement",
          'IsAdopt' in (MOD / "src" / "NetKinds.cs").read_text(encoding="utf-8")
          and 'EncAdopt' in (MOD / "src" / "NetCmd.cs").read_text(encoding="utf-8")
          and 'NetKinds.IsAdopt(kind)' in (MOD / "src" / "NetNative.cs").read_text(encoding="utf-8"),
          "the game's own adapt flow routes a claim instead of a placement")
    check("Stage 35 both screens end up with the same house",
          'OpAdopted' in (MOD / "src" / "NetSync.cs").read_text(encoding="utf-8")
          and 'ApplyAdopted' in adopt and 'OpAdopted' in cmd
          and 'NetAdopt.Tick' in patches,
          "one notice on completion, applied through the native call on the peer")

    # Stage 36: the guest plays one authoritative city - its own copy stops, and the
    # numbers and the input path are the host's.
    freeze = (MOD / "src" / "NetFreeze.cs").read_text(encoding="utf-8")
    guard = (MOD / "src" / "NetInputGuard.cs").read_text(encoding="utf-8")
    check("Stage 36 the guest is paused with the game's own switch",
          'SpeedMultiplier' in freeze and 'Controllers.Time.TimeController' in freeze
          and 'Time.timeScale' not in freeze,
          "TimeController.SpeedMultiplier == 0 is the game's pause, not a global hack")
    check("Stage 36 a resumed guest is pushed back to pause every frame",
          'public static void Guard()' in freeze
          and 'NetFreeze.Guard()' in patches and 'NetFreeze.Thaw()' in patches,
          "guard while joined, thaw on leave")
    check("Stage 36 the guest cannot change its own world",
          'CursorsManager' in guard and 'SelectCursor' in guard
          and 'BlockedName' in guard and 'NetInputGuard.Install()' in patches,
          "one entry blocks every placement and adaptation cursor")
    check("Stage 36 the screen shows the host's numbers, not a local copy",
          verified("Guest flow: native resource displays receive materials and equipment from the host")
          and verified("Guest flow: another colony receives only its own stock")
          and verified("Guest flow: a bad core balance preserves the guest's last reading without blocking other stock")
          and verified("Guest flow: a warehouse read failure cannot empty the guest's native resource panel")
          and verified("Guest flow: a real zero after a failed read clears the previous amount"),
          "guest HUD and native stock follow the host's seat snapshot, distinguishing unknown from zero")

    # Stage 37: the guest's clock is the host's clock, written through the game's own
    # setters instead of left to run.
    clock = (MOD / "src" / "NetClock.cs").read_text(encoding="utf-8")
    check("Stage 37 the clock is written with the game's own setters",
          'SetDay' in clock and 'SetHour' in clock and 'SetSpeedMultiplier' in clock
          and 'Time.timeScale' not in clock,
          "date, hour and speed all go through official calls")
    check("Stage 37 the heartbeat carries the clock",
          'public int Day, Hour;' in cmd and 'public float Speed;' in cmd
          and '.I32(s.Day).I32(s.Hour).F32(s.Speed)' in cmd
          and 'NetClock.LocalDay()' in patches,
          "same message as the purse, no extra channel")
    check("Stage 37 the guest applies the clock every frame",
          'NetClock.Apply()' in patches and 'NetClock.Follow(s.Day, s.Hour, s.Speed)' in patches,
          "follow on arrival, apply continuously")

    # Stage 38: the guest drives its own copies of the host's people by identity.
    units = (MOD / "src" / "NetUnits.cs").read_text(encoding="utf-8")
    check("Stage 38 the guest moves the same people, not look-alikes",
          'Character.Id' in units or 'GetProperty("Id"' in units
          and 'transform' in units and 'Citizens' in units and 'Workers' in units
          and 'RebuildIndex' in units,
          "identity lookup in the guest's own roster")
    check("Stage 38 the people stream is bounded and ring-sampled",
          'MaxPerTick' in units and 'NextWindow' in units and '_cursor' in units
          and 'Units = 14' in proto and 'EncUnits' in cmd and 'DecUnits' in cmd,
          "no frame carries the whole city")
    check("Stage 38 the guest applies people every message",
          'NetUnits.Apply' in patches and 'NetUnits.Collect' in patches
          and 'OnUnits' in (MOD / "src" / "NetSession.cs").read_text(encoding="utf-8"),
          "host samples at 10 Hz, guest writes on arrival")

    # Stage 39: the guest's squads walk to the host's destinations - native movement,
    # native walk cycle, no teleporting bodies.
    squads = (MOD / "src" / "NetGroups.cs").read_text(encoding="utf-8")
    check("Stage 39 squads are driven by destination, not by teleport",
          'MoveTo' in squads and 'ShouldIssueMove' in squads
          and 'GroupBuilder' in squads and 'GroupsConfig' in squads,
          "Group.MoveTo makes the guest's own AI walk there")
    check("Stage 39 the squad stream carries identity, look and strength",
          'public string Draft' in squads and 'Members' in squads
          and 'Groups = 15' in proto and 'EncGroups' in cmd and 'DecGroups' in cmd
          and 'OnGroups' in (MOD / "src" / "NetSession.cs").read_text(encoding="utf-8"),
          "a squad we never had can be recreated")
    check("Stage 39 the guest runs on the host's clock instead of stopping",
          'NetFreeze.Freeze()' in patches and '!NetClock.Bound' in patches
          and 'NetClock.Apply()' in patches,
          "freezing is only the fallback when the clock cannot be driven")

    # Stage 40: the guest's order is drawn locally at once and adopted by the host's
    # confirmation - feedback without a round trip, and never two sites.
    predict = (MOD / "src" / "NetPredict.cs").read_text(encoding="utf-8")
    check("Stage 40 the guest draws its order before the host answers",
          'SpawnReplica' in predict and 'NetPredict.Remember' in patches
          and 'NetPredict.Adopt' in patches,
          "local site first, confirmation second")
    check("Stage 40 a confirmation is matched, not duplicated",
          'FindMatch' in predict and 'MatchRadius' in predict
          and 'NetBuild.MapKey(op.Key, pending.Handle)' in predict,
          "same blueprint within reach = the same site")
    check("Stage 40 an unconfirmed order cleans itself up",
          'ExpireAfter' in predict and 'DropReplica' in predict
          and 'NetPredict.Tick' in patches,
          "no ghosts left behind when the host refuses")

    # Stage 41: the host rolls one wave; the guest stops rolling its own but still
    # rebuilds that wave as a real wave object, so its events keep working.
    horde = (MOD / "src" / "NetHorde.cs").read_text(encoding="utf-8")
    check("Stage 41 the guest is silenced at the hourly decision, not at spawn",
          'OnHourChanged' in horde and 'DecidePrefix' in horde
          and 'SpawnSwarm' in horde and 'public static bool DecidePrefix' not in horde,
          "a private void decision: skipping it cannot hand back a null wave")
    check("Stage 41 the guest still gets a real wave object",
          'Swarm' in horde and 'Factory' in horde and 'Add' in horde
          and 'GroupBuilder' in horde,
          "alerts and event cards hang off the wave, so the guest must have one")
    check("Stage 41 a rebuilt wave is the same wave, not a second one",
          'NetGroups.Register' in horde and 'Seen' in horde
          and 'EncWave' in cmd and 'DecWave' in cmd and 'OnWave' in (MOD / "src" / "NetSession.cs").read_text(encoding="utf-8"),
          "host group ids adopted, duplicates impossible")

    # Stage 42: the guest's squads lose exactly the people the host lost, through the
    # game's own death; and a refused order is visible instead of silent.
    check("Stage 42 losses are applied through the game's own death",
          'Character.Kill' in squads or '_characterKill' in squads
          and 'RemoveCharacter' in squads and 'TrimCount' in squads
          and 'KillAllCharacters' in squads,
          "no hp cheating: the game kills them, so the drop and animation are real")
    check("Stage 42 losses are paced, never a stall",
          'TrimPerTick' in squads and 'TrimCount(local, state.Members, TrimPerTick)' in squads,
          "a wiped squad dies over a few ticks")
    check("Stage 42 a refused order is shown on screen",
          verified("殖民地回归：收到拒绝后提供面向玩家的失败原因"),
          "the player sees why nothing happened (res_* ids translated to Chinese)")
    pausemenu = (MOD / "src" / "NetMenus.cs").read_text(encoding="utf-8") + "\n" + (MOD / "src" / "NetMenus.Management.cs").read_text(encoding="utf-8")
    check("Stage 42 every command is discoverable in game",
          'MenuButton' in pausemenu and 'EscMenuCanvas' in pausemenu
          and '联机' in pausemenu and 'NetMenus.Apply()' in patches,
          "one 联机 entry in the game's own pause menu, not twelve Alt+ letters to memorise")
    check("Stage 42 no Alt+ hotkey survives on the net layer",
          'KeyCode.O' not in patches and 'KeyCode.I' not in patches
          and 'KeyCode.K' not in patches and 'KeyCode.M' not in patches
          and 'KeyCode.J' not in patches and 'KeyCode.B' not in patches
          and 'KeyCode.N' not in patches and 'KeyCode.A' not in patches
          and 'KeyCode.E' not in patches and 'KeyCode.H' not in patches
          and 'KeyCode.F' not in patches and 'KeyCode.C' not in patches
          and 'KeyCode.T' not in patches and 'KeyCode.G' not in patches
          and 'KeyCode.R' not in patches and 'KeyCode.X' not in patches,
          "orders start from the game's own UI: ground clicks, building menu, barracks button")

    # Stage 43: the guest uses the game's own build menu, cursors and ghost previews.
    # Only the commit is intercepted - a postfix on the placement path - and the local
    # structure becomes the drawing of the host's building.
    native = (MOD / "src" / "NetNative.cs").read_text(encoding="utf-8")
    guard2 = (MOD / "src" / "NetInputGuard.cs").read_text(encoding="utf-8")
    check("Stage 43 the guest's build menu is the game's own",
          'PlaceableObject' in native and 'OnCursorReleased' in native
          and 'StartFullAdapt' in native and 'NetNative.Install()' in patches,
          "no rebuilt UI: the real menu, cursor and preview run on the guest")
    check("Stage 43 only the commit is intercepted, with a postfix",
          'null, new HarmonyLib.HarmonyMethod(placed)' in native
          and 'private static void PlacedPost(object __instance, object[] __args)' in native,
          "a prefix on a method returning AggregatableWork would hand back null")
    check("Stage 43 a cancel never becomes an order",
          verified("Stage 43 nothing is forwarded without a structure or on a cancel")
          and verified("Stage 43 cancelling on a guest is still not an order")
          and verified("Native build replicas: internally materialized towers cannot issue a second player construction order"),
          "placing and cancelling are the same method; only one is an order")
    check("Stage 43 the placed structure is adopted, not duplicated",
          'AdoptLocal' in native or 'RegisterLocal' in patches
          and 'NetPredict.Remember(draftId, nx, nz, localHandle)' in patches
          and 'End of stage' not in patches,
          "the host's confirmation lands on the object the player already sees")
    check("Stage 43 the guard only refuses what cannot be forwarded",
          'BlockedWhenRouting' in guard2 and 'NetNative.Installed' in guard2
          and 'public static Func<bool> Restricted' in guard2,
          "with the native menu live, placement passes; partial adapt and custom builds do not")
    check("Stage 43 the guest guard is session driven, not freeze driven",
          'Restricted != null ? Restricted() : NetFreeze.Frozen' in guard2
          and verified("Guest flow: unsynchronized building cursors are blocked while view cursors remain usable")
          and verified("Guest flow: disconnected guest keeps client authority restrictions during reconnect"),
          "a guest following the host's clock is not frozen and would otherwise build locally")

    # Stage 44: the guest carries out its own troop orders at once and the host
    # arbitrates. Nothing that decides life, money or ownership runs twice.
    cmd2 = (MOD / "src" / "NetCmd.cs").read_text(encoding="utf-8")
    squads2 = (MOD / "src" / "NetGroups.cs").read_text(encoding="utf-8")
    check("Stage 44 the guest acts on its own orders before sending them",
          'public static bool IsLocalSafe' in cmd2
          and 'return kind == SquadMove || kind == Recall;' in cmd2
          and 'TryLocalOrder(cmd);' in patches
          and patches.index('TryLocalOrder(cmd);') < patches.index('_session.SendCommand(cmd);'),
          "move and recall are safe to run twice; the host still gets both")
    check("Stage 44 the local bridge has no purse, tide, pact or combat",
          'private static NetCmd.Env LocalEnv()' in patches
          and 'NetGroups.ByHandle(handle)' in patches
          and 'SetTide' not in patches.split('private static NetCmd.Env LocalEnv()')[1][:700]
          and 'Coop =' not in patches.split('private static NetCmd.Env LocalEnv()')[1][:700]
          and 'OrderTarget' not in patches.split('private static NetCmd.Env LocalEnv()')[1][:700],
          "a local economy would be a second, unarbitrated answer")
    check("Stage 44 the host handle travels with the group",
          'NetHost.HandleOf(group)' in squads2
          and '.I32(g.Handle)' in cmd2 and 'Handle = r.I32()' in cmd2
          and 'IndexHandle(state.Handle, state.Id, group)' in squads2,
          "so the guest can find its own copy of the group the host means")
    check("Stage 44 the group also carries its owner seat",
          verified("联机全流程：超过字节范围的历史身份仍完整同步名单人物队伍和尸潮目标"),
          "a seat id on every group: the guest needs it to name players and to fight the right one")
    check("Stage 44 our own order is not undone by the stream",
          'public static void RememberTarget' in squads2
          and 'NetCmd.PeekMove(cmd.Payload, out handle, out mx, out mz)' in patches
          and 'NetGroups.RememberTarget(handle, mx, mz)' in patches,
          "the destination we already sent is remembered, so the walk is not restarted")

    # Stage 45: an in-game self-check that names the link that failed, because every
    # layer here hangs off reflection and fails silently.
    diag = (MOD / "src" / "NetDiag.cs").read_text(encoding="utf-8")
    check("Stage 45 the self-check covers every layer",
          all(name in diag for name in (
              "\"会话\"", "\"世界时钟\"", "\"钱袋\"", "\"建筑目录\"", "\"工地\"",
              "\"施工队\"", "\"建筑同步\"", "\"建筑接管\"", "\"人员镜像\"", "\"队伍\"",
              "\"尸潮\"", "\"原生建造菜单\"", "\"输入守卫\"", "\"本地先执行\"")),
          "eleven reflection spines, eleven rows")
    check("Stage 45 the check is reachable in game and warns on screen",
          'NetDiag.Page(_hosting)' in patches and 'NetDiag.Verdict(_hosting)' in patches
          and 'NetMenus.ShowDiag' in patches and 'ToggleDiag();' in patches,
          "one entry in the pause menu, one status-bar token while anything is down")
    check("Stage 45 each role only fails on what it needs",
          'GuestOnly' in diag and 'HostOnly' in diag and 'NotNeeded' in diag,
          "a dead guest-only layer must not worry the host")
    check("Stage 45 the page never leaks internals at the player",
          'res_' not in diag and 'Exception(' not in diag
          and 'public static string Page(bool hosting)' in diag,
          "plain words, and every row degrades to a dash instead of a null")

    # Stage 46: the native resource panel is made truthful by a one-way mirror
    mirror = (MOD / "src" / "NetMirror.cs").read_text(encoding="utf-8")
    check("Stage 46 the panel reads a container, so the container is written",
          'GameBridge.ResourceQuantity' in mirror and 'GameBridge.AddResource' in mirror
          and 'GameBridge.ConsumeResource' in mirror
          and '.I32(s.Fuel).I32(s.Drugs)' in cmd,
          "five purse resources ride the existing heartbeat")
    check("Stage 46 the mirror is one-way",
          'NetMirror.Mirror(s.Food, s.Ammo, s.Wood, s.Fuel, s.Drugs)' in patches
          and 'NetMirror' not in patches.split("BuildSlowState")[1][:800]
          and 'SendCommand' not in mirror and 'EncSlowState' not in mirror,
          "nothing the guest writes is ever sent back")
    check("Stage 46 the mirror is lazy and never guesses",
          'public static float Threshold' in mirror
          and 'if (local < 0f) return 0f;' in mirror
          and 'return diff < threshold ? 0f : target - local;' in mirror,
          "no churn on a one-unit drift, no write when the stock cannot be read")
    check("Stage 46 the mirror reports itself",
          'public static string Line()' in mirror and '"库房镜像"' in diag
          and 'NetMirror.Seen' in diag,
          "the self-check page can tell whether the panel is being fed")

    # Stage 47: the drag-a-floor claim travels as its own order
    adapt2 = (MOD / "src" / "NetAdopt.cs").read_text(encoding="utf-8")
    native2 = (MOD / "src" / "NetNative.cs").read_text(encoding="utf-8")
    check("Stage 47 the share, the building and the style all travel",
          verified("Stage 47 a dragged share travels with its building and style")
          and verified("Full audit partial cursor: native reset can clear its building before a guest drag is forwarded")
          and verified("Full audit partial cursor: native length and rotation survive the cursor clearing its building"),
          "executed wire round-trip and forwarding after native cleanup, including geometry")
    check("Stage 47 the host repeats the game's own adaptation sequence",
          all(k in adapt2 for k in ('SetAdaptationStyle', 'SetShowingAdaptationProgress',
                                     'SetAdaptationCompleted', 'SetTargetValue',
                                     'StartAdapt', 'StartExtraAdapt')),
          "same calls as AdaptController.StartFullAdapt, with the dragged share")
    check("Stage 47 a quick click stays a full claim",
          verified("Full audit partial cursor: a large-building full click retains its exact identity and target after native reset")
          and verified("Full audit partial cursor: a near-full drag preserves its selected ratio instead of changing it to a full-adapt search"),
          "executed full click with share=1 and near-full drag with its original share and building")
    check("Stage 47 the drag cursors are allowed once they are forwarded",
          'public static bool BlockedWhenRouting(string name, bool partialLive, bool wallLive)' in guard2
          and 'BlockedWhenRouting(name, NetNative.PartialLive, NetNative.WallLive)' in guard2
          and 'if (wall) return !wallLive;' in guard2,
          "refusing a cursor whose result we forward would be a lie")

    # Stage 48: what the first real launch taught us
    util = (MOD / "src" / "ConfigOverrideEngine.cs").read_text(encoding="utf-8")
    util = (MOD / "src" / "ConfigOverrideEngine.cs").read_text(encoding="utf-8")
    check("Stage 48 a wrongly prefixed type still resolves",
          'fullName.StartsWith("Ifz.", StringComparison.Ordinal)' in util
          and 'Resolved.Clear();' in util
          and 'type resolved without the Ifz prefix' in util,
          "the decompiler folder is not a namespace; three spines failed on it")
    check("Stage 48 abstract declarers are hooked, not skipped",
          '// abstract classes may still declare the override' in native
          and 'if (m.IsAbstract) continue;' in native
          and 'if (t == null || t.IsInterface) continue;' in native,
          "AreaStructure and PlaceableProductionObject carry the body their subclasses run")
    check("Stage 48 walls are forwarded through their own factory",
          verified("Native wall placement timing: the installed commit hook runs after StartBuilding assigns the draft")
          and verified("Native wall orders: generated walls and native save restoration never issue player orders")
          and 'harmony.Patch(_wallBuild' in native and 'StartBuilding' in native
          and 'if (wall) return !wallLive;' in guard2,
          "Wall commits after its native blueprint is assigned; generated and restored walls are ignored")
    check("Stage 48 the world spines rebind once a run is up",
          'private static void LateBind(float dt)' in patches
          and 'if (!NetTreasury.Native) NetTreasury.Bind();' in patches
          and 'if (NetCatalogue.Count == 0) NetCatalogue.Load();' in patches
          and 'LateBind(Time.unscaledDeltaTime);' in patches,
          "bootstrap is too early for the purse configs and the catalogue")

    # Stage 49: the one-click multiplayer wizard. Run its real assertions on a
    # synthetic game tree (never the installed game) and guard the safety rails.
    wizard_test = TESTS / "test_net_setup.py"
    wizard_src = (MOD / "tools" / "net_setup.py").read_text(encoding="utf-8")
    launcher = (ROOT / "NET-SETUP.bat").read_text(encoding="utf-8", errors="replace")
    guide = ROOT / "README.md"
    if wizard_test.exists():
        wt = run([sys.executable, str(wizard_test)])
        wout = (wt.stdout or "") + (wt.stderr or "")
        wm = re.search(r"(\d+) passed, (\d+) failed", wout)
        check("Stage 49 the multiplayer wizard's assertions all pass",
              wt.returncode == 0 and bool(wm) and wm.group(2) == "0",
              wm.group(0) if wm else wout.strip()[-120:])
    live_log_test = TESTS / "test_live_log.py"
    if live_log_test.exists():
        lt = run([sys.executable, str(live_log_test)])
        lout = (lt.stdout or "") + (lt.stderr or "")
        check("live-log verifier matches ModPackInfo.Version",
              lt.returncode == 0 and "Ran 7 tests" in lout and "OK" in lout,
              lout.strip().splitlines()[-1] if lout.strip() else "no unittest output")
    check("Stage 49 the wizard never touches the real game directory by default",
          'DEFAULT_GAME = Path(r"D:\\games\\Infection Free Zone")' in wizard_src
          and "--game" in wizard_src and "os.replace" in wizard_src,
          "backup + validated atomic write, path overridable")
    check("Stage 49 a bad IP is refused and every write is backed up",
          wizard_test.exists() and wt.returncode == 0
          and "PASS 非法 IP 被拒" in wout.splitlines()
          and "PASS 每次改动各留一份备份" in wout.splitlines()
          and full_tools_ok,
          "executed invalid-IP, per-write backup, backup refusal and failed atomic-replace checks")
    check("Stage 49 a double-click entry exists and the plain-language guide is shipped",
          "chcp 65001" in launcher and "net_setup.py" in launcher
          and guide.is_file(),
          "double-click launcher and the current README multiplayer guide are shipped")

    # Stage 50: two living headquarters in one authoritative world
    bases_src = (MOD / "src" / "NetBases.cs").read_text(encoding="utf-8")
    bases_patch = (MOD / "src" / "NetBasesPatches.cs").read_text(encoding="utf-8")
    check("Stage 50 the second base is a real HQ building, not a fake marker",
          "AdaptImmediately" in bases_patch and "bld_hq" in bases_patch
          and "GetBuildingsByPosition" in bases_patch,
          "the game's own HQ adaptation path makes it fully functional")
    check("Stage 50 native base routes include isolated stockrooms",
          verified("殖民地回归：客人的原生仓库只登记到其自身容器")
          and "StartAttackingHqPrefix" in bases_patch
          and "HandleHqFallenPrefix" in bases_patch,
          "swarm targets, defeat and storage respect independent bases")
    check("Stage 50 the swarm hook cannot be silently disabled",
          "if (start != null)" in bases_patch
          and "false && start" not in bases_patch
          and bases_patch.index("if (start != null)")
              < bases_patch.index("Harmony.Patch(start"),
          "a compile-valid short-circuit guard must not slip past the count check")
    check("Stage 50 defeat requires every base to be gone",
          "return AliveCount == 0;" in bases_src
          and "public static bool ShouldLose()" in bases_src,
          "a single fallen base never ends the run")
    check("Stage 50 both bases persist and the city fingerprint is real",
          "public static List<SaveData> Export()" in bases_src
          and "NetBases.Import(paper.Bases)" in coop
          and "Coordinate" in patches and "Tx" in patches and "Ty" in patches,
          "save keeps both bases; fingerprint uses city tile not bound size")
    check("Stage 50 the guest can claim a base from the pause menu",
          "NetMenus.ClaimBase" in patches
          and verified("殖民地回归：原生确认先请求房主且等待期间不重复发送")
          and "case ClaimBase:" in cmd,
          "native HQ picker submits a host-adjudicated claim; pause menu can reopen it")
    check("Stage 50 the self-check shows base status",
          "\"双基地\"" in diag and "NetBases.Line()" in diag,
          "the Alt+J page names the two-base state")
    patches_src = (MOD / "src" / "NetPatches.cs").read_text(encoding="utf-8")
    menu = (MOD / "src" / "MenuInject.cs").read_text(encoding="utf-8")
    title_ui = (MOD / "src" / "MenuInject.Lobby.cs").read_text(encoding="utf-8")
    check("Stage 51 the GUI queues a session that auto-opens on map load",
          "RequestSession" in patches_src
          and "TryPendingSession" in patches_src
          and "TryPendingSession();" in patches_src
          and "MapEssentials.Map" in patches_src
          and "city fingerprint unavailable: " in patches_src
          and "城市还没准备好" in patches_src,
          "the type name was Gameplay.Map, which resolves to nothing: fingerprint 0 "
          "kept every queued session from ever opening, silently")
    check("Stage 51 the title lobby separates discovery, manual joining, and hosting",
           verified("UI title lobby: search starts in its own tab with direct and host actions available")
           and verified("UI title lobby: create room keeps two distinct native transitions"),
           "joining and hosting each expose a specific action instead of sharing an ambiguous start button")
    check("Stage 51 title labels and room rows fit the real modal layout",
           verified("UI title lobby: runtime layout fits the modal and search controls clear the first row"),
           "production-built RectTransforms keep the search field clear of its first result")
    check("Stage 51 TMP labels get an explicit alignment",
          menu.count("private static void Align(object txt, string name)") == 1
          and pausemenu.count("private static void Align(object txt, string name)") == 1
          and 'p.PropertyType.Name == "TextAnchor"' in menu
          and 'p.PropertyType.Name == "TextAnchor"' in pausemenu
          and 'SetChecked(txt, "alignment", value, "label align " + name)' in menu
          and 'SetChecked(txt, "alignment", value, "label align " + name)' in pausemenu,
          "TMP 默认 TopLeft：不设 alignment，按钮标题会贴在按钮左边缘，"
          "标着居中的说明文字也会一起偏左")
    check("Stage 51 every button caption is centred",
          verified("UI title lobby: clickables have a target graphic and centered non-raycast captions")
          and verified("Room UI: generated layout and click targets fit eight-seat host roster")
          and verified("Room UI: generated layout and click targets fit host tab 2"),
          "按钮宽度各不相同，文字不居中时每个按钮的内边距都不一样")
    check("Stage 51 the IP field is a wired TMP_InputField",
          'Set(input, "textComponent", textComp)' in menu
          and 'Set(input, "placeholder", phComp)' in menu
          and '"textViewport"' in menu and 'NewRectGo("Text Area", go)' in menu
          and 'private static object NewRectGo(' in menu,
          "TMP_InputField viewport needs a real RectTransform, not a plain Transform")
    check("Stage 51 every custom title button sets its targetGraphic",
           verified("UI title lobby: clickables have a target graphic and centered non-raycast captions"),
          "without targetGraphic the Button reads as inert")
    check("Stage 51 the host sees no guest fields and direct join keeps its full endpoint",
           verified("UI title lobby: create room keeps two distinct native transitions")
           and verified("UI title lobby: manual address stays available without a LAN beacon and parses an explicit port"),
           "hosting never shows guest-only fields, and an explicit manual port is used with the entered IP")
    check("Stage 51 starting a session shows the next step",
           verified("UI title lobby: unavailable native picker leaves an actionable error and an open lobby")
           and verified("UI title lobby: hosting reaches the native city picker and private native load path")
          and verified("UI art: singleplayer opens colony status without disabled multiplayer controls"),
          "the old silent Hide() left the player on the main menu with no feedback")
    # 2026-11-18 hidden-bug-hunt fixes: the default role must match the action (no silent
    # Off->Host), the native self-check must not reopen after dismissal, and stale Alt
    # hotkey instructions must not survive the no-keybind design.
    check("Stage 62 default role matches the start action",
           verified("UI title lobby: search starts in its own tab with direct and host actions available")
           and "return TitleError(\"请选择联机方式。\")" in menu,
          "no silent Off->Host: UI selection and the action now agree")
    check("Stage 62 self-check is a one-shot native popup",
          "NetMenus.ShowDiag = delegate { ToggleDiag(); };" in patches
          and 'BoardPanel.Show(NetDiag.Page(_hosting), "联机自检"' in patches
          and "delegate { _diagOpen = false; }" in patches
          and "RefreshDiag" not in patches,
          "the native close button clears modal state; no timed redraw reopens the popup")
    check("Stage 62 no stale Alt hotkey instructions in guest notices",
          "Alt+E" not in patches and "Alt+H" not in patches,
          "all hotkeys were removed; notices must point at the panel buttons")
    check("Stage 62 gift feedback reports real result",
          verified("UI art: a refused button action displays failure rather than submitted success")
          and "口粮不够，送不了" in patches,
          "a refused command no longer flashes success")
    check("Stage 62 integer overrides round away from zero like enums",
          "Math.Round(next, MidpointRounding.AwayFromZero)" in (MOD / "src" / "ConfigOverrideEngine.cs").read_text(encoding="utf-8"),
          "no banker's rounding on integer config boundaries")
    # Reflection is resolved once, centrally, with a graded failure report. Two hot paths
    # that used to re-resolve per tile / per frame now go through RefCache or a cache field.
    ref = (MOD / "src" / "RefCache.cs").read_text(encoding="utf-8")
    loadspeed = (MOD / "src" / "LoadSpeed.cs").read_text(encoding="utf-8")
    decoy = (MOD / "src" / "DecoySystem.cs").read_text(encoding="utf-8")
    check("Stage 62 reflection is resolved once with graded reports",
          "public static class RefCache" in ref
          and "private static readonly Dictionary<Key, MemberInfo> Members" in ref
          and "required) ModPackLog.Warn" in ref
          and "VerboseInfo(msg)" in ref,
          "failed lookups warn once, optional probes stay quiet, cache expires with assemblies")
    check("Stage 62 per-tile and per-frame reflection are cached",
          "EnsureTileReflections(cacheParameters)" in loadspeed
          and "cacheType.GetMethod" not in loadspeed
          and "Cache metadata, never the mutable alive result." in decoy
          and "alive = GameBridge.Alive(squad);" in decoy
          and "_aliveSquad" not in decoy,
          "LoadSpeed resolves 4 helpers once; Decoy caches the probe metadata but "
          "re-reads liveness every tick, so a dead squad cannot stay 'alive'")

    # The gameplay clock is the only time base every timed layer agrees on. Unity's
    # Time.time ignores pause and the speed multiplier, so using it while the game type
    # is still missing made the first resolved reading look like elapsed time.
    bridge = (MOD / "src" / "GameBridge.cs").read_text(encoding="utf-8")
    now_body = bridge.split("public static float Now")[1].split("public static int Hour")[0]
    check("Stage 62 an unresolved gameplay clock is unknown, not wall-clock",
          "public static bool TimeKnown" in bridge
          and "return 0f;" in now_body
          and "Time.time" not in now_body,
          "a pause or a speed change must not drift the clock, and the switch to the "
          "real clock on the next retry must not look like elapsed time")
    # The fixture observes the production-built transform tree, including rows
    # that used to be approximated in a separate source-coordinate parser.
    room_geometry = {
        page: verified("Room UI: generated layout and click targets fit " + page)
        for page in ("eight-seat host roster", "host tab 1", "host tab 2",
                     "host tab 4", "host tab 3", "host tab 0", "guest overview", "guest connection progress")
    }
    check("Stage 62 the generated room controls fit each page",
          all(room_geometry.values()),
          "%d / %d layouts" % (sum(room_geometry.values()), len(room_geometry)))
    check("Stage 62 the generated title controls clear the room rows",
          verified("UI title lobby: runtime layout fits the modal and search controls clear the first row")
          and verified("UI title lobby: clickables have a target graphic and centered non-raycast captions"),
          "lobby transform bounds and button hit surfaces")

    # 游戏内浮层（HUD / 动作按钮 / 诉求弹窗）用的是 Rect(锚点…) 而不是绝对坐标，
    # The separate overlay check guards against reintroducing a persistent custom HUD.
    game_preview = MOD / "tools" / "ui_game_preview.py"
    game_out, game_rc = "", -1
    try:
        gp = subprocess.run([sys.executable, str(game_preview)], capture_output=True,
                            text=True, encoding="utf-8", errors="replace", timeout=120)
        game_out = ((gp.stdout or "") + (gp.stderr or "")).strip()
        game_rc = gp.returncode
    except Exception as e:
        game_out = "%s: %s" % (type(e).__name__, e)
    check("Stage 113 the in-game overlay oracle runs clean",
          game_rc == 0,
          "ui_game_preview 退出码 %s | %s"
          % (game_rc, game_out.splitlines()[-1] if game_out else "无输出"))
    game_overlays = 0
    go_hit = re.search(r"overlays=(\d+)", game_out or "")
    if go_hit:
        game_overlays = int(go_hit.group(1))
    check("Stage 113 no self-built overlay remains in the oracle",
          game_overlays == 0,
          "自建浮层应清零，实测 %d 个——官方界面路线不再量自建控件几何" % game_overlays)
    # Base claiming: the host already owns the map HQ; a guest claims one building. A
    # second claim must *move* the base, not stack a second one (which loosened the
    # "all bases lost" defeat condition and left the horde on an abandoned building).
    bases = (MOD / "src" / "NetBases.cs").read_text(encoding="utf-8")
    netview = (MOD / "src" / "NetView.cs").read_text(encoding="utf-8")
    netdiag = (MOD / "src" / "NetDiag.cs").read_text(encoding="utf-8")
    netcfg = (MOD / "src" / "NetMenuConfig.cs").read_text(encoding="utf-8")
    check("Stage 62 a second claim moves the base instead of stacking one",
          "Bases[i].Owner == owner && Bases[i].Key != key && Bases[i].Alive" in bases
          and "moved away, not destroyed" in bases
          and "claimed.Owner != owner" in bases,
          "one base per owner, one owner per building")
    check("Stage 62 the base line names every living seat",
          verified("Stage 50 a second owner gets a separate living base")
          and verified("Stage 50 one base falling is not a loss and everything retargets")
          and verified("Base registry: moving headquarters preserves its old record and retires it")
          and 'NetPeerRegistry.NameOf(owners[i]) + "在"' in bases,
          "after moving, old records stay as history; the HUD names each seated owner")
    check("Stage 62 the panel explains bases by side, not by key",
          "public static Func<bool> Hosting;" in pausemenu
          and "NetMenus.Hosting = delegate { return _hosting; };" in patches
          and '"邀请好友" : "本局信息"' in pausemenu
          and verified("Room UI: a host with a live headquarters is not offered another founding action")
          and verified("Room UI: losing the host headquarters exposes rebuilding in an already open overview")
          and verified("Room UI: headquarters actions follow each local role and authoritative home")
          and verified("殖民地回归：进图和基地表齐备后自动打开一次原生选总部"),
          "host recovery and guest choose/relocate controls follow their actual authoritative home")
    check("Stage 62 no player-visible dead hotkey hints remain",
          "Alt+M" not in netview and "Alt+J" not in netdiag
          and "Alt+O" not in netcfg and "Alt+I" not in netcfg,
          "every Alt binding was removed; hints must point at Esc → 殖民地与联机")
    # Multiplayer scale: the shipped net is 1v1 (NetLink.Listen accepts one socket and
    # stops). A room needs a seat table with stable owner ids, a multi-accept server, and
    # a documented cap - "unlimited" is not achievable with per-player colonies.
    peers = (MOD / "src" / "NetPeerRegistry.cs").read_text(encoding="utf-8")
    server = (MOD / "src" / "NetServer.cs").read_text(encoding="utf-8")
    link = (MOD / "src" / "NetLink.cs").read_text(encoding="utf-8")
    design = (ROOT / "docs" / "MULTIPLAYER-SCALE.md")
    check("Stage 63 the room has a seat table with a documented cap",
          "public static class NetPeerRegistry" in peers
          and "public const int MaxPeers = 8" in peers
          and "public static NetPeer Join(" in peers
          and "public static bool Leave(" in peers,
          "stable p0..pN owner ids; a dropped seat stays reserved for the reconnect")
    check("Stage 63 the seat table is thread safe",
          "private static readonly object Gate" in peers
          and peers.count("lock (Gate)") >= 8
          and "Seats.ToArray()" in peers
          and "public static bool Full { get { return ActiveCount >= MaxPeers; } }" in peers,
          "the accept thread reads Full() while the main thread seats players")
    check("Stage 63 the server accepts more than one socket",
          verified("Stage 63 the server accepts two sockets at once")
          and verified("Stage 63 a full room permits identity verification before seating")
          and verified("Full audit identity: actual full-room TCP reconnect replaces its proved owner")
          and verified("Full audit identity: actual full-room TCP new identity is refused after proof"),
          "NetLink.Listen stops after one client; NetServer keeps listening")
    check("Stage 63 the scale limits are written down, not implied",
          design.is_file()
          and "无上限" in design.read_text(encoding="utf-8")
          and "8 人" in design.read_text(encoding="utf-8"),
          "docs/MULTIPLAYER-SCALE.md states the O(N^2) cost and the LAN/public caps")
    # The room now accepts sockets through NetServer, not NetLink.Listen (which stops
    # after one accept). Every guest session must be ticked, or the second joiner's
    # handshake never completes.
    session_src = (MOD / "src" / "NetSession.cs").read_text(encoding="utf-8")
    room_src = (MOD / "src" / "NetRoom.cs").read_text(encoding="utf-8")
    check("Stage 63 the host accepts sockets through the room server",
          "public void HostOn(INetLink link, int mapFingerprint)" in session_src
          and "if (!NetServer.Start(_s.Port))" in patches_src
          and "NetServer.Take()" in patches_src
          and "ServiceAccepts();" in patches_src,
          "one listener serves every seat; the old path accepted exactly one")
    net_tests = (TESTS / "NetRegressionTests.cs").read_text(encoding="utf-8")
    check("Stage 63 every guest session is ticked",
          ("NetSession[] sessions = _hostSessions.ToArray();" in patches_src
           or ("_hostSessionSnapshot" in patches_src
               and "_hostSessions.CopyTo(_hostSessionSnapshot, 0);" in patches_src))
          and "session.Tick(dt);" in patches_src
          and "public static List<Entry> Snapshot" in room_src
          and "两个待握手连接都进入房间" in net_tests,
          "a second joiner's handshake and heartbeat were never serviced; the host "
          "now pumps a snapshot of every tracked session once per frame")
    check("Stage 63 leaving stops the listener",
          "NetServer.Stop(shutdown ? 0 : 1000);" in patches_src
          and "NetRoom.Reset();" in patches_src,
          "no listener may outlive the room")
    check("Stage 63 per-seat colonies exist",
          "private sealed class Colony" in (MOD / "src" / "NetCoop.cs").read_text(encoding="utf-8")
          and "public static void Enter(string owner)" in (MOD / "src" / "NetCoop.cs").read_text(encoding="utf-8")
          and "private sealed class Seat" in (MOD / "src" / "NetTreasury.cs").read_text(encoding="utf-8")
          and "NetTreasury.Enter(_current);" in (MOD / "src" / "NetCoop.cs").read_text(encoding="utf-8"),
          "colony and purse move together, or one seat spends another's supplies")
    check("Stage 63 any seat owns a base and waves split across all",
          "public static List<string> AliveOwners()" in bases
          and "string host = HostSeat;" in bases
          and "int slot = ((index + _waveCounter) % alive.Count + alive.Count) % alive.Count;" in bases
          and "return alive[slot];" in bases,
          "N bases, not two")
    check("Stage 63 every seat gets its own native purse",
          "private static bool BindSeat(Seat s)" in
          (MOD / "src" / "NetTreasury.cs").read_text(encoding="utf-8")
          and "if (_typesResolved) BindSeat(p);" in
          (MOD / "src" / "NetTreasury.cs").read_text(encoding="utf-8"),
          "a second player must not draw from the first player's stockroom")
    check("Stage 63 pacts are pairwise and forgotten on leave",
          "public static bool TruceBetween(string a, string b)" in
          (MOD / "src" / "NetPact.cs").read_text(encoding="utf-8")
          and "public static int Forget(string owner)" in
          (MOD / "src" / "NetPact.cs").read_text(encoding="utf-8"),
          "a 3-player room needs A-B allied against C")
    # ---- Stage 65: room-level balance, ownership, PvP and bandwidth -------------
    diff_src = (MOD / "src" / "NetDifficulty.cs").read_text(encoding="utf-8")
    pvp_src = (MOD / "src" / "NetPvp.cs").read_text(encoding="utf-8")
    pact_src = (MOD / "src" / "NetPact.cs").read_text(encoding="utf-8")
    delta_src = (MOD / "src" / "NetDelta.cs").read_text(encoding="utf-8")
    treasury_src = treasury
    cmd_src = cmd
    coop_src = coop
    proto_src = proto
    peers_src = peers
    view_src = view
    check("Stage 65 waves grow with the room, on the game's own spawn list",
          "public static float MultiplierFor(int seats)" in diff_src
          and "CreateSwarmPrefix" in diff_src
          and "__args[0] = scaled;" in diff_src
          and "NetDifficulty.Apply()" in patches_src,
          "a copy is scaled per wave; the ScriptableObject is never mutated")
    check("Stage 65 scaling is bounded and never shrinks a squad",
          "return n < 1 ? 1 : n;" in diff_src
          and "MaxMultiplier" in diff_src
          and "for (int i = 0; i < groups.Count" not in diff_src,
          "size and amount both clamp at one body / one squad")

    check("Stage 65 a squad belongs to the seat that trained it",
          "private static readonly Dictionary<int, string> SquadOwner" in coop_src
          and "public static void BindSquad(int handle, string owner)" in coop_src
          and "public static string OwnerOfSquad(int handle)" in coop_src,
          "handle -> seat, so orders and PvP can both ask who is who")
    check("Stage 65 one seat cannot order another seat's squad",
          "private static string NotMine(int handle)" in cmd_src
          and "那是别人的小队" in cmd_src
          and cmd_src.count("string wrong = NotMine(handle);") >= 4,
          "move, recall, attack, raid and strike all ask first")
    check("Stage 65 orders are range-checked before they touch the world",
          "public const float MaxWorldMeters" in cmd_src
          and "ClampWorld(NetFixed.ToMeters" in cmd_src
          and 'StartsWith("res_", StringComparison.Ordinal)' in cmd_src,
          "a malformed coordinate or resource id cannot reach the simulation")

    check("Stage 65 PvP is the game's own hostility check, not a second combat system",
          "_isEnemyGroup" in pvp_src and "IsEnemyPrefix" in pvp_src
          and "NetPact.CanFight(mine, theirs)" in pvp_src
          and "__result = true;" in pvp_src,
          "EnemiesProvider.IsEnemy is overridden only for two seated, hostile players")
    check("Stage 65 raiding moves real stock through the real purse",
          all(verified(name) for name in (
              "Functional settlement: raids include real stored resources beyond the five starting supplies",
              "Functional settlement: a full raider cannot erase victim stock or report unpaid loot",
              "Functional settlement: a living hostile squad can still raid through the corrected settlement path",
              "Stage 65 a rewound clock does not pay a second raid")),
          "native resource balances, refused deposits, active raids and clock rewind are exercised")
    check("Stage 65 a per-seat truce exists and is saved",
          "public static bool CanFight(string a, string b)" in pact_src
          and "public static List<string> ExportPairs()" in pact_src
          and "NetPact.ImportPairs(paper.Pacts)" in coop_src
          and "case TruceSeat:" in cmd_src,
          "pairwise peace survives a reload and reaches the host as a command")

    check("Stage 65 a guest learns the roster and the peace table",
          "public const byte Roster = 17;" in proto_src
          and "public static void ApplyRoster(List<NetPeer> peers)" in peers_src
          and "NetPact.ImportPairs(room.Pacts);" in patches_src,
          "names, seats and pacts travel together; without them a guest sees one anonymous rival")
    check("Stage 65 a departed player keeps their colony while the admission is freed",
          verified("联机全流程：主动退出和宽限结束保留玩家原有总部")
          and verified("联机全流程：满员房有人离开后新玩家可用独立身份补位")
          and verified("网络回归：宽限结束释放重连计时但保留离线殖民地"),
          "the confirmed rule is eight online players with stable offline ownership")

    check("Stage 65 world-level work runs once, not once per seat",
          patches_src.index("SyncBuildings(Time.unscaledDeltaTime);")
          < patches_src.index("List<string> seats = NetRoom.Owners;")
          and "adoptedAll" in patches_src,
          "the old order only looked single because a shared clock reset itself")
    check("Stage 65 bandwidth has a cap and an interest tier",
          "MaxUnitsPerMessage" in delta_src and "FarEveryTicks" in delta_src
          and "public Func<UnitSample, bool> Important;" in delta_src
          and "_delta.Important = delegate(UnitSample u)" in patches_src,
          "player squads and anything near a base every tick; distant waves every third")
    check("Stage 65 the panel speaks in seats, not in host/guest",
          verified("Room audit: a ceasefire confirmation never declares war after the other player makes peace")
          and verified("UI consolidation: trade from a selected player targets that exact player")
          and verified("UI consolidation: combat remains on the real game map")
          and verified("Room UI: the host can scan all eight online seats in one page")
          and "对手说" not in view_src,
          "three or more players cannot be described with two words")

    # ---- Stage 66: transport abstraction, password, moderation -----------------
    steam_src = (MOD / "src" / "NetSteam.cs").read_text(encoding="utf-8")
    admin_src = (MOD / "src" / "NetAdmin.cs").read_text(encoding="utf-8")
    session_src66 = (MOD / "src" / "NetSession.cs").read_text(encoding="utf-8")
    hello66 = session_src66.split("private void HandleHello(NetReader r)", 1)[1].split(
        "private void HandleIdentityChallenge", 1)[0]
    check("Stage 66 a session no longer knows which transport it rides",
          "public interface INetLink : IDisposable" in (MOD / "src" / "NetLink.cs").read_text(encoding="utf-8")
          and "public sealed class SteamLink : INetLink" in steam_src
          and "private INetLink _link;" in session_src66
          and "public void JoinOn(INetLink link" in session_src66,
          "TCP and Steam P2P are interchangeable under the handshake")
    check("Stage 66 Steam packets are chunked and reassembled",
          "public const int ChunkBytes = 48 * 1024;" in steam_src
          and "asm.Chunks[index] = slice;" in steam_src
          and "if (asm.Chunks[0] == null) return;" in steam_src,
          "a frame is delivered whole, even when the chunks arrive out of order")
    check("Stage 66 a wrong password is refused before a seat is taken",
          "RequiredPasswordHash" in session_src66
          and 0 <= session_src66.find('Reject("wrong password")')
          < session_src66.find("Send(Msg(NetMsg.IdentityChallenge")
          and verified("Full audit identity: valid receives no world authority before proof"),
          "refusal happens in Hello, so a bad guest never sees room state")
    check("Stage 66 bans are checked before seating and survive a restart",
          "public static bool IsBanned(string steamId, string name)" in admin_src
          and "NetAdmin.Load(AssetDir())" in patches_src
          and "NetAdmin.Save(AssetDir())" in patches_src
          and "BanCheck" in session_src66,
          "a ban list that forgets is theatre")
    check("Stage 66 the host can remove a seat, and keep it out",
          "NetMenus.Kick = delegate(string owner)" in patches_src
          and "NetMenus.Ban = delegate(string owner)" in patches_src
          and verified("联机全流程：被房主移出后不会再自动闯回房间")
          and verified("联机全流程：封禁名单在正式入房链路生效且在分配殖民地之前拒绝"),
          "kick closes the socket, ban also writes the list")
    check("Stage 66 dead password/Steam inputs are gone from the join panel",
          "房主 Steam 号" not in menu
          and "房间密码（可空）" not in menu
          and "ValidSteamId" not in (MOD / "src" / "NetMenuConfig.cs").read_text(encoding="utf-8")
          and "m[\"SteamId\"]" not in (MOD / "src" / "NetMenuConfig.cs").read_text(encoding="utf-8")
          and "m[\"Password\"]" not in (MOD / "src" / "NetMenuConfig.cs").read_text(encoding="utf-8"),
          "JoinRoom dials HostIp:Port over TCP and no code calls SetPassword; "
          "collecting either field only lied to the player")

    # ---- Stage 67: districts and physical trade ---------------------------------
    trade_src = (MOD / "src" / "NetTrade.cs").read_text(encoding="utf-8")
    region_src = (MOD / "src" / "NetRegions.cs").read_text(encoding="utf-8")
    check("Stage 67 a district is derived from where the base stands",
          "public static District ProfileFor(float x, float z)" in region_src
          and "return Table[(int)(h % (uint)Table.Length)];" in region_src
          and "if (hourKey < _lastHour) { _lastHour = hourKey; return 0; }" in region_src,
          "same 25 m cell, same district, across saves; a rewound hour never storms")
    check("Stage 67 no district feeds itself",
          region_src.count("Wants = \"res_") == 5
          and "Gives = \"res_food_rations\"" in region_src
          and "NetRegions.Tick(GameBridge.Day * 24 + GameBridge.Hour)" in patches_src,
          "each specialty is short of something, which is what makes a market")
    check("Stage 67 trade is physical: cargo leaves the purse at dispatch",
          all(verified(name) for name in (
              "Stage 67 dispatching a convoy loads it and walks it out",
              "Functional settlement: the installed host bridge moves a guest convoy as its real owner",
              "Functional settlement: a missing native movement bridge refuses dispatch and restores loaded goods")),
          "dispatch debits cargo, moves the real carrier as its owner and refunds refused movement")
    check("Stage 67 cargo can be lost on the road",
          "public const float AmbushShare = 0.30f;" in trade_src
          and "if (mine == null || mine.Members <= 0)" in trade_src
          and "string.Equals(who, c.Target, StringComparison.Ordinal)" in trade_src,
          "rivals and hordes take a cut; the receiver's escort does not")
    check("Stage 67 convoys are part of the save",
          "public List<NetTrade.Convoy> Convoys;" in coop_src
          and "Convoys = NetTrade.Export()" in coop_src
          and "NetTrade.Import(paper.Convoys);" in coop_src
          and verified("Stage 67 convoys survive a save and a reload"),
          "goods in transit belong to neither purse, so they need their own record")

    # ---- Stage 68: war aims, shared orders and the tabbed hub -------------------
    war_src = (MOD / "src" / "NetWar.cs").read_text(encoding="utf-8")
    obj_src = (MOD / "src" / "NetObjective.cs").read_text(encoding="utf-8")
    check("Stage 68 holding an enemy HQ takes it",
          "public const float CaptureSeconds = 300f;" in war_src
          and "NetBases.Capture(key, holder)" in war_src
          and "public static bool Capture(string key, string newOwner)" in bases_src
          and verified("总部争夺：先交接真实仓库和消费者再改属主并准确通知旧主人")
          and verified("总部争夺：原生拒绝转移唯一库房时保留属主和钱包且不记功"),
          "a siege needs an enemy who is not at peace, standing there, for five minutes")
    check("Stage 68 walking away abandons the siege",
          verified("Stage 68 walking away resets the siege"),
          "pressure resets the moment nobody is standing on the ground")
    check("Stage 68 hostile acts are scored",
          "public static void Award(string owner, int points)" in war_src
          and "NetWar.Award(raider, 6)" in patches_src
          and "NetWar.Award(who, 8)" in trade_src,
          "raids and ambushes both count; the horde does not")
    check("Stage 68 the shared order grows with the room and pays everyone",
          "public static float GoalFor(int seats)" in obj_src
          and "List<string> owners = NetPeerRegistry.ActiveOwners();" in obj_src
          and "public static string Contribute(string owner, float amount)" in obj_src
          and "NetObjective.Tick(GameBridge.Day * 24 + GameBridge.Hour" in patches_src,
          "a goal four players finish by accident is not a goal")
    check("Stage 68 the pause panel is a tabbed hub, not one long column",
          "private static readonly string[] TabNames" in pausemenu
          and "private static void BuildRoom(object panel)" in pausemenu
          and "private static void BuildPlayers(object panel)" in pausemenu
          and "private static void BuildTrade(object panel)" in pausemenu
          and "private static void BuildAdmin(object panel)" in pausemenu
          and verified("UI consolidation: the selected peer has relation and host moderation actions")
          and "private static void BuildChat(object panel)" in pausemenu,
          "overview / players with diplomacy / trade / admin / chat, each built on demand")
    check("Stage 68 the layout oracle checks every tab body",
          all(room_geometry.values()),
          "tab contents are where the layout actually lives now")

    # ---- Stage 68: war aims, shared orders and the tabbed hub -------------------
    war_src = (MOD / "src" / "NetWar.cs").read_text(encoding="utf-8")
    obj_src = (MOD / "src" / "NetObjective.cs").read_text(encoding="utf-8")
    check("Stage 68 holding an enemy HQ takes it",
          "public const float CaptureSeconds = 300f;" in war_src
          and "NetBases.Capture(key, holder)" in war_src
          and "public static bool Capture(string key, string newOwner)" in bases_src
          and verified("总部争夺：先交接真实仓库和消费者再改属主并准确通知旧主人")
          and verified("总部争夺：原生拒绝转移唯一库房时保留属主和钱包且不记功"),
          "a siege needs an enemy who is not at peace, standing there, for five minutes")
    check("Stage 68 walking away abandons the siege",
          verified("Stage 68 walking away resets the siege"),
          "pressure resets the moment nobody is standing on the ground")
    check("Stage 68 hostile acts are scored",
          "public static void Award(string owner, int points)" in war_src
          and "NetWar.Award(raider, 6)" in patches_src
          and "NetWar.Award(who, 8)" in trade_src,
          "raids and ambushes both count; the horde does not")
    check("Stage 68 the shared order grows with the room and pays everyone",
          "public static float GoalFor(int seats)" in obj_src
          and "List<string> owners = NetPeerRegistry.ActiveOwners();" in obj_src
          and "public static string Contribute(string owner, float amount)" in obj_src
          and "NetObjective.Tick(GameBridge.Day * 24 + GameBridge.Hour" in patches_src,
          "a goal four players finish by accident is not a goal")
    check("Stage 68 the pause panel is a tabbed hub, not one long column",
          "private static readonly string[] TabNames" in pausemenu
          and "private static void BuildRoom(object panel)" in pausemenu
          and "private static void BuildPlayers(object panel)" in pausemenu
          and "private static void BuildTrade(object panel)" in pausemenu
          and "private static void BuildAdmin(object panel)" in pausemenu
          and verified("UI consolidation: the selected peer has relation and host moderation actions")
          and "private static void BuildChat(object panel)" in pausemenu,
          "overview / players with diplomacy / trade / admin / chat, each built on demand")
    check("Stage 68 the layout oracle checks every tab body",
          all(room_geometry.values()),
          "tab contents are where the layout actually lives now")

    # ---- Stage 69: cooperative default, independent targets --------------------
    check("Stage 69 rooms start at peace and war is explicit",
          "private static readonly HashSet<string> WarPairs" in pact_src
          and "return !CanFight(a, b);" in pact_src
          and verified("Diplomacy cache: a new room has no relations from the prior world")
          and verified("Diplomacy cache: a newly accepted alliance immediately participates in defense")
          and "changed = WarPairs.Add(key);" in pact_src
          and "public static bool AtPeace { get { return WarPairs.Count == 0; } }" in pact_src,
          "saved pairs are wars, not truces: co-op needs no setup")
    check("Stage 69 trade and war targets are chosen separately",
          verified("Room audit: diplomacy uses its confirmed player without replacing the trade recipient"),
          "buying from somebody must never change who you are at war with")

    check("Stage 69 the room ends the way the base game ends it",
          "GoalDays" not in (MOD / "src" / "NetEnding.cs").read_text(encoding="utf-8")
          and "NetEnding.Track(GameBridge.Day, NetObjective.Completed)" in patches_src
          and "NetEnding.OnEnd = " not in patches_src
          and "HandleHqFallenPrefix" in (MOD / "src" / "NetBasesPatches.cs").read_text(encoding="utf-8"),
          "a self-made 21-day victory had replaced the game's own ending")
    check("Stage 69 named events are visible in the room history",
          all(verified(name) for name in (
              "UI room events: a named room event reaches the host message history exactly once after reapply",
              "UI room events: the message detail retains the actor, victim and exact cargo",
              "UI room events: the guest wire receive exposes the named raid in message history",
              "UI room events: changing rooms clears the prior room event history and unread count",
              "UI room events: bridge teardown stops recording while retaining another event consumer"))
          and "NetEvents.Emit(NetEvents.Ambush, c.RaiderOwner" in patches_src,
          "host emit and guest receive expose full actor/victim details through the native message page")

    check("Stage 69 the room ends the way the base game ends it",
          "GoalDays" not in (MOD / "src" / "NetEnding.cs").read_text(encoding="utf-8")
          and "NetEnding.Track(GameBridge.Day, NetObjective.Completed)" in patches_src
          and "NetEnding.OnEnd = " not in patches_src
          and "HandleHqFallenPrefix" in (MOD / "src" / "NetBasesPatches.cs").read_text(encoding="utf-8"),
          "a self-made 21-day victory had replaced the game's own ending")
    check("Stage 69 active sieges refresh in the hub",
          verified("Stage 69 both sides can see the siege and its number")
          and verified("Guest flow: open trade and relations labels refresh as authoritative progress changes"),
          "live siege progress remains visible in the overview as authoritative state changes")

    check("Stage 69 each standing base gets its own wave quota",
          "public static float AmountMultiplier(int seats, int bases)" in diff_src
          and "amountMult" in diff_src
          and "return alive[slot];" in bases,
          "splitting one wave made big rooms safer; now the wave is duplicated per base")

    check("Stage 69 districts form a ring and suppliers remain available in trade details",
          "public static District PartnerFor(District d)" in region_src
          and "public static string TradeHintLine(string owner)" in region_src
          and "NetRegions.TradeHintLine(MySeat == null ? null : MySeat())" in pausemenu
          and verified("Stage 69 the hint names the district and the player who has it"),
          "a shortage names the supplier district and the seated player who owns it")
    check("Stage 69 convoys carry a drafted cargo and a chosen escort",
          "public static string Dispatch(string owner, string target," in trade_src
          and "int escort, ushort cmdId" in cmd_src
          and verified("UI management: trade resource and carrier choices are direct list controls"),
          "the player picks what goes in the carts and which squad walks with it")

    # ---- Stage 70: native UI material skin ---------------------------------------
    skin_src = (MOD / "src" / "NativeSkin.cs").read_text(encoding="utf-8")
    check("Stage 70 the skin layer is reflection-only",
          "public static class NativeSkin" in skin_src
          and "UnityEngine.UI.Image" not in skin_src.replace('"UnityEngine.UI.Image"', '')
          and "object _font;" in skin_src
          and "Component.GetComponent(Type) via reflection" in skin_src,
          "no uGUI/TMP/Color/Sprite type in a signature: the offline host compiles too")
    check("Stage 70 material is captured from a live native menu",
          "NativeSkin.Capture(menu)" in pausemenu
          and "NativeSkin.Capture(menu)" in menu
          and "FindMember(menuButton, \"buttonText\")" in skin_src
          and "FindMember(graphic, \"sprite\")" in skin_src,
          "sprite/font/tints come off settingsBtn, not an external prefab that cannot load")
    check("Stage 70 a borderless sprite is never sliced",
          "private static float BorderVertical(object sprite)" in skin_src
          and "private static bool SlicingSafe(object image, float borderV)" in skin_src
          and "_buttonBorderV = BorderVertical(_buttonSprite)" in skin_src
          and "sliced ? \"Sliced\" : \"Simple\"" in skin_src,
          "no border -> never slice; a thin control whose height cannot fit the border also stays Simple")
    check("Stage 70 plain menu tints and dialogue states survive without a sprite",
          ui_verified("Native skin: a flat menu image retains the initialized tint across repeated opens")
          and ui_verified("Native skin: dialog buttons use the complete native tint states without copying commands")
          and ui_verified("Native skin: local answer buttons accept flat tints and exclude command icons"),
          "the native menu and decision buttons use different colors and interaction states")
    check("Stage 70 destroyed (fake-null) assets are detected and re-captured",
          "private static bool Alive(object o)" in skin_src
          and "public static bool Ensure(object nativeMenu)" in skin_src
          and "NativeSkin.Ensure(__instance)" in pausemenu
          and "NativeSkin.Ensure(__instance)" in menu
          and ('TryTransportCleanup("native skin", NativeSkin.Reset);' in patches_src
               or any(l.strip() == "NativeSkin.Reset();" for l in patches_src.split("\n"))),
          "Unity overloads == so a scene-changed object is C# non-null but engine-dead")
    check("Stage 70 a thin button never lets the nine-slice eat its label",
          "return h >= borderV + 8f;" in skin_src
          and "SlicingSafe(image, _buttonBorderV)" in skin_src,
          "vertical border + 8px of middle is required before slicing a control")
    check("Stage 70 both menu extensions borrow the native font",
          verified("UI art: MenuInject labels use a live native font after a scene change")
          and verified("UI art: NetMenus labels use a live native font after a scene change"),
          "CJK text uses the game's own TMP asset")
    check("Stage 70 buttons, cards and inputs are skinned in both panels",
          "NativeSkin.SkinButtonImage(image)" in pausemenu
          and "NativeSkin.SkinButtonImage(" in title_ui
          and "NativeSkin.SkinPanelImage(img)" in pausemenu
          and "NativeSkin.SkinPanelImage(" in title_ui
          and "NativeSkin.SkinInputImage(" in menu
          and "NativeSkin.SkinInputImage(image)" in pausemenu,
          "both UI routes apply the live game skin")
    check("Stage 70 input styling preserves independent editing and callbacks",
          ui_verified("Native skin: native input graphics, font and caret never import the source draft or listeners")
          and all("NativeSkin.StyleInput(input)" in source for source in (menu, pausemenu)),
          "native field visuals must not take ownership of edits")
    check("Stage 70 native UI assets fit their actual rectangles",
          ui_verified("Native skin: the load window background takes priority over the menu column")
          and verified("UI art: main-menu input skins use the final control height before nine-slicing")
          and verified("UI art: large native panel skins slice using the final panel geometry")
          and verified("UI art: small native button skins evaluate slicing against their final height"),
          "sliced windows and compact controls use their final dimensions")
    # ---- Stage 71: native UI tree mounting ----------------------------------------
    mount_src = (MOD / "src" / "NativeMount.cs").read_text(encoding="utf-8")
    check("Stage 71 panels grow the game's own UI tree",
          ui_verified("Room UI: the panel mounts on the native pause canvas and fits its logical viewport")
          and all("NativeMount.Mount(GetTransform(_root), _setParent," in src for src in (menu, pausemenu)),
          "a child of panelsParent inherits native canvas order, scaler and raycaster")
    check("Stage 71 mounting leaves the native child-panel state machine alone",
          not any("_isChildPanelOpen" in line or "ShowChildPanel" in line
                  for line in mount_src.splitlines() if not line.lstrip().startswith("//")),
          "touching the game's flag would make its settings window fight our panel")
    check("Stage 71 the native menu remembers its live instance",
          "NativeMount.Remember(__instance)" in pausemenu
          and "NativeMount.Remember(__instance)" in menu
          and "GameBridge.Alive(o)" in mount_src
          and ui_verified("UI art: a rebuilt main menu inherits native scaling and pointer routing"),
          "every menu wake refreshes the reference; a destroyed one is not reused")
    check("Stage 71 native mount keeps our panel above the menu column",
          'rootTransform.GetType().GetMethod("SetAsLastSibling")' in mount_src
          and "last.Invoke(rootTransform, null)" in mount_src,
          "otherwise the native button list can cover the co-op controls")
    check("Stage 71 no mod window floats above the game's own popup layer",
          not any(token in src for src in (title_ui, pausemenu)
                  for token in ('"UnityEngine.Canvas"', '"UnityEngine.UI.CanvasScaler"',
                                '"UnityEngine.UI.GraphicRaycaster"', '"ScreenSpaceOverlay"'))
          and ui_verified("Room popup: a missing native owner leaves no floating room")
          and ui_verified("UI art: a missing title owner leaves no floating lobby"))
    check("Stage 71 restoring a missing owner restores room interaction",
          ui_verified("Room popup: a recovered native owner mounts the room without a private canvas"))
    check("Stage 71 the title window can share the button column's native parent",
          ui_verified("UI art: title lobby uses the native menu panel parent when panelsParent is absent"))
    check("Stage 71 the connection retains an exit while the menu is missing",
          ui_verified("Room popup: a missing connection menu still offers a native exit"))
    check("Stage 71 an expired recovery action cannot cancel another connection",
          ui_verified("Room popup: retry restores connection progress and retires the old exit action"))
    check("Stage 71 native story windows take precedence over room actions",
          ui_verified("Room popup: an unrelated native story receives the same precedence")
          and ui_verified("Room UI: the native story blocks a click on the review entry underneath"))
    check("Stage 71 Esc returns to the native pause menu",
          ui_verified("Room UI: Esc first closes the room page and leaves the native pause menu in control"))
    check("Stage 71 native HQ selection has an unobstructed map",
          ui_verified("Room UI: entering native HQ selection can clear both modal and pause layers"))
    check("Stage 71 native scaling respects ultrawide logical height",
          ui_verified("UI art: a 32-by-9 screen keeps the entire co-op panel inside the viewport"))
    check("Stage 71 mount state is reset on teardown",
          "TryTransportCleanup(\"native mount\", NativeMount.Reset);" in patches_src
          or "NativeMount.Reset();" in patches_src,
          "a reload must forget the old menu reference")

    runner_src72 = (MOD / "src" / "ModPack.cs").read_text(encoding="utf-8")
    # ---- Stage 72: main-menu entry follows the multiplayer switch -----------------
    check("Stage 72 the menu entry obeys Multiplayer.Enabled",
          "public static int Apply(bool enabled)" in menu
          and "if (!enabled) { ModPackLog.Info(\"menu inject skipped: multiplayer disabled\"); return 0; }" in menu
          and "MenuInject.Apply(coopOn)" in runner_src72,
          "off means no patch at all")
    check("Stage 72 the coop entry stays reachable after choosing 单机",
          "bool coopOn = true;" in runner_src72
          and "coopOn = _config != null && _config.Multiplayer != null" not in runner_src72,
          "hiding the entry after 单机 left modpack.json as the only way back")
    check("Stage 72 disabling removes only the owned entry",
          verified("UI title lobby: a retired entry cannot reopen the lobby")
          and verified("Native entry MenuInject: original settings action remains independent after unload"),
          "callbacks from retired entries cannot reopen the lobby")
    check("Stage 72 settings stay independent and the borrowed row returns to the game on unload",
          verified("UI title lobby: an owned entry binds once and leaves the native button intact")
          and verified("Title entry: unload returns the localized hidden row and retires the old click"),
          "a retired listener must not open multiplayer or forward the click to feedback")
    check("Stage 72 Apply() keeps the old implicit-on entry point",
          "public static int Apply()" in menu and "return Apply(true);" in menu,
          "existing callers and tests that patch unconditionally still work")

    # ---- Stage 73: player-visible defects fixed after the full audit ---------------
    events_src = (MOD / "src" / "NetEvents.cs").read_text(encoding="utf-8")
    contracts_src = (MOD / "src" / "Contracts.cs").read_text(encoding="utf-8")
    diag_src = (MOD / "src" / "NetDiag.cs").read_text(encoding="utf-8")
    sync_src = (MOD / "src" / "NetSync.cs").read_text(encoding="utf-8")
    treasury_src73 = (MOD / "src" / "NetTreasury.cs").read_text(encoding="utf-8")
    obj_src73 = (MOD / "src" / "NetObjective.cs").read_text(encoding="utf-8")
    discovery_src = (MOD / "src" / "NetDiscovery.cs").read_text(encoding="utf-8")
    panel_src = (MOD / "src" / "NativePanelInject.cs").read_text(encoding="utf-8")

    check("Stage 73 diplomacy executes the confirmed relation even after a concurrent change",
          verified("Room audit: a ceasefire confirmation never declares war after the other player makes peace")
          and verified("Room audit: a declaration confirmation never makes peace after the other player starts a war"),
          "the confirmed target state must stay fixed while the native dialog is open")
    check("Stage 73 a scene change re-arms the pause menu button",
          "object live = _placedClone != null ? _placedClone : _pendingClone;" in pausemenu
          and "_placedClone = _pendingClone;" in pausemenu
          and any(l.strip() == "_hasButton = false;" for l in pausemenu.split("\n")),
          "the liveness check used a field that placement had already cleared, so the "
          "button was re-injected every three seconds in the live log")
    check("Stage 73 guests receive and can contribute to the shared order",
          "public static void ApplyRemote(" in obj_src73
          and any(l.strip().startswith("NetObjective.ApplyRemote(s.ObjId, s.ObjResource")
                  for l in patches_src.split("\n"))
          and "public int ObjId;" in cmd_src
          and ".I32(s.ObjId).Text(s.ObjResource ?? \"\")" in cmd_src,
          "a guest's Current stayed null, so 捐 computed 'already full' and never sent")
    check("Stage 73 every seat's purse is saved, not just the active one",
          "foreach (KeyValuePair<string, Seat> kv in Purses)" in treasury_src73
          and any(l.strip() == "WritePurse(Path.Combine(directory, SeatPurseFile(kv.Key)), kv.Key);"
                  for l in treasury_src73.split("\n"))
          and "foreach (string path in Directory.GetFiles(directory, \"purse.*.txt\"))" in treasury_src73,
          "one purse.txt only ever described the current seat; reload reset the others")
    check("Stage 73 a host-side success is not reported as a refusal",
          "return ok ? null : detail;" in patches_src,
          "returning the success token made the host read 'convoy sent' instead of the Chinese notice")
    check("Stage 73 a full room is not flagged as a self-check failure",
          "Ok = NetPeerRegistry.ActiveCount > 0," in diag_src,
          "Full is the healthy end of capacity, not a fault")
    check("Stage 73 the chore reward names the supply it actually gave",
          "private static string RewardTextFor(string resource, float amount)" in contracts_src
          and "RewardTextFor(RewardResourceFor(kind), s.RewardAmount)" in contracts_src,
          "'多了 N 份补给' left the player guessing which resource arrived")
    check("Stage 73 a returning convoy reads as returning",
          'item.Detail == "回程带货"' in events_src
          and "的车队回程了" in events_src,
          "the return leg delivers home; reusing the outbound line sent everyone to the buyer")
    check("Stage 73 the seat row does not claim to be the room code",
          '"正在分配"' in pausemenu
          and verified("UI art: the room identity row fits a long player name and its milestone")
          and '"房间号：未知"' not in pausemenu,
          "the null-seat branch once printed 房间号：未知 on the seat row")
    check("Stage 73 the status row survives scene changes without a stale reference",
          verified("HUD visual: a paused clock hover reads the latest status without touching another trigger")
          and verified("HUD visual: native tooltip identity survives each show"),
          "the old row held a destroyed object reference and stopped updating after a scene change; "
          "the official tooltip is read from the live panel instance on every refresh")
    check("Stage 73 a truncated building diff is carried, not lost",
          verified("建筑持续同步：一千座建筑突发更新分批送达且不被队列上限永久丢弃")
          and verified("建筑持续同步：排队期间的完工和拆除仍保留最终状态"),
          "large bursts drain fairly while completion and removal retain their final state")
    check("Stage 73 a convoy remembers who ambushed it across a save",
          "RaiderOwner = c.RaiderOwner," in trade_src,
          "RaiderOwner was the only Convoy field the export dropped")
    check("Stage 73 leaving a room clears the room-level verdict",
          "NetEnding.Reset();" in patches_src,
          "a finished room never ended again in the same process")
    check("Stage 73 the LAN room list is safe across threads",
          "private readonly object Gate = new object();" in discovery_src
          and "lock (Gate)" in discovery_src,
          "the scan thread wrote the Dictionary while the UI thread enumerated it")
    check("Stage 73 LAN discovery tracks timed-out workers and rejects retired scans",
          "_retiredBeaconWorkers" in discovery_src
          and "_retiredScanWorkers" in discovery_src
          and "StopWorkers(workers, 500);" in discovery_src
          and "AddScannedPeer(peer, UnityLikeTime(), worker.Generation);" in discovery_src
          and "if (generation != _scanGeneration) return;" in discovery_src,
          "reset must not lose a slow worker or let it repopulate the next room list")

    # ---- Stage 74: the seven deferred audit items --------------------------------
    hud_src = (MOD / "src" / "ModPackHud.cs").read_text(encoding="utf-8")
    build_src = (MOD / "src" / "NetBuild.cs").read_text(encoding="utf-8")
    adopt_src = (MOD / "src" / "NetAdopt.cs").read_text(encoding="utf-8")
    session_src74 = (MOD / "src" / "NetSession.cs").read_text(encoding="utf-8")
    cfg_json = (MOD / "config" / "modpack.json").read_text(encoding="utf-8")

    check("Stage 74 multiplayer ships enabled so a fresh install can find the entry",
          "public bool Enabled = true;" in patches_src
          and '"Enabled": true' in cfg_json
          and "menu inject skipped: multiplayer disabled" in menu,
          "entry gated on the switch + switch shipped off = no entry at all")
    check("Stage 74 peer-left cleanup runs on the main thread",
          "Queue<Action> _mainThreadWork" in patches_src
          and "lock (MainThreadWorkGate)" in patches_src
          and "Post(delegate { HandlePeerLeft(s, reason); });" in patches_src
          and "private static void HandlePeerLeft(NetSession s, string reason)" in patches_src
          and "DrainMainThreadWork();" in patches_src,
          "the socket read loop used to run registry/base/Leave inline, touching Unity off-thread")
    check("Stage 74 a failed site start removes the structure it created",
          "TryDestroyStructure(structure);" in build_src
          and "private static void TryDestroyStructure(object structure)" in build_src,
          "a throw after CreateStructure left an untracked building on the map")
    check("Stage 74 adopt resolves the controller before touching the building",
          source_precedes(adopt_src, "GameBridge.Resolve(\"Controllers.AdaptController\")",
                        "NetBuild.AttachPurse(building)"),
          "a missing controller was discovered after the purse had been injected")
    check("Stage 74 the chore hint no longer promises a claim",
          "奖励已经进库房" in contracts_src
          and "按住 Alt 按 1 收下" not in contracts_src,
          "the payout is automatic; the old hint told the player to collect it")
    check("Stage 74 a held status line survives the routine refresh",
          "public static bool StatusHeld" in hud_src
          and "&& !ModPackHud.StatusHeld" in runner_src72
          and "ModPackHud.SetStatus(updateWarning, 25f);" in runner_src72,
          "the update warning was overwritten within 30 frames, before the HUD existed")
    check("Stage 74 the decoy verb is announced once, as a button",
          "DecoyHintTick();" in patches_src
          and "在小队面板点击诱饵并在地图上放置" in patches_src
          and "Alt+D：" not in patches_src,
          "the feature worked but nothing ever told the player the verb existed")
    check("Stage 74 the reserved strike verb answers explicitly",
          "这个指令还没开放" in cmd_src
          and "public static NetMessage EncStrike" not in cmd_src,
          "an encoder nobody called plus a host resolver hard-wired to null")
    check("Stage 74 a save is announced to the guests",
          verified("Coop native save notices: saving begins on every guest before native work")
          and verified("Coop native save notices: asynchronous success ends on the next main-thread drain")
          and verified("Coop native save notices: overlapping saves announce once and remain active after the later save finishes first")
          and verified("Coop native save notices: the last overlapping completion ends the shared notification once")
          and verified("Coop native save notices: failure without a target ends exactly once")
          and verified("Coop native save notices: a faulted native task without a saved signal still ends on the main thread")
          and verified("Coop native save notices: a cancelled native task without a saved signal still ends on the main thread")
          and verified("Coop native save notices: immediate task success without a saved signal still releases its notification")
          and verified("Coop native save notices: task observation without a pending save cannot send a notification")
          and verified("Coop native save notices: a queued completion from a closed room cannot enter a new room")
          and verified("Coop native save notices: a non-host never broadcasts save activity")
          and "房主正在存档" in patches_src
          and "public static NetMessage EncSaveNotice(bool begin)" in session_src74,
          "native save boundaries announce on the main thread, aggregate overlapping work, and discard closed-room completions")
    check("Stage 74 a guest with a different city requests the host world",
          "if (_cityOffered && OnCityInfo != null)" in session_src74
          and "LoadCity(s.OfferedTx, s.OfferedTy, s.OfferedZoom)" in patches_src,
          "a joining player must load the authoritative city instead of entering the old map")
    check("Stage 74 the menu click handler binds once per button instance",
           verified("UI title lobby: an owned entry binds once and leaves the native button intact"),
          "AddClickListener appended one more handler on every menu open")
    check("Stage 74 the ambush hook is only installed when it can fire",
          "if (section.HitLocations && getDamage != null)" in combat_src,
          "the postfix returns early without HitLocations, so the ambush knob was dead")

    # ---- Stage 75: native new game and saved-game hosting ---------------------
    check("Stage 75 hosting takes the corresponding native route",
           verified("UI title lobby: hosting reaches the native city picker and private native load path"),
           "both choices use the same handlers as the game's own menu")
    check("Stage 75 a missing native picker preserves the lobby and explains the failure",
           verified("UI title lobby: unavailable native picker leaves an actionable error and an open lobby"),
           "the title lobby cannot disappear before the next screen is available")
    check("Stage 75 a cancelled picker cannot host an unrelated game",
           verified("UI title lobby: cancelling native selection cannot host an unrelated game"),
           "closing a native picker must clear its pending host intention while an accepted save still opens a room")

    check("Stage 62 an offline UI layout oracle exercises pointer guards",
          verified("Room UI: ending a session retires its interactive view immediately")
          and verified("Room UI: navigation changes the body without recreating the room shell"),
          "the room fixture checks active controls as well as geometry")
    check("Stage 51 session open is guarded against double-firing",
          verified("Multi-room: repeated hosting explains the current room instead of silently queuing")
          and verified("Multi-room: an active room refuses configuration that pretends to switch rooms"),
          "active-room requests refuse before changing configuration or queuing a second room")
    session_src = (MOD / "src" / "NetSession.cs").read_text(encoding="utf-8")
    check("Stage 52 the welcome handshake carries the host city",
          "SetCity" in session_src and "I32(_cityTx).I32(_cityTy).I32(_cityZoom)" in session_src
          and "OnCityInfo" in session_src,
          "guest learns Tx/Ty/Zoom before it has a map of its own")
    check("Stage 52 a mapless guest waits and an incompatible city is auto-loaded",
          "if (_mapFingerprint == 0" in session_src
          and "_loadingCity = true" in session_src
          and "LoadCity(s.OfferedTx, s.OfferedTy, s.OfferedZoom)" in patches_src,
          "fingerprint 0 means waiting to load; an existing different map is replaced by the host world")
    check("Stage 52 the auto-load call cannot be short-circuited",
          verified("Guest city: the queued host load starts exactly once after the prior transition")
          and verified("Guest city: matching initialized map requests one authoritative baseline p=1")
          and verified("Guest city: an unaccepted load preserves the existing solo world no-start"),
          "execute accepted, deferred and refused native loads instead of matching a particular if statement")
    check("Stage 52 the guest auto-loads the offered city, no hand-picking",
          "OnHostCityOffered" in patches_src and "LoadTileWithConfiguration" in patches_src
          and "s.OnCityInfo +=" in patches_src,
          "join from menu -> host city -> loader -> matching fingerprint")
    disc = (MOD / "src" / "NetDiscovery.cs").read_text(encoding="utf-8")
    check("Stage 53 rooms are discovered on the LAN, not typed in",
          "EncodeBeacon" in disc and "DecodeBeacon" in disc
          and "0x49465A31" in disc and "EnableBroadcast" in disc
          and "NetDiscovery.StartScan();" in title_ui
          and verified("UI title lobby: reopened direct mode keeps its selected tab and LAN discovery affordance"),
          "host broadcasts, guest lists; magic rejects stray datagrams")
    check("Stage 53 stale rooms expire and distinct endpoints remain visible",
          verified("Stage 53 a host that stops broadcasting disappears")
          and verified("Multi-room: LAN rooms on distinct ports of one host do not overwrite each other"),
          "a fresh endpoint replaces itself; another port belongs to another room")
    check("Stage 53 discovery is optional - the manual IP field stays",
           verified("UI title lobby: manual address stays available without a LAN beacon and parses an explicit port")
           and verified("UI title lobby: reopened direct mode keeps its selected tab and LAN discovery affordance"),
          "a firewall that drops broadcast never blocks play")
    ver = (MOD / "src" / "VersionGuard.cs").read_text(encoding="utf-8")
    check("Stage 54 a game update is reported, never silent",
          "VersionChanged" in ver and "MissingSpines" in ver
          and "game-version.txt" in ver and "game update check:" in ver,
          "version stamp + spine probe -> one plain warning")
    check("Stage 54 the guard probes the spines the mod cannot live without",
          all(s in ver for s in ("Gameplay.Units.Characters.Character",
                                 "Gameplay.Rebuilding.Structure",
                                 "Controllers.HqController", "Controllers.StockroomsController",
                                 "Data.Building.BuildingsDatas", "Controllers.Time.TimeController")),
          "character / structure / HQ / stockroom / catalogue / time")
    check("Stage 54 the character spine names the real (plural) namespace",
          '"Gameplay.Units.Characters.Character"' in ver,
          "the singular form reported 人物 as missing on every single launch")
    check("Stage 54 the guard runs at startup and shows the result",
          "VersionGuard.Check(ModPackConfig.ConfigDirectory)" in patches_src
          or "VersionGuard.Check(" in (MOD / "src" / "ModPack.cs").read_text(encoding="utf-8"),
          "called from ApplyAll, surfaced through the HUD status line")
    check("Stage 55 the config panel can actually be clicked",
          ui_verified("UI art: a rebuilt main menu inherits native scaling and pointer routing")
          and ui_verified("UI title lobby: clickables have a target graphic and centered non-raycast captions"),
          "the native menu owns input routing and each control has its own hit area")
    check("Stage 55 both panels close with Esc",
          "TickInput()" in menu and "KeyCode.Escape" in menu
          and "MenuInject.TickInput();" in patches_src
          and "KeyCode.Escape" in pausemenu,
          "typing an IP must not fire orders; Esc is the universal close")
    check("Stage 55 no HUD canvas overlaps the vanilla status row",
          "Rect(" not in hud and "ScreenSpaceOverlay" not in hud
          and "public static string Combine()" in hud,
          "there is no mod canvas at all, so nothing can sit on vanilla UI")
    check("Stage 55 a dropped session says so instead of freezing",
          "联机已断开" in patches_src and "PlainReason" in patches_src
          and "_detachedUntil" in patches_src,
          "the HUD used to keep showing 联机中 after the peer left")
    check("Stage 55 order feedback exists on both ends",
          verified("殖民地回归：房主拒绝后仍能重新选择并提交")
          and verified("殖民地回归：房主确认且自己的总部已同步后完成原生流程"),
          "a native confirmation remains pending until host approval and base ownership arrive")
    check("Stage 55 a new guest is told what to do",
          verified("殖民地回归：进图和基地表齐备后自动打开一次原生选总部"),
          "native selection opens once; no dependence on a hidden tooltip")
    perf = (MOD / "src" / "NetPerf.cs").read_text(encoding="utf-8")
    bridge = (MOD / "src" / "GameBridge.cs").read_text(encoding="utf-8")
    delta = (MOD / "src" / "NetDelta.cs").read_text(encoding="utf-8")
    check("Stage 56 hosting cost is measured, not assumed",
          "NetPerf.Begin();" in patches_src and "NetPerf.End(\"广播\")" in patches_src
          and "NetPerf.End(\"建筑同步\")" in patches_src
          and "\"同步开销\"" in diag,
          "four hot paths timed, reported on Alt+J")
    check("Stage 56 container lookups are cached, not resolved per call",
          "ResolveUncached" in bridge and "ClearResolveCache" in bridge
          and "Resolved.TryGetValue(wanted, out cached) && ResolvedAt.TryGetValue(wanted, out at)"
              in bridge
          and "&& now - at < ResolveTtlSeconds)" in bridge,
          "the cache branch must actually be taken, not shadowed by a dead guard")
    check("Stage 56 dead units no longer accumulate forever",
          "CompactEveryTicks" in delta and "public List<int> Compact(" in delta
          and "_tick % CompactEveryTicks == 0" in delta,
          "the per-unit history used to keep every zombie of the whole run")
    check("Stage 56 a dead unit is announced, not left as a ghost marker",
          "List<int> gone = Compact(current);" in delta
          and "_goneBacklog.AddRange(gone)" in delta
          and "w.Var((uint)goneCount);" in delta
          and "for (int i = 0; i < gone && r.HasMore(); i++) _tracks.Remove(r.I32());" in delta,
          "a guest used to keep a blip for a unit that no longer exists")
    check("Stage 57 the guest world runs on the host clock, it is not frozen",
          "if (!NetClock.Bound && !NetFreeze.Freeze())" in patches_src
          and "NetClock.Follow(s.Day, s.Hour, s.Speed);" in patches_src
          and "FALLBACK ONLY" in (MOD / "src" / "NetFreeze.cs").read_text(encoding="utf-8"),
          "freezing is the clock-unavailable fallback, never the normal path")
    npi = (MOD / "src" / "NativePanelInject.cs").read_text(encoding="utf-8")
    check("Stage 58 status goes into the game's own clock tooltip",
          "ClockUI" in npi and "tooltipTriggerUI" in npi
          and '"SetDayTooltip"' in npi and '"UpdateClockText"' in npi
          and verified("HUD visual: native clock shows preserve the original trigger through failure and refresh"),
          "the clock already owns tooltip triggers; appending to them needs no new control")
    check("Stage 58 injection never breaks single player",
          "if (_bound) return 1;" in npi
          and "ModPackLog.VerboseInfo(\"native panel skipped:" in npi
          and "if (!_bound || __instance == null) return;" in npi,
          "no ClockUI / no tooltip surface -> silent fallback; the original tooltip stays intact")
    check("Stage 58 the status cache has one official consumer",
          "ModPackHud.ClockRows()" in npi
          and "public static void SetLine(string line)" in npi
          and "NativePanelInject.SetLine(" in patches_src,
          "status is written once and read once; no second self-drawn text that can drift")
    recruit = (MOD / "src" / "NetRecruit.cs").read_text(encoding="utf-8")
    check("Stage 59 recruiting uses the barracks, not a console cheat",
          "AddCreationRequestAtStructure" in recruit
          and "CreateSquadFromRequest" in recruit
          and "SquadCreatorModule" in recruit
          and 'GetMethod("SpawnSquadAt"' not in recruit
          and "_spawnAt" not in recruit,
          "workers, weapons and training time all come from the native pipeline")
    check("Stage 59 the free-spawn path is closed to players",
          "招小队已改为在兵营里训练" in cmd
          and "EncSquadCreate" not in patches_src,
          "no hotkey or menu path reaches SpawnSquadAt any more")
    check("Stage 59 you cannot train at someone else's barracks",
          verified("Recruit authority: a host cannot spend another player's HQ residents or equipment")
          and verified("Recruit authority: empty seats cannot queue training")
          and "这个兵营不是你的" in recruit
          and "d > 60f * 60f" in recruit,
          "ownership and reach are both checked before a request is queued")
    check("Stage 59 a trained squad answers to the barracks owner",
          "CreatedPostfix" in recruit and "OnSquadReady" in recruit
          and "NetLabor.Enlist(group)" in patches_src,
          "guest barracks -> guest corps, host barracks -> host")

    # Stage 60: the native "create squad" button IS the entry - no hotkey to learn
    check("Stage 60 training starts from the game's own button, not a hotkey",
          "AddCreationRequestAtStructure" in recruit
          and "AddRequestPrefix" in recruit
          and "Harmony.Patch(_addRequest" in recruit
          and "KeyCode.V" not in patches_src,
          "the guest clicks its barracks; the panel's button reaches the host")
    check("Stage 60 the guest never queues a request in its own world",
          "Never queue locally" in recruit
          and "return false;" in recruit
          and "this world does not own the workers" in recruit,
          "our world owns neither the workers nor the weapons, so the native call is blocked")
    check("Stage 60 the host's barracks is refused on the guest's screen",
          "owner != mine" in recruit and "public static Func<string> MySeat;" in recruit
          and "这个兵营不是你的，训练要在自己的兵营里" in recruit,
          "the fallback path can hand over the host's barracks; spending its workers is wrong")
    check("Stage 60 weapon, gear and skills survive the round trip",
          ".I32(weapon).I32(gear)" in cmd
          and "int[] skills" in cmd
          and "EncSquadRecruit(rx, rz, owner, weapon, gear, skills" in patches_src,
          "a guest squad is the one it asked for, not a house default")
    check("Stage 60 a skill the host lacks drops out, the order still goes",
          "BuildSkillList" in recruit and "SquadsConfig" in recruit
          and "_skillIdOf.GetValue(info, null)" in recruit,
          "an unknown skill id must not block training")

    # Stage 62: the UI layer's one sin - assuming a reflected surface and never reading
    # it back. Every bug on the live machine came from this: a component passed where a
    # GameObject was wanted, a RectTransform asked for GameObject.transform, a raw Font
    # written into TMP's font slot, a layout group overriding a hand-set position.
    menu62 = (MOD / "src" / "MenuInject.cs").read_text(encoding="utf-8")
    pause62 = (MOD / "src" / "NetMenus.cs").read_text(encoding="utf-8")
    npi62 = (MOD / "src" / "NativePanelInject.cs").read_text(encoding="utf-8")
    check("Stage 62 both menus accept a Transform where a GameObject may not be",
          "AsTransform(panel)" in menu62 and "AsTransform(panel)" in pause62
          and "private static object AsTransform(" in menu62
          and "private static object AsTransform(" in pause62,
          "menuPanel is a RectTransform; GameObject.transform on it threw InvalidCast")
    def both_entries(assertion):
        return all(verified("Native entry " + owner + assertion) for owner in ("MenuInject", "NetMenus"))

    check("Stage 62 both menus use the live template dimensions and artwork",
          both_entries(": native list dimensions and assets follow the settings button"),
          "the fixture uses a nonstandard size to detect hard-coded geometry")
    check("Stage 62 returning from the map picker restores the in-place multiplayer entry",
          verified("Title entry: returning from city selection reuses the original hidden menu row exactly once")
          and verified("UI title lobby: the owned entry opens and closes through button and Escape"),
          "the native new game action stays independent and returning adds no extra row")
    check("Stage 62 language changes keep the multiplayer row available",
          verified("Title entry: the native row opens only multiplayer after localization and releases its highlight")
          and both_entries(": original settings action remains independent after unload"),
          "localization must not expose the hidden feedback action")
    check("Stage 62 native placement and fallback preserve the correct coordinate space",
          both_entries(" layout: deferred placement stays in its owning list")
          and both_entries(" manual: manual placement preserves native anchor and pivot semantics"),
          "native list placement and manually positioned templates both work")
    check("Stage 62 both menus use the native TMP default if no template is available",
          all("NativeMenuEntry.DefaultFont()" in source and "MakeTmpFont" not in source
              and 'SetChecked(txt, "font"' in source for source in (menu62, pause62))
          and '"defaultFontAsset"' in pause62,
          "TMP font assets remain valid when switching scenes")
    check("Stage 62 a reflection write is read back and reported",
          "SetChecked" in menu62 and "SetChecked" in pause62
          and "did not take" in menu62 and "did not take" in pause62,
          "silent assignment failure stayed invisible until the screen showed boxes")
    check("Stage 62 the info board uses the game's own font, not a hand-loaded one",
          "DecisionPanel.ShowMessage" in patches_src
          and "SetCjkFont" not in patches_src,
          "official controls ship their own CJK font; no fallback list to maintain")
    # Awake runs before layout: the menu's RectTransform still reports 0x0 and a zero
    # position, so a coordinate computed there lands at the canvas origin - behind
    # everything. Placement must wait for a real size.
    check("Stage 62 placement waits for layout instead of computing at Awake",
          "TickPlace" in menu62 and "TickPlace" in pause62
          and "MenuInject.TickPlace()" in patches_src
          and both_entries(": zero-size native layout stays pending and invisible")
          and both_entries(": late native geometry completes the original pending entry"),
          "the button was created and then placed at world (0,-18)")

    harness_src = (TESTS / "RuntimeHarness.cs").read_text(encoding="utf-8")
    check("Stage 50 the pure layer is asserted in the harness",
          harness_src.count("Stage 50 ") >= 13,
          "registry, split, defeat, save/load and wire format covered")

    # Stage 51: main-menu injection for the in-game multiplayer panel
    menu = (MOD / "src" / "MenuInject.cs").read_text(encoding="utf-8")
    menu_cfg = (MOD / "src" / "NetMenuConfig.cs").read_text(encoding="utf-8")
    check("Stage 51 the real main menu is hooked, not a parallel menu",
          "UI.EscMenu.MenuCanvas" in menu and "settingsBtn" in menu
          and "NativeMenuEntry.Size(" in menu and "AwakePostfix" in menu,
          "the entry joins the real menu layout")
    check("Stage 51 both independent entries use the native menu state adapter",
          all("GoOf(template)" in source and "NativeButtonState.AttachMenu(" in source
              and "MakeGenericMethod(_goType)" not in source for source in (menu, pausemenu)),
          "MenuButton carries native settings and localization callbacks")
    # menuPanel is a RectTransform (a Transform subclass), not a GameObject. Asking it
    # for GameObject.transform threw InvalidCastException inside SetParent and the whole
    # injection died - twice, on both menus.
    check("Stage 51 the parent is accepted as either Transform or GameObject",
          "AsTransform(panel)" in menu and "AsTransform(panel)" in pausemenu
          and "private static object AsTransform(" in menu
          and "private static object AsTransform(" in pausemenu,
          "menuPanel is a RectTransform; no GameObject.transform on it")
    check("Stage 51 injection is idempotent and fails soft",
          "HasInjectedButton" in menu and "InjectExisting" in menu
          and menu.count("catch (Exception") >= 8,
          "no duplicate buttons; a missing UI type never breaks the vanilla menu")
    check("Stage 51 duplicate-button guard is actually called in AddButton",
          both_entries(": repeated template injection keeps exactly one wired entry in the actual list"),
          "repeated production injection must create exactly one working entry in the actual native list")
    check("Stage 51 the panel writes only the four documented keys",
          "mp[kv.Key] = JToken.FromObject(kv.Value)" in menu
          and "File.Replace(tmp, path, bak)" in menu
          and "ModPackBootstrap" in menu and "Reload" in menu,
          "mutations come from the pure layer, written atomically, then reloaded")
    check("Stage 51 pure config rules stay reflection-free and testable",
          "using UnityEngine" not in menu_cfg and "using Newtonsoft" not in menu_cfg
          and "public static bool ValidIp" in menu_cfg
          and "public static Dictionary<string, object> Mutations" in menu_cfg,
          "IP/port/role rules are asserted in the offline harness")
    check("Stage 51 the pure layer is asserted in the harness",
          harness_src.count("Stage 51 ") >= 10,
          "IP, port, role, mutations and key hints covered")

    # ---- Stage 76: the city picker's three artificial delays -------------------------
    # On this install CompilationVersionChecker.IsValid() is false (the folder is not under
    # steamapps/common and Infection Free Zone.exe.bak sits next to the exe), so the game
    # pays 10 s per map tile, 1 s x tile-count before the info panel, and cuts every server
    # to MaxRequests = 1. The layer must flip the two cached fields and skip the trim - and
    # must NOT touch IsValid() itself, which also gates analytics and the console.
    loadspeed76 = (MOD / "src" / "LoadSpeed.cs").read_text(encoding="utf-8")
    ls_lines = [l.strip() for l in loadspeed76.splitlines()]
    throttle_field76 = loadspeed76.split("private static FieldInfo ThrottleField(Type type)", 1)[1].split(
        "private static void DisableThrottle", 1)[0]
    disable_throttle76 = loadspeed76.split("private static void DisableThrottle", 1)[1].split(
        "private static bool LiveTarget", 1)[0]

    def ls_has(text):
        return any(l == text for l in ls_lines)

    check("Stage 76 the two cached throttle flags are flipped, not the global verdict",
          verified("Stage 76 a tile grid stops paying 10 s per tile")
          and verified("Stage 76 the stats pass stops paying 1 s per tile")
          and verified("Stage 76 with the option off vanilla timing stays")
          and 'FindType("CompilationVersionChecker")' not in loadspeed76,
          "IsValid() also gates analytics/console; forcing it would change far more")
    check("Stage 76 all three throttle consumers are bound by name",
          ls_has("Harmony.Patch(ctor, null, new HarmonyMethod(typeof(LoadSpeedPatches)")
          and ls_has("Harmony.Patch(awake, null, new HarmonyMethod(typeof(LoadSpeedPatches)")
          and ls_has("Harmony.Patch(validate, new HarmonyMethod(typeof(LoadSpeedPatches)"),
          "tile 10 s wait / stats 1 s x tiles / MaxRequests = 1")
    check("Stage 76 the off switch is a real off",
          ls_has("if (_s == null || !_s.FastCityPicker) return true;")
          and ls_has("if (_s == null || !_s.FastCityPicker) return;")
          and "keep every mirror and MaxRequests exactly as authored" in loadspeed76,
          "with the option off the postfixes must leave vanilla timing in place")
    check("Stage 76 the request cap is clamped, never trusted raw",
          "public static int ClampConcurrency(int requested)" in loadspeed76
          and "if (requested > 64) return 64;" in loadspeed76
          and "MaxDownloadTiles" in loadspeed76,
          "a typo in config must not open a hundred sockets")
    cfg76 = json.loads((MOD / "config" / "modpack.json").read_text(encoding="utf-8"))
    check("Stage 76 the shipped config exposes the picker switch",
          cfg76["LoadSpeed"].get("FastCityPicker") is True
          and cfg76["LoadSpeed"].get("CityPickerConcurrency") == 30,
          "default on for a normal install, 30 keeps the game's own concurrency")
    check("Stage 76 the harness asserts the flip and the off switch",
          harness_src.count("Stage 76 ") >= 7,
          "source shape alone would not catch a reflection write that silently fails")

    # ---- Stage 77: night raids survive a GameplayTime rewind ------------------------
    gameplay77 = (MOD / "src" / "GameplayPatches.cs").read_text(encoding="utf-8")
    g77_lines = [l.strip() for l in gameplay77.splitlines()]
    check("Stage 77 the raid clock re-anchors before any absolute-time comparison",
          any(l == "if (_lastSpawnTime >= 0f && (now < _lastSpawnTime || now < _lastRaidTime))"
              for l in g77_lines)
          and any(l == "_suppressUntil = -1f;" for l in g77_lines)
          and "Stage 77 a save rewind re-anchors" in harness_src,
          "an older save resets GameplayTime to 0; the stale cursor froze night raids for the session")

    # ---- Stage 78: the host load hook restores the co-op ledger ---------------------
    np78 = (MOD / "src" / "NetPatches.cs").read_text(encoding="utf-8")
    np78_lines = [l.strip() for l in np78.splitlines()]
    check("Stage 78 the host load hook restores the ledger, not the ban list twice",
          sum(1 for l in np78_lines if l == "NetAdmin.Load(AssetDir());") == 1
          and verified("Coop native load: world initialization clears old state and successful loading restores exactly once")
          and verified("Co-op persistence uses the loaded save directory and never falls back to a stale save or install-wide directory"),
          "restore the loaded save's ledger once while moderation remains install-wide")

    # ---- Stage 79: failed security seeding is retryable ------------------------------
    sec79 = (MOD / "src" / "SecuritySystem.cs").read_text(encoding="utf-8")
    s79_lines = [l.strip() for l in sec79.splitlines()]
    check("Stage 79 a failed hideouts probe is distinguishable from zero cleared lairs",
          all(line in s79_lines for line in (
              "if (controller == null) return -1;",
              "if (m == null) return -1;",
              "if (cleared >= 0)",
              "if (SecurityControl.LairsCleared != 0)"))
          and harness_src.count("Stage 79 ") >= 2,
          "0 is a valid saved count; only -1 may mean 'probe failed, retry next tick'")

    # ---- Stage 80: the remaining confirmed gameplay defects -------------------------
    s80 = {
        "infection": (MOD / "src" / "InfectionSystem.cs").read_text(encoding="utf-8"),
        "contracts": (MOD / "src" / "Contracts.cs").read_text(encoding="utf-8"),
        "decoy": (MOD / "src" / "DecoySystem.cs").read_text(encoding="utf-8"),
        "faction": (MOD / "src" / "FactionSystem.cs").read_text(encoding="utf-8"),
        "night": (MOD / "src" / "NightEvents.cs").read_text(encoding="utf-8"),
        "menus": (MOD / "src" / "NetMenus.cs").read_text(encoding="utf-8"),
        "patches": (MOD / "src" / "NetPatches.cs").read_text(encoding="utf-8"),
        "trade": (MOD / "src" / "NetTrade.cs").read_text(encoding="utf-8"),
        "regions": (MOD / "src" / "NetRegions.cs").read_text(encoding="utf-8"),
    }
    inf80_lines = [l.strip() for l in s80["infection"].splitlines()]
    check("Stage 80 first drug check uses the same floor as the rest",
          any(l == "NextDrugCheck = now + Mathf.Max(0.5f, s.DrugCheckHours)"
              for l in inf80_lines),
          "a 0.2h setting used to burn the first dose 2.5x early; the later check "
          "contains the same substring, so match the exact assignment")
    check("Stage 80 both resource-name helpers delegate to the canonical table",
          s80["trade"].count("return NetTreasury.Word(id);") == 1
          and "return NetTreasury.Word(id);" in s80["regions"],
          "substring matching called res_canned_food two different names")
    check("Stage 80 the contract title clamps the same value as the goal",
          'string n = Math.Max(1f, target).ToString("0");' in s80["contracts"],
          "title said 0 while the player still had to deliver 1")
    check("Stage 80 the decoy no longer promises hours it cannot pay for",
          "float hours = Mathf.Min(s.DurationHours, affordable);" in s80["decoy"]
          and "_hoursLeft = hours;" in s80["decoy"]
          and "ammoStock < s.AmmoPerHour * firstHours" in s80["decoy"],
          "8 rounds used to show 6.0 hours and stop after one; the starts now refuse "
          "up front when even the prepaid first segment is unaffordable")
    check("Stage 80 an unpaid faction concession is visible and costs no loyalty",
          "让步没成：" in s80["faction"]
          and "st.Loyalty = FactionMath.AfterConcede" in s80["faction"]
          and s80["faction"].index("让步没成：") < s80["faction"].index(
              "st.Loyalty = FactionMath.AfterConcede"),
          "the failure branch returns before the loyalty gain")
    night = s80["night"]
    failure_start = night.find("if (!ok)")
    rollback_start = night.find("for (int j = moved.Count - 1; j >= 0; j--)", failure_start)
    rollback_end = night.find("return 0;", rollback_start)
    timed_effect = night.find("if (IsTimed(e.Kind))", rollback_end)
    success_receipt = night.find("EffectSink(e.Kind, e.Amount)", timed_effect)
    failure_branch = night[failure_start:rollback_end + len("return 0;")]
    check("Stage 80 a failed night settlement rolls back before timed effects and receipts",
          failure_start >= 0 and rollback_start > failure_start and rollback_end > rollback_start
          and timed_effect > rollback_end and success_receipt > timed_effect
          and "bool restored = prior.Took" in failure_branch
          and "ModPackHud.SetStatus(" in failure_branch,
          "a failed resource move reverses completed moves, explains the result, and exits before success effects")
    check("Stage 80 the gift delegates finally have buttons",
          all(verified(name) for name in (
              "Room UI: food and ammunition gifts are available on the host's diplomacy card",
              "UI room gifts: visible host-card gifts dispatch the chosen action and reject a second pending request",
              "UI room gifts: ammunition keeps its distinct action after the prior request completes",
              "UI room gifts: an unsynchronized guest cannot activate either gift from the host card")),
          "both visible host-card gifts invoke their own action and preserve readiness/acknowledgement guards")
    check("Stage 80 the convoy recall has a button, a delegate and a real Cancel call",
          all(verified(name) for name in (
              "UI art: guests have a reachable native-style convoy recall button",
              "Guest flow: convoy recall is submitted to the host without changing the guest world",
              "Guest flow: recall success is visible only after the host acknowledgement",
              "Functional settlement: the host can authorize a guest recall without any local guest convoy table",
              "Functional settlement: an unrelated player cannot recall another colony's convoy"))
          and "NetMenus.RecallConvoy = null;" in s80["patches"],
          "the visible guest action reaches host-authoritative recall, with acknowledgement and ownership checks")

    # ---- Stage 81: UI review + regional-specialty fixes -----------------------------
    nv81 = (MOD / "src" / "NetView.cs").read_text(encoding="utf-8")
    nm81 = (MOD / "src" / "NetMenus.cs").read_text(encoding="utf-8")
    np81 = (MOD / "src" / "NetPatches.cs").read_text(encoding="utf-8")
    check("Native player map: diplomacy is presented on the native world map",
          verified("Native player map: declaration refreshes the native marker, circle and enemy arrow")
          and verified("Native player map: guest navigation relies on the native world map without a duplicate tactical page"),
          "native markers replace the redundant character-grid page")
    check("Stage 81 trade terms validate real resource identities and independent quantities",
          verified("UI management: custom independent trade quantities are accepted without cycling presets")
          and verified("UI management: a gift cannot silently retain a requested payment quantity")
          and verified("UI management: nonfinite trade quantities cannot be submitted"),
          "direct resource IDs replace offset-dependent cycling indices")
    check("Stage 81 a refused button does not flash success",
          "public static bool ActionFailed;" in nm81
          and "return !ActionFailed;" in nm81
          and "NetMenus.ActionFailed = true;" in np81
          and "Refuse(" in np81,
          "Run(Action) used to treat 'did not throw' as 'command sent'")

    # ---- Stage 82: game 0.26.10.21 compatibility -------------------------------------
    t82 = (MOD / "src" / "NetTreasury.cs").read_text(encoding="utf-8")
    r82 = (MOD / "src" / "NetRecruit.cs").read_text(encoding="utf-8")
    c82 = (MOD / "src" / "NetCmd.cs").read_text(encoding="utf-8")
    p82 = (MOD / "src" / "NetPatches.cs").read_text(encoding="utf-8")
    s82 = (MOD / "src" / "SolarTermPatches.cs").read_text(encoding="utf-8")
    e82 = (MOD / "src" / "EnvironmentModel.cs").read_text(encoding="utf-8")
    b82 = (MOD / "src" / "BuildFreedom.cs").read_text(encoding="utf-8")
    v82 = (MOD / "src" / "VersionGuard.cs").read_text(encoding="utf-8")
    check("Stage 82 the purse no longer builds containers positionally",
          "Activator.CreateInstance(containerType" not in t82
          and "BindArgs(c.GetParameters(), ContainerArg, out missing)" in t82
          and "CompleteShell(_stockroomsType, s.Controller)" in t82
          and "SelfTest(s.Controller)" in t82 and "DetachContainer(" in t82,
          "0.26.10 inserted EconomyConfig; the shell also needs _workersConfig")
    check("Stage 82 the purse only uses ResourceIDs the game has",
          '"res_medicines"' not in p82
          and '"res_medicines"' not in (MOD / "src" / "NetRegions.cs").read_text(encoding="utf-8")
          and '{ "res_medicines", "res_drugs" }' in t82,
          "res_medicines is kept only as a legacy alias for old save files")
    check("Stage 82 recruiting fills the native call by meaning and forwards the training flag",
          "BuildRequestArgs(_addRequestParams" in r82
          and "new object[] { skillList, selectedWeapon, selectedGear, structure }" not in r82
          and "SendRecruitEx" in r82 and "NetRecruit.SendRecruitEx = delegate" in p82
          and "NetRecruit.SendRecruitEx = null;" in p82
          and "if (r.HasMore()) training = r.U8() != 0 ? 1 : 0;" in c82,
          "AddCreationRequestAtStructure(.., bool duringTraining) since 0.26.10")
    check("Stage 82 a mixed game version cannot share a room",
          'VersionGuard.GameVersion()' in p82 and '" | game "' in p82,
          "the handshake carries the game build next to the mod build")
    check("Stage 82 the season never trips the native farm stop or alerts",
          "KeepRunning(vanilla, vanilla * factor)" in s82
          and '"IsTooColdToFarm", "IsTooHotToFarm"' in s82
          and "_alertProbe > 0" in s82 and "PairCtor(item.GetType())" in s82,
          "CanExecute stops below 0.001; winter/drought alerts keep their vanilla meaning")
    check("Stage 82 temperature is read where the game reads it",
          '"CurrentTemperature"' in e82 and "LiveTemperature(controller, weather)" in e82,
          "WeatherController.CurrentTemperature eases across a weather change")
    check("Stage 82 open water is its own opt-in",
          verified("Stage 82 open water stays blocked unless IgnoreDeepWater is on")
          and verified("Build gates: shallow-water permission keeps the separate deep-water restriction")
          and verified("Build gates: explicit deep-water permission relaxes only its native gate"),
          "the 0.26.10 physics water check reports the same InWater reason")
    check("Stage 82 the update guard probes member shapes on every launch",
          "NetTreasury.ProbeSurface" in v82 and "NetRecruit.ProbeSurface" in v82
          and "BrokenSurfaces()" in v82 and "TestedGameVersions" in v82,
          "type-level spines all resolved while the purse and recruiting were broken")
    dead82 = {"NetSync.cs": "Gameplay.ObjectsSearching.IObjectsContainer",
              "NetInputGuard.cs": "GameInput.Interfaces.ICursor",
              "NetWorld.cs": "Gameplay.Vehicles.VehicleType",
              "TradePatches.cs": "Gameplay.Trading.VendorConfig",
              "LoadSpeed.cs": "MapTiler.TilesGridController"}
    check("Stage 82 type names that never existed are replaced by the real ones",
          all(('FindType("%s")' % real) in (MOD / "src" / f).read_text(encoding="utf-8")
              for f, real in dead82.items()),
          "structure sync, input guard, trade pricing and picker probes never bound before")

    # The compatibility gate reads the game's own assemblies: a member the sources use that
    # changed shape since compat-baseline.json fails here, before anything is installed.
    p = run([sys.executable, str(MOD / "tools" / "compat_check.py")])
    co = (p.stdout or "") + (p.stderr or "")
    check("game API compatibility gate (compat_check.py)",
          p.returncode == 0 and "COMPAT: PASS" in co,
          ([l for l in co.splitlines() if l.startswith(("COMPAT:", "FAIL", "game build:"))] or ["no output"])[-1])
    if legacy_managed.is_dir():
        legacy = run([sys.executable, str(MOD / "tools" / "compat_check.py"),
                      "--managed", str(legacy_managed)])
        legacy_output = (legacy.stdout or "") + (legacy.stderr or "")
        check("supported legacy game API profile (0.26.12.2 14 BETA)",
              legacy.returncode == 0 and "COMPAT: PASS" in legacy_output
                  and "matched supported game profile: 0.26.12.2 14 BETA" in legacy_output,
              ([line for line in legacy_output.splitlines()
                if line.startswith(("COMPAT:", "FAIL", "matched supported", "game build:"))] or ["no output"])[-1])
    p = run([sys.executable, str(TESTS / "test_compat_check.py")])
    compatibility_tests = (p.stdout or "") + (p.stderr or "")
    check("compatibility gate detects real removals and signature changes after source refactors",
          p.returncode == 0 and re.search(r"Ran [1-9][0-9]* tests?", compatibility_tests) is not None
          and "OK" in compatibility_tests,
          next((line for line in compatibility_tests.splitlines() if line.startswith("Ran ")),
               compatibility_tests.strip().splitlines()[-1] if compatibility_tests.strip() else "no unittest output"))

    # ---- Stage 83-85: combat sync, wave targets, per-seat batching ------------------
    proto83 = (MOD / "src" / "NetProto.cs").read_text(encoding="utf-8")
    cmd83 = (MOD / "src" / "NetCmd.cs").read_text(encoding="utf-8")
    sess83 = (MOD / "src" / "NetSession.cs").read_text(encoding="utf-8")
    patch83 = (MOD / "src" / "NetPatches.cs").read_text(encoding="utf-8")
    combat83 = (MOD / "src" / "NetCombat.cs").read_text(encoding="utf-8")
    check("Stage 83 wounds have a message, a handler and an authoritative writer",
          "Combat = 20" in proto83
          and "EncCombat" in cmd83 and "DecCombat" in cmd83
          and "OnCombat" in sess83 and "case NetMsg.Combat:" in sess83
          and "NetCombat.Bind()" in patch83
          and ('TryTransportCleanup("combat hooks", NetCombat.Unbind);' in patch83
               or "NetCombat.Unbind()" in patch83)
          and "NetCombat.Collect()" in patch83
          and "NetCombat.Apply(NetCmd.DecCombat" in patch83
          and "_combatClock >= 0.05f" in patch83
          and "SubtractHp" in combat83 and "_kill.Invoke" in combat83,
          "positions crossed the wire but health did not; guests guessed their own wounds")

    horde84 = (MOD / "src" / "NetHorde.cs").read_text(encoding="utf-8")
    bases84 = (MOD / "src" / "NetBases.cs").read_text(encoding="utf-8")
    basesPatch84 = (MOD / "src" / "NetBasesPatches.cs").read_text(encoding="utf-8")
    check("Stage 84 a wave carries the seat each group attacks",
          "TargetOwner" in horde84
          and "SlotOf(g.TargetOwner)" in cmd83 and "OwnerAtSlot" in cmd83
          and "OwnerOfStructure" in bases84 and "OwnerOfTarget" in horde84
          and "AimAt(" in horde84 and "AimWave(" in horde84
          and "NetHorde.Report(__instance);" in basesPatch84,
          "the host split groups per base but the guest rebuilt them without a target")

    build85 = (MOD / "src" / "NetBuild.cs").read_text(encoding="utf-8")
    adopt85 = (MOD / "src" / "NetAdopt.cs").read_text(encoding="utf-8")
    labor85 = (MOD / "src" / "NetLabor.cs").read_text(encoding="utf-8")
    check("Stage 85 site work carries its owner and the roster is scanned once",
          "Owner = NetCoop.CurrentOwner" in build85
          and "PendingFor(string owner)" in build85
          and "Owner = NetCoop.CurrentOwner" in adopt85
          and "PendingFor(string owner)" in adopt85
          and "public static void BeginFrame()" in labor85
          and "if (_frameReady)" in labor85
          and "NetLabor.BeginFrame();" in patch83,
          "every seat used to tick every site, and Near() rescanned the corps per query")

    # Stage 86: the compat gate must treat a dead *primary* FindType as fatal, and the
    # labour scan must bind the 0.26.10 plural Character namespace first. A name that
    # resolves only as somebody else's fallback is not a license to use it standalone.
    labor86 = (MOD / "src" / "NetLabor.cs").read_text(encoding="utf-8")
    gate86 = (MOD / "tools" / "compat_check.py").read_text(encoding="utf-8")
    check("Stage 86 primary FindType misses fail the compat gate, and NetLabor binds the new namespace",
          'Type character = ReflectionUtil.FindType("Gameplay.Units.Characters.Character")' in labor86
          and '?? ReflectionUtil.FindType("Gameplay.Units.Character")' in labor86
          and "(fallbacks if m.group(1) else primaries).add(name)" in gate86
          and "primary = [n for n in unresolved if n in primaries]" in gate86
          and "unresolved primary FindType: " in gate86
          and "errors.extend(" in gate86,
          "one good fallback used to mask a bare dead name; the worker scan silently never bound")

    # Stage 87: one bleed tick is not a hit. Health.SubtractHp fires OnHealthSubtracted
    # (the medkit consumer) and rewrites the death log on every call, so the per-frame
    # bleed must write the value instead. NetWorld had three reflection mistakes of the
    # same family: a field read as a property, a derived-only method looked up on the
    # base, and an enum member that does not exist.
    combat87 = (MOD / "src" / "CombatPatches.cs").read_text(encoding="utf-8")
    world87 = (MOD / "src" / "NetWorld.cs").read_text(encoding="utf-8")
    check("Stage 87 a bleed tick writes hp instead of calling SubtractHp",
          '_setHp.Invoke(health, new object[] { left > 0f ? left : 0f });' in combat87
          and '_invokeOnDead.Invoke(health, null);' in combat87
          and '_subtractHp.Invoke(health' not in combat87
          and 'health.GetMethod("SetHp", BindingFlags.Public | BindingFlags.Instance)' in combat87,
          "SubtractHp fires the medkit consumer with no cooldown and clobbers "
          "LastDeathReason; hp is clamped to zero before the death event, so a "
          "lethal tick cannot write negative hp and heal on the way through Kill")

    check("Stage 87 the guest structure reaches the finished state",
          "return NetBuild.CompletePaidLegacy(draftId, kind, x, z, rotation, scaleX);" in world87
          and verified("Native paid legacy completion: native placement completes once with saved geometry and no second resource payment")
          and verified("Native paid legacy wallet failure: an already-completed new object cannot remain after storage adoption fails"),
          "legacy completion follows native BuildImmediately events and cleans up a failed new object")

    # Stage 88: the build/adopt tick is one pass for the whole room. The per-seat filter
    # was a correctness fix (a site advanced once, not N times) that left the scan at
    # O(seats x rows); the single pass removes the seat dimension entirely, which means a
    # completion arrives with no seat context and must be retired wherever it lives.
    build88 = (MOD / "src" / "NetBuild.cs").read_text(encoding="utf-8")
    adopt88 = (MOD / "src" / "NetAdopt.cs").read_text(encoding="utf-8")
    coop88 = (MOD / "src" / "NetCoop.cs").read_text(encoding="utf-8")
    patch88 = (MOD / "src" / "NetPatches.cs").read_text(encoding="utf-8")
    check("Stage 88 the build tick scans once for the room, not once per seat",
          "site.Owner != seat" not in build88
          and "claim.Owner != seat" not in adopt88
          and "List<int> finishedSites = NetBuild.Tick(Time.unscaledDeltaTime);" in patch88
          and "if (NetCoop.HasPendingJobs)" in patch88
          and "try { NetCoop.TickJobs(GameBridge.Now, CoopEnv()); }" in patch88
          and "foreach (Colony colony in Colonies.Values)" in coop88,
          "8 seats used to walk the same site list 8 times a frame")

    # Stage 89: comprehension fixes. Answers come from the game's own popup buttons, trade
    # selectors step both ways, and decoys are placed from the squad panel.
    decision89 = (MOD / "src" / "DecisionPanel.cs").read_text(encoding="utf-8")
    menus89 = (MOD / "src" / "NetMenus.cs").read_text(encoding="utf-8")
    patch89 = (MOD / "src" / "NetPatches.cs").read_text(encoding="utf-8")
    decoy89 = (MOD / "src" / "DecoySystem.cs").read_text(encoding="utf-8")
    hud89 = (MOD / "src" / "ModPackHud.cs").read_text(encoding="utf-8")
    check("Stage 89 answers are buttons, not keys",
          "ReflectionUtil.FindType(\"DecisionPopup.DecisionPopupController\")" in decision89
          and "PopupButtonSettings" in decision89
          and "public static bool ExpireNow()" in decision89
          and "GetKeyDown(KeyCode.Alpha" not in decision89
          and "GetKeyDown(KeyCode.D" not in decoy89
          and "public static class DecoyInput" not in decoy89
          and "TryStartAt(object squad, string owner, Vector3 position" in decoy89
          and "NativeGameplayPlacement.Begin(module.Target, action," in
              (MOD / "src" / "NativeGameplayModule.cs").read_text(encoding="utf-8")
          and "SubmitGameplayPlacement" in patch89
          and "case GameplayPlacement:" in (MOD / "src" / "NetCmd.cs").read_text(encoding="utf-8")
          and verified("Decoy placement: a selected squad can bait at any map coordinate"),
          "the native squad panel, map cursor and authoritative placement command form one flow")

    check("Stage 89 trade choices and quantities are directly editable",
          verified("UI management: trade exposes independent outbound and return numeric inputs")
          and verified("UI management: trade resource and carrier choices are direct list controls")
          and verified("Stage 89 independent trade quantities replace cycling presets"),
          "the explicit selection lists replace both cycling directions")


    # Stage 90: everything here came out of one real launch log.
    #   bootstrap 1.2.3, host clicked at 16:45:47, city loaded 16:49 - and no "hosting on
    #   port" line ever appeared, because the fingerprint looked up "Gameplay.Map" (a type
    #   that does not exist) and returned 0 for ever. Meanwhile the site spine reported
    #   "incomplete" every two seconds, the pause button was re-injected every three, and
    #   the native status row printed boxes.
    build90 = (MOD / "src" / "NetBuild.cs").read_text(encoding="utf-8")
    panel90 = (MOD / "src" / "NativePanelInject.cs").read_text(encoding="utf-8")
    check("Stage 90 the city fingerprint reads MapEssentials.Map's static members",
          "ReflectionUtil.FindType(\"MapEssentials.Map\")" in patches_src
          and patches_src.find('FindType("MapEssentials.Map")')
              < (patches_src.find('FindType("Gameplay.Map")') if 'FindType("Gameplay.Map")' in patches_src else 1 << 30)
          and "BindingFlags.Public | BindingFlags.Static" in patches_src
          and "city fingerprint unavailable: " in patches_src
          and "城市还没准备好" in patches_src,
          "a wrong type name meant fingerprint 0: a queued room never opened, silently")

    check("Stage 90 the site spine reads StateMachine as a field",
          '_structureType.GetField("StateMachine"' in build90
          and "GetProperty(\"StateMachine\"" not in build90
          and "_stateMachine.FieldType" in build90
          and "_stateMachine.GetValue(structure)" in build90
          and "private static void AdjustTerrain(object structure)" in build90
          and "t.GetMethod(\"AdjustToTerrain\"" in build90,
          "GetProperty on a field kept Bound false, so every B-side build was refused")

    check("Stage 90 the clock row is gone: no hand-picked font, size or rect",
          "SetChecked(txt, \"fontSize\"" not in panel90
          and "FontFromPanel" not in panel90
          and "sizeDelta" not in panel90
          and "AddComponent" not in panel90
          and verified("HUD visual: clock tooltip keeps its network and repair rows with oversized status text"),
          "a self-drawn TMP row needed a hand-picked font and rect and still overflowed; "
          "the official tooltip carries its own font and layout")

    # Stage 91: the rest of the live log. A protected member asked for as public killed a
    # whole layer; an int size on a TMP label was refused; a failed listen left the player
    # with no explanation; and the HUD announced 交战 to a room where nobody was fighting.
    over91 = (MOD / "src" / "OverwatchSystem.cs").read_text(encoding="utf-8")
    pact91 = (MOD / "src" / "NetPact.cs").read_text(encoding="utf-8")
    check("Stage 91 the overwatch layer can actually bind",
          'GetMethod("GetHeight",\n                    BindingFlags.Public | BindingFlags.NonPublic'
          in over91
          and "public static bool AtPeace" in pact91,
          "GetHeight is protected: a public-only lookup returned null and every "
          "day/night view-range bonus stayed inert")

    check("Stage 91 the room reads as peace until somebody declares war",
          "NetPact.AtPeace" in patches_src
          and "NetPact.Truce, NetPact.Tide" not in patches_src
          and "Truce = NetPact.AtPeace," in patches_src,
          "the HUD used the global switch, which starts false, so two friends were "
          "told they were at war while the pair matrix was empty")

    check("Stage 91 a refused label size and a refused port are both visible",
          'SetChecked(txt, "fontSize", (float)size, "label size");' in menus89
          and "端口 \" + _s.Port + \" 没开成" in patches_src
          and "开房失败：端口 " in patches_src,
          "the coop panel kept the default font size, and a busy port looked like a "
          "room that simply never appeared")

    check("Stage 93 only the host can share the current room's LAN address and listening port",
          verified("Room address: native room rendering uses the completed room address without another DNS lookup")
          and verified("Room address: a guest cannot share an invitation for the host")
          and verified("Room address: a loopback address is never an invitation")
          and verified("Room address: a previous join target is never shared as the host address")
          and verified("Room address: a later room cannot display the previous opening's local address"),
          "LAN invitations must use the active listener, never a guest identity, a saved target or loopback")
    check("Stage 93 misleading room/status text is gone from the pause menu",
          room_geometry["host tab 1"] and room_geometry["host tab 4"]
          and verified("Room audit: a declaration confirmation never makes peace after the other player starts a war")
          and verified("Room UI: the host can scan all eight online seats in one page")
          and verified("UI art: every retained chat message is reachable through the visible history controls")
          and '"扫描中"' not in diag
          and '"句柄 " +' not in diag
          and '"B 的钱袋"' not in diag
          and "项没起来" in diag,
          "a row click used to declare war immediately, and the self-check leaked "
          "internal handles while printing a checklist nobody asked for")
    check("Stage 93 a failed city load and a guest disconnect say what to do",
          verified("联机全流程：房主地图加载请求失败不能继续显示已联机")
          and "检查网络后回主菜单重新加入房间" in patches_src
          and '"和对方的连接断了，检查网络后重新开房"' not in patches_src,
          "the guest was told to re-host a room they cannot host, and a failed "
          "auto-load left them waiting forever")

    # Stage 92: NPC AI refinement hooks must bind to real 0.26.10.21 consumers. A
    # wrong type/method name makes Harmony silently skip the patch and every rule
    # becomes a placebo, so assert the exact names the decompiled corpus uses.
    npcai = (MOD / "src" / "NpcAiSystem.cs").read_text(encoding="utf-8")
    modpack_src = (MOD / "src" / "ModPack.cs").read_text(encoding="utf-8")
    corpus_selector = (ROOT / "decompiled" / "Ifz" / "Gameplay" / "Units" /
                       "Characters" / "OpponentSelector.cs").read_text(encoding="utf-8")
    corpus_target = (ROOT / "decompiled" / "Ifz" / "Gameplay" / "Units" /
                     "Enemy" / "TargetSelector.cs").read_text(encoding="utf-8")
    corpus_char = (ROOT / "decompiled" / "Ifz" / "Gameplay" / "Units" /
                   "Characters" / "Character.cs").read_text(encoding="utf-8")
    corpus_worker = (MOD.parent / "decompiled" / "Ifz" / "Gameplay" / "Units" /
                     "Workers" / "AI" / "WorkerBehaviour.cs")
    check("Stage 92 soldier return-fire binds the real auto-fire target picker",
          "Gameplay.Units.Characters.OpponentSelector" in npcai
          and '"SelectTarget"' in npcai and '"LastAttackedBy"' in npcai
          and verified("Gameplay audit: return-fire chooses the real last attacker within the native attack constraints")
          and verified("Gameplay audit: return-fire cannot bypass native range and shot-blocking checks")
          and verified("Gameplay audit: return-fire preserves peace and visibility decisions from native IsAThreat")
          and "public ICharacter SelectTarget(IGroup nearestEnemy)" in corpus_selector
          and "character.OpponentSelector.SelectTarget(group)" in
              (ROOT / "decompiled" / "Ifz" / "Gameplay" / "Units" / "States" /
               "IdleState.cs").read_text(encoding="utf-8"),
          "the real consumer is IdleState.Execute -> OpponentSelector.SelectTarget")
    check("Stage 92 horde focus binds the real public appetite scorer",
          "Gameplay.Units.Enemy.TargetSelector" in npcai
          and '"GetTargetAppetite"' in npcai
          and "public float GetTargetAppetite(ITargetable target, bool areInSameBuilding)" in corpus_target
          and "Player" not in npcai.split("GetTargetAppetite")[0][-40:],
          "GetTargetAppetite is public and returns the score we multiply")
    check("Stage 92 worker flee binds the real visibility gate used only by workers",
          "Gameplay.Units.Characters.Character" in npcai
          and '"IsVisibleByEnemiesThatCanAttack"' in npcai
          and "public bool IsVisibleByEnemiesThatCanAttack()" in corpus_char
          and corpus_worker.exists()
          and "_character.IsVisibleByEnemiesThatCanAttack()" in corpus_worker.read_text(encoding="utf-8"),
          "the only consumer of the visibility gate is WorkerBehaviour.RunAwayFromEnemy")
    check("Stage 92 the layer is wired into config, apply, teardown and the ready log",
          "public NpcAiSection NpcAi = new NpcAiSection();" in modpack_src
          and "NpcAiPatches.Apply(_config)" in modpack_src
          and "NpcAiPatches.RemoveAll()" in modpack_src
          and '" npcai=" + npcai' in modpack_src,
          "a new Harmony id must be applied and torn down like every other layer")
    check("Stage 92 every hook fails open on a reflection miss",
          npcai.count("catch (Exception") >= 6
          and "if (attacker == null || ReferenceEquals(attacker, __result)) return;" in npcai
          and "__result <= float.MinValue + 1f" in npcai,
          "a broken spine must leave vanilla behaviour, never crash or revive a sentinel")

    # Stage 94: 联机大厅 —— 只做房间登记与搜索，游戏数据仍端到端直连。
    lobby_src = (MOD / "src" / "NetLobby.cs").read_text(encoding="utf-8")
    lobby_srv = (MOD / "tools" / "lobby_server.py").read_text(encoding="utf-8")
    netcfg_src = (MOD / "src" / "NetMenuConfig.cs").read_text(encoding="utf-8")
    check("Stage 94 lobby client fails open with a bounded request",
          verified("Lobby HTTP: search, seat lookup and lease lifecycle reuse one connection")
          and verified("Lobby route: consecutive timeouts demote a node until it answers again")
          and "requestTimeout.CancelAfter(timeoutMs)" in lobby_src
          and "HttpCompletionOption.ResponseContentRead, requestTimeout.Token" in lobby_src
          and "int timeoutMs = 4000" in lobby_src
          and '"GET", null, cancellation, 2000)' in lobby_src
          and 'ModPackLog.Warn("lobby request failed' in lobby_src,
          "a dead lobby costs a few seconds per click, never a freeze; the seat probe "
          "gets a shorter budget because it only affects ranking")
    check("Stage 94 lobby server is a directory with expiry and ownership",
          "IFZ_LOBBY_PORT" in lobby_srv
          and "IFZ_LOBBY_TTL" in lobby_srv
          and "secrets.token_hex(16)" in lobby_srv
          and "def _prune_locked" in lobby_srv
          and "q not in code.lower()" in lobby_srv
          and "GET  /api/rooms?q=<关键词>" in lobby_srv,
          "the server maps name -> address, expires stale rooms and guards takeover")
    check("Stage 94 host registers and unregisters around the session",
          verified("联机全流程：后台登记完成后房主获得真实房间号")
          and verified("联机全流程：登记期间关房会注销迟到租约且不恢复旧房间")
          and verified("联机全流程：unregister遇到慢服务器时不阻塞玩家界面"),
          "a room shown in the lobby must disappear when its host leaves")
    check("Stage 94 public invitations default to the searchable room number",
          verified("Virtual LAN: public rooms default to their searchable code and guests have no invitation")
          and verified("Virtual LAN: a public host can switch back and forth between the directory and IP")
          and "NetLobby.Search" in menu
          and verified("UI title lobby: complete room names and occupancy preserve proved reconnect access to a full room")
          and verified("UI title lobby: the ninth result remains visible and joinable"),
          "only a host can share the public code or select a local adapter")
    check("Stage 94 lobby url is configurable, with documented defaults",
          "public const string DefaultUrl =" in lobby_src
          and "http://host.noblehost.cc:30811" in lobby_src
          and "sg-sgp12.tryaltare.ai" not in lobby_src   # 2026-11-27 厂商故障，已下线
          and lobby_src.count("http://") >= 1
          and "public string LobbyUrl = NetLobby.DefaultUrl;" in patches
          and "public static string LobbyUrl()" in menu
          and "RoomName" in netcfg_src,
          "a custom lobby server must be possible without recompiling")
    check("Stage 94 a tunneled host declares its own dialable address",
          'payload["ip"] = ip;' in lobby_src
          and "public static bool DialableIp" in lobby_src
          and verified("Room address: native room rendering uses the completed room address without another DNS lookup")
          and verified("联机全流程：register遇到慢服务器时不阻塞玩家界面")
          and verified("Lobby host: registration sends the captured address and current room description")
          and verified("Lobby host: working relay is published on the same lease without waiting a heartbeat interval"),
          "the tunnel arrives from loopback; without a declared address every room would point at 127.0.0.1")
    lobby_cfg = json.loads((MOD / "config" / "modpack.json").read_text(encoding="utf-8"))
    check("Stage 94 the shipped config exposes the lobby switches",
          all(k in lobby_cfg["Multiplayer"] for k in ("RoomName", "LobbyEnabled", "LobbyUrl")),
          "a fresh install must be able to reach the lobby without recompiling")

    # Stage 95: the 2026-11-23 hidden-bug-hunt fixes. Every contract below is a
    # guard against reverting the specific source line that caused the defect.
    objective_src = (MOD / "src" / "NetObjective.cs").read_text(encoding="utf-8")
    peers_src = (MOD / "src" / "NetPeerRegistry.cs").read_text(encoding="utf-8")
    check("Stage 95 the guest keeps the first order whose id is zero",
          "if (id < 0 || string.IsNullOrEmpty(resource))" in objective_src
          and "if (id <= 0 || string.IsNullOrEmpty(resource))" not in objective_src,
          "id 0 is a real delivery; id<=0 made the guest drop the first 72-hour order")
    check("Stage 95 two live guests sharing a name keep separate seats",
          "Seats[i].Key == id" in peers_src
          and "string.IsNullOrEmpty(Seats[i].Key)" in peers_src
          and "Seats[i].Name == clean" in peers_src,
          "production names every guest survivor; name-only reuse collapses their wallets")
    steam_src = (MOD / "src" / "NetSteam.cs").read_text(encoding="utf-8")
    session_src = (MOD / "src" / "NetSession.cs").read_text(encoding="utf-8")
    cmd_src = (MOD / "src" / "NetCmd.cs").read_text(encoding="utf-8")
    check("Stage 95 a seat is bound to an identity, not to a display name",
          verified("Stage 63 a same-named newcomer cannot inherit a disconnected seat")
          and verified("Full audit identity: only matching saved public key restores a colony across reconnect")
          and verified("Full audit identity: authenticated ownership survives the production save-history roundtrip"),
          "two guests called survivor must never share one colony")
    check("Stage 95 a build without Steam still presents a stable identity",
          'Path.Combine(directory, "client-id.txt")' in steam_src
          and 'Guid.NewGuid().ToString("N")' in steam_src
          and "s.ClientKey = SteamBridge.Identity(AssetDir());" in patches,
          "offline installs need a persistent id or a reconnect cannot find its seat")
    check("Stage 95 the guest announces its identity in Hello",
          '.Text(ClientKey ?? "")' in session_src
          and "string clientId = r.Text();" in session_src
          and "string identity = string.IsNullOrEmpty(steamId) ? clientId : steamId;"
          in session_src,
          "a Hello without the new tail leaves the host with a display name only")
    check("Stage 95 the roster carries seat identities to the guest",
          verified("Stage 65 the roster carries seats and pacts")
          and verified("Full audit identity: public roster never discloses a colony recovery identity"),
          "public owner identities are mirrored while recovery credentials remain on the host")
    check("Stage 95 the wire change is versioned so both ends agree",
          "public const string Version = " in modpack_src
          and verified("Lobby HTTP: every request advertises the current mod version")
          and "if (proto != ProtoVersion)" in session_src
          and "if (modVer != _modVersion)" in session_src
          and verified("Functional protocol: equal mod versions with incompatible wire formats explain the protocol difference"),
          "old builds must be refused instead of misreading the new tails; "
          "版本号只有一个来源，UA 里再写一份就一定会忘")
    check("Stage 95 a host with no guest still tears the room down",
          "if (!shutdown && _session == null && _hostSessions.Count == 0 && !_hosting" in patches
          and "_lobbyReg == null && _lobbyLeases.Count == 0" in patches
          and "_cloudflareHosts.Count == 0 && _relaySeats.Count == 0" in patches
          and "&& !NetServer.Running)" in patches
          and "NetDiscovery.StopBeacon();" in patches
          and "NetLobby.StopHeartbeat();" in patches
          and "LobbyUnregister(shutdown, shutdown);" in patches
          and "if (_session == null) return;\n            _session.Dispose();" not in patches,
          "an early return left the beacon and the lobby lease live after closing an empty room")
    check("Stage 95 closing a room with no guest does not dereference a null session",
          'if (_session != null)\n            {\n                if (shutdown) _session.DisposeNow(reason ?? "closing");\n                else _session.Dispose();\n            }'
          in patches
          and "            _session.Dispose();\n            _session = null;\n            _hosting = false;"
          not in patches,
          "the host has no _session until a guest arrives; an unconditional dispose threw")
    check("Stage 95 a stored scoreboard cannot bleed into the next room",
          "if (!NetEnding.Running) NetEnding.Reset();" in patches,
          "last room's day count and orders would show up in a fresh room")
    check("Stage 95 an in-flight heartbeat is joined before the room is deleted",
          verified("联机全流程：关房停止心跳不等待正在响应的服务器")
          and verified("联机全流程：新房间启动后旧心跳不复活且不触碰下一份旧租约")
          and "heartbeat.Join(waitForRelease ? 1200 : 1500);" in patches
          and source_precedes(patches.split("private static void ForgetLobbyLeases", 1)[1],
                              "heartbeat.Join(waitForRelease", "NetLobby.Unregister("),
          "the release worker joins the old heartbeat before DELETE without blocking normal play")

    # Stage 96: the 2026-11-23 co-op UI pass. One contract per fixed symptom, so a later
    # refactor cannot quietly bring the dead ends back.
    diag_src = (MOD / "src" / "NetDiag.cs").read_text(encoding="utf-8")
    hud_src = (MOD / "src" / "ModPackHud.cs").read_text(encoding="utf-8")
    check("Stage 96 a host waiting alone still gets the room screen",
          "return Hosting != null && Hosting();" in pausemenu,
          "SessionActive is false until a guest joins; the code row and close button vanished")
    check("Stage 96 the ending page can be closed again",
          "NetMenus.ShowEnding = delegate { ToggleEnding(); };" in patches
          and "private static void ToggleEnding()" in patches
          and "_endingOpen = false;" in patches,
          "a page with no dismiss path is a trap")
    check("Stage 96 the info page uses the official popup's own layout",
          "DecisionPanel.ShowMessage" in patches
          and "620f, 520f" not in patches,
          "the game's popup sizes itself; no hand-tuned panel height to outgrow")
    check("Stage 96 the open coop panel refreshes once a second",
          "private static void TickRefresh(float dt)" in pausemenu
          and "TickRefresh(dt);" in pausemenu
          and "_roomCodeLabel" in pausemenu,
          "the room code stayed on 稍等 and counters froze")
    check("Stage 96 trade rows speak the player's words",
          verified("UI polish: the complete trade order exposes the exact untruncated recipient")
          and verified("UI consolidation: inline trade pages retain the full cargo and escort"),
          "res_ ids and squad handles leaked into the draft row")
    check("Stage 96 button feedback is not always 已发送",
          verified("UI art: generic button feedback never claims a remote operation already executed")
          and verified("UI art: a refused button action displays failure rather than submitted success"),
          "copy/close/diag are not sends")
    check("Stage 96 only the host sees the ban page and unban persists",
          "封禁名单由房主管理" in pausemenu
          and "NetMenus.Unban = delegate" in patches
          and "NetAdmin.Save(AssetDir());" in patches,
          "a guest could unban locally; the host's list came back after a restart")
    check("Stage 96 lobby failure is not reported as an empty result",
          'public static string LastError' in lobby_src
           and verified("UI title lobby: unavailable directory and empty result are distinct and rows cannot be joined"),
          "offline and no-rooms used to read the same")
    check("Stage 96 the lobby rows only offer a live target",
           verified("UI title lobby: unavailable directory and empty result are distinct and rows cannot be joined")
           and verified("UI title lobby: complete room names and occupancy preserve proved reconnect access to a full room"),
           "empty and unavailable rows cannot join; the host verifies occupancy and returning identities")
    check("Stage 96 loopback requires a manually specified local forwarding port",
          'public string HostIp = "";' in netcfg_src
          and verified("Stage 51 loopback is refused as a host address")
          and verified("Virtual LAN: local forwarding requires an explicit manual port and cannot come from a room row"),
          "neither the default host field nor a directory entry can select a local forward")
    check("Stage 96 the panel restores the saved choice",
          "private static void LoadDraft()" in menu
          and "LoadDraft();" in menu
          and 'm["Role"] = d.Role;' in netcfg_src,
          "reopening showed a fresh host draft and overwrote the saved join config")
    check("Stage 96 a host waiting alone is not counted as a fault",
          "NotNeeded = hosting && !NetPatches.SessionActive," in diag_src
          and "!items[i].NotNeeded && !items[i].Pending && !items[i].Ok" in diag_src
          and verified("Horde diagnostics: pending visibility never renders the full-ready verdict"),
          "the HUD said 自检 N 项异常 while the room was simply empty")
    check("Stage 96 the mod no longer ships its own font list",
          "CreateDynamicFontFromOSFont" not in hud_src
          and "Microsoft YaHei" not in hud_src,
          "official controls use the game's own font; no fallback list to maintain")

    # Stage 97: Steam P2P is the zero-config path. The transport was fully implemented
    # (chunking, reassembly, RTT, relay) but never wired into host/join; these contracts
    # keep it wired, because an unwired transport is indistinguishable from no feature.
    server_src = (MOD / "tools" / "lobby_server.py").read_text(encoding="utf-8")
    check("Stage 97 Steam packets are pumped every frame in both roles",
          "SteamP2P.Pump();" in patches,
          "links time out and measure RTT in Pump; skipping it disconnects silently")
    check("Stage 97 a Steam peer becomes a session like a TCP accept",
          "private static void ServiceSteamAccepts()" in patches
          and "ServiceSteamAccepts();" in patches
          and "SteamP2P.TakePending()" in patches
          and "s.HostOn(link, _hostFingerprint);" in patches,
          "the host must wrap pending Steam links or nobody can join")
    check("Stage 97 a Steam id in the address box switches the transport",
          "if (NetMenuConfig.IsSteamId(_s.HostIp)" in patches
          and "SteamP2P.Connect(steamId)" in patches
          and "s.JoinOn(steamLink, fingerprint);" in patches
          and verified("联机全流程：Steam不可用时Steam号不会被当作TCP主机地址"),
          "the join box used to dial ip:port only")
    check("Stage 97 Steam relay is explicitly allowed",
          "AllowP2PPacketRelay" in steam_src
          and "_allowRelay.Invoke(null, new object[] { true });" in steam_src,
          "without relay, symmetric NATs still fail; relay is what makes it zero-config")
    check("Stage 97 the lobby carries the host Steam id",
          'payload["steam"] = steamId;' in lobby_src
          and "SteamP2P.MyId" in patches
          and '"steam": r.get("steam", ""),' in server_src
          and "def _clean_steam" in server_src,
          "a room the lobby cannot describe as Steam is one guests can only try by IP")
    check("Stage 97 picking a lobby room prefers a zero-config route",
          "room.HasSteam && SteamBridge.Available" in title_ui
          and "NetMenuConfig.IsRelayCode(room.Relay)" in title_ui
          and verified("UI title lobby: the ninth result remains visible and joinable"),
          "the address box got the IP even when Steam or the relay was available")

    # Stage 98: the 4-player relay. This box exposes one port, so an HTTP CONNECT tunnel
    # is the only way game frames can leave it; these contracts also protect the handshake.
    link_src = (MOD / "src" / "NetLink.cs").read_text(encoding="utf-8")
    check("Stage 98 the server exposes a CONNECT relay with seat slots",
          "def do_CONNECT(self)" in server_src
          and 'IFZ_RELAY_SEATS", "7"' in server_src
          and '"/relay"' in server_src
          and "def _relay_pair" in server_src
          and "def _relay_pump" in server_src,
          "without slots, guests would collide on one host tunnel")
    check("Stage 98 a leaving peer wakes the other side",
          "shutdown(socket.SHUT_RDWR)" in server_src,
          "close() alone does not wake a blocked recv on Linux")
    check("Stage 98 the client can tunnel through CONNECT",
          "public static NetLink Tunnel(" in link_src
          and "public static NetLink TunnelSync(" in link_src
          and "Proxy-Connection: keep-alive" in link_src,
          "a raw TCP link is the only transport this box allows out")
    check("Stage 98 an unpaired host seat notices the host leaving",
          "socket.MSG_PEEK" in server_src
          and "if self.ready.wait(1.0):" in server_src,
          "waiting on the pairing event alone kept a dead host's seat for the full timeout")
    check("Stage 98 the host reserves a seat group per lobby host",
          "RelaySeatsPerServer = 7" in patches
          and "private static readonly List<RelaySeat> _relaySeats" in patches
          and "private static void OpenRelay()" in patches
          and "ServiceRelayHosts();" in patches
          and "s.HostOn(link, _hostFingerprint);" in patches,
          "each tunnel is one guest, so seating and broadcast stay unchanged")
    check("Stage 98 a six-character code in the address box takes the relay",
          "public static bool IsRelayCode(string text)" in netcfg_src
          and verified("联机全流程：异步中转成功后接回正式会话链路"),
          "the join box must be able to say yes to a relay code")
    check("Stage 98 the lobby advertises the relay code",
          'payload["relay"] = relayCode;' in lobby_src
          and '"relay": r.get("relay", ""),' in server_src
          and "def _clean_relay" in server_src,
          "a room the lobby cannot describe as relay is one guests cannot reach")

    # ---- Stage 100: multi-host room discovery and relay selection ----
    check("Stage 100 the real multi-host registration and heartbeat path is exercised",
          all(verified(name) for name in REQUIRED_FIX_ASSERTIONS[
              "multi-host registration, per-host heartbeat and lease recovery"]),
          "actual LobbyRegister against two local hosts, each lease heartbeat and teardown drain")
    check("Stage 100 the lobby url takes a comma separated list",
          "public static List<string> LobbyUrls()" in menu
          and "parts = raw.Split(new char[] { ',', ';' });" in menu,
          "one url per build meant the second server could never be used")
    check("Stage 100 live seat hints and the manual probe agree on availability",
          verified("Lobby route: manual code dials immediately on the first positive seat response")
          and 'row["relay_free"] = _relay_free_locked(' in server_src
          and '"/api/relay?room="' in lobby_src
          and 'if path == "/api/relay":' in server_src,
          "manual codes and legacy directories need bounded fallback probes")
    check("Stage 100 among available relays prefer the fastest response",
          verified("Lobby route: the lowest latency available seat wins without a second lookup"),
          "an advertised free seat avoids repeat HTTP probes while a full node remains a fallback")
    check("Stage 100 the guest tries every host before giving up",
          verified("Lobby route: a lost seat retries the other advertised relay")
          and verified("Lobby route: a refused first seat uses the next live reply before a stalled node")
          and "relayError +=" in patches,
          "one dead host must not take the whole relay path down")
    check("Stage 100 the host opens seats on every lobby host, up to a cap",
          "List<string> urls = MenuInject.LobbyUrls();" in patches
          and "for (int u = 0; u < urls.Count && relayHosts < RelayMaxLobbies; u++)" in patches
          and "private const int RelayMaxLobbies = 3;" in patches
          and "if (!ParseLobbyEndpoint(urls[u], out host, out port, out scheme))" in patches,
          "只在第一台留座位会让第二台闲着；但列表现在由服务端下发，不封顶等于允许"
          "别人让房主一次开出几十条跨境 TCP")
    check("Stage 100 search merges duplicate rooms across hosts",
          verified("Multi-room: one room advertised by two lobbies is shown once")
          and verified("Multi-room: stale full room cannot hide a new room at the same address"),
          "deduplicate one opening, never separate openings at a reused address")

    # ---- Stage 101: fewer things to misunderstand ----
    check("Stage 101 the port box is folded behind 高级",
          "SetActive(_portRow, _showHostPort)" in title_ui
          and '"收起端口" : "连接端口"' in title_ui,
          "only the host configuration exposes the advanced port field; manual joins accept address:port")
    check("Stage 101 the address box asks one question, not three",
          verified("UI title lobby: manual address stays available without a LAN beacon and parses an explicit port"),
          "IP / Steam / room code as three parallel labels made players choose "
          "before they knew the difference")
    check("Stage 101 chat and diplomacy keep a stable place",
          verified("Room UI: chat is reachable in a room waiting for its first guest")
          and verified("两人房：关系和聊天入口均可见")
          and verified("Room UI: guests keep chat and diplomacy without host management or a duplicate map"),
          "empty rooms keep chat; two-player rooms keep diplomacy; guests have no admin tab")
    check("Stage 101 room pages update without discarding the shell",
          verified("Room UI: navigation changes the body without recreating the room shell")
          and verified("Room UI: guests keep chat and diplomacy without host management or a duplicate map"),
          "changing roles updates the available views and never exposes host controls to guests")
    # ---- Stage 104: 联机层四处补强（重连 / 三档 / 自适应 / 延迟） ----
    check("Stage 105 a dropped guest keeps its seat, base and pacts for 90s",
          "private const float ReconnectGrace = 90f;" in patches
          and "_awaySeats[owner] = Time.unscaledTime + ReconnectGrace;" in patches
          and "if (IsDrop(reason))" in patches
          and "private static void RetireSeat(string owner, string why)" in patches,
          "tearing the base down on a dropped link made reconnecting pointless")
    check("Stage 105 the grace expires and the seat is retired",
          "private static void ExpireAwaySeats()" in patches
          and "ExpireAwaySeats();" in patches
          and 'RetireSeat(owner, "grace expired");' in patches,
          "a seat that never comes back must eventually free its base")
    check("Stage 105 coming back cancels the grace",
          "if (!string.IsNullOrEmpty(owner) && _awaySeats.Remove(owner))" in patches,
          "the seat must not be retired under a guest that already reconnected")
    check("Stage 105 the reconnect line is cleared once it succeeds",
          "reconnect succeeded" in patches
          and "_reconnectReason = \"\";" in patches,
          "the HUD used to keep saying 正在重连 3/3 forever")
    check("Stage 105 lobby rows do not overlap the pick button",
          verified("UI title lobby: runtime layout fits the modal and search controls clear the first row"),
          "current native-sized row geometry, including the join button")
    check("Stage 105 the seat row fits a long name plus the milestone",
          verified("UI art: the room identity row fits a long player name and its milestone"),
          "player-chosen names pushed the milestone out of the 520px row")

    check("Stage 104 a dropped guest retries instead of ending the session",
          "MaxReconnectTries = 3" in patches
          and "private static void Leave(string reason, bool byPlayer = false, bool shutdown = false)"
          in patches
          and "_reconnectAllowed = true;" in patches
          and "reconnect gave up after" in patches,
          "losing the network meant quitting to the menu and re-joining by hand")
    check("Stage 104 leaving on purpose does not fight the player",
          verified("UI title lobby: confirming cancellation stops the connection and restores the direct form")
          and 'if (!shutdown && guestSession && !byPlayer && dropped)' in patches
          and verified("联机全流程：取消准备中的加入后恢复未联机状态")
          and 'reason.StartsWith("connection lost", StringComparison.OrdinalIgnoreCase)'
          in patches
          and 'reason.StartsWith("could not reach peer", StringComparison.OrdinalIgnoreCase)'
          in patches,
          "a reconnect loop must never wrestle the leave button: only a real drop "
          "reason can arm it, and byPlayer short-circuits it")
    check("Stage 104 a host is never auto-reconnected",
          "bool wasHost = _hosting;" in patches
          and "bool guestSession = !wasHost" in patches,
          "_hosting is already false by then, so the naive check reconnects the host")
    check("Stage 104 delta sends near every tick, mid every other, far by budget",
          "public Func<UnitSample, int> Tier;" in delta_src
          and "int t = tier(u);" in delta_src
          and "t == 1 ? MidEveryTicks : FarEveryTicks" in delta_src
          and "private const float MidInterestRadius = 600f;" in patches,
          "two tiers made everything past 300m equally slow")
    check("Stage 104 the unused legacy delta no longer spends live bandwidth",
          "public void TuneForFrame(float frameMs)" in delta_src
          and "frameMs > 33f" in delta_src
          and "FarEveryTicks = 8" in delta_src
          and "_delta.BuildDelta()" not in patches
          and "_delta.BuildSnapshot()" not in patches
          and verified("殖民地回归：已无消费者的旧移动通道不再占用实时带宽")
          and verified("入房同步：基线不再夹带无人消费的重复移动快照"),
          "units and groups already carry the renderable state; a second raw movement stream only competed for send time")
    # Stage 105: latency/bandwidth budget. Squad orders and wounds are the two
    # state changes a guest feels directly; both are filtered before serialization.
    groups105 = (MOD / "src" / "NetGroups.cs").read_text(encoding="utf-8")
    patches105 = (MOD / "src" / "NetPatches.cs").read_text(encoding="utf-8")
    check("Stage 105 a standing squad no longer crosses the wire on every tick",
          verified("Stage 105 a standing squad is not re-sent on every tick")
          and verified("队伍同步：校准后静止队伍不占用下一轮带宽")
          and "_groupClock >= 1f / 30f" in patches105,
          "all squads were re-encoded four times a second even when nobody moved")
    check("Stage 105 a wound is caught in the frame it lands",
          "_combatClock >= 0.05f" in patches105
          and "LastHp.TryGetValue(state.Id, out last)" in combat83
          and "if (!changed) continue;" in combat83,
          "a hit waited a full polling window before the guest could see it")
    check("Stage 106 the slow heartbeat goes out only when values actually move",
          "public static bool SlowStateChanged(SlowState a, SlowState b)" in cmd83
          and "_slowClock >= 0.1f" in patches105
          and verified("殖民地回归：各自库存未变时不会反复发送")
          and "NetCmd.EncSlowState(state)" in patches105
          and "private static NetCmd.SlowState BuildSlowState()" in patches105,
          "an idle room re-sent the whole purse and clock every second")
    # The change caches are global, not per session. Without a targeted full snapshot at
    # seat time a newcomer can watch an empty purse and no squads for up to five seconds.
    check("Stage 105 a joining guest gets the complete ordered baseline before becoming ready",
          "public static List<GroupState> Collect(bool forceFull)" in groups105
          and "public static bool ShouldSend(GroupState now, GroupState prev, bool forceFull)" in groups105
          and "public static List<CombatState> CollectFull()" in combat83
          and re.search(r"LastSentState\.Clear\(\);[\s\S]*?_why = \"unbound\";", groups105) is not None
          and verified("Player vision transport: generated initial baselines exclude hidden groups before the ready marker")
          and verified("Player vision transport: a deferred update is filtered once and precedes ready")
          and verified("殖民地回归：晚加入初始库存属于该客人")
          and verified("入房同步：真实会话将两百支队伍完整拆成四包")
          and verified("入房同步：私人快照不能吞掉已有客人尚未收到的队伍移动")
          and verified("Native combat pacing: wound generation yields within 128 native reads and sends every newcomer wound in bounded packets")
          and verified("Baseline ordering: queued updates, including updates arriving while the marker is blocked, precede the single ready marker")
          and verified("Real TCP baseline: releasing the writer delivers every full frame once and ready only after the final frame"),
          "a newcomer waited for the next periodic full resync to see the real state")
    check("Recipient baselines reset knowledge per connection and preserve live sequence order",
          all(verified(name) for name in (
              "Player vision transport: replacing a connection for the same owner resends its full building baseline",
              "Player vision transport: city-loading broadcasts cannot consume the subsequent complete building baseline",
              "Player vision transport: a repeated baseline keeps the same connection's sight revision increasing",
              "Player vision transport: a repeated baseline replaces prior movement tracks despite a lower source tick",
              "Player vision transport: movement after a repeated baseline advances the actual receiver",
              "Player vision transport: a replacement connection cannot inherit the old movement sequence exhaustion")),
          "executed production transport and receiver behavior")
    check("Construction visibility withdrawal clears older queued workforce without blocking restoration",
          all(verified(name) for name in (
              "Asset vision construction: an older queued structure channel cannot restore workers after ordered withdrawal",
              "Asset vision construction: refreshing the original native worker counter cannot resurrect a hidden roster",
              "Asset vision construction: the same structure workforce can return after a temporary withdrawal")),
          "ordered structure state, withdrawal, native counter refresh and same-generation reveal")
    check("Stage 104 the lobby row shows the round trip",
          verified("Lobby HTTP: the room carries this search's elapsed time")
          and verified("UI title lobby: the row identifies the directory round trip in milliseconds"),
          "players picked a room blind and met the latency after connecting")

    check("Stage 101 the self-check lists only what is broken",
          "if (item.Ok) { fine++; continue; }" in diag
          and "全部就绪，可以放心玩" in diag
          and "－ 号项本角色不用" not in diag,
          "twenty ✓ rows read as chores the player is responsible for")
    check("Stage 101 the HUD says only what the player can act on",
          '"天气有人盯着"' not in hud and '"局面变得更紧"' not in hud
          and '"画面略紧"' not in hud,
          "player-facing status should identify an actionable fact")
    check("Stage 101 the room task speaks plainly",
          "全房任务：凑 " in obj_src,
          "联合订单 told the player nothing about what to do")
    check("Stage 101 the ending belongs to the game",
          "GoalDays" not in (MOD / "src" / "NetEnding.cs").read_text(encoding="utf-8")
          and "public static void Track(int day, int ordersCompleted)"
          in (MOD / "src" / "NetEnding.cs").read_text(encoding="utf-8"),
          "a self-made 21-day victory had replaced the campaign's own ending")

    # ---- Stage 107: 基地受损台账 + 一键维修 + 地雷 ----
    hud_src = (MOD / "src" / "ModPackHud.cs").read_text(encoding="utf-8")
    damage_src = (MOD / "src" / "BaseDamageSystem.cs").read_text(encoding="utf-8")
    mine_src = (MOD / "src" / "MinefieldSystem.cs").read_text(encoding="utf-8")
    check("Stage 107 repair and mine placement are owned by native object panels",
          "public static void SetAction2" not in hud_src
          and "PresentPlacement" not in mine_src
          and "NativeGameplayPlacement.Begin(module.Target, action," in
              (MOD / "src" / "NativeGameplayModule.cs").read_text(encoding="utf-8")
          and "ExecuteSquadPlacement" in
              (MOD / "src" / "GameplayPresentation.cs").read_text(encoding="utf-8"),
          "mine and decoy selection must start map placement instead of registering hidden actions")
    check("Stage 107 damage is read natively and repair goes through StartRepairing",
          'GetProperty("Health"' in damage_src
          and 'GetMethod("GetHealthAmount01"' in damage_src
          and 'GetMethod("StartRepairing"' in damage_src
          and 'SetAction2(RepairActionKey, "一键维修"' not in damage_src
          and verified("Native gameplay module: structure maintenance identifies the colony-wide repair command")
          and "BaseDamagePatches.Apply(_config)" in runner
          and 'SafeTick("basedamage"' in runner
          and "BaseDamagePatches.RemoveAll()" in runner,
          "no HP writes of our own: the game's own repair entry decides cost and workers")
    check("Stage 107 a healthy base shows nothing at all",
          "if (Damaged.Count == 0) return \"\";" in damage_src
          and "ModPackHud.SetDamageLine(BaseDamageControl.Summary())" in damage_src,
          "an always-on line would become wallpaper")
    check("Stage 107 mines reuse the native explosion for visuals, never for damage",
          "Gameplay.Units.Combat.Projectiles.ExplosionsController" in mine_src
          and "Gameplay.Units.Interfaces.EmptyDamageAreaApplier" in mine_src
          and '"CreateExplosion"' in mine_src,
          "the game's particle/sound/camera are the only explosion art we have")
    check("Stage 107 the native explosion is visual-only and damage is applied once",
          "_fRadius.SetValue(settings, 0.01f)" in mine_src
          and "_fDamage.SetValue(settings, 0f)" in mine_src
          and "_subtractHp.Invoke(health, new object[] {" in mine_src
          and "mine.Damage, _enemyReason, null, true" in mine_src
          and verified("地雷存档：恢复后的爆炸使用每颗已放地雷自己的伤害与范围"),
          "leaving native damage on would double-hit every zombie in the radius")
    check("Stage 107 mines are wired into apply / tick / teardown",
          "MinefieldPatches.Apply(_config)" in runner
          and 'SafeTick("minefield"' in runner
          and "MinefieldPatches.RemoveAll()" in runner
          and verified("Gameplay placement: default, squad and weapon cursors install placement and cancel hooks")
          and verified("Gameplay placement protocol: the placement action, owned squad and 3D map coordinate round-trip")
          and verified("Gameplay placement authority: a guest cannot place against another seat's squad")
          and verified("UI gameplay mine: the explicit target creates one mine and pays the existing six-ammo cost once"),
          "native map placement feeds the host-authoritative mine action and obeys lifecycle, ownership and cost")

    # ---- Stage 108: 士气可见化（HUD + 原生面板） ----
    morale_src = (MOD / "src" / "MoraleView.cs").read_text(encoding="utf-8")
    check("Stage 108 a healthy mood adds no status line",
          'if (!IsLow(level)) return "";' in morale_src
          and "SetMoraleLine" in hud_src and "public static void SetMoraleLine" in hud_src
          and "Compose(display, priority, _maxLines)" in hud_src
          and verified("Stage 115 an 18pt HUD drops two rows instead of clipping the last ones")
          and "int[] priority = { 6, 1, 3, 5, 4, 2 };" in hud_src,
          "status text stays data-only; a healthy colony keeps the official panel clean")
    check("Stage 108 the native mood panel is extended only after it fills itself",
          verified("HUD visual: hidden native mood panel leaves its description unchanged")
          and verified("HUD visual: changing live mood reasons removes stale tips without damaging native text"),
          "appending before vanilla writes would be overwritten; appending twice would stack")
    check("Stage 108 morale is read-only: no mood value is written by us",
          "_currentMood =" not in morale_src
          and ".AddModifier(" not in morale_src
          and "why.Length == 0 && string.IsNullOrEmpty(worstId)" in morale_src,
          "writing mood directly would double-punish alongside the faction loyalty layer")
    check("Stage 108 the morale layer is wired into apply / tick / teardown",
          "MoralePatches.Apply(_config)" in runner
          and 'SafeTick("morale"' in runner
          and "MoralePatches.RemoveAll()" in runner
          and '" morale=" + morale' in runner,
          "a layer that is never ticked or torn down is invisible or leaks patches")

    # ---- Stage 109: 士气提示（世界气泡已撤，改走官方悬浮面板） ----
    bubble_src = (MOD / "src" / "MoraleBubble.cs").read_text(encoding="utf-8")
    check("Stage 109 the world-space bubble is gone: no self-built canvas in the morale layer",
          "WorldSpace" not in bubble_src
          and "Activator.CreateInstance" not in bubble_src
          and "UnityEngine.UI.Image" not in bubble_src
          and "MoraleBubble.Tick(_cachedLevel" not in morale_src
          and "MoraleBubble.Remove();" in morale_src,
          "a world bubble is a self-built UI; the official hover panel carries the same text")
    check("Stage 109 the bubble math survives as pure data for the official panel",
          "MaxDistance = 180f" in bubble_src
          and "FadeFrom = 120f" in bubble_src
          and "0.85f + 0.15f * tri" in bubble_src
          and "if (!MoraleBubbleMath.ShouldShow(level))" in bubble_src,
          "keep the same tiers and wording, drop only the canvas that drew them")
    check("Stage 109 morale reads through the game's own hover panel",
          "MoodLayoutPrefix" in morale_src
          and "_fDescription" in morale_src
          and "PanelNote" in morale_src,
          "MoodCanvas.OnPointerEnter postfix appends why / what-to-do on the native panel")

    # ---- Stage 110: 运行时遥测 ----
    # 遥测是「发给别人」的东西，出错一次就是隐私事故或帧率事故，所以每条性质都钉住。
    tel = (MOD / "src" / "Telemetry.cs").read_text(encoding="utf-8")
    sess = (MOD / "src" / "NetSession.cs").read_text(encoding="utf-8")
    check("Stage 110 telemetry uploads off the main thread",
          "_diskThread = new Thread(Persist);" in tel
          and "_diskThread.IsBackground = true;" in tel
          and "Thread uploader = null;" in tel
          and "uploader = new Thread(delegate() { Post(body, batch); });" in tel
          and "_uploadThread = uploader;" in tel
          and "uploader.IsBackground = true;" in tel
          and "try { uploader.Start(); }" in tel
          and verified("Telemetry disk: flush returns while the real local sink is blocked")
          and verified("Telemetry disk: slow storage cannot hold the event collection lock"),
          "一次 HTTP 超时能把主线程卡掉两秒，那就是一帧 0.5fps")
    check("Stage 110 telemetry is bounded and de-duplicated",
          verified("Telemetry batches: failure recovery remains bounded and does not duplicate events")
          and verified("Telemetry disk: local retry backlog keeps the newest 400 events once each")
          and verified("Telemetry rate: remote acknowledgement cannot reset the same error's 60-second allowance")
          and verified("Telemetry rate: expired dynamic diagnostic names are released while fresh events are retained")
          and verified("Telemetry rate: many different warnings cannot clear another warning's 60-second suppression"),
          "没有上限的话一次尸潮的同步警告就能把队列冲爆，把真正的新问题挤掉")
    check("Stage 110 scrubbing happens before an event is queued",
          'f["msg"] = Scrub(Short(message, 320));' in tel
          and "public static string Scrub(" in tel
          and "%USERPROFILE%" in tel and "/home/<user>" in tel,
          "日志一旦发出去就收不回来，脱敏必须在入队前完成")
    check("Stage 110 upload failure can never recurse into telemetry",
          "Interlocked.Increment(ref _uploadFails)" in tel
          and 'ModPackLog.Warn("telemetry upload failed' not in tel,
          "Warn 会被转发成遥测事件，上传失败再写日志就是自己喂自己")
    check("Stage 110 error events flush immediately",
          'if (Add("error", category, name, fill, e))' in tel and "Flush(true);" in tel
          and verified("Telemetry rate: a suppressed error cannot start another disk persistence cycle"),
          "崩溃之后等不到下一个周期，那条错误必须当场发")
    check("Stage 110 the link layer finally reports its own state",
          'Telemetry.Event("net", "link.up"' in sess
          and 'Telemetry.Event("net", "drop"' in sess
          and 'f["phase"] = phaseName;' in sess,
          "连接层原来一条日志都没有：连不上时玩家和日志都是黑盒")
    check("Stage 110 the dropped link is released, not left to GC",
          "INetLink dead = _link;" in sess and "if (dead != null)" in sess
          and "if (_closed)" in (MOD / "src" / "NetLink.cs").read_text(encoding="utf-8"),
          "超时后迟到的 socket 会一直挂着，反复重连能把 fd 用光")
    check("Stage 110 every layer's hook count is stored structurally",
          'Telemetry.Event("layer", "applied"' in (MOD / "src" / "ModPack.cs").read_text(encoding="utf-8")
          and 'f["tick_failures"] = failures;' in (MOD / "src" / "ModPack.cs").read_text(encoding="utf-8"),
          "ready 行有三十个数字，人眼只能看出「好像有值」，机器才能回答「哪层是 0」")
    check("Stage 110 the lobby heartbeat failure reaches the player",
          "public static string HeartbeatProblem" in (MOD / "src" / "NetLobby.cs").read_text(encoding="utf-8")
          and "NetLobby.HeartbeatProblem" in patches_src,
          "房间从大厅掉线后朋友搜不到，房主以前只能等投诉")

    check("Stage 111 telemetry survives a network outage",
          "private static void SavePending" in tel
          and "private static void LoadPending" in tel
          and "IFZ.Telemetry.pending.jsonl" in tel
          and "private const int MaxPendingBytes" in tel,
          "断网期间的事件必须在下次启动时补回去——那正是最需要排查的时段")
    check("Stage 111 failed uploads back off instead of hammering",
          "RetryDelays = { 5f, 15f, 60f, 300f }" in tel
          and "_retryPending && Now() < _nextRetry" in tel
          and "if (_retryStep < RetryDelays.Length) _retryStep++;" in tel,
          "没有退避的话断网时每帧重打，反而把自己拖慢")
    check("Stage 111 every batch is kept on disk until acknowledged",
          verified("Telemetry batches: failed uploads return to the queue and retry without restarting the game")
          and verified("Telemetry batches: shutdown persists both batches and an older acknowledgement cannot delete newer events"),
          "HTTP failure retries and delayed acknowledgements retain every newer pending batch")

    # ---- Stage 112: 遥测隐私告知 ----
    notice = (MOD / "src" / "TelemetryNotice.cs").read_text(encoding="utf-8")
    dec = (MOD / "src" / "DecisionPanel.cs").read_text(encoding="utf-8")
    runner = (MOD / "src" / "ModPack.cs").read_text(encoding="utf-8")
    check("Stage 112 telemetry is disclosed through the game's own popup",
          "public static bool ShowMessage(" in dec
          and "DecisionPopup.DecisionPopupController" in dec
          and "mod处于测试阶段" in notice
          and "一定会做好隐私保护" in notice
          and "后续正式版将移除相关代码" in notice,
          "隐私告知必须走游戏原生弹窗，玩家才认得这不是外挂式弹窗")
    check("Stage 112 the notice shows every launch, once per run",
          "ModPackRunner.GameStarted()" in notice
          and "if (_done) return;" in notice
          and "PlayerPrefs" not in notice      # 测试期每次启动都提醒，不记已读
          and "private const float DelaySeconds = 2.5f" in notice
          and 'SafeTick("notice", () => TelemetryNotice.Tick());' in runner
          and "!Telemetry.Enabled" in notice,
          "只在主菜单弹、进程内只弹一次、关掉遥测不弹；测试期每次都提醒")

    # ---- Stage 116: 自动更新 ----
    # 更新器手里握着的是一条「把别人的 DLL 写进 Managed 目录」的链路，所以每一道
    # 闸门都要能被静态检查抓到，而不是靠读代码时的心情。
    upd = (MOD / "src" / "AutoUpdate.cs").read_text(encoding="utf-8")
    cfg_json = json.loads((MOD / "config" / "modpack.json").read_text(encoding="utf-8"))
    check("Stage 116 the updater is booted with the config and never runs on defaults",
          'RunStartupLayer("updater", () => AutoUpdate.Boot(_config.Update), AutoUpdate.Disable)' in runner
          and 'SafeTick("update", () => AutoUpdate.Tick());' in runner
          and "if (!_booted || !_enabled) return;" in upd
          and cfg_json.get("Update", {}).get("Enabled") is True,
          "没读到配置就不该联网：默认值是「开」，会让关掉更新的人白发一次请求")
    check("Stage 116 updates are only checked on the main menu",
          "bool inGame = ModPackRunner.GameStarted();" in upd
          and "if (inGame) return;" in upd
          and "_offerTried = false;" in upd
          and "if (!_gameTold)" in upd
          and "回主菜单再更新" in upd,
          "在尸潮中间弹更新框，玩家只会点掉，然后抱怨卡了一下；游戏里只留一行 HUD 提示")
    check("Stage 118 coming back from a run re-arms the check, a staged package does not",
          "else if (_wasInGame)" in upd
          and "_wasInGame = true;" in upd
          and "if (!CanRearm(_state)) return;" in upd
          and "return state != 2 && state != 3;" in upd,
          "玩家不重启游戏连着打几局，主菜单里也该看到新版本；但已下载待装那份重查会再下一遍")
    check("Stage 116 the prompt waits for the privacy notice to close",
          "TelemetryNotice.Pending" in upd
          and "DecisionPanel.NativeReady" in upd
          and "public static bool Pending { get { return _showing; } }" in notice
          and "public static bool NativeReady { get { return BindPopup(); } }" in dec,
          "主菜单没有 HUD 画布：弹窗打不开时问题不会显示，只会一直堵在队列里")
    check("Stage 116 downloads are https-only and host-whitelisted",
          "uri.Scheme == Uri.UriSchemeHttps && IsTrustedHost(uri.Host)" in upd
          and "req.AllowAutoRedirect = false;" in upd
          and "private const long MaxDownloadBytes = 24L * 1024 * 1024;" in upd,
          "跟着 302 去任何地方、或者被 http 换包，都是把一个 DLL 塞进 Managed 目录")
    check("Stage 116 the zip reader only takes the one entry it knows",
          "if (string.Equals(name, entryName, StringComparison.Ordinal))" in upd
          and "private const long MaxDllBytes = 8L * 1024 * 1024;" in upd
          and "AssemblyName.GetAssemblyName(path)" in upd,
          "压缩包里可以有条目叫 ..\\..\\evil.dll，名字必须精确等值，落盘后还要验程序集名")
    check("Stage 117 the swap script is pure ascii and waits for the real exit",
          "new ASCIIEncoding()" in upd
          and 'set \\"STAGE=%~dp0staged' in upd
          and "ping -n 4 127.0.0.1" in upd
          and "timeout /t" not in upd,
          "批处理按本地代码页读文件，中文注释会变乱码；timeout 在没有控制台窗口时直接报错")
    check("Stage 117 a staged dll from a failed swap is thrown away at boot",
          "CleanupPreviousRun();" in upd and "丢掉上次没装上的暂存包" in upd,
          "留着一个几周前的包，下次退出时会偷偷换上一个旧的")
    check("Stage 126 protocol 9 updater requires a complete zip and pinned WebRTC runtimes",
          "协议 9 更新必须使用完整发布 zip" in upd
          and "native/win-x64/" in upd
          and "Sha256Hex(native[i])" in upd
          and upd.count("new KeyValuePair<string, string>(") >= 4
          and "copy /Y \\\"%STAGENATIVE%\\\\datachannel.dll\\\"" in upd
          and "IFZ_UPDATE_GATE" in upd and ":rollback" in upd
          and "rollback-incomplete" in upd,
          "managed-only updates would leave old players without the native transport")
    cloudflare_webrtc = (MOD / "src" / "CloudflareWebRtc.cs").read_text(encoding="utf-8")
    guest_teardown = cloudflare_webrtc.split(
        "public sealed class CloudflareWebRtcGuest", 1)[1].split("public void Dispose()", 1)[1]
    check("Stage 126 Cloudflare guest teardown shares one bounded wait",
          "Parallel.Invoke(" in guest_teardown
          and "connection.Dispose();" in guest_teardown
          and "signal.Dispose();" in guest_teardown
          and guest_teardown.index("Parallel.Invoke(")
          < guest_teardown.index("NetLobby.ReleaseReservation(_ticket);"),
          "connection and signalling disposal must not add their shutdown budgets in sequence")

    # ---- Stage 119: 启动期提示的时机与队列归属 ----
    # 2026-11-28 实测那一局的三个时间戳：bootstrap 16:32:52、更新提示 16:33:36、
    # 主菜单真正建好 16:34:37。提示比菜单早一分钟，随后被 20 秒补重试的
    # FactionPatches.Apply -> RemoveAll -> DecisionPanel.Reset 清掉，玩家什么都没看到。
    faction = (MOD / "src" / "FactionSystem.cs").read_text(encoding="utf-8")
    menu_src = (MOD / "src" / "MenuInject.cs").read_text(encoding="utf-8")
    tele_src = (MOD / "src" / "Telemetry.cs").read_text(encoding="utf-8")
    check("Stage 119 re-applying a layer never wipes the whole prompt queue",
          "DecisionPanel.Reset();" not in faction
          and "FactionControl.Reset();" in faction,
          "Apply 开头就是 RemoveAll，启动的补重试会把别的层刚排上队的诉求一起清掉")
    check("Stage 119 boot-time prompts count from the main menu, not from the process",
          "public static float MenuAwakeAt" in menu_src
          and "UnityEngine.Time.unscaledTime;" in menu_src
          and "MenuInject.MenuAwakeAt > 0f" in upd
          and "MenuInject.MenuAwakeAt > 0f" in notice,
          "慢启动时「几秒后」落在 loading 屏上：弹窗看不见，场景重建还会把它吞掉")
    check("Stage 119 the privacy notice waits for the config instead of reading it as off",
          "if (!Telemetry.Booted) return;" in notice
          and "public static bool Booted { get { return _booted; } }" in tele_src,
          "配置没读进来时 Enabled 恒为 false，旧代码顺手置位 _done，这一次运行就再也不弹了")

    # Stage 120: 回归自己不许往生产大厅发遥测。
    # 2026-11-28 实测：跑一次 --harness-only，服务端就多 1 个会话 17 条事件
    # （/api/telemetry/stats 从 26/404 变成 27/421）。机理是 harness 里真的调了
    # ModPackBootstrap.Reload()，那条路径会 Telemetry.Boot(NetLobby.LobbyUrls(), ...)。
    check("Stage 120 the offline harness never posts telemetry to a live lobby",
          "private static void SilenceTelemetry()" in harness_src
          and "SilenceTelemetry();" in harness_src             # Main 里的那次调用
          and '"_booted"' in harness_src
          and '"_enabled"' in harness_src
          and '"Endpoints"' in harness_src
          and "private static bool _booted;" in tele_src
          and "private static bool _enabled;" in tele_src
          and "private static readonly List<string> Endpoints" in tele_src,
          "harness 跑的是真实启动路径，不掐掉的话每次回归都污染生产遥测")

    # Stage 121: 发布包必须自带 Harmony。
    # 1.3.2 的发布包只有 6 个文件，DLL 引用的 0Harmony 2.4.3 既不在原版游戏里、
    # 也没打进包。玩家干净机器上 Unity 直接不加载，主菜单没有联机模式，
    # 而当时的自检全绿——因为那份自检的假游戏目录里预先塞了 0Harmony.dll。
    release_ps1 = (MOD / "install" / "release" / "install.ps1").read_text(encoding="utf-8-sig")
    build_src = (MOD / "tools" / "build_release.py").read_text(encoding="utf-8")
    try:
        sys.path.insert(0, str(MOD / "tools"))
        import build_release  # noqa: E402
        expected = ["IFZ.ModPack.dll", "0Harmony.dll", "modpack.json", "README.txt",
                    "install.cmd", "uninstall.cmd", "install.ps1"]
        build_release.verify_dependencies(MOD / "bin" / "IFZ.ModPack.dll", expected)
        deps_ok = True
    except SystemExit:
        deps_ok = False
    check("Stage 121 every assembly the dll references ships or is vanilla", deps_ok,
          "0Harmony 2.4.3 是硬引用，缺了 Unity 不加载整个模组")

    p = run([sys.executable, str(MOD / "install" / "selftest_release.py")])
    rs = (p.stdout or "") + (p.stderr or "")
    release_selftest_ok = p.returncode == 0
    tail = [l for l in rs.splitlines() if l.startswith("RELEASE SELFTEST:")]
    check("Stage 121 clean-machine installer test (no harmony in the tree)",
          p.returncode == 0 and "RELEASE SELFTEST: PASS" in rs,
          tail[-1] if tail else "no RELEASE SELFTEST line")

    # Same version does not imply same installer or DLL. Stage the actual candidate
    # with the delivery packager, without publishing or replacing anything in dist.
    ver = build_release.version()
    with tempfile.TemporaryDirectory(prefix="ifz-regression-package-") as tmp:
        zip_path, _ = build_release.stage_archive(Path(tmp), ver, ROOT / "docs" / ("RELEASE-%s.md" % ver))
        p = run([sys.executable, str(MOD / "install" / "selftest_release.py"),
                 "--zip", str(zip_path)])
        zs = (p.stdout or "") + (p.stderr or "")
        ztail = [l for l in zs.splitlines() if l.startswith("RELEASE SELFTEST:")]
        check("Stage 121 the current candidate zip installs on a clean machine",
              p.returncode == 0 and "RELEASE SELFTEST: PASS" in zs,
              ztail[-1] if ztail else "no RELEASE SELFTEST line")
        with zipfile.ZipFile(zip_path) as zf:
            names = zf.namelist()
            packed_sha = hashlib.sha256(zf.read("IFZ.ModPack.dll")).hexdigest()
            check("Stage 121 packaged plugin matches the tested assembly", packed_sha == plugin_tested, packed_sha)
        required_zip = {
            "0Harmony.dll", "IFZ.ModPack.dll", "install.cmd", "uninstall.cmd",
            "install.ps1", "modpack.json", "README.txt", "CHANGELOG.md",
            "native/win-x64/datachannel.dll", "native/win-x64/msvcp140.dll",
            "native/win-x64/vcruntime140.dll", "native/win-x64/vcruntime140_1.dll",
            "licenses/libdatachannel/LICENSE", "licenses/microsoft-vc-runtime/NOTICE.txt",
        }
        check("Stage 121 the zip carries assemblies, WebRTC runtime and licenses",
              required_zip.issubset(set(names)),
              "entries=%d" % len(names))

    def release_verified(name):
        prefix = "PASS  " + name
        return (release_selftest_ok and any(line == prefix or line.startswith(prefix + " | ")
                                          for line in rs.splitlines()))

    check("Stage 121 the release installer copies and registers harmony",
          release_verified("harmony dependency is installed on a clean machine")
          and release_verified("both assemblies registered in ScriptingAssemblies")
          and release_verified("assembly names/types stay aligned"),
          "executed clean-tree copy, SHA256, registration and alignment assertions")
    check("Stage 126 the release installer ships and removes WebRTC native files",
          release_verified("WebRTC native runtime and app-local VC libraries land outside Managed")
          and release_verified("WebRTC native files removed on uninstall"),
          "native runtime is installed outside Managed and cleaned by its recorded ownership")
    check("Stage 121 uninstall removes only a harmony it installed",
          release_verified("both dlls removed")
          and release_verified("foreign harmony restored on uninstall"),
          "executed clean-tree removal and preexisting-byte restoration")
    check("Stage 121 the installer reports what it did",
          release_verified("install report says OK"),
          "read the report generated by the executed installer")
    check("Stage 121 packaging refuses a build with an unbacked reference",
          "verify_dependencies(" in build_src and '"0Harmony.dll"' in build_src
          and "打包缺依赖" in build_src)
    check("Stage 126 packaging refuses an unconfigured Cloudflare control plane",
          "verify_cloudflare_defaults()" in build_src
          and "CloudflareDefaultUrl" in build_src
          and ".workers.dev" in build_src
          and "verify_cloudflare_defaults()" in build_src.split("def main():", 1)[-1],
          "protocol 9 release needs both the formal custom domain and workers.dev fallback")

    # Stage 122: 大厅节点列表下发。加一台服务器不该要求发版，而「配置里有就用配置」
    # 加上「安装器保留已有配置」这两条叠起来，会让改默认值对老玩家完全无效。
    servers_src = (MOD / "src" / "NetServers.cs").read_text(encoding="utf-8")
    check("Stage 122 the lobby publishes a node list of its own",
          'if path == "/api/servers"' in server_src
          and "SERVERS_FILE" in server_src
          and "IFZ_SERVERS_FILE" in server_src
          and "def _servers_list()" in server_src
          and "SERVER_LIST_TTL" in server_src,
          "加一台机器应该是改文件，不是重新编译客户端")
    check("Stage 122 a broken node list never takes the lobby down",
          "if not out:\n        out = list(DEFAULT_SERVERS)" in server_src
          and "except (OSError, ValueError, AttributeError):" in server_src,
          "下发故障最多让列表旧一点，不能让玩家开不了房")
    check("Stage 122 the node list lives next to the data, not at a hardcoded path",
          'os.path.join(os.path.dirname(DATA) or ".", "servers.json")' in server_src,
          "容器重建后目录会变；写死 /root/... 等于换台机器就丢列表")
    check("Stage 122 the client validates everything it is handed",
          "public static readonly string[] AllowedDomains" in servers_src
          and "public static string Normalize(string raw)" in servers_src
          and "public static bool ValidHost(string host)" in servers_src
          and "public const int MaxCount = 8" in servers_src
          and "public const int MaxUrlLength = 200" in servers_src
          and "if (!OwnDomain(host) && !approvedIpEndpoint)" in servers_src
          and 'string.Equals(normalized, ApprovedPanelEndpoint' in servers_src,
          "这份列表决定玩家连到哪台机器，等于能改流量去向")
    check("Stage 122 a poisoned cache file is not trusted either",
          servers_src.count("string one = Normalize((string)t);") >= 2
          and "ModPackLog.Warn(\"lobby servers: bad payload: \"" in servers_src,
          "缓存文件在玩家机器上，磁盘不等于可信")
    check("Stage 122 fetching the list never blocks the menu",
          "Thread t = new Thread(() => RefreshLoop(generation, cancel));" in servers_src
          and "t.IsBackground = true;" in servers_src
          and "if (_refreshing || _closed) return;" in servers_src
          and "now - _lastTry >= RetryAfterSeconds" in servers_src,
          "主菜单的点按不能被一次跨境请求拖住，失败也不能每秒重试")
    check("Stage 122 a background refresh keeps the panel's error state",
          verified("Lobby HTTP: a failed directory refresh preserves search feedback and timing")
          and verified("联机全流程：后台大厅请求不会覆盖调用线程保存的错误状态"),
          "后台刷新写 LastError 会让玩家看到根本不存在的大厅报错")
    check("Stage 122 the shipped default no longer pins the list",
          "public static List<string> CustomLobbyUrls()" in menu
          and "if (NetServers.OwnDomain(one)) continue;" in menu
          and "NetServers.Resolve(NetServers.CachePath(configPath))" in menu
          and "if (list.Count == 0) list.Add(NetLobby.DefaultUrl);" not in menu,
          "配置里写着 LobbyUrl、安装器又保留已有配置，两点叠加让发版对老玩家无效")
    check("Stage 122 one address literal, two files",
          'string[] parts = (NetLobby.DefaultUrl ?? "").Split(' in servers_src
          and "public const string DefaultUrl =" in lobby_src,
          "内置地址抄成两份，一定会有一份忘了改")
    check("Stage 122 relay tunnels are bounded per host",
          "private const int RelayMaxLobbies = 3;" in patches
          and "for (int u = 0; u < urls.Count && relayHosts < RelayMaxLobbies; u++)" in patches,
          "列表由服务端下发，不设上限就等于允许别人让房主开几十条跨境 TCP")

    # 服务端函数级真跑：导入没有副作用，不起端口、不碰网络。
    import importlib.util

    probe_dir = tempfile.mkdtemp(prefix="ifz-srv-probe-")
    probe_file = os.path.join(probe_dir, "servers.json")
    probe_env = ("IFZ_LOBBY_DATA", "IFZ_SERVERS_FILE", "IFZ_LOBBY_PORT")
    saved_env = {k: os.environ.get(k) for k in probe_env}
    srv_probe = None
    probe_err = ""
    try:
        os.environ["IFZ_LOBBY_DATA"] = os.path.join(probe_dir, "rooms.json")
        os.environ.pop("IFZ_SERVERS_FILE", None)
        spec = importlib.util.spec_from_file_location(
            "ifz_lobby_probe", MOD / "tools" / "lobby_server.py")
        srv_probe = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(srv_probe)

        def rewrite(payload):
            with open(probe_file, "w", encoding="utf-8") as f:
                if isinstance(payload, str):
                    f.write(payload)
                else:
                    json.dump(payload, f)
            srv_probe._servers_cache["stamp"] = None   # 换台机器就是冷缓存
            return srv_probe._servers_list()

        seeded = srv_probe._servers_list()
        check("Stage 122 a fresh server seeds the list it will serve",
              seeded == srv_probe.DEFAULT_SERVERS and os.path.isfile(probe_file),
              "运维要有一个现成的位置可以覆盖，不用猜格式")

        got = rewrite({"servers": ["http://evil.test:1", "ftp://x.y",
                                   "http://ok.nodaroo.fun:1", "http://ok.nodaroo.fun:1",
                                   123, "", "http://a.b c"]})
        # 服务端只查语法（它自己的文件，运维可信）；域名白名单是客户端的事——
        # 响应要走明文网络，能被改的是那一段。所以 evil.test 在这里合法地活着。
        check("Stage 122 the server serves only what it can parse",
              got == ["http://evil.test:1", "http://ok.nodaroo.fun:1"], str(got))
        check("Stage 122 a corrupt file falls back instead of serving junk",
              rewrite("this is not json at all") == srv_probe.DEFAULT_SERVERS, "回退默认")
        capped = rewrite({"servers": ["http://n%d.nodaroo.fun:1" % i for i in range(20)]})
        check("Stage 122 the server caps how many nodes it hands out",
              len(capped) == srv_probe.MAX_SERVERS == 8, "%d 条" % len(capped))
        check("Stage 122 a bare array is accepted like the documented shape",
              rewrite(["http://bare.nodaroo.fun:1", "http://bare2.nodaroo.fun:2"])
              == ["http://bare.nodaroo.fun:1", "http://bare2.nodaroo.fun:2"],
              "运维手写一个数组不该被拒")

        default_url = re.search(r'public const string DefaultUrl =\s*\n?\s*"([^"]+)"',
                                lobby_src)
        want = [u.strip() for u in (default_url.group(1) if default_url else "").split(",")]
        check("Stage 122 the client fallback and the server seed agree",
              want == srv_probe.DEFAULT_SERVERS,
              "客户端内置 %s / 服务端种子 %s" % (want, srv_probe.DEFAULT_SERVERS))
    except Exception as exc:                                   # noqa: BLE001
        probe_err = "%s: %s" % (type(exc).__name__, exc)
        check("Stage 122 the node list rules can be exercised offline", False, probe_err)
    finally:
        for key in probe_env:
            if saved_env[key] is None:
                os.environ.pop(key, None)
            else:
                os.environ[key] = saved_env[key]

    # Stage 123: the official-UI audit. Every cached line must have a real consumer,
    # every action must be reachable, and no mod code may invent a TMP control.
    npi123 = (MOD / "src" / "NativePanelInject.cs").read_text(encoding="utf-8")
    patches123 = (MOD / "src" / "NetPatches.cs").read_text(encoding="utf-8")
    menus123 = (MOD / "src" / "NetMenus.cs").read_text(encoding="utf-8")
    management123 = (MOD / "src" / "NetMenus.Management.cs").read_text(encoding="utf-8")
    gameplay_module123 = (MOD / "src" / "NativeGameplayModule.cs").read_text(encoding="utf-8")
    cmd123 = (MOD / "src" / "NetCmd.cs").read_text(encoding="utf-8")
    registry123 = (MOD / "src" / "RecoveryTaskRegistry.cs").read_text(encoding="utf-8")
    check("Stage 123 action popups and their dead callback registry are removed",
          not (MOD / "src" / "ModActionHub.cs").exists()
          and "AvailableActions()" not in menus123
          and "SetRecoveryAction" not in (MOD / "src" / "ModPackHud.cs").read_text(encoding="utf-8")
          and "RecoveryTaskRegistry" in management123
          and "Register(" in registry123,
          "native object controls own gameplay actions; recovery has its own message-task registry")
    check("Stage 123 no self-drawn text control survives in the clock path",
          "AddComponent" not in npi123
          and "TextMeshProUGUI" not in npi123
          and "GameObject" not in npi123
          and "sizeDelta" not in npi123
          and "RectTransform" not in npi123,
          "the clock row was a GameObject + TMP component with a hand-set 260x20 rect; "
          "the official tooltip now owns both font and layout")
    check("Stage 123 status text is capped with the shared width model",
          verified("HUD visual: clock tooltip keeps its network and repair rows with oversized status text")
          and verified("HUD visual: native tooltip identity survives each show"),
          "an uncapped 37em line overflowed an 18.6em box; the official tooltip must not "
          "grow across refreshes either")
    check("Stage 123 the action registry has a real official consumer",
          "RecoveryTaskRegistry.Snapshot()" in management123
          and "OpenMessages()" in management123
          and "NativeGameplayPlacement.Begin" in gameplay_module123
          and "GameplayPlacement" in cmd123,
          "recovery tasks are rendered in the native message page and gameplay actions use object panels")
    check("Stage 123 important notices have a native fallback",
          verified("Native dialog: installed clock hooks cannot hide an important main-menu notice"),
          "a notice kept in a hover tooltip is invisible in the main menu and during scene swaps")
    check("Stage 123 no hint points at a button that no longer exists",
          "点左下角" not in patches123
          and "在小队面板点击诱饵并在地图上放置" in patches123
          and '"Mod 操作"' not in menus123,
          "the old hint sent players to a self-drawn button that was removed")

    # Stage 124: 暂停菜单里的联机入口。玩家反馈「进游戏后按 Esc 没有联机选项」，
    # 而日志里注入是成功的——说明坏的不是挂载，是挂载之后的事。
    inject124 = (MOD / "src" / "MenuInject.cs").read_text(encoding="utf-8")
    check("Stage 124 a lone host is not stuck on the words 'connecting'",
          verified("HUD visual: unmeasured latency is distinct from the host or guest connecting"),
          "RttMs is -1 without a peer; the host has nothing in the middle of connecting")
    check("Stage 124 title and pause menus own their entries independently",
          "EntryTaken" not in inject124 and "MenuInject.EntryTaken" not in menus123
          and both_entries(" layout: unloading retires the placed owned entry immediately"),
          "a surviving title menu must never suppress the in-game entry")
    check("Stage 124 that entry opens this run, not the lobby launcher",
          both_entries(": active template entry opens the correct production page")
          and both_entries(" layout: active fallback click opens the correct production page"),
          "in a run the player wants the room panel; asking them to fill a room name and start is a dead end")
    check("Stage 124 placement is measured instead of assumed",
          "LogPlacement(_pendingClone, panelT)" in menus123
          and "button lands outside the panel" in menus123,
          "an entry that is added but lands off the panel reads as 'there is no option at all'")
    check("Stage 124 a scene change retires stale entries and permits reinjection",
          both_entries(": scene destruction clears pending placement before reflection")
          and both_entries(" layout: same-frame reload creates one replacement and can unload before placement")
          and both_entries(" layout: a retired callback cannot reopen the panel"),
          "a destroyed or retired menu must never react to input")

    report = finish_report(results, harness_out, ui_out, source_before, plugin_tested, harness_tested, preset_tested)
    binding_check = report["checks"][-1]
    print(("PASS  " if binding_check["passed"] else "FAIL  ") + binding_check["name"])
    p = run([sys.executable, str(MOD / "tools" / "build_manifest.py")])
    if p.returncode:
        check("final candidate manifest refresh", False, ((p.stdout or "") + (p.stderr or ""))[-1200:])
        report = finish_report(results, harness_out, ui_out, source_before, plugin_tested, harness_tested, preset_tested)
    print("\nREGRESSION:", "PASS" if report["all_passed"] else "FAIL",
          report["passed"], "/", report["total"], "->", REPORT.name)
    return 0 if report["all_passed"] else 1


if __name__ == "__main__":
    sys.exit(main())
