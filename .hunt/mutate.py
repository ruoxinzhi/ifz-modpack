"""把一处实现改坏，用来证明契约真的会变红；还原由 git checkout 负责。"""
import sys
from pathlib import Path

p = Path("modpack/src/NetPatches.cs")
s = p.read_text(encoding="utf-8")
what = sys.argv[1]

if what == "rank":
    # 排序方向反转：空位最少的排最前。
    t = s.replace("free[j] > free[j - 1]", "free[j] < free[j - 1]")
elif what == "seats":
    # 只在第一台大厅开座位。
    t = s.replace("for (int u = 0; u < urls.Count; u++)", "for (int u = 0; u < 1; u++)")
elif what == "tryall":
    # 客人只试第一台，失败就放弃。
    t = s.replace("for (int t = 0; t < targets.Count; t++)", "for (int t = 0; t < 1; t++)")
else:
    raise SystemExit("unknown mutation " + what)

print(("CHANGED " if t != s else "ALREADY ") + what)
p.write_text(t, encoding="utf-8")
