"""使用固定历史提交的原版驱动和源码，在仓库外采集动态更新消融数据。"""

import argparse
import csv
import hashlib
import io
import json
import os
from pathlib import Path
from statistics import median
import subprocess
import sys
import tarfile
import tempfile

sys.dont_write_bytecode = True

ROOT = Path(__file__).resolve().parents[2]
REVISION = "b5b212fbf1b958b2ae1221fb5b59f3b94b13305d"
DRIVER = "experiments/Mutation/ablate.py"
SOURCES = (
    "README.md", DRIVER, "experiments/FastRead/process_metrics.py",
    "experiments/Mutation/paired.py", "experiments/Mutation/run.py",
    "experiments/Mutation/Mutation.csproj", "experiments/Mutation/Program.cs",
    *(f"src/SparseJoin/{name}" for name in (
        "BlockExecution.cs", "BlockSumBatch.cs", "Columns.cs", "Execution.cs",
        "IncrementalSum.cs", "Int32Wide.cs", "IntersectionCache.cs", "Mask.cs",
        "MatchCounter.cs", "NativeAot.props", "Query.cs", "Selection.cs", "Snapshot.cs",
        "SnapshotWorkers.cs", "SparseJoin.csproj", "World.cs")),
)

# verify.py 离线回放仅依赖组名和聚合逻辑，无需 Git 历史或构建产物。
WIDTH = 256
MODES = ("Full", "Delta")
EDITS = ("no_world_log", "no_snapshot_changes", "no_dense_copy", "no_dense_rows",
         "dictionary_projection")


def measure(out, dlls):
    import paired
    import run as mutation

    config = {"variants": list(dlls), "modes": MODES, "width": WIDTH, "runs": mutation.RUNS,
              "entities": mutation.N, "events": mutation.EVENTS, "batches": mutation.BATCHES,
              "warmup_steps": 4, "measured_cycles": 3,
              "sha256": {name: {file: hashlib.sha256(dll.with_name(file).read_bytes()).hexdigest()
                                for file in ("Mutation.dll", "SparseJoin.dll")}
                         for name, dll in dlls.items()}}
    (out / "config.json").write_text(json.dumps(config, indent=2) + "\n", encoding="utf-8")
    expected = mutation.reference()
    cases = [(mode, name) for name in dlls for mode in MODES]
    groups = {}
    with (out / "raw.csv").open("x", encoding="utf-8", newline="") as raw_file, \
            (out / "processes.csv").open("x", encoding="utf-8", newline="") as process_file:
        raw, processes = csv.writer(raw_file), csv.writer(process_file)
        keys = ["run", "order", "variant", "mode", "width"]
        raw.writerow(keys + ["step", "k", "write_ns", "refresh_ns", "read_ns", "hits", "batch_checksum"])
        processes.writerow(keys + ["event", "reads", *(metric + "_ns" for metric in paired.METRICS)])
        for index in range(mutation.RUNS):
            for pos in range(len(cases)):
                mode, name = cases[(pos + 5 * index) % len(cases)]
                key = [index + 1, pos + 1, name, mode, WIDTH]
                print(f"{index + 1}/{mutation.RUNS} {name} {mode}", flush=True)
                command = ["dotnet", dlls[name], mode.lower(), str(WIDTH)]
                output = subprocess.check_output(command, text=True, encoding="utf-8")
                samples = {}
                for row, reads, times in mutation.validate(output, mode, expected):
                    raw.writerow([*key, *row])
                    step = row[0]
                    if step >= 4:
                        samples.setdefault((mutation.EVENTS[step % 4], reads), []).append(times)
                for point, rows in samples.items():
                    times = tuple(map(median, zip(*rows)))
                    processes.writerow([*key, *point, *times])
                    for metric, value in zip(paired.METRICS, times):
                        group = groups.setdefault((mode, *point, metric), {})
                        group.setdefault(name, []).append(value)

    with (out / "summary.csv").open("x", encoding="utf-8", newline="") as file:
        writer = csv.writer(file)
        writer.writerow(["mode", "width", "event", "reads", "metric", "variant", "control_us",
                         "variant_us", "ratio", "control_wins", "paired_ratio_median", "runs"])
        for (mode, event, reads, metric), group in groups.items():
            control = group["control"]
            baseline = median(control)
            for name in EDITS:
                values = group[name]
                value = median(values)
                wins = sum(a < b for a, b in zip(control, values))
                ratios = [b / a for a, b in zip(control, values)]
                writer.writerow([mode, WIDTH, event, reads, metric, name, baseline / 1000, value / 1000,
                                 value / baseline, wins, median(ratios), len(values)])


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--out", type=Path, required=True)
    args = parser.parse_args()
    out = args.out.resolve()
    if out.is_relative_to(ROOT) or args.out.is_symlink() or out.exists():
        parser.error("--out 必须是仓库外尚不存在的新目录")
    archive = subprocess.run(
        ["git", "--no-replace-objects", "archive", "--format=tar", REVISION, "--", *SOURCES],
        cwd=ROOT, stdout=subprocess.PIPE,
        env={**os.environ, "GIT_NO_LAZY_FETCH": "1", "GIT_ALLOW_PROTOCOL": ""})
    if archive.returncode:
        parser.error(f"无法提取历史消融源码，请使用完整克隆或手动执行 git fetch origin {REVISION}")
    with tempfile.TemporaryDirectory() as staging:
        missing = set(SOURCES)
        directories = {p.as_posix() for name in SOURCES for p in Path(name).parents}
        with tarfile.open(fileobj=io.BytesIO(archive.stdout), mode="r:") as tar:
            for member in tar:
                if member.isdir() and member.name in directories:
                    continue
                # 只写入清单中的普通文件，拒绝链接、重复项及任何非预期路径。
                if not member.isfile() or member.name not in missing:
                    parser.error(f"历史归档含非预期条目 {member.name!r}")
                missing.remove(member.name)
                target = Path(staging) / member.name
                target.parent.mkdir(parents=True, exist_ok=True)
                with tar.extractfile(member) as source, target.open("xb") as dest:
                    dest.write(source.read())
        if missing:
            parser.error(f"历史归档缺少文件 {sorted(missing)}")
        return subprocess.run([sys.executable, "-B", DRIVER, "--out", str(out)], cwd=staging).returncode


if __name__ == "__main__":
    sys.exit(main())
