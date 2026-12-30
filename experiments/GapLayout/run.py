"""四个逻辑 CPU 下比较单缺口、代次复用和连续区间布局。配对差为候选减参照，负值计胜。"""

import argparse
import csv
from functools import cache
import hashlib
from itertools import combinations, permutations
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


MODES = ("contiguous", "unshared", "single")
SCENARIOS = [(n, shape) for n in (4096, 1048576) for shape in ("full", "center", "vary", "two")]
METRICS = "refresh_ns refresh_bytes read10_ns ids_ns ids_bytes".split()
RAW = ["run", "order", "mode", "size", "shape", "cpus", *METRICS, "hits", "checksum10", "id_sum", "lookup_ns", "lookup_sum"]
SUMMARY = "size shape metric single_median contiguous_median paired_delta_median wins ties losses".split()
PAIRS = ("size shape metric reference candidate reference_median candidate_median "
         "paired_delta_median wins ties losses").split()


def protocol(digest, cpus, legacy=False):
    if not isinstance(digest, str) or not re.fullmatch("[0-9a-f]{64}", digest):
        raise ValueError("入口 SHA-256 格式错误")
    if (not isinstance(cpus, list) or len(cpus) != 4 or any(type(c) is not int or c < 0 for c in cpus)
            or sorted(set(cpus)) != cpus):
        raise ValueError("需要按升序绑定四个不同的逻辑 CPU，请用 Mutation/four_affinity.py 启动采集")
    order = []
    sequences = list(permutations(("single", "contiguous") if legacy else MODES))
    for i in range(12):
        offset = i % len(SCENARIOS)
        modes = sequences[i % len(sequences)]
        order.append([[mode, n, shape] for n, shape in SCENARIOS[offset:] + SCENARIOS[:offset] for mode in modes])
    config = dict(sha256=digest, cpus=cpus, runs=len(order), order=order, block_size=1024,
                  divisors=[251, 241, 239], serial_reads=10, ids_passes=1,
                  warmup_size=1024, lookup_passes=32, lookup_column="Y", lookup_offsets=[0, "gap", 513, 1023],
                  gap=dict(full=512, center=512, vary="1 + (block * 37) % 1022", two=255),
                  removed_z=dict(full=[], center=[512], vary=["gap"], two=[255, 768]))
    if legacy:
        config["reference"] = "contiguous"
    else:
        config["groups"] = {
            mode: dict(id_storage="Contiguous" if mode == "contiguous" else "SingleGap",
                       share_generation_vectors=mode != "unshared") for mode in MODES
        }
        config["unshared_includes_full"] = True
    canonical = json.dumps(config, sort_keys=True, separators=(",", ":")).encode("utf-8")
    config["protocol_sha256"] = hashlib.sha256(canonical).hexdigest()
    return config


@cache
def reference(size, shape):
    hits = checksum = id_sum = lookup = 0
    for block in range(size // 1024):
        start = block * 1024
        missing = {"full": (), "center": (512,), "vary": (1 + (block * 37) % 1022,), "two": (255, 768)}[shape]
        gap = missing[0] if missing else 512
        for offset in range(1024):
            if offset in missing:
                continue
            i = start + offset
            hits += 1
            id_sum += i
            checksum += (i % 251 + 1) * (i % 241 + 1) + i % 239 + 1 + i + 1
        lookup += sum((start + offset) % 241 + 1 for offset in (0, gap, 513, 1023) if offset not in missing)
    return hits, 10 * checksum, id_sum, 32 * lookup


def compute(config, execute):
    raw = [RAW]
    samples = {}
    legacy = "groups" not in config
    for run, plan in enumerate(config["order"], 1):
        for order, (mode, size, shape) in enumerate(plan, 1):
            hits, checksum, id_sum, lookup = reference(size, shape)
            row = execute(run, order, mode, size, shape)
            if len(row) != len(RAW) - 2:
                raise ValueError(f"{run}/{order} 输出字段数量错误：{row}")
            metrics = list(map(int, row[4:4 + len(METRICS)]))
            lookup_ns = int(row[-2])
            expected = [mode, size, shape, 4, *metrics, hits, checksum, id_sum, lookup_ns, lookup]
            if min(*metrics, lookup_ns) < 0 or row != list(map(str, expected)):
                raise ValueError(f"{run}/{order}/{mode}/{size}/{shape} 顺序、CPU、计量或校验和错误：{row}")
            implicit = shape == "full" or (mode != "contiguous" and shape in ("center", "vary"))
            # 首次刷新必复制三列。首版仅满块共享代次，三组实验还允许单缺口共享。
            shared = implicit and mode != "unshared" and (shape == "full" or not legacy)
            generations = hits // (size // config["block_size"]) if shared else hits
            minimum = 4 * (3 * hits + generations)
            if not implicit:
                # 显式编号另存每行 ID，当前两种非连续布局均使用位图和字前缀。
                minimum += 4 * hits + 12 * (size // 64)
            if metrics[1] < minimum:
                raise ValueError(f"{run}/{order}/{mode}/{size}/{shape} 刷新分配不足，至少应有 {minimum} 字节")
            if implicit and metrics[4] < hits * 4:
                raise ValueError(f"{run}/{order}/{mode}/{size}/{shape} 首次读取 Ids 分配不足，至少应有 {hits * 4} 字节")
            raw.append([run, order, *expected])
            samples[run, mode, size, shape] = [*metrics, lookup_ns, metrics[1] + metrics[4]]

    summary = [SUMMARY if legacy else PAIRS]
    modes = ("contiguous", "single") if legacy else MODES
    for size, shape in SCENARIOS:
        for index, metric in enumerate([*METRICS, "lookup_ns", "total_bytes"]):
            values = {mode: [samples[r, mode, size, shape][index] for r in range(1, config["runs"] + 1)]
                      for mode in modes}
            for base, candidate in combinations(modes, 2):
                a, b = values[base], values[candidate]
                delta = [y - x for x, y in zip(a, b)]
                columns = [median(b), median(a)] if legacy else [base, candidate, median(a), median(b)]
                summary.append([size, shape, metric, *columns, median(delta),
                                sum(d < 0 for d in delta), delta.count(0), sum(d > 0 for d in delta)])
    return {"raw.csv": raw, "summary.csv": summary}


def measure(exe, out):
    config = protocol(hashlib.sha256(exe.read_bytes()).hexdigest(), current_cpus())

    def execute(run, order, mode, size, shape):
        print(run, order, mode, size, shape, flush=True)
        command = [exe, mode, str(size), shape]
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
    config = protocol(recorded["sha256"], recorded["cpus"], legacy="groups" not in recorded)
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
