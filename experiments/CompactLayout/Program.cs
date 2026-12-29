using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using SparseJoin;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
const int capacity = 1 << 20;
int process = int.Parse(args[0]);
string[] scenarios = ["cluster1", "random1", "random50"];
string[] variants = ["dense", "page16", "page1024", "compact"];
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

    for (int round = 0; round < (rotation < 0 ? 1 : 2); round++)
    for (int i = 0; i < variants.Length; i++)
    {
        GC.Collect();
        Measure(scenario, size, round, entries, variants[(Math.Max(rotation, 0) + round + i) % variants.Length]);
    }
}

[MethodImpl(MethodImplOptions.NoInlining)]
static void Measure(string scenario, int size, int round, ComponentEntry<Value32>[] entries, string variant)
{
    var world = World.CreateDense(size, 1024);
    long before = GC.GetAllocatedBytesForCurrentThread();
    long start = Stopwatch.GetTimestamp();
    var column = variant switch
    {
        "dense" => world.Import<Value32>("V", entries),
        "page16" => world.Import<Value32>("V", entries, 16),
        "page1024" => world.Import<Value32>("V", entries, 1024),
        "compact" => world.ImportCompact<Value32>("V", entries),
        _ => throw new ArgumentException(variant)
    };
    double importUs = ElapsedUs(start);
    long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
    long slots = column.AllocatedValueBytes;
    if (slots < entries.Length * 32L || allocated < slots) throw new InvalidDataException("源列分配异常");
    var query = world.Select(column).Build(new QueryOptions { Lookup = LookupMode.Rank });
    start = Stopwatch.GetTimestamp();
    var first = query.Refresh();
    double refreshUs = ElapsedUs(start);
    int batch = entries.Length / 10;
    Check(first, Stage.Initial);

    var entities = new Entity[batch];
    for (int i = 0; i < batch; i++) entities[i] = world.GetEntity(entries[i].Id);
    before = GC.GetAllocatedBytesForCurrentThread();
    start = Stopwatch.GetTimestamp();
    foreach (var e in entities) world.Set(e, column, Value32.For(~e.Id));
    double updateUs = ElapsedUs(start);
    long updateBytes = GC.GetAllocatedBytesForCurrentThread() - before;
    if (column.AllocatedValueBytes != slots) throw new InvalidDataException("改值导致容量变化");
    Check(query.Refresh(), Stage.Updated);

    before = GC.GetAllocatedBytesForCurrentThread();
    start = Stopwatch.GetTimestamp();
    foreach (var e in entities)
        if (!world.Remove(e, column)) throw new InvalidDataException("移除失败");
    double removeUs = ElapsedUs(start);
    long removeBytes = GC.GetAllocatedBytesForCurrentThread() - before;
    long remaining = column.AllocatedValueBytes;
    Check(query.Refresh(), Stage.Removed);

    before = GC.GetAllocatedBytesForCurrentThread();
    start = Stopwatch.GetTimestamp();
    foreach (var e in entities) world.Set(e, column, Value32.For(size + e.Id));
    double readdUs = ElapsedUs(start);
    long readdBytes = GC.GetAllocatedBytesForCurrentThread() - before;
    long restored = column.AllocatedValueBytes;
    var final = query.Refresh();
    Check(final, Stage.Restored);
    if (query.Refresh() != final) throw new InvalidDataException("未修改时快照未复用");

    foreach (ref readonly var entry in entries.AsSpan())
        if (!world.Remove(world.GetEntity(entry.Id), column)) throw new InvalidDataException("清空失败");
    long cleared = column.AllocatedValueBytes;
    if (cleared != (variant == "dense" ? size * 32L : 0) || query.Refresh().Count != 0)
        throw new InvalidDataException("清空后值槽或命中数异常");
    Check(first, Stage.Initial);
    if (scenario != "warmup")
        Console.WriteLine($"{scenario},{round},{variant},{first.Count},{slots},{allocated},{importUs:F3},{refreshUs:F3}," +
            $"{batch},{updateBytes},{updateUs:F3},{removeBytes},{removeUs:F3},{remaining},{readdBytes},{readdUs:F3},{restored},{cleared}");

    void Check(Snapshot snapshot, Stage stage)
    {
        if (snapshot.Count != entries.Length - (stage == Stage.Removed ? batch : 0))
            throw new InvalidDataException($"{stage} 命中数错误");
        for (int i = 0; i < entries.Length; i++)
        {
            ref readonly var entry = ref entries[i];
            bool found = snapshot.TryGet(world.GetEntity(entry.Id), column, out var value);
            if (i < batch && stage == Stage.Removed)
            {
                if (found) throw new InvalidDataException($"移除后仍命中 {entry.Id}");
                continue;
            }
            var expected = i >= batch ? entry.Value : stage switch
            {
                Stage.Updated => Value32.For(~entry.Id),
                Stage.Restored => Value32.For(size + entry.Id),
                _ => entry.Value
            };
            if (!found || value != expected) throw new InvalidDataException($"{variant} {stage} 值错误 {entry.Id}");
        }
    }
}

static double ElapsedUs(long start) => (Stopwatch.GetTimestamp() - start) * 1e6 / Stopwatch.Frequency;

enum Stage { Initial, Updated, Removed, Restored }

readonly record struct Value32(long A, long B, long C, long D)
{
    public static Value32 For(int id) => new(id, ~id, id * 17L, id * (long)id);
}
