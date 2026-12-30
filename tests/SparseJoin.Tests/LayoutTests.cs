using System.Runtime.CompilerServices;
using SparseJoin;

internal static class LayoutTests
{
    internal static void Run()
    {
        RoundTrip(0);
        RoundTrip(31);
        RoundTrip(63);
        RoundTrip(64);
        RoundTrip(74);
        Fallbacks();
        PagedHistory(IdStorageMode.Explicit, 0, false);
        PagedHistory(IdStorageMode.Explicit, 16, true);
        PagedHistory(IdStorageMode.SingleGap, 136, true);
        PreferCurrentPage();
        MultipleGaps();
        AdaptiveReset();
        ConcurrentReaders();
        NonPowerOfTwo();
    }

    private static void Check(bool ok, [CallerLineNumber] int line = 0)
    {
        if (!ok) throw new InvalidOperationException($"布局复用校验失败，第 {line} 行");
    }

    private static void RoundTrip(int gap)
    {
        var world = World.CreateDense(75, 64);
        var amount = world.Register<int>("数量");
        var weight = world.Register<float>("权重");
        for (int i = 0; i < world.Capacity; i++)
        {
            var e = world.GetEntity(i);
            world.Set(e, amount, i + 1);
            world.Set(e, weight, 0f);
        }
        var selection = world.Select(amount, weight);
        var query = selection.Build(new() { Refresh = RefreshMode.Incremental, ReusePreviousLayout = true });
        var full = selection.Build(new() { Refresh = RefreshMode.Full });
        var sum = new IncrementalSum(Compute);
        long Compute(Block block)
        {
            long total = 0;
            foreach (var n in block.Read(amount)) total += n;
            return total;
        }
        Snapshot Verify()
        {
            var current = query.Refresh();
            var expected = full.Refresh();
            Check(current.Count == expected.Count && current.IndexBytes == expected.IndexBytes);
            Check(sum.Sum(current) == expected.Sum(Compute, ExecutionMode.Serial));
            for (int i = 0; i < current.BlockCount; i++)
            {
                var a = current.GetBlock(i);
                var b = expected.GetBlock(i);
                Check(a.Ids.SequenceEqual(b.Ids) && a.Generations.SequenceEqual(b.Generations));
                Check(a.Read(amount).SequenceEqual(b.Read(amount)));
                var actual = a.Read(weight);
                var reference = b.Read(weight);
                for (int j = 0; j < reference.Length; j++)
                    Check(BitConverter.SingleToInt32Bits(actual[j]) == BitConverter.SingleToInt32Bits(reference[j]));
            }
            return current;
        }

        var target = world.GetEntity(gap);
        var other = world.GetEntity(gap / 64 * 64 + 5);
        var original = Verify();
        world.Remove(target, amount);
        var missing = Verify();
        world.Set(target, amount, gap + 1);
        Verify();
        Check(query.LastRefresh.ColumnsCopied == 0);
        world.Remove(target, amount);
        Verify();
        Check(query.LastRefresh.ColumnsCopied == 0);

        // 缺口期间连续只改值，回到满块时不能丢失早先写入的另一列。
        world.Set(other, weight, -0f);
        Verify();
        world.Set(other, amount, -7);
        Verify();
        world.Set(other, amount, other.Id + 1);
        Verify();
        world.Set(target, amount, gap + 1);
        var restored = Verify();
        Check(query.LastRefresh.ColumnsCopied == 1);
        Check(restored.TryGet(other, weight, out float v) && BitConverter.SingleToInt32Bits(v) == int.MinValue);

        // 再次进入缺口布局，期间对保留行的修改必须可见。
        world.Set(other, amount, 987);
        Verify();
        world.Remove(target, amount);
        Verify();
        Check(query.LastRefresh.ColumnsCopied == 1);
        world.Destroy(target);
        var replacement = world.Create(gap);
        world.Set(replacement, amount, gap + 1);
        world.Set(replacement, weight, 0f);
        var latest = Verify();
        Check(!latest.TryGet(target, amount, out _) && latest.TryGet(replacement, amount, out int n) && n == gap + 1);
        Check(original.TryGet(target, amount, out n) && n == gap + 1 && !original.TryGet(replacement, amount, out _));
        Check(!missing.TryGet(target, amount, out _) && missing.TryGet(other, amount, out n) && n == other.Id + 1);
        Check(original.TryGet(other, weight, out v) && BitConverter.SingleToInt32Bits(v) == 0);
    }

