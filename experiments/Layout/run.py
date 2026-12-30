import argparse
import csv
import itertools
import math
import subprocess
from pathlib import Path
from statistics import median

parser = argparse.ArgumentParser(description="在五个独立进程中比较源列分页和快照点查")
parser.add_argument("--out", type=Path, required=True)
args = parser.parse_args()
dll = (Path(__file__).resolve().parent / "bin/Release/net8.0/Layout.dll").resolve(strict=True)
args.out.mkdir(parents=True, exist_ok=False)
fields = ("scenario round group variant count value_bytes allocated_bytes import_us "
          "refresh_us after_remove_bytes index_bytes probe_ns probes hits checksum").split()
cases = [("source", name) for name in ("dense", "page16", "page64", "page256", "page1024")]
cases += [("lookup", name) for name in ("Rank", "BinarySearch", "Dense", "Adaptive")]
counts = {"cluster1": 10485, "random1": 10485, "random50": 524288}
# 集中输入占 11 个块。Rank 每块 16 个位图字及前缀，Dense 每块 1024 个行号。
cluster_index = {"Rank": 11 * 16 * 12, "Dense": 11 * 1024 * 4, "BinarySearch": 0, "Adaptive": 0}
groups = {(scenario, *case): [] for scenario, case in itertools.product(counts, cases)}
checksums = {}


def medians(rows):
    return [median(values) if values[0] != "" else "" for values in zip(*rows)]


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
            scenario, turn, group, variant = row[:4]
            key = (scenario, group, variant)
            pending.remove((key, turn))
            metrics = [float(v) if v else "" for v in row[4:]]
            if any(v != "" and (not math.isfinite(v) or v < 0) for v in metrics):
                raise ValueError(row)
            if metrics[0] != counts[scenario] or metrics[4] == "":
                raise ValueError(row)
            if group == "source":
                if ("" in metrics[:6] or metrics[5] != (33554432 if variant == "dense" else 0)
                        or metrics[6:] != [""] * 5):
                    raise ValueError(row)
            elif ("" in metrics[6:] or metrics[-3:-1] != [1572864, 786432]
                  or (scenario == "cluster1" and metrics[6] != cluster_index[variant])
                  or checksums.setdefault(scenario, row[-1]) != row[-1]):
                raise ValueError(row)
            samples[key].append(metrics)
            writer.writerow([process + 1, *row])
        if pending:
            raise ValueError(pending)
        for key, rows in samples.items():
            groups[key].append(medians(rows))
        raw.flush()

with (args.out / "summary.csv").open("w", newline="", encoding="utf-8") as summary:
    writer = csv.writer(summary)
    writer.writerow(["processes", "scenario", "group", "variant", *fields[4:]])
    for key, rows in groups.items():
        writer.writerow([len(rows), *key, *medians(rows)])
print(args.out / "summary.csv")
