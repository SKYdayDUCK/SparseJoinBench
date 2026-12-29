using System.Globalization;
using SparseJoin;
using static System.Diagnostics.Stopwatch;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
const int Size = 262144, Width = 256, Blocks = Size / Width, Warmup = 4, Samples = 16;
int[] counts = [1, 32, 128, 256, 257];
int pair = int.Parse(args[0]);
long baseline = 0;
for (int id = 0; id < Size; id++)
    baseline += (long)(id % 251 + 1) * (id % 241 + 1) + id % 239 + 1 + id + 1;

for (int index = 0; index < counts.Length; index++)
{
    int count = counts[(index + pair - 1) % counts.Length];
    Measure(count, "repeat");
    Measure(count, "spread");
    Measure(count, "membership");
}

void Measure(int count, string kind)
{
    var world = World.CreateDense(Size, Width);
    var entries = new ComponentEntry<int>[Size];
    Column<int> Load(string name, int divisor)
    {
        for (int id = 0; id < Size; id++) entries[id] = new(id, id % divisor + 1);
        return world.Import<int>(name, entries);
    }
    var x = Load("X", 251);
    var y = Load("Y", 241);
    var z = Load("Z", 239);
    var query = world.Select(x, y, z).Build();
    var delta = new IncrementalSum(block => Int32Wide.Checksum(block, x, y, z));
    var initial = query.Refresh();
    if (initial.Count != Size || delta.Sum(initial) != baseline || delta.LastRecomputedBlocks != Blocks)
        throw new InvalidDataException("初始快照校验失败");

    bool membership = kind == "membership";
    int dirty = kind == "repeat" ? 1 : count;
    var targets = new Entity[count];
    long removed = 0;
    for (int i = 0; i < count; i++)
    {
        // 397 与 1024 互质，分散写入的目标均在不同块。
        int id = kind == "repeat" ? 7 : (397 * i % Blocks) * Width + 7;
        targets[i] = world.GetEntity(id);
        removed += (long)(id % 251 + 1) * (id % 241 + 1) + id % 239 + 1 + id + 1;
    }
    var records = new List<string>(2 * Samples);
    for (int round = 0; round < Warmup + Samples; round++)
    {
        if (membership)
        {
            Step(round, "remove");
            Step(round, "restore");
        }
        else Step(round, kind);
    }
    var tail = query.Refresh();
    if (delta.Sum(tail) != (membership ? baseline : Expected(Warmup + Samples - 1)) ||
        query.LastRefresh.BlocksBuilt != 0 || delta.LastRecomputedBlocks != 0)
        throw new InvalidDataException("尾部无变化校验失败");
    foreach (string record in records) Console.WriteLine(record);

    long Expected(int round)
    {
        long sum = baseline;
        for (int i = 0; i < dirty; i++)
        {
            int id = targets[i].Id;
            int increment = kind == "repeat" ? (round + 1) * count : round + 1;
            sum += (long)increment * (id % 241 + 1);
        }
        return sum;
    }

    void Step(int round, string action)
    {
        long start = GetTimestamp();
        if (action == "remove")
        {
            foreach (var entity in targets)
                if (!world.Remove(entity, z)) throw new InvalidOperationException("缺少 Z");
        }
        else if (action == "restore")
        {
            foreach (var entity in targets) world.Set(entity, z, entity.Id % 239 + 1);
        }
        else
        {
            for (int i = 0; i < count; i++)
            {
                var entity = targets[i];
                int increment = kind == "repeat" ? round * count + i + 1 : round + 1;
                world.Set(entity, x, entity.Id % 251 + 1 + increment);
            }
        }
        long written = GetTimestamp();
        long before = GC.GetAllocatedBytesForCurrentThread();
        var snapshot = query.Refresh();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        long refreshed = GetTimestamp();
        long sum = delta.Sum(snapshot);
        long end = GetTimestamp();

        long expected = membership ? (action == "remove" ? baseline - removed : baseline) : Expected(round);
        var stats = query.LastRefresh;
        if (sum != expected || snapshot.Count != Size - (action == "remove" ? count : 0) ||
            stats.BlocksBuilt != dirty || stats.BlocksShared != Blocks - dirty || stats.FullRebuild ||
            stats.ColumnsCopied != dirty * (membership ? 3 : 1) || delta.LastRecomputedBlocks != dirty)
            throw new InvalidDataException($"{action}/{count}/{round} 快照、重算或校验和错误");
        if (round >= Warmup)
            records.Add($"{action},{count},{round-Warmup},{written-start},{refreshed-written},{end-refreshed},{end-start},{Frequency},{allocated},{stats.BlocksBuilt},{stats.BlocksShared},{stats.ColumnsCopied},{stats.FullRebuild},{delta.LastRecomputedBlocks},{snapshot.Count},{sum}");
    }
}
