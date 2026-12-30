"""轮换采集八种分页配置，或通过 --verify 离线重算全部结果表。"""

import argparse
import csv
import hashlib
import json
import math
from pathlib import Path
import platform
import re
from statistics import median
import sys
import tempfile

sys.dont_write_bytecode = True
sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "FastRead"))
import process_metrics
from verify_current import unique_dict


N = 1 << 20
BUILDS = ("standard", "noequal", "nogap", "neither")
ENGINES = [*BUILDS, "nocow", "novector", "nohistory", "smallpage"]
KEYS = ["run", "order", "engine"]
FIELDS = ("mode cycle step write_ns refresh_ns write_bytes refresh_bytes page_copies blocks_built "
          "columns_copied blocks_shared source_bytes_delta old_hits hits old_sum sum generation").split()
SUMMARY = ["engine", "stage", "step", "write_us", "refresh_us", "total_us", *FIELDS[5:12], "runs"]


def protocol(hashes, manifest):
    if (not isinstance(hashes, dict) or hashes.keys() != set(BUILDS)
            or not all(isinstance(h, str) and re.fullmatch("[0-9a-f]{64}", h) for h in hashes.values())
            or len(set(hashes.values())) != len(BUILDS)):
        raise ValueError("发布产物摘要清单错误")
    data = json.loads(manifest.decode("utf-8-sig"), object_pairs_hook=unique_dict)
    rid = data["rid"]
    command = ["dotnet", "publish", "experiments/PageCost/PageCost.csproj", "-c", "Release", "-f", "net8.0",
               "-r", rid, "--self-contained", "true", "-p:RuntimeFrameworkVersion=8.0.34",
               "-p:PublishAot=true", "-p:IlcInstructionSet=native", "-o", "<out>/<variant>"]
    if (not re.fullmatch(r"(win|linux|linux-musl|osx)-(x64|arm64)", rid)
            or data["command"] != command or data["builds"].keys() != set(BUILDS)):
        raise ValueError("发布 RID、命令或构建名错误")
    entry = "PageCost.exe" if rid.startswith("win-") else "PageCost"
    columns = "src/SparseJoin/Columns.cs"
    required = {columns, "src/SparseJoin/SparseJoin.csproj", "experiments/PageCost/PageCost.csproj",
                "experiments/PageCost/Program.cs"}
    distinct = set()
    common = None
    for name in BUILDS:
        build = data["builds"][name]
        if build["entry"] != f"{name}/{entry}" or build["entry_sha256"] != hashes[name]:
            raise ValueError(f"{name} 入口路径或摘要不符")
        sources = build["sources_sha256"]
        if (not required.issubset(sources) or
                any(not isinstance(h, str) or not re.fullmatch("[0-9a-f]{64}", h) for h in sources.values())):
            raise ValueError(f"{name} 源文件摘要错误")
        distinct.add(sources[columns])
        shared = {path: digest for path, digest in sources.items() if path != columns}
        if common is not None and shared != common:
            raise ValueError(f"{name} 除 Columns.cs 外的源文件清单或摘要不同")
        common = shared
    if len(distinct) != len(BUILDS):
        raise ValueError("四组 Columns.cs 摘要必须各不相同")
    canonical = json.dumps(data, sort_keys=True, separators=(",", ":")).encode("utf-8")
    groups = {name: {"entry": name if name in BUILDS else "standard",
                     "mode": "standard" if name in BUILDS else name,
                     "page_size": 128 if name == "smallpage" else 256} for name in ENGINES}
    order = [[ENGINES[(i + shift) % 8] for i in (0, 1, 7, 2, 6, 3, 5, 4)] for shift in range(8)] * 2
    return dict(engines=ENGINES, groups=groups, runs=len(order), order=order, cycles=4, entities=N,
                block_size=256, workers=8, wait="Timed500", lookup="Adaptive", pre_read=True, sha256=hashes,
                rid=rid, builds_canonical_sha256=hashlib.sha256(canonical).hexdigest())


