using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using SparseJoin;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
const int capacity = 1 << 20, probeCount = 65536, passes = 24;
int process = int.Parse(args[0]);
string[] scenarios = ["cluster1", "random1", "random50"];
int[] pages = [0, 16, 64, 256, 1024];
LookupMode[] modes = [LookupMode.Rank, LookupMode.BinarySearch, LookupMode.Dense, LookupMode.Adaptive];
if (Unsafe.SizeOf<Value32>() != 32) throw new InvalidDataException("组件宽度错误");

Run("warmup", 4096, -1);
for (int s = 0; s < scenarios.Length; s++)
    Run(scenarios[(process + s) % scenarios.Length], capacity, process + s);

void Run(string scenario, int size, int rotation)
{
    int count = scenario is "random50" or "warmup" ? size / 2 : size / 100;
    var rng = new Random(20261229);
    var ids = Enumerable.Range(0, size).ToArray();
    if (scenario != "cluster1") rng.Shuffle(ids);
    var entries = new ComponentEntry<Value32>[count];
    for (int i = 0; i < count; i++) entries[i] = new(ids[i], Value32.For(ids[i]));
    if (scenario == "cluster1") rng.Shuffle(entries);
    var probes = new (int Id, bool Hit)[probeCount];
    for (int i = 0; i < probeCount; i += 2)
    {
        probes[i] = (ids[rng.Next(count)], true);
        probes[i + 1] = (ids[rng.Next(count, size)], false);
    }
    rng.Shuffle(probes);

    for (int round = 0; round < (rotation < 0 ? 1 : 2); round++)
    {
        int start = Math.Max(0, rotation) + round;
        for (int i = 0; i < pages.Length; i++)
        {
            GC.Collect();
            Measure(scenario, size, round, entries, pages[(i + start) % pages.Length], LookupMode.Rank, null);
        }
        for (int i = 0; i < modes.Length; i++)
        {
            GC.Collect();
            Measure(scenario, size, round, entries, 0, modes[(i + start) % modes.Length], probes);
        }
    }
}

[MethodImpl(MethodImplOptions.NoInlining)]
static void Measure(string scenario, int size, int round, ComponentEntry<Value32>[] entries,
    int page, LookupMode mode, (int Id, bool Hit)[]? probes)
{
    var world = World.CreateDense(size, 1024);
    long before = GC.GetAllocatedBytesForCurrentThread();
    long t0 = Stopwatch.GetTimestamp();
    var column = page == 0 ? world.Import<Value32>("V", entries) : world.Import<Value32>("V", entries, page);
    long t1 = Stopwatch.GetTimestamp();
    long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
    long slots = column.AllocatedValueBytes;
    // 连续区间的隐式编号会绕过索引构建，无法区分四种点查模式。
    var query = world.Select(column).Build(new QueryOptions { IdStorage = IdStorageMode.Explicit, Lookup = mode });
    long t2 = Stopwatch.GetTimestamp();
    var snapshot = query.Refresh();
    long t3 = Stopwatch.GetTimestamp();
    if (snapshot.Count != entries.Length) throw new InvalidDataException("首次刷新行数错误");
    if (scenario == "cluster1")
    {
        int blocks = (entries.Length + world.BlockSize - 1) / world.BlockSize;
        long expectedIndex = mode switch
        {
            LookupMode.Rank => blocks * (world.BlockSize / 64) * (sizeof(ulong) + sizeof(int)),
            LookupMode.Dense => blocks * world.BlockSize * sizeof(int),
            _ => 0
        };
        if (snapshot.IndexBytes != expectedIndex)
            throw new InvalidDataException($"{mode} 索引字节数应为 {expectedIndex}，实际为 {snapshot.IndexBytes}");
    }
    foreach (ref readonly var entry in entries.AsSpan())
        if (!snapshot.TryGet(world.GetEntity(entry.Id), column, out var value) || value != entry.Value)
            throw new InvalidDataException($"投影错误 {entry.Id}");

    string prefix = $"{scenario},{round}";
    double importUs = (t1 - t0) * 1e6 / Stopwatch.Frequency;
    double refreshUs = (t3 - t2) * 1e6 / Stopwatch.Frequency;
    if (probes == null)
    {
        int[] members = page == 0 ? [] : new int[size / page];
        foreach (ref readonly var entry in entries.AsSpan())
            if (page != 0) members[entry.Id / page]++;
        long expected = page == 0 ? size * 32L : members.Count(n => n != 0) * page * 32L;
        if (slots != expected || allocated < slots) throw new InvalidDataException("导入分配异常");
        foreach (ref readonly var entry in entries.AsSpan())
        {
            if (!world.Remove(world.GetEntity(entry.Id), column)) throw new InvalidDataException("删除失败");
            if (page != 0 && --members[entry.Id / page] == 0) expected -= page * 32L;
            if (column.AllocatedValueBytes != expected) throw new InvalidDataException("值页释放错误");
        }
        if (query.Refresh().Count != 0) throw new InvalidDataException("删除后仍有命中");
        if (scenario != "warmup")
            Console.WriteLine($"{prefix},source,{(page == 0 ? "dense" : $"page{page}")},{snapshot.Count},{slots},{allocated},{importUs:F3},{refreshUs:F3},{column.AllocatedValueBytes},,,,,");
        return;
    }

    var handles = new Entity[probes.Length];
    long expectedSum = 0;
    for (int i = 0; i < probes.Length; i++)
    {
        var (id, hit) = probes[i];
        handles[i] = world.GetEntity(id);
        if (snapshot.TryGet(handles[i], column, out var v) != hit || (hit && v != Value32.For(id)))
            throw new InvalidDataException($"点查错误 {mode} {id}");
        if (hit) expectedSum += id;
    }
    int repeats = scenario == "warmup" ? 1 : passes;
    long sum = 0;
    int hits = 0;
    long begin = Stopwatch.GetTimestamp();
    for (int r = 0; r < repeats; r++)
        foreach (var entity in handles)
            if (snapshot.TryGet(entity, column, out var v))
            {
                hits++;
                sum += v.A;
            }
    long end = Stopwatch.GetTimestamp();
    int total = repeats * probes.Length;
    if (hits != total / 2 || sum != expectedSum * repeats) throw new InvalidDataException("点查汇总错误");

    var old = world.GetEntity(entries[0].Id);
    world.Destroy(old);
    var next = world.Create(old.Id);
    var replacement = Value32.For(-1);
    world.Set(next, column, replacement);
    var changed = query.Refresh();
    if (snapshot.TryGet(next, column, out _) || changed.TryGet(old, column, out _) ||
        !snapshot.TryGet(old, column, out var original) || original != entries[0].Value ||
        !changed.TryGet(next, column, out var current) || current != replacement)
        throw new InvalidDataException($"代际隔离错误 {mode}");
    double ns = (end - begin) * 1e9 / Stopwatch.Frequency / total;
    if (scenario != "warmup")
        Console.WriteLine($"{prefix},lookup,{mode},{snapshot.Count},,,,{refreshUs:F3},,{snapshot.IndexBytes},{ns:F3},{total},{hits},{sum}");
}

readonly record struct Value32(long A, long B, long C, long D)
{
    public static Value32 For(int id) => new(id, ~id, id * 17L, id * (long)id);
}
