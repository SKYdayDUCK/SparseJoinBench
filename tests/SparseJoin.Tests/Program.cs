using System.Runtime.CompilerServices;
using SparseJoin;

Validation();
ScalarChecksum();
BulkImport(true);
BulkImport(false);
DenseImportTests.Run();
PagedGenerationTests.Run();
WorldConcurrencyTests.Run();
CacheAndRefresh();
Differential(true);
Differential(false);
await Task.Run(WorkerScheduling).WaitAsync(TimeSpan.FromSeconds(20));
await Publication().WaitAsync(TimeSpan.FromSeconds(20));
WorkerPolicyTests.Run();
IncrementalSumTests.Run();
StorageTests.Run();
CurrentUpdateTests.Run();
JournalTests.Run();
LayoutTests.Run();
ImplicitIdTests.Run();
MatchCounterTests.Run();
BlockSumBatchTests.Run();
Console.WriteLine("SparseJoin 验证通过。");

static void Check(bool ok, [CallerArgumentExpression(nameof(ok))] string? expression = null,
    [CallerLineNumber] int line = 0)
{
    if (!ok) throw new InvalidOperationException($"第 {line} 行校验失败，{expression}");
}

static void Reject<T>(Action action) where T : Exception
{
    try { action(); }
    catch (T) { return; }
    throw new InvalidOperationException($"预期异常 {typeof(T).Name}");
}

static void ScalarChecksum()
{
    int[] lengths = [0, 1, 2, 3, 4, 5, 6, 7, 8, 63, 1024, 1025, 1026, 1027];
    const int width = 2048;
    var world = World.CreateDense(lengths.Length * width, width);
    var x = world.Register<int>("x");
    var y = world.Register<int>("y");
    var z = world.Register<int>("z");
    int[] data = [int.MinValue, int.MaxValue, -1, 0, 1, -127, 654321];
    var expected = new long[lengths.Length];
    for (int block = 0; block < lengths.Length; block++)
    for (int row = 0; row < lengths[block]; row++)
    {
        int id = block * width + row + row / 2;
        var entity = world.GetEntity(id);
        int a = data[row % data.Length], b = data[(row * 3) % data.Length];
        int c = data[(row + block) % data.Length];
        world.Set(entity, x, a);
        world.Set(entity, y, b);
        world.Set(entity, z, c);
        expected[block] = unchecked(expected[block] + (long)a * b + c + id + 1);
    }
    var snapshot = world.Select(x, y, z).Build().Refresh();
    for (int i = 0; i < lengths.Length; i++)
    {
        var block = snapshot.GetBlock(i);
        Check(block.Count == lengths[i]);
        Check(Int32Kernels.Checksum(block, x, y, z, simd: false) == expected[i]);
        Check(Int32Kernels.Checksum(block, x, y, z) == expected[i]);
    }
}

