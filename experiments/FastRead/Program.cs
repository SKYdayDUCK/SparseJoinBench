global using Entry = SparseJoin.ComponentEntry<int>;
using System.Diagnostics;
using System.Globalization;
using SparseJoin;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
int workers = 16, minRows = 8192;
if (args.Length is < 3 or > 5 || !ScaleBench.TryIterations(args[1], out int iterations) ||
    args[2] is not ("base" or "wide" or "pool" or "both" or "bulk" or "single") ||
    (args.Length >= 4 && !int.TryParse(args[3], NumberStyles.None, CultureInfo.InvariantCulture, out workers)) ||
    (args.Length == 5 && !int.TryParse(args[4], NumberStyles.None, CultureInfo.InvariantCulture, out minRows)) ||
    workers is < 1 or > 256 || minRows < 1)
{
    Console.Error.WriteLine("用法：FastRead <file.bin> <iterations:1..4096> <base|wide|pool|both|bulk|single> [workers:1..256] [minRowsPerWorker]");
    return 2;
}

string mode = args[2];
var (universe, x, y, z) = ScaleBench.Read(args[0]);
long start = Stopwatch.GetTimestamp();
World world;
Column<int> a, b, c;
if (mode is "bulk" or "single")
{
    world = World.CreateDense(universe, 65536);
    a = world.Import<int>("X", x);
    b = world.Import<int>("Y", y);
    c = world.Import<int>("Z", z);
}
else
{
    world = new World(universe, 65536);
    a = world.Register<int>("X");
    b = world.Register<int>("Y");
    c = world.Register<int>("Z");
    var entities = new Entity[universe];
    for (int id = 0; id < universe; id++) entities[id] = world.Create(id);
    foreach (var entry in x) world.Set(entities[entry.Id], a, entry.Value);
    foreach (var entry in y) world.Set(entities[entry.Id], b, entry.Value);
    foreach (var entry in z) world.Set(entities[entry.Id], c, entry.Value);
}
var snapshot = world.Select(a, b, c).Build().Refresh();
if (mode == "single")
{
    if (snapshot.BlockCount != 1)
    {
        Console.Error.WriteLine($"single 模式要求快照恰好有一个块，实际有 {snapshot.BlockCount} 个块。");
        return 2;
    }
    var block = snapshot.GetBlock(0);
    long singleBuild = Stopwatch.GetTimestamp() - start;
    ScaleBench.Measure("Fast_single", singleBuild, snapshot.Count, iterations,
        () => Int32Wide.Checksum(block, a, b, c));
    return 0;
}
using var pool = mode is "pool" or "both" or "bulk" ? new SnapshotWorkers(workers) : null;
long build = Stopwatch.GetTimestamp() - start;

// bulk 与 both 只在导入方式上不同，批内每次都遍历完整快照。
Func<Block, long> compute = mode is "wide" or "both" or "bulk"
    ? block => Int32Wide.Checksum(block, a, b, c)
    : block => Int32Kernels.Checksum(block, a, b, c);
Func<long> query = pool is null
    ? () => snapshot.Sum(compute, ExecutionMode.Auto, workers, minRows)
    : () => pool.Sum(snapshot, compute, minRows);
ScaleBench.Measure($"Fast_{mode}", build, snapshot.Count, iterations, query);
return 0;
