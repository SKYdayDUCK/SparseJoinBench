"""在相同输入与计时协议下，对比原始固定三列查询与 SparseJoin 库。"""

import argparse
import csv
from pathlib import Path
import subprocess
import sys
import tempfile

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT))
import compare


def bridge(args):
    out = args.out
    if out.exists() or out.is_symlink():
        raise ValueError(f"输出路径已存在，拒绝复用：{out}")
    out.parent.mkdir(parents=True, exist_ok=True)
    official = (ROOT / "results/frameworks/SHA256SUMS").read_text(encoding="ascii")
    dll = ROOT / "experiments/Bridge/bin/Release/net8.0/Bridge.dll"
    engines = [
        (compare.BASELINE, ["dotnet", compare.DLL, "--run"], [], None),
        ("SparseJoin", ["dotnet", dll], [], None),
        ("SparseJoin_8192", ["dotnet", dll], ["8192"], None),
        ("SparseJoin_65536", ["dotnet", dll], ["65536"], None),
    ]
    with tempfile.TemporaryDirectory(dir=out.parent, prefix=f".{out.name}-") as staging:
        pending = Path(staging)
        # 复用横评的生成、进程轮换、逐批校验及分层统计。仅在四份输入一致时发布。
        compare.compare(args, pending, engines)
        if (pending / "SHA256SUMS").read_text(encoding="ascii") != official:
            raise ValueError("生成的输入与 results/frameworks/SHA256SUMS 不一致")
        pending.rename(out)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--out", required=True, type=Path)
    parser.add_argument("--runs", type=compare.positive, default=5)
    try:
        bridge(parser.parse_args())
    except (ValueError, OSError, csv.Error, subprocess.CalledProcessError) as error:
        parser.exit(1, f"桥接实验中止：{error}\n")
