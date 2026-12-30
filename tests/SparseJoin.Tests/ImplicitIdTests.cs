using System.Runtime.CompilerServices;
using SparseJoin;

internal static class ImplicitIdTests
{
    internal static void Run()
    {
        Check(!new QueryOptions().ImplicitFullBlockIds);
        foreach (var lookup in Enum.GetValues<LookupMode>()) FullAndTail(lookup);
        LayoutChanges();
        ConcurrentExpansion();
    }

    private static void Check(bool ok, [CallerLineNumber] int line = 0)
    {
        if (!ok) throw new InvalidOperationException($"隐式编号校验失败，第 {line} 行");
    }

    private static void RejectRow(Action read)
    {
        try { read(); }
        catch (ArgumentOutOfRangeException) { return; }
        throw new InvalidOperationException("未拒绝越界行号");
    }

    private static void FullAndTail(LookupMode lookup)
    {
        const int size = 2 * 64 + 19;
        var world = World.CreateDense(size, 64);
        int[] xs = Enumerable.Range(0, size).Select(i => i % 3 == 0 ? int.MinValue : int.MaxValue).ToArray();
        int[] ys = Enumerable.Range(0, size).Select(i => i % 5 == 0 ? int.MaxValue : int.MinValue).ToArray();
        var x = world.ImportDense<int>("同页", xs, 64);
        var y = world.ImportDense<int>("跨页", ys, 32);
        var z = world.ImportCompact<int>("紧凑", Enumerable.Range(0, size)
            .Select(i => new ComponentEntry<int>(i, int.MinValue + i)).ToArray());
        var query = world.Select(x, y, z).Build(new()
        {
            ImplicitFullBlockIds = true, Lookup = lookup, Refresh = RefreshMode.Full,
            ShareSourcePages = true, ShareGenerationVectors = true
        });
        var snapshot = query.Refresh();
        // 两个整块复制跨页列，尾块恰好也是该列的短尾页。紧凑列每块都复制。
        Check(snapshot.Count == size && snapshot.IndexBytes == 0 && query.LastRefresh.ColumnsCopied == 5);
        for (int b = 0; b < snapshot.BlockCount; b++)
        {
            var block = snapshot.GetBlock(b);
            int start = b * 64;
            Check(block.Count == Math.Min(64, size - start));
            Check(block.TryGetIdRange(out int first) && first == start);
            long expected = 0;
            for (int row = 0; row < block.Count; row++)
            {
                int id = start + row;
                var entity = world.GetEntity(id);
                Check(block.GetId(row) == id && block.GetEntity(row) == entity);
                Check(snapshot.TryGet(entity, z, out int value) && value == int.MinValue + id);
                expected = unchecked(expected + (long)xs[id] * ys[id] + value + id + 1);
            }
            RejectRow(() => block.GetId(-1));
            RejectRow(() => block.GetId(block.Count));
            RejectRow(() => block.GetEntity(block.Count));
            Check(Int32Kernels.Checksum(block, x, y, z, simd: false) == expected);
            Check(Int32Kernels.Checksum(block, x, y, z, simd: true) == expected);
            Check(Int32Wide.Checksum(block, x, y, z) == expected);

            // 上述读取均不得提前展开 ID，仅在首次请求兼容视图时分配数组。
            long before = GC.GetAllocatedBytesForCurrentThread();
            var ids = block.Ids;
            Check(GC.GetAllocatedBytesForCurrentThread() - before >= block.Count * sizeof(int));
            Check(ids == block.Ids && ids.SequenceEqual(Enumerable.Range(start, block.Count).ToArray()));
        }
    }

