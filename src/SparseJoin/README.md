# SparseJoin

SparseJoin 为 .NET 8 应用提供强类型组件列、交集查询和只读快照。写入世界后调用 `Refresh()` 发布结果。已发布的快照可以由多个线程并发读取。

```csharp
using SparseJoin;

var world = new World(1024);
var hp = world.Register<int>("生命");
var warrior = world.Create(7);
world.Set(warrior, hp, 100);
var query = world.Select(hp).Build();
var before = query.Refresh();
world.Set(warrior, hp, 65);
var after = query.Refresh();
```

同一世界默认同步单次操作。若多个写入之间不能插入其他操作，可使用 `WriteBatch`。批次发生异常时，已完成的写入会保留。

参阅[使用指南](https://github.com/SKYdayDUCK/SparseJoinBench/blob/main/GUIDE.md)和[完整战斗示例](https://github.com/SKYdayDUCK/SparseJoinBench/blob/main/samples/QuickStart/Program.cs)。
