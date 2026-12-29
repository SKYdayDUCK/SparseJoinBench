global using Entry = SparseJoin.ComponentEntry<int>;
using System.Diagnostics;
using System.Globalization;
using SparseJoin;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args.Length != 4 || !Path.IsPathFullyQualified(args[0]) ||
    !ScaleBench.TryIterations(args[1], out int iterations) ||
    !int.TryParse(args[2], NumberStyles.None, CultureInfo.InvariantCulture, out int limit) ||
    limit is not (1 or 4 or 8 or 9 or 16) ||
    args[3] is not ("Timed500" or "Park" or "Adaptive" or "ForHost") ||
    (args[3] == "ForHost" && limit != 16))
{
    Console.Error.WriteLine("用法：WorkerBudget <绝对路径> <迭代次数> <1|4|8|9|16> <Timed500|Park|Adaptive|ForHost>");
    return 2;
}

var (universe, x, y, z) = ScaleBench.Read(args[0]);
long start = Stopwatch.GetTimestamp();
var world = World.CreateDense(universe, 65536);
var a = world.Import<int>("X", x);
var b = world.Import<int>("Y", y);
var c = world.Import<int>("Z", z);
var snapshot = world.Select(a, b, c).Build().Refresh();
using var pool = args[3] switch
{
    "ForHost" => SnapshotWorkers.ForHost(),
    "Park" => new SnapshotWorkers(limit, WorkerWaitMode.Park),
    "Adaptive" => new SnapshotWorkers(limit, WorkerWaitMode.Adaptive),
    _ => new SnapshotWorkers(limit, WorkerWaitMode.Timed, 500)
};
long build = Stopwatch.GetTimestamp() - start;
Func<Block, long> compute = block => Int32Wide.Checksum(block, a, b, c);
ScaleBench.Measure("Fast_bulk", build, snapshot.Count, iterations, () => pool.Sum(snapshot, compute, 8192));

// 每个进程的线程组只处理同一份快照，已启动的后台线程加提交线程即实际分区数。
Console.WriteLine($"budget,{Environment.Version},{Environment.ProcessorCount},{pool.Workers},{pool.StartedWorkers},{snapshot.BlockCount}");
return 0;
