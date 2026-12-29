"""固定批量导入和归并负载，轮换比较线程预算与等待策略。"""

import argparse
import csv
import hashlib
import json
import math
from pathlib import Path
from statistics import median
import sys
import tempfile

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[1]
sys.dont_write_bytecode = True
sys.path[:0] = [str(ROOT), str(HERE.parent / "FastRead")]
import compare
import process_metrics


DLL = HERE / "bin/Release/net8.0/WorkerBudget.dll"
CASES = [(1, "Timed500")] + [(limit, mode) for limit in (4, 8, 9, 16)
                             for mode in ("Timed500", "Park", "Adaptive")] + [(16, "ForHost")]


def measure(args, out):
    official = ROOT / "results/frameworks"
    with (official / "reference.csv").open(encoding="utf-8-sig", newline="") as file:
        refs = {row["scenario"]: row for row in csv.DictReader(file)}
    hashes = {Path(path).stem: digest for digest, path in
              (line.split() for line in (official / "SHA256SUMS").read_text("ascii").splitlines())}
    fixtures = {name: (args.input / f"{name}.bin").resolve() for name in args.scenarios}
    for name, path in fixtures.items():
        if hashlib.sha256(path.read_bytes()).hexdigest() != hashes[name]:
            raise ValueError(f"{name} 输入 SHA256 与原横评不一致")
    config = {"runs": args.runs, "cases": CASES, "mode": "bulk", "block_size": 65536,
              "min_rows": 8192, "iterations": {s: compare.ITERATIONS[s] for s in fixtures},
              "input_sha256": {s: hashes[s] for s in fixtures},
              "sha256": {p.name: hashlib.sha256(p.read_bytes()).hexdigest()
                         for p in (DLL, DLL.with_name("SparseJoin.dll"))}}
    (out / "config.json").write_text(json.dumps(config, indent=2) + "\n", encoding="utf-8")
    groups = {(name, limit, mode): [] for name in fixtures for limit, mode in CASES}
    keys = ["run", "order", "scenario", "requested_limit", "policy"]
    metrics = ["build_ms", "p50_us", "p90_us", "wall_ms", "cpu_ms", "peak_bytes"]
    with (out / "samples.csv").open("x", encoding="utf-8", newline="") as raw, \
            (out / "processes.csv").open("x", encoding="utf-8", newline="") as processes:
        samples, procs = csv.writer(raw), csv.writer(processes)
        samples.writerow(keys + ["build_ns", "hits", "round", "batch_ns", "iterations", "batch_checksum"])
        procs.writerow(keys + ["runtime", "visible_cpus", "limit", "started_workers", "partitions",
                               "blocks", *metrics, "slowest_us", "slowest_round"])
        for run in range(args.runs):
            for i in range(len(fixtures)):
                name = args.scenarios[(run + i) % len(fixtures)]
                ref = refs[name]
                expected = int(ref["hits"]), int(ref["checksum"])
                iterations = compare.ITERATIONS[name]
                for pos in range(len(CASES)):
                    limit, mode = CASES[(pos + 3 * run) % len(CASES)]
                    key = [run + 1, i * len(CASES) + pos + 1, name, limit, mode]
                    print(*key, flush=True)
                    command = ["dotnet", DLL, fixtures[name], str(iterations), str(limit), mode]
                    output, wall, cpu, peak = process_metrics.run(command, None)
                    if not (0 < wall < math.inf and 0 <= cpu < math.inf and peak > 0):
                        raise ValueError(f"{key} 进程指标无效")
                    *lines, info = output.splitlines()
                    tag, runtime, *fields = info.split(",")
                    cpus, cap, started, blocks = map(int, fields)
                    budget = min(16, max(1, cpus - 1)) if mode == "ForHost" else limit
                    partitions = max(1, min(budget, blocks, expected[0] // 8192))
                    if (tag != "budget" or not runtime or cpus < 1 or cap != budget or
                            blocks != math.ceil(int(ref["universe"]) / 65536) or started + 1 != partitions):
                        raise ValueError(f"{key} 分区统计异常：{info}")
                    rows = compare.validate("\n".join(lines), "Fast_bulk", expected, iterations, str(key))
                    samples.writerows([*key, *row] for row in rows)
                    times = sorted((row[3] / iterations / 1000, row[2]) for row in rows)
                    values = [rows[0][0] / 1e6, times[7][0], times[13][0], wall, cpu, peak]
                    procs.writerow([*key, runtime, cpus, cap, started, started + 1, blocks, *values, *times[-1]])
                    groups[name, limit, mode].append((values, *times[-1], run + 1))

    with (out / "summary.csv").open("x", encoding="utf-8", newline="") as file:
        writer = csv.writer(file)
        writer.writerow(["scenario", "requested_limit", "policy", "runs", *metrics,
                         "process_p50_p90_us", "slowest_us", "slowest_round", "slowest_run"])
        for key, group in groups.items():
            values = [row[0] for row in group]
            tail = sorted(row[1] for row in values)[math.ceil(0.9 * len(values)) - 1]
            slowest = max(group, key=lambda row: row[1])
            writer.writerow([*key, len(group), *map(median, zip(*values)), tail, *slowest[1:]])


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--input", type=Path, required=True)
    parser.add_argument("--runs", type=compare.positive, default=5)
    parser.add_argument("--scenarios", nargs="+", choices=compare.SCENARIOS, default=["random"])
    parser.add_argument("--out", type=Path, required=True)
    args = parser.parse_args()
    if len(set(args.scenarios)) != len(args.scenarios):
        parser.error("场景不能重复")
    if args.out.exists() or args.out.is_symlink():
        parser.error("请指定新的输出目录")
    args.out.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=args.out.parent, prefix=f".{args.out.name}-") as staging:
        pending = Path(staging)
        measure(args, pending)
        pending.rename(args.out)


if __name__ == "__main__":
    main()
