"""运行 Release 消融。lookup5 每次含 4096（小）或 65536（大）次探针，shared5 含两次查询。
lifetime5_N 一次为含 N 次查询的完整生命周期。cache5/10 的冷池清空不计时。"""

import argparse
from collections import defaultdict
import csv
import hashlib
import json
import math
import os
from pathlib import Path
import platform
from statistics import median
import subprocess
import tempfile


DLL = Path(__file__).resolve().parent / "Ablations/bin/Release/net8.0/Ablations.dll"
FIELDS = ("run group size variant round order iterations batch_ns allocated_bytes checksum hits "
          "cache_hits cache_misses cache_bytes index_bytes blocks_built columns_copied blocks_shared full_rebuilds").split()
METRICS = ["allocated_bytes", *FIELDS[10:]]
PER_BATCH = {"allocated_bytes", "cache_hits", "cache_misses", "blocks_built",
             "columns_copied", "blocks_shared", "full_rebuilds"}


def metadata(suite, runs):
    script = Path(__file__).resolve()
    root = script.parents[1]
    scope = ["src/SparseJoin", "experiments/Ablations", "experiments/run.py"]
    try:
        commit = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=root,
                                         stderr=subprocess.DEVNULL).decode("ascii").strip()
        clean = not subprocess.check_output(["git", "status", "--porcelain", "--", *scope],
                                            cwd=root, stderr=subprocess.DEVNULL)
    except (FileNotFoundError, subprocess.CalledProcessError):
        commit = clean = "unknown"
    sdk = subprocess.check_output(["dotnet", "--version"], encoding="utf-8").strip().splitlines()[-1]
    runtimes = subprocess.check_output(["dotnet", "--list-runtimes"], encoding="utf-8")
    installed = [line.split()[1] for line in runtimes.splitlines() if line.startswith("Microsoft.NETCore.App ")]
    hashes = {path.name: hashlib.sha256(path.read_bytes()).hexdigest()
              for path in (script, DLL, DLL.with_name("SparseJoin.dll"))}
    return dict(suite=suite, runs=runs, platform=platform.system(), architecture=platform.machine(),
                logical_cpus=os.cpu_count(), sdk_version=sdk, tfm=DLL.parent.name,
                installed_netcore_app_versions=installed, git_commit=commit, source_scope=scope,
                source_clean=clean, sha256=hashes)


def expected_rounds(suite):
    expected = {}

    def add(group, size, rounds, variants):
        for index in range(rounds):
            expected[group, size, index] = set(variants.split())

    if suite != "dynamic":
        for size in (16384, 2097152):
            add("storage5", size, 6, "persistent reconstruct")
            for width in (3, 5, 10):
                add(f"filter{width}", size, 10, "simd scalar")
                add(f"read{width}", size, 8, "scalar_serial simd_serial simd_parallel simd_auto")
            for width in (5, 10):
                add(f"cache{width}", size, 12, "none warm cold")
            for repeats in (1, 8, 64):
                add(f"lifetime5_{repeats}", size, 8, "none cached")
            add("shared5", size, 10, "none prefix3")
            add("full5", size, 9, "project5 project2 project5_cached")
            add("lookup5", size, 9, "Rank Dense BinarySearch")
    if suite != "static":
        size = 1 << 20
        refresh = "full incremental_copy incremental_shared adaptive"
        add("refresh_unchanged", size, 5, refresh)
        add("refresh_unchanged_long", size, 5, "incremental_copy incremental_shared adaptive")
        for scenario in ("value_clustered", "structure_clustered", "value_random", "structure_random",
                         "structure_random_1bp", "structure_random_10bp", "structure_random_1000bp"):
            add(f"refresh_{scenario}", size, 5, refresh)
            add(f"count_{scenario}", size, 5, "direct cached")
        add("block_size_random", size, 5, "block_64 block_1024 block_4096")
    return expected


