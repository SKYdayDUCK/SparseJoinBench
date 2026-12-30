"""在仓库外的新目录保存 .NET 8 可移植性检查结果。"""

import argparse
import hashlib
import json
import os
from pathlib import Path
import platform
import re
import shutil
import signal
import subprocess
import sys
import tempfile
import time


ROOT = Path(__file__).resolve().parents[1]
REFERENCE = ROOT / "results/frameworks"
ENV = dict(os.environ, DOTNET_CLI_TELEMETRY_OPTOUT="1", DOTNET_NOLOGO="1",
           DOTNET_CLI_UI_LANGUAGE="en-US", PYTHONUTF8="1")
for key in ("DOTNET_EnableHWIntrinsic", "COMPlus_EnableHWIntrinsic"):
    ENV.pop(key, None)


def cpu_model():
    try:
        if sys.platform.startswith("linux"):
            for line in Path("/proc/cpuinfo").read_text(errors="replace").splitlines():
                key, _, value = line.partition(":")
                if key.strip() in ("model name", "Hardware"):
                    return value.strip()
        elif sys.platform == "win32":
            import winreg
            with winreg.OpenKey(winreg.HKEY_LOCAL_MACHINE, r"HARDWARE\DESCRIPTION\System\CentralProcessor\0") as key:
                return winreg.QueryValueEx(key, "ProcessorNameString")[0].strip()
        elif sys.platform == "darwin":
            return subprocess.check_output(["sysctl", "-n", "machdep.cpu.brand_string"],
                                           text=True, timeout=10, stderr=subprocess.DEVNULL).strip()
    except (OSError, subprocess.SubprocessError):
        pass
    return platform.processor() or "unknown"


def verify_inputs(directory):
    expected = {}
    for line in (REFERENCE / "SHA256SUMS").read_text(encoding="ascii").splitlines():
        digest, name = line.split()
        if name in expected:
            raise ValueError("重复的 SHA256SUMS 条目")
        expected[name] = digest
    if set(expected) != {f"input/{s}.bin" for s in ("small", "sparse", "random", "sorted")}:
        raise ValueError("SHA256SUMS 输入名单不符")
    actual = {}
    for name in expected:
        digest = hashlib.sha256()
        with (directory / Path(name).name).open("rb") as file:
            for chunk in iter(lambda: file.read(1024 * 1024), b""):
                digest.update(chunk)
        actual[name] = digest.hexdigest()
    (directory.parent / "SHA256SUMS").write_text(
        "".join(f"{value}  {name}\n" for name, value in actual.items()), encoding="ascii")
    if actual != expected:
        raise ValueError("SHA256 不符：" + ", ".join(k for k in actual if actual[k] != expected[k]))
    generated = (directory / "reference.csv").read_text(encoding="utf-8-sig").splitlines()
    if generated != (REFERENCE / "reference.csv").read_text(encoding="utf-8-sig").splitlines():
        raise ValueError("reference.csv 内容不符")