    private static void Fallbacks()
    {
        var world = World.CreateDense(64, 64);
        var entries = Enumerable.Range(0, 64).Select(i => new ComponentEntry<int>(i, i)).ToArray();
        var dense = world.Import<int>("稠密", entries);
        var paged = world.Import<int>("分页", entries, 8);
        var compact = world.ImportCompact<int>("紧凑", entries);
        var selection = world.Select(dense, paged, compact);
        var enabled = new QueryOptions { Refresh = RefreshMode.Incremental, ReusePreviousLayout = true };
        var cases = new (Query Query, int? Copies)[]
        {
            (selection.Build(new() { Refresh = RefreshMode.Incremental }), 3),
            (selection.Build(enabled with { Refresh = RefreshMode.Full }), 3),
            (selection.Build(enabled with { ShareColumns = false }), 3),
            (selection.Build(enabled with { Lookup = LookupMode.BinarySearch }), null),
            (selection.Build(enabled with { Lookup = LookupMode.Dense }), null),
            (selection.Build(enabled with { Lookup = LookupMode.Adaptive }), null),
            (selection.Build(enabled), 2)
        };
        var e = world.GetEntity(32);
        foreach (var (query, _) in cases) query.Refresh();
        world.Remove(e, dense);
        foreach (var (query, _) in cases) Check(query.Refresh().Count == 63);
        world.Set(e, dense, 32);
        world.Set(e, paged, 71);
        world.Set(e, compact, -71);
        foreach (var (query, copies) in cases)
        {
            var current = query.Refresh();
            if (copies.HasValue) Check(query.LastRefresh.ColumnsCopied == copies.Value);
            Check(current.TryGet(e, dense, out int n) && n == 32);
            Check(current.TryGet(e, paged, out n) && n == 71);
            Check(current.TryGet(e, compact, out n) && n == -71);
        }
    }

    private readonly record struct Wide(long A, long B, long C);

