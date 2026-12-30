# SparseJoin 使用指南

[返回首页](README.md) · [战斗示例](samples/QuickStart/Program.cs) · [库源码](src/SparseJoin/) · [测试](tests/SparseJoin.Tests/Program.cs)

## 1　接入项目

首选默认配置。世界负责同步，查询负责选择刷新和索引方式，`Snapshot.Sum` 根据行数与可见处理器决定分区数。无需自行创建线程。多线程需要共同完成读改写时，请先看第 6 节的批量写入示例。

从旧版升级时留意三处差异。原有构造函数现在会同步访问同一世界，不能在回调中等待其他线程访问这个世界。查询默认用连续区间存编号、自适应定位，并复用代次相同的满块数组。原来依赖刷新时分配编号的应用可以指定 `IdStorageMode.Explicit`、`LookupMode.Rank` 和 `ShareGenerationVectors = false`。此外，`Sum` 未指定工作线程上限时，默认上限从 16 降至 8。可显式传入正数覆盖。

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

库不依赖特定宿主。接入已有 ECS 时，在同步步骤中将业务实体映射到稳定的整数 ID。首次导入后只传递新增、删除和修改。库不会自动监听外部字段变化。

库声明了 `IsAotCompatible`，由应用选择是否发布为 Native AOT。以下以 Windows x64 为例。请按目标平台选择运行时标识并安装原生编译工具链，检查发布警告并验证应用产物。

~~~powershell
dotnet publish samples/QuickStart/QuickStart.csproj -c Release -r win-x64 -p:PublishAot=true
~~~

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

var totalHp = new IncrementalSum(block =>
{
    long sum = 0;
    foreach (var health in block.Read(hp)) sum += health.Current;
    return sum;
});
var before = combatQuery.Refresh();
long initialHp = totalHp.Sum(before);
world.WriteBatch(w =>
{
    w.Set(warrior, hp, new Health(65, 100));
    combatQuery.Refresh();
});
var after = combatQuery.Capture();
if (!before.TryGet(warrior, hp, out var oldHp) || !after.TryGet(warrior, hp, out var newHp))
    throw new InvalidOperationException("战士未进入战斗快照。");
Console.WriteLine($"战士生命值从 {oldHp.Current} 变为 {newHp.Current}");
Console.WriteLine($"参战总生命值从 {initialHp} 变为 {totalHp.Sum(after)}");

