"""同机交替运行两套 Mutation.dll，配对比较每次更新后累计读取的耗时。"""

import argparse
import csv
import hashlib
import json
from pathlib import Path
from statistics import median
import sys
import tempfile

import run as mutation

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "FastRead"))
import process_metrics


WIDTHS = (256, 512, 2048)
CASES = [(mode, width) for mode in ("Full", "Delta") for width in WIDTHS]
METRICS = ("write", "refresh", "read", "total")


def measure(args, out):
    dlls = {"baseline": args.baseline, "candidate": args.candidate}
    config = {
        "runs": args.runs, "widths": WIDTHS, "modes": ["Full", "Delta"],
        "entities": mutation.N, "events": mutation.EVENTS, "batches": mutation.BATCHES,
        "warmup_steps": 4, "measured_cycles": 3, "order": ["AB", "BA"],
        "sha256": {side: {name: hashlib.sha256(path.read_bytes()).hexdigest()
                          for name, path in (("Mutation.dll", dll), ("SparseJoin.dll", dll.with_name("SparseJoin.dll")))}
                   for side, dll in dlls.items()},
    }
    (out / "config.json").write_text(json.dumps(config, indent=2) + "\n", encoding="utf-8")
    expected = mutation.reference()
    pairs = {}
    with (out / "raw.csv").open("x", encoding="utf-8", newline="") as raw_file, \
            (out / "processes.csv").open("x", encoding="utf-8", newline="") as process_file:
        raw = csv.writer(raw_file)
        processes = csv.writer(process_file)
        keys = ["run", "order", "side", "mode", "width"]
        raw.writerow(keys + ["step", "k", "write_ns", "refresh_ns", "read_ns", "hits", "batch_checksum"])
        processes.writerow(keys + ["wall_ms", "cpu_ms", "peak_bytes"])
        for index in range(args.runs):
            sides = list(dlls) if index % 2 == 0 else list(reversed(dlls))
            for pos in range(len(CASES)):
                mode, width = CASES[(pos + index) % len(CASES)]
                results = {}
                for offset, side in enumerate(sides):
                    key = [index + 1, 2 * pos + offset + 1, side, mode, width]
                    print(f"{index + 1}/{args.runs} {mode}{width} {side}", flush=True)
                    command = ["dotnet", dlls[side], mode.lower(), str(width)]
                    output, wall, cpu, peak = process_metrics.run(command, None)
                    processes.writerow([*key, wall, cpu, peak])
                    samples = {}
                    for row, reads, times in mutation.validate(output, mode, expected):
                        raw.writerow([*key, *row])
                        step = row[0]
                        if step >= 4:
                            event = mutation.EVENTS[step % 4]
                            samples.setdefault((event, reads), []).append(times)
                    # 总耗时独立取中位数，避免相加不同轮次的分项中位数。
                    results[side] = {point: tuple(map(median, zip(*values)))
                                     for point, values in samples.items()}
                for point, baseline in results["baseline"].items():
                    for metric, a, b in zip(METRICS, baseline, results["candidate"][point]):
                        pairs.setdefault((mode, width, *point, metric), []).append((a, b))

    with (out / "summary.csv").open("x", encoding="utf-8", newline="") as file:
        writer = csv.writer(file)
        writer.writerow(["mode", "width", "event", "reads", "metric", "baseline_us", "candidate_us",
                         "ratio", "candidate_wins", "paired_ratio_median", "runs"])
        for key, values in pairs.items():
            a_med, b_med = map(median, zip(*values))
            writer.writerow([*key, a_med / 1000, b_med / 1000, b_med / a_med,
                             sum(b < a for a, b in values), median(b / a for a, b in values), len(values)])


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--baseline", type=Path, required=True, help="6a16401 构建的 Mutation.dll")
    parser.add_argument("--candidate", type=Path, default=mutation.DLL)
    parser.add_argument("--out", type=Path, required=True)
    parser.add_argument("--runs", type=int, default=6)
    args = parser.parse_args()
    if args.runs < 1:
        parser.error("--runs 必须为正整数")
    out = args.out
    if out.exists() or out.is_symlink():
        parser.error(f"输出路径已存在：{out}")
    out.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=out.parent, prefix=f".{out.name}-") as staging:
        pending = Path(staging)
        measure(args, pending)
        pending.rename(out)


if __name__ == "__main__":
    main()
