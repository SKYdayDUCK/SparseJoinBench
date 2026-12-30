"""在临时副本中检查计时、刷新载荷及跨实验身份，保留仓库原始记录。"""

import csv
from pathlib import Path
import shutil
import sys
import tempfile
import unittest

sys.dont_write_bytecode = True
HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
import field
import four
import layout
import verify

sys.path.insert(0, str(HERE.parent))
from GapLayout import paired
from GapLayout import run as gap


RESULTS = HERE.parents[1] / "results" / "revision"


class ReleaseTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)

    def test_three_batches_share_one_write_and_refresh(self):
        # 每段 1 ms。80 段加 1 ms 就绪，外层墙钟保留 1 微秒舍入差。
        raw = verify.table(RESULTS / "field-gaps" / "raw.csv")[1:49]
        output = "\n".join(",".join(["Full", *r[3:5], *(["1000000"] * 3), *r[8:]]) for r in raw)
        layout.collect(self.root, ["Default"], [["Default"]], (),
                       lambda _: (output, 80.999, 100, 1000000, 1000000, 4000000))

    def test_field_rejects_impossible_nonmedian_batch(self):
        folder = shutil.copytree(RESULTS / "field-gaps", self.root / "field")
        raw = verify.table(folder / "raw.csv")
        # 此批已是该进程三个稳态循环中的最大值，增大后不改变中位数。
        row = next(row for row in raw if row[:5] == ["1", "1", "Default", "8", "64"])
        row[7] = "200000000"
        with (folder / "raw.csv").open("w", newline="", encoding="utf-8") as file:
            csv.writer(file).writerows(raw)
        with self.assertRaisesRegex(ValueError, "超出进程墙钟"):
            field.replay(folder)

    def test_ready_counts_towards_wall(self):
        folder = shutil.copytree(RESULTS / "four-budget", self.root / "four")
        trace = verify.table(folder / "trace.csv")
        wall = float(verify.table(folder / "processes.csv")[1][3])
        # 保持首批相对就绪的耗时不变，但留给其余 47 批的时间仅一毫秒。
        shift = round(wall * 1e6) - 1000000 - int(trace[1][9])
        for column in (8, 9):
            trace[1][column] = str(int(trace[1][column]) + shift)
        with (folder / "trace.csv").open("w", newline="", encoding="utf-8") as file:
            csv.writer(file).writerows(trace)
        with self.assertRaisesRegex(ValueError, "超出进程墙钟"):
            four.replay(folder)

    def test_explicit_ids_require_more_than_three_columns(self):
        folder = shutil.copytree(RESULTS / "gap-sharing", self.root / "gap")
        raw = verify.table(folder / "raw.csv")
        row = next(row for row in raw if row[2:5] == ["contiguous", "4096", "center"])
        row[7] = str(12 * int(row[11]))
        with (folder / "raw.csv").open("w", newline="", encoding="utf-8") as file:
            csv.writer(file).writerows(raw)
        with self.assertRaisesRegex(ValueError, "刷新分配不足"):
            gap.verify(folder)

    def test_comparisons_require_distinct_candidates_and_common_baseline(self):
        for name in ("gap-sharing", *paired.COLD):
            (self.root / name).mkdir()
            shutil.copyfile(RESULTS / name / "config.json", self.root / name / "config.json")
        paired.check_inputs(self.root)
        target = self.root / "cold-pool" / "config.json"
        shutil.copyfile(RESULTS / "cold-queue" / "config.json", target)
        with self.assertRaisesRegex(ValueError, "候选入口重复"):
            paired.check_inputs(self.root)
        shutil.copyfile(RESULTS / "gap-final" / "config.json", target)
        with self.assertRaisesRegex(ValueError, "基线不一致"):
            paired.check_inputs(self.root)


if __name__ == "__main__":
    unittest.main()
