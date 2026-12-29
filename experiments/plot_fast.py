"""从快速读取实验的汇总与原始样本绘制连续查询耗时对照图。"""

import argparse
import csv
import math
from pathlib import Path
from statistics import median, quantiles
from xml.etree import ElementTree as ET


EXTERNAL = ("Bevy", "EnTT", "Flecs", "Entitas", "Specs", "EntityX", "Ark", "Ritmo", "Frent", "Goke")
SCENARIOS = {"small": "小规模", "sparse": "稀疏", "random": "大规模随机", "sorted": "大规模升序"}
FAST = "Fast_bulk"
RUNS, ROUNDS = 16, 15


def load(directory):
    keys = {(case, engine) for case in SCENARIOS for engine in (FAST, *EXTERNAL)}
    times, hits = {}, {}
    with (directory / "summary.csv").open(encoding="utf-8-sig", newline="") as file:
        for row in csv.DictReader(file, strict=True):
            key = case, engine = row["scenario"], row["engine"]
            if key not in keys:
                continue
            value, count = float(row["median_us"]), int(row["hits"])
            if key in times or int(row["runs"]) != RUNS or not math.isfinite(value) or value <= 0:
                raise ValueError(f"{key} 汇总重复、进程数或耗时无效")
            if count < 0 or hits.setdefault(case, count) != count:
                raise ValueError(f"{case} 命中数无效或不一致")
            times[key] = value
    if keys - times.keys():
        raise ValueError(f"汇总缺少记录 {sorted(keys - times.keys())}")

    samples = {key: [dict() for _ in range(RUNS)] for key in keys}
    with (directory / "samples.csv").open(encoding="utf-8-sig", newline="") as file:
        for row in csv.DictReader(file, strict=True):
            key = row["scenario"], row["engine"]
            if key not in keys:
                continue
            run, batch = int(row["run"]), int(row["round"])
            ns, iterations = int(row["batch_ns"]), int(row["iterations"])
            if not (1 <= run <= RUNS and 0 <= batch < ROUNDS and ns > 0 and iterations > 0):
                raise ValueError(f"{key} 进程、批次或耗时无效")
            process = samples[key][run - 1]
            if batch in process or int(row["hits"]) != hits[key[0]]:
                raise ValueError(f"{key} 进程 {run} 批次 {batch} 重复或命中数不一致")
            process[batch] = ns / iterations / 1000

    intervals = {}
    for key, processes in samples.items():
        if any(len(process) != ROUNDS for process in processes):
            raise ValueError(f"{key} 缺少进程或批次")
        values = [median(process.values()) for process in processes]
        if not math.isclose(median(values), times[key], rel_tol=1e-12):
            raise ValueError(f"{key} 样本与汇总中位数不符")
        q1, _, q3 = quantiles(values, n=4, method="inclusive")
        intervals[key] = q1, q3
    return times, hits, intervals


def render(times, hits, intervals):
    ink, muted, teal, blue = "#102942", "#455d73", "#007568", "#42679c"
    svg = ET.Element("svg", xmlns="http://www.w3.org/2000/svg", width="1024", height="654",
                     viewBox="0 0 1024 654", role="img", attrib={"aria-labelledby": "title desc"})
    ET.SubElement(svg, "title", id="title").text = "四组连续查询的单次耗时"
    ET.SubElement(svg, "desc", id="desc").text = "逐组对比 Fast_bulk 与十个外部库中该组中位耗时最低的一项，单位为微秒。"
    ET.SubElement(svg, "style").text = (
        'text{font-family:Inter,"Noto Sans CJK SC","Microsoft YaHei","PingFang SC",sans-serif;'
        'font-variant-numeric:tabular-nums}'
    )

    def rect(x, y, width, height, color):
        ET.SubElement(svg, "rect", x=str(x), y=str(y), width=f"{width:.4f}",
                      height=str(height), fill=color)

    def text(x, y, label, size=16, color=ink, weight=400, anchor="start"):
        ET.SubElement(svg, "text", x=str(x), y=str(y), fill=color, attrib={
            "font-size": str(size), "font-weight": str(weight), "text-anchor": anchor,
        }).text = label

    def number(value):
        return f"{value:,.3f}" if 0.001 <= value < 10000 else f"{value:.4g}"

    rect(0, 0, 1024, 654, "#ffffff")
    text(32, 46, "连续查询的单次耗时", 28, weight=700)
    text(992, 44, "单位  μs（微秒）", 16, muted, 600, "end")
    text(33, 78, "每组对照 Fast_bulk 与十个外部库中该组中位耗时最低的一项。仅测查询，不含构建。", 16, muted)
    rect(22, 100, 980, 40, "#edf3f8")
    for x, label in ((34, "场景与命中数"), (198, "实现"), (342, "中位耗时 · 组内从零起算")):
        text(x, 126, label, 15, muted, 600)
    text(777, 126, "中位数", 15, muted, 600, "end")
    text(988, 126, "第 25 至 75 百分位", 15, muted, 600, "end")

    for index, (case, label) in enumerate(SCENARIOS.items()):
        top = 140 + index * 105
        best = min(EXTERNAL, key=lambda name: times[case, name])
        upper = max(times[case, FAST], times[case, best])
        text(34, top + 44, label, 18, weight=600)
        text(34, top + 71, f"命中 {hits[case]:,}", 15, muted)
        rect(341, top + 14, 1, 77, "#a4b5c4")
        for offset, engine, color in ((33, FAST, teal), (72, best, blue)):
            value = times[case, engine]
            q1, q3 = intervals[case, engine]
            y = top + offset
            text(198, y + 6, engine, 17, color, 600)
            rect(342, y - 8, 308 * (value / upper), 16, color)
            text(777, y + 6, number(value), 17, ink, 600, "end")
            text(988, y + 5, f"{number(q1)} – {number(q3)}", 15, muted, 400, "end")
        rect(22, top + 104, 980, 1, "#dae4ed")

    text(33, 593, "每组独立缩放，横条长度只在同组内可比。条越短，耗时越少。", 16, ink, 600)
    text(33, 623, "每个进程取 15 批的单次耗时中位数，再对 16 个进程的结果计算中位数及四分位区间。", 15, muted)
    return ET.ElementTree(svg)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("directory", type=Path)
    parser.add_argument("output", type=Path)
    args = parser.parse_args()
    try:
        chart = render(*load(args.directory))
        with args.output.open("xb") as output:
            chart.write(output, encoding="utf-8", xml_declaration=True)
    except (OSError, ValueError, TypeError, KeyError, OverflowError, csv.Error) as error:
        parser.error(str(error))
