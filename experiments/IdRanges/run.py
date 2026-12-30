"""比较显式与隐式满块编号，可选加入连续范围。配对差为候选减参照，负值计胜。--verify DIR 离线重算。"""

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
sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "FastRead"))
from verify_current import unique_dict


WIDTH = 256
MODES = ["explicit", "implicit"]
STORAGE = {"explicit": "Explicit", "implicit": "FullBlocks", "contiguous": "Contiguous"}
SCENARIOS = [(n, shape) for n in (4096, 1048576) for shape in ("full", "clustered", "spread", "alternating")]
METRICS = "refresh_ns checksum_ns first_ids_ns second_ids_ns refresh_bytes checksum_bytes first_ids_bytes second_ids_bytes".split()
RAW = ["run", "order", "mode", "entities", "shape", *METRICS, "hits", "ranges", "checksum", "first_sum", "second_sum"]
SUMMARY = "entities shape metric explicit_median implicit_median paired_delta_median wins ties losses".split()
PAIRS = ("entities shape metric reference candidate reference_median candidate_median "
         "paired_delta_median wins ties losses").split()


def protocol(digest, contiguous=False):
    if not isinstance(digest, str) or not re.fullmatch("[0-9a-f]{64}", digest):
        raise ValueError("入口 SHA-256 格式错误")
    order = []
    sequences = list(permutations(STORAGE if contiguous else MODES))
    for i in range(12):
        modes = sequences[i % len(sequences)]
        offset = i % len(SCENARIOS)
        order.append([[mode, n, shape] for n, shape in SCENARIOS[offset:] + SCENARIOS[:offset] for mode in modes])
    storage = {"id_storage": STORAGE} if contiguous else {"implicit_full_block_ids": {"explicit": False, "implicit": True}}
    config = dict(sha256=digest, runs=len(order), order=order, block_size=WIDTH, warmup_entities=1024,
                  page_generations=True, page_sizes=[0, WIDTH, WIDTH], divisors=[251, 241, 239],
                  lookup="Adaptive", share_source_pages=True, share_generation_vectors=True,
                  reuse_previous_layout=True, **storage,
                  removed_z=dict(full="none", clustered="id < N/256", spread="id % 256 == 0",
                                 alternating="id % 2 == 0"), workers=1, ids_passes=2)
    canonical = json.dumps(config, sort_keys=True, separators=(",", ":")).encode("utf-8")
    config["protocol_sha256"] = hashlib.sha256(canonical).hexdigest()
    return config


@cache
def reference(n, shape):
    hits = ranges = checksum = id_sum = 0
    for start in range(0, n, WIDTH):
        ids = range(start, start + WIDTH)
        if shape == "clustered":
            ids = range(max(start, n // WIDTH), start + WIDTH)
        elif shape == "spread":
            ids = ids[1:]
        elif shape == "alternating":
            ids = ids[1::2]
        hits += len(ids)
        ranges += bool(ids) and ids[-1] - ids[0] + 1 == len(ids)
        id_sum += sum(ids)
        checksum += sum((i % 251 + 1) * (i % 241 + 1) + i % 239 + 1 + i + 1 for i in ids)
    return hits, ranges, checksum, id_sum, id_sum


def compute(config, execute):
    raw = [RAW]
    samples = {}
    for run, plan in enumerate(config["order"], 1):
        for order, (mode, n, shape) in enumerate(plan, 1):
            truth = reference(n, shape)
            row = execute(run, order, mode, n, shape)
            metrics = list(map(int, row[3:3 + len(METRICS)]))
            expected = [mode, n, shape, *metrics, *truth]
            if (len(metrics) != len(METRICS) or min(metrics) < 0 or min(metrics[:5]) == 0
                    or row != list(map(str, expected))):
                raise ValueError(f"{run}/{order}/{mode}/{n}/{shape} 顺序、计量或校验和错误：{row}")
            # 只计首次物化的 int 载荷，不含数组头和对齐。
            minimum = 0
            if mode == "implicit" and shape in ("full", "clustered"):
                blocks = n // WIDTH
                missing = (blocks + WIDTH - 1) // WIDTH if shape == "clustered" else 0
                minimum = 4 * WIDTH * (blocks - missing)
            elif mode == "contiguous" and shape != "alternating":
                minimum = 4 * truth[0]
            allocated = metrics[METRICS.index("first_ids_bytes")]
            if allocated < minimum:
                raise ValueError(f"{run}/{order}/{mode}/{n}/{shape} first_ids_bytes 分配不足："
                                 f"实际 {allocated} 字节，至少需要 {minimum} 字节")
            raw.append([run, order, *expected])
            samples[run, mode, n, shape] = metrics

    contiguous = "id_storage" in config
    summary = [PAIRS if contiguous else SUMMARY]
    modes = STORAGE if contiguous else MODES
    for n, shape in SCENARIOS:
        for index, metric in enumerate(METRICS):
            values = {mode: [samples[r, mode, n, shape][index] for r in range(1, config["runs"] + 1)]
                      for mode in modes}
            for base, candidate in combinations(modes, 2):
                a, b = values[base], values[candidate]
                delta = [y - x for x, y in zip(a, b)]
                labels = [base, candidate] if contiguous else []
                summary.append([n, shape, metric, *labels, median(a), median(b), median(delta),
                                sum(d < 0 for d in delta), delta.count(0), sum(d > 0 for d in delta)])
    return {"raw.csv": raw, "summary.csv": summary}


def measure(exe, out, contiguous=False):
    config = protocol(hashlib.sha256(exe.read_bytes()).hexdigest(), contiguous)

    def execute(run, order, mode, n, shape):
        print(run, order, mode, n, shape, flush=True)
        output = subprocess.run([exe, mode, str(n), shape], check=True, stdout=subprocess.PIPE, encoding="utf-8")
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
    config = protocol(recorded["sha256"], "id_storage" in recorded)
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
    parser.add_argument("--contiguous", action="store_true", help="加入连续范围编号，按三种模式的六种排列轮换")
    parser.add_argument("--verify", type=Path)
    args = parser.parse_args()
    if args.verify:
        if args.exe or args.out or args.contiguous:
            parser.error("离线核验仅需 --verify DIR")
        verify(args.verify)
        return
    if not args.exe or not args.exe.is_file() or not args.out or args.out.exists() or args.out.is_symlink():
        parser.error("采集需要 --exe 指向发布入口，--out 指向尚未存在的目录")
    args.out.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=args.out.parent, prefix=f".{args.out.name}-") as staging:
        pending = Path(staging)
        measure(args.exe.resolve(), pending, args.contiguous)
        pending.rename(args.out)


if __name__ == "__main__":
    main()
