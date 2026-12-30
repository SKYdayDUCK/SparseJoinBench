using System.Globalization;
using SparseJoin;
using static System.Diagnostics.Stopwatch;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
int blockSize = 4096, workerCount = 16;
bool cold = args.Length >= 7;
bool extended = args.Length >= 6;
string? profile = args.Length >= 8 ? args[7] : null;
bool trace = args.Length == 9;
bool kernel = trace && args[8] == "kernel" && profile is "setcurrent" or "runids";
bool scheduling = trace && args[8] == "schedule" && profile == "genpages" &&
    ((args[4] is "4" or "6" or "8" or "16" && args[5] == "timed") ||
     (args[4] == "16" && args[5] is "park" or "adaptive" or "short" or "split"));
if (args.Length is < 1 or 5 or > 9 || args[0] is not ("full" or "delta") ||
    (trace && args[8] != "trace" && !scheduling && !kernel) ||
    (profile != null && (args[1] != "256" || (!scheduling && (args[4] is not ("8" or "16") || args[5] != "timed")) ||
        profile is not ("entries" or "span" or "direct" or "paged" or "share" or "vectors" or
            "remove" or "range" or "overlap" or "densex" or "genpages" or "setcurrent" or "rangeids" or
            "runids" or "nocow" or "novector" or "directremove"))) ||
    (cold && (args[2] != "update" || args[6] != "cold")) ||
    (args.Length >= 3 && args[2] != "live" && !(extended && args[2] == "update")) ||
    (args.Length >= 4 && args[3] != "reuse") ||
    (extended && (args[0] != "full" ||
        !int.TryParse(args[4], NumberStyles.None, CultureInfo.InvariantCulture, out workerCount) ||
        workerCount is < 1 or > 256 || (!scheduling && args[5] is not ("timed" or "park" or "adaptive")))) ||
    (args.Length >= 2 && !int.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out blockSize)) ||
    blockSize is not (128 or 256 or 512 or 1024 or 2048 or 4096))
    throw new ArgumentException("用法：Mutation <full|delta> [128|256|512|1024|2048|4096 [live [reuse]]] 或 Mutation full <width> <live|update> reuse <1..256> <timed|park|adaptive> [cold 仅限 update] 或 Mutation full 256 update reuse <8|16> timed cold <profile> [trace|kernel 仅限 setcurrent、runids] 或 Mutation full 256 update reuse <4|6|8|16 timed 或 16 park|adaptive|short|split> cold genpages schedule");
bool live = args.Length >= 3 && args[2] == "live";
bool update = extended && args[2] == "update";
string wait = extended ? args[5] : "timed";
var waitMode = wait switch
{
    "park" => WorkerWaitMode.Park,
    "adaptive" => WorkerWaitMode.Adaptive,
    _ => WorkerWaitMode.Timed
};
string engine = args[0] == "full" ? "Full" : "Delta";

const int size = 1 << 20;
bool setCurrent = profile is "setcurrent" or "rangeids" or "runids";
bool pageGenerations = profile == "genpages" || setCurrent;
bool overlap = pageGenerations || profile is "overlap" or "densex";
bool range = overlap || profile is "range" or "nocow" or "novector";
bool removeCurrent = range || profile is "remove" or "directremove";
long allocatedBefore = trace ? GC.GetAllocatedBytesForCurrentThread() : 0;
long origin = GetTimestamp();
using var workers = wait == "split"
    ? new SnapshotWorkers(workerCount, WorkerWaitMode.Timed, 32, WorkerWaitMode.Timed, 500)
    : new SnapshotWorkers(workerCount, waitMode, wait == "short" ? 32 : 500);
