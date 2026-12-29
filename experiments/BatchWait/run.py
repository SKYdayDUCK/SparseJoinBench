"""同一快照的八次单独提交与一次批量提交，五进程依次运行。"""
import argparse
import csv
from collections import defaultdict
from pathlib import Path
from statistics import median
import subprocess

HERE = Path(__file__).resolve().parent
HEADER = ("run scenario wait budget round order mode gap_ticks total_ticks frequency hits "
          "sum0 sum1 sum2 sum3 sum4 sum5 sum6 sum7").split()


def stats(values):
    values = sorted(values)
    return median(values), values[(len(values) * 9 - 1) // 10]


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--input", type=Path, required=True)
    parser.add_argument("--out", type=Path, required=True)
    args = parser.parse_args()
    args.out.mkdir(parents=True, exist_ok=False)
    groups = defaultdict(list)
    reference = {}
    with (args.out / "raw.csv").open("x", encoding="utf-8", newline="") as file:
        writer = csv.writer(file)
        writer.writerow(HEADER)
        for run in range(1, 6):
            print(f"BatchWait {run}/5", flush=True)
            output = subprocess.check_output(
                ["dotnet", HERE / "bin/Release/net8.0/BatchWait.dll", args.input, str(run)],
                text=True)
            samples = defaultdict(dict)
            for row in csv.reader(output.splitlines()):
                if len(row) != len(HEADER) or int(row[0]) != run:
                    raise ValueError(row)
                scenario, wait, budget, index, order, mode = row[1:7]
                gap, total, frequency = map(int, row[7:10])
                if (row[10:] != reference.setdefault(scenario, row[10:])
                        or min(gap, total, frequency) <= 0):
                    raise ValueError(row)
                rounds = samples[scenario, wait, budget, mode]
                if int(index) in rounds:
                    raise ValueError(row)
                rounds[int(index)] = gap * 1e3 / frequency, total * 1e6 / frequency
                writer.writerow(row)
            if len(samples) != 16:
                raise ValueError(f"进程 {run} 组数不符")
            for key, rounds in samples.items():
                if set(rounds) != set(range(8)):
                    raise ValueError(key)
                gaps, totals = zip(*rounds.values())
                groups[key].append((*stats(gaps), *stats(totals)))
    with (args.out / "summary.csv").open("x", encoding="utf-8", newline="") as file:
        writer = csv.writer(file)
        writer.writerow("scenario wait budget mode runs rounds_per_run gap_median_ms gap_p90_ms total_median_us total_p90_us".split())
        for key, values in groups.items():
            if len(values) != 5:
                raise ValueError(key)
            writer.writerow([*key, len(values), 8, *map(median, zip(*values))])


if __name__ == "__main__":
    main()
