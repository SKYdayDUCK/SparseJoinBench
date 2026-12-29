# SparseJoin 使用指南

[返回首页](README.md) · [战斗示例](samples/QuickStart/Program.cs) · [库源码](src/SparseJoin/) · [测试](tests/SparseJoin.Tests/Program.cs)

## 1　接入项目

库面向 .NET 8，使用 C# 12 编译，无第三方运行时依赖。从仓库根目录运行示例和测试。

~~~powershell
dotnet run -c Release --project samples/QuickStart
dotnet run -c Release --project tests/SparseJoin.Tests
~~~

接入自己的项目时，可以引用源码。把下例中的项目路径换成自己的项目位置。

~~~powershell
dotnet add ../MyGame/MyGame.csproj reference src/SparseJoin/SparseJoin.csproj
~~~

也可以使用本地 NuGet 包。两种方式任选其一。

~~~powershell
dotnet pack src/SparseJoin/SparseJoin.csproj -c Release -o .bench/packages
dotnet add ../MyGame/MyGame.csproj package SparseJoin --version 0.1.0 --source .bench/packages
~~~

接入已有 ECS 时，在同步步骤中将业务实体映射到稳定的整数 ID。第一次导入时添加组件，以后只传递新增、删除和修改。原 ECS 继续负责业务状态。要停用快照，只需停掉同步步骤，释放缓存并让查询及快照的引用离开作用域。库不自动监听外部字段变化，也不负责 Unity 的线程调度。

## 2　五个必要条件，只保留两列值

以下程序与示例项目一致。玩家和斥候都具有位置、速度和生命，只有玩家还具备攻击与防御。两条查询共享前三列的交集。战斗查询排除被禁用的实体，只需要位置和生命两列的数据。

~~~csharp
using SparseJoin;

var world = new World(2048);
var pos = world.Register<Position>("位置");
var vel = world.Register<Velocity>("速度");
var hp = world.Register<Health>("生命");
var atk = world.Register<Attack>("攻击");
var def = world.Register<Defense>("防御");
var disabled = world.Register<Disabled>("禁用标记");

// 战士具备五项战斗组件，斥候只满足移动查询。
var warrior = world.Create(7);
world.Set(warrior, pos, new Position(1, 2));
world.Set(warrior, vel, new Velocity(3, 0));
world.Set(warrior, hp, new Health(100, 100));
world.Set(warrior, atk, new Attack(25));
world.Set(warrior, def, new Defense(10));
var scout = world.Create(12);
world.Set(scout, pos, new Position(5, 6));
world.Set(scout, vel, new Velocity(4, 1));
world.Set(scout, hp, new Health(60, 60));

// 两条查询复用相同的三个必要条件。战斗快照只复制位置和生命。
using var shared = world.Cache(pos, vel, hp);
var combatQuery = world.Select(pos, vel, hp, atk, def).Exclude(disabled).Project(pos, hp).Use(shared).Build();
var movableQuery = world.Select(pos, vel, hp).Use(shared).Build();

Console.WriteLine($"参战 {combatQuery.CountMatches()} 人，可移动 {movableQuery.CountMatches()} 人");
Console.WriteLine($"交集缓存命中 {shared.Hits} 块，首次计算 {shared.Misses} 块");

var before = combatQuery.Refresh();
world.Set(warrior, hp, new Health(65, 100));
combatQuery.Refresh();
var after = combatQuery.Capture();
if (!before.TryGet(warrior, hp, out var oldHp) || !after.TryGet(warrior, hp, out var newHp))
    throw new InvalidOperationException("战士未进入战斗快照。");
Console.WriteLine($"战士生命值从 {oldHp.Current} 变为 {newHp.Current}");

for (int i = 0; i < after.BlockCount; i++)
{
    var block = after.GetBlock(i);
    var positions = block.Read(pos);
    var health = block.Read(hp);
    for (int j = 0; j < block.Count; j++)
        Console.WriteLine($"实体 {block.Ids[j]} 位于 ({positions[j].X}, {positions[j].Y})，生命 {health[j].Current}/{health[j].Max}");
}

world.Remove(warrior, pos);
Console.WriteLine($"移除战士位置后，参战 {combatQuery.Refresh().Count} 人，可移动 {movableQuery.CountMatches()} 人");

readonly record struct Position(float X, float Y);
readonly record struct Velocity(float Dx, float Dy);
readonly record struct Health(int Current, int Max);
readonly record struct Attack(int Power);
readonly record struct Defense(int Armor);
readonly record struct Disabled(byte Flag);
~~~

扣血只改变数值，公共交集仍然有效。移除位置时，两个查询都要重新判断对应区间。若改成移除防御，公共交集可以继续使用，只有战斗查询需要重新筛选。

## 3　定义筛选、投影和缓存

