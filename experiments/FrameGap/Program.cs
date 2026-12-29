global using Entry = SparseJoin.ComponentEntry<int>;
using System.Diagnostics;
using System.Globalization;
using SparseJoin;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args.Length != 2 || args[1] is not ("auto" or "pool"))
{
    Console.Error.WriteLine("用法：FrameGap <file.bin> <auto|pool>");
    return 2;
}

var (universe, x, y, z) = ScaleBench.Read(args[0]);
var world = World.CreateDense(universe, 65536);
var a = world.Import<int>("X", x);
var b = world.Import<int>("Y", y);
var c = world.Import<int>("Z", z);
var snapshot = world.Select(a, b, c).Build().Refresh();
using var pool = args[1] == "pool" ? new SnapshotWorkers(16) : null;
Func<Block, long> compute = block => Int32Wide.Checksum(block, a, b, c);
Func<long> query = pool is null
    ? () => snapshot.Sum(compute, ExecutionMode.Auto, 16, 8192)
    : () => pool.Sum(snapshot, compute, 8192);

var samples = new (long Gap, long First, long Second, long Sum1, long Sum2)[15];
for (int round = -3; round < samples.Length; round++)
{
    long idle = Stopwatch.GetTimestamp();
    Thread.Sleep(16);
    // 同一个时间戳既是第一次结束，也是第二次开始。
    long start = Stopwatch.GetTimestamp();
    long first = query();
    long middle = Stopwatch.GetTimestamp();
    long second = query();
    long end = Stopwatch.GetTimestamp();
    if (round >= 0)
        samples[round] = (start - idle, middle - start, end - middle, first, second);
}

static long Ns(long ticks) => (long)Math.Round(ticks * 1e9 / Stopwatch.Frequency);
for (int i = 0; i < samples.Length; i++)
{
    var s = samples[i];
    Console.WriteLine($"{i},{Ns(s.Gap)},{snapshot.Count},{Ns(s.First)},{Ns(s.Second)},{s.Sum1},{s.Sum2}");
}
return 0;
