using SparseJoin;
using static Bench;

internal sealed class StaticCases
{
    private readonly int size;
    private readonly World world;
    private readonly Column<int>[] columns;
    private readonly Entity[] entities;
    private readonly ushort[] membership;
    private readonly int[] hits = new int[11];
    private readonly long[] sums = new long[11];
    private long projectedSum;
    private int otherHits;
    private bool Small => size == 16384;

    public static void Run(int run, int size) => new StaticCases(size).MeasureAll(run);

    private static int Value(int id, int col) => ((id * (31 + 2 * col) + col * 997) & 65535) - 32768;

    private StaticCases(int size)
    {
        this.size = size;
        world = new World(size);
        columns = Enumerable.Range(0, 10).Select(i => world.Register<int>($"c{i}")).ToArray();
        entities = new Entity[size];
        membership = new ushort[size];
        var random = new Random(20261229);
        for (int id = 0; id < size; id++)
        {
            entities[id] = world.Create(id);
            int mask = 0;
            for (int c = 0; c < 10; c++)
            {
                if (random.Next(10) == 0) continue;
                mask |= 1 << c;
                world.Set(entities[id], columns[c], Value(id, c));
            }
            membership[id] = (ushort)mask;

            // 直接按输入成员关系计算参考值，不读取查询结果。
            if ((mask & 0b1100111) == 0b1100111) otherHits++;
            if ((mask & 7) != 7) continue;
            long row = (long)Value(id, 0) * Value(id, 1) + Value(id, 2) + id + 1;
            hits[3]++;
            sums[3] += row;
            if ((mask & 31) != 31) continue;
            projectedSum += (long)Value(id, 0) * Value(id, 1) + id + 1;
            for (int c = 3; c < 5; c++) row += (c + 1L) * Value(id, c);
            hits[5]++;
            sums[5] += row;
            if (mask != 1023) continue;
            for (int c = 5; c < 10; c++) row += (c + 1L) * Value(id, c);
            hits[10]++;
            sums[10] += row;
        }
    }

    private void MeasureAll(int run)
    {
        Storage(run);
        foreach (int width in new[] { 3, 5, 10 }) Filter(run, width);
        foreach (int repeats in new[] { 1, 8, 64 }) Lifetime(run, repeats);
        Shared(run);
        Materialize(run);
        Lookup(run);
        foreach (int width in new[] { 3, 5, 10 }) Read(run, width);
    }

    private void Storage(int run)
    {
        var rebuilt = new World(size, persistentBitmaps: false);
        var fields = columns.Select(c => rebuilt.Register<int>(c.Name)).ToArray();
        for (int id = 0; id < size; id++)
        {
            var entity = rebuilt.Create(id);
            for (int c = 0; c < fields.Length; c++)
                if ((membership[id] & (1 << c)) != 0) rebuilt.Set(entity, fields[c], Value(id, c));
        }
        var on = world.Select(columns[..5]).Build();
        var off = rebuilt.Select(fields[..5]).Build();
        Measure(run, size, "storage5", Small ? 4 : 1, 6,
            new Case("persistent", () => on.CountMatches(), hits[5], hits[5]),
            new Case("reconstruct", () => off.CountMatches(), hits[5], hits[5]));
    }

    private void Filter(int run, int width)
    {
        var fields = columns[..width];
        var scalar = world.Select(fields).Build(new QueryOptions { Simd = false });
        var simd = world.Select(fields).Build();
        int count = hits[width];
        var plain = new Case("simd", () => simd.CountMatches(), count, count);
        Measure(run, size, $"filter{width}", Small ? 256 : 4, 10, plain,
            new Case("scalar", () => scalar.CountMatches(), count, count));
        if (width == 3) return;

        int batch = Small ? 64 : 1;
        using var warm = world.Cache(fields);
        var cached = world.Select(fields).Use(warm).Build();
        var pool = Enumerable.Range(0, batch).Select(_ => world.Cache(fields)).ToArray();
        var cold = pool.Select(cache => world.Select(fields).Use(cache).Build()).ToArray();
        int next = 0;
        void Reset()
        {
            next = 0;
            foreach (var cache in pool) cache.Clear();
        }
        // 每个冷句柄只查询一次，Clear 和计数汇总均在计时外，字节数按单个句柄报告。
        Measure(run, size, $"cache{width}", batch, 12, plain with { Name = "none" },
            new Case("warm", () => cached.CountMatches(), count, count, warm),
            new Case("cold", () => cold[next++].CountMatches(), count, count, Prepare: Reset,
                BatchCache: () => (pool.Sum(c => c.Hits), pool.Sum(c => c.Misses), pool[0].PayloadBytes)));
        foreach (var cache in pool) cache.Dispose();
    }

    private void Lifetime(int run, int repeats)
    {
        var fields = columns[..5];
        int batch = Small ? 32 : 1;
        long reused = 0, missed = 0, bytes = 0;
        long Cycle(bool cached)
        {
            using var cache = cached ? world.Cache(fields) : null;
            var selection = world.Select(fields);
            if (cache != null) selection.Use(cache);
            var query = selection.Build();
            long total = 0;
            for (int i = 0; i < repeats; i++) total += query.CountMatches();
            if (cache != null)
            {
                reused += cache.Hits;
                missed += cache.Misses;
                bytes = cache.PayloadBytes;
            }
            return total;
        }
        long expected = (long)hits[5] * repeats;
        Measure(run, size, $"lifetime5_{repeats}", batch, 8,
            new Case("none", () => Cycle(false), expected, hits[5]),
            new Case("cached", () => Cycle(true), expected, hits[5],
                Prepare: () => reused = missed = 0, BatchCache: () => (reused, missed, bytes)));
    }

