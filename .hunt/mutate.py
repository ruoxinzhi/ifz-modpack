"""把一处实现改坏，用来证明契约真的会变红；还原由 git checkout 负责。"""
import sys
from pathlib import Path

what = sys.argv[1]
files = {
    "rank": "modpack/src/NetPatches.cs",
    "seats": "modpack/src/NetPatches.cs",
    "tryall": "modpack/src/NetPatches.cs",
    "port": "modpack/src/MenuInject.cs",
    "diag": "modpack/src/NetDiag.cs",
    "tabs": "modpack/src/NetMenus.cs",
    "curve": "modpack/src/NetDifficulty.cs",
    "grace": "modpack/src/GameplayPatches.cs",
    "milestone": "modpack/src/NetMilestone.cs",
}
if what not in files:
    raise SystemExit("unknown mutation " + what)
p = Path(files[what])
s = p.read_text(encoding="utf-8")

if what == "rank":
    # 排序方向反转：空位最少的排最前。
    t = s.replace("free[j] > free[j - 1]", "free[j] < free[j - 1]")
elif what == "seats":
    # 只在第一台大厅开座位。
    t = s.replace("for (int u = 0; u < urls.Count; u++)", "for (int u = 0; u < 1; u++)")
elif what == "tryall":
    # 客人只试第一台，失败就放弃。
    t = s.replace("for (int t = 0; t < targets.Count; t++)", "for (int t = 0; t < 1; t++)")
elif what == "port":
    # 端口行重新常驻。
    t = s.replace("SetActive(_portRow, (join || host) && _advanced)",
                  "SetActive(_portRow, join || host)")
elif what == "diag":
    # 自检页重新把所有项都列出来。
    t = s.replace("if (item.Ok) { fine++; continue; }", "if (false) { fine++; continue; }")
elif what == "curve":
    # 难度曲线改回旧的陡坡。
    t = s.replace("public static float PerExtraPlayer = 0.12f;",
                  "public static float PerExtraPlayer = 0.5f;")
elif what == "grace":
    # 取消开局保护。
    t = s.replace("private const float GraceHours = 48f;",
                  "private const float GraceHours = 0f;")
elif what == "milestone":
    # 里程碑不发奖励（RewardFor 永远返回 null）。
    t = s.replace("            for (int i = 0; i < Days.Length; i++)\n"
                  "                if (Days[i] == day) return Rewards[i];",
                  "            for (int i = 0; i < Days.Length; i++)\n"
                  "                if (Days[i] == day + 999) return Rewards[i];")
elif what == "curve":
    # 难度曲线改回旧的陡坡。
    t = s.replace("public static float PerExtraPlayer = 0.12f;",
                  "public static float PerExtraPlayer = 0.5f;")
elif what == "grace":
    # 取消开局保护。
    t = s.replace("private const float GraceHours = 48f;",
                  "private const float GraceHours = 0f;")
elif what == "milestone":
    # 里程碑不发奖励（RewardFor 永远返回 null）。
    t = s.replace("if (Days[i] == day) return Rewards[i];",
                  "if (Days[i] == day + 999) return Rewards[i];")
elif what == "tabs":
    # 管理页对所有人常驻。
    t = s.replace("if (hosting) { ids.Add(3); names.Add(TabNames[3]); }", "")

print(("CHANGED " if t != s else "ALREADY ") + what)
p.write_text(t, encoding="utf-8")