static void Validation()
{
    Reject<ArgumentOutOfRangeException>(() => new World(0));
    Reject<ArgumentOutOfRangeException>(() => new World(65, 65));
    var w = new World(65, 64);
    var a = w.Register<int>("a");
    var b = w.Register<int>("b");
    var other = new World(65);
    var foreign = other.Register<int>("a");
    var e = w.Create(64);
    var stranger = other.Create(64);
    w.Set(e, a, 9);
    Reject<ArgumentOutOfRangeException>(() => w.Create(65));
    Reject<InvalidOperationException>(() => w.Create(64));
    Reject<ArgumentException>(() => w.Set(stranger, a, 3));
    Reject<ArgumentException>(() => w.Set(e, foreign, 3));
    Reject<ArgumentException>(() => w.Select());
    Reject<ArgumentException>(() => w.Select(a, a));
    Reject<ArgumentException>(() => w.Select(a).Any(foreign));
    Reject<ArgumentException>(() => w.Select(a).Exclude(a));
    Reject<ArgumentException>(() => w.Select(a).Project(b));
    Reject<ArgumentException>(() => w.Select(a).Project(a, a));
    Reject<ArgumentOutOfRangeException>(() => w.Select(a).Build(new() { RebuildThreshold = double.NaN }));
    Reject<ArgumentOutOfRangeException>(() => w.Select(a).Build(new() { RebuildThreshold = 1.1 }));
    Reject<ArgumentOutOfRangeException>(() => w.Select(a).Build(new() { Lookup = (LookupMode)99 }));
    Reject<ArgumentOutOfRangeException>(() => w.Select(a).Build(new() { Refresh = (RefreshMode)99 }));

    var selection = w.Select(a);
    var query = selection.Build(new() { Lookup = LookupMode.Rank, IdStorage = IdStorageMode.Explicit });
    Reject<InvalidOperationException>(() => query.Capture());
    var idsOnly = selection.Project().Build().Refresh();
    Check(idsOnly.Count == 1 && idsOnly.GetBlock(0).Count == 0);
    Reject<ArgumentException>(() => idsOnly.TryGet(e, a, out _));
    var snapshot = query.Refresh();
    Check(snapshot.TryGet(e, a, out int v) && v == 9);
    Check(snapshot.IndexBytes == 12);
    Check(ReferenceEquals(query.Refresh(), snapshot));
    Check(snapshot.GetBlock(1).GetEntity(0) == e);
    Reject<ArgumentOutOfRangeException>(() => snapshot.GetBlock(0).GetEntity(0));
    Reject<ArgumentOutOfRangeException>(() => snapshot.GetBlock(1).GetEntity(-1));
    Reject<ArgumentOutOfRangeException>(() => snapshot.GetBlock(1).GetEntity(1));
    foreach (var lookup in Enum.GetValues<LookupMode>())
    {
        var empty = w.Select(b).Build(new() { Lookup = lookup }).Refresh();
        Check(empty.IndexBytes == 0 && !empty.TryGet(e, b, out _));
    }
    var dense = w.Select(a).Build(new()
    {
        Lookup = LookupMode.Dense, IdStorage = IdStorageMode.Explicit, Refresh = RefreshMode.Full
    });
    var full = dense.Refresh();
    Check(full.IndexBytes == 256 && !ReferenceEquals(full, dense.Refresh()));
    Check(w.Select(a).Build(new() { Lookup = LookupMode.BinarySearch }).Refresh().IndexBytes == 0);
    var zero = w.Select(a).Build(new() { RebuildThreshold = 0 });
    zero.Refresh();
    w.Set(e, a, 10);
    zero.Refresh();
    Check(!zero.LastRefresh.FullRebuild);
    w.Remove(e, a);
    Check(zero.Refresh().Count == 0 && zero.LastRefresh.FullRebuild);
    Check(!snapshot.TryGet(stranger, a, out _) && !snapshot.TryGet(default, a, out _));
    Reject<ArgumentException>(() => snapshot.TryGet(e, foreign, out _));
    Reject<ArgumentException>(() => snapshot.GetBlock(1).Read(b));
    Reject<ArgumentOutOfRangeException>(() => snapshot.GetBlock(2));
    Reject<ArgumentOutOfRangeException>(() => snapshot.Sum(_ => 1, maxWorkers: -1));
    Reject<ArgumentOutOfRangeException>(() => snapshot.Sum(_ => 1, minRowsPerWorker: 0));
    Reject<ArgumentOutOfRangeException>(() => snapshot.Sum(_ => 1, (ExecutionMode)99));
    Reject<ArgumentNullException>(() => snapshot.Sum(null!));
}

