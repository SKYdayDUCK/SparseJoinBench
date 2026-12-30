using SparseJoin;
using static System.Diagnostics.Stopwatch;

if (args.Length != 3 || args[0] is not ("single" or "unshared" or "contiguous") ||
    args[1] is not ("4096" or "1048576") || args[2] is not ("full" or "center" or "vary" or "two"))
    throw new ArgumentException("GapLayout <single|unshared|contiguous> <4096|1048576> <full|center|vary|two>");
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
    var targets = new Entity[size / 1024 * 4];
    int expectedHits = 0;
    long expectedChecksum = 0, expectedIds = 0, expectedLookup = 0;
    for (int b = 0; b < size / 1024; b++)
    {
        int first = b * 1024;
        int gap = shape switch { "vary" => 1 + b * 37 % 1022, "two" => 255, _ => 512 };
        if (shape != "full" && !world.TryRemoveCurrent(first + gap, z))
            throw new InvalidOperationException("移除 Z 成员失败。");
        if (shape == "two" && !world.TryRemoveCurrent(first + 768, z))
            throw new InvalidOperationException("移除第二个 Z 成员失败。");

        bool Missing(int offset) => (shape != "full" && offset == gap) || (shape == "two" && offset == 768);
        for (int offset = 0; offset < 1024; offset++)
        {
            if (Missing(offset)) continue;
            int id = first + offset;
            expectedHits++;
            expectedIds += id;
            expectedChecksum += (long)(id % 251 + 1) * (id % 241 + 1) + (id % 239 + 1) + id + 1;
        }
        // 缺口可能与 513 重合，仍保留四次点查。
        for (int j = 0; j < 4; j++)
        {
            int offset = j switch { 0 => 0, 1 => gap, 2 => 513, _ => 1023 };
            int id = first + offset;
            targets[b * 4 + j] = world.GetEntity(id);
            if (!Missing(offset)) expectedLookup += id % 241 + 1;
        }
    }

    var options = mode switch
    {
        "unshared" => new QueryOptions { IdStorage = IdStorageMode.SingleGap, ShareGenerationVectors = false },
        "single" => new QueryOptions { IdStorage = IdStorageMode.SingleGap },
        _ => new QueryOptions { IdStorage = IdStorageMode.Contiguous }
    };
    var query = world.Select(x, y, z).Build(options);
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

    long lookupSum = 0;
    start = GetTimestamp();
    for (int pass = 0; pass < 32; pass++)
        foreach (var entity in targets)
            if (snapshot.TryGet(entity, y, out int value)) lookupSum += value;
    long lookupTicks = GetTimestamp() - start;

    // 扫描与点查后再首次读取 Ids，检验隐式编号是否仍需展开。
    long idSum = 0;
    before = GC.GetAllocatedBytesForCurrentThread();
    start = GetTimestamp();
    for (int i = 0; i < snapshot.BlockCount; i++)
        foreach (int id in snapshot.GetBlock(i).Ids) idSum += id;
    long idsTicks = GetTimestamp() - start;
    long idsBytes = GC.GetAllocatedBytesForCurrentThread() - before;

    if (snapshot.Count != expectedHits || checksum10 != expectedChecksum * 10 || idSum != expectedIds || lookupSum != expectedLookup * 32)
        throw new InvalidOperationException("命中数、扫描、点查或 ID 和不符。");
    if ((shape == "full" || (mode != "contiguous" && shape != "two")) && idsBytes < 4L * expectedHits)
        throw new InvalidOperationException("首次读取 Ids 的分配小于隐式编号载荷。");
    return FormattableString.Invariant($"{mode},{size},{shape},{cpus},{Ns(refreshTicks)},{refreshBytes},{Ns(readTicks)},{Ns(idsTicks)},{idsBytes},{snapshot.Count},{checksum10},{idSum},{Ns(lookupTicks)},{lookupSum}");
}

static long Ns(long ticks) => (long)Math.Round(ticks * 1e9 / Frequency);
