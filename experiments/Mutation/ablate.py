"""在仓库外的独立副本中逐项关闭动态更新优化，以原版为同轮对照。"""

import argparse
import csv
import hashlib
import json
from pathlib import Path
import shutil
from statistics import median
import subprocess
import sys
import tempfile

sys.dont_write_bytecode = True
import paired
import run as mutation


ROOT = Path(__file__).resolve().parents[2]
WIDTH = 256
MODES = ("Full", "Delta")

# 每项仅替换两个唯一锚点之间的代码，保留原有通用路径。
EDITS = {
    "no_world_log": (
        "World.cs",
        "    internal bool TryGetChangedBlocks(long since, Span<int> destination, out int count)\n"
        "    {\n        count = 0;\n",
        "    }\n\n    private void RequireColumn(Column column)",
        "        return false;\n"),
    "no_snapshot_changes": (
        "Snapshot.cs",
        "    internal ReadOnlySpan<int> ChangesSince(Snapshot? previous) =>",
        "\n\n    /// <summary>构造本快照时的世界版本。</summary>",
        " [];"),
    "no_dense_copy": (
        "Columns.cs",
        "        var values = new T[ids.Length];\n        if (dense != null)\n        {\n",
        "                for (int i = 0; i < ids.Length; i++) values[i] = dense[ids[i]];",
        ""),
    "no_dense_rows": (
        "Query.cs",
        "        int start = block * world.BlockSize;\n",
        "        {\n            int row = 0;\n            for (int w = 0; w < words.Length; w++)",
        ""),
    "dictionary_projection": (
        "Snapshot.cs",
        "        firstSlot = fields[0].Slot;\n",
        "    }\n\n    internal int Position(Column column)",
        "        positions = new Dictionary<int, int>(length);\n"
        "        for (int i = 0; i < length; i++) positions.Add(fields[i].Slot, i);\n"),
}


def prepare(folder):
    control = folder / "control"
    for relative in ("src/SparseJoin", "experiments/Mutation"):
        target = control / relative
        target.mkdir(parents=True)
        for source in (ROOT / relative).iterdir():
            if source.is_file() and source.suffix in (".cs", ".csproj", ".props"):
                shutil.copyfile(source, target / source.name)
    shutil.copyfile(ROOT / "README.md", control / "README.md")
    for name, (filename, left, right, replacement) in EDITS.items():
        target = folder / name
        shutil.copytree(control, target)
        path = target / "src/SparseJoin" / filename
        text = path.read_text(encoding="utf-8")
        if text.count(left) != 1 or text.count(right) != 1:
            raise ValueError(f"{name} 的源码锚点不唯一或缺失")
        start = text.index(left) + len(left)
        end = text.index(right)
        if end <= start or text[start:end] == replacement:
            raise ValueError(f"{name} 的替换范围无效")
        original = text[start:end]
        if text.count(original) != 1:
            raise ValueError(f"{name} 的待替换代码必须恰好出现一次")
        path.write_text(text.replace(original, replacement), encoding="utf-8")

    dlls = {}
    for name in ("control", *EDITS):
        project = folder / name / "experiments/Mutation"
        subprocess.run(["dotnet", "build", "Mutation.csproj", "-c", "Release", "--nologo"],
                       cwd=project, check=True)
        dlls[name] = project / "bin/Release/net8.0/Mutation.dll"
    return dlls


def measure(out, dlls):
    config = {"variants": list(dlls), "modes": MODES, "width": WIDTH, "runs": mutation.RUNS,
              "entities": mutation.N, "events": mutation.EVENTS, "batches": mutation.BATCHES,
              "warmup_steps": 4, "measured_cycles": 3,
              "sha256": {name: {file: hashlib.sha256(dll.with_name(file).read_bytes()).hexdigest()
                                for file in ("Mutation.dll", "SparseJoin.dll")}
                         for name, dll in dlls.items()}}
    (out / "config.json").write_text(json.dumps(config, indent=2) + "\n", encoding="utf-8")
    expected = mutation.reference()
    cases = [(mode, name) for name in dlls for mode in MODES]
    groups = {}
    with (out / "raw.csv").open("x", encoding="utf-8", newline="") as raw_file, \
            (out / "processes.csv").open("x", encoding="utf-8", newline="") as process_file:
        raw, processes = csv.writer(raw_file), csv.writer(process_file)
        keys = ["run", "order", "variant", "mode", "width"]
        raw.writerow(keys + ["step", "k", "write_ns", "refresh_ns", "read_ns", "hits", "batch_checksum"])
        processes.writerow(keys + ["event", "reads", *(metric + "_ns" for metric in paired.METRICS)])
        for index in range(mutation.RUNS):
            for pos in range(len(cases)):
                mode, name = cases[(pos + 5 * index) % len(cases)]
                key = [index + 1, pos + 1, name, mode, WIDTH]
                print(f"{index + 1}/{mutation.RUNS} {name} {mode}", flush=True)
                command = ["dotnet", dlls[name], mode.lower(), str(WIDTH)]
                output = subprocess.check_output(command, text=True, encoding="utf-8")
                samples = {}
                for row, reads, times in mutation.validate(output, mode, expected):
                    raw.writerow([*key, *row])
                    step = row[0]
                    if step >= 4:
                        samples.setdefault((mutation.EVENTS[step % 4], reads), []).append(times)
                for point, rows in samples.items():
                    times = tuple(map(median, zip(*rows)))
                    processes.writerow([*key, *point, *times])
                    for metric, value in zip(paired.METRICS, times):
                        group = groups.setdefault((mode, *point, metric), {})
                        group.setdefault(name, []).append(value)

    with (out / "summary.csv").open("x", encoding="utf-8", newline="") as file:
        writer = csv.writer(file)
        writer.writerow(["mode", "width", "event", "reads", "metric", "variant", "control_us",
                         "variant_us", "ratio", "control_wins", "paired_ratio_median", "runs"])
        for (mode, event, reads, metric), group in groups.items():
            control = group["control"]
            baseline = median(control)
            for name in EDITS:
                values = group[name]
                value = median(values)
                wins = sum(a < b for a, b in zip(control, values))
                ratios = [b / a for a, b in zip(control, values)]
                writer.writerow([mode, WIDTH, event, reads, metric, name, baseline / 1000, value / 1000,
                                 value / baseline, wins, median(ratios), len(values)])


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--out", type=Path, required=True)
    args = parser.parse_args()
    out = args.out.resolve()
    if out.is_relative_to(ROOT) or args.out.is_symlink() or out.exists():
        parser.error("--out 必须是仓库外尚不存在的新目录")
    out.mkdir(parents=True)
    with tempfile.TemporaryDirectory(dir=out) as staging:
        measure(out, prepare(Path(staging)))


if __name__ == "__main__":
    main()