| 调用 | 实际行为 |
|---|---|
| `world.Register<T>(name)` | 新建一列，T 要满足 `unmanaged`。相同类型或名称的列也由不同句柄区分 |
| `world.Select(a,b)` | 要求同时拥有 a、b，至少一个必需条件 |
| `.Any(c,d)` | 还要拥有 c、d 中至少一列。多次调用会合并成同一组可选条件 |
| `.Exclude(f,g)` | 拥有 f 或 g 就排除。不检查值，值为零的成员仍然存在 |
| `.Project(a)` | 只保留 a 的值。可指定任意必需列子集，默认保留全部必需列。空 `.Project()` 只保留实体身份及索引 |
| `.Use(cache)` | 绑定一份缓存，缓存的全部列都必须属于本查询的必需列 |
| `.Build(options)` | 冻结本次配置，后续修改构造器不影响已建查询 |
| `query.CountMatches()` | 根据当前成员关系计数，不复制组件值，不发布快照 |
| `query.Refresh()` | 根据变更信息生成并发布快照，返回这次可读取的版本 |
| `query.Capture()` | 取得最近一次发布的完整版本。首次刷新之前调用会抛异常 |

传入不同世界的列、重复的筛选列或投影未必存在的列都会报错。若要按 `hp > 0` 过滤，可以在读取时判断，也可在写入时维护代表存活状态的标记列。

### 怎样决定缓存什么

- **临时查询**省略 `Cache` 和 `Use`。
- **反复检查同一条件**可以创建 `world.Cache(a,b,c,d,e)`，并在相应查询构造器调用 `.Use(cache)`。
- **多个查询都有 a、b、c 三个必要条件**可以共享 `world.Cache(a,b,c)`。其余条件由各查询分别计算。
- **只需重复读已发布结果**可直接保存一次 `Capture()` 的返回值。读取快照不访问筛选缓存。使用 `snapshot.Count` 即可得到该版本的命中数。

缓存按块延迟创建。增删缓存列的成员，会让相应块在下次访问时重新计算。只改值或增删其他列不会导致缓存失效。`Hits` 和 `Misses` 的单位是块，一次查询可能命中数千块。`PayloadBytes` 只计已分配的位图，不含对象头、目录和版本戳。

`Clear()` 丢弃已经计算的块并清零统计，后续可重新填充。`Dispose()` 结束使用，绑定该缓存的查询不能再计数或刷新。已经发布的快照仍然有效。关闭常驻位图的世界不支持交集缓存。

## 4　选择更新方式和索引

~~~csharp
var query = world.Select(pos, vel, hp, atk, def)
    .Project(pos, hp)
    .Build(new QueryOptions
    {
        Refresh = RefreshMode.Adaptive,
        RebuildThreshold = 0.65,
        ShareColumns = true,
        Lookup = LookupMode.Rank,
        Simd = true
    });
~~~

以上为默认配置。默认块宽 1,024 个 ID。块宽须为 64 的正整数倍，最后一块可以只使用一部分。块越小，一次零星写入需要复制的行可能越少，但块目录和每块的数组对象会增加。

| 选项 | 行为 |
|---|---|
| `RefreshMode.Full` | 每次重建完整快照，包括源数据未变时 |
| `RefreshMode.Incremental` | 只重建筛选条件的成员关系或投影值有变化的块 |
| `RefreshMode.Adaptive` | 成员关系有变化且涉及的块占比达到阈值时全量重建，否则采用增量刷新。阈值可设为 0 到 1 |
| `ShareColumns` | 开启后，如果块内的实体 ID 和代次没变，沿用该块未修改的列。关闭后改动块会复制全部投影列 |
| `LookupMode.Rank` | 用位图、每 64 位的前缀计数和 PopCount 定位 |
| `LookupMode.Dense` | 非空块分配每 ID 一个整数的下标表，适合频繁随机点查 |
| `LookupMode.BinarySearch` | 在已有的 ID 数组中二分，不分配查找表 |
| `Simd` | 控制位图 AND 运算是否可用硬件向量指令。业务函数的向量化另行控制 |

调用 `query.LastRefresh` 可检查本次重建块数、被复制的块内列数、沿用块数和是否全量重建。修改数值也会标记写入，即使写回的是相同值。非全量模式下，无相关变更时沿用旧快照及其版本。快照版本是本次构建对应的世界版本，不能用作帧号。

## 5　替换业务计算

`Block.Read(column)` 每次返回类型化的只读跨度。先按块取列，在块内循环。下面使用示例里的 `Health` 类型，统计整个战斗快照中的剩余生命。

~~~csharp
long healthSum = after.Sum(block =>
{
    long sum = 0;
    foreach (var value in block.Read(hp))
        sum += value.Current;
    return sum;
}, ExecutionMode.Auto, maxWorkers: 8, minRowsPerWorker: 65536);
~~~

