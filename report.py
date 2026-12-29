"""从 compare.py 的汇总表生成小规模及百万实体场景的查询耗时图。"""

import argparse
import csv
import math
from pathlib import Path


REQUIRED = {"SparseJoinBench", "Bevy", "EnTT", "Flecs", "Entitas", "Specs",
            "EntityX", "Ark", "Ritmo", "Frent", "Goke"}


def read_group(path, scenario):
    times = {}
    hits = None
    with path.open(encoding="utf-8-sig", newline="") as file:
        rows = csv.DictReader(file)
        if not {"scenario", "engine", "hits", "median_us"}.issubset(rows.fieldnames or []):
            raise ValueError("汇总表缺少 scenario、engine、hits 或 median_us 列")
        for row in rows:
            if row["scenario"] != scenario:
                continue
            engine = row["engine"]
            if engine not in REQUIRED or engine in times:
                raise ValueError(f"第 {rows.line_num} 行引擎未知或重复")
            count = int(row["hits"] or "")
            us = float(row["median_us"] or "")
            if count < 0 or (hits is not None and count != hits):
                raise ValueError(f"第 {rows.line_num} 行命中数无效或不一致")
            if not math.isfinite(us) or us <= 0:
                raise ValueError(f"第 {rows.line_num} 行查询耗时应为正有限数")
            hits = count
            times[engine] = us
    missing = REQUIRED - times.keys()
    if missing:
        raise ValueError(f"{scenario} 场景缺少 " + ", ".join(sorted(missing)))
    return hits, sorted(times.items(), key=lambda item: item[1])


def panel(title, hits, rows, height, offset):
    subtitle = f"命中 {hits:,} 个实体 · 单次查询中位耗时 · 横轴为对数刻度，越靠左越快"
    svg = [f"""  <g transform="translate(0 {offset})">
    <rect width="960" height="{height}" fill="#f8fafc" rx="18"/>
    <text x="36" y="52" font-size="30" font-weight="700">{title}</text>
    <text x="36" y="88" font-size="19" fill="#465e76">{subtitle}</text>
    <path d="M36 112 H924" stroke="#d6e0e9"/>"""]
    low = math.floor(math.log10(rows[0][1]))
    high = max(low + 1, math.ceil(math.log10(rows[-1][1])))
    step = math.ceil((high - low) / 4)
    high = low + math.ceil((high - low) / step) * step
    scale = 466 / (high - low)
    for exponent in range(low, high + 1, step):
        x = 264 + (exponent - low) * scale
        tick = f"{10 ** exponent:,}" if -3 <= exponent <= 6 else f"1e{exponent}"
        svg.append(f"""    <path d="M{x} 154 V{height - 20}" stroke="#c9d5e1"/>
    <text x="{x}" y="141" text-anchor="middle" font-size="15" fill="#465e76">{tick} μs</text>""")
    for index, (engine, us) in enumerate(rows):
        y = 178 + 48 * index
        x = 264 + (math.log10(us) - low) * scale
        color = "#087d72" if engine == "SparseJoinBench" else "#466da0"
        svg.append(f"""    <g transform="translate(0 {y})" font-size="20">
      <text x="36" y="7" font-weight="600" fill="{color}">{engine}</text>
      <path d="M264 0 H730" stroke="#dce4ec"/>
      <circle cx="{x}" cy="0" r="8" fill="{color}"/>
      <text x="924" y="7" text-anchor="end" font-weight="600" style="font-variant-numeric:tabular-nums">{us:,.3f} μs</text>
    </g>""")
    svg.append("  </g>")
    return "\n".join(svg)


def chart(path):
    small = read_group(path, "small")
    random = read_group(path, "random")
    size = 178 + 48 * len(small[1])
    height = size * 2 + 16
    return f"""<svg xmlns="http://www.w3.org/2000/svg" width="960" height="{height}"
    viewBox="0 0 960 {height}" role="img" aria-labelledby="title" lang="zh-CN">
  <title id="title">小规模与百万实体的联合查询耗时对比</title>
  <g font-family="system-ui, -apple-system, 'Segoe UI', 'PingFang SC', 'Microsoft YaHei', 'Noto Sans CJK SC', sans-serif" fill="#172c43">
{panel("小规模实体联合查询", *small, size, 0)}
{panel("百万实体随机联合查询", *random, size, size + 16)}
  </g>
</svg>
"""


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("summary", type=Path)
    parser.add_argument("output", type=Path)
    args = parser.parse_args()
    try:
        svg = chart(args.summary)
        with args.output.open("x", encoding="utf-8") as output:
            output.write(svg)
    except FileExistsError:
        parser.exit(1, f"输出路径已存在，拒绝覆盖：{args.output}\n")
    except (OSError, csv.Error, ValueError) as error:
        parser.exit(1, f"图表生成失败：{error}\n")
