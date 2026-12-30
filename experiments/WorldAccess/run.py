"""四个逻辑 CPU 下的世界写入实验。配对差为本组减 safe，负值计胜。local 合并更新，不参加配对。"""

import argparse
import csv
import hashlib
import json
from pathlib import Path
import re
from statistics import median
import subprocess
import sys
import tempfile

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "Mutation"))
sys.path.insert(0, str(ROOT / "FastRead"))
from four_affinity import current_cpus
from verify_current import unique_dict


MODES = ("single", "safe", "four", "batch", "local")
RAW = "run order mode cpus writers write_ns refresh_ns version_delta hits old_value new_value".split()
SUMMARY = "mode metric median maximum paired_delta_median wins ties losses".split()


def protocol(digest, cpus):
    if not isinstance(digest, str) or not re.fullmatch("[0-9a-f]{64}", digest):
        raise ValueError("入口 SHA-256 格式错误")
    if (not isinstance(cpus, list) or len(cpus) != 4 or any(type(c) is not int or c < 0 for c in cpus)
            or sorted(set(cpus)) != cpus):
        raise ValueError("需要按升序绑定四个不同的逻辑 CPU，请用 Mutation/four_affinity.py 启动采集")
    forward = [[MODES[(i + shift) % 5] for i in (0, 1, 4, 2, 3)] for shift in range(5)]
    order = (forward + [row[::-1] for row in forward]) * 2
    groups = {mode: dict(args=[mode], writers=1 if mode in ("single", "safe") else 4,
                         concurrency="SingleWriter" if mode == "single" else "Synchronized",
                         batch_size=256 if mode == "batch" else 1,
                         increment=256 if mode == "local" else 1,
                         version_delta=256 if mode == "local" else 65536) for mode in MODES}
    config = dict(sha256=digest, cpus=cpus, runs=len(order), order=order, groups=groups,
                  hits=4096, old_value=0, new_value=65536, reference="safe")
    canonical = json.dumps(config, sort_keys=True, separators=(",", ":")).encode("utf-8")
    config["protocol_sha256"] = hashlib.sha256(canonical).hexdigest()
    return config


def compute(config, execute):
    raw = [RAW]
    samples = {mode: [] for mode in MODES}
    for run, plan in enumerate(config["order"], 1):
        for order, mode in enumerate(plan, 1):
            group = config["groups"][mode]
            row = execute(run, order, mode)
            write, refresh = map(int, row[3:5])
            expected = [mode, 4, group["writers"], write, refresh, group["version_delta"],
                        config["hits"], config["old_value"], config["new_value"]]
            if min(write, refresh) <= 0 or row != list(map(str, expected)):
                raise ValueError(f"{run}/{order}/{mode} 组别、CPU、写者数、计时或快照结果错误：{row}")
            raw.append([run, order, *expected])
            samples[mode].append((write, refresh))

    summary = [SUMMARY]
    for mode in MODES:
        for index, metric in enumerate(("write_ns", "refresh_ns")):
            values = [row[index] for row in samples[mode]]
            paired = [""] * 4
            if mode != "local":
                delta = [v - base[index] for v, base in zip(values, samples[config["reference"]])]
                paired = [median(delta), sum(d < 0 for d in delta), delta.count(0), sum(d > 0 for d in delta)]
            summary.append([mode, metric, median(values), max(values), *paired])
    return {"raw.csv": raw, "summary.csv": summary}


def measure(exe, out):
    config = protocol(hashlib.sha256(exe.read_bytes()).hexdigest(), current_cpus())

    def execute(run, order, mode):
        print(run, order, mode, flush=True)
        command = [exe, *config["groups"][mode]["args"]]
        output = subprocess.run(command, check=True, stdout=subprocess.PIPE, encoding="utf-8")
        row, = csv.reader(output.stdout.splitlines(), strict=True)
        return row

    tables = compute(config, execute)
    if current_cpus() != config["cpus"]:
        raise ValueError("采集前后 CPU 亲和性变化")
    if hashlib.sha256(exe.read_bytes()).hexdigest() != config["sha256"]:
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
    for name, rows in compute(config, lambda *_: next(raw)[2:]).items():
        if tables[name] != [list(map(str, row)) for row in rows]:
            raise ValueError(f"{name} 表头、顺序或数值与离线重算不符")
    print(f"核验通过：{processes} 条进程记录，{len(tables['summary.csv']) - 1} 条汇总")


def main():
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument("--exe", type=Path)
    parser.add_argument("--out", type=Path)
    parser.add_argument("--verify", type=Path)
    args = parser.parse_args()
    if args.verify:
        if args.exe or args.out:
            parser.error("离线核验仅需 --verify DIR")
        verify(args.verify)
        return
    if not args.exe or not args.exe.is_file() or not args.out or args.out.exists() or args.out.is_symlink():
        parser.error("采集需要 --exe 指向发布入口，--out 指向尚未存在的目录")
    args.out.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=args.out.parent, prefix=f".{args.out.name}-") as staging:
        pending = Path(staging)
        measure(args.exe.resolve(), pending)
        pending.rename(args.out)


if __name__ == "__main__":
    main()
