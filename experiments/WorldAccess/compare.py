"""同机对照两份 WorldAccess 入口。每个模式按同轮配对，差为 after 减 before，负值计胜。"""

import argparse
import csv
import hashlib
import json
from pathlib import Path
from statistics import median
import subprocess
import sys
import tempfile

sys.dont_write_bytecode = True
import run
from four_affinity import current_cpus
from verify_current import unique_dict


VERSIONS = ("before", "after")
SUMMARY = "mode metric before_median after_median paired_delta_median wins ties losses".split()


def protocol(hashes, cpus):
    if not isinstance(hashes, dict) or set(hashes) != set(VERSIONS) or hashes["before"] == hashes["after"]:
        raise ValueError("需要 before 和 after 两份不同的入口摘要")
    config = run.protocol(hashes["before"], cpus)
    run.protocol(hashes["after"], cpus)
    order = []
    for i, plan in enumerate(config["order"]):
        versions = VERSIONS if i % 2 == 0 else VERSIONS[::-1]
        order.append([[version, mode] for mode in plan for version in versions])
    del config["protocol_sha256"]
    config.update(sha256=hashes, reference="before", order=order)
    canonical = json.dumps(config, sort_keys=True, separators=(",", ":")).encode("utf-8")
    config["protocol_sha256"] = hashlib.sha256(canonical).hexdigest()
    return config


def compute(config, execute):
    raw = [[*run.RAW[:2], "version", *run.RAW[2:]]]
    samples = {}
    for trial, plan in enumerate(config["order"], 1):
        for position, (version, mode) in enumerate(plan, 1):
            group = config["groups"][mode]
            row = execute(trial, position, version, mode)
            write, refresh = map(int, row[3:5])
            expected = [mode, 4, group["writers"], write, refresh, group["version_delta"],
                        config["hits"], config["old_value"], config["new_value"]]
            if min(write, refresh) <= 0 or row != list(map(str, expected)):
                raise ValueError(f"{trial}/{position}/{version}/{mode} 组别、CPU、写者数、计时或快照结果错误：{row}")
            raw.append([trial, position, version, *expected])
            samples[trial, version, mode] = write, refresh

    summary = [SUMMARY]
    for mode in run.MODES:
        for index, metric in enumerate(("write_ns", "refresh_ns")):
            before, after = [[samples[r, version, mode][index] for r in range(1, config["runs"] + 1)]
                             for version in VERSIONS]
            delta = [b - a for a, b in zip(before, after)]
            summary.append([mode, metric, median(before), median(after), median(delta),
                            sum(d < 0 for d in delta), delta.count(0), sum(d > 0 for d in delta)])
    return {"raw.csv": raw, "summary.csv": summary}


def measure(files, out):
    def hashes():
        return {version: hashlib.sha256(path.read_bytes()).hexdigest() for version, path in files.items()}

    config = protocol(hashes(), current_cpus())

    def execute(trial, position, version, mode):
        print(trial, position, version, mode, flush=True)
        command = [files[version], *config["groups"][mode]["args"]]
        output = subprocess.run(command, check=True, stdout=subprocess.PIPE, encoding="utf-8")
        row, = csv.reader(output.stdout.splitlines(), strict=True)
        return row

    tables = compute(config, execute)
    if current_cpus() != config["cpus"]:
        raise ValueError("采集前后 CPU 亲和性变化")
    if hashes() != config["sha256"]:
        raise ValueError("采集前后入口摘要变化")
    (out / "config.json").write_text(json.dumps(config, indent=2) + "\n", encoding="utf-8")
    for name, rows in tables.items():
        with (out / name).open("x", encoding="utf-8", newline="") as file:
            csv.writer(file).writerows(rows)


def verify(folder):
    recorded = json.loads((folder / "config.json").read_text("utf-8-sig"), object_pairs_hook=unique_dict)
    config = protocol(recorded["sha256"], recorded["cpus"])
    if json.dumps(config, sort_keys=True) != json.dumps(recorded, sort_keys=True):
        raise ValueError("配置、参数、协议摘要或轮序错误")
    tables = {}
    for name in ("raw.csv", "summary.csv"):
        with (folder / name).open(encoding="utf-8-sig", newline="") as file:
            tables[name] = list(csv.reader(file, strict=True))
    processes = sum(map(len, config["order"]))
    if len(tables["raw.csv"]) != processes + 1:
        raise ValueError(f"预期 {processes} 个进程的记录")
    raw = iter(tables["raw.csv"][1:])
    for name, rows in compute(config, lambda *_: next(raw)[3:]).items():
        if tables[name] != [list(map(str, row)) for row in rows]:
            raise ValueError(f"{name} 表头、顺序或数值与离线重算不符")
    print(f"核验通过：{processes} 条进程记录，{len(tables['summary.csv']) - 1} 条汇总")


def main():
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument("--before", type=Path)
    parser.add_argument("--after", type=Path)
    parser.add_argument("--out", type=Path)
    parser.add_argument("--verify", type=Path)
    args = parser.parse_args()
    if args.verify:
        if args.before or args.after or args.out:
            parser.error("离线核验仅需 --verify DIR")
        verify(args.verify)
        return
    if not args.before or not args.before.is_file() or not args.after or not args.after.is_file():
        parser.error("采集需要 --before 和 --after 指向两个发布入口")
    if not args.out or args.out.exists() or args.out.is_symlink():
        parser.error("--out 需要指向尚未存在的目录")
    args.out.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=args.out.parent, prefix=f".{args.out.name}-") as staging:
        pending = Path(staging)
        measure({"before": args.before.resolve(), "after": args.after.resolve()}, pending)
        pending.rename(args.out)


if __name__ == "__main__":
    main()
