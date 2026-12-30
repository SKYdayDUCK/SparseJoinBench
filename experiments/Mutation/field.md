# 十个外部 ECS 与两档 SparseJoin 的动态对照

[field.py](field.py) 在每个进程内创建 1,048,576 个实体，执行[相同的更新轨迹](README.md#输入和更新)。每步改动 32 处，随后连续读取 1、8、64 次。各程序自行生成数据，无需静态实验的输入文件。

此前三方动态对照中，SparseJoin 在计时前完整求和一次，Bevy、EnTT、Flecs 没有这一步。本次十二个程序统一省去预读。SparseJoin 的 `cold` **仅表示省去预读**，仍会导入数据和首次刷新，不清空处理器缓存。Update8、Update16 分别执行 `full 256 update reuse 8 timed cold` 和 `full 256 update reuse 16 timed cold`，均复用布局，每次完整遍历，不缓存求和结果。

### 四个可见处理器下的对照

`--profile four --native` 将前两项替换为 `Default` 和 `Single4`。前者使用同步世界和默认查询，通过 `Snapshot.Sum` 自动分区。后者显式选择单写者，按 256 行分块，使用三个后台线程加提交者，并在导入期间启动线程。两者使用相同输入和 `Int32Wide.Checksum`。外部入口和参数保持原样，包括 Bevy 与 Specs 请求的 16 个线程。启动器限制可见 CPU，各个任务池仍沿用原来的线程设置。各自的启动、调度和等待均计入进程总成本。

`--profile gaps --native` 使用 `Default` 和 `PreparedGap`。两者都保留世界同步、1,024 行分块、三列稠密存储、自动分区与逐行求和。后者为查询选择 `IdStorageMode.SingleGap`，加载期间另向线程池投递一个空的四分区并行循环，在进入更新前等待它完成。此处没有预读实体，也不保证运行时立即启用四条线程。两种配置都不创建专用线程组。

`--profile release --native` 使用 `Default` 和 `BatchBlock`。默认组沿用上段配置中的 `Default`。另一组在同步世界上启用 256 行分块、按需分配的代次页、连续的 X、按 256 行分页的 Y 和 Z、整页共享、`SingleGap` 和上一布局复用。加载时准备三个后台线程，提交者也参与求和。每步在计时区间内生成 32 个输入并批量更新、移除或设置。两组每一步都重新刷新并全量求和。与上一段使用相同的四核绑定命令，替换配置名和输出目录即可。完整步骤见[本轮验收](../../PORTABILITY.md#第十八轮)。

比较每步写入到读取结束时，准备已完成。要衡量从加载开始的延迟，另用同一二进制执行 `cold.py --prepared`，查看 `first_ns`。进程峰值、CPU 时间和整程耗时也包含准备。见[分项消融与十方结果](../../results/GAPS.md)和[独立运行命令](../../PORTABILITY.md#单缺口布局和首次并行查询)。

[采集命令与验收](../../PORTABILITY.md#四核运行和默认同步)包括亲和性、内部消融、多写者和十方复算。另见[结果](../../results/FOUR_CPU.md)。

## 各个项目实际执行了什么

下表列出实际适配器。版本与开源地址列在[对照项目表](../../README.md#对照项目和源码)。库代码使用锁定的上游版本。新增文件负责构造负载、调用公开接口、计时及输出。没有把外部框架重新实现成另一个数据结构。

| 项目 | 修改和读取 |
| --- | --- |
| [Bevy](../../baselines/rust/examples/mutation.rs) | 通过实体修改 X、移除或恢复 Z，任务池配置 16 个线程，并行归并 OriginalId 和三列值。 |
| [EnTT](native.cpp) | 维护拥有组件的分组，按实体号改值和增删，遍历组内三项齐全的实体。 |
| [Flecs](native.cpp) | 改值后调用变更通知，通过缓存查询逐表访问三列。 |
| [Entitas](../../baselines/entitas/Mutation.cs) | 替换或增删组件，每次求和取出当前 Group 的成员数组并逐个读组件。 |
| [Specs](../../baselines/rust/examples/specs_mutation.rs) | 使用 DenseVecStorage 与并行连接查询，Rayon 线程池为 16 个线程。 |
| [EntityX](../../baselines/entityx/mutation.cpp) | 按实体 ID 修改组件，每次经三组件视图遍历。 |
| [Ark](../../baselines/ark/main.go) | 通过单组件映射修改实体，经三组件过滤器按表读取，减去 ID 基址。 |
| [Ritmo](../../baselines/ritmo/main.mjs) | 在当前系统内查找目标，用命令增删组件，写入计时包含提交。Inspector 同时读取原始编号和三列值，每段最多 512 行，随后将小计转为 BigInt。 |
| [Frent](../../baselines/frent/Mutation.cs) | 通过实体句柄改值与增删，查询时按块访问组件和实体。 |
| [GOKe](../../baselines/goke/main.go) | 查询定位实体，命令缓冲处理结构变化，写入计时包含系统执行和同步，读取使用查询游标。 |

外部实现都在三批读取结束后统计命中数。SparseJoin 的命中数来自更新后的快照。创建实体、建立索引和统计命中虽不属于累计查询耗时，仍计入整进程成本。外部实现表里的 `refresh_ns=0` 表示这项工作没有独立计时。比较完成一项业务操作所需的时间，应优先看 `total_us`。

## 构建

在仓库根目录使用 Python 3.9+。按 [BENCHMARKS.md 的固定版本及构建步骤](../../BENCHMARKS.md#构建)准备工具链和上游源码，外部检出目录放在 `.bench`。按 [Mutation 构建说明](README.md#在仓库根目录复现)构建 Bevy 的 `mutation` 示例、EnTT 和 Flecs 的 `mut-entt`、`mut-flecs`，无需运行其中的五轮实验。用本次源码重新构建所有适配器。

下列命令可在 Linux Bash 和 Windows PowerShell 逐行执行。Windows 把 Go 输出名改为 `mut-ark.exe` 和 `mut-goke.exe`。Rust 示例沿用 Bevy 的构建参数。本机编译时，两份 Rust 程序都要设置 `RUSTFLAGS="-C target-cpu=native"`，Linux 需先 `export RUSTFLAGS="-C target-cpu=native"`，Windows 使用 `$env:RUSTFLAGS="-C target-cpu=native"`。

```text
cargo build --release --locked --manifest-path baselines/rust/Cargo.toml --example specs_mutation
go -C baselines/ark build -o ../../.bench/mut-ark .
go -C baselines/goke build -o ../../.bench/mut-goke .
dotnet build baselines/entitas/EntitasBench.csproj -c Release
dotnet build baselines/frent/FrentBench.csproj -c Release
npm ci --prefix baselines/ritmo --ignore-scripts --no-audit --no-fund
dotnet build experiments/Mutation/Mutation.csproj -c Release
```

EntityX 在 Linux 上按以下模板生成配置头并编译。Windows 使用 BENCHMARKS.md 中的 PowerShell 配置头生成命令，把编译命令中的 `baselines/entityx/main.cpp` 换为 `baselines/entityx/mutation.cpp`，输出改为 `.bench/mut-entityx.exe`。

```bash
ex=.bench/entityx-src
gen=.bench/entityx-generated
mkdir -p "$gen/entityx"
sed -e 's/@ENTITYX_MAX_COMPONENTS@/64/g' -e 's/@ENTITYX_DT_TYPE@/double/g' "$ex/entityx/config.h.in" > "$gen/entityx/config.h"
g++ -std=c++20 -O3 -march=native -DNDEBUG -I"$gen" -I"$ex" baselines/entityx/mutation.cpp "$ex/entityx/Entity.cc" "$ex/entityx/Event.cc" "$ex/entityx/help/Pool.cc" -o .bench/mut-entityx
```

JIT 使用 `experiments/Mutation/bin/Release/net8.0/Mutation.dll` 和相邻的 SparseJoin.dll。另测本机 Native AOT 时安装本机链接工具，在目标机器执行下列命令。Windows x64 将 `linux-x64` 改为 `win-x64`。目标运行时为 8.0.34，产物仅适合兼容 CPU。

```text
dotnet publish experiments/Mutation/Mutation.csproj -c Release -f net8.0 -r linux-x64 --self-contained true -p:RuntimeFrameworkVersion=8.0.34 -p:PublishAot=true -p:IlcInstructionSet=native -p:IntermediateOutputPath=obj/field-native/ -p:OutputPath=bin/field-native/ -o .bench/field-native
```

## 采集与离线复核

Linux Bash 示例一次定义全部外部入口。每个输出目录须尚未存在。可将 `--runs 12` 改为 `--runs 1` 并另选目录试跑，配置会记录 `trial=true`，单轮数据不能用于正式排名。

```bash
external=(
  --bevy baselines/rust/target/release/examples/mutation
  --entt .bench/mut-entt --flecs .bench/mut-flecs
  --specs baselines/rust/target/release/examples/specs_mutation
  --entityx .bench/mut-entityx --ark .bench/mut-ark --goke .bench/mut-goke
  --entitas baselines/entitas/bin/Release/net8.0/EntitasBench.dll
  --frent baselines/frent/bin/Release/net8.0/FrentBench.dll
  --node node --ritmo baselines/ritmo/main.mjs
)
python3 -B experiments/Mutation/field.py "${external[@]}" --dll experiments/Mutation/bin/Release/net8.0/Mutation.dll --runs 12 --out .bench/field-jit
python3 -B experiments/Mutation/field.py "${external[@]}" --native --dll .bench/field-native/Mutation --runs 12 --out .bench/field-aot
python3 -B experiments/Mutation/field.py --verify .bench/field-jit
python3 -B experiments/Mutation/field.py --verify .bench/field-aot
```

Windows PowerShell 对应调用如下。

```powershell
$external = @(
  '--bevy', 'baselines/rust/target/release/examples/mutation.exe',
  '--entt', '.bench/mut-entt.exe', '--flecs', '.bench/mut-flecs.exe',
  '--specs', 'baselines/rust/target/release/examples/specs_mutation.exe',
  '--entityx', '.bench/mut-entityx.exe', '--ark', '.bench/mut-ark.exe', '--goke', '.bench/mut-goke.exe',
  '--entitas', 'baselines/entitas/bin/Release/net8.0/EntitasBench.dll',
  '--frent', 'baselines/frent/bin/Release/net8.0/FrentBench.dll',
  '--node', 'node', '--ritmo', 'baselines/ritmo/main.mjs'
)
python -B experiments/Mutation/field.py @external --dll experiments/Mutation/bin/Release/net8.0/Mutation.dll --runs 12 --out .bench/field-jit
python -B experiments/Mutation/field.py @external --native --dll .bench/field-native/Mutation.exe --runs 12 --out .bench/field-aot
python -B experiments/Mutation/field.py --verify .bench/field-jit
python -B experiments/Mutation/field.py --verify .bench/field-aot
```

驱动直接运行 Bevy、EnTT、Flecs、Specs、EntityX 的专用入口。Ark、Goke 自动附加 `--mutation`，Entitas、Frent 使用 `dotnet <DLL> --mutation`，Ritmo 使用 `node main.mjs --mutation`，动态逻辑在 main.mjs 内。即使 SparseJoin 使用 Native AOT，也需要 dotnet 和 Node。保留相邻的 Entitas.dll、Frent.dll 和 Ritmo 的 package-lock.json。采集前后核对入口与指定依赖的 SHA256。离线核验重建轮序、命中数、批次校验和及汇总表，不能从记录还原源码身份或重新测量时间。

## 统计口径

每批按 Williams 设计串行启动 12 轮。每个配置在每个位置出现一次，每对不同配置作为同轮有序相邻项出现一次。各进程单列首个四步循环，随后三个循环取进程内中位数，再取 12 个进程的中位数。累计到第 1、9、73 次读取时，在同一步内加总读取耗时，写入和刷新各计一次。

| 文件 | 正式采集预期数据行数 | 内容 |
|---|---:|---|
| config.json | — | 参数、顺序、试跑标识和摘要 |
| raw.csv | 6,912 | 144 个进程各 48 批 |
| processes.csv | 144 | 整进程墙钟、CPU 时间与峰值内存 |
| summary.csv | 144 | 稳态四事件和三个读取端点 |
| stages.csv | 288 | 首循环与稳态分列 |
| compare.csv | 118 | 两档各 59 项，对照十个外部实现 |
| all-configs.csv | 118 | 两档各自对照其余 11 个配置 |

比值为固定候选中位数除以同项最低对手中位数。胜平负逐轮与当轮最小值比较，任一侧为零的轮次不排名。外部实现的维护成本分布在写入和读取中，刷新不单独横比。各语言的初始化、命中计数方式、线程池和实际并行度有差异，进程指标还包括启动和建库。JIT 和 Native AOT 分批解读，每档只对照同批外部程序。

## 分别与十个实际程序比较

若要检查每个项目的逐轮结果，用 [field_pairs.py](field_pairs.py) 读取正式数据。以下命令先验证所有来源表，再生成或核对两档分区数各自与十个项目的 59 项对照，共 1,180 行。文件名须尚未存在。`best` 表示该行指定外部程序的中位数。`wins`、`ties` 和 `losses` 只对这两个程序逐轮计数。Windows 将 `python3` 改为 `python`。

~~~bash
python3 -B experiments/Mutation/field_pairs.py --root .bench/field-aot --out .bench/field-pairs.csv
python3 -B experiments/Mutation/field_pairs.py --root .bench/field-aot --verify .bench/field-pairs.csv
~~~

## 单独测量预读

若要知道预读本身会改变多少时间，不能把前后两轮外部排名直接相减。[预读消融](preread.py)固定一份程序，分别在 8 和 16 分区下开启或跳过一次完整求和。其余参数与本轮十方对照完全相同。Warm 表示在第一次写入前预读一次，Cold 表示跳过。每个进程都重新建库，不复用另一配置的查询状态。四种组合轮换四轮后再重复两组，共 12 轮。

~~~bash
python3 -B experiments/Mutation/preread.py --native --dll .bench/field-native/Mutation --out .bench/preread
python3 -B experiments/Mutation/preread.py --verify .bench/preread
~~~

Windows 改用 `Mutation.exe`，Python 入口用 `python`。用 JIT 时去掉 `--native`，传入上面的 Mutation.dll。每种发布方式独立保存 48 个进程、2,304 条原始批次、48 条稳态汇总和 96 条分阶段记录。预读发生在首次写入计时前，消耗计入进程总时间。
