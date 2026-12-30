"""四个可见 CPU 下比较新旧入口，或用同一入口对照 default 与 preparedgap 的冷启动和后续批次。"""

import argparse
import csv
import json
from pathlib import Path
import sys
import tempfile

sys.dont_write_bytecode = True
import dense
import genpages
import layout
import run as mutation
import verify
import process_metrics
from four_affinity import current_cpus
from verify_current import unique_dict


def protocol(hashes, cpus, prepared=False):
    if (not isinstance(cpus, list) or len(cpus) != 4 or any(type(i) is not int or i < 0 for i in cpus)
            or cpus != sorted(set(cpus))):
        raise ValueError("需要四个不同且升序排列的非负 CPU 编号")
    if prepared:
        verify.check_hashes(hashes, {"prepared": None})
        groups = {name: {"entry": "prepared", "args": ["four", profile, "trace"],
                         "sha256": hashes["prepared"]}
                  for name, profile in (("before_auto", "default"), ("after_auto", "preparedgap"))}
        engines = list(groups)
        order = [engines, engines[::-1]] * 12
    else:
        verify.check_hashes(hashes, {"before": None, "after": None})
        if hashes["before"] == hashes["after"]:
            raise ValueError("新旧入口的 SHA256 必须不同")
        groups = {f"{entry}_{mode}": {"entry": entry, "args": ["four", profile, "trace"],
                                     "sha256": hashes[entry]}
                  for mode, profile in (("auto", "default"), ("serial", "serial"))
                  for entry in ("before", "after")}
        engines = list(groups)
        order = [[engines[(i + shift) % 4] for i in (0, 1, 3, 2)] for shift in range(4)] * 6
    config = dict(engines=engines, groups=groups, native=True, cpus=cpus, runs=len(order), order=order,
                  entities=mutation.N, events=list(mutation.EVENTS), batches=list(mutation.BATCHES),
                  writes_per_step=32, first_steps=4, measured_cycles=3, pre_read=False, sha256=hashes)
    if prepared:
        config["prepared"] = True
    return config


def report(out, config, execute):
    positions = iter((r, p) for r, row in enumerate(config["order"], 1)
                     for p in range(1, len(row) + 1))
    with (out / "trace.csv").open("x", encoding="utf-8", newline="") as trace_file, \
            (out / "intervals.csv").open("x", encoding="utf-8", newline="") as interval_file:
        trace, intervals = csv.writer(trace_file), csv.writer(interval_file)
        trace.writerow([*dense.TRACE[:3], "profile", *dense.TRACE[3:]])
        intervals.writerow("run order engine ready_ns first_ns write_ns refresh_ns read_1_ns "
                           "read_next_8_ns read_next_64_ns total_1_ns total_9_ns total_73_ns".split())

        def traced(engine):
            output, wall, cpu, peak = execute(engine)
            header, *lines = output.splitlines()
            tag, profile, *fields = header.split(",")
            n, cpus, load, build, ready, first, allocated, copied, started = map(int, fields)
            expected = config["groups"][engine]["args"][1]
            if (tag != "Trace" or profile != expected or n != (1 if expected == "serial" else 4)
                    or cpus != 4 or started != 0 or copied != 3072 or len(lines) != 48
                    or min(load, build, ready, first, allocated) <= 0):
                raise ValueError(f"{engine} 启动计数或批次数量错误：{header}")

            # 三批沿用同一次写入和刷新。分段计时之和与从启动到首次读取结束的实测 first_ns 分列保存。
            write, refresh, read1 = map(int, lines[0].split(",")[3:6])
            read8, read64 = (int(line.split(",")[5]) for line in lines[1:3])
            total1 = ready + write + refresh + read1
            total9 = total1 + read8
            total73 = total9 + read64
            if ready + 2 < load + build or first + 3 < total1 or first + read8 + read64 > wall * 1e6 + 2:
                raise ValueError(f"{engine} 启动计时边界错误：{header}")
            key = [*next(positions), engine]
            trace.writerow([*key, profile, n, cpus, load, build, ready, first, allocated, copied, started])
            intervals.writerow([*key, ready, first, write, refresh, read1, read8, read64, total1, total9, total73])
            return "\n".join(lines), wall, cpu, peak, ready, first

        layout.collect(out, config["engines"], config["order"], (), traced)
    genpages.compare(out, config["engines"])


def replay(folder):
    data = json.loads((folder / "config.json").read_text("utf-8-sig"), object_pairs_hook=unique_dict)
    config = protocol(data["sha256"], data["cpus"], data.get("prepared", False))
    if json.dumps(config, sort_keys=True) != json.dumps(data, sort_keys=True):
        raise ValueError("配置、顺序或命令参数与协议不符")
    raw, processes, traces = (verify.table(folder / name) for name in ("raw.csv", "processes.csv", "trace.csv"))
    count = config["runs"] * len(config["engines"])
    if len(raw) != count * 48 + 1 or len(processes) != count + 1 or len(traces) != count + 1:
        raise ValueError(f"预期 {count} 个进程、{count} 条启动记录和 {count * 48} 个批次")
    samples, timings, headers = iter(raw[1:]), iter(processes[1:]), iter(traces[1:])

    def execute(_):
        header = ",".join(["Trace", *next(headers)[3:]])
        rows = [",".join(["Full", *next(samples)[3:]]) for _ in range(48)]
        wall, cpu, peak = next(timings)[3:]
        return "\n".join([header, *rows]), float(wall), float(cpu), int(peak)

    with tempfile.TemporaryDirectory() as staging:
        out = Path(staging)
        report(out, config, execute)
        for path in out.glob("*.csv"):
            if verify.table(path) != verify.table(folder / path.name):
                raise ValueError(f"{path.name} 与离线重算不符")
    print(f"核验通过：{count} 个进程，{count * 48} 个批次")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--verify", type=Path)
    parser.add_argument("--before", type=Path)
    parser.add_argument("--after", type=Path)
    parser.add_argument("--prepared", type=Path, help="使用同一入口对照 four default trace 与 four preparedgap trace")
    parser.add_argument("--out", type=Path)
    args = parser.parse_args()
    if args.verify:
        if args.before or args.after or args.prepared or args.out:
            parser.error("离线核验仅需 --verify DIR")
        replay(args.verify)
        return
    if args.prepared:
        if args.before or args.after:
            parser.error("--prepared 不能与 --before 或 --after 同用")
        files = {"prepared": args.prepared.resolve()}
    else:
        if not args.before or not args.after:
            parser.error("采集需要 --before EXE --after EXE 或 --prepared EXE")
        files = {"before": args.before.resolve(), "after": args.after.resolve()}
    if not args.out or args.out.exists() or args.out.is_symlink():
        parser.error("--out 需要尚未存在的新目录")
    config = protocol(layout.hashes(files), current_cpus(), args.prepared is not None)

    def execute(engine):
        group = config["groups"][engine]
        return process_metrics.run([files[group["entry"]], *group["args"]], None)

    args.out.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=args.out.parent, prefix=f".{args.out.name}-") as staging:
        out = Path(staging)
        report(out, config, execute)
        if layout.hashes(files) != config["sha256"] or current_cpus() != config["cpus"]:
            raise ValueError("测量前后入口哈希或 CPU 亲和性变化")
        (out / "config.json").write_text(json.dumps(config, indent=2) + "\n", encoding="utf-8")
        out.rename(args.out)


if __name__ == "__main__":
    main()
