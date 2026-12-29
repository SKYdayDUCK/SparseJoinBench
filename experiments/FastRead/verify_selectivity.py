"""Python 3.9+ 离线只读核验，成功和失败均输出 JSON。失败返回非零退出码。
python experiments/FastRead/verify_selectivity.py results/selectivity --publish-manifest results/native-release/publish-manifest.json
回执可省略，提供时比对 AVX2 产物。每轮按进程内 15 批查询的中位数比较，
严格快于同轮所有外部引擎才计胜。无签名计时记录仅可检验内部一致性。
"""

import csv
import hashlib
import json
import math
from pathlib import Path
import random
import re
from statistics import median
import struct
import sys

sys.dont_write_bytecode = True
from verify_current import AOT, EXTERNAL, JIT, JsonParser, unique_dict


HITS = [64, 8192, 32768]
MODULI = [251, 241, 239]
SIZE = 65536
SEED = 20261229
ITERATIONS = 32
LONG_ITERATIONS = {"hits64": 2048, "hits8192": 128, "hits32768": 32}


def config(directory, manifest):
    data = json.loads((directory / "config.json").read_text("utf-8-sig"), object_pairs_hook=unique_dict)
    single = data.get("single_check") is True
    if single:
        modes = [JIT, "Fast_single_JIT"]
    else:
        modes = [JIT, AOT] if AOT in data["engines"] else [JIT]
    runs = data["runs"]
    if any(type(n) is not int or n < 1 for n in (runs, data["threads"])):
        raise ValueError("进程轮数或线程数无效")
    expected = dict(engines=modes + EXTERNAL, runs=runs, iterations=ITERATIONS, batches=15,
                    mode="bulk", workers=16, min_rows=8192, block_size=SIZE, threads=data["threads"],
                    universe=SIZE, hits=HITS, seed=SEED, moduli_xyz=MODULI, value="id % modulus + 1",
                    permutation="ids = list(range(universe)); random.Random(seed).shuffle(ids)",
                    columns="X=Y=ids[:32768], Z=ids[:hits]+ids[32768:65536-hits], sorted by ID")
    if single:
        expected.update(single_check=True, iterations=LONG_ITERATIONS)
    hashes = data.pop("sha256")
    if json.dumps(data, sort_keys=True) != json.dumps(expected, sort_keys=True):
        raise ValueError("配置或引擎顺序不符")
    keys = {"jit_dll", "jit_library"}
    if AOT in modes:
        keys.add("aot_exe")
    if (not isinstance(hashes, dict) or set(hashes) != keys or
            any(not re.fullmatch("[0-9a-f]{64}", h) for h in hashes.values())):
        raise ValueError("配置产物 SHA256 不完整或格式错误")
    if manifest:
        receipt = json.loads(manifest.read_text("utf-8-sig"), object_pairs_hook=unique_dict)
        rid = receipt["rid"]
        flags = ["-c", "Release", "-f", "net8.0", "-r", rid, "--self-contained", "true",
                 "-p:RuntimeFrameworkVersion=8.0.34", "-p:PublishAot=true", "-p:IlcInstructionSet=avx2"]
        if (AOT not in modes or rid not in ("win-x64", "linux-x64", "osx-x64")
                or receipt["tfm"] != "net8.0"
                or receipt["runtime_version"] != "8.0.34"
                or receipt["variants"]["avx2"] != dict(exe_sha256=hashes["aot_exe"], publish_args=flags)):
            raise ValueError("AVX2 发布回执不符")
    return runs, modes, expected["iterations"]


def inputs(directory):
    ids = list(range(SIZE))
    random.Random(SEED).shuffle(ids)
    half = SIZE // 2
    xy = set(ids[:half])
    reference = ["scenario,universe,a,b,c,hits,checksum"]
    sums = []
    expected = {}
    for hits in HITS:
        name = f"hits{hits}"
        z = set(ids[:hits]) | set(ids[half:SIZE - hits])
        digest = hashlib.sha256(struct.pack("<4i", SIZE, half, half, half))
        columns = []
        for members, modulus in zip((xy, xy, z), MODULI):
            values = {i: i % modulus + 1 for i in sorted(members)}
            columns.append(values)
            for entity, value in values.items():
                digest.update(struct.pack("<ii", entity, value))
        x, y, last = columns
        common = x.keys() & y.keys() & last.keys()
        checksum = sum(x[i] * y[i] + last[i] + i + 1 for i in common)
        expected[name] = len(common), checksum
        reference.append(f"{name},{SIZE},{half},{half},{half},{len(common)},{checksum}")
        sums.append(f"{digest.hexdigest()}  input/{name}.bin")
    for filename, lines in (("SHA256SUMS", sums), ("reference.csv", reference)):
        if (directory / filename).read_text("ascii").splitlines() != lines:
            raise ValueError(f"{filename} 与重建输入不符")
    return expected


