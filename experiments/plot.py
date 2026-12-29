"""从消融汇总表绘制五列交集的缓存耗时对照图。"""

import argparse
import csv
import math
from pathlib import Path
from xml.etree import ElementTree as ET


PANELS = (
    (2097152, "none", "完整生命周期", "每周期新建查询，包含缓存创建、计数与释放",
     [(f"lifetime5_{n}", f"每周期计数 {n} 次") for n in (1, 8, 64)]),
    (1048576, "direct", "相同的 1% 实体变更", "缓存已预热，仅计时变更后的一次计数，不含写入",
     [("count_structure_clustered", "集中移除组件"),
      ("count_structure_random", "随机移除组件"),
      ("count_value_random", "随机修改数值")]),
)


def read_pairs(path):
    rows = {}
    with path.open(encoding="utf-8-sig", newline="") as source:
        reader = csv.DictReader(source, strict=True)
        fields = reader.fieldnames or []
        required = {"group", "size", "variant", "median_us"}
        if len(set(fields)) != len(fields) or not required.issubset(fields):
            raise ValueError("CSV 表头缺少必需列或存在重复列")
        for row in reader:
            if None in row or not all(row.get(key) for key in required):
                raise ValueError(f"第 {reader.line_num} 行字段不完整")
            key = row["group"], int(row["size"]), row["variant"]
            if key in rows:
                raise ValueError(f"重复的实验记录 {key}")
            time = float(row["median_us"])
            if not math.isfinite(time) or time <= 0:
                raise ValueError(f"{key} 的 median_us 必须为有限正数")
            rows[key] = time

    pairs = {}
    for size, baseline, _, _, cases in PANELS:
        for group, _ in cases:
            for variant in (baseline, "cached"):
                if (group, size, variant) not in rows:
                    raise ValueError(f"缺少实验记录 {group} / {size} / {variant}")
            pairs[group] = rows[group, size, baseline], rows[group, size, "cached"]
    return pairs


def render(pairs):
    ink, muted = "#15283d", "#445970"
    direct, cached, slower = "#647892", "#00796b", "#ac3d19"
    svg = ET.Element("svg", xmlns="http://www.w3.org/2000/svg", width="960", height="674",
                     viewBox="0 0 960 674", role="img", attrib={"aria-labelledby": "title desc"})
    ET.SubElement(svg, "title", id="title").text = "五列交集缓存的耗时对比"
    ET.SubElement(svg, "desc", id="desc").text = "各行单独缩放，短条耗时更少。数值为中位耗时，单位为微秒。"
    ET.SubElement(svg, "style").text = (
        'text{font-family:Inter,"Noto Sans CJK SC","Microsoft YaHei","PingFang SC",sans-serif;'
        'font-variant-numeric:tabular-nums}'
    )

    def rect(x, y, width, height, color, radius=0):
        ET.SubElement(svg, "rect", x=str(x), y=str(y), width=f"{width:.3f}", height=str(height),
                      fill=color, rx=str(radius))

    def text(x, y, value, size=16, color=ink, weight=400, anchor="start"):
        ET.SubElement(svg, "text", x=str(x), y=str(y), fill=color, attrib={
            "font-size": str(size), "font-weight": str(weight), "text-anchor": anchor,
        }).text = value

    rect(0, 0, 960, 674, "#f1f5f9")
    text(32, 43, "五列交集缓存的耗时对比", 28, weight=700)
    text(33, 75, "中位耗时（μs）   ·   每行单独缩放，条越短越快   ·   变化率以不缓存为基准", 15, muted)
    for x, label, color in ((685, "上条  不缓存", direct), (820, "下条  缓存", cached)):
        rect(x, 33, 20, 9, color, 3)
        text(x + 28, 43, label, 15, color, 600)

    for section, (size, _, title, detail, cases) in enumerate(PANELS):
        top = 98 + section * 287
        rect(18, top, 924, 270, "#ffffff", 14)
        text(39, top + 34, title, 21, weight=700)
        text(920, top + 33, f"ID 范围大小  {size:,}", 15, muted, anchor="end")
        text(39, top + 60, detail, 15, muted)
        for x, label, color in ((611, "不缓存", direct), (742, "缓存", cached), (920, "缓存耗时变化", muted)):
            text(x, top + 88, label, 15, color, 600, "end")

        for i, (group, label) in enumerate(cases):
            base, active = pairs[group]
            y = top + 126 + 55 * i
            rect(39, y - 27, 881, 1, "#dce5ec")
            text(39, y + 6, label, 16, weight=500)
            for value, offset, x, color in ((base, -12, 611, direct), (active, 3, 742, cached)):
                rect(198, y + offset, value / max(base, active) * 284, 9, color, 3)
                number = f"{value:,.2f}" if 0.01 <= value < 1e6 else f"{value:.3g}"
                text(x, y + 6, number, 17, ink, 500, "end")
            change = (active - base) / base * 100
            if not math.isfinite(change):
                raise ValueError(f"{group} 的耗时变化率超出可表示范围")
            direction = "增加" if change > 0 else "减少"
            delta = f"{abs(change):.1f}%" if 0.1 <= abs(change) < 1e5 else f"{abs(change):.2g}%"
            text(920, y + 6, f"{direction} {delta}" if change else "持平",
                 17, slower if change > 0 else cached if change < 0 else muted, 700, "end")
    return ET.ElementTree(svg)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("summary", type=Path)
    parser.add_argument("output", type=Path)
    args = parser.parse_args()
    try:
        chart = render(read_pairs(args.summary))
        with args.output.open("xb") as output:
            chart.write(output, encoding="utf-8", xml_declaration=True)
    except (OSError, ValueError, csv.Error) as error:
        parser.error(str(error))


if __name__ == "__main__":
    main()
