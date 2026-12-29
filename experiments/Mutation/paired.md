# Mutation 同机配对复测

用同一 SDK 分别构建基线 `6a16401` 和候选版本的 Release 产物，保留各自完整的输出目录。基线示例路径为 `.bench/6a16401/Mutation.dll`。从候选版本仓库根目录使用 Python 3.9 或更高版本运行。

```text
python experiments/Mutation/paired.py --baseline .bench/6a16401/Mutation.dll --out .bench/mutation-paired --runs 6
```

候选默认取 `experiments/Mutation/bin/Release/net8.0/Mutation.dll`，可用 `--candidate` 指定其他路径。输出目录必须尚不存在。脚本记录文件哈希，基线提交来源由构建者确认。

每轮轮换 Full、Delta 与块宽 256、512、2048 的六种组合。同一组合的两个进程连续运行，奇数轮先基线 A 再候选 B，偶数轮反过来。默认六轮共 72 个进程。每个进程均用 `run.py` 的独立参考值校验全部 48 行，包括前四步预热。每次更新后连续读取 1、8、64 次，累计终点为 1、9、73 次。各终点只计一次写入和刷新。

| 文件 | 内容 |
| --- | --- |
| `config.json` | 实验参数及两侧 Mutation.dll、SparseJoin.dll 的 SHA256，不记录本机路径。 |
| `raw.csv` | 含预热的每批观测。通过 run、order、side、mode、width 关联进程。 |
| `processes.csv` | 启动至退出的墙钟毫秒、用户与内核 CPU 总毫秒、峰值驻留字节。包括建库和预热。Windows 记录峰值工作集，CPU 时间可能因计时粒度为零。 |
| `summary.csv` | 各组合、事件和累计终点的写入、刷新、累计读取及总耗时，单位微秒。 |

汇总先在每个进程内对预热后的三轮分别取中位数，总耗时先逐步相加再取中位数。`baseline_us` 与 `candidate_us` 分别为两侧跨进程中位数。`ratio` 是候选中位数除以基线中位数，`paired_ratio_median` 是每对进程先算候选与基线的比值再取中位数。比值小于 1 表示候选用时更短。`candidate_wins` 只统计候选严格更快的配对次数。