def samples(directory, runs, labels, ref, iterations):
    names = list(ref)
    stats = {(name, label): [] for name in names for label in labels}
    with (directory / "samples.csv").open(encoding="utf-8-sig", newline="") as file, \
            (directory / "metrics.csv").open(encoding="utf-8-sig", newline="") as metrics:
        processes = csv.reader(metrics, strict=True)
        if next(processes, None) != "run order scenario engine process_ms cpu_ms peak_bytes".split():
            raise ValueError("metrics.csv 表头错误")
        rows = csv.reader(file, strict=True)
        if next(rows, None) != "run order scenario engine build_ns hits round batch_ns iterations batch_checksum".split():
            raise ValueError("samples.csv 表头错误")
        for run in range(runs):
            for i in range(len(names)):
                name = names[(run + i) % len(names)]
                count = iterations[name] if isinstance(iterations, dict) else iterations
                hits, checksum = ref[name]
                wrapped = (checksum * count + 2**63) % 2**64 - 2**63
                for order in range(len(labels)):
                    label = labels[(order + run) % len(labels)]
                    key = [str(run + 1), str(order + 1), name, label]
                    row = next(processes, [])
                    if len(row) != 7 or row[:4] != key:
                        raise ValueError(f"metrics.csv 进程缺失或顺序错误 {key}")
                    wall, cpu, peak = float(row[4]), float(row[5]), int(row[6])
                    if not (0 < wall < math.inf and 0 <= cpu < math.inf and peak > 0):
                        raise ValueError(f"metrics.csv 指标无效 {key}")
                    times = []
                    for batch in range(15):
                        row = next(rows, [])
                        if len(row) != 10:
                            raise ValueError(f"samples.csv 第 {rows.line_num + 1} 行缺失或列数错误")
                        if not batch:
                            build = int(row[4])
                        elapsed = int(row[7])
                        expected = [run + 1, order + 1, name, label, build, hits, batch, elapsed, count, wrapped]
                        if build <= 0 or elapsed <= 0 or row != list(map(str, expected)):
                            raise ValueError(f"samples.csv 第 {rows.line_num} 行与预期不符")
                        times.append(elapsed / count / 1000)
                    times.sort()
                    stats[name, label].append((build / 1e6, times[7], times[13], wall, cpu, peak))
        if next(processes, None) is not None:
            raise ValueError("metrics.csv 有多余记录")
        if next(rows, None) is not None:
            raise ValueError("samples.csv 有多余记录")
    return stats


def verify(directory, manifest):
    runs, modes, iterations = config(directory, manifest)
    ref = inputs(directory)
    stats = samples(directory, runs, modes + EXTERNAL, ref, iterations)
    with (directory / "summary.csv").open(encoding="utf-8-sig", newline="") as file:
        rows = csv.reader(file, strict=True)
        header = "scenario engine hits build_ms median_us p90_us process_ms cpu_ms peak_bytes runs"
        if next(rows, None) != header.split():
            raise ValueError("summary.csv 表头错误")
        for (name, label), values in stats.items():
            expected = [name, label, ref[name][0], *map(median, zip(*values)), runs]
            if next(rows, None) != list(map(str, expected)):
                raise ValueError(f"summary.csv {name} {label} 不符或缺失")
        if next(rows, None) is not None:
            raise ValueError("summary.csv 有多余记录")

    result = {}
    for name in ref:
        fastest = [min(stats[name, label][i][1] for label in EXTERNAL) for i in range(runs)]
        result[name] = {}
        for mode in modes:
            wins = sum(row[1] < best for row, best in zip(stats[name, mode], fastest))
            result[name][mode] = dict(wins=wins, total=runs)
    return dict(ok=True, runs=runs, avx2_manifest_verified=bool(manifest), scenarios=result)


if __name__ == "__main__":
    parser = JsonParser(description=__doc__)
    parser.add_argument("directory", type=Path)
    parser.add_argument("--publish-manifest", type=Path)
    args = parser.parse_args()
    try:
        print(json.dumps(verify(args.directory, args.publish_manifest), allow_nan=False))
    except (ValueError, TypeError, KeyError, IndexError, OverflowError, OSError, csv.Error) as error:
        print(json.dumps(dict(ok=False, error=str(error))))
        raise SystemExit(1)
