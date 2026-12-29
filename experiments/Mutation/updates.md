# 更新当前组件时的写入和等待成本

[更新实验](README.md) · [API 与代次约束](../../GUIDE.md#已知当前槽位时怎样改值) · [采集程序](layout.py) · [复算程序](layout_report.py)

一次写入要执行哪些检查，取决于目标是之前选定的实体，还是这个编号现在对应的实体。后一种情况下，可以把读取和更新合在一次调用中。另一个问题是写完数据后，提交者应当用多少线程读完整张表。本实验将这两项分别比较。

## 固定条件

每个程序处理 1,048,576 个实体。每步更新 32 个目标，再分三批完整遍历所有命中行 1、8、64 次。初始化、四种操作、求和与累计终点沿用[布局复用实验](layout.md)。本库固定每块 256 个 ID，开启 `ReusePreviousLayout`，同一批次在相同的程序中切换选项。每个分区至少分到 8,192 行，本组输入可用足所有请求的分区。线程数包含提交者。

| 名称 | 写入方式 | 分区数 | 等待策略 |
|---|---|---:|---|
| Baseline | 旧版按实体取值再写回 | 16 | 定时自旋 500 μs |
| Live | 当前版本按实体取值再写回 | 16 | 定时自旋 500 μs |
| Update16、Update8、Update4、Update2、Update1 | 按当前编号一次更新 | 16、8、4、2、1 | 定时自旋 500 μs，单分区无后台线程 |
| Adaptive16 | 按当前编号一次更新 | 16 | 短自旋，即将让出处理器时挂起 |
| Park16 | 按当前编号一次更新 | 16 | 直接进入条件等待 |

比较 Live 和 Update16 时只改变 X 的更新方式。前者先构造当前实体句柄，读取时和写回时都检查句柄。后者验证编号与组件成员，执行值变换，写回前核对世界版本。此输入没有销毁和复用编号，目标的选择与更新发生在同一个写入阶段，所以两种方法修改的是同一批实体。把这个结论用于延迟指令之前，需要先解决身份验证问题。移除和添加 Z 的代码始终相同。

比较 Update16 与其他 Update 组时只改分区数。比较 Update16、Adaptive16 和 Park16 时只改等待方式。Bevy 保持 16 个线程的任务池，EnTT 与 Flecs 沿用各自的串行调用。所有配置都重算完整的求和结果。外部比较反映不同系统完成相同工作的开销，不能当作等线程数下的数据结构对比。

## 如何重新采集

在干净副本的仓库根目录执行，先完成[外部程序构建](README.md#在仓库根目录复现)。基线固定为 [cafba41](https://github.com/SKYdayDUCK/SparseJoinBench/tree/cafba41b82a7f6b646f14daa09c1ff7b2a3bffaa)。命令使用 Linux 文件名。

~~~bash
set -eu
OUT="$(mktemp -d)"
BASE=cafba41b82a7f6b646f14daa09c1ff7b2a3bffaa
git clone --no-hardlinks --quiet . "$OUT/base"
git -C "$OUT/base" checkout --detach "$BASE"
test "$(git -C "$OUT/base" rev-parse HEAD)" = "$BASE"
dotnet build "$OUT/base/experiments/Mutation" -c Release
dotnet build experiments/Mutation -c Release
DLL=experiments/Mutation/bin/Release/net8.0/Mutation.dll
python3 -B experiments/Mutation/layout.py --updates --baseline "$OUT/base/$DLL" --dll "$PWD/$DLL" \
  --bevy baselines/rust/target/release/examples/mutation \
  --entt .bench/mut-entt --flecs .bench/mut-flecs --out "$OUT/updates"
python3 -B experiments/Mutation/layout_report.py --updates --root "$OUT" --out "$OUT/report"
~~~

在支持 AVX2 的 x64 Linux 上，继续在同一个 shell 中执行以下命令。Windows 改用 `win-x64`，并为可执行文件加上 `.exe`。其他指令集需要相应的本机编译选项并独立标明。

~~~bash
RID=linux-x64
publish_avx2() {
  dotnet publish "$1" -c Release -f net8.0 -r "$RID" --self-contained true \
    -p:RuntimeFrameworkVersion=8.0.34 -p:PublishAot=true -p:IlcInstructionSet=avx2 \
    -p:IntermediateOutputPath=obj/updates-avx2/ -p:OutputPath=bin/updates-avx2/ -o "$2"
}
publish_avx2 "$OUT/base/experiments/Mutation" "$OUT/baseline-native"
publish_avx2 experiments/Mutation "$OUT/current-native"
python3 -B experiments/Mutation/layout.py --updates --native \
  --baseline "$OUT/baseline-native/Mutation" --dll "$OUT/current-native/Mutation" \
  --bevy baselines/rust/target/release/examples/mutation \
  --entt .bench/mut-entt --flecs .bench/mut-flecs --out "$OUT/updates-native"
python3 -B experiments/Mutation/layout_report.py --updates --native --root "$OUT" --out "$OUT/native-report"
~~~

`--dll` 在 `--native` 模式接收可执行文件。每批十二轮，每个程序在每个位置出现一次。记录源提交、构建参数、硬件、处理器配额与实际使用的运行时。采集前后核对二进制哈希，`expected_baseline_commit` 表示实验要求的版本。产物来源要用构建记录核实。

### 对比本机指令集

本机另做一次 Native AOT 实验，单独观察发布目标改变后各组的表现。仍在上面的目录执行，原版和新版同时改用 `native`。产物只在兼容 CPU 上运行。两批的输入、启动顺序和外部程序相同，执行时段不同，各自用本批外部数字判定。

~~~bash
publish_host() {
  dotnet publish "$1" -c Release -f net8.0 -r "$RID" --self-contained true \
    -p:RuntimeFrameworkVersion=8.0.34 -p:PublishAot=true -p:IlcInstructionSet=native \
    -p:IntermediateOutputPath=obj/updates-host/ -p:OutputPath=bin/updates-host/ -o "$2"
}
publish_host "$OUT/base/experiments/Mutation" "$OUT/base-host"
publish_host experiments/Mutation "$OUT/current-host"
python3 -B experiments/Mutation/layout.py --updates --native \
  --baseline "$OUT/base-host/Mutation" --dll "$OUT/current-host/Mutation" \
  --bevy baselines/rust/target/release/examples/mutation \
  --entt .bench/mut-entt --flecs .bench/mut-flecs --out "$OUT/host/updates-native"
python3 -B experiments/Mutation/layout_report.py --updates --native --root "$OUT/host" --out "$OUT/report-host"
~~~

### 固定参数复测

第一次完成本机指令集对照后，选定 Update8，按原顺序再测一次全部十二组，保留相同的程序和对照。主比较项固定为 Update8 的 59 个中位数，另看逐轮胜负和慢样本。复测不更换配置。使用上方已有的本机发布目录执行。

~~~bash
python3 -B experiments/Mutation/layout.py --updates --native \
  --baseline "$OUT/base-host/Mutation" --dll "$OUT/current-host/Mutation" \
  --bevy baselines/rust/target/release/examples/mutation \
  --entt .bench/mut-entt --flecs .bench/mut-flecs --out "$OUT/repeat/updates-native"
python3 -B experiments/Mutation/layout_report.py --updates --native --root "$OUT/repeat" --out "$OUT/report-repeat"
cmp "$OUT/host/updates-native/config.json" "$OUT/repeat/updates-native/config.json"
~~~

## 如何核验

每批有 144 个进程、6,912 行原始记录、144 行稳态汇总。复算程序回放各步命中和批次校验和，核对顺序与时间，输出 288 行首循环和后续结果、两张各 531 行的对照表及 48 行慢样本统计。`compare.csv` 将每个库内配置与三个外部程序比较。`all-configs.csv` 排除候选自身，逐项比较它与其余八个库内配置及三个外部程序。两表分别用相应对照组中最低的中位数计算差距，按轮比较时也使用该轮对照组的最低值。按[布局实验的统计定义](layout.md#复算)读取，逐轮胜负与中位数排名分开解读。这里没有单独测量分配，因此没有 `cost.csv`。

~~~bash
python3 -B experiments/Mutation/verify.py --root results/revision --owner --layout --layout-native --updates --updates-native
python3 -B experiments/Mutation/layout_report.py --updates --root results/revision --out "$OUT/replay"
python3 -B experiments/Mutation/layout_report.py --updates --native --root results/revision --out "$OUT/replay-native"
python3 -B experiments/Mutation/layout_report.py --updates --native --root results/revision/updates-host --out "$OUT/replay-host"
python3 -B experiments/Mutation/layout_report.py --updates --native --root results/revision/updates-repeat --out "$OUT/replay-repeat"
~~~