static void BulkImport(bool persistent)
{
    const int capacity = 131;
    var w = persistent ? World.CreateDense(capacity, 64) : new World(capacity, 64, persistentBitmaps: false);
    if (!persistent)
        for (int id = 0; id < capacity; id++) w.Create(id);
    Check(w.Version == capacity && w.BlockSize == 64);
    for (int id = 0; id < capacity; id++)
    {
        var e = w.GetEntity(id);
        Check(e.Id == id && e.Generation == 1 && w.IsAlive(e));
    }
    Reject<ArgumentOutOfRangeException>(() => w.GetEntity(-1));
    Reject<ArgumentOutOfRangeException>(() => w.GetEntity(capacity));
    var empty = w.Import<int>("空列", []);
    Check(w.Version == capacity && w.Select(empty).Build().Refresh().Count == 0);

    var entries = Enumerable.Range(0, capacity).Where(id => id % 2 == 0)
        .Select(id => new ComponentEntry<Point>(id, new Point(id, -id))).ToArray();
    new Random(20261229).Shuffle(entries);
    var positions = w.Import<Point>("位置", entries);
    Check(w.Version == capacity + 1);
    var query = w.Select(positions).Build();
    var held = query.Refresh();
    Check(held.Count == entries.Length);
    for (int id = 0; id < capacity; id++)
    {
        bool found = held.TryGet(w.GetEntity(id), positions, out var value);
        Check(found == (id % 2 == 0));
        if (found) Check(value == new Point(id, -id));
    }

    var old = w.GetEntity(64);
    w.Destroy(old);
    long before = w.Version;
    Reject<InvalidOperationException>(() => w.GetEntity(64));
    Reject<ArgumentNullException>(() => w.Import<int>(null!, [new(0, 1)]));
    Reject<ArgumentException>(() => w.Import<int>("数值", [new(0, 1), new(130, 2), new(0, 3)]));
    Reject<ArgumentOutOfRangeException>(() => w.Import<int>("数值", [new(0, 1), new(capacity, 2)]));
    Reject<InvalidOperationException>(() => w.Import<int>("数值", [new(0, 1), new(64, 2)]));
    Check(w.Version == before && query.Refresh().Count == held.Count - 1);

    var sparse = w.Import<int>("稀疏", [new(130, 42)]);
    Check(w.Select(sparse, positions).Build().Refresh().TryGet(w.GetEntity(130), sparse, out int v) && v == 42);
    var current = w.Create(64);
    Check(w.GetEntity(64) == current && current.Generation == 2 && !w.IsAlive(old));
    var values = w.Import<int>("数值", [new(64, -5), new(0, 7)]);
    var latest = w.Select(values).Build().Refresh();
    Check(latest.Count == 2 && latest.TryGet(current, values, out int n) && n == -5);
    Check(!latest.TryGet(old, values, out _) && !query.Refresh().TryGet(current, positions, out _));
    Check(held.TryGet(old, positions, out var prior) && prior == new Point(64, -64));
    w.Set(current, empty, 9);
    Check(w.Select(values, empty).Build().Refresh().Count == 1);
}

static void CacheAndRefresh()
{
    var w = new World(193, 64);
    var a = w.Register<int>("数值");
    var b = w.Register<Point>("位置");
    var c = w.Register<byte>("标记");
    var d = w.Register<long>("时间");
    var f = w.Register<float>("速度");
    Entity Add(int id)
    {
        var entity = w.Create(id);
        w.Set(entity, a, id);
        w.Set(entity, b, new Point(id, -id));
        w.Set(entity, c, (byte)1);
        w.Set(entity, d, 10L);
        w.Set(entity, f, 0.5f);
        return entity;
    }

    var first = Add(0);
    var last = Add(192);
    using var cache = w.Cache(a, b);
    Reject<ArgumentException>(() => w.Select(a).Use(cache));
    var selection = w.Select(a, b, c, d, f).Project(b, a).Use(cache);
    var query = selection.Build(new() { RebuildThreshold = 0.5 });
    var copy = selection.Build(new() { ShareColumns = false, Refresh = RefreshMode.Incremental });
    var pair = w.Select(a, b).Use(cache).Build();
    Check(cache.PayloadBytes == 0);
    Check(query.CountMatches() == 2 && cache.Misses == 4 && cache.Hits == 0);
    Check(pair.CountMatches() == 2 && cache.Hits == 4 && cache.PayloadBytes == 32);
    var held = query.Refresh();
    copy.Refresh();
    Check(held.TryGet(last, b, out var point) && point == new Point(192, -192));
    Reject<ArgumentException>(() => held.GetBlock(0).Read(c));
    w.Set(first, c, (byte)2);
    Check(ReferenceEquals(held, query.Refresh()) && query.LastRefresh.BlocksShared == 4);
    w.Set(first, a, 17);
    long hits = cache.Hits;
    Check(pair.CountMatches() == 2 && cache.Misses == 4 && cache.Hits == hits + 4);
    var changed = query.Refresh();
    copy.Refresh();
    Check(query.LastRefresh == new RefreshStats(1, 1, 3, false));
    Check(copy.LastRefresh == new RefreshStats(1, 2, 3, false));
    Check(ReferenceEquals(changed.GetBlock(3), held.GetBlock(3)));
    Check(changed.TryGet(first, a, out int value) && value == 17);
    w.Set(first, a, 18);
    w.Set(last, a, 19);
    query.Refresh();
    Check(query.LastRefresh == new RefreshStats(2, 2, 2, false));
    w.Remove(first, c);
    w.Remove(last, c);
    w.Set(first, c, (byte)1);
    w.Set(last, c, (byte)1);
    query.Refresh();
    Check(query.LastRefresh == new RefreshStats(4, 8, 0, true));

    Check(w.Remove(first, b) && pair.CountMatches() == 1 && cache.Misses == 5);
    w.Set(first, b, new Point(1, 1));
    Check(query.Refresh().Count == 2 && cache.Misses == 6);
    w.Destroy(first);
    var replacement = Add(0);
    var latest = query.Refresh();
    Check(replacement.Generation != first.Generation && !w.IsAlive(first));
    Check(held.GetBlock(0).GetEntity(0) == first && latest.GetBlock(0).GetEntity(0) == replacement);
    Reject<InvalidOperationException>(() => w.Set(first, a, 2));
    Check(!latest.TryGet(first, a, out _) && latest.TryGet(replacement, a, out _));
    Check(!held.TryGet(replacement, a, out _) && held.TryGet(first, a, out int old) && old == 0);
    Check(changed.TryGet(first, a, out int prior) && prior == 17);
    cache.Clear();
    Check(cache.Hits == 0 && cache.Misses == 0 && cache.PayloadBytes == 0);
    Check(pair.CountMatches() == 2 && cache.Misses == 4);
    cache.Dispose();
    Reject<ObjectDisposedException>(() => query.Refresh());
    Reject<ObjectDisposedException>(() => pair.CountMatches());
    Reject<ObjectDisposedException>(() => selection.Build());
    Check(ReferenceEquals(latest, query.Capture()));
}

