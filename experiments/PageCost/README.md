# 分页写入与快照刷新成本

本实验分别计量写入和刷新，检查旧快照是否保持原值，以及源页分离、投影列复制和布局复用对分配量的影响。每个进程创建 1,048,576 个实体，ID 从 0 开始。X、Y、Z 初值分别为 ID 对 251、241、239 取余加一。每块 256 个编号，共 4,096 块。默认每页 256 项，使用自适应查找、源页共享、代次向量共享和历史布局复用。线程组上限 8 个分区，按每 8,192 行允许一个分区计算上限，定时自旋上限 500 微秒。

本轮主实验固定 `IdStorageMode.Explicit`，使编号数组和按页复制路径在各组中保持一致。`nogap` 禁用分页列的整段复制，按行取值。另用 `implicit-smoke` 检查单缺口和连续区间的隐式编号，结果只用于正确性验证。旧版沿用当时的默认编号布局，不能将跨版本的绝对耗时相减来估计改动收益。

## 构建与运行

在仓库根目录用 Python 3.9+ 和对应平台的 .NET Native AOT 工具链执行。以下为 Windows x64 命令。Linux x64 使用 `python3` 和 `--rid linux-x64`。每次选择新的发布、结果目录。

```powershell
python -B experiments/PageCost/build.py --rid win-x64 --out .bench/pagecost-release
.bench/pagecost-release/standard/PageCost.exe implicit-smoke
.bench/pagecost-release/nogap/PageCost.exe implicit-smoke
python -B experiments/PageCost/run.py --release .bench/pagecost-release --out .bench/pagecost-results
python -B experiments/PageCost/run.py --verify .bench/pagecost-results
```

在目标平台采集。发布根目录的 standard、noequal、nogap、neither 子目录各含一个 PageCost.exe（Linux 为 PageCost）。前四组分别运行对应程序并传入 `standard`。后四组使用 standard 程序，传入组名。

| engine | 相对 standard 的变化 |
|---|---|
| standard | 两项优化均开启 |
| noequal | 共享页写入相同值时也分离 |
| nogap | 分页列改逐行复制，包括同页和跨页 |
| neither | 同时关闭以上两项 |
| nocow | 关闭整页共享 |
| novector | 关闭代次向量共享 |
| nohistory | 关闭历史布局复用 |
| smallpage | 每页改为 128 项，单页无法直接覆盖整个满块 |

按上表从 0 编号，Williams 首序为 `0,1,7,2,6,3,5,4`，逐轮加一并对 8 取余，八轮后重复一次。共 16 轮、128 个串行进程，每组在每个位置出现两次。

## 每个进程的轨迹

首次刷新后预读一次。连续执行四个循环，cycle 从 0 到 3，跨循环保留状态。以下 i 从 0 到 31。

| step | 操作 | standard 预期克隆页数 |
|---|---|---:|
| 0 | 给 512 + i 的 X 加一 | 1 |
| 1 | 给 512 + 32768 × i 的 X 加一 | 32 |
| 2 | 在步骤 1 的位置移除 Z | 0 |
| 3 | 在这些位置将 Z 恢复为初值 | 0 |
| 4 | 在 513 + 32768 × i 移除 Z | 0 |
| 5 | 在步骤 4 的位置将 Z 写为 ID % 239 + 2 + cycle | 32 |
| 6 | 先销毁 4096 至 4351 的全部实体，再按原编号重建并恢复三列初值 | 0 |
| 7 | 在步骤 1 的位置把 X 当前值原样写回 | 0 |

noequal、neither 在步骤 3、7 还各克隆 32 页。nocow、smallpage 全程无页克隆，其余组沿用标准序列。步骤 6 清空整页再新建，分配新页不计为克隆。步骤 0、6 各重建一块，其余每步重建 32 块。移除 Z 后命中 1,048,544 行，恢复后命中全部实体。ID 4096 的代次从 1 开始，每次重建增加一。

仅针对本实验的固定轨迹，采集和 `--verify` 均逐行核对 `columns_copied`。按步骤 0 至 7，nocow 和 smallpage 的预期值为 `[1, 32, 96, 32, 96, 32, 3, 32]`，其余六组为 `[0, 0, 96, 0, 96, 0, 0, 0]`。首循环和后三个循环沿用同一序列。步骤 2、4 移除 Z 后，32 个块各需复制三列。