    private static void LayoutChanges()
    {
        var world = World.CreateDense(129, 64, pageGenerations: true);
        var x = world.ImportDense<int>("值", Enumerable.Range(0, 129).ToArray(), 64);
        var filter = world.ImportDense<int>("筛选", new int[129]);
        var selection = world.Select(x, filter).Project(x);
        var explicitBlock = selection.Build().Refresh().GetBlock(1);
        Check(explicitBlock.TryGetIdRange(out int start) && start == 64 && explicitBlock.GetId(63) == 127);
        var query = selection.Build(new()
        {
            ImplicitFullBlockIds = true, Lookup = LookupMode.Adaptive, Refresh = RefreshMode.Incremental,
            ShareSourcePages = true, ReuseUnchangedPages = true, ReusePreviousLayout = true,
            ShareGenerationVectors = true
        });
        var sum = new IncrementalSum(block => Int32Wide.Checksum(block, x, x, x));
        var original = query.Refresh();
        var target = world.GetEntity(95);
        long total = Enumerable.Range(0, 129).Sum(i => (long)i * i + 2 * i + 1);
        Check(sum.Sum(original) == total);
        world.Set(target, x, 95);
        var same = query.Refresh();
        Check(same.Version == world.Version && sum.Sum(same) == total && sum.LastRecomputedBlocks == 0);
        world.Remove(target, filter);
        var missing = query.Refresh();
        var gap = missing.GetBlock(1);
        Check(!gap.TryGetIdRange(out start) && start == 0 && gap.GetId(30) == 94 && gap.GetId(31) == 96);
        Check(!missing.TryGet(target, x, out _) && sum.Sum(missing) == total - 96 * 96 && sum.LastRecomputedBlocks == 1);
        world.Set(target, filter, 0);
        var restored = query.Refresh();
        Check(restored.GetBlock(1).TryGetIdRange(out start) && start == 64 && sum.Sum(restored) == total);
        world.Remove(target, filter);
        Check(query.Refresh().GetBlock(1).GetId(31) == 96 && query.LastRefresh.ColumnsCopied == 0);
        world.Destroy(target);
        var replacement = world.Create(95);
        world.Set(replacement, x, -7);
        world.Set(replacement, filter, 0);
        var latest = query.Refresh();
        Check(latest.GetBlock(1).GetEntity(31) == replacement && !latest.TryGet(target, x, out _));
        Check(latest.TryGet(replacement, x, out int n) && n == -7 && sum.Sum(latest) == total - 96 * 96 + 138);
        Check(original.TryGet(target, x, out n) && n == 95 && !original.TryGet(replacement, x, out _));
        world.Remove(world.GetEntity(64), x);
        world.Remove(world.GetEntity(128), x);
        var partial = query.Refresh();
        Check(partial.GetBlock(1).TryGetIdRange(out start) && start == 65);
        var empty = partial.GetBlock(2);
        Check(!empty.TryGetIdRange(out start) && start == 0);
        RejectRow(() => empty.GetId(0));
    }

    private static void ConcurrentExpansion()
    {
        const int size = 4096;
        var world = World.CreateDense(size, size);
        var x = world.ImportDense<int>("值", Enumerable.Range(0, size).ToArray(), size);
        var query = world.Select(x).Build(new() { ImplicitFullBlockIds = true, ShareSourcePages = true });
        var held = query.Refresh();
        var block = held.GetBlock(0);
        var target = world.GetEntity(size / 2);
        using var barrier = new Barrier(5);
        void Sync() => Check(barrier.SignalAndWait(TimeSpan.FromSeconds(10)));
        void Read()
        {
            Sync();
            var ids = block.Ids;
            Sync();
            Check(ids == block.Ids && ids.Length == size && ids.SequenceEqual(block.Read(x)));
            Check(held.TryGet(target, x, out int n) && n == target.Id);
        }
        var readers = Enumerable.Range(0, 4).Select(_ => Task.Run(Read)).ToArray();
        Sync();
        world.Remove(target, x);
        var latest = query.Refresh();
        Sync();
        Task.WhenAll(readers).GetAwaiter().GetResult();
        Check(latest.Count == size - 1 && !latest.TryGet(target, x, out _));
        Check(latest.GetBlock(0).GetId(target.Id) == target.Id + 1);
    }
}
