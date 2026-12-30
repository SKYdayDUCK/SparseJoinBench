using System.Runtime.CompilerServices;
using SparseJoin;

internal static class WorldConcurrencyTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    internal static void Run()
    {
        Modes();
        ConcurrentUpdates();
        BatchPublication();
        RestrictedScheduler();
        WorkerPartitions();
        SharedCache();
    }

    private static void Check(bool ok, [CallerLineNumber] int line = 0)
    {
        if (!ok) throw new InvalidOperationException($"世界并发校验失败，第 {line} 行");
    }

    private static void Reject<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"预期异常 {typeof(T).Name}");
    }

    private static void Together(params Action[] actions)
    {
        // 各参与者使用独立线程，避免同步等待耗尽小型线程池。
        using var start = new Barrier(actions.Length);
        var tasks = actions.Select(action => Task.Factory.StartNew(() =>
        {
            Check(start.SignalAndWait(Timeout));
            action();
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();
        Task.WhenAll(tasks).WaitAsync(Timeout).GetAwaiter().GetResult();
    }

    private static void Modes()
    {
        Check(new World(64).Concurrency == WorldConcurrency.Synchronized);
        Check(World.CreateDense(64).Concurrency == WorldConcurrency.Synchronized);
        Reject<ArgumentOutOfRangeException>(() => new World(64, 64, false, (WorldConcurrency)99));
        Reject<ArgumentOutOfRangeException>(() => World.CreateDense(64, 64, true, (WorldConcurrency)99));
        var empty = new World(64, 64, false, WorldConcurrency.SingleWriter);
        empty.Create(7);
        var dense = World.CreateDense(64, 64, true, WorldConcurrency.SingleWriter);
        foreach (var world in new[] { empty, dense })
        {
            Check(world.Concurrency == WorldConcurrency.SingleWriter);
            var column = world.Register<int>("值");
            var e = world.GetEntity(7);
            world.WriteBatch(w => w.Set(e, column, 42));
            Check(world.Select(column).Build().Refresh().TryGet(e, column, out int v) && v == 42);
        }
    }

    private readonly struct Increment : IComponentUpdate<int>
    {
        public int Apply(int current) => current + 1;
    }

    private static void ConcurrentUpdates()
    {
        var world = World.CreateDense(64, 64);
        var x = world.ImportDense<int>("值", new int[64], 64);
        var query = world.Select(x).Build(new() { ShareSourcePages = true });
        var held = query.Refresh();
        var e = world.GetEntity(31);
        const int iterations = 1024;
        void Update()
        {
            for (int i = 0; i < iterations; i++) Check(world.TryUpdateCurrent(e.Id, x, new Increment()));
        }
        Together(Update, Update, Update, Update);
        var latest = query.Refresh();
        Check(latest.Version == held.Version + 4 * iterations);
        Check(latest.TryGet(e, x, out int n) && n == 4 * iterations);
        Check(held.TryGet(e, x, out n) && n == 0 && x.CopyOnWriteCount == 1);
    }

    private static void BatchPublication()
    {
        var world = World.CreateDense(64, 64);
        var other = new World(64);
        var e = world.GetEntity(0);
        var x = world.ImportDense<int>("甲", new int[64]);
        var y = world.ImportDense<int>("乙", new int[64]);
        var query = world.Select(x, y).Build();
        var held = query.Refresh();
        using var halfway = new ManualResetEventSlim();
        using var captured = new ManualResetEventSlim();
        Together(() => world.WriteBatch(w =>
        {
            w.Set(e, x, 1);
            halfway.Set();
            Check(captured.Wait(Timeout));
            w.WriteBatch(inner => inner.Set(e, y, 1));
        }), () =>
        {
            Check(halfway.Wait(Timeout));
            // 未发布的写入不能阻塞旧快照读取，也不能占用其他世界的锁。
            Check(ReferenceEquals(query.Capture(), held));
            other.Create(0);
            captured.Set();
            var snapshot = query.Refresh();
            Check(snapshot.TryGet(e, x, out int a) && a == 1);
            Check(snapshot.TryGet(e, y, out int b) && b == 1);
        });
        Check(held.TryGet(e, x, out int old) && old == 0);
        Reject<ArgumentNullException>(() => world.WriteBatch(null!));
        halfway.Reset();
        captured.Reset();
        var published = query.Capture();
        Together(() => Reject<ApplicationException>(() => world.WriteBatch(w =>
        {
            w.Set(e, x, 2);
            published = query.Refresh();
            halfway.Set();
            Check(captured.Wait(Timeout));
            w.Set(e, y, 2);
            throw new ApplicationException();
        })), () =>
        {
            Check(halfway.Wait(Timeout));
            var middle = query.Capture();
            Check(ReferenceEquals(middle, published));
            Check(middle.TryGet(e, x, out int a) && a == 2);
            Check(middle.TryGet(e, y, out int b) && b == 1);
            captured.Set();
        });
        // 异常既不撤回主动发布的快照，也不自动发布后续写入。
        Check(ReferenceEquals(query.Capture(), published));
        Together(() =>
        {
            var latest = query.Refresh();
            Check(latest.Version == published.Version + 1);
            Check(latest.TryGet(e, x, out int a) && a == 2);
            Check(latest.TryGet(e, y, out int b) && b == 2);
        }, () => world.WriteBatch(_ => Check(query.CountMatches() == 64)));
        Check(published.TryGet(e, y, out int value) && value == 1);
        Check(held.TryGet(e, x, out old) && old == 0 && held.TryGet(e, y, out old) && old == 0);
    }

    private static void RestrictedScheduler()
    {
        var world = World.CreateDense(128, 64);
        var values = world.ImportDense<int>("值", new int[128]);
        var snapshot = world.Select(values).Build().Refresh();
        var pair = new ConcurrentExclusiveSchedulerPair(TaskScheduler.Default, 1);
        var sum = Task.Factory.StartNew(() =>
        {
            Check(TaskScheduler.Current == pair.ExclusiveScheduler);
            return snapshot.Sum(block =>
            {
                Check(TaskScheduler.Current == TaskScheduler.Default);
                return block.Count;
            }, ExecutionMode.Parallel, maxWorkers: 2);
        }, CancellationToken.None, TaskCreationOptions.None, pair.ExclusiveScheduler);
        pair.Complete();
        Check(sum.WaitAsync(Timeout).GetAwaiter().GetResult() == 128);
    }

    private static void WorkerPartitions()
    {
        const int partitions = 5;
        var world = World.CreateDense(partitions * 64, 64);
        var values = world.ImportDense<int>("值", new int[world.Capacity]);
        var snapshot = world.Select(values).Build().Refresh();
        // 320 行在四、五分区之间切换，按块号赋予不同权重以检出遗漏或重复计算。
        static long Weight(Block block) => 1L << (block.GetId(0) / 64);
        void Verify(SnapshotWorkers pool)
        {
            using (pool)
            {
                Check(pool.Workers == partitions);
                for (int round = 0; round < 8; round++)
                {
                    Check(pool.Sum(snapshot, Weight, 80) == 31);
                    Check(pool.StartedWorkers == (round == 0 ? 3 : 4));
                    Check(pool.Sum(snapshot, Weight, 64) == 31);
                    Check(pool.StartedWorkers == 4);
                }
            }
        }
        Verify(new SnapshotWorkers(partitions));
        Verify(new SnapshotWorkers(partitions) { AllowCallerAssist = true });
        Verify(new SnapshotWorkers(partitions, WorkerWaitMode.Timed));
    }

    private static void SharedCache()
    {
        var world = World.CreateDense(256, 64, pageGenerations: true);
        Check(world.Concurrency == WorldConcurrency.Synchronized);
        var x = world.ImportDense<int>("甲", new int[256]);
        var y = world.ImportDense<int>("乙", new int[256]);
        using var cache = world.Cache(x, y);
        var selection = world.Select(x, y).Use(cache);
        var query = selection.Build();
        var counter = selection.BuildCounter();
        var old = query.Refresh();
        var prior = world.GetEntity(95);
        const int rounds = 128;
        void Recreate()
        {
            for (int i = 1; i <= rounds; i++)
                world.WriteBatch(w =>
                {
                    w.Destroy(w.GetEntity(95));
                    var e = w.Create(95);
                    w.Set(e, x, i);
                    w.Set(e, y, -i);
                });
        }
        void Read()
        {
            for (int i = 0; i < rounds; i++)
            {
                var snapshot = query.Refresh();
                Check(snapshot.Count == 256 && query.CountMatches() == 256 && counter.CountMatches() == 256);
                var e = snapshot.GetBlock(1).GetEntity(31);
                Check(snapshot.TryGet(e, x, out int a) && a == e.Generation - 1);
                Check(snapshot.TryGet(e, y, out int b) && b == -a);
            }
        }
        Together(Recreate, Read, Read, () =>
        {
            for (int i = 0; i < rounds; i++)
            {
                cache.Clear();
                counter.Clear();
                Check(selection.Build().CountMatches() == 256);
            }
        });
        var latest = query.Refresh();
        Check(latest.GetBlock(1).GetEntity(31).Generation == rounds + 1 && !latest.TryGet(prior, x, out _));
        Check(old.TryGet(prior, x, out int value) && value == 0);

        // 与释放竞争的操作可以先完成，也可以因缓存已释放而被拒绝。
        void Race()
        {
            try { Check(query.Refresh().Count == 256 && counter.CountMatches() == 256); }
            catch (ObjectDisposedException) { }
        }
        Together(Race, cache.Dispose, Race);
        Reject<ObjectDisposedException>(() => query.Refresh());
        Reject<ObjectDisposedException>(() => counter.CountMatches());
        Check(ReferenceEquals(query.Capture(), latest));
    }
}
