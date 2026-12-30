"""用同一 PageCost 入口轮换采集四组页复用实验，或通过 --verify 离线重算。"""

import argparse
import hashlib
import json
from pathlib import Path
import re
import tempfile

import run


def protocol(digest):
    if not isinstance(digest, str) or not re.fullmatch("[0-9a-f]{64}", digest):
        raise ValueError("发布入口 SHA-256 格式错误")
    modes = ["standard", "reuse", "densex", "densez"]
    groups = {mode: dict(mode=mode, reuse_unchanged_pages=mode == "reuse",
                         page_sizes={"X": 0 if mode == "densex" else 256, "Y": 256,
                                     "Z": 0 if mode == "densez" else 256}) for mode in modes}
    order = [[modes[(i + shift) % 4] for i in (0, 1, 3, 2)] for shift in range(4)] * 4
    return dict(engines=modes, groups=groups, runs=len(order), order=order, cycles=4,
                entities=run.N, block_size=256, workers=8, wait="Timed500", min_rows_per_worker=8192,
                lookup="Adaptive", refresh="Adaptive", pre_read=True, share_columns=True,
                share_source_pages=True, share_generation_vectors=True, reuse_previous_layout=True,
                sha256=digest)


def measure(exe, out):
    config = protocol(hashlib.sha256(exe.read_bytes()).hexdigest())
    tables = run.compute(config, lambda key, group: run.execute_mode(key, exe, group["mode"]))
    if hashlib.sha256(exe.read_bytes()).hexdigest() != config["sha256"]:
        raise ValueError("采集前后入口摘要变化")
    run.write_tables(out, config, tables)


def main():
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument("--exe", type=Path)
    parser.add_argument("--out", type=Path)
    parser.add_argument("--verify", type=Path)
    args = parser.parse_args()
    if args.verify:
        if args.exe or args.out:
            parser.error("离线核验仅需 --verify DIR")
        recorded = json.loads((args.verify / "config.json").read_text("utf-8-sig"),
                              object_pairs_hook=run.unique_dict)
        run.verify_tables(args.verify, recorded, protocol(recorded["sha256"]))
        return
    if not args.exe or not args.exe.is_file() or not args.out or args.out.exists() or args.out.is_symlink():
        parser.error("采集需要 --exe 指向发布入口，--out 指向尚未存在的目录")
    args.out.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=args.out.parent, prefix=f".{args.out.name}-") as staging:
        pending = Path(staging)
        measure(args.exe.resolve(), pending)
        pending.rename(args.out)


if __name__ == "__main__":
    main()
