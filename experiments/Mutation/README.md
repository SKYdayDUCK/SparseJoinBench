# 百万实体改值、移除和恢复组件

比较同一个系统处理 32 处修改后，返回三列整数归并结果所需的时间。选择了在前几组连续读取中表现靠前的 Bevy、Flecs，以及同样使用紧密排列组件的 EnTT。依赖版本和既有横评一致，独立编译本目录中的运行程序。上游源码不需改动。

[十个项目的动态更新对照](field.md)补充了其余七个框架，统一从第一次改值开始，建库后不做额外的完整求和。下文保留早先的三方协议。三方协议下 SparseJoin 会在首次改值前预读一次，三个外部项目没有这一步，比较第一步时需要考虑预热差异。

## 在仓库根目录复现

按照[依赖构建说明](../../BENCHMARKS.md)准备 EnTT 头文件、Flecs 源码和 Rust 依赖。以下为使用 GCC、Cargo 与 .NET 8 的 Linux 命令。构建本机版本后仅在兼容的 CPU 上运行。

```bash
mkdir -p .bench
dotnet build experiments/Mutation -c Release
cargo build --release --locked --manifest-path baselines/rust/Cargo.toml --example mutation
g++ -O3 -DNDEBUG -std=c++20 -march=native -DUSE_ENTT -I .bench/entt-src/single_include experiments/Mutation/native.cpp -o .bench/mut-entt
gcc -O3 -DNDEBUG -march=native -c .bench/flecs-src/distr/flecs.c -o .bench/mut-flecs.o
g++ -O3 -DNDEBUG -std=c++20 -march=native -I .bench/flecs-src/distr experiments/Mutation/native.cpp .bench/mut-flecs.o -pthread -lm -ldl -o .bench/mut-flecs
python3 experiments/Mutation/run.py --entt .bench/mut-entt --flecs .bench/mut-flecs --bevy baselines/rust/target/release/examples/mutation --out .bench/mutation
```

Windows 使用 MinGW 时，Flecs 链接参数改为 `-ldbghelp -lws2_32`，两个原生程序和 Rust 示例均以 `.exe` 结尾，Python 入口可用 `python`。以上命令需要新的输出目录。

## 输入和更新

每个程序只建库一次。1,048,576 个实体初始均有 X、Y、Z，值分别为 ID 对 251、241、239 取余再加一。每轮包含以下四次操作，每次操作之后连续求和 1 次、8 次、64 次。

| 操作 | 32 个目标 ID，i 从 0 到 31 | 预期命中 |
|---|---|---:|
| 集中改值 | 512 + i，X 加一 | 1,048,576 |
| 分散改值 | 512 + 32,768 × i，X 加一 | 1,048,576 |
| 移除组件 | 分散组移除 Z | 1,048,544 |
| 恢复组件 | 分散组重新添加 Z，取初值 | 1,048,576 |

两组改值都包含实体 512。每轮结束后保留 X 的所有变化。参考程序独立累积每次更新，按每批验证命中数和 `(long)x * y + z + id + 1` 的求和结果。原始数据保留四轮，第一轮用于预热。每个程序运行五个进程，轮换顺序。

## 如何读表

`raw.csv` 中的三行共用同一次写入和刷新。`summary.csv` 对每次操作分别累计到第 1、9、73 次读取，写入和刷新各计一次。先求同一次操作的合计时间，再取每个进程内三个正式轮次的中位数，最后对五个进程取中位数。不能把表中独立的中位数相加来还原合计值。

- Full 与 Delta 的块宽都为 4,096，最多 16 个分区，每个分区至少 8,192 行。X 加一从前一个快照点查旧值再写入，计入写入耗时。每步显式刷新一次。Full 对每次读取都遍历全部命中行。
- Bevy 使用并行查询，EnTT 使用 owning group，Flecs 使用缓存查询。外部程序通过各自的可变组件接口修改数据，维护工作计在写入或读取内，没有单列的快照刷新。每次读取都实际遍历。
- Delta 在初次计算后保留每个块的部分和。改值后只重算变化块，同一快照的后续调用直接返回结果。这个策略只适用于相同的纯函数。比较同等遍历工作量时，应选择 Full。调用方如果知道同一请求将重复，也可以自行缓存其他实现的归并结果。
- 操作连续执行，没有模拟休眠。排除建库、输出、校验和操作间的间隙。每个实体最多移除或恢复一个组件，本实验没有删除实体、复用 ID 或并发写入。

## 在同一批中选择块宽

给上方 Python 命令追加 `--widths` 并使用新的 `--out` 目录。其余命令不变。脚本比较两种读取策略各自的六个宽度和三个外部实现，在每轮中按顺序循环并移动四个起始位置。五轮共 75 个进程，原始 3,600 条，汇总 180 条。名称后的数字为物理块宽。默认模式仍固定为 4,096。不同宽度运行时同一操作写入同一组 ID。

每个格子应和同轮对照比较。在实际项目中块宽创建世界时确定，不能按一帧的结果事后切换。在未使用这组数据调参的代表性轨迹上还应重复测量。

## 复核新版和原始批次

[单次改值和等待策略](updates.md)保持块宽、复用设置和业务计算一致，分别考察按当前编号更新、并行分区数和等待策略。

[反复增删组件](layout.md)对照新旧实现、复用开关和三个外部程序，并改变每轮删除的位置来测量分配。

- [新旧版本交替运行](paired.md)分别测刷新、完整遍历和增量求和。
- [单写者直接读取当前组件](owner.md)与快照读取在同一套程序内比较。
- [逐项关闭优化](ablate.md)固定块宽，以相同输入分别移除五项快速路径。
- [变更次数与分配](../JournalWindow/README.md)在相同块和不同块上测量日志刚好够用和过期时的差别。

从仓库根目录运行 `python3 -B experiments/Mutation/verify.py --root results/revision --owner`。校验器回放原始批次，按相同的输入预期和计时规则重算汇总。它能发现缺项和汇总不一致。单凭 CSV 无法确认当时执行的二进制来自哪个源码版本，也不能重测 CPU 时间和进程峰值。
