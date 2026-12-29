# 反复增删组件时的数组复用

[更新实验](README.md) · [选项及适用场景](../../GUIDE.md#哪些组件值得多留一版)

一次移除和恢复操作涉及 32 个块。如果快照在上一次处理这些块时已经生成过相同的行，保留它们能省下多少复制开销？本实验把完整求和、单次刷新中的分配和进程峰值分开记录。

## 用同一台机器构建两版

先按照[动态更新的构建命令](README.md#在仓库根目录复现)准备三个外部程序。基线固定为 [8e01f19](https://github.com/SKYdayDUCK/SparseJoinBench/tree/8e01f1963637710a745bf7bc8811ac41c2abc553)，该版本已支持 `live`。在受测提交的干净仓库根目录执行以下命令。需要本地已有基线提交。

~~~bash
set -eu
OUT="$(mktemp -d)"
BASE=8e01f1963637710a745bf7bc8811ac41c2abc553
git clone --no-hardlinks --quiet . "$OUT/base"
git -C "$OUT/base" checkout --detach "$BASE"
test "$(git -C "$OUT/base" rev-parse HEAD)" = "$BASE"
dotnet build "$OUT/base/experiments/Mutation" -c Release
dotnet build experiments/Mutation -c Release
dotnet build experiments/LayoutCost -c Release
mkdir -p "$OUT/layout-cost"
dotnet experiments/LayoutCost/bin/Release/net8.0/LayoutCost.dll > "$OUT/layout-cost/raw.csv"
DLL=experiments/Mutation/bin/Release/net8.0/Mutation.dll
python3 -B experiments/Mutation/layout.py --baseline "$OUT/base/$DLL" --dll "$PWD/$DLL" \
  --bevy baselines/rust/target/release/examples/mutation \
  --entt .bench/mut-entt --flecs .bench/mut-flecs --out "$OUT/layout"
python3 -B experiments/Mutation/layout_report.py --root "$OUT" --out "$OUT/report"
~~~

记录本次 `git rev-parse HEAD`、CPU、运行时、可见逻辑处理器数和系统负载。Windows 可用 MinGW 版本和 Python，外部程序需带 `.exe` 后缀，重定向分配表时使用 UTF-8。两版均以 Release 构建，项目中的 `Mutation.dll` 和 `SparseJoin.dll` 要来自同一目录。

### 另测 AVX2 Native AOT

仓库中的第二批实验使用 x64 且支持 AVX2 的主机。请先确认指令集和 Native AOT 工具链。下面沿用上文的基线目录和三个外部程序，在 x64 Linux 上按相同方式发布。Windows 将 RID 替换为 `win-x64` 并为程序名加 `.exe`。其他架构可以移除该指令集参数，按目标平台指定 RID 并把结果独立记录。

~~~bash
RID=linux-x64
publish_avx2() {
  dotnet publish "$1" -c Release -f net8.0 -r "$RID" --self-contained true \
    -p:RuntimeFrameworkVersion=8.0.34 -p:PublishAot=true -p:IlcInstructionSet=avx2 \
    -p:IntermediateOutputPath=obj/layout-avx2/ -p:OutputPath=bin/layout-avx2/ -o "$2"
}
publish_avx2 "$OUT/base/experiments/Mutation" "$OUT/baseline-native"
publish_avx2 experiments/Mutation "$OUT/current-native"
publish_avx2 experiments/LayoutCost "$OUT/cost-native"
mkdir -p "$OUT/layout-cost-native"
"$OUT/cost-native/LayoutCost" > "$OUT/layout-cost-native/raw.csv"
python3 -B experiments/Mutation/layout.py --native \
  --baseline "$OUT/baseline-native/Mutation" --dll "$OUT/current-native/Mutation" \
  --bevy baselines/rust/target/release/examples/mutation \
  --entt .bench/mut-entt --flecs .bench/mut-flecs --out "$OUT/layout-native"
python3 -B experiments/Mutation/layout_report.py --native --root "$OUT" --out "$OUT/native-report"
~~~

`--native` 让采集脚本直接启动可执行文件。构建日志应另行确认具体的编译器、运行时版本和指令集。两批各自重新运行外部对照。比较同一批次内的开关效应时，运行时、构建目标和程序哈希相同。跨批次的时间差还可能受到系统负载、运行时版本和目标指令集的影响。

## 完整更新和求和

[采集脚本](layout.py)对 256、1,024、4,096 三种块宽，分别运行旧版 Baseline、新版默认 Default、同一新版打开选项 Reuse。三组均由写者从当前世界读取旧值，修改后刷新快照，并以至多 16 个分区逐行求和。Default 和 Reuse 只差一个开关。Baseline 到 Default 包含多个代码变化，只能比较净效果。

九个配置和 Bevy、EnTT、Flecs 组成十二组。十二轮各启动十二个独立进程。每组在每个位置各出现一次，每个不同组的有序相邻对在轮内出现一次。采集前后核对二进制哈希。每次写入、刷新后完成 1、8、64 次连续读取，累计到第 1、9、73 次，写入和刷新均只计一次。每一步按独立参考核对命中数和整批求和结果。

每个进程先建立初始查询并试读，然后执行四个更新循环，每个循环包括集中改 X、分散改 X、移除 Z、恢复 Z。报告单列第一个循环，后面三个循环先在进程内取中位数，再对十二个进程取中位数。第一个循环仍含首次执行某些代码的成本。它不包含进程启动、导入或初次构建快照的时间。进程指标则从启动到退出，包含导入、计算和输出。

## 单独观察新查询与重复刷新

[LayoutCost](../LayoutCost/Program.cs)在已导入的世界上创建新查询。初始行包括 Build 和首次 Refresh。后续只计 Refresh，写入、校验、控制台输出均在计时之外。初始三列都满，每轮移除并原值恢复 32 个 Z，连续执行八个循环，始终不改 X。每步检查命中数与目标点查，最后核对整张满表的顺序、代次及三列的值。

| 轨迹 | 每个循环移除哪些实体 | 哪些步骤有机会复用 |
|---|---|---|
| fixed | 总是相同的 32 个实体 | 首次恢复即可找回满块，第二轮起还能找回缺一行的块 |
| rotating | 在原来 32 个块内逐次移动缺口 | 恢复时找回满块，移除时缺口位置不同 |
| moving | 每次选择 32 个从未修改过的块 | 恢复时找回满块，移除时没有历史记录 |

每种宽度先预热，再做四轮，开关顺序逐轮互换。宽度和轨迹顺序固定，同一进程复用已恢复满表的世界。每次新建查询，历史不会跨样本延续。线程分配字节数是操作期间新分配的托管内存。它不包含已经活着的历史数组，不能单凭这个数字判断常驻内存。

## 复算

~~~bash
python3 -B experiments/Mutation/verify.py --root results/revision --owner --layout --layout-native
python3 -B experiments/Mutation/layout_report.py --root results/revision --out "$OUT/replay"
python3 -B experiments/Mutation/layout_report.py --native --root results/revision --out "$OUT/replay-native"
~~~

第一条同时回放原有试验。第二条只需要新采集的 `layout` 和 `layout-cost` 两个目录。第三条从对应的 `-native` 目录读取。`stages.csv` 分开保留首循环和后三次循环。每个配置的 `compare.csv` 分别列出各指标中位数、同项最低的外部中位数和逐轮胜平负。每轮的比较对象是该轮外部最小值，可能随轮次改变。任一侧为零则不排名。`cost.csv` 对第二个实验的每个阶段先取轮内中位数，再取四轮的中位数。`tails.csv` 直接统计 Mutation 后续循环中一次读取的总时间（每组 36 项）和 LayoutCost 后续循环中的单次刷新（每组 28 项），列出中位数、升序第 ⌈0.9 × 样本数⌉ 项和最大值。

离线回放能核实输入次序、命中、校验和及汇总是否一致。原始二进制的来源与运行环境需要另外核对。
