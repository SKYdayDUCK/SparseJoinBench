"""四核配对比较相同驱动的旧版与新版。差值为后者减前者，负值计胜。"""

import argparse
from collections import defaultdict
import csv
from functools import cache
import hashlib
import json
from math import isfinite
from pathlib import Path
import re
from statistics import median
import sys
import tempfile

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "Mutation"))
sys.path.insert(0, str(ROOT / "FastRead"))
from four_affinity import current_cpus
import process_metrics
from verify_current import unique_dict


CASES = "scalar first inside moving nohistory changed simd recreated explicit_first explicit_inside implicit_first implicit_inside".split()
COUNTS = ("simd", "scalar")
SIZES = (4096, 1048576)
VERSIONS = ("before", "after")
DIVISORS = (7, 11, 13, 17, 19)
KEY = "run order version".split()
PROCESS = [*KEY, "size", "rotation", "wall_ms", "cpu_ms", "peak_bytes"]
RAW = KEY + ("size scenario cpus vector256 step write_ns write_bytes operation_ns operation_bytes "
             "copies hits checksum world_version kept_generation").split()
SUMMARY = "size scenario step metric reference candidate reference_median candidate_median paired_delta_median wins ties losses".split()


def protocol(hashes, cpus):
    if (not isinstance(hashes, dict) or set(hashes) != set(VERSIONS)
            or any(not isinstance(h, str) or not re.fullmatch("[0-9a-f]{64}", h) for h in hashes.values())
            or hashes["before"] == hashes["after"]):
        raise ValueError("需要两个不同的原生入口 SHA-256")
    if (not isinstance(cpus, list) or len(cpus) != 4 or any(type(c) is not int or c < 0 for c in cpus)
            or sorted(set(cpus)) != cpus):
        raise ValueError("请用 Mutation/four_affinity.py 绑定四个不同的逻辑 CPU")
    order = []
    for i in range(12):
        sizes = SIZES if i % 4 < 2 else SIZES[::-1]
        versions = VERSIONS if i % 2 == 0 else VERSIONS[::-1]
        order.append([[v, n, i] for n in sizes for v in versions])
    config = dict(sha256=hashes, cpus=cpus, order=order, cases=CASES, warmup_size=1024, block_size=256,
                  x_page=0, yz_page=256, cross_page=64, stride=32768, first=512, inside=513, moving=[513, 514, 513],
                  kept=515, cycles=3, divisors=[251, 241, 239], count_divisors=list(DIVISORS), count_passes=8)
    canonical = json.dumps(config, sort_keys=True, separators=(",", ":")).encode()
    config["protocol_sha256"] = hashlib.sha256(canonical).hexdigest()
    return config


def value(i):
    return (i % 251 + 1) * (i % 241 + 1) + i % 239 + 1 + i + 1


@cache
def baseline(size):
    return sum(map(value, range(size))), sum(all(i % d for d in DIVISORS) for i in range(size))


def reference(size, scenario, step, version):
    total, count = baseline(size)
    if scenario in COUNTS:
        stamps = size + 5 + sum(len(range(0, size, d)) for d in DIVISORS)
        return [0, count, count * 8, stamps, 0]
    gap = 512 if scenario.endswith("first") else 514 if scenario == "moving" and step == 3 else 513
    targets = range(gap, size, 32768)
    n = len(targets)
    changed = scenario == "changed" and step >= 3
    recreated = scenario == "recreated" and step >= 3
    stamps = size + 3 + n * (step + changed + 5 * recreated)
    if changed:
        total += n
    # 满块共享 Y/Z；64 行页不能覆盖一块，恢复时仅 Z 写入过。
    cross = "_" in scenario
    if step == 0:
        copies = size // 256 * (3 if cross else 1)
    elif step % 2 == 0:
        copies = n if cross or scenario == "nohistory" or (recreated and step == 4) else 0
    else:
        total -= sum(map(value, targets))
        if step == 1 or scenario in ("moving", "nohistory") or (recreated and step == 3):
            copies = 3 * n
        elif version == "before" or (changed and step == 3):
            copies = n
        else:
            copies = 0
    return [copies, size - n * (step % 2), total, stamps, 1 + recreated]


