using System.Runtime.CompilerServices;
using SparseJoin;

internal static class DenseImportTests
{
    private static void Check(bool ok, [CallerLineNumber] int line = 0)
    {
        if (!ok) throw new InvalidOperationException($"全列导入校验失败，第 {line} 行");
    }

    private static void Reject<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"预期异常 {typeof(T).Name}");
    }

    internal static void Run()
    {
        Validation();
        foreach (bool persistent in new[] { true, false }) Import(persistent);
        SharedPages();
        SameBits();
        ReuseUnchangedPages();
        PageReuseFallbacks();
        SharedLayoutHistory();
        Fallbacks();
        PageSlices();
        ConcurrentReader();
    }

    private static void Validation()
    {
        var w = World.CreateDense(65, 64);
        var entity = w.GetEntity(64);
        var existing = w.Register<int>("原列");
        w.Set(entity, existing, 1);
        var query = w.Select(existing).Build();
        var held = query.Refresh();
        long version = w.Version;
        var data = new int[w.Capacity];
        Reject<ArgumentException>(() => w.ImportDense<int>("", data));
        Reject<ArgumentException>(() => w.ImportDense<int>("短", data.AsSpan(1)));
        Reject<ArgumentException>(() => w.ImportDense<int>("长", new int[66]));
        Reject<ArgumentOutOfRangeException>(() => w.ImportDense<int>("页宽", data, 3));
        Reject<ArgumentOutOfRangeException>(() => w.InitializeDense<int>("页宽", (_, _) => { }, -1));
        Reject<ArgumentNullException>(() => w.InitializeDense<int>("空函数", null!));
        Reject<ArithmeticException>(() => w.InitializeDense<int>("中途失败", (first, span) =>
        {
            if (first == 64) throw new ArithmeticException();
            span.Fill(7);
        }, 64));
        Check(w.Version == version && ReferenceEquals(query.Refresh(), held));
        int invocations = 0;
        var zero = w.InitializeDense<int>("连续", (first, span) =>
        {
            Check(first == 0 && span.Length == w.Capacity);
            invocations++;
        });
        Check(invocations == 1 && w.TryGet(entity, zero, out int initial) && initial == 0);
        Check(ReferenceEquals(query.Refresh(), held) && held.Version == version);
        version = w.Version;

        // 注册空列没有版本变化，外层仍不能占用已由内层注册的列槽。
        Column<int>? inner = null;
        Reject<InvalidOperationException>(() => w.InitializeDense<int>("外层", (_, _) =>
            inner = w.Register<int>("内层")));
        Check(w.Version == version && inner != null);
        w.Set(entity, inner!, 42);
        Check(w.Select(inner!).Build().Refresh().TryGet(entity, inner!, out int n) && n == 42);
        version = w.Version;
        Reject<InvalidOperationException>(() => w.InitializeDense<int>("外层", (_, _) =>
            w.Set(entity, existing, 9)));
        Check(w.Version == version + 1 && query.Refresh().TryGet(entity, existing, out n) && n == 9);
        Check(held.TryGet(entity, existing, out n) && n == 1);

        w.Destroy(entity);
        version = w.Version;
        Reject<InvalidOperationException>(() => w.ImportDense<int>("缺实体", data));
        int calls = 0;
        Reject<InvalidOperationException>(() => w.InitializeDense<int>("缺实体", (_, _) => calls++));
        Reject<ArgumentNullException>(() => w.TryRemoveCurrent<int>(0, null!));
        Reject<ArgumentException>(() => w.TryRemoveCurrent(0, new World(1).Register<int>("外部")));
        foreach (int id in new[] { -1, 0, 64, 65 }) Check(!w.TryRemoveCurrent(id, existing));
        Check(calls == 0 && w.Version == version);
        var replacement = w.Create(entity.Id);
        var imported = w.ImportDense<int>("复用", data);
        var snapshot = w.Select(imported).Build().Refresh();
        Check(snapshot.TryGet(replacement, imported, out n) && n == 0 && !snapshot.TryGet(entity, imported, out _));
        Check(w.TryRemoveCurrent(entity.Id, imported) && !w.TryGet(replacement, imported, out _));
    }

    private static void Import(bool persistent)
    {
        var w = new World(131, 64, persistent);
        for (int i = 0; i < w.Capacity; i++) w.Create(i);
        var input = Enumerable.Range(0, w.Capacity).ToArray();
        var dense = w.ImportDense<int>("连续", input);
        var paged = w.ImportDense<int>("分页", input, 64);
        Array.Fill(input, -1);
        int next = 0;
        var initialized = w.InitializeDense<long>("初始化", (first, destination) =>
        {
            Check(first == next && destination.Length == Math.Min(64, w.Capacity - first));
            for (int i = 1; i < destination.Length; i++) destination[i] = -(first + i);
            next += destination.Length;
        }, 64);
        Check(next == w.Capacity && w.Version == w.Capacity + 3);
        var selection = w.Select(dense, paged, initialized);
        var ordinary = selection.Build(new() { ShareGenerationVectors = false });
        var snapshot = ordinary.Refresh();
        Check(ordinary.LastRefresh.ColumnsCopied == 9 && snapshot.Count == w.Capacity);
        Check(!snapshot.GetBlock(0).Generations.Overlaps(snapshot.GetBlock(1).Generations));
        for (int id = 0; id < w.Capacity; id++)
        {
            var entity = w.GetEntity(id);
            Check(snapshot.TryGet(entity, dense, out int x) && x == id);
            Check(snapshot.TryGet(entity, paged, out int y) && y == id);
            Check(snapshot.TryGet(entity, initialized, out long z) && z == (id % 64 == 0 ? 0 : -id));
        }
        var shared = selection.Build(new() { ShareSourcePages = true, ShareColumns = false, Refresh = RefreshMode.Full });
        Check(shared.CountMatches() == w.Capacity && shared.Refresh().GetBlock(2).Count == 3);
        Check(shared.LastRefresh.ColumnsCopied == 3);
        Check(ReferenceEquals(ordinary.Refresh(), snapshot));
    }

    private readonly record struct PublishAndAdd(Query Query) : IComponentUpdate<int>
    {
        public int Apply(int current)
        {
            Query.Refresh();
            return current + 1;
        }
    }

    private static void SharedPages()
    {
        var w = World.CreateDense(131, 64);
        var data = Enumerable.Range(0, w.Capacity).ToArray();
        var values = w.ImportDense<int>("值", data, 64);
        var options = new QueryOptions { ShareSourcePages = true, ShareGenerationVectors = true,
            Refresh = RefreshMode.Incremental };
        var query = w.Select(values).Build(options);
        var other = w.Select(values).Build(options);
        var first = query.Refresh();
        var second = other.Refresh();
        Check(query.LastRefresh.ColumnsCopied == 0 && other.LastRefresh.ColumnsCopied == 0);
        Check(first.GetBlock(2).Read(values).Overlaps(second.GetBlock(2).Read(values)));
        Check(first.GetBlock(0).Generations.Overlaps(first.GetBlock(1).Generations));
        var tail = w.GetEntity(130);
        w.Set(tail, values, 900);
        // 回调中刚发布的页在进入变换时尚未共享，写回前必须重新判断。
        Check(w.TryUpdateCurrent(tail.Id, values, new PublishAndAdd(query)));
        var during = query.Capture();
        Check(query.LastRefresh.ColumnsCopied == 0);
        Check(during.TryGet(tail, values, out int n) && n == 900);
        Check(query.Refresh().TryGet(tail, values, out n) && n == 901);
        Check(second.TryGet(tail, values, out n) && n == 130);

        var old = w.GetEntity(63);
        w.Destroy(old);
        var current = w.Create(63);
        w.Set(current, values, 123);
        var replaced = query.Refresh();
        Check(!replaced.TryGet(old, values, out _) && replaced.TryGet(current, values, out n) && n == 123);
        Check(first.TryGet(old, values, out n) && n == 63 && !first.TryGet(current, values, out _));
        Check(replaced.GetBlock(1).GetEntity(63) == w.GetEntity(127));
        Check(!replaced.GetBlock(0).Generations.Overlaps(replaced.GetBlock(1).Generations));

        long version = w.Version;
        for (int i = 64; i < 128; i++) Check(w.TryRemoveCurrent(i, values));
        Check(w.Version == version + 64 && values.AllocatedValueBytes == 67 * sizeof(int));
        Check(!w.TryRemoveCurrent(64, values) && w.Version == version + 64);
        Check(query.Refresh().GetBlock(1).Count == 0);
        for (int i = 64; i < 128; i++) w.Set(w.GetEntity(i), values, -i);
        var rebuilt = query.Refresh();
        Check(rebuilt.GetBlock(1).Read(values)[0] == -64 && query.LastRefresh.ColumnsCopied == 0);
        Check(first.GetBlock(1).Read(values).SequenceEqual(data.AsSpan(64, 64)));
        Check(other.Refresh().TryGet(current, values, out n) && n == 123);
        Check(second.GetBlock(1).Read(values).SequenceEqual(data.AsSpan(64, 64)));
    }

    private readonly struct Identity : IComponentUpdate<float>
    {
        public float Apply(float current) => current;
    }

    private static void SameBits()
    {
        var w = World.CreateDense(128, 64);
        var values = w.ImportDense<float>("位模式", new float[w.Capacity], 64);
        var query = w.Select(values).Build(new() { ShareSourcePages = true, Refresh = RefreshMode.Incremental });
        var target = w.GetEntity(95);
        int Bits(Snapshot snapshot)
        {
            Check(snapshot.TryGet(target, values, out float value));
            return BitConverter.SingleToInt32Bits(value);
        }

        var original = query.Refresh();
        long version = w.Version;
        w.Set(target, values, 0f);
        Check(w.Version == version + 1 && values.CopyOnWriteCount == 0);
        Check(w.TryUpdateCurrent(target.Id, values, new Identity()));
        Check(w.Version == version + 2 && values.CopyOnWriteCount == 0);
        Check(w.TryRemoveCurrent(target.Id, values));
        Check(!query.Refresh().TryGet(target, values, out _));
        w.Set(target, values, 0f);
        var restored = query.Refresh();
        Check(restored.Version == version + 4 && values.CopyOnWriteCount == 0);
        Check(restored.GetBlock(1).Read(values).Overlaps(original.GetBlock(1).Read(values)));

        w.Set(target, values, -0f);
        var negative = query.Refresh();
        Check(values.CopyOnWriteCount == 1 && Bits(negative) == int.MinValue);
        float nan = BitConverter.Int32BitsToSingle(0x7fc00001);
        w.Set(target, values, nan);
        var firstNaN = query.Refresh();
        Check(values.CopyOnWriteCount == 2);
        w.Set(target, values, nan);
        Check(values.CopyOnWriteCount == 2);
        w.Set(target, values, BitConverter.Int32BitsToSingle(0x7fc00002));
        Check(values.CopyOnWriteCount == 3 && Bits(query.Refresh()) == 0x7fc00002);
        Check(Bits(firstNaN) == 0x7fc00001 && Bits(negative) == int.MinValue);
        Check(Bits(original) == 0 && Bits(restored) == 0);
    }

    private static void ReuseUnchangedPages()
    {
        var w = World.CreateDense(131, 64);
        var x = w.InitializeDense<int>("数量", (_, page) => page.Fill(1), 64);
        var y = w.InitializeDense<int>("权重", (_, page) => page.Fill(2), 64);
        var query = w.Select(x, y).Build(new() { ShareSourcePages = true, ReuseUnchangedPages = true });
        var first = query.Refresh();
        var sum = new IncrementalSum(block =>
        {
            long result = 0;
            foreach (int value in block.Read(y)) result += value;
            return result;
        });
        Check(sum.Sum(first) == 262 && sum.LastRecomputedBlocks == 3);
        var head = w.GetEntity(0);
        var tail = w.GetEntity(130);
        w.Set(head, x, 1);
        w.Set(tail, x, 1);
        w.Set(tail, y, 2);
        var reused = query.Refresh();
        Check(reused.Version == w.Version && reused.Version == first.Version + 3);
        Check(ReferenceEquals(query.Capture(), reused) && ReferenceEquals(query.Refresh(), reused));
        Check(reused.Count == first.Count && reused.IndexBytes == first.IndexBytes);
        for (int i = 0; i < first.BlockCount; i++) Check(ReferenceEquals(first.GetBlock(i), reused.GetBlock(i)));
        Check(sum.Sum(reused) == 262 && sum.LastRecomputedBlocks == 0);
        w.Set(head, x, 1);
        query.Refresh();
        w.Set(tail, y, 2);
        var skipped = query.Refresh();
        Check(query.LastRefresh == new RefreshStats(0, 0, 3, false));
        Check(sum.Sum(skipped) == 262 && sum.LastRecomputedBlocks == 0);

        // 一个投影换页时整批回退，包括只写入同值的首块。
        w.Set(head, x, 1);
        w.Set(tail, x, 1);
        w.Set(tail, y, 9);
        var updated = query.Refresh();
        Check(query.LastRefresh == new RefreshStats(2, 0, 1, false));
        Check(!ReferenceEquals(updated.GetBlock(0), skipped.GetBlock(0)));
        Check(updated.TryGet(tail, y, out int n) && n == 9);
        Check(reused.TryGet(tail, y, out n) && n == 2 && first.GetBlock(2).Read(y)[2] == 2);
        Check(sum.Sum(updated) == 269 && sum.LastRecomputedBlocks == 2);
        Check(sum.Sum(first) == 262 && sum.LastRecomputedBlocks == 2);

        w.Destroy(head);
        var replacement = w.Create(head.Id);
        w.Set(replacement, x, 1);
        w.Set(replacement, y, 2);
        var rebuilt = query.Refresh();
        Check(!rebuilt.TryGet(head, x, out _) && rebuilt.TryGet(replacement, x, out n) && n == 1);
        Check(updated.TryGet(head, x, out _) && !updated.TryGet(replacement, x, out _));
    }

    private static void PageReuseFallbacks()
    {
        var w = World.CreateDense(128, 64);
        var x = w.ImportDense<int>("分页", new int[w.Capacity], 64);
        var dense = w.ImportDense<int>("连续", new int[w.Capacity]);
        var options = new QueryOptions { ShareSourcePages = true, ReuseUnchangedPages = true };
        foreach (var setting in new[] { new QueryOptions { ShareSourcePages = true },
                     options with { ShareColumns = false }, options with { ShareSourcePages = false },
                     options with { Refresh = RefreshMode.Full } })
        {
            var query = w.Select(x).Build(setting);
            var first = query.Refresh();
            w.Set(w.GetEntity(0), x, 0);
            Check(!ReferenceEquals(query.Refresh().GetBlock(0), first.GetBlock(0)));
            Check(query.LastRefresh.FullRebuild == (setting.Refresh == RefreshMode.Full));
        }
        var mixed = w.Select(x, dense).Build(options);
        mixed.Refresh();
        w.Set(w.GetEntity(0), x, 0);
        w.Set(w.GetEntity(64), dense, 0);
        mixed.Refresh();
        Check(mixed.LastRefresh == new RefreshStats(2, 1, 0, false));
    }

    private static void SharedLayoutHistory()
    {
        var w = World.CreateDense(128, 64);
        var x = w.InitializeDense<int>("数量", (_, page) => page.Fill(10), 64);
        var y = w.InitializeDense<int>("权重", (_, page) => page.Fill(20), 64);
        var query = w.Select(x, y).Build(new()
        {
            Refresh = RefreshMode.Incremental, ReusePreviousLayout = true,
            ShareSourcePages = true, ShareGenerationVectors = true, ReuseUnchangedPages = true
        });
        var target = w.GetEntity(31);
        var original = query.Refresh();
        Check(original.GetBlock(0).Generations.Overlaps(original.GetBlock(1).Generations));
        Check(w.TryRemoveCurrent(target.Id, x));
        var missing = query.Refresh();
        w.Set(target, x, 11);
        var restored = query.Refresh();
        Check(query.LastRefresh.ColumnsCopied == 0);
        Check(restored.GetBlock(0).Read(y).Overlaps(original.GetBlock(0).Read(y)));
        Check(restored.TryGet(target, x, out int n) && n == 11);
        w.Set(target, x, 11);
        Check(ReferenceEquals(query.Refresh().GetBlock(0), restored.GetBlock(0)));

        // 再次出现缺口时不能直接共享整页，未改列的同一数组只能来自留存的缺口布局。
        Check(w.TryRemoveCurrent(target.Id, x));
        var again = query.Refresh();
        Check(again.GetBlock(0).Read(y).Overlaps(missing.GetBlock(0).Read(y)));
        w.Set(w.GetEntity(32), y, 77);
        w.Destroy(target);
        var replacement = w.Create(target.Id);
        w.Set(replacement, x, 12);
        w.Set(replacement, y, 99);
        var latest = query.Refresh();
        Check(!latest.TryGet(target, x, out _) && latest.TryGet(replacement, y, out n) && n == 99);
        Check(latest.GetBlock(0).Read(y)[32] == 77);
        Check(!latest.GetBlock(0).Generations.Overlaps(original.GetBlock(0).Generations));
        Check(original.TryGet(target, x, out n) && n == 10 && !original.TryGet(replacement, x, out _));
        Check(restored.TryGet(target, x, out n) && n == 11 && restored.GetBlock(0).Read(y)[32] == 20);
        Check(!missing.TryGet(target, x, out _) && missing.GetBlock(0).Read(y)[31] == 20);
    }

    private static void Fallbacks()
    {
        var w = World.CreateDense(128, 64);
        var data = Enumerable.Range(0, 128).ToArray();
        var small = w.ImportDense<int>("小页", data, 32);
        var large = w.ImportDense<int>("大页", data, 128);
        var aligned = w.ImportDense<int>("同宽", data, 64);
        var query = w.Select(small, large, aligned).Build(new() { ShareSourcePages = true });
        var held = query.Refresh();
        Check(query.LastRefresh.ColumnsCopied == 4);
        Check(w.TryRemoveCurrent(31, aligned));
        var sparse = query.Refresh();
        Check(query.LastRefresh.ColumnsCopied == 3 && sparse.Count == 127);
        foreach (var column in new[] { small, large, aligned })
        {
            Check(sparse.GetBlock(0).Read(column).SequenceEqual(sparse.GetBlock(0).Ids));
            Check(held.GetBlock(0).Read(column).SequenceEqual(data.AsSpan(0, 64)));
        }
        w.Set(w.GetEntity(31), aligned, -31);
        Check(query.Refresh().GetBlock(0).Read(aligned)[31] == -31);
        Check(held.GetBlock(0).Read(aligned)[31] == 31);
    }

    private static void PageSlices()
    {
        // 两个块都从大页内偏移 64 处开始，同时跨越小页。最后一块只有 43 行。
        var w = World.CreateDense(235, 64);
        var input = Enumerable.Range(0, w.Capacity).Select(i => 3 * i - 7).ToArray();
        var wide = w.ImportDense<int>("宽页", input, 128);
        var narrow = w.ImportDense<int>("窄页", input, 32);
        var query = w.Select(wide, narrow).Build(new() { ShareSourcePages = true });
        foreach (int start in new[] { 64, 192 })
        {
            int count = Math.Min(64, w.Capacity - start);
            foreach (int[] holes in new[] { Array.Empty<int>(), new[] { 0 }, new[] { count - 1 },
                         new[] { 17 }, new[] { 5, 31, 37 } })
            {
                foreach (int offset in holes) Check(w.TryRemoveCurrent(start + offset, narrow));
                var block = query.Refresh().GetBlock(start / 64);
                var expected = input.Skip(start).Take(count).Where((_, i) => !holes.Contains(i)).ToArray();
                Check(block.Read(wide).SequenceEqual(expected) && block.Read(narrow).SequenceEqual(expected));
                foreach (int offset in holes) w.Set(w.GetEntity(start + offset), narrow, input[start + offset]);
            }
        }
    }

    private static void ConcurrentReader()
    {
        var w = World.CreateDense(128, 64);
        var values = w.InitializeDense<int>("轮次", (_, span) => span.Fill(-1), 64);
        var query = w.Select(values).Build(new()
        {
            ShareSourcePages = true, ShareGenerationVectors = true, ReuseUnchangedPages = true
        });
        var held = query.Refresh();
        using var barrier = new Barrier(2);
        void Sync() => Check(barrier.SignalAndWait(TimeSpan.FromSeconds(5)));
        var reader = Task.Run(() =>
        {
            bool intact = true;
            for (int round = 0; round < 64; round++)
            {
                var previous = query.Capture();
                Sync();
                for (int i = 0; i < 2; i++)
                {
                    foreach (int value in previous.GetBlock(i).Read(values)) intact &= value == round - 1;
                    foreach (int value in held.GetBlock(i).Read(values)) intact &= value == -1;
                }
                Sync();
                var latest = query.Capture();
                for (int i = 0; i < 2; i++)
                    foreach (int value in latest.GetBlock(i).Read(values)) intact &= value == round;
            }
            return intact;
        });
        bool allReused = true;
        for (int round = 0; round < 64; round++)
        {
            Sync();
            var previous = query.Capture();
            for (int id = 0; id < w.Capacity; id++) w.Set(w.GetEntity(id), values, round - 1);
            var reused = query.Refresh();
            allReused &= reused.Version == w.Version && reused.Version > previous.Version &&
                ReferenceEquals(query.Capture(), reused) && query.LastRefresh == new RefreshStats(0, 0, 2, false);
            for (int i = 0; i < 2; i++)
                allReused &= ReferenceEquals(previous.GetBlock(i), reused.GetBlock(i));
            for (int id = 0; id < w.Capacity; id++) w.Set(w.GetEntity(id), values, round);
            query.Refresh();
            Sync();
        }
        Check(reader.GetAwaiter().GetResult());
        Check(allReused);
    }
}
