using System.Runtime.CompilerServices;
using SparseJoin;

internal static class JournalTests
{
    internal static void Run()
    {
        Compare(true);
        Compare(false);
        SameBlockRuns();
        Projections();
    }

    private static void Check(bool ok, [CallerLineNumber] int line = 0)
    {
        if (!ok) throw new InvalidOperationException($"变更回归校验失败，第 {line} 行");
    }

    private static void SameBlockRuns()
    {
        var world = World.CreateDense(1024 * 64, 64);
        var a = world.GetEntity(0);
        var b = world.GetEntity(64);
        var values = world.Register<int>("值");
        var noise = world.Register<int>("无关");
        var query = world.Select(values).Build(new QueryOptions { Refresh = RefreshMode.Incremental });
        var counter = world.Select(values).BuildCounter();
        Check(query.Refresh().Count == 0 && counter.CountMatches() == 0);

        for (int i = 0; i < 257; i++) world.Set(a, values, i);
        var first = query.Refresh();
        Check(first.Count == 1 && first.TryGet(a, values, out int x) && x == 256);
        Check(counter.CountMatches() == 1 && counter.LastRecomputedBlocks == 1);

        for (int i = 0; i < 512; i++) world.Set(a, noise, i);
        Check(ReferenceEquals(query.Refresh(), first));
        Check(counter.CountMatches() == 1 && counter.LastRecomputedBlocks == 0);

        // A → B → A，最后一段覆盖整份日志，仍须找回 B 的新增成员。
        world.Set(a, values, -1);
        world.Set(b, values, 42);
        for (int i = 0; i < 512; i++) world.Set(a, values, i);
        var both = query.Refresh();
        Check(both.Count == 2 && both.TryGet(a, values, out x) && x == 511);
        Check(both.TryGet(b, values, out int y) && y == 42);
        Check(counter.CountMatches() == 2 && counter.LastRecomputedBlocks == 1);

        world.Import<int>("独立导入", [new(0, 9)]);
        Check(ReferenceEquals(query.Refresh(), both) && counter.CountMatches() == 2);
        world.Destroy(b);
        var replacement = world.Create(b.Id);
        for (int i = 0; i < 510; i++) world.Set(replacement, values, i);
        var latest = query.Refresh();
        Check(latest.Count == 2 && !latest.TryGet(b, values, out _));
        Check(latest.TryGet(replacement, values, out y) && y == 509);
        Check(counter.CountMatches() == 2 && counter.LastRecomputedBlocks == 1);
    }

    private sealed class InterruptedBatch : IBlockExecutor
    {
        public void Execute(BlockWork work)
        {
            work.Invoke(0);
            throw new OperationCanceledException();
        }
    }

    private static void Projections()
    {
        var world = World.CreateDense(1);
        var other = World.CreateDense(1);
        var entity = world.GetEntity(0);
        var fields = Enumerable.Range(0, 4).Select(i => world.Register<int>($"列{i}")).ToArray();
        var foreign = Enumerable.Range(0, 4).Select(i => other.Register<int>($"列{i}")).ToArray();
        for (int i = 0; i < fields.Length; i++) world.Set(entity, fields[i], 10 + i);

        static void Reject(Action read)
        {
            try { read(); }
            catch (ArgumentException) { return; }
            throw new InvalidOperationException("意外接受了其他世界或未投影的列");
        }

        foreach (int[] slots in new int[][] { [1, 2, 3], [1, 3], [3, 2, 1], [] })
        {
            var snapshot = world.Select(fields).Project(slots.Select(i => fields[i]).ToArray()).Build().Refresh();
            var block = snapshot.GetBlock(0);
            Check(block.GetEntity(0) == entity);
            for (int i = 0; i < fields.Length; i++)
            {
                Reject(() => block.Read(foreign[i]));
                Reject(() => snapshot.TryGet(entity, foreign[i], out _));
                if (slots.Contains(i))
                {
                    Check(block.Read(fields[i])[0] == 10 + i);
                    Check(snapshot.TryGet(entity, fields[i], out int value) && value == 10 + i);
                }
                else
                {
                    Reject(() => block.Read(fields[i]));
                    Reject(() => snapshot.TryGet(entity, fields[i], out _));
                }
            }
        }
    }

