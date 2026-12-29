global using Entry = SparseJoin.ComponentEntry<int>;
using System.Diagnostics;
using System.Globalization;
using SparseJoin;

if (args.Length != 3 || args[0] is not ("main" or "read" or "import" or "snapshot" or "full"))
    return 2;
if (args[0] == "main")
{
    Console.WriteLine("main,0");
    return 0;
}

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (!ScaleBench.TryIterations(args[2], out int iterations)) return 2;
var (universe, x, y, z) = ScaleBench.Read(args[1]);
if (args[0] == "read")
{
    Console.WriteLine($"read,{universe}");
    return 0;
}

long start = Stopwatch.GetTimestamp();
var world = World.CreateDense(universe, 65536);
var a = world.Import<int>("X", x);
var b = world.Import<int>("Y", y);
var c = world.Import<int>("Z", z);
if (args[0] == "import")
{
    Console.WriteLine($"import,{world.Capacity}");
    return 0;
}

var snapshot = world.Select(a, b, c).Build().Refresh();
if (args[0] == "snapshot")
{
    Console.WriteLine($"snapshot,{snapshot.Count}");
    return 0;
}

using var pool = new SnapshotWorkers(16);
long build = Stopwatch.GetTimestamp() - start;
Func<Block, long> compute = block => Int32Wide.Checksum(block, a, b, c);
ScaleBench.Measure("Fast_bulk", build, snapshot.Count, iterations, () => pool.Sum(snapshot, compute, 8192));
return 0;
