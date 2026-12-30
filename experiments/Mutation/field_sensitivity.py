"""逐次剔除同一完整轮，比较 Update8、Update16 与十个外部实现中最低的剩余轮次中位数。"""

import argparse
from collections import defaultdict
import csv
import json
from pathlib import Path
from statistics import median
import sys

sys.dont_write_bytecode = True
import field
import layout_report
import verify


def sensitivity(root):
    field.replay(root)
    if json.loads((root / "config.json").read_text(encoding="utf-8-sig"))["runs"] != 12:
        raise ValueError("仅接受 12 轮正式实验")
    _, metrics = layout_report.stages(root, defaultdict(list))
    rows = ["engine stage event reads metric lower ties higher".split()]
    for candidate in ("Update8", "Update16"):
        for key, engines in metrics.items():
            lower = ties = higher = 0
            for omitted in engines[candidate]:
                value = median(v for run, v in engines[candidate].items() if run != omitted)
                best = min(median(v for run, v in engines[name].items() if run != omitted)
                           for name in field.EXTERNAL)
                lower += value < best
                ties += value == best
                higher += value > best
            rows.append(list(map(str, [candidate, *key, lower, ties, higher])))
    if len(rows) != 119:
        raise ValueError(f"预期 118 条比较，实际 {len(rows) - 1} 条")
    return rows


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--root", type=Path, required=True)
    action = parser.add_mutually_exclusive_group(required=True)
    action.add_argument("--out", type=Path)
    action.add_argument("--verify", type=Path)
    args = parser.parse_args()
    rows = sensitivity(args.root)
    if args.verify:
        if verify.table(args.verify) != rows:
            parser.error("敏感性表的表头、行序或内容与离线重算不符")
        print("逐轮剔除核验通过，共 118 条")
    else:
        args.out.parent.mkdir(parents=True, exist_ok=True)
        with args.out.open("x", encoding="utf-8", newline="") as file:
            csv.writer(file).writerows(rows)


if __name__ == "__main__":
    main()
