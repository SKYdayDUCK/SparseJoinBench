# Linux 验收与性能复现实验

## 任务范围

在指定 Git 提交的干净副本上执行。先验证正确性，再测量性能。使用和 Windows 基准相同的输入与结果校验方法。新机器得到的时间只和本机同轮对照比较。没有指定硬件时，不设置绝对微秒门槛。整个流程不需要仓库写权限。

### 准备

- 记录 Git 提交、操作系统、内核、CPU 架构和型号、逻辑核数、容器 CPU 配额、内存上限、SDK 与运行时版本。若能读取 CPU 指令集，注明实际可用的 AVX2、AVX-512F 或 ARM64。注意虚拟机暴露的能力可能少于物理主机。
- 使用 Python 3.9 或更新版本、可编译 net8.0 的 SDK 和 .NET 8 运行时。AOT 另需适配目标架构的原生编译工具链。Ubuntu 上确认 clang 和 zlib 开发包可用。首次构建需要从已配置包源还原依赖。不要关闭包审计。
- 以下命令均在仓库根目录执行。选择仓库外尚不存在的目录，避免把输出纳入下一轮构建。无可用工具链时保留错误日志，继续完成其他项目。不要将令牌、用户名、绝对路径或私有环境变量纳入公开报告。

~~~bash
git rev-parse HEAD
git status --porcelain
dotnet --list-sdks
dotnet --list-runtimes
uname -sm
lscpu
OUT="$(mktemp -d)"
python3 experiments/portability.py --out "$OUT/linux" --bench --aot
~~~

无原生工具链时，换用新输出目录省略 `--aot`。只需快速核对功能时，同时省略 `--bench`。基础验证失败要保留失败记录，排除环境问题后再做新的完整执行。不要编辑失败组的数据。

## 怎样验收

| 验收项 | 通过条件 | 失败或受阻的处理 |
|---|---|---|
| 版本与输入 | Git 版本和交付版本一致，代码未改。四份二进制逐一匹配仓库 SHA-256，参考表内容一致 | 版本或输入不同的数字不得合并 |
| 常规执行 | Release 构建、所有测试、两个示例和打包均成功 | 记录第一个相关错误、命令和退出码 |
| 标量回退 | 禁用硬件内部函数后完整测试也成功 | 单独报告平台或实现问题 |
| 并发与故障 | 无挂起、未处理异常和重复提交，触发异常后旧结果仍可读且执行器可复用 | 超时视为失败证据，保留日志。不可跳过失败用例 |
| AOT | 发布和直接执行成功，业务输出与 JIT 一致，记录使用的运行时、编译器和指令目标 | 缺依赖单列为环境受阻。仅编译成功不能认定运行通过 |
| 计时 | 进程数、批次数、每批命中数和回绕校验和正确。原始 CSV 可重算汇总，保留负收益 | 缺组、退出码非零、校验不符时该组无效 |
| 可移植性 | 分平台、架构、运行模式分别登记 | Linux x64 通过不能替代 macOS、ARM64 或游戏引擎内运行 |

### 输入核对

| 数据 | ID 容量 | 三列同时命中 | 单次有符号 64 位校验和 |
|---|---:|---:|---:|
| small | 16,384 | 8,250 | 745875398022 |
| sparse | 1,048,576 | 25,347 | 9299251386202061 |
| random | 2,097,152 | 1,056,774 | 1549207337307102804 |
| sorted | 2,097,152 | 1,056,774 | 1549207337307102804 |

每批执行 K 次时，校验和是单次结果乘以 K 后按有符号 64 位回绕。排序组与随机组内容相同，导入顺序不同。

## 实验矩阵和判断方法

1. **编译目标。** 在同一台机器上轮换自包含 JIT、通用 Native AOT。x64 且已确认支持 AVX2 才额外启用对应指令集，ARM64 可以单测本机目标。每组至少五个独立进程。进程总时间、首次建库、稳态全量读取、发布目录体积分别报告。单独标注常驻线程首次启动是否计入。
2. **等待与合批。** 先跑直接挂起、短自旋和定时自旋，再复测自旋预算。`ExecutionPolicy-split` 把后台线程等待提交和提交者等待完成分开配置。记录实际间隔、首次查询、紧接调用、整批中位数和 P90。比较八个独立函数分别提交和一次合批，不能把访问顺序与调度同时变化的效果都算作唤醒收益。
3. **增量计算。** 同序列对比全量、串行增量、按变化行数并行增量、系统任务池和专用线程。保留每轮变化块数、实际重算块数、首次填充、写入、刷新、求和和 24 帧累计耗时。重点检查全量失效后的零变化帧和只改一块的帧。`widths` 组按相同实体 ID 更新，记录块宽、变化块中的实际行数、刷新分配量和耗时。
4. **查询与内存。** 五组件计数区分同版本、只改值、删除部分成员和全部块变化。32 字节列比较集中 1%、随机 1% 和随机 50%，分别记录导入分配、值槽字节、首次刷新、删除及重新插入、点查与索引字节。进程峰值内存单列，不能用值槽代替。
5. **外部对比。** 先在本地核验仓库中的 Windows 数据。只有云端确实构建了同版本的十个外部实现并完成相同输入校验，才另列 Linux 同轮排名。不要把 Linux 新数字除以旧 Windows 数字。若能运行外部对照，另做固定 65,536 个实体、每列 32,768 个成员的三组实验。分别让 64、8,192 和 32,768 行命中，按进程报告 CPU 时间、峰值 RSS 和总耗时。另按[线程数对照](experiments/FastRead/README.md)在同一台机器上测 1、2、4、8、16 的请求预算，记录并行度与可用核心配额。采集外部数据时优先用固定二进制轮换 16 轮，预算有限时至少 5 轮并标明。若已准备 Bevy、Flecs 和 EnTT，再按[更新对照](experiments/Mutation/README.md)分别运行集中改值、分散改值、移除和恢复组件。核验 1,200 条原始记录及 60 条汇总。换新目录加 `--widths` 比较六档块宽，再核对 3,600 条记录和 180 条汇总。按 1、9、73 次累计终点报告，写入和刷新只计一次。完整遍历结果与纯函数复用分开。缺少第三方环境时，内部对照仍然有效，外部排名注明未执行。

每个实验串行启动进程，同一时间不要跑其他基准。时间降幅按 `1 − 候选耗时 / 对照耗时` 计算。以每个进程内的批次中位数作为独立观察值。报告跨进程中位数、四分位区间、胜出进程数及原始慢样本。少量进程无法确定尾部上界。如差距接近波动、首次与重复读取结论相反、不同进程次序使排名翻转，换新目录复跑同一组，保留两次结果。

## 复核已有结果和附加发布实验