for (int i = 0; i < after.BlockCount; i++)
{
    var block = after.GetBlock(i);
    var positions = block.Read(pos);
    var health = block.Read(hp);
    for (int j = 0; j < block.Count; j++)
        Console.WriteLine($"实体 {block.GetId(j)} 位于 ({positions[j].X}, {positions[j].Y})，生命 {health[j].Current}/{health[j].Max}");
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

### 只需要反复计数

~~~csharp
var counter = world.Select(pos, vel, hp).Use(shared).BuildCounter();
int count = counter.CountMatches();
int rebuilt = counter.LastRecomputedBlocks;
~~~

`BuildCounter(simd: true)` 冻结筛选条件，忽略投影。默认模式下，计数器与世界、交集缓存由同一把锁保护。首次计数计算所有块。同一世界版本直接返回总数，版本改变后只重算筛选列成员发生变化的块。仅改值不会触发重算。计数器不发布快照。`counter.Clear()` 只清空自身结果，下次重算全部块。外部交集缓存释放后即使世界版本未变，计数也会抛出异常。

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
        ReusePreviousLayout = false,
        ShareGenerationVectors = true,
        ShareSourcePages = false,
        ReuseUnchangedPages = false,
        Lookup = LookupMode.Adaptive,
        IdStorage = IdStorageMode.Contiguous,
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
| `ReusePreviousLayout` | 默认关闭。增量刷新时可为每个块保留上一种不同的成员组合。需要启用 `ShareColumns`。选用全量刷新时不建立这份记录 |
| `IdStorage` | 默认用[连续区间](#何时可以省下整列实体编号)，省略编号数组的块始终按偏移定位 |
| `LookupMode.Rank` | 用位图、每 64 位的前缀计数和 PopCount 定位 |
| `LookupMode.Dense` | 非空块分配每 ID 一个整数的下标表，适合频繁随机点查 |
| `LookupMode.BinarySearch` | 在已有的 ID 数组中二分，不分配查找表 |
| `LookupMode.Adaptive` | 逐块选择。连续 ID 按范围直接定位。其余块若 Rank 占用不超过匹配 ID 数组的字节数，则用 Rank，否则二分 |
| `Simd` | 控制位图 AND 及非常驻成员数组转位图时能否用硬件向量指令。转换路径需硬件支持 256 位向量，尾部不足 64 行时逐项处理。业务函数的向量化另行控制 |

调用 `query.LastRefresh` 可检查本次重建块数、被复制的块内列数、沿用块数和是否全量重建。修改数值也会标记写入，即使写回的是相同值。非全量模式下，无相关变更时沿用旧快照及其版本。快照版本是本次构建对应的世界版本，不能用作帧号。

### 哪些组件值得多留一版

假设有 4,096 个单位都带位置和生命组件。隐藏其中一个单位后，查询返回 4,095 行。下一次它重新出现，行数又回到 4,096。即使其他单位没有变化，位置、生命值、ID 和代次也需要重新对齐。打开 `ReusePreviousLayout` 后，查询会保留该块在第一次隐藏之前的数组。单位重新出现时可以直接检查这些数组。

~~~csharp
var visible = world.Select(pos, hp).Exclude(hidden)
    .Build(new QueryOptions { ReusePreviousLayout = true });
~~~

1. 先核实本块全部匹配实体的 ID 和代次。只数行数会漏掉同一个编号被新实体复用的情况。Rank 索引可以直接比较成员位图，其他索引也可以逐个检查。
2. 对每个投影列，若该块从保留的版本起没有写入，直接沿用原数组。写过的稠密列只有在匹配编号连续或中间只缺一个编号、能够安全地按字节比较且内容完全相同时才沿用。对于写过的分页列，只有另行启用 `ShareSourcePages` 才会优先尝试共享当前完整源页。即使关闭整页共享，也可复用历史投影。没有直接共享源页时，部分命中的块若连续或只有一个内部缺口，按页比较命中行的原始字节，完全相同就复用历史投影。缺口所在行不参与比较。浮点的正零与负零位型不同，不能替代。其余情况和写过的紧凑列重新复制。
3. 如果隐藏期间其他单位受伤，生命列需要复制，位置列仍可能沿用。即使所有列都能沿用，刷新也会发布对应当前版本的块。业务计算仍然逐行执行。

同一块至多多留一种成员组合，只有 ID 或代次发生变化才轮换。全量重建会清空这份记录。记录由查询持有，与读者自行保留的快照分开。若每次变化都涉及新实体，保留的数组可能一直用不上，而且要等到记录被替换、清空或查询不再可达才有机会回收。对这种负载，先用默认设置。评估时同时看刷新中的分配量、存活对象和完整进程峰值。`IndexBytes` 只计当前快照的索引。

### 变更很多时会漏掉更新吗

假设刚刚刷新了快照，写者只改了两个不同块里的生命值。对于至少有 32 个块的世界，库会记下最近 256 次版本变化涉及的块。下一次刷新先找出这两个候选块，再检查列版本。移动查询如果不依赖生命列，就可以继续返回原快照。生命查询只替换需要更新的块。计数器关注成员是否发生变化，因此这两次改值都不需要重新计数。

这里的 256 指版本次数。库单独记下最后一段连续写入的块号和起始边界。只要从上次检查后都写在同一块，即使写了 257 次，仍能直接检查那一块。若跨过多个块且较早记录已被覆盖，刷新会检查所有块的版本，仍然只复制需要更新的内容。小于 32 块的世界直接检查块版本。检查所有块与重建所有块是两个步骤，后者由刷新策略决定。发布新快照时还需要复制块引用目录，块数很大时应把这部分分配也计入成本。

`snapshot.IndexBytes` 只统计额外索引数组。Rank 每 64 个 ID 占 12 字节，Dense 每个 ID 占 4 字节，均按完整块宽计入尾块填充。空块、范围直算和二分不计额外字节。编号数组及其延迟建立的缓存、代次、投影值和对象头另计。

### 何时可以省下整列实体编号

假设一块负责 256 到 511 号，前两行缺少生命组件，余下的 254 行都命中。保存起点 258 和行数 254 就能算出任意一行的编号。下标 3 对应 261 号。如果第 400 号也不再命中，这种加法就会从缺口处开始出错。查询会自动改用逐行编号。

~~~csharp
var query = world.Select(pos, hp).Build(new QueryOptions
{
    IdStorage = IdStorageMode.Contiguous,
    Lookup = LookupMode.Adaptive
});
var view = query.Refresh();
for (int i = 0; i < view.BlockCount; i++)
{
    var block = view.GetBlock(i);
    bool consecutive = block.TryGetIdRange(out int first);
    for (int row = 0; row < block.Count; row++)
    {
        int id = consecutive ? first + row : block.GetId(row);
        // 在本帧用 id 关联其他只读数据。
    }
}
~~~

直接用 `GetId(row)` 就能处理所有布局。上例在进入内层循环之前判断一次连续性，方便对整段编号做批量计算。只要匹配非空且连续，`TryGetIdRange` 就返回真，即使当前存的是数组。空块或存在内部缺口时返回假，输出起点为零。它不会告诉你采取了哪种存储方式。

| `IdStorageMode` | 哪些块省略编号数组 | 适合先试的场景 |
| --- | --- | --- |
| `Explicit` | 无 | 下游固定要拿 `Block.Ids` 或编号交错缺失 |
| `FullBlocks` | 有效编号全部命中，包括末尾不足一块的部分 | 大部分块完整，其余块经常出现多个缺口 |
| `Contiguous`（默认） | 任何非空且连续的命中区间，包括单行 | 过滤经常去掉块的开头或末尾 |
| `SingleGap` | 连续区间，以及整块有效编号中仅缺一个内部编号的情况 | 多数块完整，少数实体暂时失去组件，读者按行扫描或凭实体句柄点查 |

假设末尾块只有 8 个有效编号，从 128 到 135。编号 131 缺少生命组件，查询结果依次是 128、129、130、132、133、134、135。用 `SingleGap` 时，只需记住起点 128、行数 7 和缺口前的行数 3。按零起始行号计算，第 2 行的编号是 130，第 3 行要跳过 131，编号是 132。反过来查 131 直接返回未命中，查 132 映射到第 3 行。

~~~csharp
var query = world.Select(pos, vel, hp).Build(new QueryOptions
{
    IdStorage = IdStorageMode.SingleGap
});
var snapshot = query.Refresh();
~~~

若缺的是首尾编号，默认的连续区间已能处理。若有效范围内缺少多个编号且剩下的编号不连续，仍保存编号数组并使用 `Lookup`。即使两次刷新行数相同，库也会检查缺口位置和代次，防止把旧列放到错误的行上。

省略数组的块直接按偏移查找，优先于 `Lookup`。其余块按 `Lookup` 建索引。编号相同的两个实体可能属于不同代，快照仍然按行记录代次。延迟写回时用 `block.GetEntity(row)` 获取带代次的句柄。

**第一次访问 `block.Ids` 会改变分配时机。** 若省略了编号数组，该属性要先把整个区间展开，之后共享这一行布局的快照可沿用同一个数组。多个线程同时首次读取时，只由一个线程展开，等待范围限于这份行布局。缓存就绪后直接读取。预先读取全部块的 `Ids` 可能用掉刷新阶段省下的全部编号空间。仅取单行编号、句柄、代次或执行 `Int32Kernels.Checksum`、`Int32Wide.Checksum` 都不需要展开。如果上层每次都要取得整份数组，建议把第一次展开的耗时和分配也加到刷新成本中，见[单缺口布局与共享开关的实测](results/GAPS.md)。用 [4,096 行与百万行的对照](results/IMPLICIT_IDS.md)判断是否需要显式保存数组。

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

`Sum` 对每块调用一次函数，包括空块，按 64 位整数回绕求和。默认 `Auto` 按命中数除以 65,536 向下取整，并受块数、可见处理器和默认 8 的上限约束。少于两个分区时串行计算。可显式指定 `Serial` 或 `Parallel`。并行回调必须可重入，不要修改外部共享状态。需要其他归约、浮点累加或特殊顺序时，直接用 `GetBlock(i)` 循环即可。

内置 `Int32Kernels.Checksum` 仅用于三个整数列的示范计算。它在硬件支持时使用 AVX2，尾部和不支持 AVX2 的处理器走标量路径。用户定义的函数需要自己决定如何向量化。

## 6　并发和生命周期

**直接用默认的 `World`、`Build()` 和 `snapshot.Sum(compute)`。** 同一个世界的可变操作按拿到锁的次序执行。不同世界各有自己的锁。查询发布完成后，读者用 `Capture()` 取得一份快照，在整个任务中持有它。读者可以同时遍历不同版本，也可以共用同一个版本。

| 需求 | 该怎样做 |
| --- | --- |
| 读取已发布的数据 | 至少先调用一次 `Refresh()`。之后 `Capture()` 直接取出发布的引用，无需等待世界锁。持有旧引用的读者仍看到旧值 |
| 写入、读取当前值、计数或刷新 | 采用默认的 `WorldConcurrency.Synchronized`。创建和销毁实体、读写当前列、修改构造器、维护缓存及刷新查询都受同一个世界锁保护 |
| 几次操作之间不能插入其他写入或刷新 | 在一次同步 `WriteBatch` 回调中完成。某个调用本身安全，跨调用的条件判断仍可能被打断 |
| 并行求和 | 使用只读块与固定参数。每次 `Snapshot.Sum` 拥有自己的计算状态。回调共用的可变对象仍需自行同步。需要固定顺序或线程时选 `ExecutionMode.Serial` |
| 复用计算对象 | `SnapshotWorkers`、`IncrementalSum` 和 `BlockSumBatch` 每个实例同时只允许一位提交者，禁止重入。用完线程组要释放 |
| 多条查询必须属于同一帧 | 在一批内完成所有写入，再逐条刷新。上层把这些返回值放进同一个不可变对象，在同一批内整体发布。若必须在批外发布，按帧号拒绝过期提交，防止旧帧覆盖新帧。各查询自己的 `Capture()` 仍独立变化 |

### 什么时候读当前组件

假设生命值为 100，两个线程各扣 5。如果分别调用 `TryGet` 和 `Set`，两个线程可能都读到 100，又都写入 95。每一步都有锁，最后仍少扣一次。用下面的方式把读取、扣减和发布放在一起。另一个线程进入同一段代码时，就会从 95 继续扣到 90。

~~~csharp
world.WriteBatch(w =>
{
    if (!w.TryGet(warrior, hp, out var current)) return;
    w.Set(warrior, hp, new Health(current.Current - 5, current.Max));
    combatQuery.Refresh();
});
~~~

`World.TryGet` 返回当前值副本，不推进版本。失效实体、异世界实体或组件缺失时返回 false，值置为默认值。列为 null 或来自其他世界时抛出异常。若本帧所有计算都应以帧初数值为准，用 `before.TryGet(warrior, hp, out var original)`。延迟命令可用 `block.GetEntity(row)` 保存世界、编号和代次，在写入时核实目标。单独的编号可能已由另一个实体占用。

**批内可以主动发布。** `WriteBatch` 只保证其他线程不能插入受这把锁保护的操作。它不会自动刷新或回滚。若第一步写完就调用 `Refresh()`，其他线程立刻可以捕获这个中间版本。后续抛错时，之前的写入和已发布的版本都会保留。只想发布成品时，先检查参数，再写入，最后刷新一次。`World.Version` 和列的独立统计值可能反映批中的进度，不能据此拼出一致快照。

回调可以在同一线程上再次进入世界。请用同步函数，避免传入 `async` 委托，也不要在锁内等待另一条需要进入同一世界的线程。初始化器和组件变换仍须遵守各自的修改限制。确需跨世界操作时，约定一致的加锁顺序。构造查询前准备好列列表和输入数据，调用期间保持不变。不同线程独立构造查询时，各自创建一个 `Selection`，避免两条链式调用交错。

### 谁来决定命令顺序

例如同一帧先加护盾再扣血，与先扣血再加护盾，结果可能不同。锁能避免两次操作破坏彼此的数据，拿锁顺序由调度决定。需要可复现的仿真时，让权威层按帧号和业务序号排好命令，再由一个执行者应用并发布。仿真和表现读同一份快照。排序和跨系统发布留在应用侧。

只有外层已将**全部可变操作**排好序，才考虑显式省去世界锁。直接读当前值、创建查询、维护缓存和刷新也要遵循这条约定。并发读者仍可使用已发布快照。

~~~csharp
var controlled = new World(4096, 1024, true, WorldConcurrency.SingleWriter);
var full = World.CreateDense(4096, 1024, false, WorldConcurrency.SingleWriter);
~~~

`SingleWriter` 模式下 `WriteBatch` 直接同步执行委托，不提供互斥。四核实测的专用四分区配置也可保留默认同步，详见[四核结果](results/FOUR_CPU.md)。

世界容量固定，编号位于 `[0, capacity)`。若外部编号跨度很大，先映射到紧凑编号。组件可保存数值字段和资源索引，字符串与对象留在上层。释放读者引用后，旧块可以由 .NET 回收。保留许多版本会延长它们的寿命。列句柄也会引用所属世界。

### 已知当前槽位时怎样改值

有些规则针对一个位置上的当前单位。例如地板每秒造成一次伤害，系统先取得这一刻站在格子上的单位编号，再立即扣血。如果业务确实使用当前编号，可以用一次 `TryUpdateCurrent` 完成查找、读取和写回。下面的 `7` 是单位在世界中的当前编号。

~~~csharp
bool changed = world.TryUpdateCurrent(7, hp, new Damage(5));

readonly record struct Damage(int Amount) : IComponentUpdate<Health>
{
    public Health Apply(Health value) =>
        new Health(Math.Max(0, value.Current - Amount), value.Max);
}
~~~

`Apply` 接收组件副本并返回新值，不能修改世界。该方法只更新已有组件。编号越界、空闲或该单位没有生命组件时返回 `false`，不调用变换，也不推进世界版本。列为空或属于其他世界会抛出参数异常。更新成功时，即使写回了相同的值也会登记一次写入。已发布快照仍然保持原值。

假设一支箭在第 10 帧锁定编号 7 的战士，到第 20 帧命中时这个编号已经交给了新单位。按编号扣血会伤到新单位。要追踪原来的战士，请保存 `Entity`，用上一节的 `TryGet` 和 `Set` 验证代次。网络回包、异步回调和延迟命令也要区分这两种需求。

默认模式下，查找、变换和更新在同一把世界锁内完成。变换抛出异常时，外层更新不写回。如果变换违反约定，在返回前重入并改变了世界版本，库会抛出 `InvalidOperationException`，保留重入操作已经造成的变更。它不会回滚其他操作。

如果要移除这个位置上当前单位的组件，可用 `world.TryRemoveCurrent(7, hp)`。成功时返回 `true` 并推进一次版本。越界、空位和缺少组件都返回 `false`，版本不变。传入空列或其他世界的列会抛出参数异常。若命令针对最初选中的单位，继续用 `Remove(entity, hp)` 验证代次。

如果新值已经确定，且当前单位可能还没有这个组件，使用 `TrySetCurrent`。例如补给区给当前单位补上完整生命值。

~~~csharp
bool written = world.TrySetCurrent(7, hp, new Health(100, 100));
~~~

只要 7 号槽位有活的实体，调用就会添加或覆盖其生命组件。成功时即使数值相同也会推进一个版本。空位和越界返回 `false`，无效列会抛出参数异常。它和 `Set` 共用写入逻辑，仍保留写时复制和旧快照隔离。省去的工作是取出当前句柄后立即再用同一个句柄验证一次身份。

### 一次把同一种操作应用到多个当前位置

假设 7 号和 12 号都是活着的单位，生命值各为 100。一次技能在 7 号位置命中两次，在 12 号位置命中一次。用前面定义的 `Damage` 把这三次伤害按顺序交给世界。

~~~csharp
int[] targets = [7, 12, 7, -1];
int hits = world.UpdateManyCurrent(hp, targets, new Damage(5));
int removed = world.RemoveManyCurrent(hp, [12, 12]);
ComponentEntry<Health>[] restored = [new(12, new Health(100, 100))];
int written = world.SetManyCurrent(hp, restored);
~~~

第一批更新成功 3 次，跳过越界的 −1。7 号变成 90，12 号变成 95。下一批第一次移除 12 号的生命组件，第二次找不到该组件，所以 `removed` 为 1。最后一次写入把生命补到 100，`written` 为 1。三批共推进五次世界版本。先前已经发布的快照仍显示原来的值，调用者在需要时执行 `Refresh()` 发布新版。

- 每次调用只获取一次世界锁。两批之间可以有其他写者插入。如果业务要求三批连续执行，将它们放到同一次 `WriteBatch`。单写者模式仍由调用者保证串行。
- 调用返回前保持输入内存不变。空批次也检查列。变换以值传递，不要依赖变换结构体内部的计数跨项累加。变换不得等待另一线程获取同一把世界锁。
- 任一变换抛错时，先前成功的项仍然生效，后续项没有执行。需要整批验证身份的命令应持有原来的实体句柄，并在写入前核对代次。

| 写者当前掌握的信息 | 操作 |
| --- | --- |
| 持有原来选中的实体，可能已经跨帧 | 保存 `Entity`，写入前检查 `IsAlive`，用 `Set` 写入 |
| 已知当前槽位，要从旧值计算新值 | `TryUpdateCurrent`，缺失组件时失败 |
| 已知当前槽位和要写的值，可以新增组件 | `TrySetCurrent` |
| 已知当前槽位，要撤销某一组件 | `TryRemoveCurrent` |

[按编号恢复组件的实测](results/GEN_RESTORE.md)分别列出写入耗时和首次完整结果。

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

### 什么时候需要为每个实体保存独立的代数

游戏把 7 号槽位分给一只怪物，怪物死亡后又把 7 号分给一只新怪物。两只怪物的编号相同，旧的延迟伤害却不能落到新怪物身上。为此，`Entity` 同时保存世界身份、编号和代数。每复用一次编号，该编号的代数增加一。

`World.CreateDense` 在一开始就创建全部实体。如果大部分编号一生只用一次，可以让各块先共用一页全为 1 的代数。下面两个槽位都属于第一块。

~~~csharp
var monsters = World.CreateDense(1 << 20, blockSize: 256, pageGenerations: true);
var old = monsters.GetEntity(7);
var nextDoor = monsters.GetEntity(8);
monsters.Destroy(old);
var replacement = monsters.Create(7);
Console.WriteLine(replacement.Generation);  // 2
Console.WriteLine(monsters.IsAlive(old));    // False
Console.WriteLine(monsters.IsAlive(nextDoor)); // True
~~~

重新创建 7 号时，世界给第一块分配独立的一页，只把 7 号从 1 改成 2。8 号仍是第一代。之后再复用本块中的任何编号，都直接在这页内更新。仅销毁实体、修改组件值或移除组件不会为该块分配代数页。末块不足一整页时只复制有效范围。

原来的 `World.CreateDense(capacity, blockSize)` 仍使用连续的 `uint[]`。大量槽位反复复用、频繁执行随机句柄检查，或要避免第一次复用时分配内存，可以优先用连续数组。评估分页时看世界存活期间**累计有多少个块发生过编号复用**。只看这一帧重建了多少个实体，容易低估常驻页数。两种布局在创建时选择，世界存活期间保持不变。

`pageGenerations` 控制写者的存储方式。`QueryOptions.ShareGenerationVectors` 控制查询快照能否共享内容相同的只读代次数组。两个开关相互独立。快照不会直接持有写者后续会修改的页。参见[实体编号复用实验](results/GENERATION_REUSE.md)和[带读写的对照](results/GENPAGES.md)。

### 已按实体编号排好的一整列

如果所有编号都有存活实体，并且每个实体都具备这个组件，可以省去重复的编号。已有的连续数组用 `ImportDense` 拷贝。若数据还需要生成，`InitializeDense` 允许在目标区间直接填值。下面的世界有三个块，最后一个块只有一个实体。

~~~csharp
var world = World.CreateDense(513, blockSize: 256);
var initial = new int[513];
Array.Fill(initial, 100);
var hp = world.ImportDense<int>("生命", initial, pageSize: 256);
var speed = world.InitializeDense<int>("速度", (firstId, values) =>
{
    for (int row = 0; row < values.Length; ++row)
        values[row] = (firstId + row) % 7 + 1;
}, pageSize: 256);
var query = world.Select(hp, speed).Build(new QueryOptions
{
    ShareSourcePages = true,
    ShareGenerationVectors = true,
    Lookup = LookupMode.Adaptive
});

var before = query.Refresh();
var actor = world.GetEntity(8);
world.Set(actor, hp, 65);
var after = query.Refresh();
Console.WriteLine(before.GetBlock(0).Read(hp)[8]); // 100
Console.WriteLine(after.GetBlock(0).Read(hp)[8]);  // 65
~~~

这里第 8 行恰好是编号 8，原因是第一块从 0 开始且每个编号都匹配。筛选后可能存在缺口。业务代码若持有实体句柄，可直接用 `after.TryGet(actor, hp, out int value)`。

- 两个入口都要求全体编号存活。数组长度必须等于世界容量。整列发布只推进一次世界版本。输入可以在复制结束后修改。若实体稀疏或组件有缺口，仍按上面的 `Import` 指定成员。
- 省略 `pageSize` 或设为 0 时，使用一份连续数组。设为正的 2 次幂时，每页分开分配。示例的初始化函数按顺序接到起始编号 0、256、512，目标长度为 256、256、1。目标区间仅在本次调用中使用，未写入的值为默认值。
- 初始化回调不得修改世界。回调失败、改变世界版本或注册其他列时，正在创建的列不会发布，已完成的重入操作会保留。

### 整页共享与写时复制

`ShareSourcePages` 默认关闭。开启后，如果一个块的匹配行覆盖某个投影列的完整一页，快照可以直接持有这页。页尾允许按实际长度裁剪。对于带缺口的块、只覆盖某一页的一部分或横跨多页的块，查询保留原来的复制方式。典型做法是让块宽和页宽相等。

在示例中，第一份快照读取六个整页，`LastRefresh.ColumnsCopied` 为零。写者将编号 8 的生命改成 65 时，先复制生命列的第一页，再修改副本。旧快照仍持有值为 100 的原页。下一次刷新后，速度列和另外两块的生命值都可以继续沿用。写者再改同一页时，只要中间没有重新共享该页，就不必再次分离。频繁发布并且每一页都改动时，复制开销会落到写入阶段。统计实际占用时还需计入仍有读者持有的旧页。

还有一个可以直接沿用原页的情况。移除一个成员时，只要页内还有其他成员，原值的字节可以保留在原槽里。以后恢复完全相同的字节，写者需要补回成员、更新版本和变更记录，但无需写入原数组。对于本来就在页内的成员，写回相同字节也不需要分离。判断依据是实际字节。浮点数的正零和负零需要区分，带填充的结构体可能因填充字节不同而多复制一次。

在写入前后分别读取 `column.CopyOnWriteCount`，两次读数相减就是这段时间该列因写时复制而分离的页数。该计数可单独读取，统计整批开销时应避免其他写入者同时更新。释放页不会回减，首次分配新页也不计数。`AllocatedValueBytes` 只表示当前源列的值槽容量，复制时替换同样长的数组不会让这个数字增加。

`ShareColumns` 控制的是同一查询在增量刷新时沿用上一快照的投影列。它与 `ShareSourcePages` 分别控制两条路径。即使按全量模式刷新，也可以选择整页共享。`ColumnsCopied` 只记录刷新时复制的块内投影列数，不含写者分离的页。

`ShareGenerationVectors` 默认开启。每个查询最多保留一份满块的代次数组作为参照。若另一满块每一行的代次与参照完全一致，两块可共用这份只读数组，各自的绝对编号仍然独立。某个槽位被销毁并重建后，代次不一致的块单独保存代次。旧句柄不会因此指向新对象。选择 `SingleGap` 时，查询还可为仅缺一个内部编号的标准大小块保留一份参照。比较时跳过缺失的实体，逐行检查保留下来的代次。缺口可以在不同位置。只复用代次数组，编号和组件数据仍按各块的实际布局读取。短尾块和其他部分命中的块不参与这种跨块共享。同一块如能沿用上次的行布局，仍可保留原有代次数组。

### 值没有改变时，能否沿用整个快照的块目录

游戏服务器可能每次都下发一批组件值，其中许多与上一帧完全相同。写入时可以按字节判断是否需要分离共享页。刷新时还可以检查所有发生过写入的投影页是否仍然与旧快照引用同一数组。如果都相同，并且相关的成员关系和代次没有变化，写者可以只发布新的快照对象，沿用旧快照的整个块目录。

~~~csharp
var world = World.CreateDense(512, 256);
var hp = world.InitializeDense<int>("hp", (_, page) => page.Fill(100), 256);
var query = world.Select(hp).Build(new QueryOptions
{
    ShareColumns = true,
    ShareSourcePages = true,
    ReuseUnchangedPages = true
});
var before = query.Refresh();
world.Set(world.GetEntity(8), hp, 100);
var after = query.Refresh();
Console.WriteLine(after.Version - before.Version);             // 1
Console.WriteLine(query.LastRefresh.BlocksBuilt);              // 0
Console.WriteLine(query.LastRefresh.BlocksShared);             // 2
Console.WriteLine(ReferenceEquals(before, after));             // False
Console.WriteLine(ReferenceEquals(before.GetBlock(0), after.GetBlock(0))); // True
~~~

`ReuseUnchangedPages` 默认关闭。它要求同时开启 `ShareColumns` 和 `ShareSourcePages`，只作用于增量刷新。假设同一批还把编号 300 的生命改为 90，第二页会换成另一个数组。此时整批走常规增量刷新，不能只检查第一个写入的实体就下结论。成员增删、实体重建和变更投影无法提供完整共享页时也会退出这条路径。

新快照保留本次变更块的记录。绑定固定纯函数的 `IncrementalSum` 发现两份快照共用整个目录时可以直接沿用上次总数，`LastRecomputedBlocks` 为 0。普通全量遍历仍会逐行执行。若更新几乎总会改变值，额外的页检查也会占用时间，可以保持默认配置。

### 选择源列布局

同一世界可以混用下列布局。每次导入都会创建独立列，校验失败不会注册列或改变世界版本。`ImportCompact` 会读取两遍输入，调用期间不得修改传入的 `ReadOnlySpan` 所引用的底层存储。

| 注册或导入 | 值槽的分配方式 |
|---|---|
| `Register<T>(name)`、`Import<T>(name, entries)` | 默认稠密存储，按世界容量分配值数组 |
| `Register<T>(name, pageSize: 64)`、`Import<T>(name, entries, pageSize: 64)` | 页宽须为正的 2 次幂，与查询块宽独立。首次写入一页才分配值槽，尾页裁至剩余容量。适合成员集中在少数区间的列 |
| `RegisterCompact<T>(name)`、`ImportCompact<T>(name, entries)` | 要求常驻位图。每 64 个 ID 共用一个按 ID 排序的紧凑数组。批量导入按实际成员数分配，后续插入按需扩容，增删最多移动 63 个值 |

分页列和紧凑列会预留目录，空列不分配值槽。零值仍算成员。移除或销毁页内或紧凑数组中最后一个成员时，列释放对该数组的引用。`column.AllocatedValueBytes` 只计当前已分配的值槽数乘以组件大小，包括空槽。目录、成员位图或布尔表、版本戳、对象头和快照均另计。

## 8　选择块执行器

第 5 节的 `Snapshot.Sum` 通过 `ExecutionMode` 选择调度方式。第 9 节的 `IncrementalSum.Sum` 和 `BlockSumBatch.Run` 通过参数 `workers` 接收 [IBlockExecutor](src/SparseJoin/BlockExecution.cs)。两者都同步等待本次计算结束。

| 需求 | 选择 |
|---|---|
| 在当前线程串行执行 | 增量求和可省略执行器。批量求和必须传执行器，可用 `new ParallelBlockExecutor(1)` |
| 复用专用线程 | 由调用方持有并释放 `SnapshotWorkers`，可配置空闲等待方式 |
| 使用 .NET 系统线程池 | `new ParallelBlockExecutor(4)` 将并行度限制在 4 以内。按本批工作项数和行数限制并行度，少于两个分区时直接串行，若从线程池线程提交，或当前同步上下文需要自定义等待通知，也在当前线程串行完成。其余情况使用 `Parallel.For` |
| 接入已有调度器 | 实现 `IBlockExecutor.Execute(BlockWork work)`，按下文约定同步完成提交 |

### 已知四个处理器都可用于反复扫描时

先使用默认同步。在调用方固定、实体密集、X 经常改值、Y 和 Z 变化较少时，可以再试下面的组合。这里假设应用已有每个编号对应的三个整型值数组 `xs`、`ys`、`zs`。这段示例展示布局和计算方式。测量程序使用 `InitializeDense` 直接生成数据，并将线程准备与导入重叠，完整时序见[实验入口](experiments/Mutation/Program.cs)。

~~~csharp
using var workers = new SnapshotWorkers(4);
var world = World.CreateDense(xs.Length, 256, pageGenerations: true);
var x = world.ImportDense<int>("X", xs);
var y = world.ImportDense<int>("Y", ys, 256);
var z = world.ImportDense<int>("Z", zs, 256);
var query = world.Select(x, y, z).Build(new QueryOptions
{
    ShareSourcePages = true,
    ReusePreviousLayout = true
});
workers.Prepare(4);
Func<Block, long> compute = block => Int32Wide.Checksum(block, x, y, z);
long result = workers.Sum(query.Refresh(), compute, minRowsPerWorker: 8192);
~~~

后续各帧复用同一线程组和查询。四个计算分区包含提交者。若游戏还要给渲染、物理等任务留出处理器，可先用 `SnapshotWorkers.ForHost(maxWorkers: 4, reservedProcessors: 1)`。它在四个可见 CPU 上最多用三份，等待方式也会换成 `Adaptive`。已有任务调度器时，应计入嵌套调度的总预算。如果每帧只运行一次小查询，先保留默认 `Sum`，避免额外线程的创建、等待和释放。

### 复用专用线程

[SnapshotWorkers](src/SparseJoin/SnapshotWorkers.cs) 也提供直接对整个快照求和的 `Sum` 方法。

**构造参数是上限。** 只传 `new SnapshotWorkers(5)` 时，库记下创建时可见的处理器数，每次提交再根据命中行数和块数确定实际分区。例如四个可见处理器上限五分区，实际只算四份时，提交者最多自旋 500 μs 等待完成。实际算五份时，提交者直接挂起等待。每个后台线程首次空闲时使用 500 μs 上限，此后按它刚完成的那批分区数决定接下来的空闲等待。显式指定 `WorkerWaitMode` 会固定策略。`ForHost()` 仍采用工厂指定的预留量和等待方式。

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

线程上限为 1 到 256，包含调用者。构造时不启动后台线程。分区数取线程上限、块数和命中行数除以正数 `minRowsPerWorker` 的整数商中的最小值。少于两个分区时串行执行。上例的快照很小，不会启动后台线程。并行时按需启动线程，分配连续块区间，后续提交复用已启动的线程。`StartedWorkers` 记录累计启动的后台线程数。在循环外创建线程组，用完后释放。

有两个地方可能等待。后台线程做完一批任务后，会等下一批工作。提交者做完自己的分区后，会等其余分区交回结果。用 `new SnapshotWorkers(8, WorkerWaitMode.Park)` 时，两处都会直接挂起。也可以分别指定。

~~~csharp
using var intermittent = new SnapshotWorkers(
    workers: 8,
    idleMode: WorkerWaitMode.Park,
    idleSpinMicroseconds: 0,
    completionMode: WorkerWaitMode.Timed,
    completionSpinMicroseconds: 50);
~~~

上例适合试验两批之间间隔长、同一批内各分区完成时间接近的情况。提交者先自旋约 50 微秒，工作线程在没有新任务时直接等待。预算只约束主动自旋，实际唤醒时间由调度器决定。选择前应同时测间隔后第一批耗时、连续提交耗时和 CPU 用量。

| 等待方式 | 行为 |
|---|---|
| `Timed` | 先自旋，超时后挂起。默认 500 微秒，第三个构造参数 `spinMicroseconds` 可设为 0 到 1,000,000，0 表示直接挂起 |
| `Park` | 直接进入监视器等待 |
| `Adaptive` | 短暂自旋，即将让出调度时挂起，单核直接挂起 |

同一个线程组一次只接收一次提交，重入、并发提交和计算期间释放都会抛出异常。后台线程不继承提交者的执行上下文，回调应显式接收所需数据，不依赖 `AsyncLocal` 或当前文化设置。回调抛错后，线程组等待其他分区收尾，再把异常交给调用者。调度等待被中断也会先等待这一批完成。若同一次提交还发生了计算异常，`AggregateException` 按等待中断、首个计算异常的顺序保留两者。按行数计算的分区上限只决定分几份，分界落在块之间，各份的实际行数可以不同。

[三列整数示例](src/SparseJoin/Int32Wide.cs)提供 `Int32Wide.Checksum`，优先使用 AVX-512F，否则转交 AVX2 或标量路径。线程组和向量计算可以分别选择。使用其他公式时，把上面的回调换成业务代码即可。

### 持续四核计算的配置示例

日常接入仍从同步世界、默认 `Build()` 和自动 `Sum` 开始。如果每次只改少数位置、随后反复扫描全部命中行，又能长期留出三个后台线程和一个提交者，可以用下面的代码试验[四核报告](results/RELEASE.md)里的 BatchBlock。这个名字是实验分组名。各个开关都是公开接口，可以单独选择。

~~~csharp
using SparseJoin;

using var workers = new SnapshotWorkers(4, WorkerWaitMode.Timed, 500);
workers.Prepare(4);
var world = World.CreateDense(1 << 20, 256, pageGenerations: true);
Column<int> Load(string name, int divisor, int width) =>
    world.InitializeDense<int>(name, (int first, Span<int> values) =>
    {
        for (int i = 0; i < values.Length; i++)
            values[i] = (first + i) % divisor + 1;
    }, width);

var x = Load("X", 251, 0);
var y = Load("Y", 241, 256);
var z = Load("Z", 239, 256);
var query = world.Select(x, y, z).Build(new QueryOptions
{
    IdStorage = IdStorageMode.SingleGap,
    ShareSourcePages = true,
    ReusePreviousLayout = true
});
var before = query.Refresh();
int removed = world.RemoveManyCurrent(z, [512, 33280]);
var after = query.Refresh();
long sum = workers.Sum(after, b => Int32Wide.Checksum(b, x, y, z), 65536);
Console.WriteLine($"{before.Count} → {after.Count}，移除 {removed}，求和 {sum}");
~~~

结果应从 1,048,576 行变成 1,048,574 行。示例按顺序准备线程、导入并更新两个位置，便于检查运行结果。正式试验将准备线程与加载重叠，每步更新 32 个位置。实际项目应跨帧复用线程组，在停止提交后释放。若多个系统会同时提交，不要让它们共用同一个专用线程组。

### 在加载期间启动线程

默认情况下，第一次并行求和会创建后台线程。如果已经知道即将使用的分区数量，可以提前请求启动线程，无需虚构一次计算。下面的 `LoadSnapshot()` 代表应用已有的独立加载工作。

~~~csharp
using var pool = SnapshotWorkers.ForHost(8, 1, WorkerWaitMode.Timed, 500);
Task preparing = Task.Run(() => pool.Prepare(pool.Workers));
Snapshot snapshot;
try
{
    snapshot = LoadSnapshot();
}
finally
{
    await preparing;
}
long sum = pool.Sum(snapshot, totalHealth, minRowsPerWorker: 8192);
~~~

`Prepare(8)` 包含提交者，最多启动七个后台线程。参数在 1 和 `Workers` 之间。已经启动七个线程后再调用 `Prepare(4)`，不会把线程组缩小。后续 `Sum` 仍按照快照、最小分区行数和线程上限决定实际分区。快照很小时仍可串行运行。

准备只请求启动，不读取快照、不调用求和函数，也不保证返回时线程都已经进入等待。调用 `Prepare` 时不能同时使用同一线程组计算、准备或释放。示例在 `finally` 中等待加载任务，是为了在数据加载失败时也能安全地释放线程组。如果应用从来没有足够的并行工作，提前启动只会增加成本。

### 提交者接手还没开始的分区

如果 16 个分区共用 9 个可见的逻辑处理器，有的线程可能在提交者算完自己的区间时还没开始计算。可以让提交者检查剩余区间，把尚未领取的工作接过来。

~~~csharp
using var pool = new SnapshotWorkers(16, WorkerWaitMode.Timed, 32)
{
    AllowCallerAssist = true
};
long beforeCount = pool.AssistedPartitions;
long total = pool.Sum(after, totalHealth, minRowsPerWorker: 8192);
long taken = pool.AssistedPartitions - beforeCount;
~~~

`AllowCallerAssist` 默认关闭，只能在创建时设置。开启后，后台线程和提交者通过原子比较交换争取同一份工作。后台线程已经领取的分区仍由它完成，提交者必须等它返回。提交者接手的是完整区间，不能拆走正在执行的回调。若某一块本身计算量大，或者线程在领取后被暂停，这个开关帮不上忙。

分区数和后台线程的启动规则保持原样。多个分区可以在同一提交线程上先后执行。回调不能要求所有分区同时到达屏障，也不能依赖线程编号来决定计算内容。按变更块做增量计算时，同一个开关也适用。`AssistedPartitions` 在每批收尾时累加成功接手的分区数，包含接手后回调抛异常的情况。该值可跨线程读取，释放后保留。一个分区可能包含很多块，接手次数不能换算成节省的时间。

启用后每个后台任务多一次原子领取，提交者也要多扫描一次。可在相同分区数、等待方式和输入下用[单次读取实验](experiments/WorkerBudget/README.md#提交者接手分区的对照)决定是否开启。

### 让线程上限适应进程可见的处理器数

~~~csharp
using var sharedHost = SnapshotWorkers.ForHost();
~~~

默认最多 16 个分区，按创建时 `Environment.ProcessorCount` 减一计算，最少一个分区，包含提交者。若进程可见 9 个逻辑 CPU，分区上限为 8。可以传入 `maxWorkers`、`reservedProcessors`、`waitMode` 和 `spinMicroseconds`。工厂默认用 Adaptive 等待。预留量只是降低计算上限，不会为其他系统绑定 CPU，也不会随运行时负载调整。

若调用方明确知道作业系统分配的预算，可以继续使用 `new SnapshotWorkers(8, WorkerWaitMode.Park)`。显式选择等待方式时，运行时不会再根据分区数调整等待方式。工作负载短时需要测量实际唤醒成本，参见[线程预算实验](experiments/WorkerBudget/README.md)。

### 编写自己的执行器

[执行器示例](samples/Execution/README.md) 对同一对快照分别使用两种内置执行器和自定义执行器。[ReverseExecutor 源码](samples/Execution/Program.cs) 展示如何在当前线程逆序执行工作项。

- `BlockWork` 仅在本次 `Execute` 调用期间借用。调用结束后不得保留工作项或捕获它的委托，也不得继续调用 `Invoke`。求和器会复用内部数组。
- 成功时必须对 `[0, work.Count)` 中的每个索引恰好调用一次 `work.Invoke(i)`，空块也要执行。索引只在本批内有效，增量求和可能只提交变化块，不能把索引当作快照块号。
- 可以用 `work.RowCount` 和 `work.MinRowsPerWorker` 选择并行度。部分块的行数需要遍历统计，建议只读取一次。行数不足时仍要处理全部工作项。
- 回调失败时不得重试。无论回调抛错、调度失败还是等待被中断，都必须等所有在途回调结束，确保不会再有回调启动，然后向提交者传播异常。

## 9　复用部分和或批量求和

第 2 节的 `IncrementalSum` 保存最近一次成功求和的快照和各块部分和。同一快照或共用同一个块目录的快照直接复用总数，换目录时只重算同一位置上引用改变的块。连续读取同一查询发布的相邻快照时，库从上次总和里减去变化块的旧小计，再加上新小计。例如两块的旧小计是 15 和 20，第二块变为 24，新总和就是 `35 - 20 + 24 = 39`。允许跳过版本或回看旧快照，此时重新比较块引用并汇总小计。不同查询即使版本号相等，也不能直接套用另一查询的变化清单。`totalHp.LastRecomputedBlocks` 显示最近一次成功重算的块数。

回调必须是固定纯函数。可以捕获固定列句柄，不要读取变化中的倍率、时间或其他外部状态，也不要依靠回调产生副作用。默认串行，调用 `totalHp.Sum(after, workers, minRowsPerWorker: 8192)` 时，内置执行器按变化块的总行数限制并行度。失败保留上次成功结果。`totalHp.Clear()` 释放快照引用和工作数组，下次全部重算。

如果要在同一份快照上计算多个独立总数，可以沿用第 8 节的线程组和函数，一次提交。

~~~csharp
var batch = new BlockSumBatch(totalHealth, block => block.Count);
long[] results = new long[2];
batch.Run(after, results, workers, minRowsPerWorker: 8192);
// results[0] 是总生命值，results[1] 是人数。
~~~

批次至少包含一个函数，结果区长度至少等于函数数目。每块按注册顺序执行各函数，块间顺序不保证。每次都重新计算，成功后按注册顺序写入结果区，每个函数对应一项，多余位置保持不变。失败不写结果，也不回滚回调副作用。

两种求和都按 64 位整数回绕。每个求和器实例只允许单一提交者，禁止并发调用和重入。回调必须支持空块，执行器可能并行调度时还须支持并发调用。执行器的生命周期由调用方管理。
