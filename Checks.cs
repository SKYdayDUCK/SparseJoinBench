static class Checks
{
    public static void Run()
    {
        Check("空 ID 范围", 0, [], [], []);
        Check("空列", 65, [new(64, 5)], [], [new(64, 3)]);
        Check("同页两两相交但无共同元素", 256,
            [new(64, 1), new(1, 2)], [new(2, 3), new(64, 4)], [new(1, 5), new(2, 6)]);
        Check("乱序跨字、页与尾项", 16391,
            [new(256, 8), new(16384, -5), new(63, 0), new(16390, 2), new(0, 1), new(64, -3), new(255, 4), new(16383, 6)],
            [new(16383, 8), new(64, 9), new(0, -7), new(255, -9), new(63, 2), new(256, 5), new(16390, 11), new(16384, 4)],
            [new(63, 1), new(16390, -1), new(256, 2), new(64, 3), new(255, 0), new(16384, 7), new(16383, -2)]);
        Check("第一列最短", 3,
            [new(2, -5)], [new(2, 0), new(1, 3)], [new(1, 7), new(2, int.MinValue)]);
        Check("第二列最短", 3,
            [new(2, 5), new(0, -1)], [new(0, 8)], [new(1, 4), new(0, -5), new(2, 6)]);

        // 大量乘积累加越过 long 边界，非整除长度同时覆盖并行分区及向量尾项。
        const int size = 1_056_779;
        var ids = Enumerable.Range(0, size);
        Check("并行极值", size,
            ids.Select(i => new Entry(i, int.MinValue + i)).ToArray(),
            ids.Reverse().Select(i => new Entry(i, int.MaxValue - i)).ToArray(),
            ids.Select(i => new Entry((i + 17) % size, i - 700_000)).ToArray());

        Reject<ArgumentOutOfRangeException>(() => new JoinSnapshot(-1, [], [], []));
        Reject<ArgumentOutOfRangeException>(() => new JoinSnapshot(2, [new(-1, 1)], [], []));
        Reject<ArgumentOutOfRangeException>(() => new JoinSnapshot(2, [], [new(2, 0)], []));
        Reject<ArgumentException>(() => new JoinSnapshot(2, [], [], [new(1, 0), new(1, 3)]));
        CheckPublication().GetAwaiter().GetResult();
    }

    private static void Reject<T>(Action create) where T : ArgumentException
    {
        try { create(); }
        catch (T) { return; }
        throw new InvalidOperationException($"未拒绝非法输入，预期 {typeof(T).Name}");
    }

    private static void Check(string scenario, int universe, Entry[] x, Entry[] y, Entry[] z)
    {
        var b = y.ToDictionary(item => item.Id, item => item.Value);
        var c = z.ToDictionary(item => item.Id, item => item.Value);
        int hits = 0;
        long expected = 0;
        foreach (var (id, value) in x)
        {
            if (!b.TryGetValue(id, out int second) || !c.TryGetValue(id, out int third)) continue;
            hits++;
            expected = unchecked(expected + (long)value * second + third + id + 1);
        }

        var snapshot = new JoinSnapshot(universe, x, y, z);
        Array.Clear(x);
        Array.Clear(y);
        Array.Clear(z);
        if (snapshot.Count != hits || snapshot.Query() != expected)
            throw new InvalidOperationException($"{scenario} 查询与字典参考结果不符");
    }

    private static async Task CheckPublication()
    {
        const int size = 131_093;
        var ids = Enumerable.Range(0, size);
        var previous = new JoinSnapshot(size,
            ids.Select(id => new Entry(id, -3)).ToArray(),
            ids.Select(id => new Entry(id, 4)).ToArray(),
            ids.Select(id => new Entry(id, 7)).ToArray());
        long expected = ids.Sum(id => id - 4L);
        var next = new JoinSnapshot(2, [new(1, 2)], [new(1, 3)], [new(1, 7)]);
        var source = new SnapshotSource(previous);
        var published = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task Reader()
        {
            var held = source.Capture();
            await published.Task;
            if (held.Query() != expected || source.Capture().Query() != 15)
                throw new InvalidOperationException("发布后旧快照或新快照结果错误");
        }

        // 每个读者同步捕获旧版本并挂起，发布后异步放行。
        var readers = Enumerable.Range(0, 10).Select(_ => Reader()).ToArray();
        source.Publish(next);
        published.SetResult();
        await Task.WhenAll(readers).WaitAsync(TimeSpan.FromSeconds(15));

        async Task ReadDuringPublication()
        {
            for (int i = 0; i < 64; i++)
            {
                await Task.Yield();
                long sum = source.Capture().Query();
                if (sum != expected && sum != 15)
                    throw new InvalidOperationException("交替发布期间读取到不完整的快照");
            }
        }

        async Task PublishAlternately()
        {
            for (int i = 0; i < 64; i++)
            {
                source.Publish(i % 2 == 0 ? previous : next);
                await Task.Yield();
            }
        }

        await Task.WhenAll(ReadDuringPublication(), ReadDuringPublication(), PublishAlternately())
            .WaitAsync(TimeSpan.FromSeconds(15));
    }
}
