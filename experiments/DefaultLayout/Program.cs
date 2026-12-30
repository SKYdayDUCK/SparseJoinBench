using SparseJoin;
using static System.Diagnostics.Stopwatch;

if (args.Length != 3 || args[0] is not ("default" or "legacy") ||
    args[1] is not ("4096" or "1048576") || args[2] is not ("full" or "edges" or "alternating" or "sparse"))
    throw new ArgumentException("DefaultLayout <default|legacy> <4096|1048576> <full|edges|alternating|sparse>");
int cpus = Environment.ProcessorCount;
if (cpus != 4) throw new InvalidOperationException($"需要 4 个可见逻辑处理器，当前为 {cpus}。");
string mode = args[0], shape = args[2];
Run(1024);
Console.WriteLine(Run(int.Parse(args[1])));

string Run(int size)
{
    var world = World.CreateDense(size);
    Column<int> Initialize(string name, int modulus) => world.InitializeDense<int>(name, (first, values) =>
    {
        for (int i = 0; i < values.Length; i++) values[i] = (first + i) % modulus + 1;
    });
    var x = Initialize("X", 251);
    var y = Initialize("Y", 241);
    var z = Initialize("Z", 239);
    int expectedHits = 0;
    long expectedChecksum = 0, expectedIds = 0;
    for (int id = 0; id < size; id++)
    {
        bool keep = shape switch
        {
            "edges" => id % 1024 != 0,
            "alternating" => id % 2 == 1,
            "sparse" => id % 64 == 0,
            _ => true
        };
        if (!keep)
        {
            if (!world.TryRemoveCurrent(id, z)) throw new InvalidOperationException("移除 Z 成员失败。");
            continue;
        }
        expectedHits++;
        expectedIds += id;
        expectedChecksum += (long)(id % 251 + 1) * (id % 241 + 1) + (id % 239 + 1) + id + 1;
    }

    var selection = world.Select(x, y, z);
    var query = mode == "default" ? selection.Build() : selection.Build(new QueryOptions
    {
        IdStorage = IdStorageMode.Explicit, Lookup = LookupMode.Rank, ShareGenerationVectors = false
    });
    long before = GC.GetAllocatedBytesForCurrentThread();
    long start = GetTimestamp();
    var snapshot = query.Refresh();
    long refreshTicks = GetTimestamp() - start;
    long refreshBytes = GC.GetAllocatedBytesForCurrentThread() - before;

    Func<Block, long> checksum = block => Int32Wide.Checksum(block, x, y, z);
    long checksum10 = 0;
    start = GetTimestamp();
    for (int i = 0; i < 10; i++) checksum10 += snapshot.Sum(checksum, ExecutionMode.Serial);
    long readTicks = GetTimestamp() - start;

    // 首次显式读取 ID 放在扫描之后，单独计入隐式区间的展开成本。
    long idSum = 0;
    before = GC.GetAllocatedBytesForCurrentThread();
    start = GetTimestamp();
    for (int i = 0; i < snapshot.BlockCount; i++)
        foreach (int id in snapshot.GetBlock(i).Ids) idSum += id;
    long idsTicks = GetTimestamp() - start;
    long idsBytes = GC.GetAllocatedBytesForCurrentThread() - before;

    if (snapshot.Count != expectedHits || checksum10 != expectedChecksum * 10 || idSum != expectedIds)
        throw new InvalidOperationException("命中数、十次扫描校验和或 ID 和不符。");
    return FormattableString.Invariant($"{mode},{size},{shape},{cpus},{Ns(refreshTicks)},{refreshBytes},{Ns(readTicks)},{Ns(idsTicks)},{idsBytes},{snapshot.Count},{checksum10},{idSum}");
}

static long Ns(long ticks) => (long)Math.Round(ticks * 1e9 / Frequency);