`Sum` 对每块调用一次函数，包括空块，按 64 位整数回绕求和。默认 `Auto` 按命中数除以 65,536 向下取整，并受块数、可见处理器和默认 16 的上限约束。少于两个分区时串行计算。可显式指定 `Serial` 或 `Parallel`。并行回调必须可重入，不要修改外部共享状态。需要其他归约、浮点累加或特殊顺序时，直接用 `GetBlock(i)` 循环即可。

内置 `Int32Kernels.Checksum` 仅用于三个整数列的示范计算。它在硬件支持时使用 AVX2，尾部和不支持 AVX2 的处理器走标量路径。用户定义的函数需要自己决定如何向量化。

## 6　并发和生命周期

1. 让一个写者串行操作 `World`、构造器、缓存、`CountMatches` 和 `Refresh`。先完成整批改变，再刷新。第一次刷新后才向读者提供查询对象。
2. 读者通过 `Capture()` 获取引用，一次任务只取一次。即使写者销毁并复用同一个 ID，旧快照也继续引用自己的数据。多条查询各自发布，若要求它们跨查询同版本，由上层在所有刷新结束后一次发布包含多份快照的对象。
3. `block.GetEntity(row)` 返回该行的世界身份、ID 与代次。在写者处理延迟命令时用 `world.IsAlive(entity)` 核实。不要只保留 ID，也不要在读线程直接访问可变世界。
4. 释放读者引用后，旧块由 .NET 垃圾回收器回收。保留大量旧版本会增加内存占用。注意列句柄本身引用所属世界。

世界的容量在创建时固定，ID 在 `[0, capacity)` 范围内。每个注册列在源端都按容量分配值数组。即使成员很少，大结构体和稀疏外部 ID 也可能占用大量内存。外部 ID 跨度很大时，先映射到紧凑的本地 ID。包含引用类型的组件可在此处存储数值字段或资源索引，字符串和对象留在上层。

## 7　从现成的数据批量导入

如果所有本地 ID 都有效，可以一次创建整个编号范围，再按列导入。下面沿用战斗示例的 `Health` 类型。

~~~csharp
var imported = World.CreateDense(4096);
ComponentEntry<Health>[] initial =
[
    new(12, new Health(60, 60)),
    new(7, new Health(100, 100))
];
var life = imported.Import<Health>("生命", initial);
var living = imported.Select(life).Build();
Console.WriteLine(living.Refresh().Count); // 2
var entity = imported.GetEntity(7);
imported.Set(entity, life, new Health(65, 100));
living.Refresh();
~~~

这里有 4,096 个活实体，只有两个拥有生命组件。若只有 7 和 12 两个实体存活，用普通构造函数和两次 `Create` 建立世界，再导入同一列。`Import` 每次新建一列，按**当前**存活的 ID 写入，条目可以乱序。重复 ID、越界或空位会让本次导入整体失败。非空列成功导入后，世界版本递增一次。延迟到下一帧执行的命令仍要保存原实体句柄并核实代次。

## 8　何时复用专用线程

`Snapshot.Sum` 使用现有的 .NET 调度设施。若同一种计算连续执行，且程序可以为它保留固定数量的线程，可以显式创建 [SnapshotWorkers](src/SparseJoin/SnapshotWorkers.cs)。示例中由调用方决定线程上限和每个分区至少处理多少行。

~~~csharp
using var workers = new SnapshotWorkers(8);
Func<Block, long> totalHealth = block =>
{
    long sum = 0;
    foreach (var value in block.Read(hp))
        sum += value.Current;
    return sum;
};
long oldTotal = workers.Sum(before, totalHealth, minRowsPerWorker: 8192);
long newTotal = workers.Sum(after, totalHealth, minRowsPerWorker: 8192);
~~~

线程组的上限包含调用者自身。上例会创建七个后台线程。快照太小时，调用者独自完成计算。在循环外创建线程组，用完后释放。各分区拿到连续的块区间，负载差别大时会等最慢的分区。后台线程在短暂自旋后休眠，存在唤醒开销。每帧调用一次的系统应另外测量休眠后的首次调用。

同一个线程组一次只接收一次提交，重入、并发提交和计算期间释放都会抛出异常。后台线程不继承提交者的执行上下文，回调应显式接收所需数据，不依赖 `AsyncLocal` 或当前文化设置。回调抛错后，线程组等待其他分区收尾，再把异常交给调用者。调度等待被中断也会先等待这一批完成。

[三列整数示例](src/SparseJoin/Int32Wide.cs)提供 `Int32Wide.Checksum`，优先使用 AVX-512F，否则转交 AVX2 或标量路径。线程组和向量计算可以分别选择。使用其他公式时，把上面的回调换成业务代码即可。
