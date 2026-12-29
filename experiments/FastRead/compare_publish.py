"""按本机平台发布并轮换运行自包含 JIT 和 Native AOT 版本。"""

import argparse
import csv
import hashlib
import json
from pathlib import Path
import platform
from statistics import median
import subprocess
import sys
import tempfile
from time import perf_counter_ns

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parents[1]))
import compare


def host_rid():
    system = {"win32": "win", "linux": "linux", "darwin": "osx"}.get(sys.platform)
    arch = {"x86_64": "x64", "amd64": "x64", "x64": "x64",
            "aarch64": "arm64", "arm64": "arm64"}.get(platform.machine().lower())
    if not system or not arch:
        raise SystemExit(f"不支持本机平台：{sys.platform} {platform.machine()}")
    return f"{system}-{arch}"


RID = host_rid()
TFM = "net8.0"
RUNTIME = "8.0.34"


def publish_args(variant):
    flags = ["-c", "Release", "-f", TFM, "-r", RID, "--self-contained", "true",
             f"-p:RuntimeFrameworkVersion={RUNTIME}"]
    if variant != "jit":
        flags.append("-p:PublishAot=true")
    if variant in ("avx2", "native"):
        flags.append(f"-p:IlcInstructionSet={variant}")
    return flags


def publish(variant, folder):
    # 各指令集隔离编译中间产物，防止增量发布复用另一种指令集的本机代码。
    command = ["dotnet", "publish", HERE / "FastRead.csproj", *publish_args(variant), "-o", folder,
               f"-p:IntermediateOutputPath=obj/publish-compare/{RID}/{variant}/",
               f"-p:OutputPath=bin/build-compare/{RID}/{variant}/"]
    subprocess.run(command, check=True)
    size = sum(p.stat().st_size for p in folder.rglob("*")
               if p.is_file() and p.suffix.lower() not in (".pdb", ".dbg")
               and not any(part.lower().endswith(".dsym") for part in p.relative_to(folder).parts))
    return folder / ("FastRead.exe" if RID.startswith("win-") else "FastRead"), size


def main(args):
    scenarios = ["small", "random"]
    variants = ["jit", "aot"]
    if args.local_isa:
        if RID.endswith("-x64"):
            variants.append("avx2")
        variants.append("native")
    with (args.input / "reference.csv").open(encoding="utf-8-sig", newline="") as file:
        expected = {row["scenario"]: (int(row["hits"]), int(row["checksum"]))
                    for row in csv.DictReader(file)}
    for name in scenarios:
        if name not in expected or not (args.input / f"{name}.bin").is_file():
            raise ValueError(f"输入缺少 {name} 数据或参考值")
    args.out.mkdir(parents=True, exist_ok=False)
    (HERE / "bin").mkdir(exist_ok=True)
    publish_dir = Path(tempfile.mkdtemp(prefix="publish-compare-", dir=HERE / "bin"))
    print(f"本次发布目录：{publish_dir}", flush=True)
    builds = {variant: publish(variant, publish_dir / variant) for variant in variants}
    manifest = {"rid": RID, "tfm": TFM, "runtime_version": RUNTIME,
                "sdk_version": subprocess.check_output(["dotnet", "--version"], encoding="utf-8").strip(),
                "variants": {variant: {"exe_sha256": hashlib.sha256(exe.read_bytes()).hexdigest(),
                                       "publish_args": publish_args(variant)}
                             for variant, (exe, _) in builds.items()}}
    (args.out / "publish-manifest.json").write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")
    stats = {(name, variant): [] for name in scenarios for variant in variants}
    with (args.out / "samples.csv").open("x", encoding="utf-8", newline="") as file:
        writer = csv.writer(file)
        writer.writerow(["run", "order", "scenario", "variant", "process_ns", "engine", "build_ns",
                         "hits", "round", "batch_ns", "iterations", "batch_checksum"])
        for run in range(args.runs):
            for i in range(len(scenarios)):
                name = scenarios[(i + run) % len(scenarios)]
                iterations = compare.ITERATIONS[name]
                for order in range(len(variants)):
                    variant = variants[(order + run) % len(variants)]
                    command = [builds[variant][0], args.input / f"{name}.bin", str(iterations),
                               "bulk", "16", "8192"]
                    start = perf_counter_ns()
                    result = subprocess.run(command, check=True, stdout=subprocess.PIPE)
                    elapsed = perf_counter_ns() - start
                    samples = compare.validate(result.stdout.decode("utf-8"), "Fast_bulk", expected[name],
                                               iterations, f"{name} {variant} run={run + 1}")
                    writer.writerows((run + 1, order + 1, name, variant, elapsed, "Fast_bulk", *sample)
                                     for sample in samples)
                    query = median(sample[3] / iterations for sample in samples)
                    stats[name, variant].append((elapsed, samples[0][0], query))
    with (args.out / "summary.csv").open("x", encoding="utf-8", newline="") as file:
        writer = csv.writer(file)
        writer.writerow(["scenario", "variant", "runs", "process_ms", "build_ms", "median_us", "publish_bytes"])
        for (name, variant), values in stats.items():
            elapsed, build, query = map(median, zip(*values))
            writer.writerow([name, variant, args.runs, elapsed / 1e6, build / 1e6, query / 1e3, builds[variant][1]])


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("input", type=Path, help="包含 reference.csv、small.bin 和 random.bin 的目录")
    parser.add_argument("--out", type=Path, required=True, help="新的结果目录")
    parser.add_argument("--runs", type=compare.positive, default=5)
    parser.add_argument("--local-isa", action="store_true", help="追加 native，x64 还会运行 avx2，需本机支持")
    main(parser.parse_args())