// 参考模型只保存各列的 ID 到值映射，直接扫描完整 ID 范围。
static void Differential(bool persistent)
{
    const int capacity = 1037, size = 512;
    var w = new World(capacity, size, persistent);
    var columns = Enumerable.Range(0, 9).Select(i => w.Register<int>($"列{i}")).ToArray();
    var model = columns.Select(_ => new Dictionary<int, int>()).ToArray();
    var entities = Enumerable.Range(0, capacity).Select(w.Create).ToArray();
    if (!persistent) Reject<NotSupportedException>(() => w.Cache(columns[0], columns[1]));
    var selection = w.Select(columns[..5]).Any(columns[5], columns[6])
        .Exclude(columns[7], columns[8]).Project(columns[2], columns[0], columns[1]);
    var queries = (from lookup in Enum.GetValues<LookupMode>()
                   from refresh in Enum.GetValues<RefreshMode>()
                   select selection.Build(new QueryOptions
                   {
                       Lookup = lookup, Refresh = refresh, Simd = refresh != RefreshMode.Full
                   })).ToArray();
    var random = new Random(20261229);
    void Set(int id, int field, int value)
    {
        model[field][id] = value;
        w.Set(entities[id], columns[field], value);
    }
    for (int id = 0; id < capacity; id++)
    {
        for (int j = 0; j < 5; j++)
            Set(id, j, j == 0 ? int.MinValue + id : int.MaxValue - j - id);
        Set(id, 5 + id % 2, id);
    }
    Set(0, 1, int.MinValue);
    Set(1, 1, int.MaxValue);
    Set(1, 2, int.MinValue);

    for (int step = 0; step < 18; step++)
    {
        var matches = Enumerable.Range(0, capacity).Where(id =>
            model.Take(5).All(field => field.ContainsKey(id)) &&
            (model[5].ContainsKey(id) || model[6].ContainsKey(id)) &&
            !model[7].ContainsKey(id) && !model[8].ContainsKey(id)).ToArray();
        long expected = 0;
        foreach (int id in matches)
            expected = unchecked(expected + (long)model[0][id] * model[1][id] + model[2][id] + id + 1);

        foreach (var query in queries)
        {
            Check(query.CountMatches() == matches.Length);
            var snapshot = query.Refresh();
            Check(snapshot.Count == matches.Length && snapshot.BlockCount == 3);
            int cursor = 0;
            for (int block = 0; block < 3; block++)
            {
                var part = snapshot.GetBlock(block);
                int begin = cursor;
                while (cursor < matches.Length && matches[cursor] / size == block) cursor++;
                Check(part.Count == cursor - begin && part.Ids.SequenceEqual(matches.AsSpan(begin, cursor - begin)));
                for (int row = 0; row < part.Count; row++)
                {
                    int id = part.Ids[row];
                    Check(part.Generations[row] == entities[id].Generation);
                    for (int field = 0; field < 3; field++)
                        Check(part.Read(columns[field])[row] == model[field][id]);
                }
            }
            for (int id = 0; id < capacity; id++)
            {
                bool found = snapshot.TryGet(entities[id], columns[1], out int value);
                Check(found == (Array.BinarySearch(matches, id) >= 0));
                if (found) Check(value == model[1][id]);
            }
            long Compute(Block block) => Int32Kernels.Checksum(block, columns[0], columns[1], columns[2]);
            Check(snapshot.Sum(block => Int32Kernels.Checksum(block, columns[0], columns[1], columns[2], false),
                ExecutionMode.Serial) == expected);
            Check(snapshot.Sum(Compute, ExecutionMode.Parallel, 2) == expected);
            Check(snapshot.Sum(Compute, ExecutionMode.Auto, 3, 1) == expected);
            Check(snapshot.Sum(block => Int32Wide.Checksum(block, columns[0], columns[1], columns[2]),
                ExecutionMode.Serial) == expected);
        }

        for (int i = 0; i < 140; i++)
        {
            int id = random.Next(capacity), field = random.Next(columns.Length);
            if (random.Next(3) == 0)
                Check(w.Remove(entities[id], columns[field]) == model[field].Remove(id));
            else
                Set(id, field, random.Next(int.MinValue, int.MaxValue));
        }
        int reused = step switch { 0 => 0, 1 => 63, 2 => 64, _ => random.Next(capacity) };
        w.Destroy(entities[reused]);
        entities[reused] = w.Create(reused);
        foreach (var field in model) field.Remove(reused);
        for (int field = 0; field < 6; field++) Set(reused, field, random.Next());
    }
}

