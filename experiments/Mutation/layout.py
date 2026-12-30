"""用十二轮 Williams 平衡顺序比较旧版、新版默认、显式布局复用和三个外部实现。"""

import argparse
import csv
import hashlib
import json
import math
from pathlib import Path
from statistics import median
import sys
import tempfile

sys.dont_write_bytecode = True
import run as mutation

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "FastRead"))
import process_metrics


UPDATES = {
    "Baseline": ["full", "256", "live", "reuse"],
    "Live": ["full", "256", "live", "reuse", "16", "timed"],
    **{f"Update{n}": ["full", "256", "update", "reuse", str(n), "timed"] for n in (16, 8, 4, 2, 1)},
    "Adaptive16": ["full", "256", "update", "reuse", "16", "adaptive"],
    "Park16": ["full", "256", "update", "reuse", "16", "park"],
}


def hashes(files):
    return {key: hashlib.sha256(path.read_bytes()).hexdigest() for key, path in files.items()}


def williams(engines):
    # 偶数组 Williams 设计，同轮相邻有序对在十二轮中各出现一次。
    first = (0, 1, 11, 2, 10, 3, 9, 4, 8, 5, 7, 6)
    return [[engines[(i + shift) % 12] for i in first] for shift in range(12)]


def measure(args, out):
    external = {"Bevy": args.bevy.resolve(), "EnTT": args.entt.resolve(), "Flecs": args.flecs.resolve()}
    if args.native:
        files = {"baseline/Mutation": args.baseline, "current/Mutation": args.dll, **external}
    else:
        files = {"baseline/Mutation.dll": args.baseline, "baseline/SparseJoin.dll": args.baseline.with_name("SparseJoin.dll"),
                 "current/Mutation.dll": args.dll, "current/SparseJoin.dll": args.dll.with_name("SparseJoin.dll"), **external}
    commands, settings = {}, {}
    variants = UPDATES if args.updates else {
        f"{mode}{width}": ["full", str(width), "live"] + (["reuse"] if mode == "Reuse" else [])
        for mode in ("Baseline", "Default", "Reuse") for width in (256, 1024, 4096)
    }
    for label, suffix in variants.items():
        version = "baseline" if label.startswith("Baseline") else "current"
        entry = f"{version}/Mutation" if args.native else f"{version}/Mutation.dll"
        commands[label] = [files[entry], *suffix] if args.native else ["dotnet", files[entry], *suffix]
        settings[label] = {"entry": entry, "args": suffix}
    for name, exe in external.items():
        commands[name] = [exe]
        settings[name] = {"entry": name, "args": []}

    engines = list(commands)
    order = williams(engines)
    config = {"engines": engines, "groups": settings, "runs": len(order), "order": order,
              "entities": mutation.N, "events": mutation.EVENTS, "batches": mutation.BATCHES,
              "writes_per_step": 32, "warmup_steps": 4, "measured_cycles": 3, "sha256": hashes(files)}
    if args.native:
        config["native"] = True
    if args.updates:
        config.update(updates=True, expected_baseline_commit="cafba41b82a7f6b646f14daa09c1ff7b2a3bffaa")
    artifact = "Mutation" if args.native else "SparseJoin.dll"
    if config["sha256"][f"baseline/{artifact}"] == config["sha256"][f"current/{artifact}"]:
        raise ValueError(f"基线与当前 {artifact} 相同，请检查构建目录")
    collect(out, engines, order, external, lambda name: process_metrics.run(commands[name], None))
    if hashes(files) != config["sha256"]:
        raise ValueError("测量前后产物哈希发生变化")
    (out / "config.json").write_text(json.dumps(config, indent=2) + "\n", encoding="utf-8")


def collect(out, engines, order, external, execute):
    expected = mutation.reference()
    groups = {(engine, event, reads): [] for engine in engines for event in mutation.EVENTS for reads in (1, 9, 73)}
    with (out / "raw.csv").open("x", encoding="utf-8", newline="") as raw_file, \
            (out / "processes.csv").open("x", encoding="utf-8", newline="") as process_file:
        raw, processes = csv.writer(raw_file), csv.writer(process_file)
        keys = ["run", "order", "engine"]
        raw.writerow(keys + ["step", "k", "write_ns", "refresh_ns", "read_ns", "hits", "batch_checksum"])
        processes.writerow(keys + ["wall_ms", "cpu_ms", "peak_bytes"])
        for run, sequence in enumerate(order, 1):
            for position, engine in enumerate(sequence, 1):
                print(f"{run}/{len(order)} {engine}", flush=True)
                output, wall, cpu, peak, *startup = execute(engine)
                key = [run, position, engine]
                if not (0 < wall < math.inf and 0 <= cpu < math.inf and peak > 0):
                    raise ValueError(f"{key} 进程指标无效")
                processes.writerow([*key, wall, cpu, peak])
                samples = {}
                name = engine if engine in external else "Full"
                elapsed = 0
                for row, reads, times in mutation.validate(output, name, expected):
                    raw.writerow([*key, *row])
                    step = row[0]
                    # 每步最后一批的累计值已含一次写入、一次刷新和全部三批读取。
                    if row[1] == mutation.BATCHES[-1]:
                        elapsed += times[3]
                    if step == 0 and reads == 1:
                        first_batch = times[3]
                    if step >= 4:
                        samples.setdefault((engine, mutation.EVENTS[step % 4], reads), []).append(times)
                if startup:
                    ready, first = startup
                    elapsed += max(ready, first - first_batch)
                # 80 段计时，另有可选的就绪段。给每段和墙钟各留一个 100 ns 时钟刻度。
                if elapsed > wall * 1e6 + (82 if startup else 81) * 100:
                    raise ValueError(f"{key} 分段耗时 {elapsed} ns 超出进程墙钟 {wall} ms")
                for point, values in samples.items():
                    if len(values) != 3:
                        raise ValueError(f"{point} 稳态循环不全")
                    groups[point].append(tuple(map(median, zip(*values))))

    with (out / "summary.csv").open("x", encoding="utf-8", newline="") as file:
        writer = csv.writer(file)
        writer.writerow(["engine", "event", "reads", "write_us", "refresh_us", "read_us", "total_us", "runs"])
        for key, rows in groups.items():
            if len(rows) != len(order):
                raise ValueError(f"{key} 进程轮数不符")
            writer.writerow([*key, *(median(col) / 1000 for col in zip(*rows)), len(rows)])


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--native", action="store_true", help="直接运行自包含 Mutation 或 Mutation.exe")
    parser.add_argument("--updates", action="store_true", help="以 cafba41 为基线比较写入方式和线程配置")
    for name in ("baseline", "dll", "bevy", "entt", "flecs", "out"):
        parser.add_argument("--" + name, type=Path, required=True)
    args = parser.parse_args()
    names = ("Mutation", "Mutation.exe") if args.native else ("Mutation.dll",)
    for path in (args.baseline, args.dll):
        if not path.is_absolute() or path.name not in names:
            parser.error(f"--baseline 和 --dll 需要 {' 或 '.join(names)} 的绝对路径")
    out = args.out
    if out.exists() or out.is_symlink():
        parser.error("输出路径已存在，请指定新目录")
    out.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=out.parent, prefix=f".{out.name}-") as staging:
        pending = Path(staging)
        measure(args, pending)
        pending.rename(out)


if __name__ == "__main__":
    main()
