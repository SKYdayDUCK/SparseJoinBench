# 真实库的源列分页和快照索引实验

在仓库根目录运行，使用 .NET 8 SDK 和 Python 3。输出目录必须尚不存在。

```powershell
dotnet build experiments/Layout/Layout.csproj -c Release
python experiments/Layout/run.py --out results/layout-01
```

项目直接引用 src/SparseJoin。驱动串行启动 5 个关闭分层编译的 Release 进程。每个进程先用 4,096 个实体预热，再轮转场景，每个场景测两轮，按进程、场景位置和轮次轮转各组内候选顺序。每个候选独立创建 World.CreateDense(1048576, 1024)，候选间执行 GC，计时外完成准备和校验。用种子 20261229 生成集中前 10,485 个 ID、随机 10,485 个 ID 和随机 524,288 个 ID 三组数据，均乱序导入单列 32 字节值。每个场景的所有候选使用相同输入。

- source 组固定 Rank。比较两参数 Import 和每页 16、64、256、1024 个值槽的三参数 Import。value_bytes 为源列 AllocatedValueBytes，allocated_bytes 为单次 Import 的当前线程托管分配增量，包含目录、成员表等，排除世界和输入准备。import_us 为导入微秒。逐个删除时按剩余成员核对每页归还时机，清空后记录 after_remove_bytes 并检查刷新为空。此处归还表示列已解除值页引用，不代表进程常驻内存立即下降。
- lookup 组固定稠密源列。比较 Rank、BinarySearch、Dense 和 Adaptive。index_bytes 取 Snapshot.IndexBytes，只统计辅助索引。提前生成相同的 65,536 个乱序句柄，成员和非成员各半，有放回抽样。完整校验后重复点查 24 遍，probe_ns 为每次 TryGet 连同循环、命中计数和首字段累加的平均纳秒。probes、hits、checksum 均为 24 遍合计。另行销毁并重建同编号实体，检查新旧快照拒绝错误代际并保留各自的值。
- 两组 count 和 refresh_us 分别为首次 Refresh 返回的命中行数和调用微秒，不含查询构建。逐条核对所有命中值。raw.csv 共 270 条，summary.csv 共 27 条，先取进程内两轮中位数，再取五进程中位数。空字段表示该组未报告该项。时间受机器、GC 和缓存状态影响。
