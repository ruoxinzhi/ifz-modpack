"""Admit raw candidates into findings.json via hunt_plan.py record.

Severity/confidence/status are set by the referee after the skeptic stage; this script
only applies the finalized table and the shared probe artifacts.
"""
import json
import subprocess
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
SKILL = Path(r"C:\Users\Administrator\.workbuddy\skills\hidden-bug-hunt\scripts\hunt_plan.py")
OUT = ROOT / ".hunt-gameplay"

# key = a distinctive substring of the signature
TABLE = {
 "GameplayPatches.ThreatDirector.Evaluate": dict(  # lens-state signature
    severity="major", confidence="reproduced", status="confirmed",
    artifact=".hunt-gameplay/evidence/raid_rewind_probe.out",
    fix="Evaluate 内在 now < _lastSpawnTime 时回锚两个游标并清掉 _suppressUntil，按 F-008 规范 return。",
    verification="宿主断言 PROBE-REWIND（GameplayTime 72000→0）从 FAIL 变 PASS。"),
 "GameplayTime rewind": dict(  # orchestrator duplicate, kept as the reproduced instance
    severity="major", confidence="reproduced", status="confirmed",
    artifact=".hunt-gameplay/evidence/raid_rewind_probe.out",
    fix="Evaluate 内在 now < _lastSpawnTime 时回锚两个游标并清掉 _suppressUntil，按 F-008 规范 return。",
    verification="宿主断言 PROBE-REWIND（GameplayTime 72000→0）从 FAIL 变 PASS，夜袭/安静升级重新触发。"),
 "SecuritySystem.Tick ->": dict(
    severity="major", confidence="traced", status="confirmed",
    artifact=".hunt-gameplay/evidence/security_seed.txt",
    fix="把 _seeded=true 移到成功 seed 之后，并让探测失败返回可区分的 sentinels 而非 0。",
    verification="首次 Tick 注入 null 控制器、随后恢复：治安恢复为 5*PerLairCleared 且 TryAbsorbRaid 能叫停。"),
 "InfectionSystem.Infect->AdvanceHour": dict(
    severity="minor", confidence="traced", status="confirmed",
    artifact=".hunt-gameplay/evidence/drug_cadence.txt",
    fix="Infect 的首次 NextDrugCheck 也用 Mathf.Max(0.5f, s.DrugCheckHours)。",
    verification="DrugCheckHours=0.2 时首次与后续药检间隔同为 0.5*hourSeconds。"),
 "faction-demand/Alt+1-concede": dict(
    severity="minor", confidence="traced", status="confirmed",
    artifact=".hunt-gameplay/evidence/faction_feedback.txt",
    fix="ResolveConcede 在 !paid 时返回可见拒绝串（或把选项标为不可用）而不是只写日志。",
    verification="库存不足按 Alt+1：面板显示资源不足，忠诚不被改动。"),
 "night-card/Alt+1-resource-swap": dict(
    severity="minor", confidence="traced", status="confirmed",
    artifact=".hunt-gameplay/evidence/night_feedback.txt",
    fix="Take 失败时不执行 Give，并把拒绝串回传 DecisionPanel。",
    verification="口粮不足按 Alt+1：不获得弹药/药品，且看到失败提示。"),
 "resource-display/Friendly-substring": dict(
    severity="minor", confidence="traced", status="confirmed",
    artifact=".hunt-gameplay/evidence/resource_names.txt",
    fix="NetTrade/NetRegions/NetObjective 的展示统一调用 NetTreasury.Word(id)。",
    verification="res_canned_food 在订单行、交易提示、库房面板都显示同一个名字。"),
 "contracts/TitleFor-raw-target": dict(
    severity="minor", confidence="traced", status="confirmed",
    artifact=".hunt-gameplay/evidence/contract_title.txt",
    fix="TitleFor 入参改为 Math.Max(1f, targets[slot])，与 Target 同源。",
    verification="目标配置 0 时标题与判定同为 1。"),
 "decoy/start-ammo-check-1h": dict(
    severity="minor", confidence="traced", status="confirmed",
    artifact=".hunt-gameplay/evidence/decoy_ammo.txt",
    fix="启动门槛改为 AmmoPerHour * DurationHours，或状态行显示 min(6h, stock/ammoPerHour)。",
    verification="库存仅 8 发时状态行不再承诺 6 小时。"),
 "DecisionPanel.Tick + Alt+AlphaN": dict(
    severity="major", confidence="traced", status="needs-review",
    artifact=".hunt-gameplay/evidence/alt_double.txt",
    fix="在 Rewired GetGroupN 的 patch prefix 中当 Alt 按住时返回 false，阻断同帧选组。",
    verification="实机有诉求时按 Alt+1：诉求结算但当前小队编号不变。"),
 "coop/relations-panel + missing-gift": dict(
    severity="major", confidence="traced", status="confirmed",
    artifact=".hunt-gameplay/evidence/gift_unwired.txt",
    fix="在 BuildRelations 增加两个按钮并分别绑定 NetMenus.GiftFood / GiftAmmo。",
    verification="关系页点赠送：目标座位钱包/库房增加对应资源。"),
 "coop/trade-panel + missing-recall": dict(
    severity="minor", confidence="traced", status="confirmed",
    artifact=".hunt-gameplay/evidence/cancel_unwired.txt",
    fix="给 NetTrade.Cancel 增加车队面板按钮或 NetCmd 命令路由。",
    verification="派出车队后点召回：车队从在途列表移除。"),
 "NetCoop.Save": dict(
    severity="major", confidence="traced", status="confirmed",
    artifact=".hunt-gameplay/evidence/netcoop_load.txt",
    fix="在读档钩子 NetPatches.cs:1194 附近与 NetAdmin.Load 并列调用 NetCoop.Load(directory)。",
    verification="存档→重启→进房：座位钱包/基地/停战表从 coop.json 恢复。"),
 "NetObjective.Completed reset on load": dict(
    severity="major", confidence="traced", status="confirmed",
    artifact=".hunt-gameplay/evidence/objective_save.txt",
    fix="CoopSave 增加 NetObjective 的 Completed/Current 字段并在 Load 时 Restore。",
    verification="保存 2/3 订单后读档：HUD 与结局计数都是 2。"),
}

