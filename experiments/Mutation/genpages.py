"""对照 Native AOT 配置或新旧入口。配对差为候选减参照，较小计胜。"""

import argparse
from collections import defaultdict
import csv
from itertools import combinations
import json
from pathlib import Path
from statistics import median
import sys
import tempfile

sys.dont_write_bytecode = True
import dense
import layout
import layout_report
import run as mutation
import verify
import process_metrics
from verify_current import unique_dict


def protocol(hashes, scheduling=False, restore=False, ids=False, contiguous=False, prior=False, kernel_base=False):
    dual = prior or kernel_base
    verify.check_hashes(hashes, {"Mutation": None, "PriorMutation": None} if dual else {"Mutation": None})
    if dual and hashes["Mutation"] == hashes["PriorMutation"]:
        raise ValueError("新旧入口的 SHA256 必须不同")
    if scheduling:
        settings = [(n, "timed") for n in (4, 6, 8, 16)]
        settings.extend((16, wait) for wait in ("park", "adaptive", "short", "split"))
        groups = {f"genpages-{n}-{wait}": ["full", "256", "update", "reuse", str(n), wait,
                                            "cold", "genpages", "schedule"] for n, wait in settings}
        first, repeats = (0, 1, 7, 2, 6, 3, 5, 4), 2
    else:
        if kernel_base:
            profiles = ("prior", "priorrun", "setcurrent", "runids")
            first, repeats = (0, 1, 7, 2, 6, 3, 5, 4), 3
        elif contiguous or prior:
            profiles = ("prior", "setcurrent", "runids") if prior else ("setcurrent", "rangeids", "runids")
            first, repeats = (0, 1, 5, 2, 4, 3), 4
        else:
            if ids:
                profiles = ("setcurrent", "rangeids")
            else:
                profiles = ("genpages", "setcurrent") if restore else ("densex", "genpages")
            first, repeats = (0, 1, 3, 2), 6 if restore or ids else 3
        aliases = {"prior": "setcurrent", "priorrun": "runids"}
        marker = "kernel" if kernel_base else "trace"
        groups = {f"{profile}{n}": [*layout.UPDATES[f"Update{n}"], "cold", aliases.get(profile, profile), marker]
                  for n in (8, 16) for profile in profiles}
    engines = list(groups)
    count = len(engines)
    order = [[engines[(i + shift) % count] for i in first] for shift in range(count)] * repeats
    config = dict(engines=engines, groups=groups, native=True, runs=len(order), order=order,
                  entities=mutation.N, events=list(mutation.EVENTS), batches=list(mutation.BATCHES),
                  writes_per_step=32, first_steps=4, measured_cycles=3, pre_read=False, sha256=hashes)
    if scheduling:
        config["scheduling"] = True
    elif restore:
        config["restore"] = True
    elif ids:
        config["ids"] = True
    elif contiguous:
        config["contiguous"] = True
    elif dual:
        config["kernel_base" if kernel_base else "prior"] = True
        for name, args in groups.items():
            entry = "PriorMutation" if name.startswith("prior") else "Mutation"
            groups[name] = {"entry": entry, "args": args, "sha256": hashes[entry]}
    return config


def compare(out, engines):
    stages, metrics = layout_report.stages(out, defaultdict(list))
    with (out / "stages.csv").open("x", encoding="utf-8", newline="") as file:
        writer = csv.writer(file)
        writer.writerow(["engine", "stage", "event", "reads", *layout_report.TIMES])
        writer.writerows(stages)
    for run, _, engine, _, _, _, *values in verify.table(out / "trace.csv")[1:]:
        for name, value in zip(dense.TRACE[5:10], values):
            metrics["trace", "", "", name][engine][run] = int(value)

    # 每步三个批次共用一次刷新，读取则累加全部批次。
    refresh = defaultdict(list)
    totals = defaultdict(int)
    for run, _, engine, step, k, _, elapsed, read, *_ in verify.table(out / "raw.csv")[1:]:
        step = int(step)
        stage = "first" if step < 4 else "steady"
        if k == "1":
            refresh[stage, mutation.EVENTS[step % 4], engine, run].append(int(elapsed))
        totals[stage, engine, run] += int(read)
        totals["all", engine, run] += int(read)
    for (stage, event, engine, run), samples in refresh.items():
        metrics[stage, event, "", "refresh_us"][engine][run] = median(samples) / 1000
    for (stage, engine, run), total in totals.items():
        metrics[stage, "", "", "total_read_ns"][engine][run] = total

    with (out / "paired.csv").open("x", encoding="utf-8", newline="") as file:
        writer = csv.writer(file)
        writer.writerow("candidate reference stage event reads metric candidate_median reference_median "
                        "paired_delta_median wins ties losses".split())
        for reference, candidate in combinations(engines, 2):
            for key, groups in metrics.items():
                a, b = groups[candidate], groups[reference]
                delta = [a[r] - b[r] for r in a]
                writer.writerow([candidate, reference, *key, median(a.values()), median(b.values()),
                                 median(delta), sum(d < 0 for d in delta), delta.count(0),
                                 sum(d > 0 for d in delta)])


