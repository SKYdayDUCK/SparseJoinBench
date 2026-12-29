"""离线核验完整的十二轮稠密导入实验，并生成或复核指定消融与全配置对照。"""

import argparse
from collections import defaultdict
import csv
from pathlib import Path
from statistics import median
import sys

sys.dont_write_bytecode = True
import dense
import layout_report
import run as mutation
import verify


HEADER = "engine stage event reads metric value competitor best ratio wins ties losses".split()
PAIRS = (
    ("span", "entries"), ("direct", "span"), ("paged", "direct"), ("share", "paged"),
    ("vectors", "share"), ("remove", "vectors"), ("range", "remove"), ("overlap", "range"),
    ("range", "nocow"), ("range", "novector"), ("directremove", "direct"),
    ("range", "entries"), ("overlap", "entries"),
)


def reports(root):
    dense.replay(root)
    _, metrics = layout_report.stages(root, defaultdict(list))
    with (root / "trace.csv").open(encoding="utf-8-sig", newline="") as file:
        for row in csv.DictReader(file):
            engine, run = row["engine"], row["run"]
            for name in ("import", "build", "ready", "first"):
                metrics["trace", "", "", name + "_ms"][engine][run] = int(row[name + "_ns"]) / 1e6
            metrics["trace", "", "", "allocated_bytes"][engine][run] = int(row["allocated_bytes"])

    # 每步三个批次共用同一次刷新，按首批取一次，再做进程内聚合。
    refresh = defaultdict(list)
    for run, _, engine, step, k, _, elapsed, *_ in verify.table(root / "raw.csv")[1:]:
        if k == "1":
            step = int(step)
            stage = "first" if step < 4 else "steady"
            refresh[stage, mutation.EVENTS[step % 4], engine, run].append(int(elapsed))
    for (stage, event, engine, run), samples in refresh.items():
        metrics[stage, event, "", "refresh_us"][engine][run] = median(samples) / 1000

    ablations = []
    for candidate, reference in PAIRS:
        selected = {key: {candidate: group[candidate], reference: group[reference]}
                    for key, group in metrics.items()}
        ablations.extend(layout_report.compare(selected, external=(reference,)))
    overall = list(layout_report.compare(metrics, all_configs=True, external=()))
    if len(ablations) != 936 or len(overall) != 864:
        raise ValueError("消融或全配置对照的指标数量不符")
    return {"ablations.csv": ablations, "all-configs.csv": overall}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--root", type=Path, required=True)
    action = parser.add_mutually_exclusive_group(required=True)
    action.add_argument("--out", type=Path)
    action.add_argument("--verify", type=Path)
    args = parser.parse_args()
    tables = reports(args.root)
    if args.verify:
        for name, rows in tables.items():
            if verify.table(args.verify / name) != [HEADER, *(list(map(str, row)) for row in rows)]:
                parser.error(f"{name} 表头、顺序或内容与离线重算不符")
        print("核验通过：936 条消融比较，864 条全配置比较")
        return
    args.out.mkdir(parents=True, exist_ok=False)
    for name, rows in tables.items():
        with (args.out / name).open("x", encoding="utf-8", newline="") as file:
            writer = csv.writer(file)
            writer.writerow(HEADER)
            writer.writerows(rows)


if __name__ == "__main__":
    main()
