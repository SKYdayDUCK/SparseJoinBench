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

按 [field.md](field.md#采集与离线复核) 准备十个外部入口并定义 Bash 数组 `external`，可分别复测 range 与 overlap。两档 Update8、Update16 同时应用选定配置，外部程序的参数保持不变，不输出 Trace 行。省略 `--profile` 沿用原有协议。

```bash
python3 -B experiments/Mutation/field.py "${external[@]}" --dll experiments/Mutation/bin/Release/net8.0/Mutation.dll --profile range --out .bench/field-range
python3 -B experiments/Mutation/field.py --verify .bench/field-range
python3 -B experiments/Mutation/field.py "${external[@]}" --native --dll .bench/field-native/Mutation --profile overlap --out .bench/field-overlap
python3 -B experiments/Mutation/field.py --verify .bench/field-overlap
```

要单独比较两种配置的影响，须保持发布方式、二进制与其他条件一致。
