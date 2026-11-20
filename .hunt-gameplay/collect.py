"""Append candidate finding objects from stdin (JSON array or one object) to findings.raw.jsonl."""
import json
import sys
from pathlib import Path

out = Path(__file__).with_name("findings.raw.jsonl")
data = json.load(sys.stdin)
items = data if isinstance(data, list) else [data]
with out.open("a", encoding="utf-8") as f:
    for item in items:
        f.write(json.dumps(item, ensure_ascii=False) + "\n")
print("appended", len(items), "candidates; total",
      sum(1 for _ in out.open(encoding="utf-8")))
