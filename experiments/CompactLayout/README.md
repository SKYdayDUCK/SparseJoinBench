# 紧凑源列与稠密、分页源列的真实库对照

在仓库根目录运行，使用 .NET 8 SDK 和 Python 3。输出目录必须尚不存在。

```powershell
dotnet build experiments/CompactLayout/CompactLayout.csproj -c Release
python experiments/CompactLayout/run.py --out .bench/compact-layout
```

直接引用 src/SparseJoin。沿用 Layout 的固定种子 20261229、乱序输入和 32 字节非托管值。每个候选单独创建 World.CreateDense(1048576, 1024)。cluster1 为集中前 10,485 个 ID，random1 和 random50 分别随机选取 10,485 和 524,288 个不同 ID。比较 dense、page16、page1024 和 ImportCompact。所有查询仅投影被测列，固定 Rank。

驱动串行运行 5 个关闭分层编译的进程，每进程用 4,096 个实体预热全部候选，再按进程轮转场景。每场景两轮，轮转候选顺序，候选间执行 GC。raw.csv 保存全部 120 条记录，summary.csv 保存 12 组结果，先取进程内两轮中位数，再取五进程中位数。没有按速度或分配量过滤样本。

- allocated_bytes 是一次导入的当前线程托管分配增量，含目录、成员表和导入临时分配，排除输入和世界准备。import_us 和 refresh_us 是导入与首次 Refresh 的微秒数，后者不含查询构建。count 为首次快照行数。
- batch 取乱序输入前十分之一，向下取整。对同一批预先取得的实体句柄依次批量改值、移除、重新添加不同值。update、remove、readd 的 _bytes 和 _us 分别为整批托管分配和微秒数，包含构造写入值，排除各阶段后的刷新与逐条校验。
- value_bytes、remaining_value_bytes、restored_value_bytes、cleared_value_bytes 分别为导入、批量移除、重新添加、全部清空后的 AllocatedValueBytes。对照重新添加的分配增量可观察容量复用成本。值槽字节不包含对象头和目录，也不等于常驻内存。
- 每次刷新核对行数、成员及完整值。检查单纯改值保持容量、无变更刷新复用快照。全部清空后核对空结果、稠密保留容量、其他布局释放值槽，并重新验证首个快照的所有原值。
