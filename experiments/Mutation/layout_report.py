"""离线重算布局实验的首循环、稳态、同轮对照与布局成本。"""

import argparse
from collections import defaultdict
import csv
from itertools import product
from math import ceil
from pathlib import Path
from statistics import median
import sys

sys.dont_write_bytecode = True
import layout
import run as mutation
import verify


EXTERNAL = ("Bevy", "EnTT", "Flecs")
TIMES = ("write_us", "refresh_us", "read_us", "total_us")


def stages(folder, tails):
    samples = defaultdict(list)
    for run, _, engine, step, k, write, refresh, read, _, _ in verify.table(folder / "raw.csv")[1:]:
        step = int(step)
        if k == "1":
            reads = elapsed = 0
        reads += int(k)
        elapsed += int(read)
        event = mutation.EVENTS[step % 4]
        key = engine, "first" if step < 4 else "steady", event, reads, run
        total = int(write) + int(refresh) + elapsed
        samples[key].append((int(write), int(refresh), elapsed, total))
        if step >= 4 and k == "1":
            tails["mutation", engine, "", "", "", event].append(total)

    recorded = {(engine, event, int(k)): tuple(map(float, times))
                for engine, event, k, *times, _ in verify.table(folder / "summary.csv")[1:]}
    groups = defaultdict(list)
    metrics = defaultdict(lambda: defaultdict(dict))
    for (engine, stage, event, reads, run), rows in samples.items():
        values = tuple(map(median, zip(*rows)))
        groups[engine, stage, event, reads].append(values)
        for metric, value in zip(TIMES, values):
            if metric == "refresh_us" or (metric == "write_us" and reads != 1):
                continue
            endpoint = "" if metric == "write_us" else reads
            metrics[stage, event, endpoint, metric][engine][run] = value / 1000

    result = []
    for key, rows in groups.items():
        engine, stage, event, reads = key
        values = tuple(median(col) / 1000 for col in zip(*rows))
        if stage == "steady" and recorded[engine, event, reads] != values:
            raise ValueError(f"{key} 与稳态汇总不符")
        result.append([*key, *values])
    for run, _, engine, wall, cpu, peak in verify.table(folder / "processes.csv")[1:]:
        for metric, value in (("wall_ms", float(wall)), ("cpu_ms", float(cpu)), ("peak_bytes", int(peak))):
            metrics["process", "", "", metric][engine][run] = value
    return result, metrics


def compare(metrics, all_configs=False, external=EXTERNAL):
    for key, engines in metrics.items():
        medians = {name: median(runs.values()) for name, runs in engines.items()}
        for engine, runs in engines.items():
            if engine in external:
                continue
            rivals = [name for name in engines if name != engine] if all_configs else external
            best = min(medians[name] for name in rivals)
            competitor = "|".join(name for name in rivals if medians[name] == best)
            value = medians[engine]
            wins = ties = losses = 0
            for run, observed in runs.items():
                other = min(engines[name][run] for name in rivals)
                if observed == 0 or other == 0:
                    continue
                wins += observed < other
                ties += observed == other
                losses += observed > other
            yield [engine, *key, value, competitor, best, value / best if value and best else "", wins, ties, losses]


def costs(path, tails):
    phases = [(-1, "initial"), *product(range(8), ("remove_z", "restore_z"))]
    pending = set(product(range(1, 5), (256, 1024, 4096), ("fixed", "rotating", "moving"), (0, 1), phases))
    rows = verify.table(path)
    if not rows or rows[0] != "run width workload reuse cycle phase elapsed_ns allocated_bytes columns_copied hits".split():
        raise ValueError(f"{path} 表头不符")
    samples = defaultdict(list)
    for run, width, workload, reuse, cycle, phase, elapsed, allocated, copied, hits in rows[1:]:
        run, width, reuse, cycle = map(int, (run, width, reuse, cycle))
        key = run, width, workload, reuse, (cycle, phase)
        values = int(elapsed), int(allocated), int(copied)
        if key not in pending or min(values) < 0 or int(hits) != mutation.N - (32 if phase == "remove_z" else 0):
            raise ValueError(f"{path} 重复或无效样本 {key}")
        pending.remove(key)
        stage = "initial" if cycle < 0 else "first" if cycle == 0 else "steady"
        samples[width, workload, reuse, stage, phase, run].append(values)
        if cycle >= 1:
            tails["cost", "", width, workload, reuse, phase].append(values[0])
    if pending:
        raise ValueError(f"{path} 缺少 {len(pending)} 条，首条 {min(pending)}")
    groups = defaultdict(list)
    for key, values in samples.items():
        groups[key[:-1]].append(tuple(map(median, zip(*values))))
    result = []
    for key, values in groups.items():
        elapsed, allocated, copied = map(median, zip(*values))
        result.append([*key, elapsed / 1000, allocated, copied])
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--root", type=Path, default=Path("results/revision"))
    parser.add_argument("--native", action="store_true", help="读取带 -native 后缀的结果目录")
    parser.add_argument("--updates", action="store_true", help="读取更新实验，不生成布局成本表")
    parser.add_argument("--out", type=Path, required=True)
    args = parser.parse_args()
    suffix = "-native" if args.native else ""
    folder = args.root / (("updates" if args.updates else "layout") + suffix)
    verify.verify(folder, layout, mutation.reference(), native=args.native, updates=args.updates)
    tails = defaultdict(list)
    records, metrics = stages(folder, tails)
    comparisons = list(compare(metrics))
    cost = None if args.updates else costs(args.root / f"layout-cost{suffix}" / "raw.csv", tails)
    tail_rows = []
    for key, values in tails.items():
        values.sort()
        n = len(values)
        tail_rows.append([*key, n, median(values) / 1000, values[ceil(0.9 * n) - 1] / 1000, values[-1] / 1000])
    args.out.mkdir(parents=True, exist_ok=False)
    for name, header, rows in (
        ("stages", "engine stage event reads write_us refresh_us read_us total_us", records),
        ("compare", "engine stage event reads metric value external best ratio wins ties losses", comparisons),
        ("all-configs", "engine stage event reads metric value competitor best ratio wins ties losses",
         compare(metrics, all_configs=True) if args.updates else None),
        ("cost", "width workload reuse stage phase elapsed_us allocated_bytes columns_copied", cost),
        ("tails", "source engine width workload reuse phase count p50_us p90_us max_us", tail_rows),
    ):
        if rows is None:
            continue
        with (args.out / f"{name}.csv").open("x", newline="", encoding="utf-8") as file:
            writer = csv.writer(file)
            writer.writerow(header.split())
            writer.writerows(rows)


if __name__ == "__main__":
    main()
