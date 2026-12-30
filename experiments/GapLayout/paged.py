"""四核分页列冷刷新对照。相同规模、形状、轮次内以新版减旧版，负值计胜。"""

import argparse
import csv
import hashlib
import json
from math import isfinite
from pathlib import Path
import re
from statistics import median
import sys
import tempfile

sys.dont_write_bytecode = True
import run as gap
import process_metrics


VERSIONS = ("before", "after")
SCENARIOS = [(n, shape) for n in (4096, 1048576) for shape in ("two", "center")]
PROCESS = ["wall_ms", "cpu_ms", "peak_bytes"]
RAW = [*gap.RAW[:2], "version", *gap.RAW[2:], *PROCESS]
METRICS = [*gap.METRICS, "lookup_ns", "total_bytes", *PROCESS]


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
        offset = i % len(SCENARIOS)
        versions = VERSIONS if i % 2 == 0 else VERSIONS[::-1]
        order.append([[v, "single", n, shape] for n, shape in SCENARIOS[offset:] + SCENARIOS[:offset]
                      for v in versions])
    config = dict(sha256=hashes, cpus=cpus, order=order, runs=len(order), block_size=1024, page_size=256,
                  warmup_size=1024, divisors=[251, 241, 239], removed_z=dict(two=[255, 768], center=[512]),
                  serial_reads=10, ids_passes=1, lookup_passes=32, lookup_column="Y",
                  lookup_offsets=[0, "first_gap", 513, 1023])
    canonical = json.dumps(config, sort_keys=True, separators=(",", ":")).encode()
    config["protocol_sha256"] = hashlib.sha256(canonical).hexdigest()
    return config


def compute(config, execute):
    raw, summary, samples = [RAW], [gap.PAIRS], {}
    for run, plan in enumerate(config["order"], 1):
        for order, (version, mode, size, shape) in enumerate(plan, 1):
            hits, checksum, id_sum, lookup = gap.reference(size, shape)
            row, wall, cpu, peak = execute(version, mode, size, shape)
            if len(row) != len(gap.RAW) - 2:
                raise ValueError(f"{run}/{order} 输出字段数量错误")
            metrics = list(map(int, row[4:4 + len(gap.METRICS)]))
            refresh, allocated, read, ids, ids_bytes = metrics
            lookup_ns = int(row[-2])
            expected = [mode, size, shape, 4, *metrics, hits, checksum, id_sum, lookup_ns, lookup]
            if (row != list(map(str, expected)) or min(*metrics, lookup_ns) < 0
                    or not (isfinite(wall) and wall > 0 and isfinite(cpu) and cpu >= 0 and peak > 0)
                    or refresh + read + ids + lookup_ns > wall * 1_000_000 + 2):
                raise ValueError(f"{run}/{order}/{version} 顺序、CPU、真值或计时不符：{row}")
            # 单缺口共享一份代次；双缺口显式保存全部代次、编号、位图及字前缀。
            implicit = shape == "center"
            minimum = (4 * (3 * hits + hits // (size // config["block_size"])) if implicit
                       else 4 * 5 * hits + 12 * (size // 64))
            if allocated < minimum or (ids_bytes >= 4 * hits) != implicit:
                raise ValueError(f"{run}/{order}/{version} 刷新或首次读取 Ids 的分配与布局不符")
            raw.append([run, order, version, *expected, wall, cpu, peak])
            samples[run, version, size, shape] = [*metrics, lookup_ns, allocated + ids_bytes, wall, cpu, peak]

    for size, shape in SCENARIOS:
        for index, metric in enumerate(METRICS):
            a, b = [[samples[r, v, size, shape][index] for r in range(1, config["runs"] + 1)] for v in VERSIONS]
            delta = [y - x for x, y in zip(a, b)]
            summary.append([size, shape, metric, *VERSIONS, median(a), median(b), median(delta),
                            sum(d < 0 for d in delta), delta.count(0), sum(d > 0 for d in delta)])
    return {"raw.csv": raw, "summary.csv": summary}


def measure(files, out):
    def hashes():
        return {v: hashlib.sha256(path.read_bytes()).hexdigest() for v, path in files.items()}

    config = protocol(hashes(), gap.current_cpus())

    def execute(version, mode, size, shape):
        stdout, wall, cpu, peak = process_metrics.run([files[version], mode, str(size), shape], None)
        row, = csv.reader(stdout.splitlines(), strict=True)
        return row, wall, cpu, peak

    tables = compute(config, execute)
    if gap.current_cpus() != config["cpus"] or hashes() != config["sha256"]:
        raise ValueError("采集前后 CPU 亲和性或入口摘要变化")
    (out / "config.json").write_text(json.dumps(config, indent=2) + "\n", encoding="utf-8")
    for name, rows in tables.items():
        with (out / name).open("x", encoding="utf-8", newline="") as file:
            csv.writer(file).writerows(rows)


def verify(folder):
    recorded = json.loads((folder / "config.json").read_text("utf-8-sig"), object_pairs_hook=gap.unique_dict)
    config = protocol(recorded["sha256"], recorded["cpus"])
    if json.dumps(config, sort_keys=True) != json.dumps(recorded, sort_keys=True):
        raise ValueError("参数、协议摘要或轮序错误")
    tables = {}
    for name in ("raw.csv", "summary.csv"):
        with (folder / name).open(encoding="utf-8-sig", newline="") as file:
            tables[name] = list(csv.reader(file, strict=True))
    if len(tables["raw.csv"]) != 97:
        raise ValueError("预期 96 个进程的记录")
    raw = iter(tables["raw.csv"][1:])

    def execute(*_):
        row = next(raw)
        return row[3:-3], float(row[-3]), float(row[-2]), int(row[-1])

    for name, rows in compute(config, execute).items():
        if tables[name] != [list(map(str, row)) for row in rows]:
            raise ValueError(f"{name} 表头、顺序或数值与离线重算不符")
    print(f"核验通过：96 个进程，{len(tables['summary.csv']) - 1} 条汇总")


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
