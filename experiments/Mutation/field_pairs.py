"""离线逐对比较 Update8、Update16 与十个外部实现。best 为当前指定对手的中位数。"""

import argparse
from collections import defaultdict
import csv
import json
from pathlib import Path
import sys

sys.dont_write_bytecode = True
import field
import layout_report
import verify


def pairs(root):
    field.replay(root)
    if json.loads((root / "config.json").read_text(encoding="utf-8-sig"))["trial"]:
        raise ValueError("单轮试跑不能用于逐对比较")
    _, metrics = layout_report.stages(root, defaultdict(list))
    rows = ["engine stage event reads metric value external best ratio wins ties losses".split()]
    for candidate in ("Update8", "Update16"):
        for rival in field.EXTERNAL:
            selected = {key: {candidate: group[candidate], rival: group[rival]}
                        for key, group in metrics.items()}
            rows.extend(list(map(str, row)) for row in layout_report.compare(selected, external=(rival,)))
    if len(rows) != 1181:
        raise ValueError(f"预期 1180 条比较，实际 {len(rows) - 1} 条")
    return rows


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--root", type=Path, default=Path("results/revision/field"))
    action = parser.add_mutually_exclusive_group(required=True)
    action.add_argument("--out", type=Path)
    action.add_argument("--verify", type=Path)
    args = parser.parse_args()
    rows = pairs(args.root)
    if args.verify:
        if verify.table(args.verify) != rows:
            parser.error("比较表的表头、行序或内容与离线重算不符")
        print("逐对比较核验通过，共 1180 条")
    else:
        args.out.parent.mkdir(parents=True, exist_ok=True)
        with args.out.open("x", encoding="utf-8", newline="") as file:
            csv.writer(file).writerows(rows)


if __name__ == "__main__":
    main()
