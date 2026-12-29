using SparseJoin;

internal static class MatchCounterTests
{
    public static void Run()
    {
        Filters(true);
        Filters(false);
        CacheLifetime();
    }

    private static void Filters(bool persistent)
    {
        var world = new World(129, 64, persistent);
        var a = world.Register<int>("A");
        var b = world.Register<int>("B");
        var c = world.Register<int>("C");
        var d = world.Register<int>("D");
        var other = world.Register<int>("其他");
        var selection = world.Select(a).Any(b, c).Exclude(d);
        var counter = selection.BuildCounter(simd: persistent);
        var second = selection.BuildCounter();
        selection.Exclude(other);
        Expect(counter, 0, 3);
        Expect(counter, 0, 0);
        var first = world.Create(0);
        var last = world.Create(128);
        world.Set(first, a, 1);
        world.Set(last, a, 1);
        world.Set(first, b, 2);
        world.Set(last, c, 3);
        Expect(counter, 2, 2);
        Expect(second, 2, 3);
        world.Set(first, a, 42);
        world.Set(last, other, 4);
        Expect(counter, 2, 0);
        Expect(selection.BuildCounter(), 1, 3);
        world.Set(first, d, 1);
        Expect(counter, 1, 1);
        world.Remove(last, c);
        Expect(counter, 0, 1);
        Expect(second, 0, 2);
        world.Destroy(first);
        var replacement = world.Create(0);
        world.Set(replacement, a, 1);
        world.Set(replacement, c, 1);
        Expect(counter, 1, 1);
        counter.Clear();
        Expect(counter, 1, 3);
        Expect(second, 1, 1);
    }

    private static void CacheLifetime()
    {
        var world = World.CreateDense(128, 64);
        var x = world.Register<int>("X");
        var y = world.Register<int>("Y");
        var e = world.GetEntity(65);
        world.Set(e, x, 1);
        using var cache = world.Cache(x, y);
        var selection = world.Select(x, y).Use(cache);
        var counter = selection.BuildCounter();
        Expect(counter, 0, 2);
        world.Set(e, y, 2);
        Expect(counter, 1, 1);
        counter.Clear();
        Expect(counter, 1, 2);
        if (cache.Hits != 2) throw new InvalidOperationException("计数器清空影响了外部缓存");
        cache.Clear();
        Expect(counter, 1, 0);
        world.Remove(e, x);
        Expect(counter, 0, 1);
        cache.Dispose();
        RejectDisposed(() => counter.CountMatches());
        RejectDisposed(() => selection.BuildCounter());
    }

    private static void Expect(MatchCounter counter, int matches, int recomputed)
    {
        int actual = counter.CountMatches();
        if (actual != matches || counter.LastRecomputedBlocks != recomputed)
            throw new InvalidOperationException($"匹配数/重算块数为 {actual}/{counter.LastRecomputedBlocks}，预期 {matches}/{recomputed}");
    }

    private static void RejectDisposed(Action action)
    {
        try { action(); }
        catch (ObjectDisposedException) { return; }
        throw new InvalidOperationException("已释放的缓存仍可使用");
    }
}
