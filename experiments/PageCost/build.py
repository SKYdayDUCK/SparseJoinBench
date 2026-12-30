"""从同一份源码生成四组独立的 Native AOT 页成本对照。"""

import argparse
import hashlib
import json
from pathlib import Path
import re
import subprocess
from tempfile import TemporaryDirectory


ROOT = Path(__file__).resolve().parents[2]
LIB = Path("src/SparseJoin")
APP = Path("experiments/PageCost")
PROJECT = APP / "PageCost.csproj"
COLUMNS = LIB / "Columns.cs"

EQUAL = """            // 删除成员保留原槽字节。按原值恢复时只补成员数，不能写入共享数组。
            if (MemoryMarshal.AsBytes(page.Values.AsSpan(id & mask, 1)).SequenceEqual(
                MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref value, 1))))
            {
                if (!existing) page.Count++;
                return;
            }
"""
GAP = """            // ID 严格递增，首尾同页即可用页内偏移分段复制。
            if ((ids[0] >> shift) == (ids[^1] >> shift) &&
                TryCopyRuns(pages![ids[0] >> shift].Values!, ids[0] & mask, ids, values))
                return values;
"""


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--rid", required=True)
    parser.add_argument("--out", type=Path, required=True)
    args = parser.parse_args()
    if not re.fullmatch(r"[a-z0-9.]+(?:-[a-z0-9.]+)+", args.rid):
        parser.error("RID 格式无效")
    out = args.out.absolute()
    paths = [PROJECT, APP / "Program.cs"]
    paths.extend(p.relative_to(ROOT) for p in sorted((ROOT / LIB).iterdir())
                 if p.suffix in {".cs", ".csproj", ".props"} and p.is_file())
    sources = {path: (ROOT / path).read_bytes() for path in paths}
    original = sources[COLUMNS]
    # 按字节删除指定片段，保留原文件的换行、编码及其余内容。
    newline = b"\r\n" if b"\r\n" in original else b"\n"
    equal, gap = (s.encode().replace(b"\n", newline) for s in (EQUAL, GAP))
    for label, anchor in (("noequal", equal), ("nogap", gap)):
        if original.count(anchor) != 1:
            parser.error(f"Columns.cs 中 {label} 的锚点缺失或重复")

    publish = ["dotnet", "publish", PROJECT.as_posix(), "-c", "Release", "-f", "net8.0",
               "-r", args.rid, "--self-contained", "true", "-p:RuntimeFrameworkVersion=8.0.34",
               "-p:PublishAot=true", "-p:IlcInstructionSet=native"]
    entry = "PageCost.exe" if args.rid.startswith("win-") else "PageCost"
    builds = {}
    out.mkdir(parents=True, exist_ok=False)
    for name, remove in (("standard", ()), ("noequal", (equal,)),
                         ("nogap", (gap,)), ("neither", (equal, gap))):
        columns = original
        for anchor in remove:
            columns = columns.replace(anchor, b"")
        sources[COLUMNS] = columns
        with TemporaryDirectory() as temp:
            for path, data in sources.items():
                target = Path(temp) / path
                target.parent.mkdir(parents=True, exist_ok=True)
                target.write_bytes(data)
            subprocess.run([*publish, "-o", str(out / name)], cwd=temp, check=True)
        builds[name] = {
            "sources_sha256": {p.as_posix(): hashlib.sha256(data).hexdigest()
                               for p, data in sources.items()},
            "entry": f"{name}/{entry}",
            "entry_sha256": hashlib.sha256((out / name / entry).read_bytes()).hexdigest(),
        }
    manifest = {"rid": args.rid, "command": [*publish, "-o", "<out>/<variant>"], "builds": builds}
    (out / "builds.json").write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")


if __name__ == "__main__":
    main()
