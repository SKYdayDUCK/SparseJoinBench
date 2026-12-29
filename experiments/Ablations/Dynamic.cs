using System.Diagnostics;
using SparseJoin;

internal static class Dynamic
{
    private const int Size = 1 << 20;
    private const int Changes = Size / 100;

    private sealed class Data
    {
        internal readonly World World;
        internal readonly Column<int>[] Fields;
        private readonly Entity[] entities = new Entity[Size];
        internal readonly long Baseline;

        internal Data(int blockSize)
        {
            World = new World(Size, blockSize);
            Fields = new[] { "A", "B", "C", "D", "E" }.Select(name => World.Register<int>(name)).ToArray();
            for (int id = 0; id < Size; id++)
            {
                var entity = entities[id] = World.Create(id);
                for (int col = 0; col < Fields.Length; col++)
                    World.Set(entity, Fields[col], id + col);
                Baseline += Row(id);
            }
        }

        private static long Row(int id) => (long)id * (id + 1) + (long)(id + 2) * (id + 3) + id + 4 + id;

        internal long Apply(int[] ids, bool structural)
        {
            long expected = Baseline;
            foreach (int id in ids)
            {
                if (structural)
                {
                    if (!World.Remove(entities[id], Fields[0])) throw new InvalidOperationException("待删除成员缺失。");
                    expected -= Row(id);
                }
                else
                {
                    World.Set(entities[id], Fields[0], id + 1);
                    expected += id + 1;
                }
            }
            return expected;
        }

        internal void Restore(int[] ids)
        {
            foreach (int id in ids) World.Set(entities[id], Fields[0], id);
        }

        internal long Checksum(Snapshot snapshot)
        {
            long sum = 0;
            for (int block = 0; block < snapshot.BlockCount; block++)
            {
                var rows = snapshot.GetBlock(block);
                var a = rows.Read(Fields[0]);
                var b = rows.Read(Fields[1]);
                var c = rows.Read(Fields[2]);
                var d = rows.Read(Fields[3]);
                var e = rows.Read(Fields[4]);
                for (int i = 0; i < rows.Count; i++)
                    sum += (long)a[i] * b[i] + (long)c[i] * d[i] + e[i] + rows.Ids[i];
            }
            return sum;
        }
    }

    private sealed record Variant(string Name, Data Data, Query Query);

    public static void Run(int run)
    {
        var clustered = Enumerable.Range(0, Changes).ToArray();
        int[] pool = Enumerable.Range(0, Size).ToArray();
        new Random(20261229).Shuffle(pool);
        int[] random = pool[..Changes];
        CompareRefresh(run, clustered, random, pool);
        CompareBlocks(run, random);
    }

    private static void CompareRefresh(int run, int[] clustered, int[] random, int[] pool)
    {
        var data = new Data(1024);
        var select = data.World.Select(data.Fields);
        Variant[] variants =
        [
            new("full", data, select.Build(new() { Refresh = RefreshMode.Full })),
            new("incremental_copy", data, select.Build(new() { Refresh = RefreshMode.Incremental, ShareColumns = false })),
            new("incremental_shared", data, select.Build(new() { Refresh = RefreshMode.Incremental })),
            new("adaptive", data, select.Build())
        ];
        using var cache = data.World.Cache(data.Fields);
        var direct = select.Build();
        var cached = select.Use(cache).Build();
        foreach (var variant in variants) variant.Query.Refresh();
        cached.CountMatches();
        for (int round = -2; round < 5; round++)
            MeasureRefresh(run, "refresh_unchanged", round, variants, Size, data.Baseline, iterations: 8);
        var reuse = variants[1..];
        for (int round = -2; round < 5; round++)
            MeasureRefresh(run, "refresh_unchanged_long", round, reuse, Size, data.Baseline, iterations: 256);

        // 随机结构变化共用同一排列的前缀，后缀 bp 表示基点（万分之一）。
        foreach (var (scenario, ids, structural) in new[]
        {
            ("value_clustered", clustered, false), ("structure_clustered", clustered, true),
            ("value_random", random, false), ("structure_random", random, true),
            ("structure_random_1bp", pool[..(Size / 10000)], true),
            ("structure_random_10bp", pool[..(Size / 1000)], true),
            ("structure_random_1000bp", pool[..(Size / 10)], true)
        })
        {
            int hits = structural ? Size - ids.Length : Size;
            int dirty = structural ? ids.Select(id => id / 1024).Distinct().Count() : 0;
            for (int round = -2; round < 5; round++)
            {
                long expected = data.Apply(ids, structural);
                MeasureRefresh(run, "refresh_" + scenario, round, variants, hits, expected);
                for (int order = 0; order < 2; order++)
                {
                    bool useCache = ((order + run + round) & 1) != 0;
                    Query query = useCache ? cached : direct;
                    long beforeHits = cache.Hits, beforeMisses = cache.Misses;
                    long allocated = GC.GetTotalAllocatedBytes(true);
                    long start = Stopwatch.GetTimestamp();
                    int count = query.CountMatches();
                    long elapsed = Stopwatch.GetTimestamp() - start;
                    allocated = GC.GetTotalAllocatedBytes(true) - allocated;
                    long reused = cache.Hits - beforeHits, missed = cache.Misses - beforeMisses;
                    if (count != hits || (useCache && (missed != dirty || reused != Size / 1024 - dirty)))
                        throw new InvalidOperationException($"count_{scenario} 命中数或缓存统计错误。");
                    if (round >= 0)
                        Bench.Emit(run, "count_" + scenario, Size, useCache ? "cached" : "direct", round,
                            order, 1, elapsed, allocated, count, count, reused, missed, useCache ? cache.PayloadBytes : 0);
                }

                // 计时外恢复同一个基线，确保每轮的目标版本内容和预期校验和相同。
                data.Restore(ids);
                foreach (var variant in variants) variant.Query.Refresh();
                if (cached.CountMatches() != Size) throw new InvalidOperationException("缓存恢复失败。");
            }
        }
    }