```bash
python3 experiments/FastRead/verify_current.py results/revision/current-compare --input "$OUT/linux/input" --publish-manifest results/revision/native-release/publish-manifest.json
python3 experiments/FastRead/verify_selectivity.py results/revision/selectivity --publish-manifest results/revision/native-release/publish-manifest.json
python3 experiments/FastRead/compare_publish.py "$OUT/linux/input" --out "$OUT/publish" --runs 5
```

前两行分别核验四个固定场景和三个命中率场景，`--bench` 也会自动运行。默认克隆中没有大型输入文件，第一行通过 `--input` 指定本次生成的文件，确认 `input_binaries_verified` 为真。第二行要求 `avx2_manifest_verified` 为真。核验成功的标志是退出码为零且 JSON 中 `ok` 为真。早期采样只检查输入、顺序、结果与汇总，`lack of hashes` 表示没有为当次程序留存哈希，不能补写回执。第三行需先通过上一节的输入检查并安装原生构建依赖。在 glibc Linux 上按宿主体系结构选择目标。需要本机专用 AOT 时，按[构建与外部运行说明](experiments/FastRead/README.md)另选空目录，追加 `--local-isa`。在 x64 上先确认 AVX2 可用。回执与产物须来自同次发布。

还可执行 `python3 experiments/FastRead/verify_selectivity.py results/revision/selectivity-single`，检查延长批次后的单块实验。若十个框架已备齐，给横评和核验程序传入同一个 `--publish-manifest`。JIT 单独对照可省略回执。使用仓库外的结果目录，已有的 `results/revision/current-compare` 只供核验，不可覆盖。

### 复核逐项结果和更新实验

~~~bash
python3 experiments/scorecard.py --results results/revision --out "$OUT/scorecard"
python3 experiments/FastRead/rounds.py --root results/revision --out "$OUT/rounds"
python3 -B experiments/Mutation/verify.py --root results/revision --owner --layout --layout-native --updates --updates-native
python3 -B experiments/Mutation/layout_report.py --root results/revision --out "$OUT/layout-replay"
python3 -B experiments/Mutation/layout_report.py --native --root results/revision --out "$OUT/layout-native-replay"
python3 -B experiments/Mutation/layout_report.py --updates --root results/revision --out "$OUT/updates-replay"
python3 -B experiments/Mutation/layout_report.py --updates --native --root results/revision --out "$OUT/updates-native-replay"
python3 -B experiments/Mutation/layout_report.py --updates --native --root results/revision/updates-host --out "$OUT/updates-host-replay"
python3 -B experiments/Mutation/layout_report.py --updates --native --root results/revision/updates-repeat --out "$OUT/updates-repeat-replay"
python3 experiments/FastRead/verify_current.py results/revision/updates-static/current-compare --publish-manifest results/revision/updates-static/native-release/publish-manifest.json
python3 experiments/scorecard.py --results results/revision/updates-static --groups current-compare --out "$OUT/static-scorecard"
dotnet build experiments/Ablations -c Release
python3 experiments/run.py --suite all --runs 5 --out "$OUT/ablations"
python3 -B experiments/Mutation/ablate.py --out "$OUT/ablation-mutation"
~~~

前十一行只核验已发布的结果。若已生成兼容的输入，给新的 `verify_current.py` 命令补充 `--input "$OUT/linux/input"`，额外核对四个二进制文件。比较 `counts.csv`、`details.csv` 和同轮胜负表与仓库的相应文件，按字段核对并允许换行符不同。其余命令在本机重新计时。AB/BA 复测须准备 [6a16401 基线和本版两个构建](experiments/Mutation/paired.md)。新旧版本都用同一 SDK，在同一平台上交替执行。另见[分项消融说明](experiments/Mutation/ablate.md)和[变更窗口实验](experiments/JournalWindow/README.md)。区分同一份快照反复重算与直接复用求和结果。外部框架没有单列刷新阶段，比较端到端时需计入本库刷新。

### 复测组件反复移除和恢复

按照[分配与复用实验](experiments/Mutation/layout.md)在独立的 shell 中构建基线和本次提交。先在已导入的世界执行单线程 LayoutCost，再交替运行九个固定配置和三个外部程序。JIT 与可选的 AVX2 Native AOT 分批记录，每批完整采集应有 1,224 条分配记录、144 个进程和 6,912 条读取批次。重算的阶段表、逐指标对照、分配汇总和尾部统计分别有 288、531、90 和 84 行数据。检查首次循环与后续循环各自的胜负，另报分配量和进程峰值。若外部依赖缺失，仍可返回 LayoutCost 原始结果和已发布数据的离线复算结果。

### 复测写入与线程等待

按[更新当前组件与等待策略](experiments/Mutation/updates.md)在另一干净副本中运行。基线为 `cafba41`，每块 256 个编号。保持输入和三份外部程序一致。JIT 和可选的 AVX2 Native AOT 仍各有 144 个独立进程、6,912 条批次。复算的阶段表、外部对照、全部配置对照和尾部统计分别应为 288、531、531 和 48 行。先固定 16 分区比较 Live 和 Update16，再比较 1、2、4、8、16 分区和三种等待方式。每个配置单独列出 CPU 时间、墙钟时间、峰值 RSS、首次操作和后续更新延迟。多线程请求值可能超过容器可用配额，保留这些观察值。需要比较编译目标时，另开目录同时用本机指令集发布基线与新版，并按相同协议执行。已有的本机发布结果用 `--root results/revision/updates-host` 独立回放。固定 Update8 做确认时仍按相同顺序轮换全部十二组，另存到 `updates-repeat` 并核对两份配置文件是否一致。

### 在 CPU 受限的机器上复测

~~~bash
dotnet build experiments/WorkerBudget -c Release
python3 -B experiments/WorkerBudget/run.py --input "$OUT/linux/input" --scenarios random sparse sorted small --runs 5 --out "$OUT/budgets"
~~~

[线程预算实验](experiments/WorkerBudget/README.md)会记录进程可见处理器、分区上限、实际分区和等待方式。固定 16 线程的原始实验照常运行，预算实验单列。用每进程中位数、P90 和最慢批次分别报告吞吐及抖动，不能按同一个查询的最快一次计时替换其他表的结果。不要修改预定场景顺序。若采集脚本的顺序不同，应保留核验失败原件，再用仓库脚本重新采集。

### 核对提交者接手分区的行为

