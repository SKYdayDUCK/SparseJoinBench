"""逐帧核对动态更新与读取，按累计读取次数比较各实现。"""

import argparse
import csv
import hashlib
import json
from pathlib import Path
from statistics import median
import subprocess
import tempfile

HERE = Path(__file__).resolve().parent
DLL = HERE / "bin/Release/net8.0/Mutation.dll"
N = 1 << 20
EVENTS = ("clustered", "scattered", "remove_z", "restore_z")
BATCHES = (1, 8, 64)
RUNS = 5


def reference():
    def value(i, increments):
        return (i % 251 + 1 + increments) * (i % 241 + 1) + i % 239 + 1 + i + 1

    clustered = range(512, 544)
    scattered = range(512, N, 32768)
    targets = set(clustered).union(scattered)
    unchanged = sum(value(i, 0) for i in range(N) if i not in targets)
    increments = dict.fromkeys(targets, 0)
    expected = []
    for step in range(16):
        event = step % 4
        if event < 2:
            for i in (clustered if event == 0 else scattered):
                increments[i] += 1
        # 两组共享 ID 512。移除 Z 仅影响命中，恢复时保留历次 X 更新。
        active = targets.difference(scattered) if event == 2 else targets
        checksum = unchanged + sum(value(i, increments[i]) for i in active)
        expected.append((N - len(targets) + len(active), checksum))
    return expected


def validate(output, engine, expected):
    lines = output.splitlines()
    if len(lines) != len(expected) * len(BATCHES):
        raise ValueError(f"{engine} 输出行数错误：{len(lines)}")
    for step, (hits, checksum) in enumerate(expected):
        reads = read_ns = 0
        for index, k in enumerate(BATCHES):
            line = lines[step * len(BATCHES) + index]
            name, *fields = line.split(",")
            actual_step, count, write, refresh, read, matched, batch = map(int, fields)
            if (name, actual_step, count, matched, batch) != (engine, step, k, hits, checksum * k):
                raise ValueError(f"{engine} step={step} k={k} 结果错误：{line}")
            if index == 0:
                frame = write, refresh
            external = engine not in ("Full", "Delta")
            if (frame != (write, refresh) or write <= 0 or
                    (refresh != 0 if external else refresh <= 0) or
                    read < 0 or (read == 0 and not (engine == "Delta" and index > 0))):
                raise ValueError(f"{engine} 计时错误：{line}")
            reads += k
            read_ns += read
            yield (step, k, write, refresh, read, matched, batch), reads, (
                write, refresh, read_ns, write + refresh + read_ns)


def measure(args, out):
    widths = (128, 256, 512, 1024, 2048, 4096) if args.widths else ()
    rotation = 4 if args.widths else 1
    commands = {}
    for mode in ("Full", "Delta"):
        prefix = ["dotnet", DLL, mode.lower()]
        if widths:
            for width in widths:
                commands[f"{mode}{width}"] = [*prefix, str(width)]
        else:
            commands[mode] = prefix
    commands.update(Bevy=[args.bevy.resolve()], EnTT=[args.entt.resolve()], Flecs=[args.flecs.resolve()])
    engines = list(commands)
    files = {"Mutation.dll": DLL, "SparseJoin.dll": DLL.with_name("SparseJoin.dll"),
             "Bevy": args.bevy, "EnTT": args.entt, "Flecs": args.flecs}
    config = {"engines": engines, "runs": RUNS, "entities": N, "events": EVENTS,
              "batches": BATCHES, "warmup_steps": 4, "measured_cycles": 3,
              "sha256": {key: hashlib.sha256(path.read_bytes()).hexdigest() for key, path in files.items()}}
    if widths:
        config.update(widths=widths, rotation_step=rotation)
    (out / "config.json").write_text(json.dumps(config, indent=2) + "\n", encoding="utf-8")
    expected = reference()
    groups = {(engine, event, reads): [] for engine in engines for event in EVENTS for reads in (1, 9, 73)}
    with (out / "raw.csv").open("x", encoding="utf-8", newline="") as file:
        writer = csv.writer(file)
        writer.writerow(["run", "order", "engine", "step", "k", "write_ns", "refresh_ns",
                         "read_ns", "hits", "batch_checksum"])
        for run in range(RUNS):
            for order in range(len(engines)):
                engine = engines[(order + run * rotation) % len(engines)]
                print(f"{run + 1}/{RUNS} {engine}", flush=True)
                output = subprocess.check_output(commands[engine], text=True, encoding="utf-8")
                samples = {}
                # 宽度只用于区分数据文件中的实验组，进程仍输出 Full 或 Delta。
                for row, reads, times in validate(output, engine.rstrip("0123456789"), expected):
                    writer.writerow([run + 1, order + 1, engine, *row])
                    step = row[0]
                    if step >= 4:
                        samples.setdefault((engine, EVENTS[step % 4], reads), []).append(times)
                for key, values in samples.items():
                    groups[key].append(tuple(map(median, zip(*values))))

    with (out / "summary.csv").open("x", encoding="utf-8", newline="") as file:
        writer = csv.writer(file)
        writer.writerow(["engine", "event", "reads", "write_us", "refresh_us", "read_us", "total_us", "runs"])
        for key, rows in groups.items():
            writer.writerow([*key, *(median(col) / 1000 for col in zip(*rows)), len(rows)])


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--widths", action="store_true", help="轮换比较六档物理块宽和三个外部实现")
    for name in ("entt", "flecs", "bevy", "out"):
        parser.add_argument("--" + name, type=Path, required=True)
    args = parser.parse_args()
    out = args.out
    if out.exists() or out.is_symlink():
        parser.error(f"输出路径已存在：{out}")
    out.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=out.parent, prefix=f".{out.name}-") as staging:
        pending = Path(staging)
        measure(args, pending)
        pending.rename(out)


if __name__ == "__main__":
    main()
