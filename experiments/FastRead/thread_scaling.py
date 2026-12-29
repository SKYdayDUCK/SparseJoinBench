"""在固定输入上轮换请求线程上限。workers 不代表实际使用的线程或核心数。"""

import argparse
import csv
import hashlib
import json
import os
from pathlib import Path
from statistics import median
import subprocess
import sys
import tempfile

import process_metrics

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[1]
sys.path.insert(0, str(ROOT))
import compare


DLL = HERE / "bin/Release/net8.0/FastRead.dll"
OFFICIAL = ROOT / "results/frameworks"
SCENARIOS = ("random", "sparse")
ENGINES = ("Fast_bulk_JIT", "Bevy", "Specs")
WORKERS = (1, 2, 4, 8, 16)


def reference(directory):
    with (directory / "reference.csv").open(encoding="utf-8-sig", newline="") as file:
        reader = csv.DictReader(file)
        if reader.fieldnames != ["scenario", "universe", "a", "b", "c", "hits", "checksum"]:
            raise ValueError("reference.csv 表头不符")
        rows = [row for row in reader if row["scenario"] in SCENARIOS]
    if sorted(row["scenario"] for row in rows) != sorted(SCENARIOS):
        raise ValueError("reference.csv 缺少场景或有重复项")
    return {row["scenario"]: row for row in rows}


def measure(args, out):
    refs = reference(OFFICIAL)
    if reference(args.input) != refs:
        raise ValueError("输入参考值与 results/frameworks 不符")
    manifest = [line.split() for line in (OFFICIAL / "SHA256SUMS").read_text(encoding="ascii").splitlines()]
    inputs = {}
    for name in SCENARIOS:
        digest = hashlib.sha256((args.input / f"{name}.bin").read_bytes()).hexdigest()
        if [value for value, path in manifest if path == f"input/{name}.bin"] != [digest]:
            raise ValueError(f"{name}.bin SHA256 不符")
        inputs[name] = {"sha256": digest, "hits": int(refs[name]["hits"]), "checksum": int(refs[name]["checksum"])}
    binaries = {"jit_dll": DLL, "jit_library": DLL.with_name("SparseJoin.dll"), "rust": args.rust}
    config = {"runs": args.runs, "engines": ENGINES, "workers": WORKERS, "workers_kind": "requested_limit",
              "iterations": {s: compare.ITERATIONS[s] for s in SCENARIOS}, "mode": "bulk",
              "min_rows": 8192, "block_size": 65536, "inputs": inputs,
              "sha256": {k: hashlib.sha256(path.read_bytes()).hexdigest() for k, path in binaries.items()}}
    (out / "config.json").write_text(json.dumps(config, indent=2) + "\n", encoding="utf-8")
    stats = {(s, e, w): [] for s in SCENARIOS for e in ENGINES for w in WORKERS}
    with (out / "samples.csv").open("x", encoding="utf-8", newline="") as raw, \
            (out / "metrics.csv").open("x", encoding="utf-8", newline="") as metrics:
        samples_writer, metrics_writer = csv.writer(raw), csv.writer(metrics)
        keys = ["run", "order", "scenario", "engine", "workers"]
        samples_writer.writerow(keys + ["build_ns", "hits", "round", "batch_ns", "iterations", "batch_checksum"])
        metrics_writer.writerow(keys + ["process_ms", "cpu_ms", "peak_bytes"])
        for run in range(args.runs):
            for i in range(len(SCENARIOS)):
                name = SCENARIOS[(i + run) % len(SCENARIOS)]
                fixture = args.input / f"{name}.bin"
                expected = inputs[name]["hits"], inputs[name]["checksum"]
                iterations = compare.ITERATIONS[name]
                print(f"run={run + 1} {name}", flush=True)
                for order in range(len(WORKERS) * len(ENGINES)):
                    pos, slot = divmod(order, len(ENGINES))
                    worker_index = (pos + run) % len(WORKERS)
                    workers = WORKERS[worker_index]
                    label = ENGINES[(slot + worker_index + run) % len(ENGINES)]
                    if label == "Fast_bulk_JIT":
                        engine = "Fast_bulk"
                        command = ["dotnet", DLL, fixture, str(iterations), "bulk", str(workers), "8192"]
                        env = None
                    else:
                        engine = label
                        command = [args.rust, fixture, str(iterations), label.lower()]
                        env = dict(os.environ, RAYON_NUM_THREADS=str(workers))
                    key = (run + 1, order + 1, name, label, workers)
                    output, wall, cpu, peak = process_metrics.run(command, env)
                    samples = compare.validate(output, engine, expected, iterations, str(key))
                    samples_writer.writerows((*key, *sample) for sample in samples)
                    metrics_writer.writerow([*key, wall, cpu, peak])
                    times = sorted(sample[3] / iterations / 1e3 for sample in samples)
                    stats[name, label, workers].append((samples[0][0] / 1e6, times[7], times[13], wall, cpu, peak))

    with (out / "summary.csv").open("x", encoding="utf-8", newline="") as file:
        writer = csv.writer(file)
        writer.writerow(["scenario", "engine", "workers", "build_ms", "median_us", "p90_us",
                         "process_ms", "cpu_ms", "peak_bytes", "runs"])
        for key, records in stats.items():
            writer.writerow([*key, *map(median, zip(*records)), args.runs])


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--input", type=Path, required=True)
    parser.add_argument("--rust", type=Path, required=True)
    parser.add_argument("--out", type=Path, default=ROOT / "results/thread-scaling")
    parser.add_argument("--runs", type=compare.positive, default=5)
    args = parser.parse_args()
    args.rust = args.rust.resolve()
    try:
        if args.out.exists() or args.out.is_symlink():
            raise ValueError("输出路径已存在，拒绝覆盖")
        args.out.parent.mkdir(parents=True, exist_ok=True)
        with tempfile.TemporaryDirectory(dir=args.out.parent, prefix=".thread-scaling-") as directory:
            pending = Path(directory)
            measure(args, pending)
            pending.rename(args.out)
    except (OSError, ValueError, csv.Error, subprocess.CalledProcessError) as error:
        parser.exit(1, f"线程上限实验中止：{error}\n")