先执行 `python3 -B experiments/WorkerBudget/check_schedule.py`。它在临时源码副本模拟后台线程迟到，仅用于核对调度行为。正式计时使用未插入同步点的 Release 程序。随后根据[采集方法](experiments/WorkerBudget/README.md#提交者接手分区的对照)测量单次延迟。

~~~bash
python3 -B experiments/WorkerBudget/assist.py --input "$OUT/linux/input" --scenario random --runs 16 --out "$OUT/assist-random"
python3 -B experiments/WorkerBudget/assist.py --verify "$OUT/assist-random"
python3 -B experiments/WorkerBudget/assist.py --input "$OUT/linux/input" --scenario sorted --runs 16 --out "$OUT/assist-sorted"
python3 -B experiments/WorkerBudget/assist.py --verify "$OUT/assist-sorted"
~~~

每种输入应有 256 个进程和 131,072 个单次样本。用相同分区数和等待方式比较开关两侧，另固定等待方式比较 8 和 16 分区。优先报告 8 分区 Timed500 和 16 分区 Timed500 的差异。保留每进程 P50、P90、P99、最慢查询、512 次读取的 CPU 总时间和接手的分区数。记录运行时可见 CPU、实际可用核、进程亲和性、配额和已知并行负载。分别报告每轮和跨进程中位数，另列最差一轮 P90。若没有任何接手，只能判断启用协议本身的开销。复测 Native AOT 时使用新目录，不合并两种发布方式。

### 复测十个外部实现的动态更新

先按[十方动态对照](experiments/Mutation/field.md)准备与静态实验相同的锁定依赖。用 `--runs 1` 在新目录试跑，检查 12 个进程、576 条批次和全部命中数，再换目录运行 12 轮。SparseJoin 两档命令都必须带 `cold`。外部项目也不在第一步前预读。运行参数、试跑状态和版本摘要见输出的 `config.json`。正式批次必须为 `trial=false`。每种发布方式分别复核 144 个进程、6,912 条原始记录、两张各 118 行的对照表。每个程序分别报告首次改值、首循环其余操作、后续三个循环、全进程 CPU 与峰值，列出各项实际落后的情形。

无需第三方程序即可离线核对仓库数据。

~~~bash
python3 -B experiments/Mutation/field.py --verify results/revision/field
python3 -B experiments/Mutation/field_pairs.py --root results/revision/field --verify results/revision/field-pairs.csv
python3 -B experiments/Mutation/preread.py --verify results/revision/preread
~~~

没有全套外部依赖时，仍可执行同一份程序开关预读的[四组对照](experiments/Mutation/field.md#单独测量预读)。保留试跑的错误记录和缺失项。只有十个外部程序都实际执行并且核验通过的批次才计十方名次。

### 首次结果和准备时间

按[首读实验](experiments/FirstRead/README.md)分别运行 JIT 和可用的本机 Native AOT 程序。每批要有 162 条进程记录、9 条汇总，预期初始求和为 565869890508，第一次修改后为 565869891996。核对准备前后的线程数量，串行参照不得创建后台线程。用相同分区数比较默认按需启动、同步准备、加载时并行准备与预读，保留串行参照。首要指标是从创建线程组到首个业务结果的等待时间。另报建库、第一次读取、73 次计算结束、进程 CPU 与峰值。并行准备时只比较实测时间，不能把每个阶段的中位数相加。

~~~bash
python3 -B experiments/FirstRead/run.py --verify results/revision/first-native
python3 -B experiments/FirstRead/run.py --verify results/revision/first-jit
~~~

### 稠密导入和旧快照隔离

构建步骤和十二个配置见[稠密导入实验](experiments/Mutation/dense.md)。四个已发布批次分别按以下命令离线核验。

~~~bash
for group in native-8 native-16 jit-8 jit-16
do
  D="results/revision/dense/$group"
  python3 -B experiments/Mutation/dense_report.py --root "$D" --verify "$D/report" || exit 1
done
python3 -B experiments/Mutation/field.py --verify results/revision/field-overlap
python3 -B experiments/Mutation/field_pairs.py --root results/revision/field-overlap --verify results/revision/field-overlap/pairs.csv
~~~

在新目录中重新测量。先做 JIT 的 8 和 16 分区，再用本机指令集编译的 Native AOT 分别执行这两档。不能在同一台机器并发运行多个计时作业。每批预期 144 进程、6,912 条计算批次与 144 条启动记录，并生成 936 项预设对照与 864 项全配置比较。分别报告导入、首次构建、首次业务结果、写入、刷新和累计读取，另列调用线程分配量和整进程资源。核对早期版本出现过的慢批次在不同 CPU 预算下是否复现。

正常和禁用硬件加速的自测均应覆盖满列初始化失败、回调内发布、旧页隔离、释放最后一项、销毁后重用编号、历史布局还原及并发读者。正确性必须全部通过。性能退化按发生的条件报告，不删除异常样本。

十个项目均可构建时，另行固定 `--profile overlap` 执行本机 Native AOT 动态对照。先做单轮试跑，再换目录轮换十二轮。检查两档配置均没有预读，均有相同的启动配置，并且十个外部入口与本机基线相同。快照首次写入前已有工作线程的准备成本体现在进程计时和单独的启动实验中。

### 同值写回与缺口复制

先离线复核本次[分页对照](results/PAGE_COST.md)与[十方结果](results/FIELD_PAGES.md)。在 Linux 本机另建目录实测。以下示例用于 glibc x64，ARM64 改用 `linux-arm64`。四个 Native AOT 程序必须在目标架构上重新发布。

~~~bash
python3 -B experiments/PageCost/run.py --verify results/revision/page-cost
python3 -B experiments/Mutation/field.py --verify results/revision/field-pages
python3 -B experiments/Mutation/field_pairs.py --root results/revision/field-pages --verify results/revision/field-pages/pairs.csv
python3 -B experiments/PageCost/build.py --rid linux-x64 --out "$OUT/page-release"
python3 -B experiments/PageCost/run.py --release "$OUT/page-release" --out "$OUT/page-cost"
python3 -B experiments/PageCost/run.py --verify "$OUT/page-cost"
~~~

[八组分页实验](experiments/PageCost/README.md)共 16 轮，每轮八个进程，合计 4,096 条原始记录和 128 条汇总。保留构建清单、配置、进程、原始记录和汇总。核对每步新旧快照的命中数、总和、代次、页分离数和刷新时复制的列数。标准组按原值恢复和原样写回时都应分离 0 页，关闭同值检查时都应分离 32 页。改成新值时两者都应分离 32 页。整页清空再重建时检查新旧实体句柄相互隔离。

同轮逐项对比 `standard` 和 `noequal`、`nogap`、`neither`，区别页首缺行与页内单孔。另对比 `nocow`、`novector`、`nohistory` 和 `smallpage`。分开报告首次循环与后三循环的写入、刷新、两者合计、调用线程分配量、进程 CPU 和峰值 RSS。每个进程先对后三次取中位数，再报告跨轮中位数与配对胜平负。该实验有预读，十方动态更新没有预读，两套计时分别分析。Linux 的性能方向可以与 Windows 不同。

### 复用块目录和混合存储

[四组对照](experiments/PageCost/README.md#复用整份块目录和改变单列存储方式)使用上一步在本机编译的 standard 入口。先离线复核仓库数据，再换新目录采集。

~~~bash
python3 -B experiments/PageCost/reuse.py --verify results/revision/page-reuse
python3 -B experiments/PageCost/reuse.py --verify results/revision/page-reuse-repeat
python3 -B experiments/PageCost/reuse.py --exe "$OUT/page-release/standard/PageCost" --out "$OUT/page-reuse"
python3 -B experiments/PageCost/reuse.py --verify "$OUT/page-reuse"
~~~

在新目录用同一入口再做一批。每批检查 16 轮、64 个进程、2,048 条原始记录和 64 条汇总。步骤 7 中，`reuse` 需重建 0 块且沿用全部 4,096 块，标准组重建 32 块。世界版本和快照版本仍应前进。分别报告 `densex`、`densez` 的写入时间、刷新时间、两者合计和峰值 RSS。保留首次及后续结果以及任何退化。先跑 Release 自测，覆盖混合同值和异值写入、成员增删、旧句柄、尾页、跨版本增量求和与开关关闭时的处理。

### 连续 X 列与混合改值

在与 `overlap` 相同的 10 个入口和依赖下，按[连续 X 列的步骤](experiments/Mutation/dense.md#只让-x-连续存储)另做一批 `--profile densex`。两档首次刷新时应各复制 4,096 个块内列，配置、程序哈希、启动线程、命中及校验和分别核对。各批独立排名。复核已有结果时使用以下命令。

~~~bash
python3 -B experiments/Mutation/field.py --verify results/revision/field-densex
python3 -B experiments/Mutation/field_pairs.py --root results/revision/field-densex --verify results/revision/field-densex/pairs.csv
python3 -B experiments/PageMix/run.py --verify results/revision/page-mix
~~~

按[混合写入实验](experiments/PageMix/README.md)在目标主机发布并执行 PageMix。固定每批 32 个写入，在全同值批次占比为 0%、25%、50%、75%、100% 时，分别核对开启检查和标准配置的写入、刷新及合计。包含实际改值的批次分别测首个、末个或全部目标变更。每组每个场景先在进程内对 32 批取算术平均值，再跨轮取中位数。每批写者都应推进 32 个版本。核对 26 个进程、10,816 条原始记录、104 条汇总和配对胜平负。

### 代数表、编号复用和分区调度

先回放已发布的数据，再采集本机结果。按[稠密导入实验](experiments/Mutation/dense.md)和[编号复用实验](experiments/GenerationReuse/README.md)编译本机的 `Mutation` 和 `GenerationReuse`。先完成库的 Release 测试与打包。检查旧句柄、非首块、单行尾块和三代实体在历史快照中的值。以下命令均从仓库根目录执行，输出目录必须尚不存在。

~~~bash
verify_generations() {
  for d in genpages gen-scheduling; do
    python3 -B experiments/Mutation/genpages.py --verify "$1/$d" || return 1
  done
  for d in generation-reuse generation-spread; do
    python3 -B experiments/GenerationReuse/run.py --verify "$1/$d" || return 1
  done
}
verify_generations results/revision || exit 1
D=results/revision/field-genpages
python3 -B experiments/Mutation/field.py --verify "$D"
python3 -B experiments/Mutation/field_pairs.py --root "$D" --verify "$D/pairs.csv"

python3 -B experiments/Mutation/field_sensitivity.py --root "$D" --verify "$D/sensitivity.csv"

M=.bench/field-native/Mutation
G=.bench/reuse-id-native/GenerationReuse
python3 -B experiments/Mutation/genpages.py --exe "$M" --out .bench/genpages
python3 -B experiments/Mutation/genpages.py --scheduling --exe "$M" --out .bench/gen-scheduling
python3 -B experiments/GenerationReuse/run.py --exe "$G" --out .bench/generation-reuse
python3 -B experiments/GenerationReuse/run.py --fixed-count --exe "$G" --out .bench/generation-spread
verify_generations .bench || exit 1
~~~

| 目录 | 进程 | 检查要点 |
| --- | ---: | --- |
| genpages | 48 | 2,304 批、450 项配对。固定分区数核对两种代数表的首次结果、分配和峰值 RSS |
| gen-scheduling | 128 | 6,144 批、2,100 项配对。比较分区上限与两侧等待方式，保留各组 CPU 和墙钟时间 |
| generation-reuse | 140 | 56 项汇总。检查版本、存活数、代数和以及首遍分配下界 |
| generation-spread | 144 | 48 项汇总。每遍固定 4,096 个编号，六档各有十二对 |

若外部项目已就绪，在[同一组入口](experiments/Mutation/dense.md#实体代数按需分页)上另起 `--profile genpages` 正式十方实验。检查 144 个进程、6,912 条批次和 1,180 条逐对比较及 118 条逐轮剔除的统计。采集前后保留入口哈希、主机与容器可见处理器、配额和亲和性。固定 8 分区和 16 分区分开给出结果。受限 CPU 下，若 16 分区变慢，同时检查短自旋、直接挂起与 4 或 6 分区的独立实验。

### 当前编号的写入与完整动态复测

先核对[直接写入的适用条件](GUIDE.md#已知当前槽位时怎样改值)。测试须覆盖世界从全员存活变为空位、编号重建、旧句柄拒绝、共享页的同值恢复及正负零位模式。在目标机用同一个 Native AOT 入口做两条路径的消融，再复测十方。命令和采样口径见[恢复组件](experiments/Mutation/dense.md#按编号直接恢复组件)。

~~~bash
python3 -B experiments/Mutation/genpages.py --verify results/revision/gen-restore
D=results/revision/field-setcurrent
python3 -B experiments/Mutation/field.py --verify "$D"
python3 -B experiments/Mutation/field_pairs.py --root "$D" --verify "$D/pairs.csv"
python3 -B experiments/Mutation/field_sensitivity.py --root "$D" --verify "$D/sensitivity.csv"
python3 -B experiments/Mutation/genpages.py --restore --exe .bench/field-native/Mutation --out .bench/gen-restore
python3 -B experiments/Mutation/genpages.py --verify .bench/gen-restore
~~~

核对 24 轮、96 个进程、4,608 条批次。分开报告两档分区中恢复 Z 的首批写入、后续写入、各自刷新和累计 1、9、73 次读取后的端到端时间。另做 `--profile setcurrent` 的十二轮十方对照，核验标准与 `genpages` 相同。两组十方对照分别统计，不合并最优项。

### 连续编号的构建、读取和兼容开销

先用本次交付的脚本复核两轮原始数据。在线采集与离线复核分开记录。已有的 Windows 数据只用于检查计算流程。

~~~bash
for sample in implicit-ids contiguous-ids id-upgrade id-kernel
do
    python3 -B experiments/Mutation/genpages.py --verify "results/revision/$sample" || exit 1
done
for sample in id-ranges id-intervals
do
    python3 -B experiments/IdRanges/run.py --verify "results/revision/$sample" || exit 1
done
for sample in field-setcurrent field-rangeids field-runids
do
    D="results/revision/$sample"
    python3 -B experiments/Mutation/field.py --verify "$D" || exit 1
    for table in pairs sensitivity tails
    do
        python3 -B "experiments/Mutation/field_${table}.py" --root "$D" --verify "$D/$table.csv" || exit 1
    done
done
~~~

再按[编号存储实验](experiments/Mutation/dense.md#省略连续编号)在同一台 Linux 机器构建和运行。先做三种存储方式的单线程实验，再用同一 Mutation 可执行文件分别做两批 24 轮配对。每一批记录 SHA-256 和起止时间，保留原始文件及校验回执。

- 功能测试须覆盖跨字区间、短尾、起点移动、代次变化、恢复历史布局和并发首次展开。启用硬件加速和禁用硬件内部函数时结果一致。若 x64 暴露 AVX-512F，加测 `DOTNET_EnableAVX512F=0`。记录实际能力。
- 单线程三方组共 288 个进程、192 行汇总，每场景各有 12 轮。百万行集中与分散均命中 1,044,480 行。分散组应有 4,096 个连续区间。检查 `Contiguous` 首遍 `Ids` 分配至少 4,177,920 B。分开报告刷新、逐行求和、首次和再次遍历。小规模与百万规模均需保留。逐项列出分配为何发生，不强求不同运行时的对象头大小相同。
- 动态配对第一批 96 个进程和 4,608 条读取记录，第二批增加第三种存储方式，共 144 个进程和 6,912 条读取记录。报告两档分区的构建、首次结果、移除 Z 后刷新、读取总和、进程耗时、CPU 与工作集，列出中位数、配对差、胜平负。可见 CPU 不足 16 时仍如实标记显式 16 分区过量订阅。
- 若能还原旧程序，单独执行[升级对照](experiments/Mutation/dense.md#不启用新选项时有多大变化)，旧版逐行、新版逐行、新版区间共六组 144 个进程。核对两个入口的源码与摘要，关闭新选项的结果单列。
- 已发布的向量循环实验核验 192 个进程和 9,216 批。若本机支持 AVX-512F，可[对照两份构建](experiments/Mutation/dense.md#将编号选择移到向量循环之前)。其他机器只需回放该组。
- 十方每批 144 个进程、6,912 批、1,180 行逐对比较、118 行逐轮剔除和 144 行最慢步骤。若外部入口齐全，首先执行 `runids`，再执行 `rangeids`，两批的外部程序应保持一致。分开报告同轮与中位数结果，保留异常慢轮。外部工具链缺失时单列缺口，继续其余测试。

## 四核运行和默认同步

[四核报告](results/FOUR_CPU.md)区分逻辑 CPU、计算分区和写入线程。先在 Linux 允许的 CPU 集合中选出分属不同物理核的四个编号，记录插槽与核心。虚拟机未暴露拓扑时标为未知。可用逻辑 CPU 或实际配额不足四个时仍可离线核验。不要用 `DOTNET_PROCESSOR_COUNT` 代替亲和性。

同时查看进程的 cgroup 路径和挂载点。在 cgroup v2 中，从进程所属目录逐级向上检查可见的 `cpu.max`，记录每一级有限的配额和周期，换算为核数后取最小值。v1 对应的文件是 `cpu.cfs_quota_us` 和 `cpu.cfs_period_us`。根目录的数值只是参考。若上级限制不可见，请把实际配额标为未知，并列出已知限制。

~~~bash
python3 -c 'import os; print(sorted(os.sched_getaffinity(0)))'
lscpu -e=CPU,CORE,SOCKET,ONLINE
cat /proc/self/cgroup
grep -E ' - cgroup2? ' /proc/self/mountinfo || true
cat /sys/fs/cgroup/cpu.max 2>/dev/null || true
D=results/revision
M=experiments/Mutation
python3 -B "$M/four.py" --verify "$D/four-budget"
python3 -B "$M/four.py" --verify "$D/four-waits"
python3 -B "$M/four.py" --verify "$D/four-auto"
for variant in batch-owner batch-entered; do
  python3 -B experiments/WorldAccess/compare.py --verify "$D/$variant"
done
python3 -B experiments/WorldAccess/run.py --verify "$D/world-access"
python3 -B experiments/DefaultLayout/run.py --verify "$D/default-layout"
python3 -B "$M/field.py" --verify "$D/field-four"
for t in pairs sensitivity tails; do
  python3 -B "$M/field_$t.py" --root "$D/field-four" --verify "$D/field-four/$t.csv"
done
~~~

以下另跑一批。把 `CPUS` 改为上面查到的四个编号。ARM64 主机把 `RID` 换成 `linux-arm64`。用当前提交重新构建并独立报告。复现历史版本时按各目录 `environment.json` 中的 `source` 检出源码。

~~~bash
set -euo pipefail
CPUS=0,2,4,6
RID=linux-x64
F="$(mktemp -d)"
M=experiments/Mutation
bind4=(python3 -B "$M/four_affinity.py" --cpus "$CPUS" -- python3 -B)
for project in Mutation WorldAccess DefaultLayout; do
  dotnet publish "experiments/$project/$project.csproj" -c Release -f net8.0 -r "$RID" \
    --self-contained true -p:RuntimeFrameworkVersion=8.0.34 -p:PublishAot=true \
    -p:IlcInstructionSet=native -p:IntermediateOutputPath=obj/field-native/ \
    -p:OutputPath=bin/field-native/ -o "$F/bin/$project"
  sha256sum "$F/bin/$project/$project"
done
"${bind4[@]}" "$M/four.py" --exe "$F/bin/Mutation/Mutation" --out "$F/four-budget"
"${bind4[@]}" "$M/four.py" --waits --exe "$F/bin/Mutation/Mutation" --out "$F/four-waits"
"${bind4[@]}" "$M/four.py" --auto-wait --exe "$F/bin/Mutation/Mutation" --out "$F/four-auto"
"${bind4[@]}" experiments/WorldAccess/run.py --exe "$F/bin/WorldAccess/WorldAccess" --out "$F/world-access"
python3 -B "$M/four.py" --verify "$F/four-budget"
python3 -B "$M/four.py" --verify "$F/four-waits"
python3 -B "$M/four.py" --verify "$F/four-auto"
python3 -B experiments/WorldAccess/run.py --verify "$F/world-access"
"${bind4[@]}" experiments/DefaultLayout/run.py --exe "$F/bin/DefaultLayout/DefaultLayout" --out "$F/default-layout"
python3 -B experiments/DefaultLayout/run.py --verify "$F/default-layout"
~~~

按[十方入口表](experiments/Mutation/field.md#采集与离线复核)在同一 Bash 会话中定义 `external` 数组。入口齐全后执行下列命令。保留各项目适配器的任务池配置。

~~~bash
"${bind4[@]}" "$M/field.py" --profile four --native --runs 12 "${external[@]}" \
  --dll "$F/bin/Mutation/Mutation" --out "$F/field-four"
python3 -B "$M/field.py" --verify "$F/field-four"
for t in pairs sensitivity tails; do
  python3 -B "$M/field_$t.py" --root "$F/field-four" --out "$F/field-four/$t.csv"
  python3 -B "$M/field_$t.py" --root "$F/field-four" --verify "$F/field-four/$t.csv"
done
~~~

- 分区、固定等待与自动等待各 192 个进程、9,216 批。逐步命中数与校验和应相同。分别报告进程总耗时、CPU 时间、峰值、从初始化到首个结果，以及 4 和 5 分区的同轮差值。
- 默认布局覆盖 4,096 行和 1,048,576 行各四种分布，共 192 个进程，48 条汇总。命中数、十次校验和及编号和逐组一致。分开报告刷新分配和首次访问 `Block.Ids` 追加的分配。
- 写入共 100 个进程。旧快照仍为 0，新值为 65,536，均命中 4,096 行。逐次更新的版本增量须为 65,536，合并加法的 `local` 须为 256。分别报告写入与刷新。合并会改变中间状态，排除在同工作量排名外。
- 十方共 144 个进程、6,912 批。逐对表 1,180 行，逐轮剔除表 118 行，最慢步骤表 144 行。保留入口摘要、命中数、批次校验和及慢轮，逐项报告默认配置相对外部实现的差距。

### 复核批写时的重入成本

[批写对照脚本](experiments/WorldAccess/compare.py)需要两份不同的程序。以下在输出目录从同一提交导出三份干净源码，只对其中两份应用各自的实验改动。沿用前文定义的 `F`、`RID` 和 `bind4`。

~~~bash
for variant in before batch-owner batch-entered; do
  dest="$F/src-$variant"
  mkdir "$dest"
  git archive 71bd172ee5c888a84729dcfcdaf666a1d0b54c32 src/SparseJoin tests/SparseJoin.Tests experiments/WorldAccess README.md | tar -xf - -C "$dest"
  if [[ "$variant" != before ]]; then
    git -C "$dest" apply "$PWD/experiments/WorldAccess/$variant.patch"
  fi
  dotnet run -c Release --project "$dest/tests/SparseJoin.Tests"
  dotnet publish "$dest/experiments/WorldAccess/WorldAccess.csproj" -c Release -f net8.0 -r "$RID" \
    --self-contained true -p:RuntimeFrameworkVersion=8.0.34 -p:PublishAot=true \
    -p:IlcInstructionSet=native -p:IntermediateOutputPath=obj/field-native/ \
    -p:OutputPath=bin/field-native/ -o "$F/bin-$variant"
done
for variant in batch-owner batch-entered; do
  "${bind4[@]}" experiments/WorldAccess/compare.py --before "$F/bin-before/WorldAccess" \
    --after "$F/bin-$variant/WorldAccess" --out "$F/$variant"
  python3 -B experiments/WorldAccess/compare.py --verify "$F/$variant"
done
~~~

每次对照有 20 轮、200 个进程、10 项汇总。五种写入模式各自按同轮比较，两批各用自己的基线。逐条确认值、命中数和版本变化，不能以减少写入次数替代同一批内的锁优化。

## 单缺口布局和首次并行查询

[分析和结果](results/GAPS.md)比较同步世界中的默认连续编号与可选单缺口布局。先在仓库根目录离线复算。复算不要求四个可用核或 Native AOT。保留完整历史才能重新构建旧版。

~~~bash
set -euo pipefail
D=results/revision
M=experiments/Mutation
G=experiments/GapLayout
for s in gap-layout gap-sharing; do
  python3 -B "$G/run.py" --verify "$D/$s"
done
for s in cold-tasks cold-queue cold-lazy cold-pool gap-upgrade gap-dynamic gap-default gap-final gap-prepared; do
  python3 -B "$M/cold.py" --verify "$D/$s"
done
python3 -B "$G/paired.py" --root "$D" --verify "$D/gap-pairs.csv"
python3 -B "$M/field.py" --verify "$D/field-gaps"
for t in pairs sensitivity tails; do
  python3 -B "$M/field_$t.py" --root "$D/field-gaps" --verify "$D/field-gaps/$t.csv"
done
~~~

### 在 Linux 上重新采集

按前节核对物理拓扑与实际配额，修改 `CPUS` 和 `RID`。以下在仓库外生成临时副本。各版发布命令使用同一套工具链参数。没有指定四个可用核时，只做前面的离线回放和正确性测试。若系统不支持 Native AOT，单独报告失败原因，保留已有结果。

~~~bash
set -euo pipefail
CPUS=0,2,4,6
RID=linux-x64
F="$(mktemp -d)"
M=experiments/Mutation
G=experiments/GapLayout
bind4=(python3 -B "$M/four_affinity.py" --cpus "$CPUS" -- python3 -B)
BASE=7ea65ed15302a025cec3a6552b951d088ccc371c
V1=879c410533cfc69ce2bccbfec137cb835af27166
V2=97d0b1419a3916db1e5962e97f82f8c93fc158ff
FIELD=5e0c4140df015608bb8ee7edfc3fe20b78e00276

publish_case() {
  local rev="$1" label="$2" project="$3" patch="${4:-}" dest="$F/src-$2"
  mkdir "$dest"
  git archive "$rev" src/SparseJoin "experiments/$project" README.md | tar -xf - -C "$dest"
  if [[ -n "$patch" ]]; then
    git -C "$dest" apply "$PWD/$M/candidates/$patch.patch"
  fi
  dotnet publish "$dest/experiments/$project/$project.csproj" -c Release -f net8.0 -r "$RID" \
    --self-contained true -p:RuntimeFrameworkVersion=8.0.34 -p:PublishAot=true \
    -p:IlcInstructionSet=native -p:IntermediateOutputPath=obj/field-native/ \
    -p:OutputPath=bin/field-native/ -o "$F/$label"
  sha256sum "$F/$label/$project"
}

publish_case "$V2" layout GapLayout
publish_case "$FIELD" field Mutation
"${bind4[@]}" "$G/run.py" --exe "$F/layout/GapLayout" --out "$F/gap-sharing"
python3 -B "$G/run.py" --verify "$F/gap-sharing"
"${bind4[@]}" "$M/cold.py" --prepared "$F/field/Mutation" --out "$F/gap-prepared"
python3 -B "$M/cold.py" --verify "$F/gap-prepared"
~~~

三配置共 288 个进程和 168 条配对汇总。检查原始行的命中数、十遍校验和、编号和、点查结果，以及首次访问隐式编号的分配。组合对照共 48 个进程、2,304 批。每轮交替顺序，每个进程均无预读，单独报告 `first_ns` 和含准备时间的分段累计值。新任务失败时，保留实际错误，不混用其他二进制的结果。

### 分离调度与布局

沿用相同 Bash 会话。下面的候选补丁只作用于独立副本。编号补丁只切换查询默认参数，用于衡量配置的差异。任务、队列和两种准备方式仅用于实验。旧版布局驱动要用 V1 对应的脚本采集，用当前脚本核验。

~~~bash
compare_case() {
  "${bind4[@]}" "$M/cold.py" --before "$F/$1/Mutation" --after "$F/$2/Mutation" --out "$F/$3"
  python3 -B "$M/cold.py" --verify "$F/$3"
}
publish_case "$BASE" base Mutation
publish_case "$V2" v2 Mutation
publish_case "$V2" single Mutation single
compare_case base v2 gap-default
compare_case v2 single gap-final
for p in tasks queue lazy pool; do
  publish_case "$BASE" "$p" Mutation "$p"
  compare_case base "$p" "cold-$p"
done
python3 -B "$G/paired.py" --root "$F" --out "$F/gap-pairs.csv"
python3 -B "$G/paired.py" --root "$F" --verify "$F/gap-pairs.csv"
~~~

每个双入口对照 96 个进程、4,608 批，附加配对表 90 行。要复现共享优化之前的三个实验，再执行以下命令。只评价当前方案时可以省略这部分。

~~~bash
publish_case "$V1" v1 Mutation
publish_case "$V1" v1-single Mutation single
publish_case "$V1" v1-layout GapLayout
compare_case base v1 gap-upgrade
compare_case v1 v1-single gap-dynamic
git archive "$V1" experiments/Mutation experiments/FastRead | tar -xf - -C "$F/src-v1-layout"
"${bind4[@]}" "$F/src-v1-layout/$G/run.py" --exe "$F/v1-layout/GapLayout" --out "$F/gap-layout"
python3 -B "$G/run.py" --verify "$F/gap-layout"
~~~

### 同场运行两个同步配置和十个外部实现

按[外部实现构建说明](experiments/Mutation/field.md)创建 `external` 参数数组，保留所有框架的原始实现及线程请求。新建的 `field` 入口对应本轮测量提交。运行当前工作树的修订版时应另记提交、入口摘要与输出目录。

~~~bash
"${bind4[@]}" "$M/field.py" --profile gaps --native --runs 12 "${external[@]}" \
  --dll "$F/field/Mutation" --out "$F/field-gaps"
python3 -B "$M/field.py" --verify "$F/field-gaps"
for t in pairs sensitivity tails; do
  python3 -B "$M/field_$t.py" --root "$F/field-gaps" --out "$F/field-gaps/$t.csv"
  python3 -B "$M/field_$t.py" --root "$F/field-gaps" --verify "$F/field-gaps/$t.csv"
done
~~~

核验 144 个进程、6,912 批、1,180 条逐项目比较。报告两种配置各自的首次和后续结果。写入到读完的时间不含导入阶段，预先调度成本另看整程和组合对照。任一正确性校验失败时不作该组性能判断。保留不同硬件和系统下的反例，不以 Windows 绝对耗时作 Linux 通过标准。

## 第十八轮

本节可以单独运行。在基础验收后执行，保留仓库外的 `OUT`。基础验收会检查 Git 工作树，并将本次生成的 NuGet 包还原到独立缓存中，用包外的示例程序验证实际数值。需要包含 `29d1fe9` 的 Git 历史。复核更早的动态更新消融还要有 `b5b212f`。先在任意 CPU 上回放本仓库的结果。下列命令按 Bash 编写。

~~~bash
set -euo pipefail
D=results/revision
M=experiments/Mutation
R=experiments/RefreshRuns
P=experiments/PageCost
python3 -B "$M/test_release.py"
python3 -B "$R/run.py" --verify "$D/refresh-runs"
python3 -B "$M/four.py" --verify "$D/four-release"
python3 -B "$M/field.py" --verify "$D/field-release"
for t in pairs sensitivity tails; do
  python3 -B "$M/field_$t.py" --root "$D/field-release" --verify "$D/field-release/$t.csv"
done
python3 -B "$P/run.py" --verify "$D/release-pages"
python3 -B "$P/reuse.py" --verify "$D/release-reuse"
~~~

### 新旧库和八组同步配置

以下命令面向 Linux x64。选同一 NUMA 节点上四个不同物理核各一条可用逻辑线程，按升序设置环境变量 `CPUS`。用 `lscpu -e`、`taskset -pc $$` 和容器配额交叉确认。四核不可用时保留回放、功能测试与环境说明。不要用超额分配的结果替代相同预算的测量。

~~~bash
: "${OUT:?先完成基础验收}" "${CPUS:?填入以逗号隔开的四个逻辑 CPU 编号}"
F="$OUT/round18"
mkdir -p "$F/base/experiments/RefreshRuns"
bind4=(python3 -B "$M/four_affinity.py" --cpus "$CPUS" -- python3 -B)
flags=(-c Release -f net8.0 -r linux-x64 --self-contained true
  -p:RuntimeFrameworkVersion=8.0.34 -p:PublishAot=true -p:IlcInstructionSet=native
  -p:IntermediateOutputPath=obj/field-native/ -p:OutputPath=bin/field-native/)
git archive 29d1fe9883bef84afe9fccbe84085c654116bf53 src/SparseJoin README.md | tar -xf - -C "$F/base"
cp "$R"/{RefreshRuns.csproj,Program.cs,run.py} "$F/base/$R/"
dotnet publish "$F/base/$R/RefreshRuns.csproj" "${flags[@]}" -o "$F/before"
dotnet publish "$R/RefreshRuns.csproj" "${flags[@]}" -o "$F/after"
dotnet publish "$M/Mutation.csproj" "${flags[@]}" -o "$F/mutation"
"${bind4[@]}" "$R/run.py" --before "$F/before/RefreshRuns" --after "$F/after/RefreshRuns" --out "$F/refresh-runs"
python3 -B "$R/run.py" --verify "$F/refresh-runs"
"${bind4[@]}" "$M/four.py" --release --exe "$F/mutation/Mutation" --out "$F/four-release"
python3 -B "$M/four.py" --verify "$F/four-release"
~~~

两版必须使用相同的驱动、编译选项和亲和性。新旧比较含 48 个进程、3,456 条记录。检查固定缺口反复出现时的列复制数、写入与刷新耗时，以及缺口移动、命中行改值、同编号重建后的代次和先前快照。分别列出 4,096 和 1,048,576 个位置下五列筛选的两种 SIMD 设置，并报告硬件能力。八组实验共 192 个进程、9,216 批，按[预先指定的配置](results/RELEASE_PLAN.md)报告各相邻组的差值和同轮胜负。

### 检查跨页的双缺口回退

这是实现审核后增加的试验。先核对仓库内的附表。重新测量时使用上文的 `flags`、`bind4` 和 `F`。两个独立副本中的驱动都来自同一版本，唯一的试验改动是将三列的源页宽改为 256。保留 1,024 行块和原程序的独立校验。此操作只更改仓库外的临时目录。

~~~bash
G=experiments/GapLayout
python3 -B "$G/paged.py" --verify "$D/release-multigap"
for v in old new; do
  rev=6233fde5ac9b3bdc1a12ca3305aebb1b96616127
  if [[ "$v" == old ]]; then rev=29d1fe9883bef84afe9fccbe84085c654116bf53; fi
  dir="$F/gap-$v-src"
  mkdir "$dir"
  git archive "$rev" src/SparseJoin README.md | tar -xf - -C "$dir"
  git archive 6233fde5ac9b3bdc1a12ca3305aebb1b96616127 "$G" | tar -xf - -C "$dir"
  python3 - "$dir/$G/Program.cs" <<'PY'
from pathlib import Path
import sys
p = Path(sys.argv[1])
b = p.read_bytes()
if b.count(b"\n    });\n") != 1:
    raise ValueError("InitializeDense 的唯一锚点不匹配")
p.write_bytes(b.replace(b"\n    });\n", b"\n    }, 256);\n"))
PY
  dotnet publish "$dir/$G/GapLayout.csproj" "${flags[@]}" -o "$F/gap-$v"
done
"${bind4[@]}" "$G/paged.py" --before "$F/gap-old/GapLayout" --after "$F/gap-new/GapLayout" --out "$F/release-multigap"
python3 -B "$G/paged.py" --verify "$F/release-multigap"
~~~

共 96 个进程。每种规模分别比较 `center` 与 `two` 中的旧版和新版。用首次展开 Ids 的分配量检查布局确实不同。另报每组刷新分配和耗时、进程成本及同轮胜负。

### 对照修复后的显式编号读取

上面一批保留找到性能回退时的测量版本。修复后仍用同一个旧版入口，替换新版库，继续使用相同的分页驱动。先回放，再重测。

~~~bash
python3 -B "$G/paged.py" --verify "$D/release-fixed"
mkdir -p "$F/gap-fixed-src/$G"
git archive ef8ddde36a2fd38ca77df706eb794bc07bcf7d1f src/SparseJoin README.md | tar -xf - -C "$F/gap-fixed-src"
cp "$F/gap-new-src/$G/"{Program.cs,GapLayout.csproj} "$F/gap-fixed-src/$G/"
dotnet publish "$F/gap-fixed-src/$G/GapLayout.csproj" "${flags[@]}" -o "$F/gap-fixed"
"${bind4[@]}" "$G/paged.py" --before "$F/gap-old/GapLayout" --after "$F/gap-fixed/GapLayout" --out "$F/release-fixed"
python3 -B "$G/paged.py" --verify "$F/release-fixed"
~~~

两批各自用旧版配对。按规模和缺口数分别报告 12 轮的刷新中位数、分配、同轮差和逐轮胜负。不要把两批中的新版直接配成同轮。复算十方、计数及八组实验时，Windows 原测量版本是 `6233fde`。在交付版上重新编译得到的是另一批数据，注明实际提交号。

### 固定配置与十个外部程序

按[构建说明](experiments/Mutation/field.md)准备 Bash 数组 `external`。验证十个入口齐备后再开始，沿用上面的发布目录和 CPU 绑定。不要并行启动其他测量。

~~~bash
"${bind4[@]}" "$M/field.py" --profile release --native --runs 12 "${external[@]}" \
  --dll "$F/mutation/Mutation" --out "$F/field-release"
python3 -B "$M/field.py" --verify "$F/field-release"
for t in pairs sensitivity tails; do
  python3 -B "$M/field_$t.py" --root "$F/field-release" --out "$F/field-release/$t.csv"
  python3 -B "$M/field_$t.py" --root "$F/field-release" --verify "$F/field-release/$t.csv"
done
~~~

共 144 个进程、6,912 批、1,180 项逐项目对照。分别报告 Default 和 BatchBlock 每种事件的首循环、后续循环、纯读、端到端、进程耗时、CPU、峰值内存、极值和去掉任一轮后的变化。程序、输入与计时核验通过后，才判断胜负。要单独复测分页，另按[页成本实验](experiments/PageCost/README.md)操作，使用进程原有的 CPU 集合，并报告实际分区和 CPU 配额。分页实验与四核实验分开解释。

## 交付物

- 返回提交号、工作树状态、脱敏后的环境表和 `status.json`。每项注明通过、失败、环境受阻或未执行。检查记录中的跳过项与缺项，失败项附首条相关错误和复现命令。
- 返回实验的原始 CSV、汇总 CSV、输入摘要、发布回执和离线核验 JSON。编译产物、大型输入及工具缓存不需要回传。共享前人工检查日志中的凭据和路径。
- 按负载报告延迟、总成本和内存的取舍。区分直接测量与估计值，注明任何不同于仓库默认值的参数、竞争负载和重跑原因。结果留给委托人，整个过程不推送仓库。

## 可直接交给云端执行者

将下面的 `<交付提交号>` 替换为指定版本的完整 Git SHA。

```text
请在干净的 Linux 实例上克隆 https://github.com/SKYdayDUCK/SparseJoinBench.git
检出 <交付提交号> 并核实 HEAD 和工作树状态。按 PORTABILITY.md 执行基础、标量、并发、打包、AOT 和性能实验，先核对输入和结果，再给出同机对照。完整保留失败和负收益，缺工具链单独报告。无法构建十个框架时仍完成内部实验与已有数据的离线核验。请返回环境、分项判定、脱敏日志和原始数据。不要改代码、提交或推送。
```
