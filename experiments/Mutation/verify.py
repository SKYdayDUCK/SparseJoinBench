"""离线回放动态实验。校验记录内部一致性，不能由摘要推断上游程序身份。"""

import argparse
from contextlib import redirect_stdout
import csv
import io
import json
import math
from pathlib import Path
import re
import sys
import tempfile
from types import SimpleNamespace
from unittest.mock import Mock, patch

sys.dont_write_bytecode = True
import ablate
import layout
import owner
import paired
import run as mutation


def table(path):
    with path.open(encoding="utf-8-sig", newline="") as file:
        return list(csv.reader(file, strict=True))


def check_hashes(actual, template):
    if isinstance(template, dict):
        if not isinstance(actual, dict) or actual.keys() != template.keys():
            raise ValueError("config.json 的 SHA256 清单缺失或多项")
        for key in template:
            check_hashes(actual[key], template[key])
    elif not isinstance(actual, str) or not re.fullmatch("[0-9a-f]{64}", actual):
        raise ValueError("config.json 中的 SHA256 格式错误")


def verify(folder, driver, expected, native=False, updates=False):
    raw = table(folder / "raw.csv")
    metrics = driver in (paired, owner, layout)
    processes = table(folder / "processes.csv") if metrics or driver is ablate else None
    prefix = 5 if driver in (paired, ablate) else 3
    count = 0

    def replay(command, *args, **kwargs):
        nonlocal count
        start = 1 + count * 48
        rows = raw[start:start + 48]
        count += 1
        if len(rows) != 48 or any(len(row) != prefix + 7 for row in rows):
            raise ValueError(f"raw.csv 第 {count} 个进程的批次不完整")
        # 还原被测程序的输出协议。原驱动独立生成顺序和主键，稍后逐行对照。
        label = rows[0][3 if prefix == 5 else 2]
        name = label.rstrip("0123456789")
        if updates:
            name = "Full" if label in layout.UPDATES else label
        elif name == "Live" or (driver is layout and name in ("Baseline", "Default", "Reuse")):
            name = "Full"
        output = "\n".join(",".join([name, *row[prefix:]]) for row in rows)
        if not metrics:
            return output
        if count >= len(processes) or len(processes[count]) != prefix + 3:
            raise ValueError(f"processes.csv 缺少第 {count} 个进程的指标")
        wall, cpu, peak = processes[count][prefix:]
        if not (0 < float(wall) < math.inf and 0 <= float(cpu) < math.inf and int(peak) > 0):
            raise ValueError(f"processes.csv 第 {count} 个进程的指标无效")
        return output, float(wall), float(cpu), int(peak)

    # 原驱动在聚合前读取二进制生成哈希。仅保留清单结构，离线不读取或执行任何产物。
    token = Mock()
    token.read_bytes.return_value = b""
    token.with_name.return_value = token
    token.resolve.return_value = token
    args = SimpleNamespace(widths=folder.name == "mutation-widths", runs=6, baseline=token,
                           candidate=token, dll=token, bevy=token, entt=token, flecs=token)
    if driver is layout:
        args.native = native
        args.updates = updates
        # 复用驱动的两版库差异检查，回放用不同占位内容生成清单模板。
        args.baseline = Mock()
        args.baseline.read_bytes.return_value = b"baseline"
        args.baseline.with_name.return_value = args.baseline
    hook = "process_metrics" if metrics else "subprocess"
    with tempfile.TemporaryDirectory() as staging:
        out = Path(staging)
        with patch.object(driver, hook, SimpleNamespace(check_output=replay, run=replay)), \
                patch.object(mutation, "DLL", token), patch.object(mutation, "reference", lambda: expected), \
                redirect_stdout(io.StringIO()):
            if driver is ablate:
                ablate.measure(out, dict.fromkeys(("control", *ablate.EDITS), token))
            else:
                driver.measure(args, out)

        config = json.loads((folder / "config.json").read_text(encoding="utf-8-sig"))
        template = json.loads((out / "config.json").read_text(encoding="utf-8"))
        if not isinstance(config, dict) or "sha256" not in config:
            raise ValueError("config.json 缺少 SHA256 清单")
        hashes = config.pop("sha256")
        check_hashes(hashes, template.pop("sha256"))
        if driver is layout:
            artifact = "Mutation" if native else "SparseJoin.dll"
            if hashes[f"baseline/{artifact}"] == hashes[f"current/{artifact}"]:
                raise ValueError(f"layout 基线与当前 {artifact} 哈希相同")
        if config != template:
            raise ValueError("config.json 与实验协议不一致")
        tables = {"raw.csv": raw, "summary.csv": table(folder / "summary.csv")}
        if processes is not None:
            tables["processes.csv"] = processes
        for filename, actual in tables.items():
            computed = table(out / filename)
            if len(actual) != len(computed):
                raise ValueError(f"{filename} 应有 {len(computed)} 行，实际 {len(actual)} 行（含表头）")
            for line, (a, b) in enumerate(zip(actual, computed), 1):
                if a != b:
                    raise ValueError(f"{filename} 第 {line} 行与重算结果不符")
    return {"processes": count, "batches": count * 48, "summary_rows": len(tables["summary.csv"]) - 1}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--root", type=Path, default=Path("results/revision"))
    parser.add_argument("--owner", action="store_true", help="额外核验 owner 目录")
    parser.add_argument("--layout", action="store_true", help="额外核验 layout 目录")
    parser.add_argument("--layout-native", action="store_true", help="额外核验 layout-native 目录")
    parser.add_argument("--updates", action="store_true", help="额外核验 updates 目录")
    parser.add_argument("--updates-native", action="store_true", help="额外核验 updates-native 目录")
    args = parser.parse_args()
    groups = {"mutation": mutation, "mutation-widths": mutation, "paired": paired, "ablation-256": ablate}
    if args.owner:
        groups["owner"] = owner
    if args.layout:
        groups["layout"] = layout
    if args.layout_native:
        groups["layout-native"] = layout
    if args.updates:
        groups["updates"] = layout
    if args.updates_native:
        groups["updates-native"] = layout
    expected = mutation.reference()
    result = {}
    for name, driver in groups.items():
        try:
            result[name] = verify(args.root / name, driver, expected, native=name.endswith("-native"),
                                  updates=name in ("updates", "updates-native"))
        except (OSError, ValueError, csv.Error) as error:
            parser.exit(1, f"{name} 核验失败：{error}\n")
    print(json.dumps({"verified": result, "upstream_identity_verified": False}))


if __name__ == "__main__":
    main()
