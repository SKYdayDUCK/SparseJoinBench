using System.Diagnostics;
using System.Globalization;
using SparseJoin;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
int blockSize = 1024;
if (args.Length is not (2 or 3) || !ScaleBench.TryIterations(args[1], out int iterations) ||
    (args.Length == 3 && !int.TryParse(args[2], NumberStyles.None, CultureInfo.InvariantCulture, out blockSize)) ||
    blockSize is not (1024 or 8192 or 65536))
{
    Console.Error.WriteLine("用法：Bridge <file.bin> <iterations:1..4096> [1024|8192|65536]");
    return 2;
}

var (universe, x, y, z) = ScaleBench.Read(args[0]);
long start = Stopwatch.GetTimestamp();
var world = new World(universe, blockSize);
var a = world.Register<int>("X");
var b = world.Register<int>("Y");
var c = world.Register<int>("Z");
var entities = new Entity[universe];
for (int id = 0; id < universe; id++) entities[id] = world.Create(id);
foreach (var entry in x) world.Set(entities[entry.Id], a, entry.Value);
foreach (var entry in y) world.Set(entities[entry.Id], b, entry.Value);
foreach (var entry in z) world.Set(entities[entry.Id], c, entry.Value);
var snapshot = world.Select(a, b, c).Build().Refresh();
long build = Stopwatch.GetTimestamp() - start;

Func<Block, long> compute = block => Int32Kernels.Checksum(block, a, b, c);
string engine = blockSize == 1024 ? "SparseJoin" : $"SparseJoin_{blockSize}";
ScaleBench.Measure(engine, build, snapshot.Count, iterations, () => snapshot.Sum(compute, ExecutionMode.Auto));
return 0;
