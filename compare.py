"""串行运行各框架，按进程统计同一批输入的构建与查询耗时。"""

import argparse
import csv
import hashlib
import os
from pathlib import Path
import shutil
from statistics import median
import struct
import subprocess
import tempfile


ROOT = Path(__file__).resolve().parent
DLL = ROOT / "bin/Release/net8.0/SparseJoinBench.dll"
ITERATIONS = {"small": 128, "sparse": 16, "random": 1, "sorted": 1}
SCENARIOS = list(ITERATIONS)
BASELINE = "SparseJoinBench"


def positive(value):
    number = int(value)
    if number < 1:
        raise argparse.ArgumentTypeError("必须为正整数")
    return number


def generate(out):
    directory = out / "input"
    directory.mkdir(parents=True, exist_ok=True)
    subprocess.run(["dotnet", DLL, "--generate", directory], check=True)
    reference = directory / "reference.csv"
    with reference.open(encoding="utf-8-sig", newline="") as file:
        reader = csv.DictReader(file)
        if reader.fieldnames != ["scenario", "universe", "a", "b", "c", "hits", "checksum"]:
            raise ValueError("reference.csv 表头不符")
        rows = list(reader)
    if sorted(row["scenario"] for row in rows) != sorted(SCENARIOS):
        raise ValueError("reference.csv 场景缺失、重复或未知")
    expected = {row["scenario"]: (int(row["hits"]), int(row["checksum"])) for row in rows}
    shutil.copyfile(reference, out / "reference.csv")
    with (out / "SHA256SUMS").open("w", encoding="ascii", newline="\n") as manifest:
        for name in SCENARIOS:
            fixture = directory / f"{name}.bin"
            digest = hashlib.sha256()
            with fixture.open("rb") as file:
                for chunk in iter(lambda: file.read(1024 * 1024), b""):
                    digest.update(chunk)
            manifest.write(f"{digest.hexdigest()}  input/{fixture.name}\n")
    return expected


def validate(output, engine, expected, iterations, context, *, check_only=False):
    expected_hits, checksum = expected
    batch_checksum = (checksum * iterations + (1 << 63)) % (1 << 64) - (1 << 63)
    lines = output.splitlines()
    if len(lines) != 15:
        raise ValueError(f"{context} 应有 15 行，实际 {len(lines)} 行")
    samples = []
    minimum_ns = 0 if check_only else 1
    for index, line in enumerate(lines):
        try:
            name, *fields = line.split(",")
            build, hits, round_id, batch, count, actual = map(int, fields)
        except ValueError as error:
            raise ValueError(f"{context} 第 {index + 1} 行格式错误") from error
        if (name, hits, round_id, count, actual) != (engine, expected_hits, index, iterations, batch_checksum):
            raise ValueError(f"{context} 第 {index + 1} 行预期命中 {expected_hits}，轮次 {index}，"
                             f"批量 {iterations}，校验和 {batch_checksum}，收到 {line}")
        if build < minimum_ns or batch < minimum_ns or (samples and build != samples[0][0]):
            raise ValueError(f"{context} 第 {index + 1} 行耗时无效或构建耗时不一致")
        samples.append((build, hits, round_id, batch, count, actual))
    return samples


def engine_commands(args):
    rust_env = dict(os.environ, RAYON_NUM_THREADS=str(args.threads))
    return [
        (BASELINE, ["dotnet", DLL, "--run"], [], None),
        ("Bevy", [args.rust], ["bevy"], rust_env),
        ("EnTT", [args.entt], [], None),
        ("Flecs", [args.flecs], [], None),
        ("Entitas", ["dotnet", args.entitas], [], None),
        ("Specs", [args.rust], ["specs"], rust_env),
        ("EntityX", [args.entityx], [], None),
        ("Ark", [args.ark], [], None),
        ("Ritmo", [args.node, ROOT / "baselines/ritmo/main.mjs"], [], None),
        ("Frent", ["dotnet", args.frent], [], None),
        ("Goke", [args.goke], [], None),
    ]


def run_engine(command, fixture, iterations, expected, label, *, check_only=False):
    engine, prefix, suffix, env = command
    context = f"{label} {fixture.stem} {engine}"
    print(context, flush=True)
    result = subprocess.run([*prefix, fixture, str(iterations), *suffix], env=env, check=True,
                            stdout=subprocess.PIPE, text=True, encoding="utf-8")
    return validate(result.stdout, engine, expected, iterations, context, check_only=check_only)