    private static void Compare(bool persistent)
    {
        const int width = 64, last = 517 * width + 10;
        var world = new World(last + 1, width, persistent);
        var entities = Enumerable.Range(0, last + 1).Select(world.Create).ToArray();
        var values = world.Register<int>("值");
        var hidden = world.Register<byte>("隐藏");
        var noise = world.Register<int>("无关");
        var model = new int?[last + 1];
        void Set(int id, int value)
        {
            world.Set(entities[id], values, value);
            model[id] = value;
        }

        // 前三块依次连续、单孔、多孔。其余每块仅写一行，末块写到容量边界。
        for (int id = 0; id < 3 * width; id++)
            if (id != 91 && id != 129 && id != 161 && id != 190) Set(id, 7 * id - 11);
        for (int id = 3 * width; id < last; id += width) Set(id, -id);
        Set(last, 17);
        world.Set(entities[1], hidden, (byte)0);
        var options = new QueryOptions { Refresh = RefreshMode.Incremental, Lookup = LookupMode.Adaptive };
        var fast = world.Select(values).Build(options);
        var slow = world.Select(values).Exclude(hidden).Build(options);
        var frequent = world.Select(values).BuildCounter();
        var delayed = world.Select(values).Exclude(hidden).BuildCounter();
        void VerifyCount(MatchCounter counter, int rebuilt)
        {
            int expected = model.Count(value => value.HasValue);
            if (counter == delayed) expected--; // 仅编号 1 被隐藏，且始终有值。
            Check(counter.CountMatches() == expected && counter.LastRecomputedBlocks == rebuilt);
        }

        // 逐 ID 扫描独立参考数据，按预期行号核对投影和代次，不以另一次查询充当真值。
        long Verify(Snapshot snapshot, bool exclude = false)
        {
            int count = 0;
            long expected = 0;
            for (int b = 0; b < snapshot.BlockCount; b++)
            {
                var block = snapshot.GetBlock(b);
                var data = block.Read(values);
                int row = 0;
                for (int id = b * width; id < (b + 1) * width && id <= last; id++)
                {
                    if (model[id] is not int value || (exclude && id == 1)) continue;
                    Check(block.GetEntity(row) == entities[id] && data[row] == value);
                    expected += (long)value * (id + 1) + entities[id].Generation;
                    row++;
                }
                Check(block.Count == row && data.Length == row);
                if (row == 0) expected += 13;
                count += row;
            }
            Check(snapshot.Count == count && snapshot.BlockCount == last / width + 1);
            return expected;
        }

        var sum = new IncrementalSum(block =>
        {
            if (block.Count == 0) return 13;
            long result = 0;
            var data = block.Read(values);
            for (int i = 0; i < data.Length; i++)
                result += (long)data[i] * (block.Ids[i] + 1) + block.Generations[i];
            return result;
        });
        var original = fast.Refresh();
        long initial = Verify(original);
        Check(sum.Sum(original) == initial);
        var lagging = slow.Refresh();
        long initialFiltered = Verify(lagging, true);
        VerifyCount(frequent, original.BlockCount);
        VerifyCount(delayed, original.BlockCount);
        world.Import<int>("独立导入", [new(last, 1), new(0, 3)]);
        world.Set(entities[65], noise, 11);
        Check(ReferenceEquals(fast.Refresh(), original));
        VerifyCount(frequent, 0);
        VerifyCount(delayed, 0);

        Set(last, 23);
        Set(0, 70);
        Set(last, -71);
        var next = fast.Refresh();
        long nextTotal = Verify(next);
        Check(sum.Sum(next) == nextTotal && sum.LastRecomputedBlocks == 2);
        Check(ReferenceEquals(slow.Capture(), lagging));
        VerifyCount(frequent, 0);
        VerifyCount(delayed, 0);

        // 两个计数器从同一版本出发。第 1、256、301 次写入分别新增一个不同块的成员。
        Set(91, 12345);
        for (int i = 0; i < 300; i++)
        {
            int id = (303 - i) * width;
            if (i % 10 == 0) world.Set(entities[id], noise, i);
            else Set(i is 254 or 299 ? id + 1 : id, i * 3);
            if (i == 254) VerifyCount(frequent, 2);
            if (i % 75 == 74) Verify(fast.Refresh());
        }
        VerifyCount(frequent, 1);
        VerifyCount(delayed, 3);
        var skipped = fast.Capture();
        long skippedTotal = Verify(skipped);
        Check(sum.Sum(skipped) == skippedTotal);
        var caughtUp = slow.Refresh();
        Check(sum.Sum(caughtUp) == Verify(caughtUp, true));
        Check(sum.Sum(lagging) == initialFiltered && sum.Sum(next) == nextTotal);

        var stale = entities[last];
        world.Destroy(stale);
        Check(!world.IsAlive(stale));
        entities[last] = world.Create(last);
        Check(entities[last].Generation == stale.Generation + 1 && !world.IsAlive(stale));
        Set(last, -71);
        Check(world.Remove(entities[90], values));
        model[90] = null;
        VerifyCount(frequent, 2);
        VerifyCount(delayed, 2);
        var replaced = fast.Refresh();
        long latest = Verify(replaced);
        Check(!replaced.TryGet(stale, values, out _) && original.TryGet(stale, values, out int old) && old == 17);
        Check(!original.TryGet(entities[last], values, out _));
        Check(sum.Sum(skipped) == skippedTotal);
        try
        {
            sum.Sum(replaced, new InterruptedBatch());
            throw new InvalidOperationException("执行器异常未传播");
        }
        catch (OperationCanceledException) { }
        Check(sum.Sum(replaced) == latest && sum.LastRecomputedBlocks == 2);
        Check(sum.Sum(original) == initial);

        var small = new World(65, width);
        var empty = small.Select(small.Register<int>("空列")).Build().Refresh();
        Check(sum.Sum(empty) == 26);
        Check(sum.Sum(replaced) == latest);
        var filtered = slow.Refresh();
        Check(sum.Sum(filtered) == Verify(filtered, true));
    }
}
