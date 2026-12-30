"""离线汇总每个进程的计时，定位首步之后最慢的单读端到端步骤和最慢的 64 次读取整批。"""

import argparse
import csv
import json
from pathlib import Path
import sys

sys.dont_write_bytecode = True
import field
import verify


def tails(root):
    field.replay(root)
    if json.loads((root / "config.json").read_text(encoding="utf-8-sig"))["runs"] != 12:
        raise ValueError("仅接受 12 轮正式实验")
    processes = verify.table(root / "processes.csv")
    raw = iter(verify.table(root / "raw.csv")[1:])
    rows = [[*processes[0], "sum_write_ns", "sum_refresh_ns", "sum_read_ns", "step0_k1_total_ns",
             "max_steps1_15_k1_total_ns", "max_steps1_15_k1_step", "max_batch64_read_ns", "max_batch64_step"]]
    for process in processes[1:]:
        sum_write = sum_refresh = sum_read = 0
        totals, batches = [], []
        # 回放已核对进程顺序和每步的 1、8、64 三批，写入和刷新仅计一次。
        for _ in range(48):
            k, write, refresh, read = map(int, next(raw)[4:8])
            sum_read += read
            if k == 1:
                sum_write += write
                sum_refresh += refresh
                totals.append(write + refresh + read)
            elif k == 64:
                batches.append(read)
        slow = max(range(1, 16), key=totals.__getitem__)
        batch = max(range(16), key=batches.__getitem__)
        rows.append([*process, *map(str, (sum_write, sum_refresh, sum_read, totals[0],
                                         totals[slow], slow, batches[batch], batch))])
    return rows


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--root", type=Path, required=True)
    action = parser.add_mutually_exclusive_group(required=True)
    action.add_argument("--out", type=Path)
    action.add_argument("--verify", type=Path)
    args = parser.parse_args()
    rows = tails(args.root)
    if args.verify:
        if verify.table(args.verify) != rows:
            parser.error("进程计时表的表头、行序或内容与离线重算不符")
        print("进程计时核验通过，共 144 条")
    else:
        args.out.parent.mkdir(parents=True, exist_ok=True)
        with args.out.open("x", encoding="utf-8", newline="") as file:
            csv.writer(file).writerows(rows)


if __name__ == "__main__":
    main()
