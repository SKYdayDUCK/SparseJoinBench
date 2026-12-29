# 如何复现跨框架对照

[首页与主要结果](README.md) · [快照的存储与计算](DESIGN.md) · [运行脚本](compare.py) · [逐次计时](results/frameworks/samples.csv)

## 1　基准与依赖

每个进程读同一份二进制文件，使用自己的容器构建数据，随后反复读取同时具有三种组件的实体。同一输入在所有进程中的实体 ID、组件值和各列插入顺序完全相同。各实现可按原生机制重新组织数据。

| 对照 | 固定版本和源码 | 调用方式 |
|---|---|---|
| SparseJoinBench | [.NET 8 快照](JoinSnapshot.cs) | 构建时形成三列交集，查询时读取四个紧密数组。有 AVX2 时用向量指令，大集合由 `Parallel.For` 分区 |
| EnTT | [v4.0.0](https://github.com/skypjack/entt/tree/85c6bba014049b5de8fad49d25424df2f1f6a8c1) · [调用代码](baselines/entt/main.cpp) | 三种组件都交由同一个 [full-owning group](https://github.com/skypjack/entt/blob/v4.0.0/docs/md/entity.md) 管理，调用 `group.each` 顺序访问实体和三列组件 |
| Specs | [0.20.0](https://docs.rs/specs/0.20.0/specs/) · [调用代码](baselines/specs/src/main.rs) · [依赖锁](baselines/specs/Cargo.lock) | 三种组件均用 `DenseVecStorage`。对实体和三个存储分别调用 [join](https://docs.rs/specs/0.20.0/src/specs/join/mod.rs.html) 与 [par_join](https://docs.rs/specs/0.20.0/src/specs/join/par_join.rs.html) |
| Shipyard | [0.11.5](https://docs.rs/shipyard/0.11.5/shipyard/) · [调用代码](baselines/shipyard/src/main.rs) · [依赖锁](baselines/shipyard/Cargo.lock) | 用 [原生并行迭代器](https://docs.rs/shipyard/0.11.5/shipyard/trait.IntoIter.html) 访问三个组件视图，取得实体 ID 和三列值 |

EnTT 默认实体标识符给实体编号留了 20 位。百万组有 2,097,152 个可用编号，因此调用程序使用 EnTT 支持的 [64 位枚举类型](https://github.com/skypjack/entt/blob/v4.0.0/src/entt/entity/entity.hpp)。创建实体时逐个检查实际编号是否与输入 ID 一致。EnTT 在建立组时可重排组件，以便直接访问。Rust 两个库使用各自提供的并行接口。驱动程序只控制进程先后顺序，未为第三方查询另写并行循环。

## 2　构建与运行

采集机器为 AMD Ryzen 9 7945HX，16 核、32 个逻辑处理器，Windows x64。使用 .NET SDK 9.0.305、.NET 8.0.20、MSYS2 UCRT64 GCC 16.1.0、Rust 1.101.0（MSVC x64）和 Python 3。C# 关闭分层编译。C++ 与 Rust 按本机可用指令集优化，编译产物应在目标机器上重新生成。

从准备放置项目的目录打开 PowerShell。准备好 Git、.NET SDK、GCC、Cargo、MSVC 链接工具和 Python 3.10 或更新版本。以下命令只在 `.bench` 下下载 EnTT，两个 Rust 依赖由 Cargo 依据锁文件获取。

~~~powershell
git clone https://github.com/SKYdayDUCK/SparseJoinBench.git
Set-Location SparseJoinBench
New-Item -ItemType Directory -Force .bench | Out-Null

dotnet build -c Release
dotnet bin/Release/net8.0/SparseJoinBench.dll --verify

git clone --depth 1 --branch v4.0.0 https://github.com/skypjack/entt.git .bench/entt-src
git -C .bench/entt-src rev-parse HEAD
g++ -O3 -DNDEBUG -std=c++20 -march=native -I .bench/entt-src/single_include baselines/entt/main.cpp -o .bench/entt.exe

$env:RUSTFLAGS = "-C target-cpu=native"
cargo build --release --locked --manifest-path baselines/specs/Cargo.toml
cargo build --release --locked --manifest-path baselines/shipyard/Cargo.toml

python compare.py --entt .bench/entt.exe --specs baselines/specs/target/release/specs-bench.exe --shipyard baselines/shipyard/target/release/shipyard-bench.exe --out .bench/official --runs 5 --threads 16
python report.py .bench/official/summary.csv .bench/official/query.svg
~~~

`compare.py` 会自动调用 `--generate` 生成三份输入，完成所有进程后写出汇总表。复测时可以给 `--out` 指定新目录。脚本的 `--threads` 只设置 Rust 子进程的 `RAYON_NUM_THREADS`。C# 根据命中数及可见处理器数选择分区数，上限为 16。EnTT 使用单线程组遍历。具体有多少任务同时运行由各自的运行时和系统调度决定。

## 3　输入和校验

[数据生成器](ScaleBench.cs)对每个规模使用种子 `20261229`。从 0 到最大 ID 建立一个数组，连续打乱三次。每次取数组前部形成一列，并将 ID 分别与 113、239、349 按位异或，得到对应组件的实际整数值。生成后，程序用独立的成员表计算命中数和参考校验和。

| 文件 | 可用 ID 数 | 速度 | 位置 | 生命值 | 三列交集 |
|---|---:|---:|---:|---:|---:|
| random.bin | 2,097,152 | 1,468,006 | 1,677,721 | 1,887,436 | 1,056,774 |
| sorted.bin | 2,097,152 | 1,468,006 | 1,677,721 | 1,887,436 | 1,056,774 |
| small.bin | 1,048,576 | 104,857 | 419,430 | 629,145 | 25,347 |

`sorted.bin` 由 `random.bin` 的三列分别按 ID 排序产生。升序描述的是输入顺序。排序属于输入准备，各引擎的建表和分组操作单独计时。

文件采用小端序。头部是 4 个 32 位整数，分别记录可用 ID 数和三列的长度。随后依次写入速度、位置和生命值列，每个条目依次存放 32 位 ID 和 32 位值。基准读取条目中已有的值。复现时可用 [SHA256SUMS](results/frameworks/SHA256SUMS) 核对三个文件的内容。

每个命中实体对结果的贡献为 `(int64)速度 × 位置 + 生命值 + ID + 1`，所有项相加得到本次查询的校验和。命中数由快照长度、组长度或计时外的原生迭代统计得到。脚本逐行检查命中数、查询结果、样本序号和耗时。[参考值](results/frameworks/reference.csv)与某个样本不一致时脚本会报错。

## 4　计时与统计

- **构建**从输入解码完毕后开始。SparseJoinBench 对输入求交，建立只读数组。EnTT、Specs 和 Shipyard 创建完整实体集合并按列插入组件，EnTT 还会建立拥有三列的组。这个指标表示从已解码输入准备各自数据结构所花的时间。完整 ECS 还保留交集以外的组件和实体管理能力。
- **查询**在构建后预热 3 次，接着逐次测量 15 次。每次计时包含遍历、读取、计算和结果合并，使用并行接口时包含调度和等待。结果是一个 64 位整数。输入解码、磁盘读写、输出格式化和外部校验均在查询计时之外。
- **运行顺序**由脚本轮换。每个场景的每个接口分别启动独立进程，每次只运行一个进程。5 轮、3 个场景、5 个接口共 75 个进程，记录 1,125 个查询样本。每个组合在 5 个进程中各测 15 次。
- **统计**先在单进程内对 15 个耗时排序，取第 8 个为中位数、第 14 个为 P90，再分别取 5 个进程对应统计量的中位数。构建时间每个进程只测一次，.NET 端可能包含首次调用时的即时编译开销。[汇总表](results/frameworks/summary.csv)中 `ratio` 为当前行的查询耗时除以同场景的 SparseJoinBench 查询耗时。

[原始记录](results/frameworks/samples.csv)以纳秒为单位记录耗时，同一进程的 `build_ns` 在 15 行中重复出现，求和时只计一次。估算连续重复 N 次查询的成本时，可以用构建耗时加 N 倍查询耗时。该估算假设期间的组件与成员都保持不变，并沿用预热后的执行速度。
