"""离线核验原始实验并汇总同轮差。差为候选减参照，负值计胜，单位沿用指标名。"""

import argparse
from collections import defaultdict
import csv
from decimal import Decimal
import json
from pathlib import Path
from statistics import median
import sys

sys.dont_write_bytecode = True
sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from GapLayout import run as gap
from Mutation import cold
from verify_current import unique_dict


COLD = ("cold-tasks", "cold-queue", "cold-lazy", "cold-pool", "gap-prepared")
INTERVALS = "ready_ns first_ns read_1_ns read_next_8_ns read_next_64_ns total_9_ns total_73_ns".split()
PROCESS = "wall_ms cpu_ms peak_bytes".split()
GAP = ("refresh_ns", "read10_ns", "lookup_ns", "refresh_ns+ids_ns",
       "refresh_ns+read10_ns+lookup_ns+ids_ns")
HEADER = ("experiment size shape metric reference candidate reference_median candidate_median "
          "paired_delta_median wins ties losses").split()


def compare(key, samples, reference, candidate, runs):
    a, b = samples[reference], samples[candidate]
    if set(a) != set(range(1, runs + 1)) or a.keys() != b.keys():
        raise ValueError(f"{key} 配对轮次不完整")
    delta = [b[r] - a[r] for r in a]
    return [*key, reference, candidate, median(a.values()), median(b.values()), median(delta),
            sum(d < 0 for d in delta), delta.count(0), sum(d > 0 for d in delta)]


def config(folder):
    return json.loads((folder / "config.json").read_text("utf-8-sig"), object_pairs_hook=unique_dict)


def gap_rows(folder):
    # 由原驱动依照固定轮序重建所有主键并核对真值，包括未参与本表配对的 unshared。
    gap.verify(folder)
    if "groups" not in config(folder):
        raise ValueError("gap-sharing 需要三组代次共享实验")
    samples = defaultdict(lambda: defaultdict(dict))
    with (folder / "raw.csv").open(encoding="utf-8-sig", newline="") as file:
        for row in csv.DictReader(file, strict=True):
            size, shape, mode, run = int(row["size"]), row["shape"], row["mode"], int(row["run"])
            for metric in GAP:
                # 各段先按进程相加，再对同轮差和两组绝对值分别取中位数。
                samples[size, shape, metric][mode][run] = sum(int(row[name]) for name in metric.split("+"))
    for size, shape in gap.SCENARIOS:
        for metric in GAP:
            key = size, shape, metric
            yield compare((folder.name, *key), samples[key], "contiguous", "single", 12)


def cold_rows(folder):
    cold.replay(folder)
    for filename, metrics in (("intervals.csv", INTERVALS), ("processes.csv", PROCESS)):
        samples = defaultdict(lambda: defaultdict(dict))
        with (folder / filename).open(encoding="utf-8-sig", newline="") as file:
            for row in csv.DictReader(file, strict=True):
                for metric in metrics:
                    value = Decimal(row[metric])
                    if not value.is_finite() or value < 0:
                        raise ValueError(f"{folder.name}/{filename} 第 {row['run']} 轮 {metric} 无效")
                    samples[metric][row["engine"]][int(row["run"])] = value
        for metric in metrics:
            yield compare((folder.name, "", "", metric), samples[metric], "before_auto", "after_auto", 24)


def check_inputs(root):
    cpus = config(root / "gap-sharing")["cpus"]
    baseline = None
    candidates = set()
    for name in COLD:
        data = config(root / name)
        if data.get("prepared", False) != (name == "gap-prepared") or data["cpus"] != cpus:
            raise ValueError(f"{name} 冷启动实验配置或 CPU 亲和性不符")
        hashes = data["sha256"]
        if name == "gap-prepared":
            candidate = hashes["prepared"]
        else:
            if baseline is None:
                baseline = hashes["before"]
            if hashes["before"] != baseline:
                raise ValueError(f"{name} 基线不一致")
            candidate = hashes["after"]
        if candidate in candidates:
            raise ValueError(f"{name} 候选入口重复")
        candidates.add(candidate)


def main():
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument("--root", type=Path, default=Path("results/revision"))
    action = parser.add_mutually_exclusive_group(required=True)
    action.add_argument("--out", type=Path)
    action.add_argument("--verify", type=Path)
    args = parser.parse_args()
    check_inputs(args.root)
    rows = [HEADER, *gap_rows(args.root / "gap-sharing")]
    for name in COLD:
        rows.extend(cold_rows(args.root / name))
    if args.verify:
        with args.verify.open(encoding="utf-8-sig", newline="") as file:
            if list(csv.reader(file, strict=True)) != [list(map(str, row)) for row in rows]:
                parser.error("配对表的表头、行序或数值与离线重算不符")
        print(f"核验通过，共 {len(rows) - 1} 条配对汇总")
    else:
        args.out.parent.mkdir(parents=True, exist_ok=True)
        with args.out.open("x", encoding="utf-8", newline="") as file:
            csv.writer(file).writerows(rows)


if __name__ == "__main__":
    main()
