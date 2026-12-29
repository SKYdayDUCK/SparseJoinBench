# FastRead 发布对照

在仓库根目录运行，需要 Python 3、支持 .NET 8 的 SDK 和本机 Native AOT 构建工具。脚本根据 Windows、Linux（glibc）或 macOS 及 x64、arm64 自动选择本机 RID。请使用与主机架构一致的 Python、SDK 和工具链。默认发布自包含 JIT 和通用 Native AOT，均使用 .NET 8.0.34。输入目录已有 `small.bin`、`random.bin` 和 `reference.csv` 时跳过生成命令。

### Windows

安装 [Native AOT 构建工具](../../samples/QuickStart/README.md) 后执行以下命令。

```powershell
dotnet run -c Release --project SparseJoinBench.csproj -- --generate .bench/native-input
python experiments/FastRead/compare_publish.py .bench/native-input --out .bench/publish-results --runs 5
```

显式传入 `--local-isa` 会在 arm64 上追加 `native`，在 x64 上追加 `avx2` 和 `native`。x64 主机须先确认支持 AVX2 才能使用此选项。

```powershell
python experiments/FastRead/compare_publish.py .bench/native-input --out .bench/publish-local --runs 5 --local-isa
```

### Linux 和 macOS

Linux 需准备 clang 和 zlib 开发包，macOS 需准备 Xcode 命令行工具。以下命令默认只运行两种通用版本。

```bash
dotnet run -c Release --project SparseJoinBench.csproj -- --generate .bench/native-input
python3 experiments/FastRead/compare_publish.py .bench/native-input --out .bench/publish-results --runs 5
```

可选的本机专用对照会在 arm64 上追加 `native`。x64 主机须支持 AVX2，以下命令同时生成 AOT 横评需要的专用产物和配套回执。

```bash
python3 experiments/FastRead/compare_publish.py .bench/native-input --out .bench/publish-local --runs 5 --local-isa
```

### 发布产物和计时

每次运行都会新建并打印 `experiments/FastRead/bin/publish-compare-<随机后缀>/`。各版本的可执行文件位于该目录下的 `<版本>/FastRead`，Windows 文件名为 `FastRead.exe`。重跑时请给 `--out` 指定新的结果目录。脚本保留旧产物，体积只统计本次发布的对应版本。

发布成功后，结果目录中的 `publish-manifest.json` 记录各版本可执行文件的 SHA256、发布参数、目标平台、目标框架、SDK 和运行时版本，不含本机路径。旧结果保持原样。

脚本每轮轮换场景和版本顺序，每个组合启动一个新进程，参数固定为 `bulk 16 8192`，每批 small 查询 128 次、random 查询 1 次。每个进程先预热 3 批，再采样 15 批。脚本逐批核对命中数和按有符号 64 位整数回绕的批次校验和。

`samples.csv` 保留 FastRead 的七列原始数据，并标注运行轮次、顺序、场景、版本和整次进程耗时。`summary.csv` 按场景和版本汇总。

| 列 | 口径 |
| --- | --- |
| `process_ms` | 从发起进程到退出并读完输出的中位耗时，含运行时启动、读文件、构建、预热、采样与退出。该值无法单独衡量冷启动。 |
| `build_ms` | 进程内完成输入读取后，到导入、创建快照和构造工作线程组对象完成的中位耗时。按需创建线程的开销发生在后续预热中。 |
| `median_us` | 每批耗时除以迭代次数后，先取各进程的批次中位数，再对进程取中位数。 |
| `publish_bytes` | 各版本发布目录的文件总字节数，排除 `.pdb`、`.dbg` 和 `.dSYM` 调试符号。 |

## 与十个外部实现同批横评

从仓库根目录执行。先按[原横评](../../COMPARISON.md)准备十个外部实现，将 `--entt`、`--flecs`、`--rust`、`--entitas`、`--entityx`、`--ark`、`--frent`、`--goke` 及可选的 `--node`、`--threads` 和各自的值依次写成 JSON 字符串数组。将下方 AOT 路径替换为本轮 AVX2 产物路径，配套使用同一次 `--local-isa` 发布的回执。仅对照 JIT 和外部实现时，同时省略 `--aot-exe` 和 `--publish-manifest`。

```text
dotnet build SparseJoinBench.csproj -c Release
dotnet build experiments/FastRead -c Release
python experiments/FastRead/current_compare.py --external-args .bench/fast-external-args.json --aot-exe path/to/avx2/FastRead.exe --publish-manifest .bench/publish-local/publish-manifest.json --runs 5 --out .bench/current-compare
```

