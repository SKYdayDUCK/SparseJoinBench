"""稠密导入与首读消融。采集及离线核验方法见 dense.md。"""

import argparse
import csv
import json
from pathlib import Path
import sys
import tempfile

sys.dont_write_bytecode = True
import layout
import preread
import run as mutation
import verify
import process_metrics
from verify_current import unique_dict


PROFILES = "entries span direct paged share vectors remove range overlap nocow novector directremove".split()
SHARED = {"share", "vectors", "remove", "range", "overlap", "novector"}
TRACE = ("run order engine partitions visible_cpus import_ns build_ns ready_ns first_ns "
         "allocated_bytes copied_columns started_workers").split()


def protocol(native, partitions, hashes):
    if type(native) is not bool or type(partitions) is not int or partitions not in (8, 16):
        raise ValueError("执行方式或分区上限无效")
    names = ["Mutation"] if native else ["Mutation.dll", "SparseJoin.dll"]
    verify.check_hashes(hashes, dict.fromkeys(names))
    prefix = layout.UPDATES[f"Update{partitions}"]
    groups = {name: [*prefix, "cold", name, "trace"] for name in PROFILES}
    return dict(engines=PROFILES, groups=groups, native=native, partitions=partitions,
                runs=12, order=layout.williams(PROFILES), entities=mutation.N, events=list(mutation.EVENTS),
                batches=list(mutation.BATCHES), writes_per_step=32, first_steps=4, measured_cycles=3,
                pre_read=False, sha256=hashes)


def report(out, config, execute):
    partitions = config["partitions"]
    positions = iter((run, pos) for run in range(1, 13) for pos in range(1, 13))
    with (out / "trace.csv").open("x", encoding="utf-8", newline="") as file:
        writer = csv.writer(file)
        writer.writerow(TRACE)

        def traced(name):
            output, wall, cpu, peak = execute(name)
            header, *lines = output.splitlines()
            tag, profile, *fields = header.split(",")
            n, cpus, load, build, ready, first, allocated, copied, started = map(int, fields)
            if (tag != "Trace" or profile != name or n != partitions or min(cpus, load, build, allocated) <= 0
                    or copied != (0 if name in SHARED else 12288)
                    or started != (n - 1 if name == "overlap" else 0) or len(lines) != 48):
                raise ValueError(f"{name} 启动信息或批次数量错误：{header}")
            # 各区间分别取整至纳秒，首次结果包含就绪和第一个批次的全部工作。
            first_batch = sum(map(int, lines[0].split(",")[3:6]))
            if ready + 2 < load + build or first + 3 < ready + first_batch or first > wall * 1e6:
                raise ValueError(f"{name} 计时边界错误：{header}")
            writer.writerow([*next(positions), name, n, cpus, load, build, ready, first, allocated, copied, started])
            return "\n".join(lines), wall, cpu, peak, ready, first

        preread.report(out, config, traced)


def measure(args, out):
    entry = args.dll.resolve()
    files = {"Mutation": entry} if args.native else {
        "Mutation.dll": entry, "SparseJoin.dll": entry.with_name("SparseJoin.dll")}
    prefix = [entry] if args.native else ["dotnet", entry]
    config = protocol(args.native, args.partitions, layout.hashes(files))
    report(out, config, lambda name: process_metrics.run([*prefix, *config["groups"][name]], None))
    if layout.hashes(files) != config["sha256"]:
        raise ValueError("测量前后产物哈希变化")
    (out / "config.json").write_text(json.dumps(config, indent=2) + "\n", encoding="utf-8")


def replay(folder):
    data = json.loads((folder / "config.json").read_text("utf-8-sig"), object_pairs_hook=unique_dict)
    config = protocol(data["native"], data["partitions"], data["sha256"])
    if json.dumps(config, sort_keys=True) != json.dumps(data, sort_keys=True):
        raise ValueError("配置、顺序或命令参数与协议不符")
    raw = verify.table(folder / "raw.csv")
    processes = verify.table(folder / "processes.csv")
    traces = verify.table(folder / "trace.csv")
    if len(raw) != 6913 or len(processes) != 145 or len(traces) != 145:
        raise ValueError("预期 144 个进程、144 条启动记录和 6912 个批次")
    samples, timings, headers = iter(raw[1:]), iter(processes[1:]), iter(traces[1:])

    def execute(_):
        header = ",".join(["Trace", *next(headers)[2:]])
        rows = [",".join(["Full", *next(samples)[3:]]) for _ in range(48)]
        wall, cpu, peak = next(timings)[3:]
        return "\n".join([header, *rows]), float(wall), float(cpu), int(peak)

    with tempfile.TemporaryDirectory() as staging:
        out = Path(staging)
        report(out, config, execute)
        for name in ("trace.csv", "raw.csv", "processes.csv", "summary.csv", "stages.csv"):
            if verify.table(out / name) != verify.table(folder / name):
                raise ValueError(f"{name} 与离线重算不符")
    print("核验通过：144 个进程，6912 个批次")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--verify", type=Path)
    parser.add_argument("--native", action="store_true")
    parser.add_argument("--dll", type=Path)
    parser.add_argument("--partitions", type=int, choices=(8, 16))
    parser.add_argument("--out", type=Path)
    args = parser.parse_args()
    if args.verify:
        replay(args.verify)
        return
    names = ("Mutation", "Mutation.exe") if args.native else ("Mutation.dll",)
    if not args.dll or args.dll.name not in names or not args.partitions:
        parser.error(f"采集需要 --dll {' 或 '.join(names)} 和 --partitions 8 或 16")
    if not args.out or args.out.exists() or args.out.is_symlink():
        parser.error("--out 需要新的输出目录")
    args.out.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=args.out.parent, prefix=f".{args.out.name}-") as staging:
        pending = Path(staging)
        measure(args, pending)
        pending.rename(args.out)


if __name__ == "__main__":
    main()