每步在计时外分别对旧、新快照求和，按三列齐全的行累加 `(long)X * Y + Z + ID + 1`。Python 独立复算命中数、总和和代次，核对页克隆、重建块、共享块及源槽字节净变化。源槽净变化为零仍可能发生页分配。

## 输出与复核

- `builds.json` 从发布目录原样复制。采集前检查目标平台、发布命令、四个构建名、相对入口路径与各自程序的 SHA256。四个入口摘要须互异，源码清单须相同，仅 `src/SparseJoin/Columns.cs` 的摘要在四组间各不相同。采集结束再次核对入口摘要和清单原始字节。
- `config.json` 记录组别、入口、参数、轮序、RID、四个程序的 SHA256 和构建清单的规范化摘要。摘要按 JSON 键排序、紧凑分隔、UTF-8 编码后计算，允许跨平台检出时换行符不同。
- `raw.csv` 共 4,096 行。write_ns 与 refresh_ns 分别为写入与刷新纳秒数，对应的 bytes 为调用线程托管分配量。page_copies 为三列写时复制次数之和，columns_copied 为刷新复制的投影列数，source_bytes_delta 为源列值槽的字节净变化。
- `processes.csv` 共 128 行。wall_ms 与 cpu_ms 覆盖整个进程，含初始化、预读、校验和输出。peak_bytes 为 Windows 峰值工作集或 Linux 峰值 RSS。
- `summary.csv` 共 128 行。每组每步分别报告首循环 first 和后三个循环 steady。先在进程内对后三次取中位数，再对 16 个进程取中位数。total_us 先将同一步写入与刷新纳秒数相加，汇总后换算为微秒，不计求和。零计时保留，不计算比值。

`--verify` 拒绝重复的 JSON 键，复核构建清单与配置的绑定、分组关系、表头、轮序、原始记录与汇总。离线核验不读取当前源码或发布产物，只能证明记录内部一致，无法独立证明源码来源、实际编译内容或运行环境。

## 复用整份块目录和改变单列存储方式

[reuse.py](reuse.py) 在同一个 Native AOT 入口上运行下面四种配置。实体、八步轨迹、预读、单进程循环次数、计时边界和旧快照检查与上文一致。

| 组别 | X 页宽 | Y 页宽 | Z 页宽 | ReuseUnchangedPages |
| --- | ---: | ---: | ---: | --- |
| standard | 256 | 256 | 256 | 关闭 |
| reuse | 256 | 256 | 256 | 开启 |
| densex | 0 | 256 | 256 | 关闭 |
| densez | 256 | 256 | 0 | 关闭 |

页宽 0 表示连续的整列数组。四组均启用 `ShareSourcePages`，只有满足整页条件的列能用它。从 0 编号，第一轮顺序为 `0,1,3,2`，每轮将各编号加一对 4 取余，四轮一组共重复四次。64 个进程串行执行，产生 2,048 条原始记录和 64 条分步汇总。可直接使用本文开头构建的 standard 入口。

~~~powershell
python -B experiments/PageCost/reuse.py --exe .bench/pagecost-release/standard/PageCost.exe --out .bench/page-reuse
python -B experiments/PageCost/reuse.py --verify .bench/page-reuse
~~~

在 Linux 上可单独编译，按处理器架构调整 RID。

~~~bash
dotnet publish experiments/PageCost/PageCost.csproj -c Release -f net8.0 -r linux-x64 --self-contained true -p:RuntimeFrameworkVersion=8.0.34 -p:PublishAot=true -p:IlcInstructionSet=native -o .bench/reuse-release
python3 -B experiments/PageCost/reuse.py --exe .bench/reuse-release/PageCost --out .bench/page-reuse
python3 -B experiments/PageCost/reuse.py --verify .bench/page-reuse
~~~

步骤 7 的原样写回中，`reuse` 应当沿用 4,096 个块，其余三组均重建 32 个块。步骤 1 分散改值时，`densex` 写者不分离 X 页，刷新时需复制 32 个块的 X。步骤 3 将 Z 恢复为原值时，`densez` 可以与保留的满块布局进行字节比较并沿用原列。步骤 5 改为新值后则需复制 32 个块的 Z。两种连续列配置在步骤 6 各复制一个块内列。

采集器比较运行前后的入口 SHA-256。离线复核从配置重建轮序并逐步检查两份快照的校验和、代次及页和列计数，再重算汇总。只凭记录无法独立验证程序的来源。
