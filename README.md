# SparseJoinBench · 多组件查询的分块只读快照

[最新实验与消融](REVISION.md) · [逐项结果](results/revision/scorecard/details.csv) · [使用指南](GUIDE.md) · [跨平台验收](PORTABILITY.md) · [示例](samples/QuickStart/Program.cs) · [原研究报告](PAPER.md)

假设移动系统要找出拥有位置、速度和生命的实体。战斗系统还要检查攻击和防御。两个系统每帧都会用到前三个条件，但扣血只改变生命值，满足条件的实体集合并没有变化。能否复用已经算出的交集，同时让上一帧的读者继续看到扣血前的数值？

[SparseJoin](src/SparseJoin/) 是一个 .NET 8 查询库。它分别记录每列的成员关系和数值变化。调用者指定哪些条件值得缓存、快照中要保留哪些值，以及哪些计算需要并行。写者可以只更新变化的部分，读者从同一份已发布快照读取对齐的列。

## 先运行一个例子

~~~powershell
dotnet run -c Release --project samples/QuickStart
dotnet run -c Release --project tests/SparseJoin.Tests
dotnet pack src/SparseJoin/SparseJoin.csproj -c Release -o .bench/packages
~~~

下面节选自[战斗示例](samples/QuickStart/Program.cs)。`pos` 等变量是组件列的句柄。战斗查询需要五种组件，但只把位置和生命值复制进快照。

~~~csharp
using var shared = world.Cache(pos, vel, hp);
var combat = world.Select(pos, vel, hp, atk, def)
    .Exclude(disabled).Project(pos, hp).Use(shared).Build();
var moving = world.Select(pos, vel, hp).Use(shared).Build();

var before = combat.Refresh();
world.Set(warrior, hp, new Health(65, 100));
var after = combat.Refresh();

before.TryGet(warrior, hp, out var oldHp);
after.TryGet(warrior, hp, out var newHp);
Console.WriteLine($"{oldHp.Current} → {newHp.Current}"); // 100 → 65
Console.WriteLine(moving.CountMatches());                 // 2
~~~

去掉 `.Use(shared)` 就能独立计算交集。只想知道上个版本的命中数，读取 `before.Count` 即可。完整示例还包括组件注册、实体创建、遍历和移除。项目接入、批量导入与并发边界见[使用指南](GUIDE.md)。

## 百万行更新，十个项目在同一轮里谁先返回

