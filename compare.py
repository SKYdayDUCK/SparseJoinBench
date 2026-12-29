"""串行运行各框架，按进程统计同一批输入的构建与查询耗时。"""

import argparse
import csv
import hashlib
import os
from pathlib import Path
import shutil
from statistics import median
import subprocess


DLL = Path(__file__).resolve().parent / "bin/Release/net8.0/SparseJoinBench.dll"
SCENARIOS = ["random", "sorted", "small"]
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


def validate(output, engine, expected, context):
    lines = output.splitlines()
    if len(lines) != 15:
        raise ValueError(f"{context} 应有 15 行，实际 {len(lines)} 行")
    samples = []
    for index, line in enumerate(lines):
        try:
            name, *fields = line.split(",")
            build, hits, round_id, query, checksum = map(int, fields)
        except ValueError as error:
            raise ValueError(f"{context} 第 {index + 1} 行格式错误") from error
        if name != engine or round_id != index or (hits, checksum) != expected:
            raise ValueError(f"{context} 第 {index + 1} 行与预期 {engine},{index},{expected} 不符，收到 {line}")
        if build <= 0 or query <= 0 or (samples and build != samples[0][0]):
            raise ValueError(f"{context} 第 {index + 1} 行耗时无效或构建耗时不一致")
        samples.append((build, hits, round_id, query, checksum))
    return samples


def compare(args):
    expected = generate(args.out)
    rust_env = dict(os.environ, RAYON_NUM_THREADS=str(args.threads))
    engines = [
        (BASELINE, ["dotnet", DLL, "--run"], [], None),
        ("EnTT", [args.entt], [], None),
        ("SpecsJoin", [args.specs], ["join"], rust_env),
        ("SpecsParJoin", [args.specs], ["par_join"], rust_env),
    ]
    if args.shipyard:
        engines.append(("Shipyard", [args.shipyard], [], rust_env))

    stats = {(name, engine): [] for name in SCENARIOS for engine, *_ in engines}
    with (args.out / "samples.csv").open("w", encoding="utf-8", newline="") as file:
        writer = csv.writer(file)
        writer.writerow(["run", "order", "scenario", "engine", "build_ns", "hits", "round", "query_ns", "checksum"])
        for run in range(args.runs):
            for s in range(len(SCENARIOS)):
                name = SCENARIOS[(s + run) % len(SCENARIOS)]
                fixture = args.out / "input" / f"{name}.bin"
                for order in range(len(engines)):
                    engine, prefix, suffix, env = engines[(order + run) % len(engines)]
                    context = f"run={run + 1} {name} {engine}"
                    print(context, flush=True)
                    result = subprocess.run([*prefix, fixture, *suffix], env=env, check=True,
                                            stdout=subprocess.PIPE, text=True, encoding="utf-8")
                    samples = validate(result.stdout, engine, expected[name], context)
                    writer.writerows((run + 1, order + 1, name, engine, *sample) for sample in samples)
                    # 每个进程贡献一次构建时间、中位数和最近秩 P90（第 14 个）。
                    times = sorted(sample[3] for sample in samples)
                    stats[name, engine].append((samples[0][0], times[7], times[13]))

    with (args.out / "summary.csv").open("w", encoding="utf-8", newline="") as file:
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
    parser.add_argument("--specs", required=True)
    parser.add_argument("--shipyard")
    parser.add_argument("--out", type=Path, default=Path(".bench"))
    parser.add_argument("--runs", type=positive, default=5)
    parser.add_argument("--threads", type=positive, default=16)
    options = parser.parse_args()
    try:
        compare(options)
    except (ValueError, OSError, subprocess.CalledProcessError) as error:
        parser.exit(1, f"基准中止：{error}\n")
