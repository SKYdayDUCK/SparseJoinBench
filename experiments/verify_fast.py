"""离线核验公开快速读取横评的输入清单、逐批记录和汇总。"""

import argparse
import csv
import json
from pathlib import Path
from statistics import median


OFFICIAL = Path(__file__).resolve().parents[1] / "results/frameworks"
RUNS = 16
ITERATIONS = {"small": 128, "sparse": 16, "random": 1, "sorted": 1}
EXTERNAL = ("Bevy", "EnTT", "Flecs", "Entitas", "Specs", "EntityX", "Ark", "Ritmo", "Frent", "Goke")
ENGINES = ("SparseJoinBench", "Fast_base", "Fast_wide", "Fast_pool", "Fast_both", "Fast_bulk", *EXTERNAL)


def rows(path, header):
    with path.open(encoding="utf-8-sig", newline="") as file:
        reader = csv.reader(file, strict=True)
        fields = header.split()
        if next(reader, None) != fields:
            raise ValueError(f"{path.name} 表头不符")
        for row in reader:
            if len(row) != len(fields):
                raise ValueError(f"{path.name} 第 {reader.line_num} 行字段数量错误")
            yield row


def reference(directory):
    result = {}
    for name, *values in rows(directory / "reference.csv", "scenario universe a b c hits checksum"):
        if name not in ITERATIONS or name in result:
            raise ValueError(f"参考数据场景未知或重复：{name}")
        result[name] = tuple(map(int, values))
    if result.keys() != ITERATIONS.keys():
        raise ValueError("参考数据场景不完整")
    return result


def processes(directory, ref):
    header = "run order scenario engine build_ns hits round batch_ns iterations batch_checksum"
    samples = rows(directory / "samples.csv", header)
    stats = {(name, engine): [] for name in ITERATIONS for engine in ENGINES}
    names = list(ITERATIONS)
    # 按调度顺序消费文件，每一行都有唯一的预期位置，缺行、重复和额外记录均拒绝。
    for run in range(RUNS):
        for offset in range(len(names)):
            name = names[(run + offset) % len(names)]
            count = ITERATIONS[name]
            hits, checksum = ref[name][-2:]
            wrapped = (checksum * count) & ((1 << 64) - 1)
            if wrapped >= 1 << 63:
                wrapped -= 1 << 64
            for order in range(len(ENGINES)):
                engine = ENGINES[(run + order) % len(ENGINES)]
                prefix = [str(run + 1), str(order + 1), name, engine]
                times = []
                for index in range(15):
                    row = next(samples, None)
                    where = f"run={run + 1} {name}/{engine} round={index}"
                    if row is None or row[:4] != prefix:
                        raise ValueError(f"{where} 缺失或轮换顺序错误")
                    build, actual, batch, ns, n, total = map(int, row[4:])
                    if (actual, batch, n, total) != (hits, index, count, wrapped):
                        raise ValueError(f"{where} 命中数、批次、迭代数或校验和错误")
                    if index == 0:
                        first_build = build
                    if build != first_build or build <= 0 or ns <= 0:
                        raise ValueError(f"{where} 计时无效或进程内构建耗时变化")
                    times.append(ns / count)
                # 15 批的最近秩 P90 是升序第 14 项。
                stats[name, engine].append((first_build, median(times), sorted(times)[13]))
    if next(samples, None) is not None:
        raise ValueError("samples.csv 存在额外记录")
    return stats


def verify(directory):
    config = json.loads((directory / "config.json").read_text(encoding="utf-8"))
    if not isinstance(config, dict) or config.get("runs") != RUNS or config.get("external") is not True:
        raise ValueError("需要完整的 16 轮外部框架横评")
    official = (OFFICIAL / "SHA256SUMS").read_text(encoding="ascii").splitlines()
    if (directory / "SHA256SUMS").read_text(encoding="ascii").splitlines() != official:
        raise ValueError("输入 SHA-256 清单与正式横评不一致")
    ref = reference(directory)
    if ref != reference(OFFICIAL):
        raise ValueError("参考数据与正式横评不一致")
    stats = processes(directory, ref)
    totals = {key: tuple(map(median, zip(*values))) for key, values in stats.items()}
    remaining = set(totals)
    header = "scenario engine hits build_ms median_us p90_us ratio runs"
    for name, engine, hits, build, query, p90, ratio, runs in rows(directory / "summary.csv", header):
        key = name, engine
        if key not in remaining:
            raise ValueError(f"汇总行未知或重复：{key}")
        remaining.remove(key)
        b, q, p = totals[key]
        expected = (ref[name][-2], b / 1e6, q / 1e3, p / 1e3, q / totals[name, ENGINES[0]][1], RUNS)
        actual = (int(hits), float(build), float(query), float(p90), float(ratio), int(runs))
        if actual != expected:
            raise ValueError(f"{key} 汇总不符，预期 {expected}，实际 {actual}")
    if remaining:
        raise ValueError(f"缺少汇总行：{sorted(remaining)}")

    print("核验通过。查询为各进程中位数的范围及中位数 (µs)，首建为跨进程中位数 (ms)。")
    for name in ITERATIONS:
        best = min(EXTERNAL, key=lambda engine: totals[name, engine][1])
        fast = [item[1] for item in stats[name, "Fast_bulk"]]
        other = [item[1] for item in stats[name, best]]
        wins = sum(a < b for a, b in zip(fast, other))
        losses = sum(a > b for a, b in zip(fast, other))
        delta = median(fast) / median(other) - 1
        print(f"{name}  Fast_bulk 耗时相对 {best} {delta:+.2%}，同轮胜/负/平 {wins}/{losses}/{RUNS-wins-losses}")
        for engine, times in (("Fast_bulk", fast), (best, other)):
            print(f"  {engine:<10} {min(times)/1e3:.3f}–{max(times)/1e3:.3f}，"
                  f"中位 {median(times)/1e3:.3f}，首建 {totals[name, engine][0]/1e6:.3f}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("directory", type=Path)
    args = parser.parse_args()
    try:
        verify(args.directory)
    except (OSError, ValueError, csv.Error) as error:
        parser.exit(1, f"核验失败：{error}\n")
