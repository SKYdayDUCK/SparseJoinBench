using System.Runtime.CompilerServices;
using SparseJoin;

internal static class ImplicitIdTests
{
    internal static void Run()
    {
        Check(new QueryOptions() is { IdStorage: IdStorageMode.Contiguous, Lookup: LookupMode.Adaptive });
        foreach (var lookup in Enum.GetValues<LookupMode>())
        {
            Ranges(lookup, IdStorageMode.FullBlocks, 64, 147, [(0, 64), (64, 64), (128, 19)]);
            Ranges(lookup, IdStorageMode.Contiguous, 512, 1227, [(181, 91), (641, 1), (1150, 75)]);
        }
        ShiftedRanges();
        LayoutChanges();
        ConcurrentExpansion();
    }

    private static void Check(bool ok, [CallerLineNumber] int line = 0)
    {
        if (!ok) throw new InvalidOperationException($"隐式编号校验失败，第 {line} 行");
    }

    private static void RejectOutOfRange(Action read)
    {
        try { read(); }
        catch (ArgumentOutOfRangeException) { return; }
        throw new InvalidOperationException("未拒绝越界参数");
    }

    private static void Ranges(LookupMode lookup, IdStorageMode storage, int width, int size,
        (int Start, int Count)[] ranges)
    {
        var world = World.CreateDense(size, width);
        int[] xs = Enumerable.Range(0, size).Select(i => i % 3 == 0 ? int.MinValue : int.MaxValue).ToArray();
        int[] ys = Enumerable.Range(0, size).Select(i => i % 5 == 0 ? int.MaxValue : int.MinValue).ToArray();
        var x = world.ImportDense<int>("同页", xs, 64);
        var y = world.ImportDense<int>("跨页", ys, 32);
        var z = world.ImportCompact<int>("紧凑", Enumerable.Range(0, size)
            .Select(i => new ComponentEntry<int>(i, int.MinValue + i)).ToArray());
        var selection = world.Select(x, y, z);
        if (storage == IdStorageMode.Contiguous)
        {
            var filter = world.Register<int>("区间");
            foreach (var (start, count) in ranges)
                for (int id = start; id < start + count; id++) world.Set(world.GetEntity(id), filter, 1);
            selection = world.Select(x, y, z, filter).Project(x, y, z);
            var fullOnly = selection.Build(new() { IdStorage = IdStorageMode.FullBlocks, Lookup = LookupMode.Dense });
            Check(fullOnly.Refresh().IndexBytes > 0);
        }
        var query = selection.Build(new()
        {
            IdStorage = storage, Lookup = lookup, Refresh = RefreshMode.Full,
            ShareSourcePages = true, ShareGenerationVectors = true
        });
        var snapshot = query.Refresh();
        Check(snapshot.Count == ranges.Sum(r => r.Count) && snapshot.IndexBytes == 0);
        // 两个整块复制跨页列，尾块恰好也是该列的短尾页。紧凑列每块都复制。
        if (storage == IdStorageMode.FullBlocks) Check(query.LastRefresh.ColumnsCopied == 5);
        for (int b = 0; b < snapshot.BlockCount; b++)
        {
            var block = snapshot.GetBlock(b);
            var (start, count) = ranges[b];
            Check(block.Count == count);
            Check(block.TryGetIdRange(out int first) && first == start);
            if (start > b * width) Check(!snapshot.TryGet(world.GetEntity(start - 1), x, out _));
            if (start + count < Math.Min(size, (b + 1) * width))
                Check(!snapshot.TryGet(world.GetEntity(start + count), x, out _));
            long expected = 0;
            for (int row = 0; row < block.Count; row++)
            {
                int id = start + row;
                var entity = world.GetEntity(id);
                Check(block.GetId(row) == id && block.GetEntity(row) == entity);
                Check(snapshot.TryGet(entity, z, out int value) && value == int.MinValue + id);
                expected = unchecked(expected + (long)xs[id] * ys[id] + value + id + 1);
            }
            RejectOutOfRange(() => block.GetId(-1));
            RejectOutOfRange(() => block.GetId(block.Count));
            RejectOutOfRange(() => block.GetEntity(block.Count));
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

    private static void ShiftedRanges()
    {
        var world = World.CreateDense(256, 256, pageGenerations: true);
        var values = world.ImportDense<int>("值", Enumerable.Range(0, 256).ToArray());
        var filter = world.Register<int>("筛选");
        for (int id = 126; id < 195; id++) world.Set(world.GetEntity(id), filter, 1);
        var query = world.Select(values, filter).Project(values).Build(new()
        {
            IdStorage = IdStorageMode.Contiguous, Lookup = LookupMode.Dense,
            Refresh = RefreshMode.Incremental, ReusePreviousLayout = true, ShareGenerationVectors = true
        });
        var left = query.Refresh();
        var first = world.GetEntity(126);
        var last = world.GetEntity(195);
        var target = world.GetEntity(154);
        world.Remove(first, filter);
        world.Set(last, filter, 1);
        var right = query.Refresh();
        Check(right.GetBlock(0).TryGetIdRange(out int start) && start == 127);
        Check(!right.TryGet(first, values, out _) && right.TryGet(last, values, out int n) && n == 195);

        // 同为 69 行，带缺口的布局既不等于上一版，也不等于历史中的左侧区间。
        world.Remove(target, filter);
        world.Set(first, filter, 1);
        var gap = query.Refresh();
        var block = gap.GetBlock(0);
        Check(block.Count == 69 && !block.TryGetIdRange(out start) && start == 0);
        Check(block.GetId(27) == 153 && block.GetId(28) == 155 && !gap.TryGet(target, values, out _));
        Check(gap.TryGet(first, values, out n) && n == 126 && gap.TryGet(last, values, out n) && n == 195);

        // 代次未变时应取回起点为 127 的历史投影，不能沿用刚才的等长缺口列。
        world.Remove(first, filter);
        world.Set(target, filter, 1);
        var reused = query.Refresh();
        Check(query.LastRefresh == new RefreshStats(1, 0, 0, false));
        Check(reused.GetBlock(0).Read(values) == right.GetBlock(0).Read(values));
        Check(!reused.TryGet(first, values, out _) && reused.TryGet(target, values, out n) && n == 154);
        world.Remove(target, filter);
        world.Set(first, filter, 1);
        query.Refresh();

        // 恢复原区间时先改变历史行的代次，再在连续布局不变时重建同一编号。
        Entity Replace(Entity prior, int value)
        {
            world.Destroy(prior);
            var current = world.Create(prior.Id);
            world.Set(current, values, value);
            world.Set(current, filter, 1);
            return current;
        }
        world.Remove(first, filter);
        var second = Replace(target, -2);
        var restored = query.Refresh();
        var third = Replace(second, -3);
        var latest = query.Refresh();
        Check(restored.GetBlock(0).GetEntity(27) == second && !restored.TryGet(target, values, out _));
        Check(restored.TryGet(second, values, out n) && n == -2 && !restored.TryGet(third, values, out _));
        Check(latest.GetBlock(0).GetEntity(27) == third && !latest.TryGet(second, values, out _));
        Check(latest.TryGet(third, values, out n) && n == -3);
        Check(left.TryGet(first, values, out n) && n == 126 && !left.TryGet(last, values, out _));
        Check(right.TryGet(target, values, out n) && n == 154 && !right.TryGet(second, values, out _));
    }

    private static void LayoutChanges()
    {
        var world = World.CreateDense(129, 64, pageGenerations: true);
        var x = world.ImportDense<int>("值", Enumerable.Range(0, 129).ToArray(), 64);
        var filter = world.ImportDense<int>("筛选", new int[129]);
        var selection = world.Select(x, filter).Project(x);
        RejectOutOfRange(() => selection.Build(new() { IdStorage = (IdStorageMode)99 }));
        var defaults = selection.Build().Refresh();
        Check(defaults.GetBlock(0).Generations.Overlaps(defaults.GetBlock(1).Generations));
        var separate = selection.Build(new() { IdStorage = IdStorageMode.Explicit, ShareGenerationVectors = false }).Refresh();
        Check(!separate.GetBlock(0).Generations.Overlaps(separate.GetBlock(1).Generations));
        var explicitBlock = separate.GetBlock(1);
        Check(explicitBlock.TryGetIdRange(out int start) && start == 64 && explicitBlock.GetId(63) == 127);
        var query = selection.Build(new()
        {
            IdStorage = IdStorageMode.FullBlocks, Lookup = LookupMode.Adaptive, Refresh = RefreshMode.Incremental,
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
        RejectOutOfRange(() => empty.GetId(0));
    }

    private static void ConcurrentExpansion()
    {
        const int size = 4096;
        var world = World.CreateDense(size, size);
        var x = world.ImportDense<int>("值", Enumerable.Range(0, size).ToArray(), size);
        var query = world.Select(x).Build(new() { IdStorage = IdStorageMode.FullBlocks, ShareSourcePages = true });
        var held = query.Refresh();
        var block = held.GetBlock(0);
        var target = world.GetEntity(size / 2);
        using var barrier = new Barrier(5);
        void Sync() => Check(barrier.SignalAndWait(TimeSpan.FromSeconds(10)));
        long Read()
        {
            // 在独立快照上预热，计量窗口只覆盖共享块的首次读取。
            var warm = world.Select(x).Build().Refresh().GetBlock(0);
            Check(warm.Ids.Length == size);
            _ = GC.GetAllocatedBytesForCurrentThread();
            Sync();
            long before = GC.GetAllocatedBytesForCurrentThread();
            var ids = block.Ids;
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Sync();
            Check(ids == block.Ids && ids.Length == size && ids.SequenceEqual(block.Read(x)));
            Check(held.TryGet(target, x, out int n) && n == target.Id);
            return allocated;
        }
        var readers = Enumerable.Range(0, 4).Select(_ => Task.Run(Read)).ToArray();
        Sync();
        world.Remove(target, x);
        var latest = query.Refresh();
        Sync();
        long totalAllocated = Task.WhenAll(readers).GetAwaiter().GetResult().Sum();
        Check(totalAllocated >= size * sizeof(int) && totalAllocated < 2 * size * sizeof(int));
        Check(latest.Count == size - 1 && !latest.TryGet(target, x, out _));
        Check(latest.GetBlock(0).GetId(target.Id) == target.Id + 1);
    }
}
