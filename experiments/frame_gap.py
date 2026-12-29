"""测量休眠后第一次与紧接着第二次完整快照查询的耗时。"""

import argparse
import csv
import hashlib
import json
from pathlib import Path
from statistics import median
import subprocess
import tempfile


ROOT = Path(__file__).resolve().parents[1]
OFFICIAL = ROOT / "results/frameworks"
DLL = ROOT / "experiments/FrameGap/bin/Release/net8.0/FrameGap.dll"
SCENARIOS = ("small", "sparse", "random", "sorted")
MODES = ("auto", "pool")
FIELDS = ("run", "scenario", "mode", "round", "gap_ns", "hits", "first_ns", "second_ns",
          "first_checksum", "second_checksum")


def verify_inputs(directory):
    manifest = []
    for case in SCENARIOS:
        digest = hashlib.sha256()
        with (directory / f"{case}.bin").open("rb") as source:
            for chunk in iter(lambda: source.read(1024 * 1024), b""):
                digest.update(chunk)
        manifest.append(f"{digest.hexdigest()}  input/{case}.bin")
    if manifest != (OFFICIAL / "SHA256SUMS").read_text(encoding="ascii").splitlines():
        raise ValueError("四份输入的 SHA256 与正式实验不一致")

    with (OFFICIAL / "reference.csv").open(encoding="utf-8-sig", newline="") as source:
        records = list(csv.DictReader(source, strict=True))
    if sorted(row["scenario"] for row in records) != sorted(SCENARIOS):
        raise ValueError("参考表场景重复或缺失")
    return {row["scenario"]: (int(row["hits"]), int(row["checksum"])) for row in records}


def measure(fixture, mode, run, expected, writer):
    case = fixture.stem
    label = f"{case} / {mode} / {run}"
    print(label, flush=True)
    output = subprocess.run(["dotnet", DLL, fixture, mode], check=True, stdout=subprocess.PIPE,
                            text=True, encoding="utf-8").stdout.splitlines()
    if len(output) != 15:
        raise ValueError(f"{label} 需要 15 轮，实际 {len(output)} 轮")
    gaps, firsts, seconds = [], [], []
    for index, line in enumerate(output):
        row = tuple(map(int, line.split(",")))
        round_id, gap, hits, first, second, checksum1, checksum2 = row
        if (round_id != index or min(gap, first, second) <= 0 or
                (hits, checksum1) != expected or checksum2 != expected[1]):
            raise ValueError(f"{label} 第 {index} 轮校验失败，收到 {line}")
        writer.writerow((run, case, mode, *row))
        gaps.append(gap)
        firsts.append(first)
        seconds.append(second)
    # 15 轮的最近秩 P90 为升序第 14 项。先统计每个进程，再汇总进程间中位数。
    firsts.sort()
    seconds.sort()
    return median(gaps), firsts[7], firsts[13], seconds[7], seconds[13]


def experiment(args):
    out = args.out
    if out.exists() or out.is_symlink():
        raise ValueError(f"输出路径已存在，拒绝复用：{out}")
    expected = verify_inputs(args.input)
    out.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=out.parent, prefix=f".{out.name}-") as staging:
        pending = Path(staging)
        stats = {(case, mode): [] for case in SCENARIOS for mode in MODES}
        with (pending / "samples.csv").open("x", encoding="utf-8", newline="") as file:
            writer = csv.writer(file)
            writer.writerow(FIELDS)
            for run in range(args.runs):
                for case in SCENARIOS[run % 4:] + SCENARIOS[:run % 4]:
                    for mode in (MODES[::-1] if run % 2 else MODES):
                        record = measure(args.input / f"{case}.bin", mode, run + 1, expected[case], writer)
                        stats[case, mode].append(record)

        with (pending / "summary.csv").open("x", encoding="utf-8", newline="") as file:
            writer = csv.writer(file)
            writer.writerow(["scenario", "mode", "runs", "hits", "gap_median_ms", "first_median_us",
                             "first_p90_us", "second_median_us", "second_p90_us"])
            for (case, mode), records in stats.items():
                gap, *times = map(median, zip(*records))
                writer.writerow([case, mode, args.runs, expected[case][0], gap / 1e6,
                                 *(time / 1e3 for time in times)])
        config = {"runs": args.runs, "warmups": 3, "rounds": 15, "sleep_ms": 16,
                  "block_size": 65536, "workers": 16, "min_rows": 8192, "kernel": "Int32Wide",
                  "modes": MODES, "scenarios": SCENARIOS, "input_sha256": "results/frameworks/SHA256SUMS"}
        with (pending / "config.json").open("x", encoding="utf-8") as file:
            json.dump(config, file, indent=2)
            file.write("\n")
        pending.rename(out)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--input", required=True, type=Path)
    parser.add_argument("--out", required=True, type=Path)
    parser.add_argument("--runs", type=int, default=5)
    options = parser.parse_args()
    if options.runs < 1:
        parser.error("--runs 必须为正整数")
    try:
        experiment(options)
    except (OSError, ValueError, KeyError, csv.Error, subprocess.CalledProcessError) as error:
        parser.exit(1, f"帧间隔实验中止：{error}\n")
