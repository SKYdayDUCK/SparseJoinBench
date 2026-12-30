using System.Runtime.CompilerServices;
using SparseJoin;

internal static class CurrentUpdateTests
{
    private readonly record struct Transform(Func<int, int> Map) : IComponentUpdate<int>
    {
        public int Apply(int current) => Map(current);
    }

    private static void Check(bool ok, [CallerLineNumber] int line = 0)
    {
        if (!ok) throw new InvalidOperationException($"当前槽更新校验失败，第 {line} 行");
    }

    private static void Reject<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"预期异常 {typeof(T).Name}");
    }

    internal static void Run()
    {
        foreach (bool persistent in new[] { true, false })
        {
            var world = new World(385, 192, persistent);
            var columns = new List<Column<int>> { world.Register<int>("稠密"), world.Register<int>("分页", 16) };
            if (persistent) columns.Add(world.RegisterCompact<int>("紧凑"));
            world.Create(0);
            world.Create(191);
            world.Create(192);
            world.Create(384);
            foreach (var column in columns) Update(world, column);
            AcrossWindow(persistent);
        }
        CompactShift();
        SetSharedPage();
        Batch(WorldConcurrency.Synchronized);
        Batch(WorldConcurrency.SingleWriter);
        BatchFailure();
        BatchWriters();
    }

    private struct Step : IComponentUpdate<int>
    {
        private int step;
        public int Apply(int current) => current + ++step;
    }

    private static void Batch(WorldConcurrency concurrency)
    {
        var world = new World(129, 64, true, concurrency);
        var first = world.Create(0);
        var last = world.Create(128);
        world.Create(64);
        var x = world.RegisterCompact<int>("值");
        var foreign = new World(1).Register<int>("外部");
        long version = world.Version;
        Reject<ArgumentNullException>(() => world.UpdateManyCurrent<int, Step>(null!, [], default));
        Reject<ArgumentNullException>(() => world.SetManyCurrent<int>(null!, []));
        Reject<ArgumentNullException>(() => world.RemoveManyCurrent<int>(null!, []));
        Reject<ArgumentException>(() => world.UpdateManyCurrent(foreign, [], new Step()));
        Reject<ArgumentException>(() => world.SetManyCurrent(foreign, []));
        Reject<ArgumentException>(() => world.RemoveManyCurrent(foreign, []));
        Check(world.UpdateManyCurrent(x, [], new Step()) == 0 && world.SetManyCurrent(x, []) == 0 &&
            world.RemoveManyCurrent(x, []) == 0 && world.Version == version);
        Check(world.SetManyCurrent(x, [new(-1, 9), new(0, 1), new(128, 8), new(1, 7),
            new(0, 4), new(129, 2), new(0, 4)]) == 4);
        int[] ids = [-1, 0, 64, 128, 1, 0, 129];
        Check(world.UpdateManyCurrent(x, ids, new Step()) == 3);
        Check(world.TryGet(first, x, out int n) && n == 6 && world.TryGet(last, x, out n) && n == 9);
        Check(world.RemoveManyCurrent(x, ids) == 2 && world.Version == version + 9);
        Check(!world.TryGet(first, x, out _) && !world.TryGet(last, x, out _));
    }

    private static void BatchFailure()
    {
        var world = World.CreateDense(2048, 64);
        var x = world.ImportDense<int>("分页", new int[world.Capacity], 64);
        var query = world.Select(x).Build(new() { ShareSourcePages = true });
        var held = query.Refresh();
        var first = world.GetEntity(0);
        var last = world.GetEntity(2047);
        Snapshot? during = null;
        int calls = 0;
        Reject<ArithmeticException>(() => world.UpdateManyCurrent(x, [0, 0, 0, 2047], new Transform(value =>
        {
            if (++calls == 2) during = query.Refresh();
            if (calls == 3) throw new ArithmeticException();
            return value + 1;
        })));
        Check(calls == 3 && world.Version == held.Version + 2 && x.CopyOnWriteCount == 2);
        Check(held.TryGet(first, x, out int n) && n == 0);
        Check(during != null && during.TryGet(first, x, out n) && n == 1);
        Check(query.Refresh().TryGet(first, x, out n) && n == 2);
        Reject<InvalidOperationException>(() => world.UpdateManyCurrent(x, [0, 2047, 0], new Transform(value =>
        {
            if (value == 0) world.Set(first, x, 7);
            return value + 1;
        })));
        var latest = query.Refresh();
        Check(latest.Version == held.Version + 4 && latest.TryGet(first, x, out n) && n == 7);
        Check(latest.TryGet(last, x, out n) && n == 0);

        // 日志刚好满和首条记录被覆盖时，首块的唯一一次写入都必须可见。
        foreach (int length in new[] { 256, 257 })
        {
            int[] ids = new int[length];
            ids.AsSpan(1).Fill(last.Id);
            Check(world.UpdateManyCurrent(x, ids, new Step()) == length);
            var next = query.Refresh();
            Check(next.Version == latest.Version + length && query.LastRefresh.BlocksBuilt == 2);
            Check(next.TryGet(first, x, out n) && n == (length == 256 ? 8 : 9));
            Check(next.TryGet(last, x, out n) && n == (length == 256 ? 255 : 511));
            latest = next;
        }
    }

    private static void BatchWriters()
    {
        var world = World.CreateDense(64, 64);
        var x = world.ImportDense<int>("值", new int[64]);
        var ids = new int[256];
        using var start = new Barrier(2);
        var timeout = TimeSpan.FromSeconds(10);
        Task Write() => Task.Factory.StartNew(() =>
        {
            Check(start.SignalAndWait(timeout));
            int previous = -1;
            Check(world.UpdateManyCurrent(x, ids, new Transform(value =>
            {
                // 同一批的相邻调用之间不能插入另一写者的增量。
                if (previous >= 0) Check(value == previous + 1);
                previous = value;
                return value + 1;
            })) == ids.Length);
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Task.WhenAll(Write(), Write()).WaitAsync(timeout).GetAwaiter().GetResult();
        Check(world.TryGet(world.GetEntity(0), x, out int n) && n == 2 * ids.Length);
    }

    private static void SetSharedPage()
    {
        var world = World.CreateDense(2048, 64, pageGenerations: true);
        var column = world.ImportDense<float>("分页", new float[world.Capacity], 64);
        var query = world.Select(column).Build(new()
        {
            Refresh = RefreshMode.Incremental, ShareSourcePages = true,
            ReusePreviousLayout = true, ReuseUnchangedPages = true
        });
        var target = world.GetEntity(100);
        var held = query.Refresh();
        long version = world.Version;
        Check(world.TrySetCurrent(target.Id, column, 0f));
        var same = query.Refresh();
        Check(same.Version == version + 1 && ReferenceEquals(same.GetBlock(1), held.GetBlock(1)));
        Check(world.TryRemoveCurrent(target.Id, column));
        var missing = query.Refresh();
        Check(!missing.TryGet(target, column, out _));
        Check(world.TrySetCurrent(target.Id, column, 0f));
        var restored = query.Refresh();
        Check(restored.Version == version + 3 && restored.Count == world.Capacity && column.CopyOnWriteCount == 0);
        Check(restored.GetBlock(1).Read(column).Overlaps(held.GetBlock(1).Read(column)));
        Check(world.TrySetCurrent(target.Id, column, -0f));
        var latest = query.Refresh();
        Check(latest.Version == version + 4 && column.CopyOnWriteCount == 1 && query.LastRefresh.BlocksBuilt == 1);
        Check(latest.TryGet(target, column, out float value) && BitConverter.SingleToInt32Bits(value) == int.MinValue);
        Check(restored.TryGet(target, column, out value) && BitConverter.SingleToInt32Bits(value) == 0);
        Check(held.TryGet(target, column, out value) && BitConverter.SingleToInt32Bits(value) == 0);

        world.Destroy(target);
        version = world.Version;
        Check(!world.TrySetCurrent(target.Id, column, 7f) && world.Version == version);
        var vacant = query.Refresh();
        Check(vacant.Version == version && vacant.Count == world.Capacity - 1 && !vacant.TryGet(target, column, out _));
        var replacement = world.Create(target.Id);
        Check(world.TrySetCurrent(target.Id, column, 9f));
        Reject<InvalidOperationException>(() => world.Set(target, column, 7f));
        var rebuilt = query.Refresh();
        Check(rebuilt.Version == version + 2 && rebuilt.TryGet(replacement, column, out value) && value == 9f);
        Check(!rebuilt.TryGet(target, column, out _) && !latest.TryGet(replacement, column, out _));
    }

    private static void CompactShift()
    {
        var world = World.CreateDense(64, 64);
        var column = world.ImportCompact<int>("紧凑", [new(1, 10), new(63, 99)]);
        var low = world.GetEntity(1);
        var high = world.GetEntity(63);
        var query = world.Select(column).Build(new() { Refresh = RefreshMode.Incremental });
        var held = query.Refresh();
        long version = world.Version;

        // 删除低位成员后，高位成员移入原槽，外层变换不得向该槽写回。
        Reject<InvalidOperationException>(() => world.TryUpdateCurrent(low.Id, column, new Transform(value =>
        {
            world.Remove(low, column);
            return value + 1;
        })));
        Check(world.Version == version + 1 && !world.TryGet(low, column, out _));
        Check(world.TryGet(high, column, out int n) && n == 99);
        var latest = query.Refresh();
        Check(latest.Version == version + 1 && latest.Count == 1 && !latest.TryGet(low, column, out _));
        Check(latest.TryGet(high, column, out n) && n == 99);
        Check(held.Version == version && held.Count == 2 && held.TryGet(low, column, out n) && n == 10);
        Check(held.TryGet(high, column, out n) && n == 99);
    }

    private static void Update(World world, Column<int> column)
    {
        var target = world.GetEntity(191);
        var neighbor = world.GetEntity(192);
        long before = world.Version;
        Check(world.TrySetCurrent(target.Id, column, 0) && world.Version == before + 1);
        world.Set(neighbor, column, 42);
        var selection = world.Select(column);
        var query = selection.Build(new() { Refresh = RefreshMode.Incremental });
        var counter = selection.BuildCounter();
        var held = query.Refresh();
        Check(counter.CountMatches() == 2);
        long version = world.Version;
        int calls = 0;
        var identity = new Transform(value => { calls++; return value; });
        var foreign = new World(385).Register<int>("外部");
        Reject<ArgumentNullException>(() => world.TrySetCurrent(-1, null!, 1));
        Reject<ArgumentException>(() => world.TrySetCurrent(-1, foreign, 1));
        foreach (int id in new[] { -1, world.Capacity, 190 })
            Check(!world.TrySetCurrent(id, column, 1));
        Reject<ArgumentNullException>(() => world.TryUpdateCurrent<int, Transform>(191, null!, identity));
        Reject<ArgumentException>(() => world.TryUpdateCurrent(191, foreign, identity));
        foreach (int id in new[] { -1, world.Capacity, 190, 384 })
            Check(!world.TryUpdateCurrent(id, column, identity));
        Check(calls == 0 && world.Version == version);

        Reject<ArithmeticException>(() => world.TryUpdateCurrent(191, column,
            new Transform(value => throw new ArithmeticException())));
        Check(world.Version == version && ReferenceEquals(query.Refresh(), held));
        Check(world.TryGet(target, column, out int n) && n == 0);
        Check(world.TryUpdateCurrent(191, column, identity) && calls == 1 && world.Version == version + 1);
        var same = query.Refresh();
        Check(query.LastRefresh == new RefreshStats(1, 1, 2, false));
        Check(ReferenceEquals(held.GetBlock(1), same.GetBlock(1)));
        Check(counter.CountMatches() == 2 && counter.LastRecomputedBlocks == 0);

        // 即使内部写入的是另一实体，外层也不能越过已推进的世界版本提交。
        version = world.Version;
        Reject<InvalidOperationException>(() => world.TryUpdateCurrent(191, column, new Transform(value =>
        {
            world.Set(neighbor, column, -5);
            return value + 1;
        })));
        Check(world.Version == version + 1 && world.TryGet(neighbor, column, out n) && n == -5);
        Check(world.TryGet(target, column, out n) && n == 0);

        version = world.Version;
        Reject<InvalidOperationException>(() => world.TryUpdateCurrent(target.Id, column, new Transform(value =>
        {
            world.Destroy(target);
            world.Create(target.Id);
            Check(world.TrySetCurrent(target.Id, column, 73));
            return value + 9;
        })));
        var current = world.GetEntity(target.Id);
        Reject<InvalidOperationException>(() => world.Set(target, column, 5));
        Check(world.Version == version + 3 && !world.IsAlive(target));
        Check(world.TryGet(current, column, out n) && n == 73);
        Check(!world.TryGet(target, column, out _));
        // 旧句柄中的整数编号仍会寻址新一代，只有带代次的句柄才能识别过期实体。
        Check(world.TryUpdateCurrent(target.Id, column, new Transform(value => -value)));
        var latest = query.Refresh();
        Check(latest.TryGet(current, column, out n) && n == -73 && !latest.TryGet(target, column, out _));
        Check(held.TryGet(target, column, out n) && n == 0 && held.TryGet(neighbor, column, out n) && n == 42);
    }

    private static void AcrossWindow(bool persistent)
    {
        const int width = 192, last = 40 * width;
        var world = new World(last + 1, width, persistent);
        var values = world.Register<int>("值", 32);
        int[] ids = [width - 1, width, last];
        int[] expected = [10, 20, 30];
        for (int i = 0; i < ids.Length; i++) world.Set(world.Create(ids[i]), values, expected[i]);
        var selection = world.Select(values);
        var query = selection.Build(new() { Refresh = RefreshMode.Incremental });
        var counter = selection.BuildCounter();
        var held = query.Refresh();
        Check(counter.CountMatches() == 3);
        long version = world.Version;
        var increment = new Transform(value => value + 1);
        // 首次写入只发生在最早一条记录，后续在两个块间交替直到覆盖该记录。
        for (int i = 0; i < 301; i++)
        {
            int index = i == 0 ? 0 : 1 + i % 2;
            Check(world.TryUpdateCurrent(ids[index], values, increment));
            expected[index]++;
        }
        var latest = query.Refresh();
        Check(world.Version == version + 301 && query.LastRefresh.BlocksBuilt == 3);
        Check(counter.CountMatches() == 3 && counter.LastRecomputedBlocks == 0);
        for (int i = 0; i < ids.Length; i++)
        {
            var entity = world.GetEntity(ids[i]);
            Check(world.TryGet(entity, values, out int n) && n == expected[i]);
            Check(latest.TryGet(entity, values, out n) && n == expected[i]);
            Check(held.TryGet(entity, values, out n) && n == 10 * (i + 1));
        }
        Check(world.TryUpdateCurrent(last, values, increment));
        var tail = query.Refresh();
        Check(query.LastRefresh.BlocksBuilt == 1 && ReferenceEquals(latest.GetBlock(0), tail.GetBlock(0)));
        Check(tail.TryGet(world.GetEntity(last), values, out int updated) && updated == expected[2] + 1);
    }
}
