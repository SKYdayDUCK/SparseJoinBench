"""十个外部实现与 Update8、Update16 的冷启动动态对照。单轮仅供试跑。

--verify DIR 离线回放全部记录，无须被测程序。摘要只能核对格式，不能证明上游身份。
"""

import argparse
from collections import defaultdict
import csv
import json
from pathlib import Path
import shutil
import sys
import tempfile

sys.dont_write_bytecode = True
import layout
import layout_report
import run as mutation
import verify
import process_metrics
from verify_current import unique_dict


STANDALONE = ("Bevy", "EnTT", "Flecs", "Specs", "EntityX", "Ark", "Goke")
MANAGED = ("Entitas", "Frent")
EXTERNAL = (*STANDALONE, *MANAGED, "Ritmo")
PROFILES = ("range", "overlap", "densex", "genpages", "setcurrent", "rangeids", "runids")
TABLES = ("raw.csv", "processes.csv", "summary.csv", "stages.csv", "compare.csv", "all-configs.csv")


def protocol(native, runs, hashes, profile=None):
    if type(native) is not bool or type(runs) is not int or runs not in (1, 12):
        raise ValueError("执行方式或轮数错误")
    entry = "Mutation" if native else "Mutation.dll"
    groups = {name: {"entry": entry, "args": [*layout.UPDATES[name], "cold"]}
              for name in ("Update8", "Update16")}
    if profile is not None:
        if profile not in PROFILES:
            raise ValueError("未知的稠密导入配置")
        for group in groups.values():
            group["args"].append(profile)
    for name in EXTERNAL:
        groups[name] = {"entry": name, "args": ["--mutation"] if name in (*MANAGED, "Ark", "Goke", "Ritmo") else []}
    engines = list(groups)
    config = dict(engines=engines, groups=groups, native=native, runs=runs, trial=runs == 1,
                  order=layout.williams(engines)[:runs], entities=mutation.N, events=list(mutation.EVENTS),
                  batches=list(mutation.BATCHES), writes_per_step=32, pre_read=False, first_steps=4,
                  measured_cycles=3, sha256=hashes)
    if profile is not None:
        config["profile"] = profile
    return config


def artifacts(args):
    files = {name: getattr(args, name.lower()).resolve() for name in EXTERNAL}
    if files["Ritmo"].name != "main.mjs":
        raise ValueError("--ritmo 需要 main.mjs")
    for name, command in (("node", args.node), ("dotnet", "dotnet")):
        executable = shutil.which(command)
        if not executable:
            raise FileNotFoundError(f"无法定位 {name} 可执行文件")
        files[name] = Path(executable).resolve()
    if args.native:
        files["Mutation"] = args.dll.resolve()
    else:
        files["Mutation.dll"] = args.dll.resolve()
        files["SparseJoin.dll"] = files["Mutation.dll"].with_name("SparseJoin.dll")
    for name in MANAGED:
        files[name + ".dll"] = files[name].with_name(name + ".dll")
    files["package-lock.json"] = files["Ritmo"].with_name("package-lock.json")
    return files


def report(out, config, execute):
    layout.collect(out, config["engines"], config["order"], EXTERNAL, execute)
    stages, metrics = layout_report.stages(out, defaultdict(list))
    for name, header, rows in (
        ("stages.csv", "engine stage event reads write_us refresh_us read_us total_us", stages),
        ("compare.csv", "engine stage event reads metric value external best ratio wins ties losses",
         layout_report.compare(metrics, external=EXTERNAL)),
        ("all-configs.csv", "engine stage event reads metric value competitor best ratio wins ties losses",
         layout_report.compare(metrics, all_configs=True, external=EXTERNAL)),
    ):
        with (out / name).open("x", encoding="utf-8", newline="") as file:
            writer = csv.writer(file)
            writer.writerow(header.split())
            writer.writerows(rows)


def measure(args, out):
    files = artifacts(args)
    config = protocol(args.native, args.runs, layout.hashes(files), args.profile)

    def execute(name):
        group = config["groups"][name]
        entry = group["entry"]
        if entry == "Ritmo":
            prefix = [files["node"]]
        elif entry in MANAGED or entry == "Mutation.dll":
            prefix = [files["dotnet"]]
        else:
            prefix = []
        return process_metrics.run([*prefix, files[entry], *group["args"]], None)

    if config["trial"]:
        print("单轮仅供试跑，不可作为正式排名。", flush=True)
    report(out, config, execute)
    if artifacts(args) != files or layout.hashes(files) != config["sha256"]:
        raise ValueError("测量前后入口或依赖哈希变化")
    (out / "config.json").write_text(json.dumps(config, indent=2) + "\n", encoding="utf-8")


def replay(folder):
    data = json.loads((folder / "config.json").read_text("utf-8-sig"), object_pairs_hook=unique_dict)
    hashes = data["sha256"]
    required = [*EXTERNAL, "node", "dotnet", "Entitas.dll", "Frent.dll", "package-lock.json"]
    required += ["Mutation"] if data["native"] else ["Mutation.dll", "SparseJoin.dll"]
    verify.check_hashes(hashes, dict.fromkeys(required))
    config = protocol(data["native"], data["runs"], hashes, data.get("profile"))
    if json.dumps(config, sort_keys=True) != json.dumps(data, sort_keys=True):
        raise ValueError("配置、顺序或命令参数与协议不符")
    raw = verify.table(folder / "raw.csv")
    processes = verify.table(folder / "processes.csv")
    count = len(config["engines"]) * config["runs"]
    if len(raw) != count * 48 + 1 or len(processes) != count + 1:
        raise ValueError("进程或批次数量不符")
    samples = iter(raw[1:])
    timings = iter(processes[1:])

    def execute(engine):
        name = engine if engine in EXTERNAL else "Full"
        output = "\n".join(",".join([name, *next(samples)[3:]]) for _ in range(48))
        wall, cpu, peak = next(timings)[3:]
        return output, float(wall), float(cpu), int(peak)

    # 驱动依照协议重新生成全部主键和顺序，连同原始记录逐列比较。
    with tempfile.TemporaryDirectory() as staging:
        out = Path(staging)
        report(out, config, execute)
        for filename in TABLES:
            if verify.table(out / filename) != verify.table(folder / filename):
                raise ValueError(f"{filename} 与离线重算不符")
    print(f"核验通过：{count} 个进程，{count * 48} 个批次，试跑={config['trial']}")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--verify", type=Path)
    parser.add_argument("--native", action="store_true")
    parser.add_argument("--profile", choices=PROFILES, help="两档 Update 同时使用指定稠密导入配置")
    parser.add_argument("--node", default="node")
    parser.add_argument("--runs", type=int, choices=(1, 12), default=12)
    paths = ["dll", "out", *(name.lower() for name in EXTERNAL)]
    for name in paths:
        parser.add_argument("--" + name, type=Path)
    args = parser.parse_args()
    if args.verify:
        replay(args.verify)
        return
    for name in paths:
        if not getattr(args, name):
            parser.error(f"采集缺少 --{name}")
    if args.dll.name not in (("Mutation", "Mutation.exe") if args.native else ("Mutation.dll",)):
        parser.error("--dll 需要 Mutation.dll，使用 --native 时需要 Mutation 或 Mutation.exe")
    if args.out.exists() or args.out.is_symlink():
        parser.error("请指定新的输出目录")
    args.out.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=args.out.parent, prefix=f".{args.out.name}-") as staging:
        pending = Path(staging)
        measure(args, pending)
        pending.rename(args.out)


if __name__ == "__main__":
    main()
