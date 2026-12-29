"""固定实体总数与各列大小，只改变三列交集，轮换横评各框架。"""

import argparse
import csv
import hashlib
import json
import math
from pathlib import Path
import random
from statistics import median
import struct
import subprocess
import tempfile

from current_compare import HERE, ROOT, commands, compare, compare_publish
import process_metrics

SIZE = 65536
HALF = SIZE // 2
SEED = 20261229
HITS = (64, 8192, 32768)
ITERATIONS = 32
SINGLE_ITERATIONS = {"hits64": 2048, "hits8192": 128, "hits32768": 32}
MODULI = (251, 241, 239)


def generate(out):
    ids = list(range(SIZE))
    random.Random(SEED).shuffle(ids)
    xy = sorted(ids[:HALF])
    expected = {}
    directory = out / "input"
    directory.mkdir()
    with (out / "reference.csv").open("x", encoding="ascii", newline="") as ref, \
            (out / "SHA256SUMS").open("x", encoding="ascii", newline="") as manifest:
        writer = csv.writer(ref, lineterminator="\n")
        writer.writerow(["scenario", "universe", "a", "b", "c", "hits", "checksum"])
        for hits in HITS:
            name = f"hits{hits}"
            z = sorted(ids[:hits] + ids[HALF:SIZE - hits])
            fixture = directory / f"{name}.bin"
            with fixture.open("xb") as file:
                file.write(struct.pack("<4i", SIZE, HALF, HALF, HALF))
                for column, modulus in zip((xy, xy, z), MODULI):
                    for entity in column:
                        file.write(struct.pack("<2i", entity, entity % modulus + 1))
            # 逻辑排列的前 hits 个位置恰为交集，参考结果独立于排序和二进制读取。
            checksum = 0
            for entity in ids[:hits]:
                x, y, value_z = (entity % modulus + 1 for modulus in MODULI)
                checksum += x * y + value_z + entity + 1
            expected[name] = hits, checksum
            writer.writerow([name, SIZE, HALF, HALF, HALF, hits, checksum])
            manifest.write(f"{hashlib.sha256(fixture.read_bytes()).hexdigest()}  input/{fixture.name}\n")
    return expected


