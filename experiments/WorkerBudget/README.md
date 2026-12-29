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

## 提交者接手分区的对照

用同一份快照连续做 512 次完整的三列求和，每次单独计时。要回答的问题是，提交者算完自己的区间后，如果还有后台线程没有开始工作，让提交者直接计算那些区间，会怎样影响查询延迟和 CPU 消耗。

### 受控调度测试

在仓库根目录执行 `python3 -B experiments/WorkerBudget/check_schedule.py`。脚本将库源码复制到临时目录，在后台线程领取区间的原子操作前插入一个同步点，令它在第一批被唤醒后一直停到第三批。前两批验证提交者接手、回调失败与回收计数，第三批恢复后台线程，检查它只读取最新快照。另起一组，在后台线程仍未领取时关闭线程组。另外模拟第二个后台线程启动时抛出异常。在准备期间，脚本检查并发提交、再次准备和释放均被拒绝。异常之后分别检查重试能否复用第一个线程，以及直接释放能否完成。这里没有消耗真实的系统资源来触发启动失败。该测试使用带同步点的副本。正常测试、打包和计时都用原始库。

### 运行

先按本页开头的命令构建和生成输入。在仓库根目录运行以下命令，每次使用新目录。

~~~bash
python3 -B experiments/WorkerBudget/assist.py --input .bench/budget-input --scenario random --runs 16 --out .bench/assist-random
python3 -B experiments/WorkerBudget/assist.py --verify .bench/assist-random
~~~

`--scenario` 还可选 `sorted`。默认场景为 `random`，默认八轮。加 `--native <本机程序路径>` 可以复测 Native AOT。默认使用已编译的 Release DLL。下例在支持本机指令集编译的 Linux x64 主机运行，Windows 将目标改为 `win-x64`，可执行文件加上 `.exe`。

~~~bash
dotnet publish experiments/WorkerBudget -c Release -f net8.0 -r linux-x64 --self-contained true \
  -p:RuntimeFrameworkVersion=8.0.34 -p:PublishAot=true -p:IlcInstructionSet=native \
  -p:IntermediateOutputPath=obj/assist-native/ -p:OutputPath=bin/assist-native/ -o .bench/assist-bin
python3 -B experiments/WorkerBudget/assist.py --input .bench/budget-input --native .bench/assist-bin/WorkerBudget --scenario random --runs 16 --out .bench/assist-native
python3 -B experiments/WorkerBudget/assist.py --verify .bench/assist-native
~~~

### 什么保持一致

每个进程只测一种配置。输入有 2,097,152 个编号，1,056,774 个同时拥有三列数据。每块 65,536 个编号，总计 32 块，按每分区至少 8,192 行计算，两种请求值都能用足。8 分区时每个区间含 4 块，16 分区时含 2 块。区间数量包括提交线程的那一份。任务始终遍历全部命中行，不缓存求和结果。

每轮将 8、16 两种分区预算分别搭配 Timed500、Timed32、Adaptive、Park 四种等待方式。前两种分别最多自旋 500、32 μs。每对相邻进程只切换 `AllowCallerAssist`。`fixed` 关闭，`assist` 开启。每轮将八对配置的起点移动一位，奇数轮先关闭，偶数轮先开启。十六轮包含 256 个独立进程、131,072 条单次记录。相邻的两个进程分别读取自己的输入和构建自己的快照。

### 计时和核验

每个进程预热 16 次，随后执行 512 次单次查询。计时结束才输出记录。上方的标准横评使用另一套采样次数和批次，结果分开解读。

- `samples.csv` 记录每次花费的时钟刻度和带符号的 64 位校验和。用时乘以一百万再除以该进程的 `frequency` 得到微秒数。
- `processes.csv` 记录实际分区、启动的工作线程数、可见处理器数、接手计数与时间。进程内 P50 取第 256、257 项平均，P90 和 P99 分别取第 461、507 项，均按耗时升序计数。另记最慢单次及从零开始的索引。
- `query_cpu_ms` 取 512 次查询前后进程 CPU 时间的差，含工作线程、计时和进程信息刷新，计量刻度为 100 ns。系统实际分辨率可能更粗。整进程的 `cpu_ms`、`wall_ms` 和 `peak_bytes` 还涵盖启动、导入、预热、输出和退出。零 CPU 观测单列，无法据此精确排名。
- `assisted` 是 512 次查询中提交线程额外领取的分区总数，剔除了预热期间的接手。分母是 512 乘以后台线程数。该统计没有记录哪次调用接手了多少工作，不能用它直接解释一次慢调用。
- `summary.csv` 对每进程的指标逐列取中位数，另列 CPU 为零的进程数及全组最慢一次。单次调用共享同一快照和工作线程，估计波动时应按轮和进程分组。
- `config.json` 含轮序、平台、可读时的驱动进程亲和性、输入和参测程序摘要。采集器在开始和结束时核对输入及入口程序。离线核验重放配置、逐条核对校验和及折算耗时，并检查进程、汇总表与原始记录是否一致。只有 CSV 无法独立证明程序来源或实际主机配额。
