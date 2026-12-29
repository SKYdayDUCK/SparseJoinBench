"""用五个串行进程对照生产库的等待策略和混合帧聚合。"""
import argparse
import csv
from collections import defaultdict
from pathlib import Path
from statistics import median
import subprocess

HERE = Path(__file__).resolve().parent
RUNS = range(1, 6)
HEADERS = {
    "wait": "run scenario pass order mode round gap_ticks first_ticks batch_ticks batch_size frequency pass_cpu_ms hits checksum",
    "hybrid": "run order mode budget frame step first_block changed changed_rows recomputed hits checksum write_ticks refresh_ticks aggregate_ticks total_ticks frequency",
}


def write(path, header, rows):
    with path.open("x", encoding="utf-8", newline="") as file:
        writer = csv.writer(file)
        writer.writerow(header.split())
        writer.writerows(rows)


def stats(values):
    values = sorted(values)
    return median(values), values[(9 * len(values) - 1) // 10]


def summarize(out, name, header, groups):
    rows = []
    for key, runs in groups.items():
        if set(runs) != set(RUNS):
            raise ValueError(f"{key} 进程不全")
        rows.append([*key, *map(median, zip(*runs.values()))])
    write(out / f"{name}_summary.csv", header, rows)


def wait_summary(out, data):
    samples = defaultdict(list)
    cpu = defaultdict(dict)
    for row in data:
        key = row["scenario"], row["mode"], int(row["run"])
        scale = 1e6 / int(row["frequency"])
        first = int(row["first_ticks"]) * scale
        batch = int(row["batch_ticks"]) * scale
        samples[key].append((int(row["gap_ticks"]) * scale / 1000, first,
                             batch / int(row["batch_size"]), batch, first + batch))
        cpu[key][row["pass"]] = float(row["pass_cpu_ms"])
    groups = defaultdict(dict)
    for key, values in samples.items():
        if len(values) != 16 or len(cpu[key]) != 2:
            raise ValueError(key)
        groups[key[:2]][key[2]] = [len(values), *(v for col in zip(*values) for v in stats(col)),
                                   sum(cpu[key].values())]
    summarize(out, "wait", "scenario mode rounds gap_median_ms gap_p90_ms first_median_us first_p90_us "
              "hot_median_us hot_p90_us batch_median_us batch_p90_us total_median_us total_p90_us cpu_ms", groups)


def hybrid_summary(out, data):
    samples = defaultdict(list)
    reference = {}
    widths = "physical_blocks" in data[0]
    seen = set()
    for row in data:
        frame = int(row["frame"])
        if widths:
            key = row["run"], row["mode"], frame
            if key in seen or frame not in range(-1, 24):
                raise ValueError(row)
            seen.add(key)
            check = (row["hits"], row["checksum"], row["step"], row["first_block"])
            if frame >= 0:
                check += (row["changed"],)
            elif row["changed"] != row["physical_blocks"] or row["changed_rows"] != row["hits"]:
                raise ValueError(row)
        else:
            check = tuple(row[k] for k in ("changed", "changed_rows", "hits", "checksum"))
        if reference.setdefault(frame, check) != check:
            raise ValueError(row)
        scale = 1e6 / int(row["frequency"])
        times = [int(row[k + "_ticks"]) * scale for k in ("write", "refresh", "aggregate", "total")]
        for group in (["initial"] if frame < 0 else ["all", row["changed"]]):
            samples[row["mode"], row["budget"], group, int(row["run"])].append(
                (int(row["recomputed"]), *times, int(row["changed_rows"]), int(row.get("refresh_bytes", 0))))
    groups = defaultdict(dict)
    for key, values in samples.items():
        blocks, write_us, refresh, aggregate, total, rows, allocated = zip(*values)
        groups[key[:3]][key[3]] = (len(values), sum(blocks), median(write_us), median(refresh),
                                   *stats(aggregate), *stats(total), sum(total))
        if widths:
            groups[key[:3]][key[3]] += (sum(rows), sum(allocated), median(allocated), sum(refresh))
    extra = " changed_rows_sum refresh_bytes_sum refresh_bytes_median refresh_sum_us" if widths else ""
    summarize(out, "hybrid", "mode budget changed frames recomputed_sum write_median_us refresh_median_us "
              "aggregate_median_us aggregate_p90_us total_median_us total_p90_us sum_us" + extra, groups)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--input", required=True, type=Path)
    parser.add_argument("--out", required=True, type=Path)
    parser.add_argument("--only", choices=(*HEADERS, "spin", "backends", "widths", "split"))
    args = parser.parse_args()
    args.out.mkdir(parents=True, exist_ok=False)
    table = {"spin": "wait", "split": "wait", "backends": "hybrid", "widths": "hybrid"}.get(args.only, args.only)
    headers = HEADERS.copy()
    if args.only == "widths":
        headers["hybrid"] += " physical_blocks refresh_bytes"
    data = {key: [] for key in HEADERS if not table or key == table}
    per_run = {"wait": {"spin": 128, "split": 256}.get(args.only, 192),
               "hybrid": 150 if args.only == "backends" else 100}
    for run in RUNS:
        print(f"{args.only or 'all'} {run}/5", flush=True)
        output = subprocess.check_output(
            ["dotnet", HERE / "bin/Release/net8.0/ExecutionPolicy.dll", args.input, str(run),
             args.only or "all"], text=True)
        for name, *values in csv.reader(output.splitlines()):
            header = headers[name].split()
            if len(header) != len(values) or int(values[0]) != run:
                raise ValueError(values)
            data[name].append(dict(zip(header, values)))
        for name, rows in data.items():
            if len(rows) != run * per_run[name]:
                raise ValueError(f"{name} 第 {run} 进程行数不符")
    for name, rows in data.items():
        write(args.out / f"{name}_raw.csv", headers[name], (r.values() for r in rows))
        (wait_summary if name == "wait" else hybrid_summary)(args.out, rows)


if __name__ == "__main__":
    main()
