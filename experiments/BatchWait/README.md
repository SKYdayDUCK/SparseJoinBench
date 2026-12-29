# 八次单独提交与一次批量提交

在 SparseJoinBench 根目录使用 .NET 8 和 Python 3.9+ 执行。输入目录包含 ScaleBench 的 random.bin、sparse.bin 和 reference.csv，输出目录须尚未存在。

```powershell
dotnet run -c Release --project SparseJoinBench.csproj -- --generate .bench/native-input
dotnet build experiments/BatchWait -c Release
python experiments/BatchWait/run.py --input .bench/native-input --out .bench/batch-wait
```

每块覆盖 65,536 个实体编号。一个场景共用同一只读快照。对 Timed 500 微秒和 Park 分别建立上限 16 分区的常驻线程组，切换策略前释放旧线程组。每个线程组分别测试每分区最低 65,536 和 8,192 命中行。正式 sparse 输入只有 25,347 行，在前一预算下两条路径均串行，后一预算最多用三个分区。

separate 依次调用八次 SnapshotWorkers.Sum，batch 调用一次 BlockSumBatch.Run。两条路径复用同样的八个委托，逐个完整读取三列和实体编号。第 i 个函数使用三列的一种排列计算 Int32Wide.Checksum，另加每行 i，i 从零开始。计时外独立扫描输入，按标量公式求三种乘积组合并加入偏移，逐轮核对八个结果。这里衡量八项都已就绪且只关心全部完成的场景。批处理同时改变了调度、数据访问顺序和归约方式，耗时差不能单独归因于唤醒。没有测首个结果可用时间、动态更新或异步到达的任务。

五个进程依次运行，轮换场景、策略和预算顺序。每组两种模式各预热两次，再各测八次，每轮交换先后顺序。每次单独 Sleep(16)。raw.csv 中 gap_ticks 是上一次结束到本次开始的实际间隔，包含结果校验、清空结果和休眠。total_ticks 仅含八项计算从提交至全部完成的时间。两者除以 frequency 得秒数，sum0 至 sum7 为逐项核对通过的值。

summary.csv 先对各进程八个样本计算中位数和 P90，再分别取五个进程的中位数。间隔用毫秒，整批耗时用微秒。P90 采用最近秩法，八个样本时等于最大值，易受调度波动影响。