def reference():
    clustered = range(512, 544)
    spread = range(512, N, 32768)
    shifted = range(513, N, 32768)
    # 整块重建后数值恢复初值，只有代次递增。其余只对可能变化的行维护独立状态。
    targets = set(clustered).union(spread, shifted)
    x = {i: i % 251 + 1 for i in targets}
    z = {i: i % 239 + 1 for i in targets}
    fixed = sum((i % 251 + 1) * (i % 241 + 1) + i % 239 + 1 + i + 1
                for i in range(N) if i not in targets)

    def state():
        return N - len(targets) + len(z), fixed + sum(x[i] * (i % 241 + 1) + v + i + 1 for i, v in z.items())

    hits, checksum = state()
    generation = 1
    expected = []
    for cycle in range(4):
        for step in range(8):
            old_hits, old_sum = hits, checksum
            if step < 2:
                for i in (clustered if step == 0 else spread):
                    x[i] += 1
            elif step in (2, 4):
                for i in (spread if step == 2 else shifted):
                    del z[i]
            elif step in (3, 5):
                for i in (spread if step == 3 else shifted):
                    z[i] = i % 239 + (1 if step == 3 else 2 + cycle)
            elif step == 6:
                generation += 1
            hits, checksum = state()
            expected.append((cycle, step, (old_hits, hits, old_sum, checksum, generation)))
    return expected


