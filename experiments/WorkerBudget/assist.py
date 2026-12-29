"""固定分区与提交者接手对照。--verify 只回放 CSV，不启动被测程序或读取二进制。

CPU 计时为零表示无法细分，保留观测并单列次数，不据此排名。
离线可核验输入摘要和记录一致性，无法单凭记录确认产物身份。
"""

import argparse
import csv
import hashlib
from itertools import product
import json
import math
import os
from pathlib import Path
import platform
import re
from statistics import median
import sys
import tempfile

sys.dont_write_bytecode = True
from run import DLL, ROOT, compare, process_metrics
from verify_current import unique_dict


PAIRS = list(product((8, 16), ("Timed500", "Timed32", "Adaptive", "Park")))
VARIANTS = ("fixed", "assist")
COUNT = 512
KEY = "run order limit policy variant".split()
SAMPLES = KEY + "index ticks checksum".split()
TRACE = "trace runtime visible_cpus started_workers blocks build_ns hits cpu_ticks assisted frequency".split()
METRICS = "wall_ms cpu_ms peak_bytes build_ms query_cpu_ms p50_us p90_us p99_us max_us".split()
PROCESSES = KEY + TRACE + ["partitions", *METRICS, "slowest_index"]
SUMMARY = KEY[2:] + ["runs", "partitions", "assisted", *METRICS, "zero_cpu_runs",
                    "zero_query_cpu_runs", "slowest_us", "slowest_run", "slowest_index"]


def affinity():
    if hasattr(os, "sched_getaffinity"):
        try:
            return sorted(os.sched_getaffinity(0))
        except OSError:
            return None
    if sys.platform == "win32":
        import ctypes
        kernel = ctypes.WinDLL("kernel32")
        kernel.GetCurrentProcess.restype = ctypes.c_void_p
        mask, system = ctypes.c_size_t(), ctypes.c_size_t()
        get_mask = kernel.GetProcessAffinityMask
        get_mask.argtypes = [ctypes.c_void_p, ctypes.POINTER(ctypes.c_size_t), ctypes.POINTER(ctypes.c_size_t)]
        if get_mask(kernel.GetCurrentProcess(), ctypes.byref(mask), ctypes.byref(system)):
            return hex(mask.value)
    return None


def protocol(name, runs):
    if name not in ("random", "sorted") or type(runs) is not int or runs < 1:
        raise ValueError("场景或轮数无效")
    official = ROOT / "results/frameworks"
    with (official / "reference.csv").open(encoding="utf-8-sig", newline="") as file:
        ref = next(row for row in csv.DictReader(file) if row["scenario"] == name)
    checks = (official / "SHA256SUMS").read_text("ascii").splitlines()
    digest = next(line.split()[0] for line in checks if line.split()[1] == f"input/{name}.bin")
    order = []
    for r in range(runs):
        start = r % len(PAIRS)
        variants = VARIANTS if r % 2 == 0 else VARIANTS[::-1]
        order.append([[limit, policy, variant] for limit, policy in PAIRS[start:] + PAIRS[:start]
                      for variant in variants])
    return dict(scenario=name, runs=runs, order=order, samples=COUNT, warmup=16,
                iterations=compare.ITERATIONS[name], block_size=65536, min_rows=8192,
                universe=int(ref["universe"]), hits=int(ref["hits"]), checksum=int(ref["checksum"]),
                input_sha256=digest, cpu_tick_ns=100, hashes_checked_before_after=True)


def keys(config):
    for run, cases in enumerate(config["order"], 1):
        for order, case in enumerate(cases, 1):
            yield [run, order, *case]


