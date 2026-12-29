# 从加载到首次读取

实验比较线程组在不同时间启动时，调用方多久能拿到第一次更新后的完整求和结果。每个进程只运行一种配置，使用同一份 [Program.cs](Program.cs)。从创建线程组之前开始计时，**首个结果包含加载、准备及等待**。进程启动和退出另由 Python 计时。

## 输入与九种配置

每次创建 1,048,576 个连续实体，编号从 0 开始。X、Y、Z 三列均填满，值分别为编号对 251、241、239 取余再加一。每块覆盖 256 个编号，共 4,096 块。建立三列交集查询，开启布局复用并首次刷新。准备就绪后，将编号 512 至 543 的 X 各加一，刷新一次，再连续执行 1、8、64 次完整读取。所有实体均命中，每次按行累加 `(long)X * Y + Z + ID + 1`。驱动独立计算原始和与更新后的期望值，核对预读和三个批次的累计和。无需外部输入文件。

线程组使用 Timed 500 微秒等待策略。前四种模式分别测 8、16 两档分区上限，包含提交线程，每分区至少 8,192 行。串行对照只测一档，共九种配置。

| 模式 | 准备方式 | 写入前已启动的后台线程 |
|---|---|---|
| lazy | 首次更新后的读取按需启动线程 | 0 |
| prepare | 首次刷新后在调用线程上执行 Prepare | 上限减一 |
| overlap | 导入前用 Task.Run 调度 Prepare，导入和首次刷新完成后等待其结束 | 上限减一 |
| preread | 首次刷新后额外完整求和一次，计入准备时间 | 上限减一 |
| serial | 上限参数为 8，最低行数设为 int.MaxValue，全部读取在调用线程执行 | 0 |

## 计时与统计

- `import_us` 覆盖创建世界、生成和导入三列、建立查询与首次刷新。`prepare_us` 为 Prepare 调用或预读本身的耗时，lazy、serial 为零。overlap 的准备与导入可以重叠，不能相加。任务排队和最终等待都计入从起点到可写入时刻的 `ready_us`。
- `write_us`、`refresh_us`、`read1_us`、`read8_us`、`read64_us` 分别计量一次集中写入、刷新和三个连续读取批次。批次时间未除以读取次数。`first_us` 和 `all_us` 从同一起点直接测到第 1 和第 73 个更新后结果，均含 ready 阶段。各列独立取中位数，不能用各列中位数相加还原端点。
- `wall_ms` 是外部驱动从发起进程创建到等待退出的墙钟时间，含运行时启动、程序执行、输出和退出。`cpu_ms` 是该进程所有线程的用户与内核 CPU 时间之和，可以超过墙钟时间，短进程也可能因计时精度记为零。`peak_bytes` 是进程峰值驻留内存，Windows 取峰值工作集，Linux 取峰值 RSS。

每轮串行启动九个进程。Williams 顺序先将首序 `0,1,8,2,7,3,6,4,5` 循环偏移九轮，再对每轮逆序重复，共 18 轮。编号按 8 档前四种模式、16 档前四种模式、串行对照排列。每种配置在每个位置出现两次。

`config.json` 保存参数、顺序、校验值及产物 SHA256。`processes.csv` 有 162 条原始记录，Stopwatch tick 除以同行 frequency 得秒数。`summary.csv` 有 9 行，每项取 18 个进程的中位数。first 和 all 另报最近秩 P90（升序第 17 项）及最大值。

## 复现

在仓库根目录使用 Python 3.9+ 和 .NET 8。JIT 运行 Release 目录下的 FirstRead.dll，保留同目录的 SparseJoin.dll。本机 Native AOT 沿用[动态对照的发布参数](../Mutation/field.md#构建)，需要目标平台的本机编译和链接工具。以下以 x64 为例，在目标机器发布，产物仅用于兼容 CPU。每次采集选择尚未存在的输出目录。

### Linux Bash

```bash
dotnet build experiments/FirstRead/FirstRead.csproj -c Release
python3 -B experiments/FirstRead/run.py --dll experiments/FirstRead/bin/Release/net8.0/FirstRead.dll --out .bench/first-jit
dotnet publish experiments/FirstRead/FirstRead.csproj -c Release -f net8.0 -r linux-x64 --self-contained true \
  -p:RuntimeFrameworkVersion=8.0.34 -p:PublishAot=true -p:IlcInstructionSet=native \
  -p:IntermediateOutputPath=obj/first-native/ -p:OutputPath=bin/first-native/ -o .bench/first-native
python3 -B experiments/FirstRead/run.py --native --dll .bench/first-native/FirstRead --out .bench/first-aot
python3 -B experiments/FirstRead/run.py --verify .bench/first-jit
python3 -B experiments/FirstRead/run.py --verify .bench/first-aot
```

### Windows PowerShell

```powershell
dotnet build experiments/FirstRead/FirstRead.csproj -c Release
python -B experiments/FirstRead/run.py --dll experiments/FirstRead/bin/Release/net8.0/FirstRead.dll --out .bench/first-jit
dotnet publish experiments/FirstRead/FirstRead.csproj -c Release -f net8.0 -r win-x64 --self-contained true `
  -p:RuntimeFrameworkVersion=8.0.34 -p:PublishAot=true -p:IlcInstructionSet=native `
  -p:IntermediateOutputPath=obj/first-native/ -p:OutputPath=bin/first-native/ -o .bench/first-native
python -B experiments/FirstRead/run.py --native --dll .bench/first-native/FirstRead.exe --out .bench/first-aot
python -B experiments/FirstRead/run.py --verify .bench/first-jit
python -B experiments/FirstRead/run.py --verify .bench/first-aot
```

采集前后核对产物哈希。`--verify` 离线检查配置、摘要格式、轮序、启动线程数、计时边界、命中与校验和，再重算汇总。它不会执行被测程序，无法独立证明产物来源。
