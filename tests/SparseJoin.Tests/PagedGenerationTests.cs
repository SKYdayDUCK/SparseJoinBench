using System.Runtime.CompilerServices;
using SparseJoin;

internal static class PagedGenerationTests
{
    private static void Check(bool ok, [CallerLineNumber] int line = 0)
    {
        if (!ok) throw new InvalidOperationException($"分页代次校验失败，第 {line} 行");
    }

    internal static void Run()
    {
        foreach (bool paged in new[] { false, true })
        {
            int[][] batches = [[63], [0, 63, 64, 191, 192, 383, 384, 400], [63, 192, 400]];
            Trace(401, 192, paged, new()
            {
                Refresh = RefreshMode.Incremental, ReusePreviousLayout = true,
                ShareGenerationVectors = true, Lookup = LookupMode.Adaptive
            }, batches);
            Trace(401, 192, paged, new() { Refresh = RefreshMode.Full, ShareGenerationVectors = true }, batches);
            Trace(135, 64, paged, new() { Refresh = RefreshMode.Incremental },
                [[64], [0, 63, 64, 128, 134]]);
            Trace(17, 192, paged, new() { Refresh = RefreshMode.Incremental, ReusePreviousLayout = true },
                [[0], [0, 8, 16]]);
            // 跨过变更日志的块数门槛。末块仅一行，恢复后行和值都相同，只有代次改变。
            const int last = 33 * 64;
            Trace(last + 1, 64, paged, new()
            {
                Refresh = RefreshMode.Incremental, Lookup = LookupMode.Rank, ReusePreviousLayout = true
            }, [[64, last], [64, last]], journalTrace: true);
        }
    }

    private static void Trace(int capacity, int width, bool paged, QueryOptions options, int[][] batches,
        bool journalTrace = false)
    {
        var world = World.CreateDense(capacity, width, pageGenerations: paged);
        var baseline = World.CreateDense(capacity, width);
        Check(world.Capacity == capacity && world.BlockSize == width && world.Version == capacity);
        var initial = Enumerable.Range(0, capacity).ToArray();
        var values = world.ImportDense<int>("值", initial);
        var reference = baseline.ImportDense<int>("值", initial);
        var query = world.Select(values).Build(options);
        var full = baseline.Select(reference).Build(new() { Refresh = RefreshMode.Full });
        long version = capacity + 1;

        Snapshot Refresh()
        {
            var result = query.Refresh();
            var expected = full.Refresh();
            Check(world.Version == version && result.Version == version && expected.Version == version);
            Check(result.Count == expected.Count && result.BlockCount == expected.BlockCount);
            for (int i = 0; i < result.BlockCount; i++)
            {
                var block = result.GetBlock(i);
                var other = expected.GetBlock(i);
                Check(block.Ids.SequenceEqual(other.Ids) && block.Generations.SequenceEqual(other.Generations));
                Check(block.Read(values).SequenceEqual(other.Read(reference)));
                for (int row = 0; row < block.Count; row++)
                    Check(block.GetEntity(row) == world.GetEntity(block.Ids[row]));
            }
            return result;
        }

        var first = Refresh();
        var foreign = baseline.GetEntity(0);
        Check(!world.IsAlive(foreign) && !world.TryGet(foreign, values, out _) && !first.TryGet(foreign, values, out _));
        try { world.Destroy(foreign); throw new InvalidOperationException("误接受其他世界的实体"); }
        catch (ArgumentException) { }

        var current = first;
        var neighbor = world.GetEntity(1);
        foreach (int[] ids in batches)
        {
            var prior = current;
            var old = ids.Select(world.GetEntity).ToArray();
            foreach (var entity in old)
            {
                world.Destroy(entity);
                baseline.Destroy(baseline.GetEntity(entity.Id));
                version++;
                Check(!world.IsAlive(entity) && world.Version == version);
            }
            // 最后一批跳过中间刷新，让相邻快照拥有完全相同的 ID 序列。
            var missing = ids == batches[^1] ? null : Refresh();
            if (missing != null) Check(missing.Count == capacity - ids.Length);
            foreach (var entity in old)
            {
                int id = entity.Id;
                var replacement = world.Create(id);
                var other = baseline.Create(id);
                version++;
                Check(world.Version == version && replacement.Generation == entity.Generation + 1);
                Check(!world.TryGet(replacement, values, out _));
                int value = journalTrace ? id : id + (int)replacement.Generation;
                world.Set(replacement, values, value);
                baseline.Set(other, reference, value);
                version++;
            }
            // 恢复相同的 ID 布局，历史快照中的旧代仍必须与当前代隔离。
            current = Refresh();
            Check(world.IsAlive(neighbor) && current.TryGet(neighbor, values, out int n) && n == 1);
            foreach (var entity in old)
            {
                int id = entity.Id;
                var next = world.GetEntity(id);
                Check(!world.IsAlive(entity) && !world.TryGet(entity, values, out _));
                Check(!current.TryGet(entity, values, out _) && current.TryGet(next, values, out n)
                    && n == (journalTrace ? id : id + (int)next.Generation));
                if (missing != null)
                    Check(!missing.TryGet(entity, values, out _) && !missing.TryGet(next, values, out _));
                Check(prior.TryGet(entity, values, out _) && !prior.TryGet(next, values, out _));
                var original = first.GetBlock(id / width).GetEntity(id % width);
                Check(original.Generation == 1 && first.TryGet(original, values, out n) && n == id);
            }
        }

        if (!journalTrace) return;
        // 第 1 块保留第三代的 64 号实体，只切换两个组件，第二次缺口应命中历史行。
        var survivor = world.GetEntity(64);
        int[] gaps = [71, 112];
        Snapshot RemoveComponents()
        {
            foreach (int id in gaps)
            {
                Check(world.Remove(world.GetEntity(id), values));
                Check(baseline.Remove(baseline.GetEntity(id), reference));
                version++;
            }
            return Refresh();
        }

        var sparse = RemoveComponents();
        foreach (int id in gaps)
        {
            world.Set(world.GetEntity(id), values, -id);
            baseline.Set(baseline.GetEntity(id), reference, -id);
            version++;
        }
        var restored = Refresh();
        var again = RemoveComponents();
        Check(again.GetBlock(1).Ids.Overlaps(sparse.GetBlock(1).Ids));
        Check(survivor.Generation == 3 && again.TryGet(survivor, values, out int value64) && value64 == 64);
        foreach (int id in gaps)
        {
            var entity = world.GetEntity(id);
            Check(!sparse.TryGet(entity, values, out _) && !again.TryGet(entity, values, out _));
            Check(current.TryGet(entity, values, out int originalValue) && originalValue == id);
            Check(restored.TryGet(entity, values, out int restoredValue) && restoredValue == -id);
        }
    }
}
