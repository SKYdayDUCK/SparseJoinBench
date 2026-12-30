# 稠密导入与首个结果

[dense.py](dense.py) 在同一个 Mutation 产物上比较十二种配置。每批固定分区上限 N 为 8 或 16，参数为 `full 256 update reuse N timed cold PROFILE trace`。每个进程重新创建 1,048,576 个实体，X、Y、Z 分别为编号对 251、241、239 取余加一。按[动态更新轨迹](README.md#输入和更新)连续完成四个循环，每步修改 32 处、刷新一次，再完整求和 1、8、64 次。初次刷新后无预读。

## 变体与顺序

| 编号 | PROFILE | 对照关系 |
|---:|---|---|
| 0 | entries | 原有 ID、值条目导入 |
| 1 | span | 按实体编号整列复制连续值 |
| 2 | direct | 回调直接填充连续列 |
| 3 | paged | 回调按每页 256 项填充 |
| 4 | share | 在 paged 上启用整页共享与写时复制 |
| 5 | vectors | 在 share 上共享相同的代次向量 |
| 6 | remove | 在 vectors 上改用 TryRemoveCurrent |
| 7 | range | 在 remove 上启用 LookupMode.Adaptive |
| 8 | overlap | 在 range 上用 Task.Run 调用 Prepare，使线程准备与导入重叠 |
| 9 | nocow | 从 range 仅关闭整页共享 |
| 10 | novector | 从 range 仅关闭代次向量共享 |
| 11 | directremove | 从 direct 仅改用 TryRemoveCurrent |

按 Williams 顺序串行运行 12 轮。首轮顺序为 `0,1,11,2,10,3,9,4,8,5,7,6`，每轮将所有编号加一后对 12 取余。每项在每个位置出现一次，每对不同配置作为同轮有序相邻项出现一次。各批按固定 N 和发布方式单独解读。

## 复现与复核

在仓库根目录按[构建说明](field.md#构建)重新生成 Mutation。以下命令使用 Python 3.9+，每次采集须指定新目录。Windows 可把 `python3` 换为 `python`，本机 Native AOT 入口使用 `.bench/field-native/Mutation.exe`。

```bash
python3 -B experiments/Mutation/dense.py --dll experiments/Mutation/bin/Release/net8.0/Mutation.dll --partitions 8 --out .bench/dense-jit-8
python3 -B experiments/Mutation/dense.py --verify .bench/dense-jit-8
python3 -B experiments/Mutation/dense.py --native --dll .bench/field-native/Mutation --partitions 16 --out .bench/dense-native-16
python3 -B experiments/Mutation/dense.py --verify .bench/dense-native-16
```

测前测后核对入口哈希，JIT 另核对相邻 SparseJoin.dll。配置、每组参数、轮序和 SHA256 保存在 `config.json`。离线复核按相同顺序重建五张表，检查命中、每批校验和、计时边界及摘要格式。它无法从记录证明产物来源。

## 读表

`trace.csv` 每个进程一行，共 144 行。前三列 run、order、engine 标识轮号、位置和变体。partitions 为分区上限，visible_cpus 为运行时可见的逻辑处理器数。

- import_ns 包括创建世界和生成、导入三列。build_ns 包括构造查询和初次刷新。
- ready_ns 从创建线程组前到首次写入前。overlap 在初次刷新后等待准备完成，等待已计入 ready，不能将准备时间与导入时间直接相加。首次写入前 started_workers 仅在 overlap 为 N−1，其他为 0。
- first_ns 从同一起点到第一次集中写入、刷新、读取完成，包含 ready，且不超过进程墙钟时间。各区间独立四舍五入，核对 ready 与 first 下界分别允许 2 和 3 纳秒误差。
- allocated_bytes 为建库开始前至可写之前调用线程的托管分配字节数，排除后台线程分配。进程峰值内存另见 processes.csv。copied_columns 是初次刷新实际复制的块列数。启用整页共享的六项为 0，其他为 4,096 块 × 3 列。

`raw.csv` 保留 6,912 条批次，`processes.csv` 保留 144 条墙钟、CPU 和峰值内存记录。`summary.csv` 共 144 行，写入与刷新仅计一次，累计至第 1、9、73 次读取。各端点先计算单步总时间，再取进程内后三个循环的中位数及跨进程中位数。`stages.csv` 共 288 行，分别报告首次循环与稳态。首次循环的操作计时从写入开始，与含建库的 first_ns 起点不同。

## 比较开关和组合

用 [dense_report.py](dense_report.py) 从一个发布方式、一档分区预算的完整结果生成两张表。每个目录独立核算，输出目录不能已经存在。

~~~bash
ROOT=.bench/dense-native-16
python3 -B experiments/Mutation/dense_report.py --root "$ROOT" --out "$ROOT/report"
python3 -B experiments/Mutation/dense_report.py --root "$ROOT" --verify "$ROOT/report"
~~~

每种配置有 72 项。沿用十方实验的 59 项，另计首循环和后续循环各四项刷新耗时，以及导入、首次构建、准备就绪、首个结果与调用线程分配五项。每一轮都只比较相同指标。比值为本项中位数除以对照中位数。任一侧为零时不计算该比值，逐轮计数时同样跳过零值。

- `ablations.csv` 有 936 行。前八对按上表从 entries 到 overlap，每次改变一个条件。另有 range 对 nocow、range 对 novector，以及 directremove 对 direct，分别检查单个开关在不同组合中的效果。最后两对分别以 range 和 overlap 对照 entries，衡量组合效果。
- `all-configs.csv` 有 864 行。每一项用其他十一个配置中最低的中位数作对照。胜负次数逐轮与当轮最小值比较。累计读取端点之间有关联，不能将这 72 项视为 72 次独立的实验。

## 十方复测

按 [field.md](field.md#采集与离线复核) 准备十个外部入口并定义 Bash 数组 `external`，可分别复测 range、overlap、densex、genpages 与 setcurrent。两档 Update8、Update16 同时应用选定配置，外部程序的参数保持不变，不输出 Trace 行。省略 `--profile` 沿用原有协议。

```bash
python3 -B experiments/Mutation/field.py "${external[@]}" --dll experiments/Mutation/bin/Release/net8.0/Mutation.dll --profile range --out .bench/field-range
python3 -B experiments/Mutation/field.py --verify .bench/field-range
python3 -B experiments/Mutation/field.py "${external[@]}" --native --dll .bench/field-native/Mutation --profile overlap --out .bench/field-overlap
python3 -B experiments/Mutation/field.py --verify .bench/field-overlap
```

要单独比较两种配置的影响，须保持发布方式、二进制与其他条件一致。

### 只让 X 连续存储

`densex` 用于十方对照和代数表实验，未加入原来的十二组消融。它沿用 `overlap` 的线程准备、查找与移除方式。唯一的布局差异是 X 通过 `InitializeDense` 按连续数组存储。X 经常被改值，Y 基本不变，Z 在相同编号上反复移除后又恢复初值。预先选择这个配置，可以观察写者不再分离 X 源页时，快照构建和内存成本会怎样变化。

先用同一入口检查配置。下列命令在 Linux 上执行，Windows 可加 `.exe` 后缀，直接传入 8 和 16。

~~~bash
for p in 8 16; do
  .bench/field-native/Mutation full 256 update reuse "$p" timed cold overlap trace
  .bench/field-native/Mutation full 256 update reuse "$p" timed cold densex trace
done
~~~

两档在首次写入前分别应已启动 7 或 15 个工作线程。初次刷新时，`overlap` 的三列都可共享完整源页，复制列数为 0。`densex` 需要为每个块单独复制 X，复制列数为 4,096。每次调用均应输出一条 Trace 和 48 条计时数据。逐行比较步号、读取次数、命中和校验和。上述功能检查不进入正式统计。

在 [field.md](field.md#采集与离线复核) 已定义的 Bash 数组上另起一批。十个项目全部重新运行，禁止从旧批借用任何一项计时。

~~~bash
D=.bench/field-densex
python3 -B experiments/Mutation/field.py "${external[@]}" --native --dll .bench/field-native/Mutation --profile densex --runs 12 --out "$D"
python3 -B experiments/Mutation/field.py --verify "$D"
python3 -B experiments/Mutation/field_pairs.py --root "$D" --out "$D/pairs.csv"
python3 -B experiments/Mutation/field_pairs.py --root "$D" --verify "$D/pairs.csv"
~~~

两档都固定使用相同的 X、Y、Z 存储方式。比较写入时单列一次改动的 32 个实体，比较端到端时间时纳入刷新和到相应端点的全部遍历。若要只改变一列并量化差异，使用[分页实验的四组同程序对照](../PageCost/README.md#复用整份块目录和改变单列存储方式)。

### 实体代数按需分页

`genpages` 与 `densex` 只相差一个选项。前者调用 `World.CreateDense(size, blockSize, pageGenerations: true)`，后者保留连续代数表。两个配置都以连续数组存 X，以 256 项的页存 Y、Z，并复用代数相同的快照向量。轨迹中只移除和恢复组件，实体编号从未复用。若要测试实体销毁和重建，另跑[编号复用实验](../GenerationReuse/README.md)。

用上文构建的同一份 Native AOT 程序，先比较开关两侧。在 Linux 上从仓库根目录执行以下命令。Windows 入口加 `.exe`。各组均输出 Trace，启动与刷新分开记录。

~~~bash
python3 -B experiments/Mutation/genpages.py --exe .bench/field-native/Mutation --out .bench/genpages
python3 -B experiments/Mutation/genpages.py --verify .bench/genpages
~~~

四种组合各运行十二次。四轮为一个周期，按 Williams 顺序轮换三次，每个配置在每个位置出现三次。每轮运行 `densex8`、`genpages8`、`densex16` 和 `genpages16` 各一次。两种配置的首次刷新都必须复制 4,096 个 X 块，后台线程数分别为 7 或 15。核对 48 个进程、48 条启动记录、2,304 条批次记录和 450 行配对结果。每对各有 59 项原有指标、8 项刷新、5 项启动和 3 项读取时间合计。配对差按候选减参照计算，先逐轮作差再取中位数。判断分页的影响时固定分区数。

十方对照关闭 Trace。按 [field.md](field.md#采集与离线复核) 定义外部入口，重新运行十二个程序。每一轮都保留两档分区，按档独立比较。

~~~bash
D=.bench/field-genpages
python3 -B experiments/Mutation/field.py "${external[@]}" --native --dll .bench/field-native/Mutation --profile genpages --runs 12 --out "$D"
python3 -B experiments/Mutation/field.py --verify "$D"
python3 -B experiments/Mutation/field_pairs.py --root "$D" --out "$D/pairs.csv"
python3 -B experiments/Mutation/field_pairs.py --root "$D" --verify "$D/pairs.csv"
~~~

采集和离线核验都检查样本顺序、步号、批次、命中、校验和以及汇总。离线核验只能检查文件间的一致性。比较两个批次的程序身份还需核对构建记录与实际文件摘要。

### 逐轮剔除

只对完整十二轮做这个检查。每次从十二个程序中一起删去同一轮，重新计算每个程序剩余十一轮的中位数，再找十个外部项目中的最低中位数。参照项目可以随删去的轮次变化。每个分区预算、每项指标有十二个结果，表中 `lower`、`ties`、`higher` 表示本库中位数较低、相同、较高的次数。保留零值，不计算比率。

~~~bash
D=.bench/field-genpages
python3 -B experiments/Mutation/field_sensitivity.py --root "$D" --out "$D/sensitivity.csv"
python3 -B experiments/Mutation/field_sensitivity.py --root "$D" --verify "$D/sensitivity.csv"
~~~

得到 118 项，每项的三列相加应等于 12。各子集共享十轮，不能当作十二次独立复现实验。它只回答结论是否对删去哪一轮敏感。

### 单独比较分区数和等待方式

实验固定 `genpages`，使用同一程序，保留每步的全部遍历。八种配置按 Williams 顺序轮换两个完整周期，合计十六轮。各组均先用 `Prepare` 请求启动全部后台线程。分区总数包括调用者。

~~~bash
python3 -B experiments/Mutation/genpages.py --scheduling --exe .bench/field-native/Mutation --out .bench/gen-scheduling
python3 -B experiments/Mutation/genpages.py --verify .bench/gen-scheduling
~~~

| 分区与策略 | 后台线程等待新任务 | 提交者等待计算完成 |
| --- | --- | --- |
| 4、6、8 或 16，timed | 最多自旋 500 μs | 最多自旋 500 μs |
| 16，park | 直接挂起等待 | 直接挂起等待 |
| 16，adaptive | 自旋到下一步将让出执行权 | 同左 |
| 16，short | 最多自旋 32 μs | 最多自旋 32 μs |
| 16，split | 最多自旋 32 μs | 最多自旋 500 μs |

每个等待策略都会先检查是否仍需等待。单个命令示例为 `Mutation full 256 update reuse 16 split cold genpages schedule`。检查 Trace 的配置名、分区总数、后台线程数和 4,096 次列复制，以及 128 个进程的 6,144 条批次和 2,100 行配对。对照 `short` 和 `split` 时，仅提交者等待上限变化。对照 `split` 和 16 分区 `timed` 时，仅后台等待上限变化。该组独立于十方排名。

### 按编号直接恢复组件

`setcurrent` 只改变 `genpages` 在第四步恢复 Z 的调用方式。写者知道当前槽位和要设置的值，两条路径都按原顺序写入同样的 32 个值。参照组先 `GetEntity` 再 `Set`，候选组使用 `TrySetCurrent` 并检查返回值。其余三个步骤、分页、线程、刷新和每次求和保持相同。这个负载从未回收实体编号。若业务要求修改某个历史实体，必须保留代数检查。

先按四组轮换顺序做六个周期、二十四轮同程序消融。8、16 分区的比较各自配对，检查 96 个进程、4,608 条批次、96 行 Trace 和 450 行配对。每个步骤的刷新只计算一次。

~~~bash
M=.bench/field-native/Mutation
python3 -B experiments/Mutation/genpages.py --restore --exe "$M" --out .bench/gen-restore
python3 -B experiments/Mutation/genpages.py --verify .bench/gen-restore
~~~

再运行 `setcurrent` 与十个外部项目的正式对照，不输出 Trace。用同一个本机程序重新采集，保持 [field.md](field.md#采集与离线复核) 中的外部入口。

~~~bash
D=.bench/field-setcurrent
python3 -B experiments/Mutation/field.py "${external[@]}" --native --dll "$M" --profile setcurrent --runs 12 --out "$D"
python3 -B experiments/Mutation/field.py --verify "$D"
python3 -B experiments/Mutation/field_pairs.py --root "$D" --out "$D/pairs.csv"
python3 -B experiments/Mutation/field_pairs.py --root "$D" --verify "$D/pairs.csv"
python3 -B experiments/Mutation/field_sensitivity.py --root "$D" --out "$D/sensitivity.csv"
python3 -B experiments/Mutation/field_sensitivity.py --root "$D" --verify "$D/sensitivity.csv"
~~~

两次十方实验评价的是各自完整程序。若要判断换一个写入接口对时间的影响，应查看同程序消融。

### 省略连续编号

建库时固定 1,048,576 个实体，每块 256 行。三种方式都用 `TrySetCurrent` 恢复 Z，保留相同的代次存储和快照语义，执行相同的更新和逐行计算。写入当前槽位时不验证历史代次。每次遍历都从数组读取编号或由当前行位置生成。

| profile | 快照编号存储方式 |
| --- | --- |
| `setcurrent` | 逐行编号 |
| `rangeids` | 只在块内所有有效编号命中时省略数组 |
| `runids` | 只要非空匹配在块内连续，就省略数组 |

按[构建步骤](field.md#构建)生成 Mutation。每组用同一个入口，采集到新目录。第一批用前两种方式，各测 8 与 16 分区，四组轮换 24 轮，共 96 个进程、4,608 批与 450 行配对结果。第二批同时对照三种方式，六组按首轮 0、1、5、2、4、3 的顺序每轮循环平移一位，共四个周期、24 轮、144 个进程、6,912 批与 1,125 行配对结果。一个进程对同一步只计一次写入和刷新，累计端点分别覆盖 1、9 和 73 次遍历。

~~~bash
M=.bench/field-native/Mutation
python3 -B experiments/Mutation/genpages.py --ids --exe "$M" --out .bench/implicit-ids
python3 -B experiments/Mutation/genpages.py --verify .bench/implicit-ids
python3 -B experiments/Mutation/genpages.py --contiguous --exe "$M" --out .bench/contiguous-ids
python3 -B experiments/Mutation/genpages.py --verify .bench/contiguous-ids
~~~

#### 怎样分辨节省与延迟分配

独立运行 [IdRanges](../IdRanges/Program.cs)。每进程先用 1,024 行预热，再对目标规模创建一个新世界。单线程依次测量第一次刷新、三列和编号的完整求和、两次遍历 `Block.Ids` 并累加编号。各段记录耗时与调用线程分配字节数。输入构造与独立校验在计时段之外。每组核对命中数、非空连续块数、三列求和及两遍编号和。首次访问要展开的所有编号至少各占 4 字节，核验不依赖特定的数组头大小。

~~~bash
dotnet publish experiments/IdRanges/IdRanges.csproj -c Release -f net8.0 -r linux-x64 --self-contained true -p:RuntimeFrameworkVersion=8.0.34 -p:PublishAot=true -p:IlcInstructionSet=native -p:IntermediateOutputPath=obj/field-native/ -p:OutputPath=bin/field-native/ -o .bench/id-native
I=.bench/id-native/IdRanges
python3 -B experiments/IdRanges/run.py --exe "$I" --out .bench/id-ranges
python3 -B experiments/IdRanges/run.py --verify .bench/id-ranges
python3 -B experiments/IdRanges/run.py --contiguous --exe "$I" --out .bench/id-intervals
python3 -B experiments/IdRanges/run.py --verify .bench/id-intervals
~~~

在 Windows x64 上换用 `win-x64` 和对应的 `.exe`，Linux ARM64 使用匹配的 SDK、工具链和 `linux-arm64`。本机指令集程序应在目标机器构建。两档规模为 4,096 和 1,048,576，四种输入为全命中、前 N/256 个编号缺 Z、每块首行缺 Z、偶数编号缺 Z。前两种存储方式单独采集时每场景两种先后次序各六轮，共 192 个进程、64 行汇总。三方同时采集时每场景六种排列各两轮，共 288 个进程、192 行汇总。请分别报告每批同程序配对结果。

#### 与十个外部实现比较

按[外部入口说明](field.md#采集与离线复核)准备 `external` 参数。每个配置独立启动十二轮，不同批次分开解读。以下函数以 Bash 执行。

~~~bash
compare_id_storage() {
    local profile="$1" D=".bench/field-$1"
    python3 -B experiments/Mutation/field.py "${external[@]}" --native --dll "$M" --profile "$profile" --runs 12 --out "$D" || return 1
    python3 -B experiments/Mutation/field.py --verify "$D" || return 1
    for table in pairs sensitivity tails
    do
        python3 -B "experiments/Mutation/field_${table}.py" --root "$D" --out "$D/$table.csv" || return 1
        python3 -B "experiments/Mutation/field_${table}.py" --root "$D" --verify "$D/$table.csv" || return 1
    done
}
compare_id_storage runids
compare_id_storage rangeids
~~~

`field_tails.py` 先回放十二轮完整采集，再按进程加总十六步的写入、刷新和 48 批读取。步骤从 0 开始。首步单独报告一次读完的端到端时间，在步骤 1 至 15 中找一次读完最慢的一步，再在全部步骤中找读取 64 次最慢的一批，并列取最先出现的位置。结果保留纳秒单位。64 次批次没有记录逐次延迟，无法据此推算单次读取的最大值或百分位。

#### 不启用新选项时有多大变化

两种新模式与显式编号共享部分实现。要检查升级后保留原选项的成本，用[上一版程序](https://github.com/SKYdayDUCK/SparseJoinBench/tree/ce490023cf226d74e949f26fd58d7d5509db2db3)的 `setcurrent` 再做对照。在独立目录检出该提交，按相同的 .NET SDK、运行时、架构及 Native AOT 选项构建。将旧入口路径传给 `--prior-exe`，新入口仍用 `--exe`。两份入口的 SHA-256 必须不同。

~~~bash
python3 -B experiments/Mutation/genpages.py --prior-exe "$OLD" --exe "$M" --out .bench/id-upgrade
python3 -B experiments/Mutation/genpages.py --verify .bench/id-upgrade
~~~

对每档分区分别测旧版逐行、新版逐行、新版连续区间。六组轮序同上。采集程序校验命令、摘要和结果，自行核实旧程序与指定源码的对应关系。跨程序对比包含编译产物差异，同一新程序内的比较才隔离了存储选项。

#### 将编号选择移到向量循环之前

这项试验只改变 AVX-512F 路径。两组都用本次交付中的 Mutation 驱动，以便记录被测进程的指令集。基准的库使用[连续区间版](https://github.com/SKYdayDUCK/SparseJoinBench/tree/c5a8bc3df2530ba2a0649a852424d1840e418214)，候选在独立副本用 [Int32Wide.split.cs.txt](Int32Wide.split.cs.txt) 的完整内容替换该版 `src/SparseJoin/Int32Wide.cs`。两份源码按相同参数分别构建，以下 `BASE` 指向基准的 Mutation，`SPLIT` 指向候选的 Mutation。先在两个目录分别跑 Release 测试。使用带有 `--kernel-base` 参数的新版采集脚本。

~~~bash
python3 -B experiments/Mutation/genpages.py --kernel-base "$BASE" --exe "$SPLIT" --out .bench/id-kernel
python3 -B experiments/Mutation/genpages.py --verify .bench/id-kernel
~~~

`prior` 和 `priorrun` 分别是基准的逐行和连续区间模式。候选对应 `setcurrent` 和 `runids`。两种程序、两种布局和两档分区共八组。首轮顺序 0、1、7、2、6、3、5、4，每轮平移一位，三个周期共 24 轮、192 个进程、9,216 批和 2,100 行配对。重点看同一布局的 48 批读取总和、逐轮差值和整程耗时。计时后，两个进程入口均报告与求和内核一致的 `Avx512F.IsSupported` 条件。采集器要求每个进程都给出 `Trace512`，遇到 `TraceFallback` 拒绝该组。硬件不提供 AVX-512F 时，可用已发布的数据离线回放。
