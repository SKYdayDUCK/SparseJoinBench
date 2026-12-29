"""从四组横评原始批次重算进程指标，逐轮比较同配置的外部最小值。"""

import argparse
import csv
from itertools import product
from pathlib import Path
from statistics import median
import sys

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import scorecard


GROUPS = ("current-compare", "selectivity", "selectivity-single", "thread-scaling")
RUNS = range(1, 6)
ITERATIONS = {"small": 128, "sparse": 16, "random": 1, "sorted": 1}
SINGLE = {"hits64": 2048, "hits8192": 128, "hits32768": 32}


def processes(directory, group, axes, cells):
    batches = {(key, run): {} for key in cells for run in RUNS}
    builds, checksums, orders = {}, {}, {}
    header = ["run", "order", "scenario", "engine"]
    if "workers" in axes:
        header.append("workers")
    header += ["build_ns", "hits", "round", "batch_ns", "iterations", "batch_checksum"]
    counts = SINGLE if group == "selectivity-single" else ITERATIONS
    with (directory / "samples.csv").open(encoding="utf-8-sig", newline="") as file:
        reader = csv.DictReader(file, strict=True)
        if reader.fieldnames != header:
            raise ValueError(f"{group} 原始批次表头错误")
        for row in reader:
            key = tuple(row[k] for k in axes) + (row["engine"],)
            run, order, index, build, elapsed, count, hits, checksum = (
                int(row[k]) for k in ("run", "order", "round", "build_ns", "batch_ns",
                                      "iterations", "hits", "batch_checksum"))
            process = key, run
            name = row["scenario"]
            if (None in row or process not in batches or index not in range(15) or index in batches[process]
                    or min(build, elapsed, order) <= 0 or builds.setdefault(process, build) != build
                    or orders.setdefault(process, order) != order or count != counts.get(name, 32)
                    or hits != scorecard.HITS.get(name, scorecard.SELECTIVITY.get(name))
                    or checksums.setdefault(name, checksum) != checksum):
                raise ValueError(f"{group} 第 {reader.line_num} 行无效或重复 {process}")
            batches[process][index] = elapsed / count / 1000

    stats = {}
    for process, values in batches.items():
        if len(values) != 15:
            raise ValueError(f"{group} 缺少批次 {process}")
        times = sorted(values.values())
        stats[process] = dict(zip(scorecard.BASE, (builds[process] / 1e6, times[7], times[13])))
    for key, recorded in cells.items():
        for metric in scorecard.BASE:
            actual = median(stats[key, run][metric] for run in RUNS)
            if actual != float(recorded[metric]):
                raise ValueError(f"{group} {key} {metric} 重算 {actual} 与汇总 {recorded[metric]} 不符")
    return stats


def compare(root, group, rounds, summary):
    candidates, external, axes, metrics = scorecard.GROUPS[group]
    directory = root / group
    cells = scorecard.load(directory / "summary.csv", candidates + external, axes, metrics)
    stats = processes(directory, group, axes, cells)
    for dims, candidate, metric in product(product(*axes.values()), candidates, scorecard.BASE):
        prefix = group, dims[0], dims[1] if len(dims) > 1 else "", candidate, metric
        ratios = []
        for run in RUNS:
            value = stats[dims + (candidate,), run][metric]
            rivals = {name: stats[dims + (name,), run][metric] for name in external}
            best = min(rivals.values())
            names = "|".join(name for name, score in rivals.items() if score == best)
            ratio = value / best
            outcome = "win" if value < best else "loss" if value > best else "tie"
            rounds.append([*prefix, run, value, names, best, ratio, outcome])
            ratios.append(ratio)
        summary.append([*prefix, len(ratios), sum(r < 1 for r in ratios), ratios.count(1),
                        sum(r > 1 for r in ratios), median(ratios), min(ratios), max(ratios)])


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--root", type=Path, default=scorecard.ROOT / "results/revision")
    parser.add_argument("--out", type=Path, required=True)
    args = parser.parse_args()
    rounds, summary = [], []
    for group in GROUPS:
        compare(args.root, group, rounds, summary)
    args.out.mkdir(parents=True, exist_ok=False)
    keys = "group scenario workers candidate metric "
    for name, fields, rows in (
        ("rounds", "run candidate_value external_engine external_value ratio outcome", rounds),
        ("summary", "runs wins ties losses paired_median_ratio min_ratio max_ratio", summary),
    ):
        with (args.out / f"{name}.csv").open("x", encoding="utf-8", newline="") as file:
            writer = csv.writer(file)
            writer.writerow((keys + fields).split())
            writer.writerows(rows)


if __name__ == "__main__":
    main()