Task? preparation = overlap ? Task.Run(() => workers.Prepare(workerCount)) : null;
World world;
Column<int> x, y, z;
Query query;
Snapshot snapshot;
long importing = GetTimestamp();
long imported, built;
try
{
    world = pageGenerations
        ? World.CreateDense(size, blockSize, pageGenerations: true)
        : World.CreateDense(size, blockSize);
    (x, y, z) = Import(world, profile);
    imported = GetTimestamp();
    var selection = world.Select(x, y, z);
    query = args.Length >= 4 ? selection.Build(new QueryOptions
    {
        ReusePreviousLayout = true,
        IdStorage = profile switch
        {
            "rangeids" => IdStorageMode.FullBlocks,
            "runids" => IdStorageMode.Contiguous,
            _ => IdStorageMode.Explicit
        },
        ShareSourcePages = profile is "share" or "vectors" or "remove" || (range && profile != "nocow"),
        ShareGenerationVectors = profile is "vectors" or "remove" || (range && profile != "novector"),
        Lookup = range ? LookupMode.Adaptive : LookupMode.Rank
    }) : selection.Build();
    snapshot = query.Refresh();
    built = GetTimestamp();
}
finally
{
    // 初始刷新失败时也必须先结束 Prepare，才能释放线程组。
    preparation?.GetAwaiter().GetResult();
}
int copied = query.LastRefresh.ColumnsCopied;
Func<Block, long> compute = block => Int32Wide.Checksum(block, x, y, z);
var delta = engine == "Delta" ? new IncrementalSum(compute) : null;
long Read() => delta == null ? workers.Sum(snapshot, compute, 8192) : delta.Sum(snapshot, workers, 8192);
if (!cold) Read();

int[] batches = [1, 8, 64];
var samples = new (long Write, long Refresh, long Read, int Hits, long Checksum)[16, batches.Length];
int started = workers.StartedWorkers;
long allocated = trace ? GC.GetAllocatedBytesForCurrentThread() - allocatedBefore : 0;
long ready = GetTimestamp(), first = 0;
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
    else if (phase == 2 && removeCurrent)
    {
        for (int i = 0; i < 32; i++)
            if (!world.TryRemoveCurrent(512 + 32768 * i, z))
                throw new InvalidOperationException("待删除的 Z 缺失。");
    }
    else if (phase == 3 && setCurrent)
    {
        for (int i = 0; i < 32; i++)
        {
            int id = 512 + 32768 * i;
            if (!world.TrySetCurrent(id, z, id % 239 + 1))
                throw new InvalidOperationException("待恢复 Z 的实体缺失。");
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
        long end = GetTimestamp();
        if (step == 0 && batch == 0) first = end;
        samples[step, batch] = (written - start, refreshed - written, end - before, hits, checksum);
    }
}

static long Ns(long ticks) => (long)Math.Round(ticks * 1e9 / Frequency);
if (scheduling) profile = $"genpages-{workerCount}-{wait}";
if (trace)
{
    string tag = kernel ? (System.Runtime.Intrinsics.X86.Avx512F.IsSupported ? "Trace512" : "TraceFallback") : "Trace";
    Console.WriteLine($"{tag},{profile},{workerCount},{Environment.ProcessorCount},{Ns(imported - importing)},{Ns(built - imported)},{Ns(ready - origin)},{Ns(first - origin)},{allocated},{copied},{started}");
}
for (int step = 0; step < 16; step++)
for (int batch = 0; batch < batches.Length; batch++)
{
    var row = samples[step, batch];
    Console.WriteLine($"{engine},{step},{batches[batch]},{Ns(row.Write)},{Ns(row.Refresh)},{Ns(row.Read)},{row.Hits},{row.Checksum}");
}

static (Column<int>, Column<int>, Column<int>) Import(World world, string? profile)
{
    var entries = profile is null or "entries" ? new ComponentEntry<int>[world.Capacity] : null;
    var values = profile == "span" ? new int[world.Capacity] : null;
    int pageSize = profile is "direct" or "directremove" ? 0 : 256;
    Column<int> Load(string name, int divisor)
    {
        if (entries != null)
        {
            for (int id = 0; id < entries.Length; id++) entries[id] = new(id, id % divisor + 1);
            return world.Import<int>(name, entries);
        }
        if (values != null)
        {
            for (int id = 0; id < values.Length; id++) values[id] = id % divisor + 1;
            return world.ImportDense<int>(name, values);
        }
        return world.InitializeDense<int>(name, (int firstId, Span<int> destination) =>
        {
            for (int i = 0; i < destination.Length; i++) destination[i] = (firstId + i) % divisor + 1;
        }, (profile is "densex" or "genpages" or "setcurrent" or "rangeids" or "runids") && name == "X" ? 0 : pageSize);
    }
    return (Load("X", 251), Load("Y", 241), Load("Z", 239));
}

readonly struct Increment : IComponentUpdate<int>
{
    public int Apply(int current) => current + 1;
}