static async Task WorkerScheduling()
{
    Reject<ArgumentOutOfRangeException>(() => new SnapshotWorkers(0));
    Reject<ArgumentOutOfRangeException>(() => new SnapshotWorkers(257));
    var w = new World(256, 64);
    var x = w.Register<int>("x");
    var y = w.Register<int>("y");
    var z = w.Register<int>("z");
    var query = w.Select(x, y, z).Build();
    var empty = query.Refresh();
    foreach (int id in new[] { 0, 1, 2, 3, 128, 129, 192, 193 })
    {
        var e = w.Create(id);
        w.Set(e, x, int.MinValue);
        w.Set(e, y, id % 2 == 0 ? int.MinValue : int.MaxValue);
        w.Set(e, z, -1);
    }
    var snapshot = query.Refresh();
    using var pool = new SnapshotWorkers(5);
    Reject<ArgumentOutOfRangeException>(() => pool.Sum(snapshot, _ => 1, 0));
    Check(pool.Sum(empty, b => Int32Wide.Checksum(b, x, y, z) + 1, 1) == 4);
    using (var single = new SnapshotWorkers(1))
        Check(single.Sum(snapshot, b => b.Count, 1) == 8);

    var blocks = Enumerable.Range(0, snapshot.BlockCount).Select(snapshot.GetBlock).ToArray();
    for (int round = 0; round < 96; round++)
    {
        if (round == 48) await Task.Delay(20);
        var visits = new int[4];
        var threads = new int[4];
        int minimum = (round % 3) switch { 0 => 1, 1 => 4, _ => 5 };
        long sum = pool.Sum(snapshot, b =>
        {
            int i = Array.IndexOf(blocks, b);
            Interlocked.Increment(ref visits[i]);
            threads[i] = Environment.CurrentManagedThreadId;
            return long.MaxValue - round - b.Count;
        }, minimum);
        Check(sum == -12L - 4L * round && visits.All(n => n == 1));
        Check(threads.Distinct().Count() == (minimum == 1 ? 4 : minimum == 4 ? 2 : 1));
        if (minimum == 4) Check(threads[0] == threads[1] && threads[2] == threads[3]);
    }

    using var entered = new ManualResetEventSlim();
    using var release = new ManualResetEventSlim();
    var active = Task.Run(() => pool.Sum(snapshot, b =>
    {
        if (b == blocks[0])
        {
            Reject<InvalidOperationException>(() => pool.Sum(snapshot, _ => 0));
            entered.Set();
            Check(release.Wait(TimeSpan.FromSeconds(10)));
        }
        return b.Count;
    }, 1));
    try
    {
        Check(entered.Wait(TimeSpan.FromSeconds(10)));
        Reject<InvalidOperationException>(() => pool.Sum(snapshot, _ => 0));
        Reject<InvalidOperationException>(pool.Dispose);
    }
    finally { release.Set(); }
    Check(await active == 8);

    using var started = new ManualResetEventSlim();
    using var failed = new ManualResetEventSlim();
    int completed = 0;
    Reject<ArithmeticException>(() => pool.Sum(snapshot, b =>
    {
        if (b == blocks[0])
        {
            Check(started.Wait(TimeSpan.FromSeconds(10)));
            failed.Set();
            throw new ArithmeticException();
        }
        if (b == blocks[2])
        {
            started.Set();
            Check(failed.Wait(TimeSpan.FromSeconds(10)));
            Volatile.Write(ref completed, 1);
        }
        return 0;
    }, 1));
    Check(Volatile.Read(ref completed) == 1);
    Check(pool.Sum(snapshot, b => b.Count, 1) == 8);
    InterruptedSum(pool, snapshot);
    await Task.Delay(20);
    pool.Dispose();
    pool.Dispose();
    Reject<ObjectDisposedException>(() => pool.Sum(snapshot, _ => 0));
}