class Report:
    def __init__(self, out):
        self.out = out
        self.logs = out / "logs"
        self.logs.mkdir()
        self.steps = {}
        self.info = {"os": platform.system(), "release": platform.release(),
                     "arch": platform.machine(), "cpu": cpu_model(), "logical_cpus": os.cpu_count(),
                     "dotnet": None, "git_sha": None, "git_clean": None}

    def clean(self, text):
        for path in (self.out, ROOT, Path.home()):
            text = text.replace(str(path), "<local>").replace(path.as_posix(), "<local>")
        text = re.sub(r"https?://[^\s]+", "<url>", text)
        return re.sub(r"(?i)(token|password|apikey|authorization)\s*[:=]\s*[^\r\n]*", r"\1=<hidden>", text)

    def record(self, name, status, code=None, detail="", elapsed=0):
        self.steps[name] = {"status": status, "returncode": code,
                            "seconds": round(elapsed, 3), "detail": self.clean(detail)}
        self.save()
        print(f"{name}: {status}", flush=True)

    def save(self, complete=False):
        ok = complete and all(v["status"] == "passed" for v in self.steps.values())
        data = {"environment": self.info, "steps": self.steps, "complete": complete, "ok": ok}
        (self.out / "status.json").write_text(json.dumps(data, ensure_ascii=False, indent=2), encoding="utf-8")
        return ok

    def run(self, name, command, *, timeout=300, env=ENV, metadata=False):
        start = time.monotonic()
        try:
            # 文件接收输出，超时时无需等待孙进程关闭继承的管道。
            with tempfile.TemporaryFile() as out, tempfile.TemporaryFile() as err:
                with subprocess.Popen(command, cwd=ROOT, env=env, stdout=out, stderr=err,
                                      start_new_session=os.name == "posix") as process:
                    try:
                        code = process.wait(timeout=timeout)
                        status = "passed" if code == 0 else "failed"
                    except subprocess.TimeoutExpired:
                        if os.name == "posix":
                            os.killpg(process.pid, signal.SIGKILL)
                        else:
                            process.kill()
                        code = process.wait()
                        status = "timeout"
                out.seek(0)
                err.seek(0)
                stdout, stderr = out.read(), err.read()
        except OSError as error:
            stdout, stderr, status, code = b"", str(error).encode(), "error", None
        text = stdout.decode("utf-8", errors="replace")
        errors = stderr.decode("utf-8", errors="replace")
        log = ("" if metadata else text) + "\n--- stderr ---\n" + errors
        (self.logs / f"{name}.log").write_text(self.clean(log), encoding="utf-8")
        detail = f"limit={timeout}s" if status == "timeout" else ""
        if name == "git_clean" and status == "passed":
            self.info["git_clean"] = not text.strip()
            if not self.info["git_clean"]:
                status, detail = "failed", "工作树有未提交的改动或未跟踪文件"
        self.record(name, status, code, detail, time.monotonic() - start)
        return (text, errors) if status == "passed" else None

    def environment(self):
        for key, command in [
            ("git_clean", ["git", "--no-optional-locks", "status", "--porcelain", "--untracked-files=normal"]),
            ("git_sha", ["git", "--no-optional-locks", "rev-parse", "HEAD"]),
            ("dotnet", ["dotnet", "--version"])
        ]:
            result = self.run(key, command, timeout=30, metadata=True)
            if result is not None and key != "git_clean":
                value = result[0].strip()
                if key == "dotnet" and value:
                    value = value.splitlines()[-1]
                if re.fullmatch(r"[0-9a-f]{40,64}" if key == "git_sha" else r"\d+\.\d+\.\d+[\w.+-]*", value):
                    self.info[key] = value
                else:
                    self.record(key, "failed", 0, "无法解析版本")
        self.save()

    def build(self, project):
        return self.run(f"build-{Path(project).name}", ["dotnet", "build", "-c", "Release", project])

    def package_consumer(self):
        source = self.out / "packages"
        # 新版 SDK 可能按需下载 net8.0 引用包和宿主包。只复用本次 QuickStart 还原锁定的 SDK 包。
        try:
            assets = json.loads((ROOT / "samples/QuickStart/obj/project.assets.json").read_text("utf-8-sig"))
            framework = assets["project"]["frameworks"]["net8.0"]
            copied = []
            for dependency in framework.get("downloadDependencies", []):
                name = dependency["name"].lower()
                if not re.fullmatch(r"microsoft\.(?:(?:netcore|aspnetcore|windowsdesktop)\.app\.ref|"
                                    r"netcore\.app\.host\.[a-z0-9]+(?:[.-][a-z0-9]+)*-[a-z0-9]+)", name):
                    continue
                exact = re.fullmatch(r"\[(8\.0\.[0-9]+)(?:,\s*\1)?\]", dependency["version"])
                if not exact:
                    raise ValueError(f"{name} 未锁定到单个 net8.0 版本")
                version = exact[1]
                filename = f"{name}.{version}.nupkg"
                for directory in assets["packageFolders"]:
                    folder = Path(directory)
                    if not folder.is_absolute():
                        raise ValueError("SDK 缓存根目录必须为绝对路径")
                    package = folder / name / version / filename
                    if not package.is_file():
                        continue
                    if package.resolve(strict=True) != folder.resolve(strict=True) / name / version / filename:
                        raise ValueError(f"SDK 包路径与缓存目录不符：{filename}")
                    shutil.copyfile(package, source / filename)
                    copied.append(filename)
                    break
                else:
                    raise FileNotFoundError(f"本机缓存中缺少 SDK 包：{filename}")
        except (OSError, ValueError, KeyError, TypeError, AttributeError, RuntimeError) as error:
            self.record("consumer-sdk-packs", "failed", detail=str(error))
            self.record("consumer", "skipped", detail="SDK 包准备失败")
            return
        self.record("consumer-sdk-packs", "passed", detail=", ".join(copied) or "无需额外 SDK 包")
        consumer = self.out / "consumer"
        consumer.mkdir()
        shutil.copyfile(ROOT / "samples/QuickStart/Program.cs", consumer / "Program.cs")
        (consumer / "Consumer.csproj").write_text("""<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net8.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="SparseJoin" Version="[0.1.0]" />
  </ItemGroup>
</Project>
""", encoding="utf-8")
        # 不继承用户包源或回退目录，避免命中本机已有的同版本包。
        (consumer / "NuGet.Config").write_text("""<configuration>
  <packageSources><clear /><add key="local" value="../packages" /></packageSources>
  <fallbackPackageFolders><clear /></fallbackPackageFolders>
</configuration>
""", encoding="utf-8")
        cache = self.out / "nuget-cache"
        isolated = dict(NUGET_PACKAGES=str(cache), NUGET_HTTP_CACHE_PATH=str(self.out / "nuget-http"),
                        ImportDirectoryBuildProps="false", ImportDirectoryBuildTargets="false",
                        ImportDirectoryPackagesProps="false")
        remove = {key.casefold() for key in (*isolated, "RestoreSources", "RestoreAdditionalProjectSources",
                  "RestorePackagesPath", "RestoreFallbackFolders", "RestoreAdditionalProjectFallbackFolders",
                  "RestoreConfigFile", "NUGET_FALLBACK_PACKAGES")}
        env = {key: value for key, value in ENV.items() if key.casefold() not in remove}
        env.update(isolated)
        project = consumer / "Consumer.csproj"
        if not self.run("consumer-restore", ["dotnet", "restore", project, "--source", source,
                                            "--packages", cache, "--configfile", consumer / "NuGet.Config"],
                        env=env):
            self.record("consumer-package", "skipped", detail="本地包还原失败")
            self.record("consumer", "skipped", detail="本地包还原失败")
            return

        try:
            assets = json.loads((consumer / "obj/project.assets.json").read_text("utf-8-sig"))
            for label, paths, expected in (("包源", assets["project"]["restore"]["sources"], source),
                                           ("缓存", assets["packageFolders"], cache)):
                if (not isinstance(paths, dict) or len(paths) != 1 or
                        Path(next(iter(paths))).resolve(strict=True) != expected.resolve(strict=True)):
                    raise ValueError(f"还原使用的{label}必须仅为本轮目录")
            cached = cache / "sparsejoin/0.1.0/sparsejoin.0.1.0.nupkg"
            if cached.read_bytes() != (source / "SparseJoin.0.1.0.nupkg").read_bytes():
                raise ValueError("缓存包与本次打包产物内容不同")
        except (OSError, ValueError, KeyError, TypeError, RuntimeError) as error:
            self.record("consumer-package", "failed", detail=str(error))
            self.record("consumer", "skipped", detail="本地包来源或内容核验失败")
            return
        self.record("consumer-package", "passed", detail="唯一包源、独立缓存和包内容均与本次打包一致")
        self.run("consumer", ["dotnet", "run", "--project", project, "-c", "Release",
                              "--no-restore"], env=env)

    def gates(self, aot):
        if self.build("tests/SparseJoin.Tests"):
            command = ["dotnet", "tests/SparseJoin.Tests/bin/Release/net8.0/SparseJoin.Tests.dll"]
            self.run("tests", command)
            self.run("scalar", command, env=dict(ENV, DOTNET_EnableHWIntrinsic="0", COMPlus_EnableHWIntrinsic="0"))
        else:
            for name in ("tests", "scalar"):
                self.record(name, "skipped", detail="测试构建失败")
        jit = None
        quickstart_built = False
        for name in ("QuickStart", "Execution"):
            if self.build(f"samples/{name}"):
                result = self.run(name, ["dotnet", f"samples/{name}/bin/Release/net8.0/{name}.dll"])
                if name == "QuickStart":
                    quickstart_built = True
                    jit = result
            else:
                self.record(name, "skipped", detail="示例构建失败")
        packed = self.run("pack", ["dotnet", "pack", "src/SparseJoin", "-c", "Release", "-o", self.out / "packages"])
        if packed and quickstart_built:
            self.package_consumer()
        else:
            reason = "打包失败" if not packed else "QuickStart 构建失败"
            self.record("consumer-sdk-packs", "skipped", detail=reason)
            self.record("consumer", "skipped", detail=reason)
        if aot:
            dest = self.out / "aot"
            published = self.run("publish-aot", ["dotnet", "publish", "samples/QuickStart", "-c", "Release",
                                                "--use-current-runtime", "-p:PublishAot=true", "-o", dest], timeout=900)
            if published:
                native = self.run("native", [dest / ("QuickStart.exe" if os.name == "nt" else "QuickStart")])
                if jit and native:
                    same = native[0].splitlines() == jit[0].splitlines() and bool(jit[0].strip())
                    self.record("jit-vs-aot", "passed" if same else "failed", detail="" if same else "标准输出不一致")
                else:
                    self.record("jit-vs-aot", "skipped", detail="缺少可对照的成功输出")
            else:
                self.record("native", "skipped", detail="发布失败")

    def benchmarks(self):
        inputs = self.out / "input"
        ready = False
        if self.build("SparseJoinBench.csproj") and self.run(
            "generate", ["dotnet", "bin/Release/net8.0/SparseJoinBench.dll", "--generate", inputs]
        ):
            try:
                verify_inputs(inputs)
                self.record("input-verification", "passed")
                ready = True
            except (OSError, ValueError) as error:
                self.record("input-verification", "failed", detail=str(error))
        else:
            self.record("input-verification", "skipped", detail="生成器构建或运行失败")

        manifest = "results/revision/native-release/publish-manifest.json"
        if ready:
            self.run("verify-current", [sys.executable, "experiments/FastRead/verify_current.py",
                                        "results/revision/current-compare", "--input", inputs,
                                        "--publish-manifest", manifest])
        else:
            self.record("verify-current", "skipped", detail="正式输入未通过验证")
        self.run("verify-selectivity", [sys.executable, "experiments/FastRead/verify_selectivity.py",
                                        "results/revision/selectivity", "--publish-manifest", manifest])
        self.run("verify-selectivity-single", [sys.executable, "experiments/FastRead/verify_selectivity.py",
                                               "results/revision/selectivity-single"])

        for name in ("Counting", "Layout", "CompactLayout", "ExecutionPolicy", "BatchWait"):
            project = f"experiments/{name}"
            built = self.build(project)
            needs_input = name in ("ExecutionPolicy", "BatchWait")
            for mode in (("", "spin", "backends", "widths", "split") if name == "ExecutionPolicy" else ("",)):
                label = name + ("-" + mode if mode else "")
                dest = self.out / label
                if not built or (needs_input and not ready):
                    self.record(label, "skipped", detail="依赖的构建或输入验证失败")
                    continue
                if name == "Counting":
                    result = self.run(label, ["dotnet", f"{project}/bin/Release/net8.0/Counting.dll"])
                    if result:
                        try:
                            dest.mkdir()
                            for kind, data in zip(("raw", "summary"), result):
                                lines = data.splitlines()
                                (dest / f"{kind}.csv").write_text("\n".join(lines) + "\n", encoding="utf-8")
                                if len(lines) != (271 if kind == "raw" else 19):
                                    raise ValueError(f"Counting {kind} 行数不符")
                        except (OSError, ValueError) as error:
                            self.record("Counting-output", "failed", detail=str(error))
                    continue
                command = [sys.executable, f"{project}/run.py", "--out", dest]
                if needs_input:
                    command.extend(["--input", inputs])
                if mode:
                    command.extend(["--only", mode])
                self.run(label, command, timeout=1200)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--out", type=Path, required=True, help="仓库外的新输出目录")
    parser.add_argument("--bench", action="store_true", help="运行计数、存储布局及执行策略实验")
    parser.add_argument("--aot", action="store_true", help="按宿主 RID 发布并运行 QuickStart，核对 JIT 输出")
    args = parser.parse_args()
    if args.out.exists() or args.out.is_symlink():
        parser.error("输出路径已存在，拒绝覆盖")
    out = args.out.resolve()
    if ROOT in out.parents:
        parser.error("包消费验收需要仓库外的新输出目录")
    try:
        out.mkdir(parents=True)
    except OSError as error:
        parser.error(f"无法创建输出目录：{error.strerror}")
    report = Report(out)
    report.environment()
    report.gates(args.aot)
    if args.bench:
        report.benchmarks()
    return int(not report.save(complete=True))


if __name__ == "__main__":
    sys.exit(main())
