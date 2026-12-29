# 复现十个开源 ECS 与只读快照的查询实验

[通用库复测](PAPER.md) · [原实验结论](COMPARISON.md) · [候选项目筛选](SELECTION.md) · [快照实现](DESIGN.md) · [基准程序](baselines/) · [逐批计时](results/frameworks/samples.csv)

## 固定三列版本的实验环境

采集机器为 AMD Ryzen 9 7945HX，16 核、32 个逻辑处理器，Windows x64。使用 .NET SDK 9.0.305、.NET 8.0.20、MSYS2 UCRT64 GCC 16.1.0、Rust 1.101.0（MSVC x64）、Go 1.27.5、Node.js 24.24.0 和 Python 3.12.9。C# 关闭分层编译。C、C++ 与 Rust 按本机可用指令集优化，编译产物应在目标机器上重新生成。

通用库复测沿用相同的外部程序接口和输入文件。该轮 .NET 项目使用 SDK 10.0.100-rc.1.25451.107，目标运行时为 .NET 8.0.20。构建完以下依赖并定义参数数组后，按[研究报告第 12 节](PAPER.md)运行新版横评和间隔调用实验。

## 构建

在 PowerShell 中按顺序执行下列命令。编译 Rust 时需安装 MSVC 链接工具。外部源码放在 `.bench` 下，按记录的提交或标签检出。Rust 的 [Cargo.lock](baselines/rust/Cargo.lock)、Go 的 [Ark 校验文件](baselines/ark/go.sum)与 [GOKe 校验文件](baselines/goke/go.sum)、JavaScript 的 [package-lock.json](baselines/ritmo/package-lock.json)记录了解析出的依赖。

~~~powershell
git clone https://github.com/SKYdayDUCK/SparseJoinBench.git
Set-Location SparseJoinBench
New-Item -ItemType Directory -Force .bench | Out-Null

dotnet build -c Release
dotnet bin/Release/net8.0/SparseJoinBench.dll --verify

python -m unittest -v test_compare

git clone https://github.com/sschmid/Entitas.git .bench/entitas-src
git -C .bench/entitas-src checkout --detach 37547d1bd280f3f1c1ef7edb44f2a206660fbfb4
dotnet build baselines/entitas/EntitasBench.csproj -c Release
dotnet build baselines/frent/FrentBench.csproj -c Release

git clone --depth 1 --branch v4.0.0 https://github.com/skypjack/entt.git .bench/entt-src
git -C .bench/entt-src rev-parse HEAD
g++ -O3 -DNDEBUG -std=c++20 -march=native -I .bench/entt-src/single_include baselines/entt/main.cpp -o .bench/entt.exe

git clone --depth 1 --branch v4.2.0 https://github.com/SanderMertens/flecs.git .bench/flecs-src
gcc -O3 -DNDEBUG -march=native -c .bench/flecs-src/distr/flecs.c -o .bench/flecs.o
g++ -O3 -DNDEBUG -std=c++20 -march=native -I .bench/flecs-src/distr baselines/flecs/main.cpp .bench/flecs.o -ldbghelp -lws2_32 -o .bench/flecs.exe

git clone https://github.com/alecthomas/entityx.git .bench/entityx-src
git -C .bench/entityx-src checkout --detach ed7c537aeef4099ade079189715aa1098e0a4fbb
$ex = '.bench/entityx-src'
$gen = '.bench/entityx-generated'
New-Item -ItemType Directory -Force -Path "$gen/entityx" | Out-Null
(Get-Content -Raw "$ex/entityx/config.h.in").Replace('@ENTITYX_MAX_COMPONENTS@','64').Replace('@ENTITYX_DT_TYPE@','double') | Set-Content -Encoding ascii "$gen/entityx/config.h"
g++ -std=c++20 -O3 -march=native -DNDEBUG -I"$gen" -I"$ex" baselines/entityx/main.cpp "$ex/entityx/Entity.cc" "$ex/entityx/Event.cc" "$ex/entityx/help/Pool.cc" -o .bench/entityx.exe

$env:RUSTFLAGS = "-C target-cpu=native"
cargo build --release --locked --manifest-path baselines/rust/Cargo.toml

go -C baselines/ark build -o ../../.bench/ark.exe .
go -C baselines/goke build -o ../../.bench/goke.exe .
npm ci --prefix baselines/ritmo --ignore-scripts --no-audit --no-fund
~~~

