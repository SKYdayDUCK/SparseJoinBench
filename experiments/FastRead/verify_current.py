"""只读核验 current_compare.py 的完整结果目录，Python 3.9+，不启动被测程序。

python experiments/FastRead/verify_current.py results/current-compare [--publish-manifest PATH] [--input DIR]
公开克隆缺少全部二进制输入时仍核验清单、参考表和计时记录，input_binaries_verified 为 false。
本地 input 中出现 .bin 或指定外部输入目录时，各自必须通过四组摘要核验。
标准输出为单个 JSON 对象，核验失败退出码非零。用仓库 results/frameworks 锚定输入与参考表。
sha256 缺失的旧配置仅能核验数据，不能绑定产物。按回执 RID 异机核验 AVX2 可执行文件，
不含框架依赖式 JIT 的两个 DLL。样本没有独立签名，无法识别仍满足所有约束的协调篡改。
单进程以 15 批的每次查询耗时中位数计，P90 用第 14 个顺序统计量。跨进程四分位
采用 inclusive 线性插值。胜场按相同 run 比较，严格快于当轮全部外部实现才计胜。
"""

import argparse
import csv
import hashlib
import json
import re
from pathlib import Path
from statistics import median, quantiles


OFFICIAL = Path(__file__).resolve().parents[2] / "results/frameworks"
ITERATIONS = {"small": 128, "sparse": 16, "random": 1, "sorted": 1}
EXTERNAL = ["Bevy", "EnTT", "Flecs", "Entitas", "Specs", "EntityX", "Ark", "Ritmo", "Frent", "Goke"]
JIT, AOT = "Fast_bulk_JIT", "Fast_bulk_AOT_AVX2"


def unique_dict(pairs):
    data = dict(pairs)
    if len(data) != len(pairs):
        raise ValueError("JSON 重复键")
    return data


def config(directory, manifest):
    data = json.loads((directory / "config.json").read_text("utf-8-sig"), object_pairs_hook=unique_dict)
    modes = [JIT, AOT] if AOT in data["engines"] else [JIT]
    runs = data["runs"]
    if any(type(n) is not int or n < 1 for n in (runs, data["threads"])):
        raise ValueError("进程轮数或线程数无效")
    expected = dict(engines=modes + EXTERNAL, baseline=JIT, runs=runs, iterations=ITERATIONS,
                    mode="bulk", workers=16, min_rows=8192, block_size=65536, threads=data["threads"])
    recorded = "sha256" in data
    hashes = data.pop("sha256", {})
    if json.dumps(data, sort_keys=True) != json.dumps(expected, sort_keys=True):
        raise ValueError("配置或引擎顺序不符")
    if manifest and not recorded:
        raise ValueError("lack of hashes: 无法比对发布回执")
    if recorded:
        keys = {"jit_dll", "jit_library"}
        if AOT in modes:
            keys.add("aot_exe")
        if not isinstance(hashes, dict) or set(hashes) != keys or any(not re.fullmatch("[0-9a-f]{64}", h) for h in hashes.values()):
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
    return runs, modes, hashes


def inputs(directory, external):
    for name in ("SHA256SUMS", "reference.csv", "input/reference.csv"):
        if (directory / name).read_text("utf-8-sig") != (OFFICIAL / Path(name).name).read_text("utf-8-sig"):
            raise ValueError(f"{name} 与原横评不符")
    local = directory / "input"
    sources = {local} if any(p.suffix == ".bin" for p in local.iterdir()) else set()
    if external is not None:
        sources.add(external)
        reference = external / "reference.csv"
        if (reference.exists() or reference.is_symlink()) and (
                reference.read_text("utf-8-sig") != (OFFICIAL / "reference.csv").read_text("utf-8-sig")):
            raise ValueError(f"{reference} 与原横评不符")
    checks = (directory / "SHA256SUMS").read_text("ascii").splitlines()
    for source in sources:
        for i, name in enumerate(ITERATIONS):
            path = source / f"{name}.bin"
            digest = hashlib.sha256()
            with path.open("rb") as file:
                for block in iter(lambda: file.read(1048576), b""):
                    digest.update(block)
            if checks[i] != f"{digest.hexdigest()}  input/{name}.bin":
                raise ValueError(f"{path} 哈希不符")
    with (directory / "reference.csv").open(encoding="utf-8-sig", newline="") as file:
        ref = {r["scenario"]: (int(r["hits"]), int(r["checksum"])) for r in csv.DictReader(file)}
    return ref, bool(sources)