def measure(args, external, out):
    hashes = {"jit_dll": hashlib.sha256(args.jit_dll.read_bytes()).hexdigest(),
              "jit_library": hashlib.sha256(args.jit_dll.with_name("SparseJoin.dll").read_bytes()).hexdigest()}
    if args.aot_exe:
        if not compare_publish.RID.endswith("-x64"):
            raise ValueError("--aot-exe 仅接受本机 x64 的 AVX2 产物")
        manifest = json.loads(args.publish_manifest.read_text(encoding="utf-8-sig"))
        hashes["aot_exe"] = hashlib.sha256(args.aot_exe.read_bytes()).hexdigest()
        variants = manifest.get("variants") if isinstance(manifest, dict) else None
        if (not isinstance(variants, dict) or manifest.get("rid") != compare_publish.RID
                or manifest.get("tfm") != compare_publish.TFM
                or manifest.get("runtime_version") != compare_publish.RUNTIME
                or variants.get("avx2") != {"exe_sha256": hashes["aot_exe"],
                                            "publish_args": compare_publish.publish_args("avx2")}):
            raise ValueError("发布回执中的 AVX2 参数或 SHA256 与指定产物不符")
    engines = commands(args, external)
    labels = list(engines)
    if args.single_check:
        engines["Fast_single_JIT"] = ("Fast_single", ["dotnet", args.jit_dll], ["single", "16", "8192"], None)
        labels.insert(1, "Fast_single_JIT")
    expected = generate(out)
    scenarios = list(expected)
    stats = {(name, label): [] for name in scenarios for label in labels}
    with (out / "samples.csv").open("x", encoding="utf-8", newline="") as raw, \
            (out / "metrics.csv").open("x", encoding="utf-8", newline="") as metrics:
        samples_writer = csv.writer(raw)
        metrics_writer = csv.writer(metrics)
        keys = ["run", "order", "scenario", "engine"]
        samples_writer.writerow(keys + ["build_ns", "hits", "round", "batch_ns", "iterations", "batch_checksum"])
        metrics_writer.writerow(keys + ["process_ms", "cpu_ms", "peak_bytes"])
        for run in range(args.runs):
            for i in range(len(scenarios)):
                name = scenarios[(i + run) % len(scenarios)]
                iterations = SINGLE_ITERATIONS[name] if args.single_check else ITERATIONS
                fixture = out / "input" / f"{name}.bin"
                for order in range(len(labels)):
                    label = labels[(order + run) % len(labels)]
                    engine, prefix, suffix, env = engines[label]
                    context = f"run={run + 1} {name} {label}"
                    print(context, flush=True)
                    command = [*prefix, fixture, str(iterations), *suffix]
                    output, wall, cpu, peak = process_metrics.run(command, env)
                    samples = compare.validate(output, engine, expected[name], iterations, context)
                    if not (0 < wall < math.inf and 0 <= cpu < math.inf and peak > 0):
                        raise ValueError(f"{context} 进程指标无效")
                    key = run + 1, order + 1, name, label
                    samples_writer.writerows((*key, *sample) for sample in samples)
                    metrics_writer.writerow([*key, wall, cpu, peak])
                    times = sorted(sample[3] / iterations / 1e3 for sample in samples)
                    stats[name, label].append((samples[0][0] / 1e6, times[7], times[13], wall, cpu, peak))

    with (out / "summary.csv").open("x", encoding="utf-8", newline="") as file:
        writer = csv.writer(file)
        writer.writerow(["scenario", "engine", "hits", "build_ms", "median_us", "p90_us",
                         "process_ms", "cpu_ms", "peak_bytes", "runs"])
        for (name, label), rows in stats.items():
            writer.writerow([name, label, expected[name][0], *map(median, zip(*rows)), args.runs])

    config = {"engines": labels, "runs": args.runs, "iterations": ITERATIONS, "batches": 15,
              "mode": "bulk", "workers": 16, "min_rows": 8192, "block_size": SIZE,
              "threads": external.threads, "sha256": hashes, "universe": SIZE, "hits": HITS,
              "seed": SEED, "permutation": "ids = list(range(universe)); random.Random(seed).shuffle(ids)",
              "columns": "X=Y=ids[:32768], Z=ids[:hits]+ids[32768:65536-hits], sorted by ID",
              "value": "id % modulus + 1", "moduli_xyz": MODULI}
    if args.single_check:
        config.update(single_check=True, iterations=SINGLE_ITERATIONS)
    (out / "config.json").write_text(json.dumps(config, indent=2) + "\n", encoding="utf-8")
    for name in scenarios:
        (out / "input" / f"{name}.bin").unlink()
    (out / "input").rmdir()


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--external-args", type=Path, required=True, help="原横评外部实现的参数列表 JSON")
    parser.add_argument("--jit-dll", type=Path, default=HERE / "bin/Release/net8.0/FastRead.dll")
    parser.add_argument("--single-check", action="store_true", help="增加同一 JIT 产物的 single 对照，按命中数调整批量")
    parser.add_argument("--aot-exe", type=Path, help="本轮发布的 AVX2 版本 FastRead 可执行文件")
    parser.add_argument("--publish-manifest", type=Path, help="同次发布的 publish-manifest.json")
    parser.add_argument("--runs", type=compare.positive, default=5)
    parser.add_argument("--out", type=Path, default=ROOT / "results/selectivity")
    options = parser.parse_args()
    if options.single_check and (options.aot_exe or options.publish_manifest):
        parser.error("--single-check 不能与 AOT 产物或发布回执一起使用")
    if bool(options.aot_exe) != bool(options.publish_manifest):
        parser.error("--aot-exe 和 --publish-manifest 必须同时指定或同时省略")
    paths = argparse.ArgumentParser(description="外部实现的参数")
    for key in ("entt", "flecs", "rust", "entitas", "entityx", "ark", "frent", "goke"):
        paths.add_argument(f"--{key}", required=True)
    paths.add_argument("--node", default="node")
    paths.add_argument("--threads", type=compare.positive, default=16)
    try:
        argv = json.loads(options.external_args.read_text(encoding="utf-8-sig"))
        if not isinstance(argv, list) or not all(isinstance(arg, str) for arg in argv):
            raise ValueError("--external-args 必须是 JSON 字符串数组")
        external = paths.parse_args(argv)
        out = options.out
        if out.exists() or out.is_symlink():
            raise ValueError(f"输出路径已存在，拒绝复用：{out}")
        out.parent.mkdir(parents=True, exist_ok=True)
        with tempfile.TemporaryDirectory(dir=out.parent, prefix=f".{out.name}-") as staging:
            pending = Path(staging)
            measure(options, external, pending)
            pending.rename(out)
    except (ValueError, OSError, csv.Error, subprocess.CalledProcessError) as error:
        parser.exit(1, f"选择率横评中止：{error}\n")