[本次对照](results/FIELD_DENSEX.md)使用 1,048,576 个实体。让经常改值的 X 放在连续数组里，Y、Z 仍按每页 256 项存储。每步修改 32 个实体，刷新后完整遍历交集。十个外部项目使用各自接口，在同一台 Windows 主机上分十二轮轮换运行。每个项目的入口和版本见[源码表](#对照项目和源码)。

| 分区上限 | 写入领先 | 累计读取领先 | 端到端领先 | 进程耗时 ms | CPU 时间 ms | 峰值工作集 MiB | 领先指标数 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 8 | 8/8 | 24/24 | 24/24 | 89.69 | 421.88 | 36.34 | 58/59 |
| 16 | 8/8 | 24/24 | 24/24 | 81.52 | 773.44 | 36.48 | 57/59 |

“领先”表示固定配置的中位数低于该项最快的外部项目。写入、读取和包含二者的合计存在重叠。两档均有 20 项端到端时间在全部十二轮更低。首次集中写入时，8 分区为 0.75 μs，Specs 为 0.80 μs，8 分区只有 6 轮严格领先。按中位数排名时，这 0.05 μs 的差距需要谨慎解读。

8 分区唯一落后的是峰值工作集，EntityX 为 34.12 MiB。16 分区的 CPU 时间还高于 Flecs 的 500.00 ms。若写者对延迟敏感，可以优先测试连续 X。若优先控制内存，建议一并测试三列分页，并在同一负载下核对写入和刷新合计。

[逐项中位数与轮胜负](results/revision/field-densex/compare.csv) · [逐个项目对比](results/revision/field-densex/pairs.csv) · [原始样本](results/revision/field-densex/raw.csv) · [复现方式](experiments/Mutation/dense.md#只让-x-连续存储)

### 三列都按页存储时会怎样

[此前的三列分页对照](results/FIELD_PAGES.md)分别固定 8 和 16 个分区。8 分区下，首批 32 个实体集中改值后，SparseJoin 在 596.00 μs 内完成第一次完整求和，同批最快的外部项目 Flecs 用了 949.30 μs。两者在计时前都已完成建库。首循环和后续循环的 24 项端到端耗时中位数均低于各项最快的外部项目，22 项在全部 12 轮领先。

单看写入，8 项中有 4 项领先、1 项持平、3 项落后。后续分散修改 32 个 X 时，SparseJoin 的写入需要 5.75 μs，Flecs 只用 2.05 μs。计入刷新和一次遍历后，SparseJoin 用时 54.20 μs，最快外部项目变为 Bevy，用时 168.90 μs。若一个系统负责写入，另一个系统负责读取，两边的预算应分开检查。

[完整表格及适用条件](results/FIELD_PAGES.md) · [各项目逐项对比](results/revision/field-pages/pairs.csv) · [运行参数和摘要](results/revision/field-pages/config.json)

## 改完 32 个组件，写入和刷新各要多久

[分页实验](results/PAGE_COST.md)把改动集中在同一页和分散在 32 页的情况分开测量。在 1,048,576 个实体中，把删除的 Z 组件按原值恢复时，原槽位仍保留全部字节。写者可以只恢复成员关系。开启这项检查后，后续循环的写入中位数从 22.45 降至 1.65 μs，分离的页数从 32 降至 0，调用线程的写入分配从 33,536 B 降至 0。

代价出现在真正改变数值的时候。分散改 X 的写入中位数从 6.40 升至 9.05 μs。若先移除页内第二行的 Z，剩下的行能分两段复制，刷新中位数从 172.80 降至 138.90 μs，仍需复制 96 列。各项均来自同一台 Windows 主机的 16 轮 Native AOT 对照。应用可通过 [`ShareSourcePages`](GUIDE.md) 决定是否让快照引用整页，并用 `CopyOnWriteCount` 统计实际复制的页数。

### 如果一批写入的值根本没有变

开启 [`ReuseUnchangedPages`](GUIDE.md#值没有改变时能否沿用整个快照的块目录) 后，增量刷新可以沿用整份块目录，同时发布新的快照版本。[两批对照](results/PAGE_REUSE.md)中，写回 32 个原值后的刷新分配都从 35,832 B 降至 224 B，刷新中位数分别从 7.55 降到 1.25 μs、从 9.85 降到 1.10 μs。该选项默认关闭。

[混合写入实验](results/PAGE_MIX.md)中，每批 32 个值只要最后一个值改变，整份目录就不能复用，13 轮中有 10 轮开启检查更慢。当四批中有一批完全没变化、其余批次仍只改最后一个值，13 轮中有 9 轮更快。是否值得检查，取决于整批保持原值的频率。

同程序对照中，只把经常写入的 X 改成连续存储，两批分散写入都缩短到 0.40 μs。刷新必须把变更列复制进快照，写入和刷新合计的用时一批增加、一批减少，进程峰值工作集多约 4 MiB。此实验使用另一份程序，结果单独列出。

## 连续编号的整列导入与快照

如果每个编号都已创建实体，且每个实体都具备相同的几列，可以[直接填入目标列](GUIDE.md#已按实体编号排好的一整列)。当一块命中行恰好覆盖完整的源页时，快照可以直接使用这页。再次写入时，写者为需要修改的页建立副本，以便旧快照继续读到原值。输入中若有许多空槽，可以继续使用按编号和值成对导入的接口。

[十二组消融](results/DENSE.md)分别检查导入、代次复用、整页共享、行定位和线程准备。在满列的百万行输入上，8 分区本机 Native AOT 从生成数据到首次更新后的求和结束，用时中位数从 74.07 降至 26.95 ms，进程峰值工作集从 56.48 降至 32.55 MiB。组合变化同时包含多项优化。仅开启整页共享能减少初次刷新时的复制，但分散修改一批已发布页会增加写入成本。

[十方动态复测](results/FIELD_OVERLAP.md)让本库在准备数据时启动线程。8 分区首次集中改值到求和结束用时 656.55 μs，外部最快的 Flecs 为 921.05 μs。24 项端到端耗时的中位数都更低。若只计写入，8 项有 6 项落后。准备工作计入进程总时间，首个业务步骤从写入开始计时。

## 早期版本的写入和查询对照

在 1,048,576 个实体中集中或分散修改 32 处，刷新快照，再遍历所有匹配行求和。固定块宽 256，和上一版 [6a16401](https://github.com/SKYdayDUCK/SparseJoinBench/tree/6a16401be27565ed041be8e602ea4b6172d42bd5) 在同一机器交替启动六对进程。下面是[第一轮改动](https://github.com/SKYdayDUCK/SparseJoinBench/tree/b5b212fbf1b958b2ae1221fb5b59f3b94b13305d)的结果，每步只读一次，单位为微秒。

| 操作 | 旧版 μs | 新版 μs | 配对比值 | 新版更快的轮数 |
| --- | ---: | ---: | ---: | ---: |
| 集中改值 | 298.15 | 108.30 | 0.357 | 6 |
| 分散改值 | 304.25 | 146.75 | 0.505 | 6 |
| 移除 Z | 504.65 | 264.70 | 0.532 | 6 |
| 恢复 Z | 469.30 | 282.25 | 0.615 | 6 |

主要收益来自三个步骤。世界记录最近变更涉及的块，查询只检查相关的列版本，满块和只有一个缺口的块可以分段复制。重复计算固定纯函数时，还能沿用未变化块的小计。上表每次都全量求和。[逐项关闭优化](results/revision/ablation-256/summary.csv)把两种情况分别测量。

## 此前十个框架在动态更新中的表现

在同一台 Windows 主机上，每个进程建立 1,048,576 个实体。十二个程序都没有在第一次改值前额外求和。从修改 32 个连续实体到取得第一次完整结果，Bevy 用了 939.90 μs。SparseJoin 的本机 Native AOT 版本用 8 个分区时为 1,966.70 μs，用 16 个分区时为 3,344.35 μs。

后续相同任务中，三者分别为 298.90、104.40 和 97.25 μs。两档 SparseJoin 在后续四种修改、三个读取次数的端到端耗时中位数都更低。计入首循环、单项写入和进程开销后，固定 8 分区在 59 项中领先全部外部项目 53 项，固定 16 分区领先 52 项。整进程 CPU 时间最低的是 Flecs，峰值工作集最小的是 EntityX。

[完整结果](results/FIELD.md) · [各项目实际调用的接口](experiments/Mutation/field.md) · [逐项中位数与每轮胜负](results/revision/field/compare.csv)

### 如何从加载开始缩短首个结果的等待

[首读实验](results/FIRST_READ.md)把建库和启动工作线程的时间一起算进来。Native AOT 用 16 分区时，在导入数据的同时[提前启动线程](GUIDE.md#在加载期间启动线程)，首个结果的中位数从 70.43 ms 降到 67.63 ms，18 轮中有 17 轮更早返回。JIT 用 8 分区时，首读本身也更快，但加载与准备时间增加，首个结果在 18 轮中每轮都更晚。默认仍按需启动。两组都只测本库，未替换上面的外部对照数据。

## 工作线程迟到时怎么处理

[线程调度实验](results/ASSIST.md)将进程限制在 9 个逻辑处理器上。百万级随机输入、最多自旋 500 μs 时，16 分区的查询中位数为 627.73 μs。允许提交者接手还没开始的分区后为 185.32 μs。直接改为 8 分区并关闭接手则为 90.85 μs，P90 也降到 95.55 μs。放开到 32 个逻辑处理器后，16 分区的中位数更低，但查询 CPU 成本高于 8 分区。这些结果来自 Windows 上同一份本机预编译程序。

[`AllowCallerAssist`](GUIDE.md#提交者接手还没开始的分区) 默认关闭。跨主机部署时可先用 [`ForHost`](GUIDE.md#让线程上限适应进程可见的处理器数) 限制分区数。接手只能处理尚未领取的工作。已经运行的慢分区仍需要等它完成。

## 按编号更新和线程成本

针对当前编号的占用者，写者可以用 [`TryUpdateCurrent`](GUIDE.md#已知当前槽位时怎样改值) 一次读出并更新已有组件。若要修改之前锁定的实体，应继续使用带代次的 `Entity`。在 AVX2 Native AOT、16 个分区下，固定 32 次集中改值的后续循环中位数从 2.30 降至 1.10 μs，分散改值从 4.65 降至 2.45 μs。计入刷新和读取后，十二个端到端耗时中有六项缩短。

[此前的三方实验](results/UPDATES.md)对照了五种分区预算、三种等待方式和三种发布目标。它还用同一份源码重新测量下方十个框架的四组静态输入。当时的动态更新只与 Bevy、EnTT、Flecs 比较。[运行方法及离线核验](experiments/Mutation/updates.md)列出了各次实验的固定参数。

当时 SparseJoin 已在写入前求过一次和，三个外部程序没有预读。这个差别会影响首循环。按本机指令集预编译后，固定八分区的 Update8 在 59 项动态指标中有 58 项中位数低于当批最快的外部程序，CPU 时间持平。复测时 59 项都更低。若将同库其他八个配置也纳入[逐项比较](results/revision/updates-repeat/updates-report-native/all-configs.csv)，复测中 Update8 仅有 8 项单独领先。两次测量均在同一台 Windows 主机上完成。

## 反复增删同一批组件

[上一轮实验](results/LAYOUT.md)在 1,048,576 个实体上测量移除和恢复组件。开关 `ReusePreviousLayout` 允许每块保留上一种成员组合，默认关闭。在 AVX2 Native AOT 下，固定 256 宽的块，重复恢复 32 个组件并全表求和一次的时间从 272.40 降至 157.10 μs。第一次移除还没有相应记录，开启和关闭分别用时 312.75 和 312.55 μs。

当时的测试与 Bevy、EnTT、Flecs 同轮比较。开启复用时，24 个端到端耗时的中位数均低于对应的最快外部程序，但分开看改值写入和累计 CPU 时间，仍有五项落后。JIT 版本第一次恢复时还有明显额外开销。若每次删除的位置都不同，保留旧数组可能增加成本。详见[更新与内存对照](results/LAYOUT.md)、[复现方法](experiments/Mutation/layout.md)和[使用说明](GUIDE.md#哪些组件值得多留一版)。

## 与十个框架比较

[本轮静态横评](results/revision/updates-static/current-compare/summary.csv)在小规模、稀疏、百万随机和百万升序四组输入上分别测量建库、连续读取中位数和 P90。AVX2 Native AOT 在 12 项中均低于同轮外部最小值，JIT 在小规模建库上落后于 EntityX。百万随机输入的读取中位数为 JIT 41.6 μs、AVX2 Native AOT 45.8 μs、Bevy 141.6 μs。

更早的静态横评在 Windows x64 上固定一份 AVX2 Native AOT 程序，在四组原始输入和三组不同命中数的输入中，建库、连续读取中位数和 P90 均低于各项最快的外部实现。百万随机输入命中 1,056,774 行，读取中位数为 44.7 μs，同轮 Bevy 为 158.2 μs。三个固定规模输入上，峰值工作集仍高于 EntityX。改值、删除和恢复组件的对照覆盖 Bevy、EnTT 和 Flecs，分散增删后只读一次时，大块配置仍可能落后。

[完整报告](REVISION.md)分开列出所测版本、同轮胜负、单写者接口、通用 AOT 复测、日志边界和合并后的结果。[原始数据](results/revision/)保留每项不利结果与复算所需的批次。

## 上一版的对照

以下数字保留自 [6a16401](https://github.com/SKYdayDUCK/SparseJoinBench/tree/6a16401be27565ed041be8e602ea4b6172d42bd5)。不同批次的机器状态不同，不能直接用这些时间计算本次加速。

使用同一配置的 SparseJoin JIT、同一组三列整数查询，在 Windows x64 上与十个外部实现同轮测量。四个基准输入中，SparseJoin 连续读取耗时的中位数为 0.991、2.313、22.5 和 24.1 μs。固定实体数和列长后，另测同时命中 64、8,192、32,768 行的三种情况。七组中，JIT 的读取中位数均低于各组最快外部实现。

初次准备和内存的结果不同。小规模 JIT 建库耗时 14.24 ms，EntityX 为 0.89 ms。使用 AVX2 目标的 Native AOT 后，SparseJoin 这组建库耗时为 0.41 ms。三个固定规模输入上，EntityX 的进程峰值工作集最低。[对照报告](EVALUATION.md)列出了建库、P90、CPU 时间、峰值工作集、各轮胜负和适用条件。十个外部程序都做了完整的逐行求和。[更新实验](experiments/Mutation/README.md)另与 Bevy、Flecs、EnTT 对照，计入改值、移除与恢复组件后的维护开销。分散移除 32 个组件后只读一次，块宽 512 的全读模式用 242.4 μs，Bevy 为 169.8 μs。累计读到 9 次时，分别用 487.0 和 1,434.4 μs。

### 按使用场景选择

| 工作负载 | 可选设置与测量结果 |
|---|---|
| 同一帧有多项相互独立的统计 | 用 `BlockSumBatch` 一次提交。百万随机组直接挂起时，八项从 1.30 ms 降至 0.73 ms |
| 每帧零星改值，反复执行同一个纯函数 | 用 `IncrementalSum`。相同改值序列下，块宽从 65,536 改为 4,096，24 帧累计从 15.42 ms 降至 2.45 ms，初次填充从 10.52 ms 升至 54.36 ms |
| 只需要数量 | 用 `BuildCounter`。只改已有的值时无需重新计算交集 |
| 大量分散的空位 | 试用 `ImportCompact`。32 字节组件随机占 1% 时，导入分配从 32.14 MiB 降至 0.76 MiB，首次刷新较慢 |
| 已有作业调度器 | 用 [IBlockExecutor](samples/Execution/Program.cs) 接入，或选择系统线程池、专用线程、串行方式 |

[优化实验](EVOLUTION.md)分别记录了 JIT 和 Native AOT、直接挂起和自旋、合批、增量计算、块宽与内存布局的收益和代价。

## 历史对照（16 轮）

每个实现从相同的输入读取实体 ID 和三个整数列，逐行执行 `(long)x * y + z + id + 1` 并累加。这里测的是已经准备好数据后连续执行查询的时间。下表每组各取十个外部实现中查询中位数最低者。四组均使用同一套 SparseJoin 配置。数据按列批量导入，每块覆盖 65,536 个 ID。专用线程组最多分为 16 个分区，各分区使用支持 AVX-512F 的计算内核。

| 输入 | 命中实体 | SparseJoin（微秒） | 最快的外部实现 | 对照（微秒） | SparseJoin 首次构建（毫秒） |
|---|---:|---:|---|---:|---:|
| 小规模 | 8,250 | 0.999 | Flecs | 1.609 | 15.289 |
| 稀疏 | 25,347 | 2.203 | Flecs | 4.819 | 32.393 |
| 百万随机 | 1,056,774 | 25.100 | Bevy ECS | 72.500 | 73.483 |
| 百万升序 | 1,056,774 | 23.900 | Bevy ECS | 79.950 | 62.698 |

![四组连续查询的中位数和跨进程四分位区间](results/fast-read/query.svg)

小规模组中，SparseJoin 首次构建需要 15.29 毫秒，Flecs 为 3.23 毫秒。百万随机组中，专用线程休眠后首次查询需要 326.5 微秒。连续执行的测量适合估计重复读取的吞吐量，用它估计每帧首次查询的延迟会过于乐观。

[完整结果](PAPER.md)列出了所有库的查询时间、首次构建成本和库内消融。每组每个实现运行 16 个独立进程，逐批校验结果。[逐批数据](results/fast-read/samples.csv)和[离线核验程序](experiments/verify_fast.py)都在仓库内。

## 早期实验中的缓存成本

在 2,097,152 个实体中，1,238,813 个同时满足五个组件条件。下表比较同一项计数任务，单位为微秒。前两行从已经创建好的查询开始计时，后两行包括创建查询、填充缓存和释放缓存。

| 五列计数任务 | 不缓存 | 缓存 | 耗时变化 |
|---|---:|---:|---:|
| 首次填充，计数一次 | 142.00 | 202.60 | 增加 42.7% |
| 已填充，计数一次 | 142.00 | 39.65 | 减少 72.1% |
| 整个周期只计数一次 | 142.60 | 201.30 | 增加 41.2% |
| 整个周期共计数八次 | 1,141.30 | 467.60 | 减少 59.0% |

两个查询共享三个必要条件时，可以只缓存这三个条件。两次五列计数的合计时间从 290.43 降到了 180.68 微秒。若要把五列数值都复制到新快照，交集缓存没有显示出稳定的加速效果。同样的五个筛选条件下，只复制两列会把完整重建时间从 29.05 降至 14.77 毫秒。

![五列计数的复用次数与变更位置如何影响耗时](results/ablations/effects.svg)

在另一组有 1,048,576 个实体的实验中，同样移除 10,485 个实体的某一列，集中更新只使 11 块失效，随机更新则使 1,024 块全部失效。前者用缓存节省 69.1% 的计数时间，后者多花 27.1%。如果只改数值，成员交集仍有效，刷新快照时还能复用未改的列。随机修改一列时，增量刷新中整块复制耗时 14.77 毫秒，复用其余四列只需 2.40 毫秒。

## 对照项目和源码

[筛选记录](SELECTION.md)列出了候选范围及 2026 年 12 月 29 日的 Star 数。历年组取六个项目，近两年组取四个项目。下面给出上游版本和直接调用其查询接口的适配程序。[构建说明](BENCHMARKS.md)列出了依赖和编译参数。

| 分组 | 上游项目 | 版本或提交 | 调用代码 |
|---|---|---|---|
| 历年 1 | [Bevy ECS](https://github.com/bevyengine/bevy) | 0.20.1 | [Rust](baselines/rust/src/main.rs) |
| 历年 2 | [EnTT](https://github.com/skypjack/entt) | 4.0.0 | [C++](baselines/entt/main.cpp) |
| 历年 3 | [Flecs](https://github.com/SanderMertens/flecs) | 4.2.0 | [C / C++](baselines/flecs/main.cpp) |
| 历年 4 | [Entitas](https://github.com/sschmid/Entitas) | 37547d1 | [C#](baselines/entitas/Program.cs) |
| 历年 5 | [Specs](https://github.com/amethyst/specs) | 0.20.0 | [Rust](baselines/rust/src/main.rs) |
| 历年 6 | [EntityX](https://github.com/alecthomas/entityx) | ed7c537 | [C++](baselines/entityx/main.cpp) |
| 近两年 1 | [Ark](https://github.com/mlange-42/ark) | 0.8.4 | [Go](baselines/ark/main.go) |
| 近两年 2 | [Ritmo](https://github.com/typeonce-dev/ritmo) | 0.30.0 | [JS](baselines/ritmo/main.mjs) |
| 近两年 3 | [Frent](https://github.com/itsBuggingMe/Frent) | 0.9.1-beta | [C#](baselines/frent/Program.cs) |
| 近两年 4 | [GOKe](https://github.com/kjkrol/goke) | 3.10.0 | [Go](baselines/goke/main.go) |

## 实验资料与适用范围

- [早期消融实验](results/ablations/)覆盖 132 种配置，保留了 4,920 批原始记录。研究对象包括常驻位图、交集缓存、列投影、列共享、增量刷新、块宽、查找索引、向量化和并行调度。
- [块宽对照](results/bridge/)在相同输入上复测了[原三列版本](DESIGN.md)和通用库，保留 1,200 批原始记录。[早期横评](COMPARISON.md)记录了原三列版本的完整结果。
- 库采用单写多读模型。读者可以并发遍历已发布的快照。创建和修改实体、维护缓存及刷新快照需要串行执行。默认稠密列按 ID 上限分配值数组，可为不同列选择分页或紧凑布局，外部 ID 跨度很大时宜先映射到紧凑编号。通用库与 Unity 的同步和任务调度由接入方负责。
