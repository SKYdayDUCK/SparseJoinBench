"""在外部限定的四个 CPU 上比较默认、串行与专用线程组。离线核验不要求本机绑定相同 CPU。"""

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


PARTITIONS = {"default": 4, "serial": 1, "safe4": 4, "single4": 4,
              "single1": 1, "single3": 3, "single5": 5, "single8": 8}
WAIT_MODES = {"single": "Timed500", "short": "Timed32", "adaptive": "Adaptive", "park": "Park"}
AUTO_MODES = {"auto": "Auto", "fixed": "Timed500", "sleep": "Park", "adapt": "Adaptive"}
RELEASE = {"preparedgap": (3072, 0), "smallgap": (12288, 0), "genblock": (12288, 0),
           "shareblock": (4096, 0), "historyblock": (4096, 0), "fixedblock": (4096, 3),
           "batchblock": (4096, 3), "pageblock": (0, 3)}


def protocol(hashes, cpus, waits=False, auto_wait=False, release=False):
    verify.check_hashes(hashes, {"Mutation": None})
    if (not isinstance(cpus, list) or len(cpus) != 4 or any(type(i) is not int or i < 0 for i in cpus)
            or cpus != sorted(set(cpus))):
        raise ValueError("需要四个不同且升序的 CPU 编号")
    modes = AUTO_MODES if auto_wait else WAIT_MODES
    if release:
        if waits or auto_wait:
            raise ValueError("release 与等待策略实验互斥")
        engines = list(RELEASE)
    else:
        engines = [f"{mode}{n}" for mode in modes for n in (4, 5)] if waits or auto_wait else list(PARTITIONS)
    groups = {name: ["four", name, "trace"] for name in engines}
    first = (0, 1, 7, 2, 6, 3, 5, 4)
    order = [[engines[(i + shift) % 8] for i in first] for shift in range(8)] * 3
    config = dict(engines=engines, groups=groups, native=True, cpus=cpus, runs=len(order), order=order,
                  entities=mutation.N, events=list(mutation.EVENTS), batches=list(mutation.BATCHES),
                  writes_per_step=32, first_steps=4, measured_cycles=3, pre_read=False, sha256=hashes)
    if waits or auto_wait:
        config["auto_wait" if auto_wait else "waits"] = True
        config["wait_modes"] = {name: modes[name[:-1]] for name in engines}
    if auto_wait:
        config["max_workers"] = 5
        config["min_rows_per_worker"] = {name: 240000 if name.endswith("4") else 200000 for name in engines}
    if release:
        config.update(release=True, max_workers=4, min_rows_per_worker=65536)
    return config


def report(out, config, execute):
    positions = iter((r, p) for r, row in enumerate(config["order"], 1)
                     for p in range(1, len(row) + 1))
    with (out / "trace.csv").open("x", encoding="utf-8", newline="") as file:
        writer = csv.writer(file)
        writer.writerow([*dense.TRACE[:3], "profile", *dense.TRACE[3:]])

        def traced(engine):
            output, wall, cpu, peak = execute(engine)
            header, *lines = output.splitlines()
            tag, profile, *fields = header.split(",")
            n, cpus, load, build, ready, first, allocated, copied, started = map(int, fields)
            if config.get("release"):
                partitions = 4
                expected_copies, expected_started = RELEASE[engine]
            else:
                standard = engine in ("default", "serial")
                partitions = int(engine[-1]) if "wait_modes" in config else PARTITIONS[engine]
                expected_copies, expected_started = (3072, 0) if standard else (4096, partitions - 1)
            if (tag != "Trace" or profile != engine or n != partitions or cpus != 4
                    or copied != expected_copies or started != expected_started
                    or min(load, build, ready, first, allocated) <= 0 or len(lines) != 48):
                raise ValueError(f"{engine} 启动计数或批次数量错误：{header}")
            first_batch = sum(map(int, lines[0].split(",")[3:6]))
            if ready + 2 < load + build or first + 3 < ready + first_batch or first > wall * 1e6:
                raise ValueError(f"{engine} 启动计时边界错误：{header}")
            writer.writerow([*next(positions), engine, profile, n, cpus, load, build, ready, first,
                             allocated, copied, started])
            return "\n".join(lines), wall, cpu, peak, ready, first

        layout.collect(out, config["engines"], config["order"], (), traced)
    genpages.compare(out, config["engines"])


def replay(folder):
    data = json.loads((folder / "config.json").read_text("utf-8-sig"), object_pairs_hook=unique_dict)
    config = protocol(data["sha256"], data["cpus"], data.get("waits", False), data.get("auto_wait", False),
                      data.get("release", False))
    if json.dumps(config, sort_keys=True) != json.dumps(data, sort_keys=True):
        raise ValueError("配置、顺序或命令参数与协议不符")
    raw, processes, traces = (verify.table(folder / name) for name in ("raw.csv", "processes.csv", "trace.csv"))
    if len(raw) != 9217 or len(processes) != 193 or len(traces) != 193:
        raise ValueError("预期 192 个进程、192 条启动记录和 9216 个批次")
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
    print("核验通过：192 个进程，9216 个批次")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--verify", type=Path)
    mode.add_argument("--waits", action="store_true", help="在单写者的 4、5 分区下比较四种等待设置")
    mode.add_argument("--auto-wait", action="store_true", help="固定上限为 5，比较实际 4、5 分区时的自动和显式等待")
    mode.add_argument("--release", action="store_true", help="比较同步世界中的八种布局、调度与写入配置")
    parser.add_argument("--exe", type=Path)
    parser.add_argument("--out", type=Path)
    args = parser.parse_args()
    if args.verify:
        if args.exe or args.out:
            parser.error("离线核验仅需 --verify DIR")
        replay(args.verify)
        return
    if not args.exe or args.exe.name not in ("Mutation", "Mutation.exe"):
        parser.error("--exe 需要 Native AOT 的 Mutation 或 Mutation.exe")
    if not args.out or args.out.exists() or args.out.is_symlink():
        parser.error("--out 需要新目录")
    entry = args.exe.resolve()
    files = {"Mutation": entry}
    config = protocol(layout.hashes(files), current_cpus(), args.waits, args.auto_wait, args.release)
    args.out.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=args.out.parent, prefix=f".{args.out.name}-") as staging:
        out = Path(staging)
        report(out, config, lambda name: process_metrics.run([entry, *config["groups"][name]], None))
        if layout.hashes(files) != config["sha256"] or current_cpus() != config["cpus"]:
            raise ValueError("测量前后入口哈希或 CPU 亲和性变化")
        (out / "config.json").write_text(json.dumps(config, indent=2) + "\n", encoding="utf-8")
        out.rename(args.out)


if __name__ == "__main__":
    main()
