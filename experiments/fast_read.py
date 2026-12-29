"""在四组固定输入上对比导入方式、计算内核与调度器，可选加入全部外部框架。"""

import argparse
import csv
import json
from pathlib import Path
import subprocess
import sys
import tempfile

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT))
import compare


def fast_read(args):
    dll = ROOT / "experiments/FastRead/bin/Release/net8.0/FastRead.dll"
    engines = [(compare.BASELINE, ["dotnet", compare.DLL, "--run"], [], None)]
    for mode in ("base", "wide", "pool", "both", "bulk"):
        suffix = [mode, str(args.workers), str(args.min_rows)]
        engines.append((f"Fast_{mode}", ["dotnet", dll], suffix, None))
    if args.external:
        engines.extend(compare.engine_commands(args)[1:])
    if args.check_only:
        compare.check_only(engines)
        return

    out = args.out
    if out.exists() or out.is_symlink():
        raise ValueError(f"输出路径已存在，拒绝复用：{out}")
    out.parent.mkdir(parents=True, exist_ok=True)
    official = (ROOT / "results/frameworks/SHA256SUMS").read_text(encoding="ascii")
    with tempfile.TemporaryDirectory(dir=out.parent, prefix=f".{out.name}-") as staging:
        pending = Path(staging)
        # 统一使用横评的进程轮换、逐批校验、中位数及 P90 统计。
        compare.compare(args, pending, engines)
        if (pending / "SHA256SUMS").read_text(encoding="ascii") != official:
            raise ValueError("生成的输入与 results/frameworks/SHA256SUMS 不一致")
        config = {"workers": args.workers, "min_rows": args.min_rows, "external": args.external,
                  "block_size": 65536, "runs": args.runs}
        with (pending / "config.json").open("x", encoding="utf-8") as file:
            json.dump(config, file, indent=2)
            file.write("\n")
        pending.rename(out)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--out", type=Path, default=Path(".bench/fast-read"))
    parser.add_argument("--runs", type=compare.positive, default=5)
    parser.add_argument("--workers", type=compare.positive, default=16)
    parser.add_argument("--min-rows", type=compare.positive, default=8192)
    parser.add_argument("--check-only", action="store_true", help="仅验证临时边界样例，不发布结果")
    parser.add_argument("--external", action="store_true", help="加入原横评的十个外部实现")
    paths = ("entt", "flecs", "rust", "entitas", "entityx", "ark", "frent", "goke")
    for name in paths:
        parser.add_argument(f"--{name}")
    parser.add_argument("--node", default="node")
    parser.add_argument("--threads", type=compare.positive, default=16)
    options = parser.parse_args()
    if options.workers > 256:
        parser.error("--workers 不能超过 256")
    if options.external:
        missing = [f"--{name}" for name in paths if not getattr(options, name)]
        if missing:
            parser.error("--external 缺少路径参数 " + " ".join(missing))
    try:
        fast_read(options)
    except (ValueError, OSError, csv.Error, subprocess.CalledProcessError) as error:
        parser.exit(1, f"快速读取实验中止：{error}\n")