    private void Shared(int run)
    {
        using var cache = world.Cache(columns[..3]);
        Case Pair(string name, IntersectionCache? shared)
        {
            var first = world.Select(columns[..5]);
            var second = world.Select(columns[0], columns[1], columns[2], columns[5], columns[6]);
            if (shared != null) { first.Use(shared); second.Use(shared); }
            var a = first.Build();
            var b = second.Build();
            int total = hits[5] + otherHits;
            return new Case(name, () => a.CountMatches() + b.CountMatches(), total, total, shared);
        }
        Measure(run, size, "shared5", Small ? 128 : 2, 10, Pair("none", null), Pair("prefix3", cache));
    }

    private void Materialize(int run)
    {
        using var cache = world.Cache(columns[..5]);
        long VerifyColumns(Block block)
        {
            var x = block.Read(columns[0]);
            var y = block.Read(columns[1]);
            var ids = block.Ids;
            long sum = 0;
            for (int i = 0; i < ids.Length; i++) sum += (long)x[i] * y[i] + ids[i] + 1;
            return sum;
        }
        Case Full(string name, int projected, IntersectionCache? shared = null)
        {
            var selection = world.Select(columns[..5]).Project(columns[..projected]);
            if (shared != null) selection.Use(shared);
            var q = selection.Build(new QueryOptions { Refresh = RefreshMode.Full });
            return new Case(name, () => q.Refresh().Count, hits[5], hits[5], shared, Full: q, Verify: () =>
            {
                var snapshot = q.Capture();
                if (!q.LastRefresh.FullRebuild || snapshot.Sum(VerifyColumns, ExecutionMode.Serial) != projectedSum)
                    throw new InvalidOperationException($"全量物化错误：{name}");
                if (projected != 5) return;
                // 命中总数已核对，严格递增且满足五列交集即可排除重复、遗漏和额外 ID。
                int previous = -1;
                for (int b = 0; b < snapshot.BlockCount; b++)
                {
                    var block = snapshot.GetBlock(b);
                    var ids = block.Ids;
                    foreach (int id in ids)
                    {
                        if (id <= previous || id >= size || (membership[id] & 31) != 31)
                            throw new InvalidOperationException($"{name} 实体 ID 错误：{id}");
                        previous = id;
                    }
                    for (int c = 0; c < projected; c++)
                    {
                        var values = block.Read(columns[c]);
                        for (int i = 0; i < ids.Length; i++)
                            if (values[i] != Value(ids[i], c))
                                throw new InvalidOperationException($"{name} 实体 {ids[i]} 第 {c} 列值错误");
                    }
                }
            });
        }
        Measure(run, size, "full5", 1, 9,
            Full("project5", 5), Full("project2", 2), Full("project5_cached", 5, cache));
    }

    private void Lookup(int run)
    {
        var random = new Random(7419);
        var probes = new Entity[Small ? 4096 : 65536];
        int found = 0;
        long expected = 0;
        for (int i = 0; i < probes.Length; i++)
        {
            int id = random.Next(size);
            probes[i] = entities[id];
            if ((membership[id] & 31) != 31) continue;
            found++;
            expected += Value(id, 0) + 65536L;
        }
        Case Index(LookupMode mode)
        {
            var snapshot = world.Select(columns[..5]).Build(new QueryOptions { Lookup = mode }).Refresh();
            var x = columns[0];
            foreach (var e in probes)
            {
                bool present = snapshot.TryGet(e, x, out int value);
                if (present != ((membership[e.Id] & 31) == 31) || (present && value != Value(e.Id, 0)))
                    throw new InvalidOperationException($"{mode} 点查错误：{e.Id}");
            }
            return new Case(mode.ToString(), () =>
            {
                long sum = 0;
                foreach (var e in probes)
                    if (snapshot.TryGet(e, x, out int value)) sum += value + 65536L;
                return sum;
            }, expected, found, IndexBytes: snapshot.IndexBytes);
        }
        Measure(run, size, "lookup5", Small ? 8 : 1, 9,
            Index(LookupMode.Rank), Index(LookupMode.Dense), Index(LookupMode.BinarySearch));
    }

    private void Read(int run, int width)
    {
        var snapshot = world.Select(columns[..width]).Build().Refresh();
        if (snapshot.Count != hits[width]) throw new InvalidOperationException("快照行数错误");
        Case Kernel(string name, bool simd, ExecutionMode mode)
        {
            long Compute(Block block)
            {
                long sum = Int32Kernels.Checksum(block, columns[0], columns[1], columns[2], simd);
                for (int c = 3; c < width; c++)
                {
                    var values = block.Read(columns[c]);
                    foreach (int value in values) sum += (c + 1L) * value;
                }
                return sum;
            }
            Func<Block, long> compute = Compute;
            return new Case(name, () => snapshot.Sum(compute, mode), sums[width], hits[width]);
        }
        Measure(run, size, $"read{width}", Small ? 64 : 2, 8,
            Kernel("scalar_serial", false, ExecutionMode.Serial),
            Kernel("simd_serial", true, ExecutionMode.Serial),
            Kernel("simd_parallel", true, ExecutionMode.Parallel),
            Kernel("simd_auto", true, ExecutionMode.Auto));
    }
}
