"""比较连续和分页代数表。配对差为 paged 减 flat，负值计胜。--verify DIR 离线重算。"""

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
sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "FastRead"))
from verify_current import unique_dict


N = 1 << 20
LEVELS = [0, 1, 64, 512, 2048, 3840, 4096]
FIXED_LEVELS = [16, 64, 256, 1024, 2048, 4096]
MODES = ["flat", "paged"]
METRICS = "create_ns first_ns second_ns read_ns create_bytes first_bytes second_bytes read_bytes".split()
RAW = ["run", "order", "mode", "blocks", *METRICS, "version", "alive", "checksum"]
SUMMARY = "blocks metric flat_median paged_median paired_delta_median wins ties losses".split()


def protocol(digest, fixed_count=False):
    if not isinstance(digest, str) or not re.fullmatch("[0-9a-f]{64}", digest):
        raise ValueError("入口 SHA-256 格式错误")
    order = []
    levels = FIXED_LEVELS if fixed_count else LEVELS
    for i in range(12 if fixed_count else 10):
        # 第二组六轮多移一档，每档两次作为起点时先跑的模式相反。
        offset = (i + (i // 6 if fixed_count else 0)) % len(levels)
        modes = MODES if i % 2 == 0 else MODES[::-1]
        order.append([[mode, k] for k in levels[offset:] + levels[:offset] for mode in modes])
    config = dict(sha256=digest, runs=len(order), order=order, entities=N, block_size=256,
                  page_generations={"flat": False, "paged": True}, columns=0, passes=2,
                  target="floor(i * block_count / k) * 256 + (73 * i % 256)",
                  warmup=dict(entities=1 << 14, blocks=16),
                  reads=dict(count=N, seed=0, multiplier=1664525, increment=1013904223, modulus=N))
    if fixed_count:
        config.update(fixed_count=4096, target="b * (4096 / k) * 256 + j, 0 <= j < 4096 / k")
    canonical = json.dumps(config, sort_keys=True, separators=(",", ":")).encode("utf-8")
    config["protocol_sha256"] = hashlib.sha256(canonical).hexdigest()
    return config


def compute(config, execute):
    fixed = "fixed_count" in config
    raw = [RAW + ["profile", "recreated"] if fixed else RAW]
    samples = {}
    for run, plan in enumerate(config["order"], 1):
        for order, (mode, k) in enumerate(plan, 1):
            row = execute(run, order, mode, k)
            metrics = list(map(int, row[2:10]))
            count = config.get("fixed_count", k)
            expected = [mode, k, *metrics, N + 4 * count, N, N + 2 * count]
            if fixed:
                expected.extend(["fixed", count])
            if (len(metrics) != len(METRICS) or min(metrics) < 0 or min(metrics[0], metrics[3], metrics[4]) == 0
                    or row != list(map(str, expected))):
                raise ValueError(f"{run}/{order}/{mode}/{k} 顺序、计量、版本或校验和错误：{row}")
            # 每个首次重建的块至少分配 256 个 uint 的页载荷，不计平台相关的数组头和对齐。
            if mode == "paged" and k > 0 and metrics[5] < k * 256 * 4:
                raise ValueError(f"{run}/{order}/{mode}/{k} 首次重建分配不足：{metrics[5]} 字节")
            raw.append([run, order, *expected])
            samples[run, mode, k] = metrics

    summary = [SUMMARY]
    for k in (FIXED_LEVELS if fixed else LEVELS):
        for index, metric in enumerate(METRICS):
            flat, paged = [[samples[r, mode, k][index] for r in range(1, config["runs"] + 1)]
                           for mode in MODES]
            delta = [b - a for a, b in zip(flat, paged)]
            summary.append([k, metric, median(flat), median(paged), median(delta),
                            sum(d < 0 for d in delta), delta.count(0), sum(d > 0 for d in delta)])
    return {"raw.csv": raw, "summary.csv": summary}


def measure(exe, out, fixed_count=False):
    config = protocol(hashlib.sha256(exe.read_bytes()).hexdigest(), fixed_count)

    def execute(run, order, mode, k):
        print(run, order, mode, k, flush=True)
        command = [exe, mode, str(k)]
        if fixed_count:
            command.append("fixed")
        output = subprocess.run(command, check=True, stdout=subprocess.PIPE, encoding="utf-8")
        row, = csv.reader(output.stdout.splitlines(), strict=True)
        return row

    tables = compute(config, execute)
    if hashlib.sha256(exe.read_bytes()).hexdigest() != config["sha256"]:
        raise ValueError("采集前后入口摘要变化")
    (out / "config.json").write_text(json.dumps(config, indent=2) + "\n", encoding="utf-8")
    for name, rows in tables.items():
        with (out / name).open("x", encoding="utf-8", newline="") as file:
            csv.writer(file).writerows(rows)


def verify(folder):
    recorded = json.loads((folder / "config.json").read_text("utf-8-sig"), object_pairs_hook=unique_dict)
    config = protocol(recorded["sha256"], "fixed_count" in recorded)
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
    parser.add_argument("--fixed-count", action="store_true", help="固定每遍重建 4096 个编号，轮转六档块数")
    parser.add_argument("--verify", type=Path)
    args = parser.parse_args()
    if args.verify:
        if args.exe or args.out or args.fixed_count:
            parser.error("离线核验仅需 --verify DIR")
        verify(args.verify)
        return
    if not args.exe or not args.exe.is_file() or not args.out or args.out.exists() or args.out.is_symlink():
        parser.error("采集需要 --exe 指向发布入口，--out 指向尚未存在的目录")
    args.out.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=args.out.parent, prefix=f".{args.out.name}-") as staging:
        pending = Path(staging)
        measure(args.exe.resolve(), pending, args.fixed_count)
        pending.rename(args.out)


if __name__ == "__main__":
    main()