static void InterruptedSum(SnapshotWorkers pool, Snapshot snapshot)
{
    var timeout = TimeSpan.FromSeconds(5);
    using var blocked = new CountdownEvent(snapshot.BlockCount - 1);
    using var release = new ManualResetEventSlim();
    int finished = 0, finishedAtThrow = -1, interrupted = 0;
    Exception? error = null;
    var submitter = new Thread(() =>
    {
        try
        {
            var caller = Thread.CurrentThread;
            pool.Sum(snapshot, b =>
            {
                if (Thread.CurrentThread != caller)
                {
                    blocked.Signal();
                    Check(release.Wait(TimeSpan.FromSeconds(15)));
                }
                Interlocked.Increment(ref finished);
                return b.Count;
            }, 1);
        }
        catch (Exception ex)
        {
            finishedAtThrow = Volatile.Read(ref finished);
            error = ex;
        }
    }) { IsBackground = true };

    // 确认中断已送达再放行后台回调，避免正常唤醒抢先结束等待。
    void OnThrow(object? sender, System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs args)
    {
        if (args.Exception is ThreadInterruptedException && Thread.CurrentThread == submitter)
            Volatile.Write(ref interrupted, 1);
    }
    submitter.Start();
    AppDomain.CurrentDomain.FirstChanceException += OnThrow;
    try
    {
        Check(blocked.Wait(timeout));
        Check(SpinWait.SpinUntil(() => submitter.ThreadState.HasFlag(ThreadState.WaitSleepJoin), timeout));
        submitter.Interrupt();
        Check(SpinWait.SpinUntil(() => Volatile.Read(ref interrupted) == 1, timeout));
        Check(!submitter.Join(50));
    }
    finally
    {
        AppDomain.CurrentDomain.FirstChanceException -= OnThrow;
        release.Set();
        Check(submitter.Join(timeout));
    }
    Check(error is ThreadInterruptedException && finishedAtThrow == snapshot.BlockCount);
    Check(pool.Sum(snapshot, b => b.Count, 1) == snapshot.Count);
}

static async Task Publication()
{
    var w = new World(513, 64);
    var column = w.Register<int>("轮次");
    var entities = Enumerable.Range(0, 9).Select(i => w.Create(i * 64)).ToArray();
    var query = w.Select(column).Build(new() { Refresh = RefreshMode.Incremental });
    void Publish(int round)
    {
        foreach (var entity in entities) w.Set(entity, column, round);
        query.Refresh();
    }

    Publish(0);
    long initial = query.Capture().Version;
    var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    async Task Reader()
    {
        var held = query.Capture();
        await start.Task;
        for (int i = 0; i < 128; i++)
        {
            var snapshot = query.Capture();
            long expected = (snapshot.Version - initial) / entities.Length;
            foreach (var entity in entities)
                Check(snapshot.TryGet(entity, column, out int value) && value == expected);
            await Task.Yield();
        }
        await done.Task;
        Check(held.Sum(b => b.Read(column)[0], ExecutionMode.Parallel, 2) == 0);
        Check(query.Capture().Sum(b => b.Read(column)[0]) == 128 * entities.Length);
    }

    // 所有读者先持有首版，再放行写者和读者。结束后再次验证首版。
    var readers = Enumerable.Range(0, 4).Select(_ => Reader()).ToArray();
    start.SetResult();
    for (int round = 1; round <= 128; round++)
    {
        Publish(round);
        await Task.Yield();
    }
    done.SetResult();
    await Task.WhenAll(readers);
}

readonly record struct Point(int X, int Y);
