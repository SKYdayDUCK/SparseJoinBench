static class Checks
{
    public static void Run()
    {
        Check("空集", [], [64, 0], [0, 64]);
        Check("同页无共同元素", [64, 1], [2, 64], [1, 2]);
        // 三分区的字、页切点两侧均有命中，另有只属于两列的 ID。
        int[] edges = [5375, 5376, 5439, 5440, 10943, 10944, 11007, 11008, 16390];
        Check("非整除分区", [.. edges, 7, 8], [7, .. edges, 9], [8, 9, .. edges]);

        // 256、16383 各自独占一页，最后一次替换直接删除 dense 尾项。
        // B、C 同时包含所有替换 ID，让恢复后遗留的位也能被查询发现。
        Check("跨字、页和摘要边界",
            [256, 16384, 63, 16390, 0, 64, 255, 16383],
            [16383, 1, 0, 64, 257, 255, 16385, 2, 16384, 16382, 16390, 63, 258, 16386, 256, 16381],
            [63, 16390, 258, 16383, 0, 2, 16385, 256, 16381, 255, 1, 64, 16386, 16382, 257, 16384],
            [1, 257, 16385, 16382, 258, 16386, 16381, 2]);
        CheckPublication().GetAwaiter().GetResult();
    }

    private static void Check(string scenario, int[] x, int[] y, int[] z, params int[] replacements)
    {
        const int size = 16391;
        var b = new Store(size, y, 239);
        var c = new Store(size, z, 349);
        int[] hits = x.Intersect(y).Intersect(z).ToArray();
        long filter = hits.Sum(id => id + 1L);
        long read = hits.Sum(id => (long)(id ^ 113) * (id ^ 239) + (id ^ 349) + id + 1);
        long churn = x.Zip(replacements, (id, next) => (long)id + next + 2).Sum();

        for (int method = 0; method < 5; method++)
        {
            var a = new Store(size, x, 113);
            void CheckQuery()
            {
                if (Store.Query(method, a, b, c, false) != filter || Store.Query(method, a, b, c, true) != read)
                    throw new InvalidOperationException($"{scenario} 方法 {method} 查询与参考结果不符");
            }

            CheckQuery();
            if (replacements.Length == 0) continue;
            if (a.Mutate(method, replacements) != churn || a.Count != x.Length ||
                !a.Ids.SequenceEqual(x) || !a.Data.SequenceEqual(x.Select(id => id ^ 113)))
                throw new InvalidOperationException($"{scenario} 方法 {method} 替换或恢复数据失败");
            for (int id = 0; id < size; id++)
            {
                int expected = Array.IndexOf(x, id);
                if (a.Flat(id) != expected || a.Page(id) != expected)
                    throw new InvalidOperationException($"{scenario} 方法 {method} 恢复 ID {id} 的索引失败");
            }
            CheckQuery();
        }

        var snapshot = new JoinSnapshot(size, x, y, z);
        Array.Clear(x);
        Array.Clear(y);
        Array.Clear(z);
        foreach (int degree in new[] { 1, 2, 3, 13 })
        for (int method = 0; method < 5; method++)
        {
            if (snapshot.Query(method, false, degree) != filter || snapshot.Query(method, true, degree) != read)
                throw new InvalidOperationException($"{scenario} 方法 {method} 并行度 {degree} 快照查询与参考结果不符");
        }
    }

    private static async Task CheckPublication()
    {
        int[] ids = [0, 63, 64, 256, 16384, 16390];
        var source = new SnapshotSource(new JoinSnapshot(16391, ids, ids, ids));
        var published = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        long expected = ids.Sum(id => (long)(id ^ 113) * (id ^ 239) + (id ^ 349) + id + 1);

        async Task Reader(int index)
        {
            var held = source.Capture();
            await published.Task;
            int method = index % 5;
            if (held.Query(method, true, index < 5 ? 1 : 3) != expected ||
                source.Capture().Query(method, false, 1) != 2)
                throw new InvalidOperationException($"方法 {method} 发布后旧快照或新快照结果错误");
        }

        // 每个读者同步捕获旧版本并挂起，发布后异步放行，同一旧版本可并发查询。
        var readers = Enumerable.Range(0, 10).Select(Reader).ToArray();
        source.Publish(new JoinSnapshot(16391, [1], [1], [1]));
        published.SetResult();
        await Task.WhenAll(readers).WaitAsync(TimeSpan.FromSeconds(15));
    }
}
