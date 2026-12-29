using System.Runtime.CompilerServices;
using SparseJoin;

internal static class IncrementalSumTests
{
    internal static void Run()
    {
        using var workers = new SnapshotWorkers(3);
        Versions(workers);
        Failure(null);
        Failure(workers);
        Conflicts();
    }

    private static void Versions(SnapshotWorkers workers)
    {
        var world = World.CreateDense(257, 64);
        var a = world.Register<int>("a");
        var query = world.Select(a).Build(new() { Refresh = RefreshMode.Incremental });
        int calls = 0;
        var sum = new IncrementalSum(block =>
        {
            Interlocked.Increment(ref calls);
            if (block.Count == 0) return 10;
            return block.Read(a)[0] + (long)block.Generations[0];
        });
        void Verify(Snapshot snapshot, long expected, int changed)
        {
            calls = 0;
            Check(sum.Sum(snapshot, workers, 1) == expected);
            Check(calls == changed && sum.LastRecomputedBlocks == changed);
        }

        var empty = query.Refresh();
        Verify(empty, 50, 5);
        Verify(empty, 50, 0);
        var first = world.GetEntity(0);
        world.Set(first, a, 2);
        var one = query.Refresh();
        Verify(one, 43, 1);
        world.Set(world.GetEntity(128), a, 4);
        query.Refresh();
        world.Set(world.GetEntity(256), a, 6);
        var mixed = query.Refresh();
        Verify(mixed, 35, 2);
        Verify(one, 43, 2);
        Verify(mixed, 35, 2);
        world.Destroy(first);
        world.Set(world.Create(0), a, 2);
        Verify(query.Refresh(), 36, 1);
        world.Remove(world.GetEntity(128), a);
        Verify(query.Refresh(), 41, 1);
        Verify(world.Select(a).Build().Refresh(), 41, 5);
        sum.Clear();
        Check(sum.LastRecomputedBlocks == 0);
        Verify(mixed, 35, 5);
        Reject<ArgumentOutOfRangeException>(() => sum.Sum(mixed, workers, 0));
        Reject<ArgumentNullException>(() => sum.Sum(null!));
        Reject<ArgumentNullException>(() => new IncrementalSum(null!));

        var other = new World(65, 64);
        var b = other.Register<int>("b");
        var shortSnapshot = other.Select(b).Build().Refresh();
        var wrapped = new IncrementalSum(_ => long.MaxValue);
        Check(wrapped.Sum(empty) == unchecked(long.MaxValue * 5));
        Check(wrapped.Sum(shortSnapshot, workers, 1) == -2 && wrapped.LastRecomputedBlocks == 2);
        Check(wrapped.Sum(mixed, workers, 1) == unchecked(long.MaxValue * 5) && wrapped.LastRecomputedBlocks == 5);
    }

    private static void Failure(SnapshotWorkers? workers)
    {
        var world = World.CreateDense(192, 64);
        var a = world.Register<int>("a");
        foreach (int id in new[] { 0, 64, 128 }) world.Set(world.GetEntity(id), a, 1);
        var first = world.Select(a).Build();
        var old = first.Refresh();
        bool fail = false;
        var sum = new IncrementalSum(block =>
        {
            if (fail && block.Ids[0] == 128) throw new ArithmeticException();
            return block.Read(a)[0];
        });
        Check(sum.Sum(old, workers, 1) == 3);
        world.Set(world.GetEntity(64), a, 2);
        var middle = first.Refresh();
        world.Set(world.GetEntity(0), a, 7);
        world.Set(world.GetEntity(128), a, 9);
        var next = first.Refresh();
        fail = true;
        Reject<ArithmeticException>(() => sum.Sum(next, workers, 1));
        Check(sum.LastRecomputedBlocks == 3);
        Check(sum.Sum(old, workers, 1) == 3 && sum.LastRecomputedBlocks == 0);
        // 只刷新中间块，暴露失败批次若曾覆盖首块部分和的问题。
        Check(sum.Sum(middle, workers, 1) == 4 && sum.LastRecomputedBlocks == 1);
        fail = false;
        Check(sum.Sum(next, workers, 1) == 18 && sum.LastRecomputedBlocks == 2);
    }

    private static void Conflicts()
    {
        var world = new World(64);
        var snapshot = world.Select(world.Register<int>("a")).Build().Refresh();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        IncrementalSum sum = null!;
        sum = new IncrementalSum(_ =>
        {
            Reject<InvalidOperationException>(() => sum.Sum(snapshot));
            Reject<InvalidOperationException>(sum.Clear);
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
            return 42;
        });
        var active = Task.Run(() => sum.Sum(snapshot));
        try
        {
            Check(entered.Wait(TimeSpan.FromSeconds(5)));
            Reject<InvalidOperationException>(() => sum.Sum(snapshot));
            Reject<InvalidOperationException>(sum.Clear);
        }
        finally { release.Set(); }
        Check(active.GetAwaiter().GetResult() == 42);
        Check(sum.Sum(snapshot) == 42 && sum.LastRecomputedBlocks == 0);
    }

    private static void Check(bool ok, [CallerLineNumber] int line = 0)
    {
        if (!ok) throw new InvalidOperationException($"增量求和第 {line} 行校验失败。");
    }

    private static void Reject<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"预期异常 {typeof(T).Name}");
    }
}
