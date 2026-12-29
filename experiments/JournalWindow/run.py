"""用同一测量程序交替启动基线与当前库，独立复核每个样本。"""

import argparse
import csv
import hashlib
import json
import math
from pathlib import Path
import re
from statistics import median
import sys
import tempfile

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "FastRead"))
import process_metrics

SIZE, WIDTH = 262144, 256
WARMUP, SAMPLES, PAIRS = 4, 16, 6
COUNTS = (1, 32, 128, 256, 257)
EVENTS = ("repeat", "spread", "remove", "restore")
FIELDS = ("event writes sample write_ticks refresh_ticks read_ticks total_ticks frequency refresh_bytes "
          "built shared copied full_rebuild recomputed hits checksum").split()


def reference():
    def contribution(i, increment=0):
        return (i % 251 + 1 + increment) * (i % 241 + 1) + i % 239 + 1 + i + 1

    baseline = sum(map(contribution, range(SIZE)))
    expected = {}
    for count in COUNTS:
        ids = [(397 * i % (SIZE // WIDTH)) * WIDTH + 7 for i in range(count)]
        rest = baseline - sum(map(contribution, ids))
        for sample in range(SAMPLES):
            step = sample + WARMUP + 1
            sums = {"repeat": baseline - contribution(7) + contribution(7, count * step),
                    "spread": rest + sum(contribution(i, step) for i in ids),
                    "remove": rest, "restore": baseline}
            for event, checksum in sums.items():
                dirty = 1 if event == "repeat" else count
                copied = dirty * (3 if event in ("remove", "restore") else 1)
                hits = SIZE - count if event == "remove" else SIZE
                expected[event, count, sample] = (dirty, SIZE // WIDTH - dirty, copied,
                                                  "False", dirty, hits, checksum)
    return expected


def validate(output, expected, writer, prefix):
    groups = {(event, count): [] for event in EVENTS for count in COUNTS}
    pending = expected.copy()
    for row in csv.reader(output.splitlines()):
        if len(row) != len(FIELDS):
            raise ValueError(row)
        key = row[0], int(row[1]), int(row[2])
        observed = (*map(int, row[9:12]), row[12], *map(int, row[13:]))
        if pending.pop(key, None) != observed:
            raise ValueError(f"{prefix} 样本重复或状态错误 {row}")
        write, refresh, read, total, frequency, allocated = map(int, row[3:9])
        if (min(write, refresh, read, allocated) < 0 or min(total, frequency) <= 0
                or total != write + refresh + read):
            raise ValueError(f"{prefix} 计时错误 {row}")
        writer.writerow([*prefix, *row])
        groups[key[:2]].append([*(t * 1e6 / frequency for t in (write, refresh, read, total)), allocated])
    if pending:
        raise ValueError(f"{prefix} 缺少 {len(pending)} 条，首条 {next(iter(pending))}")
    return groups


def measure(dlls, out, baseline_commit):
    hashes = {}
    for side, dll in dlls.items():
        hashes[side] = {name: hashlib.sha256(path.read_bytes()).hexdigest()
                        for name, path in (("JournalWindow.dll", dll), ("SparseJoin.dll", dll.with_name("SparseJoin.dll")))}
    if hashes["baseline"]["SparseJoin.dll"] == hashes["current"]["SparseJoin.dll"]:
        raise ValueError("两侧 SparseJoin.dll 相同，请检查构建目录")
    config = dict(sha256=hashes, baseline=baseline_commit, pairs=PAIRS, samples=SAMPLES, warmup=WARMUP,
                  entities=SIZE, block_width=WIDTH, writes=COUNTS, events=EVENTS)
    (out / "config.json").write_text(json.dumps(config, indent=2) + "\n", encoding="utf-8")
    expected = reference()
    stats = {}
    with (out / "raw.csv").open("x", newline="", encoding="utf-8") as raw, \
            (out / "metrics.csv").open("x", newline="", encoding="utf-8") as metrics:
        writer, processes = csv.writer(raw), csv.writer(metrics)
        writer.writerow(["pair", "order", "side", *FIELDS])
        processes.writerow(["pair", "order", "side", "wall_ms", "cpu_ms", "peak_bytes"])
        for pair in range(1, PAIRS + 1):
            for order, side in enumerate(dlls if pair % 2 else reversed(dlls), 1):
                prefix = pair, order, side
                print(*prefix, flush=True)
                output, wall, cpu, peak = process_metrics.run(["dotnet", dlls[side], str(pair)], None)
                if not (0 < wall < math.inf and 0 <= cpu < math.inf and peak > 0):
                    raise ValueError(f"{prefix} 进程指标无效")
                processes.writerow([*prefix, wall, cpu, peak])
                for key, values in validate(output, expected, writer, prefix).items():
                    row = []
                    for column in zip(*values):
                        row.extend((median(column), sorted(column)[math.ceil(0.9 * SAMPLES) - 1]))
                    stats.setdefault((side, *key), []).append(row)
    with (out / "summary.csv").open("x", newline="", encoding="utf-8") as file:
        writer = csv.writer(file)
        fields = [f"{stage}_{stat}_{unit}" for stage, unit in
                  (("write", "us"), ("refresh", "us"), ("read", "us"), ("total", "us"), ("refresh", "bytes"))
                  for stat in ("median", "p90")]
        writer.writerow(["side", "event", "writes", "runs", "samples_per_run", *fields,
                         "built", "shared", "copied", "full_rebuild", "recomputed", "hits"])
        for (side, event, count), rows in stats.items():
            writer.writerow([side, event, count, len(rows), SAMPLES, *map(median, zip(*rows)),
                             *expected[event, count, 0][:-1]])


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    for key in ("baseline", "current", "out"):
        parser.add_argument("--" + key, required=True, type=Path)
    parser.add_argument("--baseline-commit", default="6a16401", help="构建者申报的基线提交 ID")
    args = parser.parse_args()
    if not re.fullmatch(r"[0-9a-f]{7,40}", args.baseline_commit):
        parser.error("--baseline-commit 必须为 7 至 40 位小写十六进制提交 ID")
    if args.out.exists() or args.out.is_symlink():
        parser.error("输出目录必须尚未存在")
    args.out.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=args.out.parent) as staging:
        pending = Path(staging)
        measure({"baseline": args.baseline, "current": args.current}, pending, args.baseline_commit)
        pending.rename(args.out)


if __name__ == "__main__":
    main()
