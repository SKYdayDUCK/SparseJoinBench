# 动态更新逐项消融

使用 Python 3.9 或更高版本和支持 .NET 8 的 SDK，从保留历史提交的仓库根目录执行。输出必须是仓库外尚不存在的新目录。

```text
python -B experiments/Mutation/ablate.py --out ../mutation-ablation-256
```

入口从本地 Git 归档提取固定提交 `b5b212fbf1b958b2ae1221fb5b59f3b94b13305d` 的库、项目和原始实验脚本，在临时目录运行。浅克隆缺少这个版本时需先补全历史。该实验用于复核当时的优化，不能估计当前版本关闭同名开关的收益。每项变体从同一份原版独立复制。源码锚点与替换片段都须恰好出现一次，匹配失败会在构建前中止。所有项目采用 Release 构建。结束后清理临时副本，保留结果文件。若中途失败，请用新目录重试。

| 变体 | 唯一改动 |
| --- | --- |
| `control` | 上述历史提交的原版 |
| `no_world_log` | `World.TryGetChangedBlocks` 返回 false，刷新时全扫块版本，仍记录写入日志。 |
| `no_snapshot_changes` | `Snapshot.ChangesSince` 返回空。Delta 逐块比较并重新汇总小计，Full 可作为对照。 |
| `no_dense_copy` | 稠密列按每行 ID 复制，跳过连续和单缺口快拷贝。 |
| `no_dense_rows` | 满块和单缺口块也按位枚举成员并逐行读取代际。 |
| `dictionary_projection` | 非空投影统一构建字典，连续列也按字典定位。 |

固定块宽 256，每轮按表中顺序对每项依次运行 Full、Delta，每轮将起点前移 5 个位置并循环。五轮共 60 个新进程。每个进程在同一负载上执行 16 步更新，每步连续读 1、8、64 次。沿用 `run.py` 独立参考值和校验，保留前四步预热数据。

## 复算

1. 查看 `config.json` 中的参数和各变体 Mutation.dll、SparseJoin.dll 的 SHA256。`raw.csv` 含全部 2,880 批观测，按 run、order、variant、mode、width 定位进程。
2. 每个进程排除 step 0～3，按 step 对 4 取余映射到配置中的四个事件。每步依次累加 read_ns，得到 1、9、73 次读的三个终点。总耗时为本步一次写入、一次刷新和累计读取之和。
3. 各事件每个终点有三次观测。分别取写入、刷新、累计读取和总耗时的中位数，得到 `processes.csv` 中的纳秒值。总耗时先逐次求和再取中位数。
4. `summary.csv` 的 control_us 和 variant_us 是各自五个进程中位数的中位数，换算为微秒。ratio 为变体除以原版，超过 1 表示关闭该优化后耗时增加。按相同 run 配对，control_wins 为原版严格更快的轮数，paired_ratio_median 为五个同轮比值的中位数。

每项结果反映在其余优化开启时单独关闭该项的影响，不能直接相加。
