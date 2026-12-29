"""用法：python report.py results.csv report.html"""

import csv
import sys
from html import escape
from pathlib import Path


METHODS = ("FlatSparse", "PagedSparse", "FlatBits", "PageBits", "Hierarchy")
MODES = {"filter": "交集筛选", "read": "交集读取", "churn": "单集合维护"}
SCENARIOS = {
    "tiny": "极小的 A 集合",
    "random": "随机分布",
    "sorted": "按 ID 升序排列",
    "clustered": "按集合归属聚集",
    "dense": "高密度集合",
    "low_overlap": "B 与 C 重叠少",
    "small": "小范围 ID 空间",
    "sparse_clustered": "稀疏 ID 集中分布",
    "sparse_scattered": "稀疏 ID 分散分布",
}

HEADER = """<!doctype html>
<html lang="zh-CN"><meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>稀疏集合基准对比</title>
<style>
body{margin:auto;padding:24px 4%;max-width:940px;background:#f1f5f8;color:#173249;
     font:15px/1.6 system-ui,sans-serif;font-variant-numeric:tabular-nums}
h1,h2,p{margin:0 0 10px}h1{font-size:26px}h2{font-size:19px}p,small{color:#496478}
nav{display:flex;flex-wrap:wrap;gap:8px}a{color:#006658;text-decoration:underline}
nav a{background:#dcefea;padding:4px 10px;border-radius:6px;text-decoration:none}
section{background:white;padding:20px;border-radius:14px;margin:20px 0;scroll-margin:10px}
section a{float:right;font-size:13px}
h2,nav a{overflow-wrap:anywhere}
.row{display:grid;grid-template-columns:105px 1fr 115px 115px 82px 115px;
     gap:12px;align-items:center;padding:9px 0;border-top:1px solid #e5edf3;text-align:right}
.row b,.row span{text-align:left}
.bar,i{display:block;height:12px;background:#eef3f6;border-radius:4px}
i{background:#138075}.base i{background:#4968ad}
@media(max-width:860px){
body{font-size:14px}section{padding:14px}.head{display:none}
.row{grid-template-columns:repeat(2,minmax(0,1fr));gap:5px 12px;text-align:left;overflow-wrap:anywhere}
.row div:before{content:attr(data-label) " ";display:block;color:#496478;font-size:12px}
}
</style>
<body id="top"><h1>稀疏集合基准对比</h1>
<p>每组最长条代表该组最大的中位耗时，条越短耗时越少。倍速为 FlatSparse 中位耗时除以当前方法中位耗时。
逻辑索引大小按 1 KiB = 1,024 字节换算。</p>
"""


def card(index, title, mode, rows):
    base = rows["FlatSparse"]
    longest = max(float(row["median_us"]) for row in rows.values())
    counts = f'A = {int(base["a"]):,}'
    if mode == "churn":
        counts += f' · 每批替换 {int(base["batch"]):,} · 命中不适用'
    else:
        counts += f' · B = {int(base["b"]):,} · C = {int(base["c"]):,}'
        counts += f' · 命中 {int(base["hits"]):,}'
    labels = ("中位数 μs", "P90 μs", "相对倍速", "逻辑索引 KiB")
    parts = [
        f'<section id="g{index}"><a href="#top">回到顶部 ↑</a><h2>{title}</h2>',
        f'<p>全集 N = {int(base["universe"]):,} · {counts}</p>',
        '<small class="row head"><b>方法</b><span>中位耗时</span>'
        + "".join(f"<div>{label}</div>" for label in labels) + "</small>",
    ]
    for method in METHODS:
        row = rows[method]
        median = float(row["median_us"])
        ratio = float(base["median_us"]) / median
        values = (f"{median:,.3f}", f'{float(row["p90_us"]):,.3f}',
                  f"{ratio:.2f}×", f'{int(row["bytes"]) / 1024:,.2f}')
        style = "base" if method == "FlatSparse" else ""
        parts.append(
            f'<div class="row {style}"><b>{method}</b>'
            f'<span class="bar"><i style="width:{100 * median / longest:.4f}%"></i></span>'
            + "".join(f'<div data-label="{label}">{value}</div>'
                      for label, value in zip(labels, values)) + "</div>"
        )
    return "\n".join(parts) + "</section>"


def main(source, destination):
    groups = {}
    with open(source, encoding="utf-8-sig", newline="") as stream:
        for row in csv.DictReader(stream):
            key = row["scenario"], row["mode"]
            rows = groups.setdefault(key, {})
            method = row["method"]
            if method in rows or float(row["median_us"]) <= 0:
                raise ValueError(f"{key} 的 {method} 重复或中位耗时无效")
            rows[method] = row
    if not groups:
        raise ValueError("没有基准数据")

    links, cards = [], []
    for index, ((scenario, mode), rows) in enumerate(groups.items()):
        if rows.keys() != set(METHODS):
            raise ValueError(f"{scenario} / {mode} 方法列表异常：{list(rows)}")
        name = escape(scenario)
        if scenario in SCENARIOS:
            name = f"{SCENARIOS[scenario]}（{name}）"
        title = f"{name} · {MODES[mode]}"
        links.append(f'<a href="#g{index}">{title}</a>')
        cards.append(card(index, title, mode, rows))
    page = HEADER + "<nav>" + "".join(links) + "</nav>" + "\n".join(cards)
    Path(destination).write_text(page + "</body></html>\n", encoding="utf-8")


if __name__ == "__main__":
    main(*sys.argv[1:])
