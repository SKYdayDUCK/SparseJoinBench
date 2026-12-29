"""逐格比较已测同轮外部实现，所有指标均为越小越好。

在仓库根目录执行 python experiments/scorecard.py --results results --out results/scorecard
可追加 --groups current-compare mutation 等，默认读取六组各自的 summary.csv。
details.csv 保留每个固定候选及同组同场景、同配置、同指标的外部最小值。
外部并列者用 | 分隔。ratio 为候选值除以外部值。任一比较值为零时
记作 unresolved，不判胜负且比值留空，包括 Windows CPU 计时无法细分的情况。
counts.csv 分组统计，equal_work=false 的 Delta 复用纯函数结果，须独立解读，
不计入等工作量统计。只覆盖各组实际测过的外部实现，不跨组挑选候选或基准。
"""

import argparse
from collections import Counter
import csv
from decimal import Decimal, InvalidOperation
from itertools import product
from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]
EXTERNAL = ("Bevy", "EnTT", "Flecs", "Entitas", "Specs", "EntityX", "Ark", "Ritmo", "Frent", "Goke")
FAST = ("Fast_bulk_JIT", "Fast_bulk_AOT_AVX2")
BASE = ("build_ms", "median_us", "p90_us")
EXTENDED = BASE + ("process_ms", "cpu_ms", "peak_bytes")
MUTATION = ("write_us", "read_us", "total_us")
EVENTS = ("clustered", "scattered", "remove_z", "restore_z")
UPDATES = {"event": EVENTS, "reads": ("1", "9", "73")}
HITS = {"small": 8250, "sparse": 25347, "random": 1056774, "sorted": 1056774}
SELECTIVITY = {f"hits{n}": n for n in (64, 8192, 32768)}
WIDTHS = tuple(f"{mode}{width}" for mode in ("Full", "Delta") for width in (128, 256, 512, 1024, 2048, 4096))
GROUPS = {
    "current-compare": (FAST, EXTERNAL, {"scenario": HITS}, BASE),
    "selectivity": (FAST, EXTERNAL, {"scenario": SELECTIVITY}, EXTENDED),
    "selectivity-single": (("Fast_bulk_JIT", "Fast_single_JIT"), EXTERNAL, {"scenario": SELECTIVITY}, EXTENDED),
    "thread-scaling": (("Fast_bulk_JIT",), ("Bevy", "Specs"),
                       {"scenario": ("random", "sparse"), "workers": ("1", "2", "4", "8", "16")}, EXTENDED),
    "mutation": (("Full", "Delta"), EXTERNAL[:3], UPDATES, MUTATION),
    "mutation-widths": (WIDTHS, EXTERNAL[:3], UPDATES, MUTATION),
}
OUTCOMES = ("win", "tie", "loss", "unresolved")


def load(path, engines, axes, metrics):
    expected = set(product(*axes.values(), engines))
    cells = {}
    required = {"engine", "runs", *axes, *metrics}
    if "event" in axes:
        required.add("refresh_us")
    elif "workers" not in axes:
        required.add("hits")
    with path.open(encoding="utf-8-sig", newline="") as file:
        reader = csv.DictReader(file)
        fields = reader.fieldnames or []
        if len(set(fields)) != len(fields) or not required.issubset(fields):
            raise ValueError(f"{path} 表头重复或缺少字段 {sorted(required.difference(fields))}")
        for row in reader:
            key = tuple(row[field] for field in axes) + (row["engine"],)
            if None in row or key not in expected or row["runs"] != "5":
                raise ValueError(f"{path}:{reader.line_num} 未知或重复组合，或运行数错误 {key}")
            expected.remove(key)
            if "hits" in required and row["hits"] != str(axes["scenario"][row["scenario"]]):
                raise ValueError(f"{path}:{reader.line_num} 命中数不符 {key}")
            values = {}
            for metric in fields:
                if metric in axes or metric in ("engine", "runs", "hits"):
                    continue
                try:
                    value = Decimal(row[metric] or "")
                except InvalidOperation:
                    raise ValueError(f"{path}:{reader.line_num} {metric} 不是数值") from None
                if not value.is_finite() or value < 0:
                    raise ValueError(f"{path}:{reader.line_num} {metric} 必须有限且非负")
                values[metric] = value
            cells[key] = values
    if expected:
        raise ValueError(f"{path} 缺少 {len(expected)} 组，首项 {min(expected)}")
    return cells


def compare_group(results, group, details, counts):
    candidates, external, axes, metrics = GROUPS[group]
    cells = load(results / group / "summary.csv", candidates + external, axes, metrics)
    for candidate in candidates:
        equal_work = "false" if candidate.startswith("Delta") else "true"
        for metric in metrics:
            tally = Counter()
            for key in product(*axes.values()):
                dims = dict(zip(axes, key))
                value = cells[key + (candidate,)][metric]
                competitors = {name: cells[key + (name,)][metric] for name in external}
                best = min(competitors.values())
                winners = "|".join(name for name, score in competitors.items() if score == best)
                note = ""
                if not value or not best:
                    outcome = "unresolved"
                    ratio = ""
                    note = "Windows CPU 计时为零，无法细分" if metric == "cpu_ms" else "比较值为零，无法判定胜负"
                else:
                    ratio = value / best
                    outcome = "win" if value < best else "loss" if value > best else "tie"
                tally[outcome] += 1
                details.append([group, dims.get("scenario", ""), dims.get("workers", ""),
                                dims.get("event", ""), dims.get("reads", ""), candidate, metric,
                                value, winners, best, ratio, outcome, equal_work, note])
            counts.append([group, candidate, metric, equal_work, sum(tally.values()), *(tally[k] for k in OUTCOMES)])


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--results", type=Path, default=ROOT / "results")
    parser.add_argument("--out", type=Path, required=True)
    parser.add_argument("--groups", nargs="+", choices=GROUPS, default=list(GROUPS))
    args = parser.parse_args()
    if len(set(args.groups)) != len(args.groups):
        parser.error("实验组不能重复")
    details, counts = [], []
    for group in args.groups:
        compare_group(args.results, group, details, counts)
    args.out.mkdir(parents=True, exist_ok=False)
    for name, header, rows in (
        ("details", "group scenario workers event reads candidate metric candidate_value external_engine "
                    "external_value ratio outcome equal_work note", details),
        ("counts", "group candidate metric equal_work total " + " ".join(OUTCOMES), counts),
    ):
        with (args.out / f"{name}.csv").open("x", encoding="utf-8", newline="") as file:
            writer = csv.writer(file)
            writer.writerow(header.split())
            writer.writerows(rows)


if __name__ == "__main__":
    main()
