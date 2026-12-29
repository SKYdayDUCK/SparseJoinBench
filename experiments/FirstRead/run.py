"""交替测量首读前准备策略。--verify DIR 仅离线核对轮序、统计与摘要格式。"""

import argparse
import csv
import hashlib
import json
import math
from pathlib import Path
import re
from statistics import median
import sys
import tempfile

sys.dont_write_bytecode = True
sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "FastRead"))
import process_metrics
from verify_current import unique_dict


N = 1 << 20
CASES = [(n, mode) for n in (8, 16) for mode in ("lazy", "prepare", "overlap", "preread")] + [(8, "serial")]
FIRST = (0, 1, 8, 2, 7, 3, 6, 4, 5)
ORDER = [[(i + shift) % 9 for i in FIRST] for shift in range(9)]
ORDER += [row[::-1] for row in ORDER]
STAGES = "import prepare ready write refresh read1 read8 read64 first all".split()
TRACE = ["mode", "limit", "visible_cpus", "started_before", "started_after", "frequency",
         *(name + "_ticks" for name in STAGES), "hits", "pre_sum", "sum1", "sum8", "sum64"]
PROCESS = ["run", "order", *TRACE, "wall_ms", "cpu_ms", "peak_bytes"]
SUMMARY = ["mode", "limit", "runs", *(name + "_us" for name in STAGES),
           "first_p90_us", "first_max_us", "all_p90_us", "all_max_us", "wall_ms", "cpu_ms", "peak_bytes"]


def protocol(native, hashes):
    names = {"FirstRead"} if native else {"FirstRead.dll", "SparseJoin.dll"}
    if (type(native) is not bool or not isinstance(hashes, dict) or hashes.keys() != names
            or not all(isinstance(h, str) and re.fullmatch("[0-9a-f]{64}", h) for h in hashes.values())):
        raise ValueError("产物摘要清单不符")
    original = sum((i % 251 + 1) * (i % 241 + 1) + i % 239 + 1 + i + 1 for i in range(N))
    updated = original + sum(i % 241 + 1 for i in range(512, 544))
    return dict(native=native, sha256=hashes, entities=N, pre_sum=original, updated_sum=updated,
                runs=len(ORDER), cases=[[str(n), mode] for n, mode in CASES], order=ORDER,
                first_id=512, writes=32, batches=[1, 8, 64])


def validate(config, case, fields, wall, cpu, peak):
    limit, mode = case
    if len(fields) != len(TRACE) or fields[0] != mode or fields[1] != str(limit):
        raise ValueError(f"{case} 输出字段或参数错误")
    cpus, before, after, frequency = map(int, fields[2:6])
    prepared = mode in ("prepare", "overlap", "preread")
    if (cpus < 1 or frequency <= 0 or before != (limit - 1 if prepared else 0)
            or after != (0 if mode == "serial" else limit - 1)):
        raise ValueError(f"{case} 线程计数或时钟频率不符")
    updated = config["updated_sum"]
    expected = [N, config["pre_sum"] if mode == "preread" else 0, updated, 8 * updated, 64 * updated]
    if list(map(int, fields[16:])) != expected:
        raise ValueError(f"{case} 命中或批次校验和错误")
    times = list(map(int, fields[6:16]))
    load, prepare, ready, write, refresh, read1, read8, read64, first, total = times
    # 重叠启动时准备与建库共享时间区间，直接测得的端点还可能含调度间隙。
    minimum = max(load, prepare) if mode == "overlap" else load + prepare
    if (not (0 < wall < math.inf and 0 <= cpu < math.inf and peak > 0)
            or min(load, write, refresh, read1, read8, read64) <= 0
            or (prepare <= 0 if prepared else prepare != 0)
            or ready < minimum or first != ready + write + refresh + read1
            or total != first + read8 + read64 or total * 1000 > wall * frequency):
        raise ValueError(f"{case} 计时范围错误：{times}")
    return [*(ticks * 1e6 / frequency for ticks in times), wall, cpu, peak]