def validate(engine, mode, lines, expected):
    if len(lines) != len(expected):
        raise ValueError(f"{engine} 每个进程应有 32 行")
    copies = [1, 32, 0, 0, 0, 32, 0, 0]
    expected_columns = (0, 0, 96, 0, 96, 0, 0, 0)
    if engine in ("noequal", "neither"):
        copies[3] = copies[7] = 32
    elif engine in ("nocow", "smallpage"):
        copies = [0] * 8
        expected_columns = (1, 32, 96, 32, 96, 32, 3, 32)
    elif engine == "densex":
        copies[0] = copies[1] = 0
        expected_columns = (1, 32, 96, 0, 96, 0, 1, 32)
    elif engine == "densez":
        copies[5] = 0
        # 步骤 3 的 Z 与历史满块逐字节相同，步骤 5 则改变了值。
        expected_columns = (0, 0, 96, 0, 96, 32, 1, 0)
    for row, (cycle, step, state) in zip(lines, expected):
        if len(row) != len(FIELDS) or row[:3] != [mode, str(cycle), str(step)]:
            raise ValueError(f"{engine}/{cycle}/{step} 输出顺序或字段错误：{row}")
        values = tuple(map(int, row[3:]))
        write, refresh, wbytes, rbytes, pages, built, columns, shared, delta = values[:9]
        if pages != copies[step]:
            raise ValueError(f"{engine}/{cycle}/{step} 页克隆数预期 {copies[step]}，实际 {pages}")
        if columns != expected_columns[step]:
            raise ValueError(f"{engine}/{cycle}/{step} columns_copied 预期 {expected_columns[step]}，实际 {columns}")
        expected_built = 1 if step in (0, 6) else 32
        if engine == "reuse" and step == 7:
            expected_built = 0
        if (min(write, refresh, wbytes, rbytes) < 0 or delta != 0 or values[9:] != state
                or built != expected_built or shared + built != N // 256):
            raise ValueError(f"{engine}/{cycle}/{step} 计时、计数或状态错误：{row}，参考 {state}")
        yield [mode, cycle, step, *values], (write, refresh, write + refresh, *values[2:9])


def compute(config, execute):
    expected = reference()
    raw = [[*KEYS, *FIELDS]]
    processes = [[*KEYS, "wall_ms", "cpu_ms", "peak_bytes"]]
    groups = {(engine, stage, step): [] for engine in config["groups"]
              for stage in ("first", "steady") for step in range(8)}
    for run, sequence in enumerate(config["order"], 1):
        for order, engine in enumerate(sequence, 1):
            key = [run, order, engine]
            group = config["groups"][engine]
            lines, wall, cpu, peak = execute(key, group)
            if not (0 < wall < math.inf and 0 <= cpu < math.inf and peak > 0):
                raise ValueError(f"{key} 进程指标错误")
            processes.append([*key, wall, cpu, peak])
            steady = [[] for _ in range(8)]
            for row, values in validate(engine, group["mode"], lines, expected):
                raw.append([*key, *row])
                _, cycle, step = row[:3]
                if cycle == 0:
                    groups[engine, "first", step].append(values)
                else:
                    steady[step].append(values)
            for step, samples in enumerate(steady):
                groups[engine, "steady", step].append(tuple(map(median, zip(*samples))))
    summary = [SUMMARY]
    for key, samples in groups.items():
        values = list(map(median, zip(*samples)))
        summary.append([*key, *(v / 1000 for v in values[:3]), *values[3:], len(samples)])
    return {"raw.csv": raw, "processes.csv": processes, "summary.csv": summary}


def execute_mode(key, exe, mode):
    print(*key, flush=True)
    output, wall, cpu, peak = process_metrics.run([exe, mode], None)
    return list(csv.reader(output.splitlines(), strict=True)), wall, cpu, peak


def measure(release, out):
    filename = "PageCost.exe" if sys.platform == "win32" else "PageCost"
    files = {name: (release / name / filename).resolve() for name in BUILDS}

    def hashes():
        return {name: hashlib.sha256(path.read_bytes()).hexdigest() for name, path in files.items()}

    def execute(key, group):
        return execute_mode(key, files[group["entry"]], group["mode"])

    manifest = (release / "builds.json").read_bytes()
    config = protocol(hashes(), manifest)
    system = {"win32": "win", "linux": "linux", "darwin": "osx"}.get(sys.platform)
    arch = {"amd64": "x64", "x86_64": "x64", "arm64": "arm64", "aarch64": "arm64"}.get(platform.machine().lower())
    if config["rid"].replace("linux-musl-", "linux-") != f"{system}-{arch}":
        raise ValueError("发布 RID 与采集平台不一致")
    tables = compute(config, execute)
    if hashes() != config["sha256"] or (release / "builds.json").read_bytes() != manifest:
        raise ValueError("采集前后入口哈希或构建清单变化")
    (out / "builds.json").write_bytes(manifest)
    write_tables(out, config, tables)


def write_tables(out, config, tables):
    (out / "config.json").write_text(json.dumps(config, indent=2) + "\n", encoding="utf-8")
    for name, rows in tables.items():
        with (out / name).open("x", encoding="utf-8", newline="") as file:
            csv.writer(file).writerows(rows)


def verify(folder):
    recorded = json.loads((folder / "config.json").read_text("utf-8-sig"), object_pairs_hook=unique_dict)
    config = protocol(recorded["sha256"], (folder / "builds.json").read_bytes())
    verify_tables(folder, recorded, config)


def verify_tables(folder, recorded, config):
    if json.dumps(config, sort_keys=True) != json.dumps(recorded, sort_keys=True):
        raise ValueError("配置、参数或轮序错误")
    tables = {}
    for name in ("raw.csv", "processes.csv", "summary.csv"):
        with (folder / name).open(encoding="utf-8-sig", newline="") as file:
            tables[name] = list(csv.reader(file, strict=True))
    count = config["runs"] * len(config["groups"])
    if len(tables["raw.csv"]) != count * 32 + 1 or len(tables["processes.csv"]) != count + 1:
        raise ValueError(f"预期 {count} 个进程、{count * 32} 条原始记录")
    raw = iter(tables["raw.csv"][1:])
    processes = iter(tables["processes.csv"][1:])

    def replay(key, group):
        wall, cpu, peak = next(processes)[3:]
        return [next(raw)[3:] for _ in range(32)], float(wall), float(cpu), int(peak)

    for name, rows in compute(config, replay).items():
        if tables[name] != [list(map(str, row)) for row in rows]:
            raise ValueError(f"{name} 表头、顺序或数值与离线重算不符")
    print(f"核验通过：{count} 个进程，{count * 32} 条原始记录，{len(tables['summary.csv']) - 1} 条汇总")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--release", type=Path)
    parser.add_argument("--out", type=Path)
    parser.add_argument("--verify", type=Path)
    args = parser.parse_args()
    if args.verify:
        if args.release or args.out:
            parser.error("离线核验仅需 --verify DIR")
        verify(args.verify)
        return
    if not args.release or not args.out or args.out.exists() or args.out.is_symlink():
        parser.error("采集需要 --release 及尚未存在的 --out 目录")
    args.out.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=args.out.parent, prefix=f".{args.out.name}-") as staging:
        pending = Path(staging)
        measure(args.release, pending)
        pending.rename(args.out)


if __name__ == "__main__":
    main()
