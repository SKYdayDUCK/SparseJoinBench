from pathlib import Path
import subprocess
import sys
import tempfile
import unittest

from compare import validate
from report import REQUIRED


class CompareTests(unittest.TestCase):
    def test_report_preserves_existing_files_and_links(self):
        with tempfile.TemporaryDirectory() as root:
            summary = Path(root) / "summary.csv"
            data = "scenario,engine,hits,median_us\n" + "".join(
                f"{scenario},{engine},1,2\n" for scenario in ("small", "random") for engine in REQUIRED
            )
            summary.write_bytes(data.encode())
            existing = Path(root) / "report.svg"
            existing.write_bytes(b"previous chart")
            for kind in ("existing", "input", "hardlink", "symlink"):
                with self.subTest(kind=kind):
                    out = existing if kind == "existing" else summary
                    if kind in ("hardlink", "symlink"):
                        out = Path(root) / kind
                        try:
                            if kind == "hardlink":
                                out.hardlink_to(summary)
                            else:
                                out.symlink_to(summary)
                        except OSError as error:
                            self.skipTest(str(error))
                    result = subprocess.run(
                        [sys.executable, "-X", "utf8", Path(__file__).with_name("report.py"), summary, out],
                        capture_output=True, encoding="utf-8",
                    )
                    self.assertEqual(result.returncode, 1)
                    self.assertIn("拒绝覆盖", result.stderr)
                    self.assertEqual(existing.read_bytes(), b"previous chart")
                    self.assertEqual(summary.read_bytes(), data.encode())
                    if kind in ("hardlink", "symlink"):
                        self.assertTrue(out.samefile(summary))

    def test_zero_time_only_allowed_in_correctness_checks(self):
        for build, batch in [(100, 0), (0, 40), (-1, 40), (100, -1)]:
            with self.subTest(build=build, batch=batch):
                output = "\n".join(f"Ark,{build},0,{i},{batch},128,0" for i in range(15))
                args = (output, "Ark", (0, 0), 128, "fixture")
                with self.assertRaises(ValueError):
                    validate(*args)
                if min(build, batch) < 0:
                    with self.assertRaises(ValueError):
                        validate(*args, check_only=True)
                else:
                    validate(*args, check_only=True)

    def test_signed_batch_checksum(self):
        for single, batch in [(2**63 - 1, -2), (-2**63 + 1, 2), (-7, -14)]:
            with self.subTest(single=single):
                output = "\n".join(f"Bevy,100,3,{i},40,2,{batch}" for i in range(15))
                samples = validate(output, "Bevy", (3, single), 2, "fixture")
                self.assertEqual(len(samples), 15)
                self.assertEqual(samples[-1][-1], batch)

    def test_reject_inconsistent_samples(self):
        lines = [f"Bevy,100,3,{i},40,2,-14" for i in range(15)]
        for bad in [
            "Specs,100,3,14,40,2,-14",  # 引擎不符
            "Bevy,100,3,13,40,2,-14",   # 重复轮次
            "Bevy,100,3,14,40,1,-14",   # 迭代数不符
            "Bevy,100,4,14,40,2,-14",   # 命中数不符
            "Bevy,100,3,14,40,2,14",    # 校验和不符
            "Bevy,101,3,14,40,2,-14",   # 构建时间变化
            "Bevy,100,3,14,-1,2,-14",   # 负耗时
            "Bevy,100,3,14,40,2",       # 缺字段
            "",                          # 少一行
        ]:
            with self.subTest(last=bad), self.assertRaisesRegex(ValueError, "fixture"):
                validate("\n".join(lines[:-1] + [bad]), "Bevy", (3, -7), 2, "fixture")

    def test_cli_preserves_existing_results(self):
        with tempfile.TemporaryDirectory() as root:
            out = Path(root) / "existing"
            out.mkdir()
            sentinel = out / "summary.csv"
            sentinel.write_bytes(b"previous results")
            result = subprocess.run(
                [sys.executable, "-X", "utf8", Path(__file__).with_name("compare.py"),
                 "--out", out, "--entt", "fake", "--rust", "fake", "--flecs", "fake",
                 "--entitas", "fake", "--entityx", "fake", "--ark", "fake", "--frent", "fake", "--goke", "fake"],
                capture_output=True, encoding="utf-8",
            )
            self.assertEqual(result.returncode, 1)
            self.assertIn("输出路径已存在", result.stderr)
            self.assertEqual(sentinel.read_bytes(), b"previous results")
            self.assertEqual(set(Path(root).rglob("*")), {out, sentinel})


if __name__ == "__main__":
    unittest.main()
