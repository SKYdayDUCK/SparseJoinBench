using System.Globalization;
using SparseJoin;
using static System.Diagnostics.Stopwatch;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args.Length != 3 || args[0] is not ("explicit" or "implicit" or "contiguous") ||
    args[1] is not ("4096" or "1048576") || args[2] is not ("full" or "clustered" or "spread" or "alternating"))
{
    Console.Error.WriteLine("用法：IdRanges <explicit|implicit|contiguous> <4096|1048576> <full|clustered|spread|alternating>");
    return 2;
}

var storage = args[0] switch
{
    "implicit" => IdStorageMode.FullBlocks,
    "contiguous" => IdStorageMode.Contiguous,
    _ => IdStorageMode.Explicit
};
Measure(1024, args[2], storage);
var result = Measure(int.Parse(args[1]), args[2], storage);
Console.WriteLine($"{args[0]},{args[1]},{args[2]},{result.Refresh.Ns},{result.Read.Ns},{result.First.Ns},{result.Second.Ns}," +
    $"{result.Refresh.Bytes},{result.Read.Bytes},{result.First.Bytes},{result.Second.Bytes}," +
    $"{result.Hits},{result.Ranges},{result.Checksum},{result.FirstSum},{result.SecondSum}");
return 0;

static Result Measure(int size, string shape, IdStorageMode storage)
{
    const int Width = 256;
    int expectedHits = 0;
    long expectedIds = 0, expectedChecksum = 0;
    for (int id = 0; id < size; id++)
    {
        if ((shape == "clustered" && id < size / Width) || (shape == "spread" && id % Width == 0) ||
            (shape == "alternating" && id % 2 == 0)) continue;
        expectedHits++;
        expectedIds += id;
        expectedChecksum += (long)(id % 251 + 1) * (id % 241 + 1) + id % 239 + 1 + id + 1;
    }
    int expectedRanges = shape == "alternating" ? 0 : size / Width - (shape == "clustered" ? size / Width / Width : 0);

    var world = World.CreateDense(size, Width, pageGenerations: true);
    Column<int> Load(string name, int divisor, int pageSize) =>
        world.InitializeDense<int>(name, (int start, Span<int> values) =>
        {
            for (int i = 0; i < values.Length; i++) values[i] = (start + i) % divisor + 1;
        }, pageSize);
    var x = Load("X", 251, 0);
    var y = Load("Y", 241, Width);
    var z = Load("Z", 239, Width);
    int limit = shape switch { "full" => 0, "clustered" => size / Width, _ => size };
    int stride = shape switch { "spread" => Width, "alternating" => 2, _ => 1 };
    for (int id = 0; id < limit; id += stride)
        if (!world.TryRemoveCurrent(id, z)) throw new InvalidDataException($"待删除 Z 缺失：{id}");

    var query = world.Select(x, y, z).Build(new QueryOptions
    {
        Lookup = LookupMode.Adaptive, ShareSourcePages = true, ShareGenerationVectors = true,
        ReusePreviousLayout = true, IdStorage = storage
    });
    long before = GC.GetAllocatedBytesForCurrentThread();
    long start = GetTimestamp();
    var snapshot = query.Refresh();
    var refresh = End(start, before);

    long checksum = 0;
    before = GC.GetAllocatedBytesForCurrentThread();
    start = GetTimestamp();
    for (int b = 0; b < snapshot.BlockCount; b++)
        checksum += Int32Wide.Checksum(snapshot.GetBlock(b), x, y, z);
    var read = End(start, before);

    // 两遍访问同一快照，首次访问前不触碰旧接口的惰性缓存。
    var first = ReadIds(snapshot, out long firstSum);
    var second = ReadIds(snapshot, out long secondSum);
    int ranges = 0;
    for (int b = 0; b < snapshot.BlockCount; b++)
        if (snapshot.GetBlock(b).TryGetIdRange(out _)) ranges++;
    if (snapshot.Count != expectedHits || ranges != expectedRanges || checksum != expectedChecksum ||
        firstSum != expectedIds || secondSum != expectedIds)
        throw new InvalidDataException($"{shape}/{size} 命中数、连续范围数、计算和或编号和错误");
    return new(refresh, read, first, second, snapshot.Count, ranges, checksum, firstSum, secondSum);
}

static Measurement ReadIds(Snapshot snapshot, out long sum)
{
    long total = 0;
    long before = GC.GetAllocatedBytesForCurrentThread();
    long start = GetTimestamp();
    for (int b = 0; b < snapshot.BlockCount; b++)
        foreach (int id in snapshot.GetBlock(b).Ids) total += id;
    var elapsed = End(start, before);
    sum = total;
    return elapsed;
}

static Measurement End(long start, long before)
{
    long elapsed = GetTimestamp() - start;
    long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
    return new((long)Math.Round(elapsed * 1e9 / Frequency), bytes);
}

readonly record struct Measurement(long Ns, long Bytes);
readonly record struct Result(Measurement Refresh, Measurement Read, Measurement First, Measurement Second,
    int Hits, int Ranges, long Checksum, long FirstSum, long SecondSum);