Linux x64 上先执行上述两条构建命令，准备本机的外部参数 JSON，再将 `PUBLISH_DIR` 设为本次专用发布打印的目录。arm64 上仅运行第一条横评命令，`native` 产物不能作为 AVX2 传入。

```bash
python3 experiments/FastRead/current_compare.py --external-args .bench/fast-external-args.json --runs 5 --out .bench/current-jit
python3 experiments/FastRead/current_compare.py --external-args .bench/fast-external-args.json --aot-exe "$PUBLISH_DIR/avx2/FastRead" --publish-manifest .bench/publish-local/publish-manifest.json --runs 5 --out .bench/current-compare
```

可用 `--jit-dll` 指定 FastRead.dll。横评启动前会核对本机 RID、AVX2 发布参数和可执行文件 SHA256。`config.json` 的 `sha256` 字段记录 FastRead.dll、同目录 SparseJoin.dll 以及参测时的 AOT 可执行文件哈希。

两种 FastRead 均使用 `bulk 16 8192`。脚本先核对四组输入的 SHA256 和参考表，再轮换进程并逐批校验。结果中的 `ratio` 为各实现读取耗时中位数除以同场景 `Fast_bulk_JIT` 的中位数。重跑需换用新的输出目录。

## 固定实体数与列长，改变三列交集

```bash
python3 experiments/FastRead/selectivity.py --external-args .bench/fast-external-args.json --runs 5 --out .bench/selectivity
python3 experiments/FastRead/verify_selectivity.py .bench/selectivity
```

若已准备 AVX2，给第一条命令加上与上文一致的 `--aot-exe` 和 `--publish-manifest`，给核验命令加上同一份 `--publish-manifest`。Windows 上使用 `python`。仓库收录的结果可直接离线检查。默认克隆不含二进制输入，此时第一个核验器会返回 `input_binaries_verified: false`，只核对输入清单、参考表、每批记录和汇总。生成原始数据后追加 `--input .bench/native-input` 即可同时核验四份二进制文件。

```bash
python3 experiments/FastRead/verify_current.py results/revision/current-compare --publish-manifest results/revision/native-release/publish-manifest.json
python3 experiments/FastRead/verify_selectivity.py results/revision/selectivity --publish-manifest results/revision/native-release/publish-manifest.json
python3 experiments/FastRead/verify_selectivity.py results/revision/selectivity-single
```

65,536 个 ID 按固定种子排列。X、Y 均取前半，Z 取前 h 个与后半的前 32,768 − h 个。三列分别按 ID 排序，值取 ID 对 251、241、239 的余数再加 1。交集恰有 h 个 ID，取 64、8,192 或 32,768。每批执行 32 次，按轮换顺序重复五轮。该输入只含一个块，SparseJoin 在调用线程读取。

`samples.csv` 记录查询批次，`metrics.csv` 按轮次、次序、场景和实现记录单个子进程启动至退出的实际耗时、CPU 时间和峰值常驻内存。CPU 时间合计用户态和内核态，短进程在 Windows 上可能显示零。Windows 取峰值工作集，Linux 与 macOS 取 wait4 的峰值 RSS，统一成字节。它们包含运行时、加载输入、构建、预热及结果输出。只能在相同系统和执行条件下比较。

## 延长短批次和改变请求线程数

```bash
python3 experiments/FastRead/selectivity.py --single-check --external-args .bench/fast-external-args.json --runs 5 --out .bench/long-batches
python3 experiments/FastRead/verify_selectivity.py .bench/long-batches
python3 experiments/FastRead/thread_scaling.py --input .bench/native-input --rust "$RUST_EXE" --runs 5 --out .bench/thread-scaling
```

第一项按三档命中各执行 2,048、128、32 次每批。比较同一 DLL 中的两个 JIT 调用方式和十个外部实现。直接调用的边界见[单块示例](TinyRead.md)。不接受 AOT 参数。

第三项输入与上文相同，`RUST_EXE` 指向[使用 Bevy 和 Specs 的调用程序](../../baselines/rust/src/main.rs)的 Release 产物。每档请求 1、2、4、8、16 个线程，先校验两组输入的 SHA256 和参考值。对 SparseJoin 设置并行度上限，对 Rust 设置 RAYON_NUM_THREADS。各库可以实际采用更少的线程，硬件没有绑核。

## 复核每轮排名

[同轮比较](rounds.md)从原始批次计算各个程序的中位数与 P90，并在每一轮里分别比较建库和查询。该分析与按五次进程统计值的中位数排名互为补充。[跨平台复现实验](../../PORTABILITY.md)说明如何重新生成正式输入并校验二进制内容。