def samples(directory, runs, labels, ref):
    names = list(ITERATIONS)
    stats = {(name, label): [] for name in names for label in labels}
    with (directory / "samples.csv").open(encoding="utf-8-sig", newline="") as file:
        rows = csv.reader(file, strict=True)
        if next(rows, None) != "run order scenario engine build_ns hits round batch_ns iterations batch_checksum".split():
            raise ValueError("samples.csv 表头错误")
        for run in range(runs):
            for i in range(len(names)):
                name = names[(run + i) % len(names)]
                count = ITERATIONS[name]
                hits, checksum = ref[name]
                wrapped = (checksum * count + 2**63) % 2**64 - 2**63
                for order in range(len(labels)):
                    label = labels[(order + run) % len(labels)]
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
                        times.append(elapsed / count)
                    times.sort()
                    stats[name, label].append((build, times[7], times[13]))
        if next(rows, None) is not None:
            raise ValueError("samples.csv 有多余记录")
    return stats


def verify(directory, manifest, external=None):
    runs, modes, hashes = config(directory, manifest)
    ref, binaries_verified = inputs(directory, external)
    labels = modes + EXTERNAL
    stats = samples(directory, runs, labels, ref)
    result = {}
    with (directory / "summary.csv").open(encoding="utf-8-sig", newline="") as file:
        rows = csv.reader(file, strict=True)
        if next(rows, None) != "scenario engine hits build_ms median_us p90_us ratio runs".split():
            raise ValueError("summary.csv 表头错误")
        for name in ITERATIONS:
            baseline = median(r[1] for r in stats[name, JIT])
            fastest = [min(stats[name, e][i][1] for e in EXTERNAL) for i in range(runs)]
            result[name] = {}
            for label in labels:
                values = stats[name, label]
                build, query, p90 = map(median, zip(*values))
                expected = [name, label, ref[name][0], build / 1e6, query / 1e3, p90 / 1e3, query / baseline, runs]
                if next(rows, None) != list(map(str, expected)):
                    raise ValueError(f"summary.csv {name} {label} 不符或缺失")
                times = [r[1] for r in values]
                q1, _, q3 = quantiles(times, method="inclusive") if runs > 1 else times * 3
                item = dict(min_us=min(times) / 1000, q1_us=q1 / 1000, median_us=query / 1000,
                            q3_us=q3 / 1000, max_us=max(times) / 1000)
                if label in modes:
                    item.update(wins=sum(t < f for t, f in zip(times, fastest)), total=runs)
                result[name][label] = item
        if next(rows, None) is not None:
            raise ValueError("summary.csv 有多余记录")
    return dict(ok=True, runs=runs, sha256=hashes or "lack of hashes", avx2_manifest_verified=bool(manifest),
                input_binaries_verified=binaries_verified, scenarios=result)


class JsonParser(argparse.ArgumentParser):
    def error(self, message):
        print(json.dumps(dict(ok=False, error=message)))
        raise SystemExit(2)


if __name__ == "__main__":
    parser = JsonParser(description=__doc__)
    parser.add_argument("directory", type=Path)
    parser.add_argument("--publish-manifest", type=Path)
    parser.add_argument("--input", type=Path, help="直接包含四个 .bin 文件的目录")
    args = parser.parse_args()
    try:
        print(json.dumps(verify(args.directory, args.publish_manifest, args.input), allow_nan=False))
    except (ValueError, TypeError, KeyError, IndexError, OverflowError, OSError, csv.Error) as error:
        print(json.dumps(dict(ok=False, error=str(error))))
        raise SystemExit(1)
