"""用不同退出位置比较同一诊断程序的累计进程峰值。"""

import argparse
import csv
import hashlib
import json
import math
from pathlib import Path
import shutil
from statistics import median
import subprocess
import sys
import tempfile

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[1]
sys.dont_write_bytecode = True
sys.path.insert(0, str(HERE.parent / "FastRead"))
import compare_publish
import process_metrics
import selectivity
import compare


STAGES = ("main", "read", "import", "snapshot", "full")
VARIANTS = ("default", "size")
RUNS = 5


def publish(work, variant, avx2):
    # 各自独立的项目副本也隔离引用库的 obj、bin 和 Native AOT 链接产物。
    for relative in ("src/SparseJoin", "experiments/Footprint"):
        target = work / relative
        target.mkdir(parents=True)
        for source in (ROOT / relative).iterdir():
            if source.suffix in (".cs", ".csproj", ".props") and source.is_file():
                shutil.copyfile(source, target / source.name)
    for filename in ("ScaleBench.cs", "README.md"):
        shutil.copyfile(ROOT / filename, work / filename)
    flags = compare_publish.publish_args("avx2" if avx2 else "aot")
    if variant == "size":
        flags.append("-p:FootprintSize=true")
    folder = work / "publish"
    subprocess.run(["dotnet", "publish", work / "experiments/Footprint/Footprint.csproj",
                    *flags, "-o", folder], check=True)
    exe = folder / ("Footprint.exe" if sys.platform == "win32" else "Footprint")
    size = sum(p.stat().st_size for p in folder.rglob("*")
               if p.is_file() and p.suffix.lower() not in (".pdb", ".dbg")
               and not any(part.lower().endswith(".dsym") for part in p.relative_to(folder).parts))
    return exe, {"publish_args": flags, "exe_sha256": hashlib.sha256(exe.read_bytes()).hexdigest(),
                 "exe_bytes": exe.stat().st_size, "publish_bytes": size}


def measure(out, work, avx2):
    expected = selectivity.generate(work)
    for filename in ("SHA256SUMS", "reference.csv"):
        shutil.copyfile(work / filename, out / filename)
    builds = {v: publish(work / v, v, avx2) for v in VARIANTS}
    manifest = {"rid": compare_publish.RID, "tfm": compare_publish.TFM,
                "runtime_version": compare_publish.RUNTIME,
                "sdk_version": subprocess.check_output(["dotnet", "--version"], encoding="utf-8").strip(),
                "variants": {v: info for v, (_, info) in builds.items()},
                "size_options": {"OptimizationPreference": "Size", "InvariantGlobalization": True},
                "runs": RUNS, "stages": STAGES, "iterations": selectivity.ITERATIONS,
                "seed": selectivity.SEED, "mode": "bulk", "block_size": 65536,
                "workers": 16, "min_rows": 8192, "warmup_batches": 3, "batches": 15}
    (out / "manifest.json").write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")
    cases = [(name, stage) for name in expected for stage in STAGES]
    stats = {(name, stage, v): [] for name, stage in cases for v in VARIANTS}
    keys = ["run", "order", "scenario", "stage", "variant"]
    fields = ["wall_ms", "cpu_ms", "peak_bytes", "build_ms", "median_us", "p90_us"]
    with (out / "samples.csv").open("x", newline="", encoding="utf-8") as samples, \
            (out / "batches.csv").open("x", newline="", encoding="utf-8") as batches:
        writer, raw = csv.writer(samples), csv.writer(batches)
        writer.writerow(keys + fields + ["reported_count", "batch_checksum"])
        raw.writerow(keys + ["build_ns", "hits", "round", "batch_ns", "iterations", "batch_checksum"])
        for run in range(RUNS):
            print(f"{run + 1}/{RUNS}", flush=True)
            for pos in range(len(cases)):
                name, stage = cases[(pos + run) % len(cases)]
                hits, _ = expected[name]
                count = {"main": 0, "read": selectivity.SIZE, "import": selectivity.SIZE,
                         "snapshot": hits, "full": hits}[stage]
                for offset in range(2):
                    variant = VARIANTS[(offset + run) % 2]
                    key = [run + 1, 2 * pos + offset + 1, name, stage, variant]
                    command = [builds[variant][0], stage, work / "input" / f"{name}.bin",
                               str(selectivity.ITERATIONS)]
                    output, wall, cpu, peak = process_metrics.run(command, None)
                    if not (0 < wall < math.inf and 0 <= cpu < math.inf and peak > 0):
                        raise ValueError(f"{key} 进程指标无效")
                    values = [wall, cpu, peak]
                    checksum = ""
                    if stage == "full":
                        rows = compare.validate(output, "Fast_bulk", expected[name],
                                                selectivity.ITERATIONS, str(key))
                        raw.writerows([*key, *row] for row in rows)
                        times = sorted(row[3] / row[4] / 1000 for row in rows)
                        values.extend([rows[0][0] / 1e6, times[7], times[13]])
                        checksum = rows[0][5]
                    elif output.splitlines() != [f"{stage},{count}"]:
                        raise ValueError(f"{key} 退出标记错误：{output!r}")
                    stats[name, stage, variant].append(values)
                    writer.writerow([*key, *values, *([""] * (len(fields) - len(values))), count, checksum])

    with (out / "summary.csv").open("x", newline="", encoding="utf-8") as file:
        writer = csv.writer(file)
        writer.writerow(["scenario", "stage", "variant", "runs", *fields])
        for key, rows in stats.items():
            values = list(map(median, zip(*rows)))
            writer.writerow([*key, len(rows), *values, *([""] * (len(fields) - len(values)))])


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--out", type=Path, required=True, help="仓库外的新结果目录")
    parser.add_argument("--avx2", action="store_true", help="仅在已确认支持 AVX2 的 x64 主机使用")
    args = parser.parse_args()
    if args.avx2 and not compare_publish.RID.endswith("-x64"):
        parser.error("--avx2 仅限支持 AVX2 的 x64 主机")
    out = args.out.resolve()
    if out.is_relative_to(ROOT) or args.out.is_symlink() or out.exists():
        parser.error("--out 必须是仓库外尚不存在的新目录")
    out.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=out.parent) as work, \
            tempfile.TemporaryDirectory(dir=out.parent) as staging:
        pending = Path(staging)
        measure(pending, Path(work), args.avx2)
        pending.rename(out)


if __name__ == "__main__":
    main()
