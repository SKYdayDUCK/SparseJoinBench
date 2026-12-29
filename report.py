"""从 compare.py 的汇总表生成随机分布场景的查询耗时图。"""

import argparse
import csv
import math
from pathlib import Path


LABELS = {
    "SparseJoinBench": "SparseJoinBench",
    "EnTT": "EnTT · group",
    "SpecsJoin": "Specs · join",
    "SpecsParJoin": "Specs · par_join",
    "Shipyard": "Shipyard",
}


def read_random(path):
    times = {}
    hits = None
    with path.open(encoding="utf-8-sig", newline="") as file:
        rows = csv.DictReader(file)
        if not {"scenario", "engine", "hits", "median_us"}.issubset(rows.fieldnames or []):
            raise ValueError("汇总表缺少 scenario、engine、hits 或 median_us 列")
        for row in rows:
            if row["scenario"] != "random":
                continue
            engine = row["engine"]
            if engine not in LABELS or engine in times:
                raise ValueError(f"第 {rows.line_num} 行引擎未知或重复")
            count = int(row["hits"] or "")
            ms = float(row["median_us"] or "") / 1000
            if count < 0 or (hits is not None and count != hits):
                raise ValueError(f"第 {rows.line_num} 行命中数无效或不一致")
            if not math.isfinite(ms) or ms <= 0:
                raise ValueError(f"第 {rows.line_num} 行查询耗时应为正有限数")
            hits = count
            times[engine] = ms
    missing = LABELS.keys() - times.keys() - {"Shipyard"}
    if missing:
        raise ValueError("random 场景缺少 " + ", ".join(sorted(missing)))
    return hits, sorted(times.items(), key=lambda item: item[1])


def chart(hits, rows):
    height = 144 + 60 * len(rows)
    subtitle = f"命中 {hits:,} 个实体 · 单次查询耗时中位数 · 越短越好"
    svg = [f"""<svg xmlns="http://www.w3.org/2000/svg" width="960" height="{height}"
    viewBox="0 0 960 {height}" role="img" aria-labelledby="title desc" lang="zh-CN">
  <title id="title">百万实体联合查询</title>
  <desc id="desc">{subtitle}</desc>
  <rect width="960" height="{height}" fill="#f8fafc" rx="18"/>
  <g font-family="system-ui, -apple-system, 'Segoe UI', 'PingFang SC', 'Microsoft YaHei', 'Noto Sans CJK SC', sans-serif" fill="#172c43">
    <text x="36" y="52" font-size="30" font-weight="700">百万实体联合查询</text>
    <text x="36" y="88" font-size="19" fill="#465e76">{subtitle}</text>
    <path d="M36 112 H924" stroke="#d6e0e9"/>"""]
    maximum = rows[-1][1]
    for index, (engine, ms) in enumerate(rows):
        y = 148 + 60 * index
        width = ms / maximum * 530
        color = "#087d72" if engine == "SparseJoinBench" else "#466da0"
        value = f"{ms:.3f}" if 0.001 <= ms < 10000 else f"{ms:.3g}"
        svg.append(f"""    <g transform="translate(0 {y})" font-size="20">
      <text x="36" y="7" font-weight="600">{LABELS[engine]}</text>
      <rect x="256" y="-11" width="530" height="22" fill="#e6ecf3"/>
      <rect x="256" y="-11" width="{width}" height="22" fill="{color}"/>
      <text x="924" y="7" text-anchor="end" font-weight="600" style="font-variant-numeric:tabular-nums">{value} ms</text>
    </g>""")
    svg.append("  </g>\n</svg>\n")
    return "\n".join(svg)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("summary", type=Path)
    parser.add_argument("output", type=Path)
    args = parser.parse_args()
    try:
        if args.summary.resolve() == args.output.resolve():
            raise ValueError("输出文件与输入表不能相同")
        args.output.write_text(chart(*read_random(args.summary)), encoding="utf-8")
    except (OSError, csv.Error, ValueError) as error:
        parser.exit(1, f"图表生成失败：{error}\n")
