"""采集同值批次比例实验，或用 --verify DIR 离线重算。配对差为 reuse 减 standard。"""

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
MODES = ["standard", "reuse"]
SCENARIOS = [(p, kind) for p in range(0, 100, 25) for kind in ("first", "last", "all")] + [(100, "same")]
RAW = ("run order mode same_percent pattern batch same write_ns refresh_ns write_bytes refresh_bytes "
       "page_copies blocks_built blocks_shared columns_copied version old_x_sum x_sum").split()
METRICS = "write_ns refresh_ns total_ns write_bytes refresh_bytes total_bytes page_copies blocks_built".split()
SUMMARY = "same_percent pattern metric standard_median reuse_median paired_delta_median wins ties losses".split()


def protocol(digest):
    if not isinstance(digest, str) or not re.fullmatch("[0-9a-f]{64}", digest):
        raise ValueError("入口 SHA-256 格式错误")
    scenarios = [list(s) for s in SCENARIOS]
    order = [dict(modes=MODES if i % 2 == 0 else MODES[::-1], scenarios=scenarios[i:] + scenarios[:i])
             for i in range(len(scenarios))]
    return dict(sha256=digest, runs=len(order), order=order, entities=N, block_size=256,
                page_size=256, divisors=[251, 241, 239], first_id=512, stride=32768, targets=32,
                warmup=4, batches=32, same_rule="batch % 4 < same_percent / 25", workers=0,
                share_columns=True, share_source_pages=True, share_generation_vectors=True,
                reuse_previous_layout=True, reuse_unchanged_pages={"standard": False, "reuse": True},
                lookup="Adaptive", refresh="Adaptive")


def compute(config, execute):
    raw = [RAW]
    means = {}
    for run, plan in enumerate(config["order"], 1):
        for order, mode in enumerate(plan["modes"], 1):
            key = [run, order, mode]
            rows = execute(key)
            if len(rows) != len(SCENARIOS) * 32:
                raise ValueError(f"{key} 每个进程应有 416 条记录")
            rows = iter(rows)
            version = N + 3
            value = sum((512 + 32768 * i) % 251 + 1 for i in range(32))
            for percent, pattern in plan["scenarios"]:
                changed = 32 if pattern == "all" else 1
                # 预热只推进参考状态，不进入计时和分配均值。
                value += (4 - percent // 25) * changed
                version += 4 * 32
                samples = []
                for batch in range(32):
                    same = batch % 4 < percent // 25
                    clones = 0 if same else changed
                    built = 0 if same and mode == "reuse" else 32
                    version += 32
                    row = next(rows)
                    write, refresh, wb, rb = map(int, row[5:9])
                    expected = [mode, percent, pattern, batch, int(same), write, refresh, wb, rb,
                                clones, built, 4096 - built, 0, version, value, value + clones]
                    if min(write, refresh, wb, rb) < 0 or row != list(map(str, expected)):
                        raise ValueError(f"{key}/{percent}/{pattern}/{batch} 顺序、计量、统计或状态错误：{row}")
                    raw.append([run, order, *expected])
                    value += clones
                    samples.append((write, refresh, write + refresh, wb, rb, wb + rb, clones, built))
                means[run, mode, percent, pattern] = [sum(column) / 32 for column in zip(*samples)]

    summary = [SUMMARY]
    for percent, pattern in SCENARIOS:
        for index, metric in enumerate(METRICS):
            standard, reuse = [[means[r, mode, percent, pattern][index] for r in range(1, config["runs"] + 1)]
                               for mode in MODES]
            delta = [b - a for a, b in zip(standard, reuse)]
            summary.append([percent, pattern, metric, median(standard), median(reuse), median(delta),
                            sum(d < 0 for d in delta), delta.count(0), sum(d > 0 for d in delta)])
    return {"raw.csv": raw, "summary.csv": summary}


def measure(exe, out):
    config = protocol(hashlib.sha256(exe.read_bytes()).hexdigest())

    def execute(key):
        run, _, mode = key
        print(*key, flush=True)
        output = subprocess.run([exe, mode, str(run - 1)], check=True, stdout=subprocess.PIPE, encoding="utf-8")
        return list(csv.reader(output.stdout.splitlines(), strict=True))

    tables = compute(config, execute)
    if hashlib.sha256(exe.read_bytes()).hexdigest() != config["sha256"]:
        raise ValueError("采集前后入口摘要变化")
    (out / "config.json").write_text(json.dumps(config, indent=2) + "\n", encoding="utf-8")
    for name, rows in tables.items():
        with (out / name).open("x", encoding="utf-8", newline="") as file:
            csv.writer(file).writerows(rows)


def verify(folder):
    recorded = json.loads((folder / "config.json").read_text("utf-8-sig"), object_pairs_hook=unique_dict)
    config = protocol(recorded["sha256"])
    if json.dumps(config, sort_keys=True) != json.dumps(recorded, sort_keys=True):
        raise ValueError("配置、参数或轮序错误")
    tables = {}
    for name in ("raw.csv", "summary.csv"):
        with (folder / name).open(encoding="utf-8-sig", newline="") as file:
            tables[name] = list(csv.reader(file, strict=True))
    if len(tables["raw.csv"]) != 10817:
        raise ValueError("预期 10816 条原始记录")
    raw = iter(tables["raw.csv"][1:])
    for name, rows in compute(config, lambda key: [next(raw)[2:] for _ in range(416)]).items():
        if tables[name] != [list(map(str, row)) for row in rows]:
            raise ValueError(f"{name} 表头、顺序或数值与离线重算不符")
    print("核验通过：26 个进程，10816 条原始记录，104 条汇总")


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