def check_only(engines):
    # ID 0、7、16 分别贡献 -5,599,999,997、-3、-25，首项乘积超出 int32。
    mixed = ([(16, 6), (4, 27), (0, -70000), (7, 0)],
             [(7, -5), (0, 80000), (9, 13), (16, -7), (4, 8)],
             [(9, 11), (5, 32), (16, 0), (7, -11), (0, 2)])
    disjoint = ([(3, -2), (1, 0)], [(1, 8), (2, 4)], [(2, -6), (3, 9)])
    with tempfile.TemporaryDirectory() as staging:
        for name, columns, expected in (("mixed", mixed, (3, -5600000025)), ("disjoint", disjoint, (0, 0))):
            fixture = Path(staging) / f"{name}.bin"
            with fixture.open("wb") as file:
                file.write(struct.pack("<4i", 17, *map(len, columns)))
                for column in columns:
                    for entry in column:
                        file.write(struct.pack("<2i", *entry))
            for command in engines:
                run_engine(command, fixture, 128, expected, "check", check_only=True)


def compare(args, out, engines):
    expected = generate(out)
    stats = {(name, engine): [] for name in SCENARIOS for engine, *_ in engines}
    with (out / "samples.csv").open("w", encoding="utf-8", newline="") as file:
        writer = csv.writer(file)
        writer.writerow(["run", "order", "scenario", "engine", "build_ns", "hits", "round",
                         "batch_ns", "iterations", "batch_checksum"])
        for run in range(args.runs):
            for s in range(len(SCENARIOS)):
                name = SCENARIOS[(s + run) % len(SCENARIOS)]
                fixture = out / "input" / f"{name}.bin"
                iterations = ITERATIONS[name]
                for order in range(len(engines)):
                    command = engines[(order + run) % len(engines)]
                    engine = command[0]
                    samples = run_engine(command, fixture, iterations, expected[name], f"run={run + 1}")
                    writer.writerows((run + 1, order + 1, name, engine, *sample) for sample in samples)
                    # 每个进程贡献一次构建时间、中位数和最近秩 P90（第 14 个）。
                    times = sorted(sample[3] / iterations for sample in samples)
                    stats[name, engine].append((samples[0][0], times[7], times[13]))

    with (out / "summary.csv").open("w", encoding="utf-8", newline="") as file:
        writer = csv.writer(file)
        writer.writerow(["scenario", "engine", "hits", "build_ms", "median_us", "p90_us", "ratio", "runs"])
        for name in SCENARIOS:
            baseline = median(row[1] for row in stats[name, BASELINE])
            for engine, *_ in engines:
                build, query, p90 = map(median, zip(*stats[name, engine]))
                writer.writerow([name, engine, expected[name][0], build / 1e6, query / 1e3,
                                 p90 / 1e3, query / baseline, args.runs])


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--entt", required=True)
    parser.add_argument("--flecs", required=True)
    parser.add_argument("--rust", required=True)
    parser.add_argument("--entitas", required=True)
    parser.add_argument("--entityx", required=True)
    parser.add_argument("--ark", required=True)
    parser.add_argument("--frent", required=True)
    parser.add_argument("--goke", required=True)
    parser.add_argument("--node", default="node")
    parser.add_argument("--check-only", action="store_true", help="只用临时样例检查所有引擎，不写入结果目录")
    parser.add_argument("--out", type=Path, default=Path(".bench/comparison"))
    parser.add_argument("--runs", type=positive, default=5)
    parser.add_argument("--threads", type=positive, default=16)
    options = parser.parse_args()
    try:
        engines = engine_commands(options)
        if options.check_only:
            check_only(engines)
            parser.exit()
        out = options.out
        if out.exists() or out.is_symlink():
            raise ValueError(f"输出路径已存在，拒绝复用：{out}")
        out.parent.mkdir(parents=True, exist_ok=True)
        with tempfile.TemporaryDirectory(dir=out.parent, prefix=f".{out.name}-") as staging:
            pending = Path(staging)
            compare(options, pending, engines)
            pending.rename(out)
    except (ValueError, OSError, csv.Error, subprocess.CalledProcessError) as error:
        parser.exit(1, f"基准中止：{error}\n")