def compute(config, execute):
    raw, processes, summary = [RAW], [PROCESS], [SUMMARY]
    samples = defaultdict(dict)
    vector = None
    for run, plan in enumerate(config["order"], 1):
        for order, (version, size, rotation) in enumerate(plan, 1):
            key = [run, order, version]
            lines, timings = execute(version, size, rotation)
            wall, cpu, peak = float(timings[0]), float(timings[1]), int(timings[2])
            if not (isfinite(wall) and wall > 0 and isfinite(cpu) and cpu >= 0 and peak > 0):
                raise ValueError(f"{key} 进程计量错误")
            processes.append([*key, size, rotation, wall, cpu, peak])
            for metric, number in zip(PROCESS[-3:], (wall, cpu, peak)):
                samples[size, "process", 0, metric][version, run] = number
            lines = iter(lines)
            elapsed = 0
            for scenario in CASES[rotation:] + CASES[:rotation]:
                counting = scenario in COUNTS
                for step in range(1 if counting else 7):
                    row = next(lines, [])
                    if len(row) != len(RAW) - len(KEY):
                        raise ValueError(f"{key}/{scenario}/{step} 缺行或字段数量错误")
                    if vector is None:
                        vector = int(row[3])
                    write, write_bytes, operation, allocated = map(int, row[5:9])
                    facts = reference(size, scenario, step, version)
                    expected = [size, scenario, 4, vector, step, write, write_bytes, operation, allocated, *facts]
                    minimum = facts[0] * 4 * (256 - step % 2)
                    if (row != list(map(str, expected)) or vector not in (0, 1)
                            or min(write, write_bytes, allocated) < 0 or operation <= 0
                            or (step == 0 and (write or write_bytes)) or allocated < minimum):
                        raise ValueError(f"{key}/{scenario}/{step} 顺序、计量或真值错误：{row}，预期 {expected}")
                    raw.append([*key, *expected])
                    elapsed += write + operation
                    metrics = ({"count8_ns": operation, "count8_bytes": allocated} if counting else
                               {"refresh_ns": operation, "refresh_bytes": allocated, "copies": facts[0]})
                    if step:
                        metrics.update(write_ns=write, write_bytes=write_bytes, total_ns=write + operation)
                    for metric, number in metrics.items():
                        samples[size, scenario, step, metric][version, run] = number
            if next(lines, None) is not None or elapsed > wall * 1_000_000 + 72:
                raise ValueError(f"{key} 多余行或分段时间超过进程墙钟")

    def pair(group, left, right, a, b):
        delta = [y - x for x, y in zip(a, b)]
        summary.append([*group, left, right, median(a), median(b), median(delta),
                        sum(d < 0 for d in delta), delta.count(0), sum(d > 0 for d in delta)])

    for group, series in samples.items():
        values = [[series[v, i] for i in range(1, 13)] for v in VERSIONS]
        pair(group, *VERSIONS, *values)
        size, scenario, step, metric = group
        if scenario == "simd":
            scalar = samples[size, "scalar", step, metric]
            for v, b in zip(VERSIONS, values):
                pair((size, "count", step, metric), v + "_scalar", v + "_simd",
                     [scalar[v, i] for i in range(1, 13)], b)
    return {"processes.csv": processes, "raw.csv": raw, "summary.csv": summary}


def measure(files, out):
    def hashes():
        return {v: hashlib.sha256(path.read_bytes()).hexdigest() for v, path in files.items()}

    config = protocol(hashes(), current_cpus())

    def execute(version, size, rotation):
        print(rotation + 1, version, size, flush=True)
        stdout, *timings = process_metrics.run([files[version], str(size), str(rotation)], None)
        return csv.reader(stdout.splitlines(), strict=True), timings

    tables = compute(config, execute)
    if current_cpus() != config["cpus"] or hashes() != config["sha256"]:
        raise ValueError("采集前后 CPU 亲和性或入口摘要变化")
    (out / "config.json").write_text(json.dumps(config, indent=2) + "\n", encoding="utf-8")
    for name, rows in tables.items():
        with (out / name).open("x", encoding="utf-8", newline="") as file:
            csv.writer(file).writerows(rows)


def verify(folder):
    recorded = json.loads((folder / "config.json").read_text("utf-8-sig"), object_pairs_hook=unique_dict)
    config = protocol(recorded["sha256"], recorded["cpus"])
    if json.dumps(config, sort_keys=True) != json.dumps(recorded, sort_keys=True):
        raise ValueError("参数、顺序或协议摘要错误")
    tables = {}
    for name in ("processes.csv", "raw.csv", "summary.csv"):
        with (folder / name).open(encoding="utf-8-sig", newline="") as file:
            tables[name] = list(csv.reader(file, strict=True))
    if len(tables["processes.csv"]) != 49 or len(tables["raw.csv"]) != 48 * 72 + 1:
        raise ValueError("进程数或步骤数错误")
    processes = iter(tables["processes.csv"][1:])
    raw = iter(tables["raw.csv"][1:])

    def execute(*_):
        return [next(raw)[len(KEY):] for _ in range(72)], next(processes)[5:]

    for name, rows in compute(config, execute).items():
        if tables[name] != [list(map(str, row)) for row in rows]:
            raise ValueError(f"{name} 表头、顺序或数值与离线重算不符")
    print(f"核验通过：48 个进程，3456 条记录，{len(tables['summary.csv']) - 1} 条汇总")


def main():
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument("--before", type=Path)
    parser.add_argument("--after", type=Path)
    parser.add_argument("--out", type=Path)
    parser.add_argument("--verify", type=Path)
    args = parser.parse_args()
    if args.verify:
        if args.before or args.after or args.out:
            parser.error("离线核验只需要 --verify DIR")
        verify(args.verify)
        return
    if not args.before or not args.after or not args.out or args.out.exists() or args.out.is_symlink():
        parser.error("采集需要 --before EXE --after EXE --out 新目录")
    args.out.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=args.out.parent, prefix=f".{args.out.name}-") as staging:
        pending = Path(staging)
        measure({v: getattr(args, v).resolve() for v in VERSIONS}, pending)
        pending.rename(args.out)


if __name__ == "__main__":
    main()
