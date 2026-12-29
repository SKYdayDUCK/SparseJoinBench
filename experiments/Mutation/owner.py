"""比较同一程序从快照或单写者世界读取更新前的值，并轮换运行三个外部实现。"""

import argparse
import csv
import hashlib
import json
from pathlib import Path
from statistics import median
import sys
import tempfile

sys.dont_write_bytecode = True
import run as mutation

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "FastRead"))
import process_metrics


def measure(args, out):
    full = ["dotnet", args.dll, "full", "256"]
    commands = {"Full": full, "Live": [*full, "live"], "Bevy": [args.bevy.resolve()],
                "EnTT": [args.entt.resolve()], "Flecs": [args.flecs.resolve()]}
    engines = list(commands)
    # 每个位置均衡，镜像后每对不同程序作为相邻前后项出现的次数也相同。
    order = [[engines[(i + shift) % 5] for i in (0, 1, 4, 2, 3)] for shift in range(5)]
    order += [row[::-1] for row in order]
    files = {"Mutation.dll": args.dll, "SparseJoin.dll": args.dll.with_name("SparseJoin.dll"),
             "Bevy": args.bevy, "EnTT": args.entt, "Flecs": args.flecs}
    config = {"engines": engines, "runs": len(order), "order": order, "width": 256,
              "entities": mutation.N, "events": mutation.EVENTS, "batches": mutation.BATCHES,
              "warmup_steps": 4, "measured_cycles": 3,
              "sha256": {key: hashlib.sha256(path.read_bytes()).hexdigest() for key, path in files.items()}}
    (out / "config.json").write_text(json.dumps(config, indent=2) + "\n", encoding="utf-8")
    expected = mutation.reference()
    groups = {(engine, event, reads): [] for engine in engines for event in mutation.EVENTS for reads in (1, 9, 73)}
    with (out / "raw.csv").open("x", encoding="utf-8", newline="") as raw_file, \
            (out / "processes.csv").open("x", encoding="utf-8", newline="") as process_file:
        raw = csv.writer(raw_file)
        processes = csv.writer(process_file)
        keys = ["run", "order", "engine"]
        raw.writerow(keys + ["step", "k", "write_ns", "refresh_ns", "read_ns", "hits", "batch_checksum"])
        processes.writerow(keys + ["wall_ms", "cpu_ms", "peak_bytes"])
        for run, sequence in enumerate(order, 1):
            for position, engine in enumerate(sequence, 1):
                print(f"{run}/{len(order)} {engine}", flush=True)
                output, wall, cpu, peak = process_metrics.run(commands[engine], None)
                key = [run, position, engine]
                processes.writerow([*key, wall, cpu, peak])
                samples = {}
                # 两个 DLL 调用都输出 Full，只有读取更新前数值的方式不同。
                name = "Full" if engine == "Live" else engine
                for row, reads, times in mutation.validate(output, name, expected):
                    raw.writerow([*key, *row])
                    step = row[0]
                    if step >= 4:
                        samples.setdefault((engine, mutation.EVENTS[step % 4], reads), []).append(times)
                for point, values in samples.items():
                    groups[point].append(tuple(map(median, zip(*values))))

    with (out / "summary.csv").open("x", encoding="utf-8", newline="") as file:
        writer = csv.writer(file)
        writer.writerow(["engine", "event", "reads", "write_us", "refresh_us", "read_us", "total_us", "runs"])
        for key, rows in groups.items():
            writer.writerow([*key, *(median(col) / 1000 for col in zip(*rows)), len(rows)])


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ("dll", "bevy", "entt", "flecs", "out"):
        parser.add_argument("--" + name, type=Path, required=True)
    args = parser.parse_args()
    if not args.dll.is_absolute() or args.dll.name != "Mutation.dll":
        parser.error("--dll 需要 Mutation.dll 的绝对路径")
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
