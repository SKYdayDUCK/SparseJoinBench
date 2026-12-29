# 线程预算与等待策略对照

这是独立的 .NET 8 Release 实验，不纳入标准横评排名。需要 Python 3.9 或更高版本。在仓库根目录运行以下 Linux 命令。已有标准输入时跳过第二行，`--input` 指向直接包含各个 `.bin` 文件的目录。

```bash
dotnet build experiments/WorkerBudget -c Release
dotnet run -c Release --project SparseJoinBench.csproj -- --generate .bench/budget-input
python3 -B experiments/WorkerBudget/run.py --input .bench/budget-input --scenarios random sparse --runs 5 --out .bench/budget-results
```

默认只测 `random`。还可以指定 `sparse`、`sorted` 和 `small`。输出目录须为新路径。驱动校验 `results/frameworks/SHA256SUMS`，按原横评的 `reference.csv` 核对各批命中数与 64 位回绕校验和。直接调用程序时使用输入文件的绝对路径，例如：

```bash
dotnet experiments/WorkerBudget/bin/Release/net8.0/WorkerBudget.dll "$PWD/.bench/budget-input/random.bin" 1 16 ForHost
```

## 负载和轮序

使用与 FastRead 的 bulk 模式相同的稠密导入、65,536 个槽位的块、`Int32Wide.Checksum` 和每个分区至少 8,192 行的设定。沿用 `ScaleBench.Measure` 的 3 批预热和 15 批采样。每批读取次数固定为 random 和 sorted 各 1 次、sparse 16 次、small 128 次。

每种场景每轮启动 14 个独立进程。分区上限 1 只测 Timed500，上限 4、8、9、16 分别测 Timed500、Park 和 Adaptive。Timed500 的自旋时限为 500 微秒。另测无参 `SnapshotWorkers.ForHost()`，采用 Adaptive，预留一个处理器并将上限约束在 1～16。每轮场景起点移动一位，配置起点移动三位。

每个进程的线程组只处理一份固定快照。测量结束后输出一行 `budget,运行时版本,可见处理器数,分区上限,已启动后台线程数,块数`。在这个实验中，实际分区数等于已启动后台线程数加一，包含提交者。线程预算还受块数和匹配行数限制，少于两份时串行。进程可见 CPU 数取自 `Environment.ProcessorCount`，可能受容器配额或进程环境影响。

## 结果

- `config.json` 记录参数、输入和参测的 WorkerBudget.dll、SparseJoin.dll 的 SHA256。
- `samples.csv` 保留各批编号、构建时间、读取时间、迭代数、命中数和校验和。批次编号从 0 开始。
- `processes.csv` 记录实际线程预算和分区、墙钟毫秒、用户与内核 CPU 总毫秒、峰值驻留字节、构建毫秒及每次读取的耗时。Windows 峰值采用工作集，Linux 和 macOS 采用 RSS。构建计时从输入读完到线程组构造结束，按需启动的线程在预热时创建。
- `summary.csv` 对进程指标逐列取中位数。每进程先把 15 个批次耗时除以各自迭代次数并排序，取第 8 项和第 14 项为 P50、P90。汇总中的 `p50_us` 和 `p90_us` 为这两项各自的跨进程中位数。`process_p50_p90_us` 为各进程 P50 的最近秩 P90，五轮时即其中最大值。`slowest_us` 给出所有批次中最大的单次平均耗时，可用 `slowest_run` 和 `slowest_round` 回查原始记录。

比较时一并查看实际分区数、慢批次和 CPU 成本。单台主机的观测只适用于对应运行环境和输入。
