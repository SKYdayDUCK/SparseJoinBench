using System.Globalization;
using SparseJoin;
using static System.Diagnostics.Stopwatch;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args.Length != 2 || args[0] is not ("8" or "16") ||
    args[1] is not ("lazy" or "prepare" or "overlap" or "preread" or "serial") ||
    (args[1] == "serial" && args[0] != "8"))
{
    Console.Error.WriteLine("用法：FirstRead <8|16> <lazy|prepare|overlap|preread|serial>，serial 仅允许 8。");
    return 2;
}

int limit = int.Parse(args[0]);
string mode = args[1];
int minimum = mode == "serial" ? int.MaxValue : 8192;
long start = GetTimestamp();
using var pool = new SnapshotWorkers(limit, WorkerWaitMode.Timed, 500);
Task<long>? preparation = mode == "overlap" ? Task.Run(Prepare) : null;
World world;
Column<int> x, y, z;
Query query;
Snapshot snapshot;
long importTicks, prepareTicks = 0;
try
{
    long before = GetTimestamp();
    world = World.CreateDense(1 << 20, 256);
    (x, y, z) = Import(world);
    query = world.Select(x, y, z).Build(new QueryOptions { ReusePreviousLayout = true });
    snapshot = query.Refresh();
    importTicks = GetTimestamp() - before;
}
finally
{
    // 即使导入失败，也须等后台准备结束后才能释放线程组。
    if (preparation != null) prepareTicks = preparation.GetAwaiter().GetResult();
}

Func<Block, long> compute = block => Int32Wide.Checksum(block, x, y, z);
long preSum = 0;
if (mode == "prepare") prepareTicks = Prepare();
else if (mode == "preread")
{
    long before = GetTimestamp();
    preSum = Read(1);
    prepareTicks = GetTimestamp() - before;
}

int startedBefore = pool.StartedWorkers;
long ready = GetTimestamp();
for (int i = 0; i < 32; i++)
    if (!world.TryUpdateCurrent(512 + i, x, new Increment()))
        throw new InvalidOperationException("目标行缺失。");
long written = GetTimestamp();
snapshot = query.Refresh();
long refreshed = GetTimestamp();
long sum1 = Read(1);
long first = GetTimestamp();
long sum8 = Read(8);
long ninth = GetTimestamp();
long sum64 = Read(64);
long end = GetTimestamp();
int startedAfter = pool.StartedWorkers;

Console.WriteLine($"{mode},{limit},{Environment.ProcessorCount},{startedBefore},{startedAfter},{Frequency}," +
    $"{importTicks},{prepareTicks},{ready - start},{written - ready},{refreshed - written}," +
    $"{first - refreshed},{ninth - first},{end - ninth},{first - start},{end - start}," +
    $"{snapshot.Count},{preSum},{sum1},{sum8},{sum64}");
return 0;

long Prepare()
{
    long before = GetTimestamp();
    pool.Prepare(limit);
    return GetTimestamp() - before;
}

long Read(int count)
{
    long sum = 0;
    for (int i = 0; i < count; i++)
        sum = unchecked(sum + pool.Sum(snapshot, compute, minimum));
    return sum;
}

static (Column<int>, Column<int>, Column<int>) Import(World world)
{
    var entries = new ComponentEntry<int>[world.Capacity];
    Column<int> Load(string name, int divisor)
    {
        for (int id = 0; id < entries.Length; id++) entries[id] = new(id, id % divisor + 1);
        return world.Import<int>(name, entries);
    }
    return (Load("X", 251), Load("Y", 241), Load("Z", 239));
}

readonly struct Increment : IComponentUpdate<int>
{
    public int Apply(int current) => current + 1;
}