# Verdicts from the independent skeptic stage (brief 06). Update after replies.
VERDICTS = {
 "GameplayPatches.ThreatDirector.Evaluate": ("REAL_BUG", "none"),
 "SecuritySystem.Tick ->": ("REAL_BUG", "none"),
 "InfectionSystem.Infect->AdvanceHour": ("REAL_BUG", "none"),
 "faction-demand/Alt+1-concede": ("REAL_BUG", "none"),
 "night-card/Alt+1-resource-swap": ("REAL_BUG", "none"),
 "resource-display/Friendly-substring": ("REAL_BUG", "none"),
 "contracts/TitleFor-raw-target": ("REAL_BUG", "none"),
 "decoy/start-ammo-check-1h": ("REAL_BUG", "none"),
 "DecisionPanel.Tick + Alt+AlphaN": ("REAL_BUG", "none"),
 "coop/relations-panel + missing-gift": ("REAL_BUG", "none"),
 "coop/trade-panel + missing-recall": ("REAL_BUG", "none"),
 "NetCoop.Save(被调)": ("REAL_BUG", "none"),
 "NetObjective.Completed reset on load": ("REAL_BUG", "none"),
}

raw = [json.loads(l) for l in (OUT / "findings.raw.jsonl").read_text(encoding="utf-8").splitlines() if l.strip()]
verdicts_path = OUT / "verdict-input.json"
if verdicts_path.exists():
    VERDICTS.update(json.loads(verdicts_path.read_text(encoding="utf-8")))

verdicts = {}
for c in raw:
    sig = c["signature"]
    key = next((k for k in TABLE if k in sig), None)
    if not key:
        print("SKIP no table entry:", sig)
        continue
    verdict, kill = VERDICTS.get(key, ("NEEDS_REPRO", "none"))
    if isinstance(c.get("probe"), str):
        c["probe"] = {"kind": "trace", "command": c["probe"]}
    verdicts[sig] = {"verdict": verdict, "kill": kill, "title": c["title"]}
    if verdict == "NOT_A_BUG":
        c["status"] = "dismissed"
        c["confidence"] = "traced"
    else:
        c.update({k: v for k, v in TABLE[key].items() if k != "artifact"})
    c["probe"]["artifact"] = TABLE[key]["artifact"]
    c["probe"]["result"] = (c["probe"].get("result", "") + " | 反驳: " + verdict + "/" + kill)[:1200]
    tmp = OUT / "one-finding.json"
    tmp.write_text(json.dumps(c, ensure_ascii=False), encoding="utf-8")
    p = subprocess.run([sys.executable, str(SKILL), "record", str(ROOT), "--out", str(OUT),
                        "--file", str(tmp), "--cell", c.get("found_by", "")],
                       capture_output=True, text=True, encoding="utf-8", errors="replace")
    print(p.stdout.strip() or p.stderr.strip())

(OUT / "verdicts.json").write_text(json.dumps(verdicts, ensure_ascii=False, indent=1), encoding="utf-8")
print("verdicts", len(verdicts))
