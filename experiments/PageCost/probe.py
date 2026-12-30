"""私有页复制探测。四组均运行原版 PageCost standard 轨迹。"""

import argparse
import csv
from hashlib import sha256
import json
from pathlib import Path
import platform
from statistics import median
import subprocess
import sys
from tempfile import TemporaryDirectory


ANCHOR = b"page.Values = (T[])page.Values.Clone();"
VARIANTS = {
    "clone": ANCHOR,
    "toarray": b"page.Values = page.Values.AsSpan().ToArray();",
    "new": b"var copy = new T[page.Values.Length]; page.Values.AsSpan().CopyTo(copy); page.Values = copy;",
    "uninit": (b"var copy = GC.AllocateUninitializedArray<T>(page.Values.Length); "
               b"page.Values.AsSpan().CopyTo(copy); page.Values = copy;"),
}


def digest(path):
    return sha256(path.read_bytes()).hexdigest()


def write_json(path, data):
    path.write_text(json.dumps(data, indent=2) + "\n", encoding="utf-8")


def publish(repo, out, build, rid):
    paths = [build.PROJECT, build.APP / "Program.cs"]
    paths.extend(p.relative_to(repo) for p in sorted((repo / build.LIB).iterdir())
                 if p.suffix in {".cs", ".csproj", ".props"} and p.is_file())
    sources = {p: (repo / p).read_bytes() for p in paths}
    original = sources[build.COLUMNS]
    if original.count(ANCHOR) != 1:
        raise ValueError("Columns.cs 中克隆锚点缺失或重复")
    command = ["dotnet", "publish", build.PROJECT.as_posix(), "-c", "Release", "-f", "net8.0",
               "-r", rid, "--self-contained", "true", "-p:RuntimeFrameworkVersion=8.0.34",
               "-p:PublishAot=true", "-p:IlcInstructionSet=native"]
    builds = {}
    for name, replacement in VARIANTS.items():
        print("publish", name, flush=True)
        sources[build.COLUMNS] = original.replace(ANCHOR, replacement)
        with TemporaryDirectory() as temp:
            for path, data in sources.items():
                target = Path(temp) / path
                target.parent.mkdir(parents=True, exist_ok=True)
                target.write_bytes(data)
            subprocess.run([*command, "-o", str(out / name)], cwd=temp, check=True)
        entry = f"{name}/PageCost.exe"
        builds[name] = {
            "sources_sha256": {p.as_posix(): sha256(data).hexdigest() for p, data in sources.items()},
            "entry": entry, "entry_sha256": digest(out / entry),
        }
    write_json(out / "builds.json", {"rid": rid, "command": [*command, "-o", "<out>/<variant>"],
                                     "builds": builds})
    return builds


def paired(raw):
    # 与 PageCost 一致，后三个周期先按进程、步骤、指标取中位数，再按同轮配对。
    samples = {}
    for run, order, name, mode, cycle, step, write, refresh, allocated, *_ in raw[1:]:
        key = ("first" if cycle == 0 else "steady", step, name, run)
        samples.setdefault(key, []).append((write, refresh, write + refresh, allocated))
    values = {key: tuple(map(median, zip(*rows))) for key, rows in samples.items()}
    table = [["variant", "stage", "step", "metric", "clone_median", "variant_median",
              "wins", "ties", "losses"]]
    for name in list(VARIANTS)[1:]:
        for stage in ("first", "steady"):
            for step in range(8):
                for i, metric in enumerate(("write_ns", "refresh_ns", "total_ns", "write_bytes")):
                    base, candidate = [[values[stage, step, v, r][i] for r in range(1, 17)]
                                       for v in ("clone", name)]
                    delta = [c - b for b, c in zip(base, candidate)]
                    table.append([name, stage, step, metric, median(base), median(candidate),
                                  sum(d < 0 for d in delta), delta.count(0), sum(d > 0 for d in delta)])
    return table


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--repo", type=Path, required=True)
    parser.add_argument("--out", type=Path, required=True)
    args = parser.parse_args()
    repo, out = args.repo.resolve(), args.out.resolve()
    if repo == out or repo in out.parents or args.out.is_symlink():
        parser.error("输出必须指向仓库外的新目录")
    rid = {"amd64": "win-x64", "x86_64": "win-x64", "arm64": "win-arm64"}.get(platform.machine().lower())
    if sys.platform != "win32" or not rid:
        parser.error("仅支持 Windows x64 或 arm64")
    sys.dont_write_bytecode = True
    sys.path.insert(0, str(repo / "experiments/PageCost"))
    import build
    import run

    out.mkdir(parents=True, exist_ok=False)
    scripts = [build, run, run.process_metrics, sys.modules["verify_current"]]
    inputs = {Path(m.__file__).relative_to(repo).as_posix(): digest(Path(m.__file__)) for m in scripts}
    inputs["probe.py"] = digest(Path(__file__))
    builds = publish(repo, out, build, rid)
    names = list(VARIANTS)
    order = [[names[(i + shift) % 4] for i in (0, 1, 3, 2)] for shift in range(4)] * 4
    config = dict(order=order, runs=len(order), cycles=4, entities=run.N, block_size=256,
                  workers=8, wait="Timed500", lookup="Adaptive", pre_read=True, rid=rid,
                  groups={n: dict(entry=n, mode="standard", page_size=256) for n in names},
                  inputs_sha256=inputs, baseline="clone", lower_is_better=True)
    write_json(out / "config.json", config)

    def execute(key, group):
        print(*key, flush=True)
        exe = out / builds[group["entry"]]["entry"]
        output, wall, cpu, peak = run.process_metrics.run([exe, group["mode"]], None)
        return list(csv.reader(output.splitlines(), strict=True)), wall, cpu, peak

    # 仅替换本进程的分组名称。compute 沿用原始表头、reference、validate 和两级中位数。
    run.ENGINES = names
    tables = run.compute(config, execute)
    for build_info in builds.values():
        if digest(out / build_info["entry"]) != build_info["entry_sha256"]:
            raise ValueError("采集前后入口摘要变化")
    tables["paired.csv"] = paired(tables["raw.csv"])
    for name, rows in tables.items():
        with (out / name).open("x", encoding="utf-8", newline="") as file:
            csv.writer(file).writerows(rows)
    write_json(out / "outputs.json", {p.relative_to(out).as_posix(): digest(p)
                                      for p in sorted(out.rglob("*")) if p.is_file()})


if __name__ == "__main__":
    main()
