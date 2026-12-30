# 同一页的四种复制写法

[采集脚本](../experiments/PageCost/probe.py) · [构建清单](revision/page-copy/builds.json) · [参数与轮序](revision/page-copy/config.json) · [全部事件](revision/page-copy/raw.csv) · [进程](revision/page-copy/processes.csv) · [分步统计](revision/page-copy/summary.csv) · [同轮胜平负](revision/page-copy/paired.csv)

[分页对照](PAGE_COST.md)显示，真正改变分散在 32 页上的 32 个数值仍须复制 32 页。先检查一个局部改动能否改善这种情况。固定写时复制的时机与复制的字节数，只替换 `Column<T>.WritePage` 创建副本的语句。

| 组别 | 如何取得副本 |
| --- | --- |
| `clone` | 沿用 `(T[])page.Values.Clone()` |
| `toarray` | 调用 `page.Values.AsSpan().ToArray()` |
| `new` | 分配等长的 `new T[]`，再用 `Span.CopyTo` 复制 |
| `uninit` | 调用 `GC.AllocateUninitializedArray<T>`，再用 `Span.CopyTo` 写满整个数组 |

在同一台 Windows 11 x64、Ryzen 9 7945HX 主机上为四组分别发布本机 Native AOT 程序。目标运行时包为 8.0.34。以四组轮换顺序串行运行 16 轮，共 64 个进程、2,048 个步骤。每个进程都使用[原实验](../experiments/PageCost/README.md)的标准配置，先预读，保留全部四个循环。首循环单独统计，后三个循环按进程先取中位数，再取 16 个进程的中位数。整批只涉及 `int` 页，每个满页 256 项，数组中的有效数值占 1,024 B。

## 真正需要复制页的三步

表中为写入时间。括号内表示与同轮 `Clone` 相比更低、相等和更高的轮数。对 `AllocateUninitializedArray` 的测试只说明调用该接口的表现，实际是否跳过清零没有单独观测。

| 操作 | 阶段 | 原 Clone μs | ToArray μs | 新数组 μs | AllocateUninitializedArray μs |
| --- | ---: | ---: | ---: | ---: | ---: |
| 集中改 X | 首循环 | 0.85 | 0.90（6/2/8） | 0.90（4/3/9） | 0.80（7/3/6） |
| 分散改 X | 首循环 | 17.60 | 19.45（6/0/10） | 18.15（8/0/8） | 19.00（7/0/9） |
| 恢复为新 Z | 首循环 | 19.50 | 18.75（9/1/6） | 17.95（8/0/8） | 20.15（7/0/9） |
| 集中改 X | 后续循环 | 0.50 | 0.45（4/8/4） | 0.40（8/3/5） | 0.40（6/7/3） |
| 分散改 X | 后续循环 | 5.95 | 5.70（10/0/6） | 6.00（6/0/10） | 6.00（5/1/10） |
| 恢复为新 Z | 后续循环 | 15.30 | 14.60（9/1/6） | 14.75（8/0/8） | 15.45（7/0/9） |

`ToArray` 在后续循环的分散改 X上快了 0.25 μs，16 轮中有 10 轮更快。第一次分散改 X时却多用 1.85 μs，只有 6 轮更快。计入刷新后，后续分散改 X 的中位数从 25.75 变为 25.20 μs，逐轮比较为 8 胜 8 负。四种写法在每个步骤的调用线程写入分配量都相同。

**保留 `Clone`。** 这批数据支持继续研究减少分离页数，替换复制语句未能同时缩短首次和后续分散改 X 的写入时间。将 Z 恢复为新值时，`ToArray` 和 `new` 两组在两个阶段的中位数都稍低，逐轮领先次数介于 8 到 9 次之间。不同负载和硬件上仍可复测。本轮各组均为重新编译的新进程，耗时只在本轮内比较。

## 复现

C# 代码与 [10996fe](https://github.com/SKYdayDUCK/SparseJoinBench/tree/10996fe0049741906812e0c1dee6330c08ad40e4) 相同。Windows 采集脚本和校验器按本报告首次提交的版本复现，使用仓库外一个尚不存在的新目录。四个构建来自临时源码副本，构建结束后记录源文件与各入口 SHA-256。导出的 `paired.csv` 用纳秒列出写入、刷新和合计，写入分配以字节计。每一步的新旧校验和、代次、页复制数和列复制数按原始实验协议核对。

~~~powershell
python -B experiments/PageCost/probe.py --repo . --out ../page-copy-new
~~~

采集时的摘要取工作树字节，`probe.py` 和 `verify_current.py` 使用 Windows 换行，Git 检出时的换行转换可能使摘要不同。采集脚本限 Windows。跨平台的分页对照和正确性自测按[复现说明](../PORTABILITY.md)执行。