    private static void PagedHistory(IdStorageMode storage, int gap, bool share)
    {
        const int size = 147;
        var world = World.CreateDense(size, 64, pageGenerations: true);
        var bytes = world.ImportDense<byte>("字节", Enumerable.Range(0, size).Select(i => (byte)i).ToArray(), 8);
        var wide = world.ImportDense<Wide>("宽值", Enumerable.Range(0, size).Select(i => new Wide(i, -i, i)).ToArray(), 8);
        var floats = world.ImportDense<float>("位型", new float[size], 16);
        var filter = world.ImportDense<int>("筛选", new int[size]);
        var query = world.Select(bytes, wide, floats, filter).Project(bytes, wide, floats).Build(new()
        {
            IdStorage = storage, Refresh = RefreshMode.Incremental, ReusePreviousLayout = true, ShareSourcePages = share
        });
        int block = gap / 64;
        var hidden = world.GetEntity(gap);
        var alternate = world.GetEntity(gap + 1);
        var last = world.GetEntity(Math.Min(size, (block + 1) * 64) - 1);
        Snapshot Move(Entity fill, Entity remove)
        {
            world.Set(fill, filter, 0);
            world.Remove(remove, filter);
            return query.Refresh();
        }
        world.Remove(hidden, filter);
        var original = query.Refresh();
        var shifted = Move(hidden, alternate);
        Check(shifted.TryGet(hidden, bytes, out byte b) && b == gap && !shifted.TryGet(alternate, bytes, out _));
        world.Set(hidden, bytes, byte.MaxValue);
        world.Set(hidden, wide, new Wide(-1, -2, -3));
        var restored = Move(alternate, hidden);
        Check(query.LastRefresh.ColumnsCopied == 0);
        Check(restored.GetBlock(block).Read(bytes) == original.GetBlock(block).Read(bytes));
        Check(restored.GetBlock(block).Read(wide) == original.GetBlock(block).Read(wide));
        Check(!restored.TryGet(hidden, bytes, out _) && shifted.TryGet(hidden, bytes, out b) && b == gap);
        for (int row = 0; row < restored.GetBlock(block).Count; row++)
        {
            int id = restored.GetBlock(block).GetId(row);
            Check(restored.GetBlock(block).Read(bytes)[row] == id);
            Check(restored.GetBlock(block).Read(wide)[row] == new Wide(id, -id, id));
        }

        // 只改最后一页的保留行，历史值比较必须覆盖末段和结构末字段。
        Move(hidden, alternate);
        world.Set(last, wide, new Wide(last.Id, -last.Id, -1));
        world.Set(last, floats, -0f);
        var changed = Move(alternate, hidden);
        Check(query.LastRefresh.ColumnsCopied == 2);
        Check(changed.TryGet(last, wide, out var v) && v.C == -1);
        Check(changed.TryGet(last, floats, out float f) && BitConverter.SingleToInt32Bits(f) == int.MinValue);
        Check(original.TryGet(last, floats, out f) && BitConverter.SingleToInt32Bits(f) == 0);
        foreach (int bits in new[] { 0x7fc00001, 0x7fc00002 })
        {
            Move(hidden, alternate);
            world.Set(last, floats, BitConverter.Int32BitsToSingle(bits));
            var current = Move(alternate, hidden);
            Check(query.LastRefresh.ColumnsCopied == 1);
            Check(current.TryGet(last, floats, out f) && BitConverter.SingleToInt32Bits(f) == bits);
        }

        Move(hidden, alternate);
        world.Destroy(last);
        var replacement = world.Create(last.Id);
        world.Set(replacement, bytes, (byte)last.Id);
        world.Set(replacement, wide, new Wide(last.Id, -last.Id, -1));
        world.Set(replacement, floats, BitConverter.Int32BitsToSingle(0x7fc00002));
        world.Set(replacement, filter, 0);
        var rebuilt = Move(alternate, hidden);
        Check(query.LastRefresh.ColumnsCopied == 3 && !rebuilt.TryGet(last, bytes, out _));
        Check(rebuilt.TryGet(replacement, bytes, out b) && b == last.Id && !original.TryGet(replacement, bytes, out _));
    }

    private static void PreferCurrentPage()
    {
        var world = World.CreateDense(64, 64);
        var values = world.ImportDense<int>("小页", new int[64], 16);
        var filter = world.Register<int>("筛选");
        for (int i = 16; i < 32; i++) world.Set(world.GetEntity(i), filter, 1);
        var query = world.Select(values, filter).Project(values).Build(new()
        {
            ShareSourcePages = true, Refresh = RefreshMode.Incremental, ReusePreviousLayout = true
        });
        var first = query.Refresh();
        var e = world.GetEntity(23);
        world.Remove(e, filter);
        query.Refresh();
        world.Set(e, values, 1);
        world.Set(e, values, 0);
        world.Set(e, filter, 1);
        var restored = query.Refresh();
        Check(query.LastRefresh.ColumnsCopied == 0 && restored.GetBlock(0).Read(values) != first.GetBlock(0).Read(values));
        world.Set(e, values, 2);
        Check(values.CopyOnWriteCount == 2 && restored.TryGet(e, values, out int n) && n == 0);
    }

    private static void MultipleGaps()
    {
        var world = World.CreateDense(64, 64);
        var values = world.ImportDense<int>("分页", Enumerable.Range(0, 64).ToArray(), 8);
        var query = world.Select(values).Build(new() { Refresh = RefreshMode.Incremental, ReusePreviousLayout = true });
        var e = world.GetEntity(11);
        world.Remove(e, values);
        world.Remove(world.GetEntity(37), values);
        query.Refresh();
        world.Set(e, values, 11);
        query.Refresh();
        world.Remove(e, values);
        var restored = query.Refresh();
        Check(query.LastRefresh.ColumnsCopied == 1 && restored.Count == 62);
        Check(restored.GetBlock(0).Ids.SequenceEqual(restored.GetBlock(0).Read(values)));
    }