def process(config, key, trace, rows, wall, cpu, peak):
    tag, runtime, *fields = trace
    cpus, cap, started, blocks, build, hits, ticks, assisted, frequency = map(int, fields)
    limit, _, variant = key[2:]
    partitions = min(limit, blocks, hits // config["min_rows"])
    if (tag != "trace" or not re.fullmatch(r"[0-9]+(?:\.[0-9]+){1,3}", runtime)
            or cpus < 1 or cap != limit or hits != config["hits"]
            or blocks != math.ceil(config["universe"] / config["block_size"]) or started + 1 != partitions
            or not 0 <= assisted <= COUNT * started or (variant == "fixed" and assisted)
            or ticks < 0 or min(build, frequency) <= 0 or not (0 < wall < math.inf and 0 <= cpu < math.inf and peak > 0)):
        raise ValueError(f"{key} 分区、辅助或计时信息错误：{trace}")
    if len(rows) != COUNT:
        raise ValueError(f"{key} 样本数错误")
    times = []
    for i, row in enumerate(rows):
        index, elapsed, checksum = map(int, row)
        if index != i or elapsed <= 0 or checksum != config["checksum"]:
            raise ValueError(f"{key} 第 {i} 次查询错误：{row}")
        times.append(elapsed)
    ordered = sorted(times)
    latency = [median(ordered), ordered[math.ceil(COUNT * .90) - 1], ordered[math.ceil(COUNT * .99) - 1], ordered[-1]]
    return [*key, tag, runtime, cpus, started, blocks, build, hits, ticks, assisted, frequency, partitions,
            wall, cpu, peak, build / 1e6, ticks / 10000, *(t * 1e6 / frequency for t in latency),
            times.index(ordered[-1])]


def summary(processes):
    groups = {(*pair, variant): [] for pair in PAIRS for variant in VARIANTS}
    for row in processes:
        data = dict(zip(PROCESSES, row))
        groups[tuple(row[2:5])].append(data)
    for case, group in groups.items():
        slow = max(group, key=lambda proc: proc["max_us"])
        yield [*case, len(group), slow["partitions"],
               *(median(proc[k] for proc in group) for k in ("assisted", *METRICS)),
               sum(proc["cpu_ms"] == 0 for proc in group), sum(proc["cpu_ticks"] == 0 for proc in group),
               slow["max_us"], slow["run"], slow["slowest_index"]]


def write(path, header, rows):
    with path.open("x", encoding="utf-8", newline="") as file:
        writer = csv.writer(file)
        writer.writerow(header)
        writer.writerows(rows)


def measure(args, out):
    config = protocol(args.scenario, args.runs)
    fixture = (args.input / f"{args.scenario}.bin").resolve()
    files = {"WorkerBudget": args.native} if args.native else {
        DLL.name: DLL, "SparseJoin.dll": DLL.with_name("SparseJoin.dll")}
    prefix = [args.native.resolve()] if args.native else ["dotnet", DLL]

    def hashes():
        if hashlib.sha256(fixture.read_bytes()).hexdigest() != config["input_sha256"]:
            raise ValueError("输入 SHA256 与原横评不一致")
        return {key: hashlib.sha256(path.read_bytes()).hexdigest() for key, path in files.items()}

    config.update(native=bool(args.native), platform=platform.system(), architecture=platform.machine(),
                  sha256=hashes())
    mask = affinity()
    if mask is not None:
        config["driver_affinity"] = mask
    procs = []
    with (out / "samples.csv").open("x", encoding="utf-8", newline="") as file:
        writer = csv.writer(file)
        writer.writerow(SAMPLES)
        for key in keys(config):
            print(*key, flush=True)
            cmd = [*prefix, fixture, str(config["iterations"]), str(key[2]), *key[3:]]
            output, wall, cpu, peak = process_metrics.run(cmd, None)
            trace, *rows = csv.reader(output.splitlines(), strict=True)
            procs.append(process(config, key, trace, rows, wall, cpu, peak))
            writer.writerows([*key, *row] for row in rows)
    if hashes() != config["sha256"]:
        raise ValueError("测前与测后产物哈希不同")
    write(out / "processes.csv", PROCESSES, procs)
    write(out / "summary.csv", SUMMARY, summary(procs))
    (out / "config.json").write_text(json.dumps(config, indent=2) + "\n", encoding="utf-8")


def verify(folder):
    config = json.loads((folder / "config.json").read_text("utf-8-sig"), object_pairs_hook=unique_dict)
    expected = protocol(config["scenario"], config["runs"])
    hashes = config["sha256"]
    names = {"WorkerBudget"} if config["native"] else {"WorkerBudget.dll", "SparseJoin.dll"}
    if (type(config["native"]) is not bool or not config["platform"] or not config["architecture"]
            or hashes.keys() != names or not all(re.fullmatch("[0-9a-f]{64}", h) for h in hashes.values())
            or any(config[k] != v for k, v in expected.items())):
        raise ValueError("配置、轮序或哈希清单错误")
    procs = []
    with (folder / "samples.csv").open(encoding="utf-8-sig", newline="") as raw, \
            (folder / "processes.csv").open(encoding="utf-8-sig", newline="") as info:
        samples, processes = csv.reader(raw, strict=True), csv.reader(info, strict=True)
        if next(samples, None) != SAMPLES or next(processes, None) != PROCESSES:
            raise ValueError("原始记录表头错误")
        for key in keys(expected):
            prefix = list(map(str, key))
            record = next(processes, [])
            if record[:5] != prefix or len(record) != len(PROCESSES):
                raise ValueError(f"{key} 进程缺失或次序错误")
            proc = dict(zip(PROCESSES, record))
            trace = [proc[k] for k in TRACE]
            trace.insert(3, proc["limit"])
            rows = []
            for i in range(COUNT):
                row = next(samples, [])
                if row[:5] != prefix or len(row) != len(SAMPLES):
                    raise ValueError(f"{key} 第 {i} 条样本缺失或次序错误")
                rows.append(row[5:])
            values = process(expected, key, trace, rows, float(proc["wall_ms"]), float(proc["cpu_ms"]),
                             int(proc["peak_bytes"]))
            if record != list(map(str, values)):
                raise ValueError(f"{key} 进程统计与重算不同")
            procs.append(values)
        if next(samples, None) is not None or next(processes, None) is not None:
            raise ValueError("多余样本或进程")
    with (folder / "summary.csv").open(encoding="utf-8-sig", newline="") as file:
        if list(csv.reader(file, strict=True)) != [SUMMARY, *(list(map(str, row)) for row in summary(procs))]:
            raise ValueError("汇总与重算不同")
    print(f"核验通过：{len(procs)} 个进程，{len(procs) * COUNT} 条样本")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--verify", type=Path)
    parser.add_argument("--input", type=Path)
    parser.add_argument("--out", type=Path)
    parser.add_argument("--runs", type=compare.positive, default=8)
    parser.add_argument("--scenario", choices=("random", "sorted"), default="random")
    parser.add_argument("--native", type=Path)
    args = parser.parse_args()
    if args.verify:
        if args.input or args.out or args.native:
            parser.error("--verify 只需指定结果目录")
        verify(args.verify)
        return
    if not args.input or not args.out or args.out.exists() or args.out.is_symlink():
        parser.error("采集需要 --input 及尚未存在的 --out 目录")
    args.out.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=args.out.parent) as staging:
        pending = Path(staging)
        measure(args, pending)
        pending.rename(args.out)


if __name__ == "__main__":
    main()
