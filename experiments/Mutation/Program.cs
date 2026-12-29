using System.Globalization;
using SparseJoin;
using static System.Diagnostics.Stopwatch;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
int blockSize = 4096, workerCount = 16;
bool cold = args.Length == 7;
bool extended = args.Length == 6 || cold;
if (args.Length is not (1 or 2 or 3 or 4 or 6 or 7) || args[0] is not ("full" or "delta") ||
    (cold && (args[2] != "update" || args[6] != "cold")) ||
    (args.Length >= 3 && args[2] != "live" && !(extended && args[2] == "update")) ||
    (args.Length >= 4 && args[3] != "reuse") ||
    (extended && (args[0] != "full" ||
        !int.TryParse(args[4], NumberStyles.None, CultureInfo.InvariantCulture, out workerCount) ||
        workerCount is < 1 or > 256 || args[5] is not ("timed" or "park" or "adaptive"))) ||
    (args.Length >= 2 && !int.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out blockSize)) ||
    blockSize is not (128 or 256 or 512 or 1024 or 2048 or 4096))
    throw new ArgumentException("用法：Mutation <full|delta> [128|256|512|1024|2048|4096 [live [reuse]]] 或 Mutation full <width> <live|update> reuse <1..256> <timed|park|adaptive> [cold 仅限 update]");
bool live = args.Length >= 3 && args[2] == "live";
bool update = extended && args[2] == "update";
var waitMode = (extended ? args[5] : "timed") switch
{
    "park" => WorkerWaitMode.Park,
    "adaptive" => WorkerWaitMode.Adaptive,
    _ => WorkerWaitMode.Timed
};
string engine = args[0] == "full" ? "Full" : "Delta";

const int size = 1 << 20;
var world = World.CreateDense(size, blockSize);
var (x, y, z) = Import(world);
var selection = world.Select(x, y, z);
var query = args.Length >= 4 ? selection.Build(new QueryOptions { ReusePreviousLayout = true }) : selection.Build();
var snapshot = query.Refresh();
Func<Block, long> compute = block => Int32Wide.Checksum(block, x, y, z);
using var workers = new SnapshotWorkers(workerCount, waitMode, 500);
var delta = engine == "Delta" ? new IncrementalSum(compute) : null;
long Read() => delta == null ? workers.Sum(snapshot, compute, 8192) : delta.Sum(snapshot, workers, 8192);
if (!cold) Read();

int[] batches = [1, 8, 64];
var samples = new (long Write, long Refresh, long Read, int Hits, long Checksum)[16, batches.Length];
for (int step = 0; step < 16; step++)
{
    int phase = step % 4;
    long start = GetTimestamp();
    // 每步内编号不重复，当前值与上一步快照值相同。按批选择，避免逐行切换读取方式。
    if (phase < 2)
    {
        int stride = phase == 0 ? 1 : 32768;
        if (update)
        {
            for (int i = 0; i < 32; i++)
                if (!world.TryUpdateCurrent(512 + stride * i, x, new Increment()))
                    throw new InvalidOperationException("目标行缺失。");
        }
        else if (live)
        {
            for (int i = 0; i < 32; i++)
            {
                var entity = world.GetEntity(512 + stride * i);
                if (!world.TryGet(entity, x, out int previous)) throw new InvalidOperationException("目标行缺失。");
                world.Set(entity, x, previous + 1);
            }
        }
        else
        {
            for (int i = 0; i < 32; i++)
            {
                var entity = world.GetEntity(512 + stride * i);
                if (!snapshot.TryGet(entity, x, out int previous)) throw new InvalidOperationException("目标行缺失。");
                world.Set(entity, x, previous + 1);
            }
        }
    }
    else
    {
        for (int i = 0; i < 32; i++)
        {
            int id = 512 + 32768 * i;
            var entity = world.GetEntity(id);
            if (phase == 2)
            {
                if (!world.Remove(entity, z)) throw new InvalidOperationException("待删除的 Z 缺失。");
            }
            else world.Set(entity, z, id % 239 + 1);
        }
    }
    long written = GetTimestamp();
    snapshot = query.Refresh();
    long refreshed = GetTimestamp();
    int hits = snapshot.Count;

    // 同一快照连续执行三批，不清理增量结果，也不在批间写控制台。
    for (int batch = 0; batch < batches.Length; batch++)
    {
        int k = batches[batch];
        long checksum = 0;
        long before = GetTimestamp();
        for (int i = 0; i < k; i++) checksum = unchecked(checksum + Read());
        long elapsed = GetTimestamp() - before;
        samples[step, batch] = (written - start, refreshed - written, elapsed, hits, checksum);
    }
}

static long Ns(long ticks) => (long)Math.Round(ticks * 1e9 / Frequency);
for (int step = 0; step < 16; step++)
for (int batch = 0; batch < batches.Length; batch++)
{
    var row = samples[step, batch];
    Console.WriteLine($"{engine},{step},{batches[batch]},{Ns(row.Write)},{Ns(row.Refresh)},{Ns(row.Read)},{row.Hits},{row.Checksum}");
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
