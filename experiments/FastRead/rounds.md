# 同轮外部最小值与波动范围

在仓库根目录使用 Python 3.9+ 执行。输入根目录默认是 `results/revision`，输出目录须尚未存在。只读取已有 CSV，不启动被测程序。

```powershell
python experiments/FastRead/rounds.py --root results/revision --out results/revision/rounds
```

读取 current-compare、selectivity、selectivity-single 和 thread-scaling 的 samples.csv 与 summary.csv。复用 scorecard.py 的固定候选、外部引擎和场景矩阵。前三组在本组的十个外部实现中取最小值，线程扩展组仅比较相同请求线程上限下的 Bevy 和 Specs。不同 SparseJoin 版本各自比较，不加入外部集合。

每种配置必须有五轮独立进程，每个进程的批次编号为 0 至 14。核对命中数、批量、同场景批次校验和的一致性和进程内建库耗时。每批耗时除以读取次数得到单次均摊耗时，排序后第 8 项为中位数，第 14 项为最近秩 P90。建库毫秒和两项读取微秒分别取五个进程的中位数，与原汇总逐项核对。发现缺项、重复批次或数值不符时中止。

- rounds.csv 每轮记录固定候选和该轮、该场景、该配置、该指标下最小外部值，并列名称用竖线分隔。ratio 为候选值除以外部值，小于 1 计胜，等于 1 计平。共 450 条。
- summary.csv 按组、场景、线程上限、候选和指标记录五轮胜平负次数，以及五个同轮比值的中位数、最小值和最大值。共 90 条。

同轮指原实验的 run 编号相同。每轮最快的外部实现可能不同，因此配对比中位数可能与两侧跨进程中位数的比值不同。五轮的胜数和范围用于描述观测波动，不能据此推断统计显著性。
