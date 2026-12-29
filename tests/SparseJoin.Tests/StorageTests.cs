using System.Runtime.CompilerServices;
using SparseJoin;

internal static class StorageTests
{
    internal static void Run()
    {
        foreach (bool persistent in new[] { true, false })
        {
            LiveRead(persistent);
            Pages(persistent);
            Adaptive(persistent);
            Differential(persistent);
        }
        Compact();
        Differential(true, compact: true);
    }

    private static void Check(bool ok, [CallerArgumentExpression(nameof(ok))] string? expression = null)
    {
        if (!ok) throw new InvalidOperationException($"存储校验失败，{expression}");
    }

    private static void Reject<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"预期异常 {typeof(T).Name}");
    }

    private static void LiveRead(bool persistent)
    {
        var world = new World(131, 64, persistent);
        var other = new World(131);
        var foreign = other.Create(63);
        var foreignColumn = other.Register<int>("外部");
        var columns = new List<Column<int>> { world.Register<int>("稠密"), world.Register<int>("分页", 16) };
        if (persistent) columns.Add(world.RegisterCompact<int>("紧凑"));
        var lower = world.Create(15);
        var entity = world.Create(63);
        foreach (var column in columns)
        {
            Check(!world.TryGet(entity, column, out int missing) && missing == 0);
            world.Set(entity, column, 7);
            world.Set(lower, column, 42);
            var held = world.Select(column).Build().Refresh();
            world.Set(entity, column, -3);
            long version = world.Version;
            Check(world.TryGet(entity, column, out int value) && value == -3);
            Check(held.TryGet(entity, column, out int previous) && previous == 7);
            Check(!world.TryGet(foreign, column, out value) && value == 0);
            Check(!world.TryGet(default, column, out value) && value == 0);
            Reject<ArgumentNullException>(() => world.TryGet<int>(entity, null!, out _));
            Reject<ArgumentException>(() => world.TryGet(entity, foreignColumn, out _));
            Check(world.Version == version);
            world.Remove(lower, column);
            Check(world.TryGet(entity, column, out value) && value == -3);
            world.Destroy(entity);
            Check(!world.TryGet(entity, column, out value) && value == 0);
            var next = world.Create(entity.Id);
            world.Set(next, column, 0);
            Check(!world.TryGet(entity, column, out value) && value == 0);
            Check(world.TryGet(next, column, out value) && value == 0);
            Check(held.TryGet(entity, column, out previous) && previous == 7);
            world.Remove(next, column);
            Check(!world.TryGet(next, column, out value) && value == 0);
            entity = next;
        }
    }

    private static void Pages(bool persistent)
    {
        var w = new World(131, 64, persistent);
        var first = w.Create(0);
        var next = w.Create(15);
        var tail = w.Create(130);
        var dense = w.Register<int>("稠密");
        var flags = w.Register<byte>("标记", 1);
        Check(dense.AllocatedValueBytes == 131 * sizeof(int) && flags.AllocatedValueBytes == 0);
        long version = w.Version;
        var values = w.Import<long>("值", [new(130, -3), new(0, 0), new(15, 7)], 16);
        Check(w.Version == version + 1 && values.AllocatedValueBytes == 19 * sizeof(long));
        foreach (var entity in new[] { first, next, tail }) w.Set(entity, flags, (byte)0);
        Check(flags.AllocatedValueBytes == 3);
        var query = w.Select(values, flags).Build(new() { Lookup = LookupMode.Adaptive, Refresh = RefreshMode.Incremental });
        var held = query.Refresh();
        Check(held.Count == 3 && held.TryGet(first, values, out long zero) && zero == 0);

        version = w.Version;
        foreach (int invalid in new[] { -1, 0, 3 })
            Reject<ArgumentOutOfRangeException>(() => w.Register<int>("无效页", invalid));
        Reject<ArgumentException>(() => w.Import<int>("重复", [new(0, 1), new(0, 2)], 8));
        Reject<ArgumentOutOfRangeException>(() => w.Import<int>("越界", [new(0, 1), new(131, 2)], 8));
        Reject<InvalidOperationException>(() => w.Import<int>("空位", [new(0, 1), new(16, 2)], 8));
        Check(w.Version == version && ReferenceEquals(query.Refresh(), held));

        w.Set(first, values, 9L);
        var changed = query.Refresh();
        Check(query.LastRefresh == new RefreshStats(1, 1, 2, false));
        Check(ReferenceEquals(held.GetBlock(2), changed.GetBlock(2)));
        Check(changed.TryGet(first, values, out long updated) && updated == 9);
        Check(w.Remove(first, values) && !w.Remove(first, values));
        Check(values.AllocatedValueBytes == 19 * sizeof(long));
        w.Destroy(next);
        Check(values.AllocatedValueBytes == 3 * sizeof(long) && flags.AllocatedValueBytes == 2);
        w.Destroy(tail);
        Check(values.AllocatedValueBytes == 0 && flags.AllocatedValueBytes == 1);
        var replacement = w.Create(130);
        w.Set(replacement, values, 0L);
        w.Set(replacement, flags, (byte)2);
        var latest = query.Refresh();
        Check(latest.Count == 1 && values.AllocatedValueBytes == 3 * sizeof(long));
        Check(!latest.TryGet(tail, values, out _) && !held.TryGet(replacement, values, out _));
        Check(latest.TryGet(replacement, values, out long fresh) && fresh == 0);
        Check(held.TryGet(tail, values, out long old) && old == -3);
        Check(w.Remove(replacement, values) && values.AllocatedValueBytes == 0);
        Check(query.Refresh().Count == 0);
    }

    private static void Adaptive(bool persistent)
    {
        var w = new World(520, 256, persistent);
        var column = w.Register<int>("索引", 1024);
        for (int i = 0; i < w.Capacity; i++)
        {
            var e = w.Create(i);
            if (i is >= 12 and < 40 || (i >= 256 && i < 280 && i % 2 == 0) || i is 512 or 519)
                w.Set(e, column, -i);
        }
        Check(column.AllocatedValueBytes == 520 * sizeof(int));
        var query = w.Select(column).Build(new() { Lookup = LookupMode.Adaptive });
        var snapshot = query.Refresh();
        // 中间块 12 行恰好达到 48 字节的 Rank 成本，首块连续，尾块只有两行。
        Check(snapshot.IndexBytes == 48 && snapshot.Count == 42);
        foreach (int id in new[] { 0, 11, 40, 255, 257, 514 })
            Check(!snapshot.TryGet(w.GetEntity(id), column, out _));
        foreach (int id in new[] { 12, 39, 256, 278, 512, 519 })
            Check(snapshot.TryGet(w.GetEntity(id), column, out int n) && n == -id);
        w.Remove(w.GetEntity(256), column);
        var sparse = query.Refresh();
        Check(sparse.IndexBytes == 0 && sparse.TryGet(w.GetEntity(278), column, out int value) && value == -278);
        Check(!sparse.TryGet(w.GetEntity(256), column, out _) && snapshot.IndexBytes == 48);
    }

    private static void Compact()
    {
        var transient = new World(131, 64, persistentBitmaps: false);
        Reject<NotSupportedException>(() => transient.RegisterCompact<int>("紧凑"));
        Reject<NotSupportedException>(() => transient.ImportCompact<int>("紧凑", []));
        var w = World.CreateDense(131, 64);
        var empty = w.RegisterCompact<byte>("标记");
        Check(empty.AllocatedValueBytes == 0 && w.Version == 131);
        w.Destroy(w.GetEntity(129));
        long version = w.Version;
        Reject<ArgumentException>(() => w.ImportCompact<int>("重复", [new(63, 1), new(63, 2)]));
        Reject<ArgumentOutOfRangeException>(() => w.ImportCompact<int>("越界", [new(0, 1), new(131, 2)]));
        Reject<InvalidOperationException>(() => w.ImportCompact<int>("空位", [new(0, 1), new(129, 2)]));
        Check(w.Version == version);

        var entries = new[] { 0, 31, 63, 64, 127, 128, 130 }
            .Select(id => new ComponentEntry<int>(id, -id)).ToArray();
        new Random(20261229).Shuffle(entries);
        var values = w.ImportCompact<int>("紧凑", entries);
        Check(w.Version == version + 1 && values.AllocatedValueBytes == entries.Length * sizeof(int));
        var dense = w.Import<int>("稠密", entries);
        var paged = w.Import<int>("分页", entries, 16);
        var mixed = w.Select(values, dense, paged).Build().Refresh();
        Check(mixed.Count == entries.Length);
        foreach (var e in entries)
        foreach (var column in new[] { values, dense, paged })
            Check(mixed.TryGet(w.GetEntity(e.Id), column, out int v) && v == e.Value);

        var query = w.Select(values).Build(new() { Refresh = RefreshMode.Incremental });
        var held = query.Refresh();
        var old = w.GetEntity(63);
        w.Set(old, values, 777);
        Check(values.AllocatedValueBytes == 7 * sizeof(int));
        for (int id = 62; id > 0; id--) w.Set(w.GetEntity(id), values, id);
        Check(values.AllocatedValueBytes == 68 * sizeof(int));
        Check(w.Remove(w.GetEntity(0), values));
        var shifted = query.Refresh();
        for (int id = 1; id <= 63; id++)
            Check(shifted.TryGet(w.GetEntity(id), values, out int v) && v == (id == 63 ? 777 : id));
        w.Destroy(old);
        var replacement = w.Create(63);
        w.Set(replacement, values, 0);
        var latest = query.Refresh();
        Check(!latest.TryGet(old, values, out _) && !held.TryGet(replacement, values, out _));
        Check(latest.TryGet(replacement, values, out int current) && current == 0);
        for (int id = 1; id <= 63; id++) w.Remove(w.GetEntity(id), values);
        Check(values.AllocatedValueBytes == 4 * sizeof(int));
        foreach (int id in new[] { 64, 127, 128, 130 }) w.Destroy(w.GetEntity(id));
        Check(values.AllocatedValueBytes == 0 && query.Refresh().Count == 0);
        foreach (var e in entries)
        {
            var block = held.GetBlock(e.Id / 64);
            var entity = block.GetEntity(block.Ids.IndexOf(e.Id));
            Check(held.TryGet(entity, values, out int v) && v == e.Value);
        }
    }

    private static void Differential(bool persistent, bool compact = false)
    {
        var w = new World(397, 192, persistent);
        var entities = Enumerable.Range(0, w.Capacity).Select(w.Create).ToArray();
        var values = compact ? w.RegisterCompact<int>("紧凑") : w.Register<int>("跨块值页", 128);
        var other = w.Register<long>("小页", 8);
        var model = new Dictionary<int, int>();
        var members = new HashSet<int>();
        var query = w.Select(values, other).Build(new() { Lookup = LookupMode.Adaptive, ReusePreviousLayout = true });
        var random = new Random(20261229);
        for (int round = 0; round < 24; round++)
        {
            for (int i = 0; i < 120; i++)
            {
                int id = random.Next(w.Capacity);
                var entity = entities[id];
                switch (random.Next(8))
                {
                    case 0:
                        w.Destroy(entity);
                        entities[id] = w.Create(id);
                        model.Remove(id);
                        members.Remove(id);
                        break;
                    case 1:
                        Check(w.Remove(entity, values) == model.Remove(id));
                        break;
                    case 2:
                        Check(w.Remove(entity, other) == members.Remove(id));
                        break;
                    case 3 or 4:
                        w.Set(entity, other, -(long)id);
                        members.Add(id);
                        break;
                    default:
                        int value = random.Next(int.MinValue, int.MaxValue);
                        w.Set(entity, values, value);
                        model[id] = value;
                        break;
                }
            }
            var snapshot = query.Refresh();
            Check(snapshot.Count == model.Keys.Count(members.Contains));
            foreach (var e in entities)
            {
                bool found = snapshot.TryGet(e, values, out int n);
                Check(found == (model.ContainsKey(e.Id) && members.Contains(e.Id)));
                if (!found) continue;
                Check(n == model[e.Id] && snapshot.TryGet(e, other, out long m) && m == -e.Id);
            }
        }
    }
}