def collect(run, suite, writer):
    output = subprocess.run(["dotnet", DLL, str(run), suite], check=True,
                            stdout=subprocess.PIPE, text=True, encoding="utf-8").stdout
    samples = defaultdict(list)
    paired = defaultdict(dict)
    for fields in csv.reader(output.splitlines()):
        if len(fields) != len(FIELDS):
            raise ValueError(f"进程 {run} 样本列数错误：{fields}")
        row = dict(zip(FIELDS, fields))
        for key in FIELDS:
            if key not in ("group", "variant"):
                row[key] = float(row[key]) if key == "batch_ns" else int(row[key])
        if (row["run"] != run or row["iterations"] < 1 or not math.isfinite(row["batch_ns"])
                or row["batch_ns"] <= 0 or any(row[key] < 0 for key in METRICS)):
            raise ValueError(f"进程 {run} 样本无效：{row}")
        group, size, variant = row["group"], row["size"], row["variant"]
        if group in ("refresh_unchanged", "refresh_unchanged_long"):
            batch = 8 if group == "refresh_unchanged" else 256
            if row["iterations"] != batch or row["checksum"] != row["hits"] * batch:
                raise ValueError(f"未变更刷新批量或累计行数错误：{row}")
        block = paired[group, size, row["round"]]
        if variant in block:
            raise ValueError(f"重复样本：{row}")
        block[variant] = row
        samples[group, size, variant].append(row)
        writer.writerow(fields)
    expected = expected_rounds(suite)
    if paired.keys() != expected.keys():
        raise ValueError(f"进程 {run} 组别或轮次不符：{sorted(paired.keys() ^ expected.keys())[:5]}")
    for key, block in paired.items():
        if block.keys() != expected[key]:
            raise ValueError(f"进程 {run} {key} 变体不符：{sorted(block.keys() ^ expected[key])}")
        values = {(r["hits"], r["checksum"], r["iterations"]) for r in block.values()}
        orders = sorted(r["order"] for r in block.values())
        if len(values) != 1 or orders != list(range(len(block))):
            raise ValueError(f"进程 {run} 同轮结果或顺序不一致：{key}")
    return samples


def summarize(samples):
    n = len(samples)
    iterations = samples[0]["iterations"]
    if [r["round"] for r in samples] != list(range(n)) or any(r["iterations"] != iterations for r in samples):
        raise ValueError(f"轮号或批量异常：{samples[0]}")
    times = sorted(r["batch_ns"] / iterations / 1000 for r in samples)
    metrics = [median(r[k] for r in samples) / (iterations if k in PER_BATCH else 1) for k in METRICS]
    return n, iterations, median(times), times[math.ceil(n * 0.9) - 1], *metrics


def run_all(out, runs, suite):
    stats = defaultdict(list)
    with (out / "samples.csv").open("x", encoding="utf-8", newline="") as file:
        writer = csv.writer(file)
        writer.writerow(FIELDS)
        for run in range(1, runs + 1):
            samples = collect(run, suite, writer)
            for key, rows in samples.items():
                stats[key].append(summarize(rows))

    with (out / "summary.csv").open("x", encoding="utf-8", newline="") as file:
        writer = csv.writer(file)
        writer.writerow(["group", "size", "variant", "runs", "rounds", "iterations",
                         "median_us", "p90_us", *METRICS])
        for key, records in sorted(stats.items()):
            if len({r[:2] for r in records}) != 1:
                raise ValueError(f"各进程轮数或批量不一致：{key}")
            writer.writerow([*key, runs, *map(median, zip(*records))])
    if suite != "dynamic":
        for size in (16384, 2097152):
            for repeats in (1, 8, 64):
                group = f"lifetime5_{repeats}"
                direct, cached = (median(r[2] for r in stats[group, size, v]) for v in ("none", "cached"))
                print(f"规模 {size}，每周期 {repeats} 次查询，缓存周期耗时 / 无缓存周期耗时 "
                      f"= {cached / direct:.4f}（小于 1 表示缓存更快）")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--runs", type=int, default=5)
    parser.add_argument("--suite", choices=["static", "dynamic", "all"], default="all")
    parser.add_argument("--out", type=Path, default=Path(".bench/ablations"))
    args = parser.parse_args()
    if args.runs < 1:
        parser.error("--runs 必须为正整数")
    if args.out.exists() or args.out.is_symlink():
        parser.error(f"输出路径已存在：{args.out}")
    try:
        args.out.parent.mkdir(parents=True, exist_ok=True)
        with tempfile.TemporaryDirectory(dir=args.out.parent, prefix=".ablations-") as directory:
            pending = Path(directory)
            config = metadata(args.suite, args.runs)
            run_all(pending, args.runs, args.suite)
            if config != metadata(args.suite, args.runs):
                raise ValueError("测量前后源码状态、环境或产物哈希发生变化")
            (pending / "config.json").write_text(json.dumps(config, indent=2) + "\n", encoding="utf-8")
            pending.rename(args.out)
    except (OSError, ValueError, subprocess.CalledProcessError) as error:
        parser.exit(1, f"消融中止：{error}\n")
