using System.Globalization;
using SparseJoin;
using static System.Diagnostics.Stopwatch;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
bool fixedCount = args.Length == 3 && args[2] == "fixed";
if ((!fixedCount && args.Length != 2) || args[0] is not ("flat" or "paged") ||
    !int.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out int blocks) ||
    (fixedCount ? blocks is not (16 or 64 or 256 or 1024 or 2048 or 4096)
                : blocks is not (0 or 1 or 64 or 512 or 2048 or 3840 or 4096)))
{
    Console.Error.WriteLine("用法：GenerationReuse <flat|paged> <0|1|64|512|2048|3840|4096> 或 <flat|paged> <16|64|256|1024|2048|4096> fixed");
    return 2;
}

bool paged = args[0] == "paged";
Measure(1 << 14, 16, paged);
var result = Measure(1 << 20, blocks, paged, fixedCount);
Console.WriteLine($"{args[0]},{blocks},{result.Create.Ns},{result.First.Ns},{result.Second.Ns},{result.Read.Ns}," +
    $"{result.Create.Bytes},{result.First.Bytes},{result.Second.Bytes},{result.Read.Bytes}," +
    $"{result.Version},{result.Alive},{result.Checksum}" + (fixedCount ? ",fixed,4096" : ""));
return 0;

static Result Measure(int size, int blocks, bool paged, bool fixedCount = false)
{
    const int Width = 256;
    int count = fixedCount ? 4096 : blocks;
    int perBlock = fixedCount ? count / blocks : 1;
    var ids = new int[count];
    var current = new Entity[count];
    var next = new Entity[count];
    for (int b = 0; b < blocks; b++)
    {
        int blockStart = b * (size / Width) / blocks * Width;
        for (int j = 0; j < perBlock; j++)
            ids[b * perBlock + j] = blockStart + (fixedCount ? j : b * 73 % Width);
    }

    // 模数是 2 的幂，乘数模 4 余 1，增量为奇数。完整周期恰好遍历每个编号一次。
    var reads = new int[size];
    int id = 0;
    for (int i = 0; i < size; i++)
    {
        id = unchecked(1664525 * id + 1013904223) & (size - 1);
        reads[i] = id;
    }

    long before = GC.GetAllocatedBytesForCurrentThread();
    long start = GetTimestamp();
    var world = World.CreateDense(size, Width, paged);
    var create = End(start, before);
    if (world.Version != size) throw new InvalidDataException("初始版本不符");
    for (int i = 0; i < count; i++) current[i] = world.GetEntity(ids[i]);

    Measurement Recreate(int pass)
    {
        long bytes = GC.GetAllocatedBytesForCurrentThread();
        long ticks = GetTimestamp();
        for (int i = 0; i < count; i++)
        {
            world.Destroy(current[i]);
            next[i] = world.Create(ids[i]);
        }
        var elapsed = End(ticks, bytes);
        if (world.Version != size + 2 * pass * count) throw new InvalidDataException("重建后版本不符");
        for (int i = 0; i < count; i++)
        {
            if (current[i].Generation != pass || world.IsAlive(current[i]) ||
                next[i].Generation != pass + 1 || !world.IsAlive(next[i]) ||
                !world.GetEntity(ids[i]).Equals(next[i]) ||
                (!fixedCount && world.GetEntity(ids[i] ^ 1).Generation != 1))
                throw new InvalidDataException($"第 {pass} 遍重建后句柄或邻居代数错误：{ids[i]}");
        }
        if (fixedCount)
            for (int i = 0; i < count; i += perBlock)
                if (world.GetEntity(ids[i] + perBlock).Generation != 1)
                    throw new InvalidDataException($"第 {pass} 遍重建后未选邻居代数错误：{ids[i] + perBlock}");
        (current, next) = (next, current);
        return elapsed;
    }

    var first = Recreate(1);
    var second = Recreate(2);
    int alive = 0;
    long checksum = 0;
    before = GC.GetAllocatedBytesForCurrentThread();
    start = GetTimestamp();
    foreach (int target in reads)
    {
        var entity = world.GetEntity(target);
        if (world.IsAlive(entity)) alive++;
        checksum += entity.Generation;
    }
    var read = End(start, before);
    if (alive != size || checksum != size + 2 * count || world.Version != size + 4 * count)
        throw new InvalidDataException("全覆盖读取的存活数、代数和或版本不符");
    if (fixedCount)
    {
        // 每个等长区间仅重建开头的连续编号。完整核验留到读计时之后，避免提前扫热代数表。
        int stride = size / blocks;
        for (int rangeStart = 0; rangeStart < size; rangeStart += stride)
            for (int other = rangeStart + perBlock; other < rangeStart + stride; other++)
                if (world.GetEntity(other).Generation != 1)
                    throw new InvalidDataException($"未选编号代数错误：{other}");
    }
    GC.KeepAlive(world);
    return new(create, first, second, read, world.Version, alive, checksum);
}

static Measurement End(long start, long before)
{
    long elapsed = GetTimestamp() - start;
    long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
    return new((long)Math.Round(elapsed * 1e9 / Frequency), bytes);
}

readonly record struct Measurement(long Ns, long Bytes);
readonly record struct Result(Measurement Create, Measurement First, Measurement Second, Measurement Read,
    long Version, int Alive, long Checksum);