    private static void CompareBlocks(int run, int[] random)
    {
        var variants = new[] { 64, 1024, 4096 }.Select(size =>
        {
            var data = new Data(size);
            var query = data.World.Select(data.Fields).Build(new() { Refresh = RefreshMode.Incremental });
            query.Refresh();
            return new Variant($"block_{size}", data, query);
        }).ToArray();

        for (int round = -2; round < 5; round++)
        {
            long expected = 0;
            foreach (var variant in variants) expected = variant.Data.Apply(random, false);
            MeasureRefresh(run, "block_size_random", round, variants, Size, expected);
            foreach (var variant in variants)
            {
                variant.Data.Restore(random);
                variant.Query.Refresh();
            }
        }
    }

    private static void MeasureRefresh(int run, string group, int round, Variant[] variants, int hits, long expected,
        int iterations = 1)
    {
        for (int order = 0; order < variants.Length; order++)
        {
            var variant = variants[(order + run - 1 + round + 2) % variants.Length];
            var query = variant.Query;
            var previous = iterations > 1 && variant.Name != "full" ? query.Capture() : null;
            long countSum = 0;
            int built = 0, copied = 0, shared = 0, full = 0;
            long allocated = GC.GetTotalAllocatedBytes(true);
            long start = Stopwatch.GetTimestamp();
            // 末次刷新单独保留，单次测量组仍只计 Refresh 的时间。
            for (int i = 1; i < iterations; i++)
            {
                var current = query.Refresh();
                if (current.Count != hits || (previous != null && !ReferenceEquals(current, previous)))
                    throw new InvalidOperationException($"{group}/{variant.Name} 未变更快照不一致。");
                countSum += current.Count;
                var step = query.LastRefresh;
                built += step.BlocksBuilt;
                copied += step.ColumnsCopied;
                shared += step.BlocksShared;
                if (step.FullRebuild) full++;
            }
            var snapshot = query.Refresh();
            long elapsed = Stopwatch.GetTimestamp() - start;
            allocated = GC.GetTotalAllocatedBytes(true) - allocated;
            countSum += snapshot.Count;
            long checksum = variant.Data.Checksum(snapshot);
            if (countSum != (long)hits * iterations || snapshot.Count != hits || checksum != expected ||
                (previous != null && !ReferenceEquals(snapshot, previous)))
                throw new InvalidOperationException($"{group}/{variant.Name} 命中数或校验和错误。");
            if (round < 0) continue;
            var stats = query.LastRefresh;
            Bench.Emit(run, group, Size, variant.Name, round, order, iterations, elapsed, allocated,
                iterations == 1 ? checksum : countSum, hits, indexBytes: snapshot.IndexBytes,
                blocksBuilt: built + stats.BlocksBuilt, columnsCopied: copied + stats.ColumnsCopied,
                blocksShared: shared + stats.BlocksShared, fullRebuilds: full + (stats.FullRebuild ? 1 : 0));
        }
    }
}