## 运行

~~~powershell
$engines = @(
  '--entt', '.bench/entt.exe', '--flecs', '.bench/flecs.exe', '--entityx', '.bench/entityx.exe',
  '--rust', 'baselines/rust/target/release/rust-bench.exe', '--ark', '.bench/ark.exe', '--goke', '.bench/goke.exe',
  '--frent', 'baselines/frent/bin/Release/net8.0/FrentBench.dll',
  '--entitas', 'baselines/entitas/bin/Release/net8.0/EntitasBench.dll'
)
python compare.py @engines --check-only
python compare.py @engines --out .bench/official --runs 5 --threads 16
python report.py .bench/official/summary.csv .bench/official/query.svg
~~~

`--check-only` 会逐一运行 11 个实现。第一组小数据的三个命中实体合计为 −5,600,000,025，覆盖负值、零值和超出 32 位的乘积。第二组数据的三列两两相交，但三列的共同交集为空，结果应为 0。检查样例只验证逻辑，允许耗时为零。正式样本的构建和批次耗时都必须大于零。

正式测量时，`compare.py` 调用项目的 `--generate` 命令创建四个二进制文件，所有实现从中读取相同的输入。输出目录必须尚不存在。脚本先在临时目录内运行，全部批次通过后才将目录改名为指定的路径。再次测试时可将两条命令里的 `.bench/official` 改成新的路径。独立生成输入和导出图表时，目标同名文件也必须尚不存在。如果装有多个 Node.js 版本，可通过 `--node` 指定可执行文件的路径。

`--threads 16` 给 Rust 进程设置 `RAYON_NUM_THREADS`。Specs 使用 Rayon，Bevy 使用同一参数创建自己的工作线程池。SparseJoinBench 根据命中数及可见处理器数选择分区数，最多 16 个。并行查询中的实际并发度由运行时和操作系统决定。

## 各框架如何读取组件

[原实验的对照表](COMPARISON.md)给出了十个上游项目和本仓库对应的调用代码。所有实现都通过实际查询取得 ID 和三列值。组或查询对象由框架自身管理。各适配程序没有预先保存每项乘积或最终结果。

