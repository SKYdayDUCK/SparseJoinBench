namespace SparseJoin;

/// <summary>按块惰性计算的交集位图，遵循所属世界的同步模式，可供同一世界的多个查询复用。</summary>
public sealed class IntersectionCache : IDisposable
{
    private readonly object? syncRoot;
    internal object Identity { get; }
    private long hits, misses, payloadBytes;
    private ulong[]?[] blocks;
    private long[] stamps;
    private bool disposed;
    internal Column[] Columns { get; private set; }

    /// <summary>自上次清空以来复用有效块的次数。</summary>
    public long Hits { get { using var guard = new World.AccessScope(syncRoot); return hits; } }
    /// <summary>自上次清空以来首次计算或重算块的次数。</summary>
    public long Misses { get { using var guard = new World.AccessScope(syncRoot); return misses; } }
    /// <summary>已分配的交集位图字节数，含末块填充，不含目录、版本和对象头。</summary>
    public long PayloadBytes { get { using var guard = new World.AccessScope(syncRoot); return payloadBytes; } }

    internal IntersectionCache(World world, Column[] columns)
    {
        syncRoot = world.SyncRoot;
        Identity = world.Identity;
        Columns = columns;
        blocks = new ulong[world.BlockCount][];
        stamps = new long[world.BlockCount];
    }

    internal void Validate() => ObjectDisposedException.ThrowIf(disposed, this);

    internal ReadOnlySpan<ulong> Read(int block, bool simd)
    {
        Validate();
        // 所有列共享单调递增的世界版本，任一成员变化都会推进该块的最大版本。
        long stamp = 0;
        foreach (var column in Columns) stamp = Math.Max(stamp, column.MembershipStamps[block]);
        var words = blocks[block];
        if (words != null && stamps[block] == stamp)
        {
            hits++;
            return words;
        }

        misses++;
        var first = Columns[0].Words(block, []);
        if (words == null)
        {
            blocks[block] = words = new ulong[first.Length];
            payloadBytes += first.Length * sizeof(ulong);
        }
        first.CopyTo(words);
        for (int i = 1; i < Columns.Length; i++)
            Mask.And(words, Columns[i].Words(block, []), simd);
        stamps[block] = stamp;
        return words;
    }

    /// <summary>释放已计算位块并重置统计，后续查询可再次填充。</summary>
    public void Clear()
    {
        using var guard = new World.AccessScope(syncRoot);
        Validate();
        Array.Clear(blocks);
        hits = misses = payloadBytes = 0;
    }

    /// <summary>释放全部缓存引用。已绑定的查询此后不能继续刷新或计数。</summary>
    public void Dispose()
    {
        using var guard = new World.AccessScope(syncRoot);
        disposed = true;
        blocks = [];
        stamps = [];
        Columns = [];
        payloadBytes = 0;
    }
}
