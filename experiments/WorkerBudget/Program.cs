global using Entry = SparseJoin.ComponentEntry<int>;
using System.Diagnostics;
using System.Globalization;
using SparseJoin;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
bool trace = args.Length == 5;
if (args.Length is not (4 or 5) || !Path.IsPathFullyQualified(args[0]) ||
    !ScaleBench.TryIterations(args[1], out int iterations) ||
    !int.TryParse(args[2], NumberStyles.None, CultureInfo.InvariantCulture, out int limit) ||
    (trace
        ? args[1] != "1" || args[2] is not ("8" or "16") ||
          args[3] is not ("Timed500" or "Timed32" or "Adaptive" or "Park") ||
          args[4] is not ("fixed" or "assist")
        : limit is not (1 or 4 or 8 or 9 or 16) ||
          args[3] is not ("Timed500" or "Park" or "Adaptive" or "ForHost") ||
          (args[3] == "ForHost" && limit != 16)))
{
    Console.Error.WriteLine(trace
        ? "用法：WorkerBudget <绝对路径> 1 <8|16> <Timed500|Timed32|Adaptive|Park> <fixed|assist>"
        : "用法：WorkerBudget <绝对路径> <迭代次数> <1|4|8|9|16> <Timed500|Park|Adaptive|ForHost>");
    return 2;
}

int universe;
Entry[] x, y, z;
try { (universe, x, y, z) = ScaleBench.Read(args[0]); }
catch (Exception error) when (trace && error is IOException or InvalidDataException or UnauthorizedAccessException)
{
    Console.Error.WriteLine($"{error.GetType().Name}：{error.Message}");
    return 2;
}
if (trace && universe == 0)
{
    Console.Error.WriteLine("InvalidDataException：输入的实体容量必须大于零。");
    return 2;
}
long start = Stopwatch.GetTimestamp();
var world = World.CreateDense(universe, 65536);
var a = world.Import<int>("X", x);
var b = world.Import<int>("Y", y);
var c = world.Import<int>("Z", z);
var snapshot = world.Select(a, b, c).Build().Refresh();
var mode = args[3] switch
{
    "Park" => WorkerWaitMode.Park,
    "Adaptive" => WorkerWaitMode.Adaptive,
    _ => WorkerWaitMode.Timed
};
int spin = args[3] == "Timed32" ? 32 : 500;
using var pool = args[3] == "ForHost" ? SnapshotWorkers.ForHost()
    : new SnapshotWorkers(limit, mode, spin) { AllowCallerAssist = trace && args[4] == "assist" };
long build = Stopwatch.GetTimestamp() - start;
Func<Block, long> compute = block => Int32Wide.Checksum(block, a, b, c);
if (trace)
{
    var ticks = new long[512];
    var checksums = new long[ticks.Length];
    using var process = Process.GetCurrentProcess();
    _ = process.TotalProcessorTime;
    for (int i = 0; i < 16; i++) pool.Sum(snapshot, compute, 8192);

    long assistedBefore = pool.AssistedPartitions;
    // 两端刷新进程数据。末次刷新的开销计入 CPU 差值，不进入单次读取计时。
    process.Refresh();
    long cpuBefore = process.TotalProcessorTime.Ticks;
    for (int i = 0; i < ticks.Length; i++)
    {
        long before = Stopwatch.GetTimestamp();
        long sum = pool.Sum(snapshot, compute, 8192);
        ticks[i] = Stopwatch.GetTimestamp() - before;
        checksums[i] = sum;
    }
    process.Refresh();
    long cpuTicks = process.TotalProcessorTime.Ticks - cpuBefore;
    long assisted = pool.AssistedPartitions - assistedBefore;
    long buildNs = (long)Math.Round(build * 1e9 / Stopwatch.Frequency);
    Console.WriteLine($"trace,{Environment.Version},{Environment.ProcessorCount},{pool.Workers},{pool.StartedWorkers},{snapshot.BlockCount},{buildNs},{snapshot.Count},{cpuTicks},{assisted},{Stopwatch.Frequency}");
    for (int i = 0; i < ticks.Length; i++)
        Console.WriteLine($"{i},{ticks[i]},{checksums[i]}");
    return 0;
}

ScaleBench.Measure("Fast_bulk", build, snapshot.Count, iterations, () => pool.Sum(snapshot, compute, 8192));

// 每个进程的线程组只处理同一份快照，已启动的后台线程加提交线程即实际分区数。
Console.WriteLine($"budget,{Environment.Version},{Environment.ProcessorCount},{pool.Workers},{pool.StartedWorkers},{snapshot.BlockCount}");
return 0;
