import argparse
import csv
import itertools
import math
import subprocess
from pathlib import Path
from statistics import median

parser = argparse.ArgumentParser(description="比较稠密、分页与紧凑源列")
parser.add_argument("--out", type=Path, required=True)
args = parser.parse_args()
dll = (Path(__file__).resolve().parent / "bin/Release/net8.0/CompactLayout.dll").resolve(strict=True)
args.out.mkdir(parents=True, exist_ok=False)
fields = ("scenario round variant count value_bytes allocated_bytes import_us refresh_us "
          "batch update_bytes update_us remove_bytes remove_us remaining_value_bytes "
          "readd_bytes readd_us restored_value_bytes cleared_value_bytes").split()
counts = {"cluster1": 10485, "random1": 10485, "random50": 524288}
variants = ("dense", "page16", "page1024", "compact")
groups = {key: [] for key in itertools.product(counts, variants)}

with (args.out / "raw.csv").open("w", newline="", encoding="utf-8") as raw:
    writer = csv.writer(raw)
    writer.writerow(["process", *fields])
    for process in range(5):
        result = subprocess.run(["dotnet", str(dll), str(process)], check=True, text=True,
                                stdout=subprocess.PIPE, timeout=120)
        pending = set(itertools.product(groups, ("0", "1")))
        samples = {key: [] for key in groups}
        for row in csv.reader(result.stdout.splitlines()):
            if len(row) != len(fields):
                raise ValueError(row)
            scenario, turn, variant = row[:3]
            key = (scenario, variant)
            pending.remove((key, turn))
            metrics = [float(v) for v in row[3:]]
            if any(not math.isfinite(v) or v < 0 for v in metrics):
                raise ValueError(row)
            count = counts[scenario]
            if (metrics[0] != count or metrics[5] != count // 10 or
                    metrics[-1] != (33554432 if variant == "dense" else 0)):
                raise ValueError(row)
            samples[key].append(metrics)
            writer.writerow([process + 1, *row])
        if pending:
            raise ValueError(pending)
        for key, rows in samples.items():
            groups[key].append(list(map(median, zip(*rows))))
        raw.flush()

with (args.out / "summary.csv").open("w", newline="", encoding="utf-8") as summary:
    writer = csv.writer(summary)
    writer.writerow(["processes", "scenario", "variant", *fields[3:]])
    for key, rows in groups.items():
        writer.writerow([len(rows), *key, *map(median, zip(*rows))])
print(args.out / "summary.csv")