- [EnTT](https://github.com/skypjack/entt/tree/85c6bba014049b5de8fad49d25424df2f1f6a8c1) 默认给实体编号留 20 位，无法容纳本次 2,097,152 个实体。[适配程序](baselines/entt/main.cpp)使用官方支持的 64 位实体类型。三组件组可重新排列存储。
- [Flecs](https://github.com/SanderMertens/flecs/tree/6566d4b7bdc597d0b74d5e0a4104d4ae6ac49402) 和 Ark 为框架本身保留了一些实体编号，查询时通过固定偏移还原输入 ID。Bevy 与 Ritmo 把原始 ID 存成额外的只读列。Bevy 在构建计时开始之前初始化工作线程池。其余实现直接读取实体编号或其中的索引。
- [Entitas](https://github.com/sschmid/Entitas/tree/37547d1bd280f3f1c1ef7edb44f2a206660fbfb4) 在构建时创建原生缓存组，并首次取得成员数组。实验只创建和读取实体，使用官方 `UnsafeAERC` 计数器。EntityX 使用官方配置模板的默认值，在源码目录之外生成配置头。
- [Ritmo](baselines/ritmo/main.mjs) 按 16,384 条一批提交写入命令。JavaScript 的 `Number` 能精确表示绝对值小于 2⁵³ 的整数。输入中每个组件值的绝对值小于 2²¹，因此连续 512 项的和可以精确表示。程序在每个块内最多累加 512 项就转为 `BigInt`，再对各段求和。输入超过这个值域时适配器会拒绝运行。
- [GOKe](baselines/goke/main.go) 创建每个实体时加入同一个零大小标签。这样创建出来的实体由库内工厂正常分配编号，查询条件仍然只有三列组件。Ark 和 GOKe 的 Windows 适配程序用 `QueryPerformanceCounter` 测量耗时，频率在基准开始前取得。

## 查询任务与校验

所有实现都读取三个独立的组件集合。每个条目包含实体 ID 和一个有符号 32 位组件值。每次查询找出同时拥有速度、位置和生命值的实体，读取三列值和实体 ID，计算 `(int64)速度 × 位置 + 生命值 + ID + 1` 并求和。

[输入生成器](ScaleBench.cs)对每个规模重新使用种子 `20261229`，创建一个从 0 到最大 ID 的数组，连续打乱三次。每次取数组前部形成一列，并将 ID 分别与 113、239、349 按位异或产生实际组件值。二进制文件已经包含这些值。计时期间每个接口都从各自存储中读取组件值。

| 文件 | 可用 ID 数 | 速度 | 位置 | 生命值 | 三列交集 | 每批查询次数 |
|---|---:|---:|---:|---:|---:|---:|
| small.bin | 16,384 | 11,468 | 13,107 | 14,745 | 8,250 | 128 |
| sparse.bin | 1,048,576 | 104,857 | 419,430 | 629,145 | 25,347 | 16 |
| random.bin | 2,097,152 | 1,468,006 | 1,677,721 | 1,887,436 | 1,056,774 | 1 |
| sorted.bin | 2,097,152 | 1,468,006 | 1,677,721 | 1,887,436 | 1,056,774 | 1 |

小规模组和随机百万组使用相同的目标密度，三列各占可用 ID 的 70%、80% 和 90%，向下取整。稀疏组保留了上一版较大的 ID 范围和较小的交集。升序组把随机百万组的每一列分别按实体 ID 排序，保持成员与组件值不变。这里的顺序是插入顺序，运行时各库可以重新组织数据。

文件采用小端序。头部为 4 个 32 位整数，分别记录可用 ID 数和三列的长度。随后依次存放速度、位置和生命值列，每个条目依次写入一个 32 位 ID 和一个 32 位值。[输入文件的 SHA-256](results/frameworks/SHA256SUMS)用来核对本地复现的数据是否一致。

生成器另用独立的成员表计算每个文件的[命中数和参考校验和](results/frameworks/reference.csv)。记单次查询的参考值为 S、每批执行次数为 K，批次校验和就是 S × K 按 64 位有符号整数回绕后的结果。每次读取都计入批次总和。脚本同时检查命中数、引擎名称、批次序号、迭代次数和计时有效性。这里验证的是命中总数与批次总和，无法逐项证明实体和每个值都相同。

## 计时方法

1. **构建**　数据读取和解码完成后，记录各实现准备查询的耗时。SparseJoinBench 形成固定的三列交集。通用 ECS 还要创建实体和保存交集以外的组件。构建耗时反映两种用途不同的准备工作。
2. **预热**　每个进程先执行 3 批查询，让首次调用的开销尽量留在计时之外。查询结果不写回输入，预热后沿用同一份数据。
3. **正式测量**　每个进程测量 15 批，计时包含查询、读取、计算、任务调度及归并。小规模组把 128 次完整调用合在一起计时，以降低计时器精度对短查询的影响。磁盘读写和 CSV 输出在查询计时区间之外。
4. **统计**　先以每批纳秒数除以该批的调用次数。将 15 个批均值从小到大排序，取第 8 个为中位数，第 14 个为 P90。同一时刻只运行一个基准进程，每轮将首个场景和首个实现各向后移动一位。五轮只覆盖 11 种实现起始顺序中的五种，仍可能有顺序效应。跨进程分别对中位数和 P90 再取中位数。批均值的 P90 表示批次间波动，无法据此推断游戏单帧延迟。
5. **留存**　[逐批计时](results/frameworks/samples.csv)中的 `build_ns` 在一个进程的 15 行内重复出现，统计构建时间时只计一次。[汇总表](results/frameworks/summary.csv)中的 `ratio` 等于当前行的单次耗时除以同场景的 SparseJoinBench 耗时。

一次正式采集共启动 5 × 4 × 11 = 220 个基准进程，留下 3,300 条批次记录。按各组的批量折算，计时区间内共执行 120,450 次完整查询。同一进程里的调用共享数据，统计时按进程汇总。

## 如何解读构建时间

如果从三列输入开始，准备一次数据后连续查询 N 次，可以用 `构建时间 + N × 单次查询时间` 估算总成本。若游戏已经维护好 ECS，建立额外快照的成本就要单独计算。记当前 ECS 单次查询耗时为 T，快照查询耗时为 Q，提取数据和建立快照的总耗时为 B，三者使用同一时间单位。只有 T 大于 Q 且 N × (T − Q) 大于 B 时，额外维护这份快照才节省时间。

本实验的构建计时从解码后的三列数据开始。已有 ECS 导出数据的耗时、组件每帧变化的比例、快照占用的额外内存都要在实际项目中另测。