def report(out, config, execute):
    kernel = config.get("kernel_base", False)
    positions = iter((r, p) for r, row in enumerate(config["order"], 1)
                     for p in range(1, len(row) + 1))
    with (out / "trace.csv").open("x", encoding="utf-8", newline="") as file:
        writer = csv.writer(file)
        writer.writerow([*dense.TRACE[:3], "profile", *dense.TRACE[3:], *(["trace_tag"] if kernel else [])])

        def traced(engine):
            output, wall, cpu, peak = execute(engine)
            header, *lines = output.splitlines()
            tag, profile, *fields = header.split(",")
            n, cpus, load, build, ready, first, allocated, copied, started = map(int, fields)
            args = config["groups"][engine]
            if config.get("prior") or kernel:
                args = args["args"]
            expected = engine if config.get("scheduling") else args[-2]
            expected_tag = "Trace512" if kernel else "Trace"
            if tag != expected_tag:
                raise ValueError(f"{engine} 要求 {expected_tag}，实际为 {tag}")
            if (profile != expected or n != int(args[4]) or len(lines) != 48
                    or min(cpus, load, build, allocated) <= 0 or copied != 4096 or started != n - 1):
                raise ValueError(f"{engine} 启动计数或批次数量错误：{header}")
            first_batch = sum(map(int, lines[0].split(",")[3:6]))
            if ready + 2 < load + build or first + 3 < ready + first_batch or first > wall * 1e6:
                raise ValueError(f"{engine} 启动计时边界错误：{header}")
            writer.writerow([*next(positions), engine, profile, n, cpus, load, build, ready, first,
                             allocated, copied, started, *([tag] if kernel else [])])
            return "\n".join(lines), wall, cpu, peak, ready, first

        layout.collect(out, config["engines"], config["order"], (), traced)
    compare(out, config["engines"])


def replay(folder):
    data = json.loads((folder / "config.json").read_text("utf-8-sig"), object_pairs_hook=unique_dict)
    config = protocol(data["sha256"], data.get("scheduling", False), data.get("restore", False),
                      data.get("ids", False), data.get("contiguous", False), data.get("prior", False),
                      data.get("kernel_base", False))
    if json.dumps(config, sort_keys=True) != json.dumps(data, sort_keys=True):
        raise ValueError("配置、顺序或命令参数与协议不符")
    raw, processes, traces = (verify.table(folder / name) for name in ("raw.csv", "processes.csv", "trace.csv"))
    count = config["runs"] * len(config["engines"])
    if len(raw) != count * 48 + 1 or len(processes) != count + 1 or len(traces) != count + 1:
        raise ValueError(f"预期 {count} 个进程、{count} 条启动记录和 {count * 48} 个批次")
    samples, timings, headers = iter(raw[1:]), iter(processes[1:]), iter(traces[1:])

    def execute(_):
        fields = next(headers)[3:]
        tag = fields.pop() if config.get("kernel_base") else "Trace"
        header = ",".join([tag, *fields])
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
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--verify", type=Path)
    mode.add_argument("--scheduling", action="store_true", help="仅采集 genpages 分区与等待策略诊断组")
    mode.add_argument("--restore", action="store_true", help="对照 genpages 与 setcurrent 的 Z 恢复路径")
    mode.add_argument("--ids", action="store_true", help="对照 setcurrent 与 rangeids 的整块 ID 表示")
    mode.add_argument("--contiguous", action="store_true", help="对照 setcurrent、rangeids 与 runids 的 ID 表示")
    mode.add_argument("--prior-exe", type=Path, help="用旧程序的 setcurrent 对照新程序的 setcurrent 和 runids")
    mode.add_argument("--kernel-base", type=Path, help="在新旧程序上分别对照 setcurrent 与 runids")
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
    files = {"Mutation": args.exe.resolve()}
    baseline = args.prior_exe or args.kernel_base
    if baseline:
        if baseline.name not in ("Mutation", "Mutation.exe"):
            option = "--prior-exe" if args.prior_exe else "--kernel-base"
            parser.error(f"{option} 需要 Native AOT 的 Mutation 或 Mutation.exe")
        files["PriorMutation"] = baseline.resolve()
    config = protocol(layout.hashes(files), args.scheduling, args.restore, args.ids, args.contiguous,
                      args.prior_exe is not None, args.kernel_base is not None)

    def execute(name):
        group = config["groups"][name]
        if baseline:
            return process_metrics.run([files[group["entry"]], *group["args"]], None)
        return process_metrics.run([files["Mutation"], *group], None)

    args.out.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=args.out.parent, prefix=f".{args.out.name}-") as staging:
        out = Path(staging)
        report(out, config, execute)
        if layout.hashes(files) != config["sha256"]:
            raise ValueError("测量前后入口哈希变化")
        (out / "config.json").write_text(json.dumps(config, indent=2) + "\n", encoding="utf-8")
        out.rename(args.out)


if __name__ == "__main__":
    main()
