# 生产库执行策略对照

在 SparseJoinBench 根目录执行，使用 .NET 8 与 Python 3.9+，无需第三方 Python 包。

```powershell
dotnet run -c Release --project SparseJoinBench.csproj -- --generate .bench/native-input
dotnet build experiments/ExecutionPolicy -c Release
python experiments/ExecutionPolicy/run.py --input .bench/native-input --out .bench/execution-policy
```

输出目录必须尚未存在。追加 `--only wait` 或 `--only hybrid` 可单独重跑，另选新目录。输入为 ScaleBench 生成的 `reference.csv` 和 `random.bin`，等待实验还读取 `sparse.bin`。五个进程依次运行，每个进程轮换模式顺序。每块覆盖 65,536 个实体编号，使用生产库的 `Int32Wide.Checksum`。原始文件按 Stopwatch tick 记录，除以同一行的 frequency 得到秒数。汇总先在各进程内计算，再对五份统计量分别取中位数。P90 取升序第 ⌈0.9n⌉ 个值。

## 等待实验

`wait_raw.csv` 和 `wait_summary.csv` 比较纯串行、Timed 20/100/500 微秒、Park 和 Adaptive。每个场景共两遍，第二遍反向。每种策略独占一个时段，退出时释放线程组。并行上限为 16，最少每分区 8,192 命中行。每遍预热两轮，采样八轮，每次结果均与参考值核对。

每轮 Sleep(16) 后测首次，再连续调用八次。gap 为上轮结束至本轮开始的实际毫秒数，含校验和调度开销。每遍首轮还含用于排除预热尾部自旋的 2 毫秒停顿及 CPU 计时读数。first 为首次，hot 为后八次均摊，batch 为后八次总计，total 为九次合计，均以微秒计。pass_cpu_ms 是整遍八轮含休眠、校验及最后 2 毫秒尾部等待的进程 CPU 时间，同遍各行重复，汇总 cpu_ms 每遍只计一次再相加。该值受系统计时粒度影响，只用于粗略比较。

## 分开设置空闲等待与完成等待

```powershell
python experiments/ExecutionPolicy/run.py --only split --input ../SparseJoinEvolution/input --out results/split
```

仅显式指定 `--only split` 时运行。模式名中下划线前为后台线程空闲时等待新任务的方式，后为提交线程等待任务完成的方式。数字为定时自旋上限，单位为微秒。`park`、`adaptive`、`timed500` 在两端使用相同策略。另五种组合为 `park_timed500`、`adaptive_timed500`、`timed500_park`、`timed500_adaptive` 和 `timed100_timed500`。

random 与 sparse 均沿用等待实验的五进程轮换、两遍交错、预热、Sleep(16) 后首次与紧跟八次读取、逐次校验及统计口径。每个进程共 256 条正式记录，在新目录生成 `wait_raw.csv` 和 `wait_summary.csv`。

## 独立复核自旋时限

```powershell
python experiments/ExecutionPolicy/run.py --only spin --input .bench/native-input --out .bench/spin-retune
```

仅在显式选择 `--only spin` 时运行。用 random 比较 Park、Adaptive 和 Timed 50/100/200/350/500/750 微秒，复用等待实验的五进程轮换、两遍交错、预热和统计口径。每进程 128 个正式样本。独立目录内的 `wait_raw.csv` 和 `wait_summary.csv` 用于复核首次与连续调用耗时，单独分析，不与原等待实验合并。

## 可插拔执行器对照

```powershell
python experiments/ExecutionPolicy/run.py --only backends --input .bench/native-input --out .bench/backends
```

仅显式选择 `--only backends` 时运行。复用下文 random 混合帧的轨迹、初填、预热、逐帧校验和五进程统计。五种增量模式均调用 `IncrementalSum.Sum`，每分区最低预算为 65,536 变化行。serial 不传执行器，parallel 用 `ParallelBlockExecutor(16)` 调度系统任务池，park、timed、adaptive 使用各自独立的 `SnapshotWorkers(16, ...)` 专用线程组，Timed 使用默认自旋时限。串行模式忽略并行预算。full 沿用原混合帧实验的 8,192 行预算和默认专用线程组，每帧全读。

每进程输出六种模式各 25 条记录。新目录内的 `hybrid_raw.csv` 和 `hybrid_summary.csv` 单独分析。结果受运行平台和系统任务池调度影响，跨平台比较时应在各目标环境分别运行并保留独立输出目录。

## 混合帧实验

`hybrid_raw.csv` 和 `hybrid_summary.csv` 使用 random 的 32 个块。各模式独立创建世界、查询、缓存及所需线程组。full 每次用 16 分区上限和 8,192 行预算读全部块。serial 不传线程组，delta65 和 delta131 分别用 65,536 和 131,072 变化行作为每分区最低预算。三种增量模式均调用生产库 `IncrementalSum`。并行模式均用默认 Timed 500 微秒。

初填包含首次 Refresh 和首次归并，可能包含 JIT 与启动线程开销，原始 frame 为 -1，汇总单列 initial。随后每帧 Sleep(16)，变化块数按 `0,1,2,4,8,16,32,0,1,32,1,0` 循环，预热一轮后记录两轮。每个变化块只改一个命中实体的 X。独立扫描输入求初值，按 X 的差值乘原 Y 更新期望值，核对每帧总和、命中数、刷新块数及增量 LastRecomputedBlocks。full 的 recomputed 按全读块数记录。changed_rows 是变化块内的命中行总数。

all 包含 24 个正式帧，数字分组按变化块数统计。写入、刷新和归并分别计时。total 为这三段之和，sum_us 为组内累计耗时，不计帧间等待与校验。小分组的 P90 可能等于最大值。

## 固定写入位置，改变块宽

```powershell
python experiments/ExecutionPolicy/run.py --only widths --input .bench/native-input --out .bench/widths
```

固定前一组的 Adaptive 等待和 65,536 变化行预算。随机百万命中数据按原有的 32 个区域确定写入 ID。块宽依次选 1,024、4,096、16,384 和 65,536。每个区域最多写入一个实体。即便同一帧在 32 个区域都写入了值，只有最大块宽会使所有物理块都失效。初填单列，以实际块数核对。五个进程共 500 条记录。

changed_rows_sum 是需重算的块中命中行数的累计值，同一行跨帧失效会重复计数。refresh_bytes_sum 是调用线程在 Refresh 期间的托管分配增量。刷新时间包括两次读取分配计数的开销。它不能代表后台线程的分配或进程峰值内存。
