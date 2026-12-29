"""对照同一发布参数下的两个通用 Native AOT 产物，交替运行八对。"""

import argparse
import csv
import hashlib
import json
import math
from pathlib import Path
from statistics import median
import tempfile

import compare_publish
import process_metrics
from compare_publish import compare
from verify_current import OFFICIAL, unique_dict


PAIRS = 8
SCENARIOS = ("small", "random")
SIDES = ("baseline", "candidate")
METRICS = ("process_ms", "cpu_ms", "peak_bytes", "build_ms", "median_us", "p90_us")
SUFFIX = ["bulk", "16", "8192"]


def receipt(exe, manifest):
    raw = manifest.read_bytes()
    data = json.loads(raw.decode("utf-8-sig"), object_pairs_hook=unique_dict)
    sdk = data["sdk_version"]
    digest = hashlib.sha256(exe.read_bytes()).hexdigest()
    flags = compare_publish.publish_args("aot")
    if (not isinstance(sdk, str) or not sdk.strip() or data["rid"] != compare_publish.RID
            or data["tfm"] != compare_publish.TFM or data["runtime_version"] != compare_publish.RUNTIME
            or data["variants"]["aot"] != {"exe_sha256": digest, "publish_args": flags}):
        raise ValueError(f"{exe} 与通用 AOT 发布回执或本机发布参数不符")
    settings = {key: data[key] for key in ("rid", "tfm", "runtime_version", "sdk_version")}
    settings["publish_args"] = flags
    return settings, {"exe_sha256": digest, "manifest_sha256": hashlib.sha256(raw).hexdigest()}


def inputs(directory):
    # 此实验只需要两份二进制，直接以仓库原横评的摘要和独立参考表为准。
    checks = (OFFICIAL / "SHA256SUMS").read_text(encoding="ascii").splitlines()
    with (OFFICIAL / "reference.csv").open(encoding="utf-8-sig", newline="") as file:
        refs = {r["scenario"]: (int(r["hits"]), int(r["checksum"])) for r in csv.DictReader(file)}
    result = {}
    for name in SCENARIOS:
        path = directory / f"{name}.bin"
        digest = hashlib.sha256()
        with path.open("rb") as file:
            for chunk in iter(lambda: file.read(1048576), b""):
                digest.update(chunk)
        if f"{digest.hexdigest()}  input/{path.name}" not in checks:
            raise ValueError(f"{path} 与原横评 SHA256 不符")
        hits, checksum = refs[name]
        result[name] = dict(sha256=digest.hexdigest(), hits=hits, checksum=checksum,
                            iterations=compare.ITERATIONS[name])
    return result


def measure(args, out):
    executables = {"baseline": args.baseline.resolve(), "candidate": args.candidate.resolve()}
    settings, old = receipt(executables["baseline"], args.baseline_manifest)
    other, new = receipt(executables["candidate"], args.candidate_manifest)
    if settings != other:
        raise ValueError("两端发布参数或版本不一致")
    if old["exe_sha256"] == new["exe_sha256"]:
        raise ValueError("两端可执行文件相同")
    fixtures = inputs(args.input)
    config = dict(pairs=PAIRS, order=["AB", "BA"] * (PAIRS // 2), variant="aot", suffix=SUFFIX,
                  inputs=fixtures, publish=settings, baseline=old, candidate=new)
    (out / "config.json").write_text(json.dumps(config, indent=2) + "\n", encoding="utf-8")
    values = {}
    with (out / "samples.csv").open("x", encoding="utf-8", newline="") as samples, \
            (out / "metrics.csv").open("x", encoding="utf-8", newline="") as metrics:
        raw, processes = csv.writer(samples), csv.writer(metrics)
        keys = ["pair", "order", "scenario", "side"]
        raw.writerow(keys + ["engine", "build_ns", "hits", "round", "batch_ns", "iterations", "batch_checksum"])
        processes.writerow([*keys, *METRICS])
        for pair in range(1, PAIRS + 1):
            for name in SCENARIOS if (pair - 1) % 4 < 2 else reversed(SCENARIOS):
                fixture = fixtures[name]
                expected = fixture["hits"], fixture["checksum"]
                count = fixture["iterations"]
                for order, side in enumerate(SIDES if pair % 2 else reversed(SIDES), 1):
                    key = pair, order, name, side
                    print(*key, flush=True)
                    command = [executables[side], args.input / f"{name}.bin", str(count), *SUFFIX]
                    stdout, wall, cpu, peak = process_metrics.run(command, None)
                    rows = compare.validate(stdout, "Fast_bulk", expected, count, str(key))
                    if not (0 < wall < math.inf and 0 <= cpu < math.inf and peak > 0):
                        raise ValueError(f"{key} 进程指标无效")
                    raw.writerows((*key, "Fast_bulk", *row) for row in rows)
                    times = sorted(row[3] / count / 1000 for row in rows)
                    stats = wall, cpu, peak, rows[0][0] / 1e6, times[7], times[13]
                    processes.writerow([*key, *stats])
                    values[name, pair, side] = stats

    with (out / "summary.csv").open("x", encoding="utf-8", newline="") as file:
        writer = csv.writer(file)
        writer.writerow(["scenario", "metric", "pairs", "baseline_median", "candidate_median",
                         "paired_median_ratio", "candidate_wins", "baseline_wins", "ties", "unresolved"])
        for name in SCENARIOS:
            for index, metric in enumerate(METRICS):
                pairs = [(values[name, p, "baseline"][index], values[name, p, "candidate"][index])
                         for p in range(1, PAIRS + 1)]
                old_values, new_values = zip(*pairs)
                valid = [(a, b) for a, b in pairs if a > 0 and b > 0]
                ratio = median(b / a for a, b in valid) if valid else ""
                writer.writerow([name, metric, PAIRS, median(old_values), median(new_values), ratio,
                                 sum(b < a for a, b in valid), sum(a < b for a, b in valid),
                                 sum(a == b for a, b in valid), PAIRS - len(valid)])


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    for option in ("input", "baseline", "candidate", "baseline-manifest", "candidate-manifest", "out"):
        parser.add_argument("--" + option, required=True, type=Path)
    args = parser.parse_args()
    if args.out.exists() or args.out.is_symlink():
        parser.error("输出目录必须尚未存在")
    args.out.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=args.out.parent) as staging:
        pending = Path(staging)
        measure(args, pending)
        pending.rename(args.out)


if __name__ == "__main__":
    main()
