# 256 次变更窗口的边界测量

只比较基线 `6a16401` 和当前 SparseJoin，使用同一份测量程序。需要 .NET 8 SDK、Python 3.9+，以及分别含有两版源码的目录。以下 PowerShell 命令在当前仓库根目录执行，假定基线检出到相邻的 SparseJoinBench-6a16401 目录。两个构建目录须分开，`--artifacts-path` 同时隔离各项目的 bin 和 obj。覆盖 `SparseJoinProject` 时传绝对路径，省略时引用当前源码。

```powershell
$baseline = (Resolve-Path ../SparseJoinBench-6a16401/src/SparseJoin/SparseJoin.csproj).Path
$a = Join-Path $PWD ".bench/journal-baseline"
$b = Join-Path $PWD ".bench/journal-current"
dotnet build experiments/JournalWindow -c Release --artifacts-path $a "-p:SparseJoinProject=$baseline"
dotnet build experiments/JournalWindow -c Release --artifacts-path $b
python experiments/JournalWindow/run.py --baseline "$a/bin/JournalWindow/release/JournalWindow.dll" --current "$b/bin/JournalWindow/release/JournalWindow.dll" --out results/revision/journal-window
```

驱动拒绝已存在的输出目录和两侧相同的库哈希。运行前须确认基线检出版本，驱动只记录两个入口和各自相邻的 SparseJoin.dll 的 SHA256。六对进程按 AB、BA 交替串行运行，每对轮换起始写入次数，两个版本使用相同顺序。

每个进程覆盖 1、32、128、256、257 次变更。每个写入规模分别为两类值更新和一组交替移除、恢复创建独立的稠密世界。262,144 个实体按每块 256 个编号分成 1,024 块。初始 X、Y、Z 分别为 ID 对 251、241、239 取余加一。只在调用线程执行。先刷新并填充增量求和缓存，每批变更只刷新一次，随后用绑定 Int32Wide.Checksum 的 IncrementalSum 求和一次。结束时追加无变更刷新和求和校验。

| 事件 | 每次变更 | 预计重算块数 |
|---|---|---|
| repeat | 重复给 ID 7 的 X 加一 | 1 |
| spread | 给不同块中各一个实体的 X 加一 | 写入次数 |
| remove | 分散移除 Z | 写入次数 |
| restore | 在相同位置恢复 Z 初值 | 写入次数 |

分散目标为块号 `397 × i mod 1024` 内偏移 7 的实体，i 从零开始。移除与恢复各自构成一个完整样本。每个事件先预热 4 次，再记录 16 次。C# 在计时外核对命中、独立标量校验和、LastRefresh 和实际重算块数，Python 对每侧逐条重算预期并拒绝重复或缺失。校验和为命中行的 `X × Y + Z + ID + 1` 之和。

`raw.csv` 含 3,840 个样本，时间单位为 Stopwatch tick，除以同一行 frequency 即为秒。`summary.csv` 的 40 行分别报告写入、刷新、求和、总计及刷新分配量。每个进程先求 16 个样本的中位数和最近秩 P90，再分别取六个进程的中位数。总计直接取每个样本从写入开始至求和结束的耗时。刷新耗时含两次当前线程分配计数读取，字节数覆盖整个 Refresh，包括块及列分配，不能单独归因于变更列表。

`metrics.csv` 记录每个进程的墙钟时间、CPU 时间和峰值内存，包含导入、预热、校验与输出。Windows 使用峰值工作集，Unix 使用峰值 RSS。`config.json` 记录运行参数及哈希。比较 256 和 257 次的 repeat 可以固定重建块数，观察日志窗口越界影响。分散场景还会额外重建一个块。越界引起的扫描范围变化与 LastRefresh.FullRebuild 是不同现象。