def compute(config, execute):
    records = [PROCESS]
    groups = {case: [] for case in CASES}
    for run, sequence in enumerate(ORDER, 1):
        for position, index in enumerate(sequence, 1):
            case = CASES[index]
            fields, wall, cpu, peak = execute(run, position, case)
            groups[case].append(validate(config, case, fields, wall, cpu, peak))
            records.append([run, position, fields[0], *map(int, fields[1:]), wall, cpu, peak])
    summary = [SUMMARY]
    for (limit, mode), rows in groups.items():
        columns = list(zip(*rows))
        tails = []
        for name in ("first", "all"):
            values = sorted(columns[STAGES.index(name)])
            tails.extend((values[math.ceil(.9 * len(values)) - 1], values[-1]))
        summary.append([mode, limit, len(rows), *map(median, columns[:-3]), *tails, *map(median, columns[-3:])])
    return {"processes.csv": records, "summary.csv": summary}


def measure(args, out):
    entry = args.dll.resolve()
    files = {"FirstRead": entry} if args.native else {
        "FirstRead.dll": entry, "SparseJoin.dll": entry.with_name("SparseJoin.dll")}
    prefix = [entry] if args.native else ["dotnet", entry]

    def hashes():
        return {key: hashlib.sha256(path.read_bytes()).hexdigest() for key, path in files.items()}

    def execute(run, position, case):
        limit, mode = case
        print(run, position, limit, mode, flush=True)
        output, wall, cpu, peak = process_metrics.run([*prefix, str(limit), mode], None)
        if len(output.splitlines()) != 1:
            raise ValueError(f"{case} 应输出一行")
        return output.strip("\r\n").split(","), wall, cpu, peak

    config = protocol(args.native, hashes())
    tables = compute(config, execute)
    if hashes() != config["sha256"]:
        raise ValueError("测量前后产物哈希变化")
    for name, rows in tables.items():
        with (out / name).open("x", encoding="utf-8", newline="") as file:
            csv.writer(file).writerows(rows)
    (out / "config.json").write_text(json.dumps(config, indent=2) + "\n", encoding="utf-8")


def verify(folder):
    config = json.loads((folder / "config.json").read_text("utf-8-sig"), object_pairs_hook=unique_dict)
    expected = protocol(config["native"], config["sha256"])
    if json.dumps(config, sort_keys=True) != json.dumps(expected, sort_keys=True):
        raise ValueError("参数、顺序或参考值不符")
    tables = {}
    for name in ("processes.csv", "summary.csv"):
        with (folder / name).open(encoding="utf-8-sig", newline="") as file:
            tables[name] = list(csv.reader(file, strict=True))
    records = tables["processes.csv"]
    if len(records) != 1 + len(CASES) * len(ORDER):
        raise ValueError("进程记录数不符")
    source = iter(records[1:])

    def replay(run, position, case):
        row = next(source)
        if len(row) != len(PROCESS) or row[:2] != [str(run), str(position)]:
            raise ValueError(f"{case} 进程轮序不符")
        return row[2:-3], float(row[-3]), float(row[-2]), int(row[-1])

    for name, rows in compute(expected, replay).items():
        if tables[name] != [list(map(str, row)) for row in rows]:
            raise ValueError(f"{name} 与离线重算不符")
    print("核验通过：162 个进程、9 组汇总")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--verify", type=Path)
    parser.add_argument("--native", action="store_true")
    parser.add_argument("--dll", type=Path)
    parser.add_argument("--out", type=Path)
    args = parser.parse_args()
    if args.verify:
        verify(args.verify)
        return
    names = ("FirstRead", "FirstRead.exe") if args.native else ("FirstRead.dll",)
    if not args.dll or args.dll.name not in names:
        parser.error(f"--dll 需要 {' 或 '.join(names)}")
    if not args.out or args.out.exists() or args.out.is_symlink():
        parser.error("--out 需要新的输出目录")
    args.out.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=args.out.parent, prefix=f".{args.out.name}-") as staging:
        pending = Path(staging)
        measure(args, pending)
        pending.rename(args.out)


if __name__ == "__main__":
    main()