    private static void AdaptiveReset()
    {
        var world = World.CreateDense(192, 64);
        var values = world.Import<int>("值", Enumerable.Range(0, 192)
            .Select(i => new ComponentEntry<int>(i, i)).ToArray());
        var query = world.Select(values).Build(new()
        {
            Refresh = RefreshMode.Adaptive, RebuildThreshold = 0.5, ReusePreviousLayout = true
        });
        var target = world.GetEntity(31);
        query.Refresh();
        world.Remove(target, values);
        query.Refresh();
        world.Set(target, values, 31);
        query.Refresh();
        Check(!query.LastRefresh.FullRebuild && query.LastRefresh.ColumnsCopied == 0);

        // 只改另外两块触发全量重建。首块再次出现相同缺口时，旧历史应已清空。
        world.Remove(world.GetEntity(64), values);
        world.Remove(world.GetEntity(128), values);
        Check(query.Refresh().Count == 190 && query.LastRefresh.FullRebuild);
        world.Remove(target, values);
        Check(query.Refresh().Count == 189 && query.LastRefresh == new RefreshStats(1, 1, 2, false));
        world.Set(target, values, 31);
        Check(query.Refresh().Count == 190 && query.LastRefresh == new RefreshStats(1, 0, 2, false));
    }

    private static void ConcurrentReaders()
    {
        var world = World.CreateDense(64, 64);
        var values = world.Import<int>("值", Enumerable.Range(0, 64)
            .Select(i => new ComponentEntry<int>(i, i)).ToArray());
        var query = world.Select(values).Build(new() { Refresh = RefreshMode.Incremental, ReusePreviousLayout = true });
        var target = world.GetEntity(31);
        var full = query.Refresh();
        world.Remove(target, values);
        var missing = query.Refresh();
        const int rounds = 32;
        using var barrier = new Barrier(3);
        void Sync() => Check(barrier.SignalAndWait(TimeSpan.FromSeconds(5)));
        void Read(Snapshot held, bool hasTarget)
        {
            for (int i = 0; i < rounds; i++)
            {
                Sync();
                Check(held.TryGet(target, values, out int n) == hasTarget && (!hasTarget || n == 31));
                var block = held.GetBlock(0);
                Check(block.Count == (hasTarget ? 64 : 63) && block.Read(values).SequenceEqual(block.Ids));
            }
        }
        var first = Task.Run(() => Read(full, true));
        var second = Task.Run(() => Read(missing, false));
        for (int i = 0; i < rounds; i++)
        {
            Sync();
            if (i % 2 == 0) world.Set(target, values, 31);
            else world.Remove(target, values);
            int expected = i < 2 ? 32 : -i - 1;
            world.Set(world.GetEntity(32), values, expected);
            Check(query.Refresh().TryGet(world.GetEntity(32), values, out int n) && n == expected);
        }
        Task.WhenAll(first, second).GetAwaiter().GetResult();
    }

    private static void NonPowerOfTwo()
    {
        const int width = 192;
        var world = World.CreateDense(300 * width + 1, width);
        var values = world.Register<int>("值");
        var query = world.Select(values).Build(new() { Refresh = RefreshMode.Incremental });
        var counter = world.Select(values).BuildCounter();
        Check(query.Refresh().Count == 0 && counter.CountMatches() == 0);
        for (int i = 0; i <= 300; i++) world.Set(world.GetEntity(i * width), values, -i);
        var held = query.Refresh();
        Check(held.Count == 301 && counter.CountMatches() == 301);
        var left = world.GetEntity(299 * width - 1);
        var right = world.GetEntity(299 * width);
        world.Set(left, values, 42);
        world.Set(right, values, 43);
        var latest = query.Refresh();
        Check(query.LastRefresh.BlocksBuilt == 2 && counter.CountMatches() == 302);
        Check(latest.TryGet(left, values, out int n) && n == 42 && latest.TryGet(right, values, out n) && n == 43);
        Check(!held.TryGet(left, values, out _) && held.TryGet(right, values, out n) && n == -299);
    }
}
