"""在同一组固定输入上轮换运行当前 FastRead 和原横评的十个外部实现。"""

import argparse
import csv
import hashlib
import json
from pathlib import Path
from statistics import median
import subprocess
import sys
import tempfile

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[1]
sys.path.insert(0, str(ROOT))
import compare
import compare_publish


def commands(args, external):
    # 两个产物的输出协议相同，只有结果表中的标识不同。
    suffix = ["bulk", "16", "8192"]
    engines = {"Fast_bulk_JIT": ("Fast_bulk", ["dotnet", args.jit_dll], suffix, None)}
    if args.aot_exe:
        engines["Fast_bulk_AOT_AVX2"] = ("Fast_bulk", [args.aot_exe.resolve()], suffix, None)
    for command in compare.engine_commands(external)[1:]:
        engines[command[0]] = command
    return engines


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
    expected = compare.generate(out)
    for filename in ("SHA256SUMS", "reference.csv"):
        official = ROOT / "results/frameworks" / filename
        if (out / filename).read_text(encoding="utf-8-sig") != official.read_text(encoding="utf-8-sig"):
            raise ValueError(f"输入与原横评的 {filename} 不一致")

    # 沿用原横评的轮换顺序与统计口径，单独记录版本标识，保留原始校验协议。
    scenarios = compare.SCENARIOS
    stats = {(name, label): [] for name in scenarios for label in labels}
    with (out / "samples.csv").open("x", encoding="utf-8", newline="") as file:
        writer = csv.writer(file)
        writer.writerow(["run", "order", "scenario", "engine", "build_ns", "hits", "round",
                         "batch_ns", "iterations", "batch_checksum"])
        for run in range(args.runs):
            for i in range(len(scenarios)):
                name = scenarios[(i + run) % len(scenarios)]
                fixture = out / "input" / f"{name}.bin"
                iterations = compare.ITERATIONS[name]
                for order in range(len(labels)):
                    label = labels[(order + run) % len(labels)]
                    samples = compare.run_engine(engines[label], fixture, iterations, expected[name],
                                                 f"run={run + 1} {label}")
                    writer.writerows((run + 1, order + 1, name, label, *sample) for sample in samples)
                    times = sorted(sample[3] / iterations for sample in samples)
                    stats[name, label].append((samples[0][0], times[7], times[13]))

    with (out / "summary.csv").open("x", encoding="utf-8", newline="") as file:
        writer = csv.writer(file)
        writer.writerow(["scenario", "engine", "hits", "build_ms", "median_us", "p90_us", "ratio", "runs"])
        for name in scenarios:
            baseline = median(row[1] for row in stats[name, "Fast_bulk_JIT"])
            for label in labels:
                build, query, p90 = map(median, zip(*stats[name, label]))
                writer.writerow([name, label, expected[name][0], build / 1e6, query / 1e3,
                                 p90 / 1e3, query / baseline, args.runs])
    config = {"engines": labels, "baseline": "Fast_bulk_JIT", "runs": args.runs,
              "iterations": compare.ITERATIONS, "mode": "bulk", "workers": 16,
              "min_rows": 8192, "block_size": 65536, "threads": external.threads, "sha256": hashes}
    (out / "config.json").write_text(json.dumps(config, indent=2) + "\n", encoding="utf-8")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--external-args", type=Path, required=True, help="原横评外部实现的参数列表 JSON")
    parser.add_argument("--jit-dll", type=Path, default=HERE / "bin/Release/net8.0/FastRead.dll")
    parser.add_argument("--aot-exe", type=Path, help="本轮发布的 AVX2 版本 FastRead 可执行文件")
    parser.add_argument("--publish-manifest", type=Path, help="同次发布的 publish-manifest.json")
    parser.add_argument("--runs", type=compare.positive, default=5)
    parser.add_argument("--out", type=Path, default=ROOT / "results/current-compare")
    options = parser.parse_args()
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
        parser.exit(1, f"当前版本横评中止：{error}\n")
