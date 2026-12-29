"""同一产物对照 8 和 16 分区上限下是否预先执行一次完整求和。"""

import argparse
from collections import defaultdict
import csv
import json
from pathlib import Path
import sys
import tempfile

sys.dont_write_bytecode = True
import layout
import layout_report
import run as mutation
import verify
import process_metrics
from verify_current import unique_dict


def protocol(native, hashes):
    if type(native) is not bool:
        raise ValueError("native 必须为布尔值")
    groups = {f"{mode}{n}": [*layout.UPDATES[f"Update{n}"], *(["cold"] if mode == "Cold" else [])]
              for n in (8, 16) for mode in ("Cold", "Warm")}
    engines = list(groups)
    order = [[engines[(i + shift) % 4] for i in (0, 1, 3, 2)] for shift in range(4)] * 3
    return dict(engines=engines, groups=groups, native=native, order=order, runs=len(order),
                entities=mutation.N, events=list(mutation.EVENTS), batches=list(mutation.BATCHES),
                writes_per_step=32, first_steps=4, measured_cycles=3, sha256=hashes)


def report(out, config, execute):
    layout.collect(out, config["engines"], config["order"], (), execute)
    stages, _ = layout_report.stages(out, defaultdict(list))
    with (out / "stages.csv").open("x", encoding="utf-8", newline="") as file:
        writer = csv.writer(file)
        writer.writerow(["engine", "stage", "event", "reads", *layout_report.TIMES])
        writer.writerows(stages)


def measure(args, out):
    entry = args.dll.resolve()
    files = {"Mutation": entry} if args.native else {
        "Mutation.dll": entry, "SparseJoin.dll": entry.with_name("SparseJoin.dll")}
    prefix = [entry] if args.native else ["dotnet", entry]
    config = protocol(args.native, layout.hashes(files))
    report(out, config, lambda name: process_metrics.run([*prefix, *config["groups"][name]], None))
    if layout.hashes(files) != config["sha256"]:
        raise ValueError("测量前后产物哈希变化")
    (out / "config.json").write_text(json.dumps(config, indent=2) + "\n", encoding="utf-8")


def replay(folder):
    data = json.loads((folder / "config.json").read_text("utf-8-sig"), object_pairs_hook=unique_dict)
    config = protocol(data["native"], data["sha256"])
    names = ["Mutation"] if config["native"] else ["Mutation.dll", "SparseJoin.dll"]
    verify.check_hashes(data["sha256"], dict.fromkeys(names))
    if json.dumps(config, sort_keys=True) != json.dumps(data, sort_keys=True):
        raise ValueError("配置、顺序或命令参数与协议不符")
    raw = verify.table(folder / "raw.csv")
    processes = verify.table(folder / "processes.csv")
    if len(raw) != 2305 or len(processes) != 49:
        raise ValueError("预期 48 个进程、2304 个批次")
    samples = iter(raw[1:])
    timings = iter(processes[1:])

    def execute(_):
        output = "\n".join(",".join(["Full", *next(samples)[3:]]) for _ in range(48))
        wall, cpu, peak = next(timings)[3:]
        return output, float(wall), float(cpu), int(peak)

    # 按固定轮序重建进程键与逐批记录，同时复核首循环和稳态汇总。
    with tempfile.TemporaryDirectory() as staging:
        out = Path(staging)
        report(out, config, execute)
        for name in ("raw.csv", "processes.csv", "summary.csv", "stages.csv"):
            if verify.table(out / name) != verify.table(folder / name):
                raise ValueError(f"{name} 与离线重算不符")
    print("核验通过：48 个进程，2304 个批次")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--verify", type=Path)
    parser.add_argument("--native", action="store_true")
    parser.add_argument("--dll", type=Path)
    parser.add_argument("--out", type=Path)
    args = parser.parse_args()
    if args.verify:
        replay(args.verify)
        return
    names = ("Mutation", "Mutation.exe") if args.native else ("Mutation.dll",)
    if not args.dll or args.dll.name not in names:
        parser.error(f"--dll 需要 {' 或 '.join(names)}")
    if not args.out or args.out.exists() or args.out.is_symlink():
        parser.error("--out 需要新的输出目录")
    args.out.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=args.out.parent, prefix=f".{args.out.name}-") as staging:
        pending = Path(staging)
        measure(args, pending)
        pending.rename(args.out)


if __name__ == "__main__":
    main()
