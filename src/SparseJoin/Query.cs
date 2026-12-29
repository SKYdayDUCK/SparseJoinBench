using System.Numerics;

namespace SparseJoin;

/// <summary>全量、按变更块增量或根据成员关系变化的块比例自动选择。</summary>
public enum RefreshMode
{
    /// <summary>每次刷新都独立重建全部块。</summary>
    Full,
    /// <summary>只重建筛选成员关系或投影值变化的块。</summary>
    Incremental,
    /// <summary>根据成员关系变化的块占比选择增量或全量刷新。</summary>
    Adaptive
}

/// <summary>块内行定位方式，不改变实体顺序。</summary>
public enum LookupMode
{
    /// <summary>用块内位图、字前缀计数和置位数定位行。</summary>
    Rank,
    /// <summary>为非空块中的每个可能 ID 保存行号映射。</summary>
    Dense,
    /// <summary>在升序 ID 中二分查找，无需额外索引。</summary>
    BinarySearch,
    /// <summary>连续 ID 直接按范围定位。其他块若 Rank 索引不超过匹配 ID 数组的字节数则用 Rank，否则用二分。</summary>
    Adaptive
}

/// <summary>控制位图合并、快照刷新和块内索引。阈值取闭区间 [0, 1]。</summary>
public sealed record QueryOptions
{
    /// <summary>允许在硬件支持时向量化位图合并。计算内核的向量化由调用者单独控制。</summary>
    public bool Simd { get; init; } = true;
    /// <summary>快照刷新策略，默认根据成员关系变化的块占比自动选择。</summary>
    public RefreshMode Refresh { get; init; } = RefreshMode.Adaptive;
    /// <summary>快照按实体查找行时使用的块内索引，默认使用 Rank。</summary>
    public LookupMode Lookup { get; init; } = LookupMode.Rank;
    /// <summary>增量刷新时，若块内 ID 和代际未变，则允许沿用未修改的投影列。</summary>
    public bool ShareColumns { get; init; } = true;
    /// <summary>取值范围 [0, 1]，默认 0.65。自适应模式下，成员关系变化的块数非零且占总块数的比例达到此值时全量重建。</summary>
    public double RebuildThreshold { get; init; } = 0.65;
}

/// <summary>一次刷新中新建的块、复制的块内列和直接沿用的块数。</summary>
/// <param name="BlocksBuilt">本次构建的块数。</param>
/// <param name="ColumnsCopied">所有构建块中复制的投影列数之和。</param>
/// <param name="BlocksShared">完整沿用上一快照的块数。</param>
/// <param name="FullRebuild">是否执行了全量重建，包括首次刷新。</param>
public readonly record struct RefreshStats(int BlocksBuilt, int ColumnsCopied, int BlocksShared, bool FullRebuild);

/// <summary>单写者负责计数和刷新。并发读者通过 Capture 获取一次完整发布。</summary>
public sealed class Query
{
    private readonly World world;
    private readonly Column[] filters, projected;
    private readonly QueryOptions options;
    private readonly Projection projection;
    private readonly Mask mask;
    private readonly ulong[] words;
    private readonly Change[] changes;
    private Snapshot? current;

    private enum Change : byte { Clean, Value, Membership }

    internal Query(World world, Column[] required, Column[] any, Column[] excluded,
        Column[] projected, IntersectionCache? cache, QueryOptions options)
    {
        if (!Enum.IsDefined(options.Refresh)) throw new ArgumentOutOfRangeException(nameof(options.Refresh));
        if (!Enum.IsDefined(options.Lookup)) throw new ArgumentOutOfRangeException(nameof(options.Lookup));
        if (!(options.RebuildThreshold >= 0 && options.RebuildThreshold <= 1))
            throw new ArgumentOutOfRangeException(nameof(options.RebuildThreshold));

        this.world = world;
        this.options = options;
        this.projected = projected;
        filters = [.. required, .. any, .. excluded];
        projection = new Projection(world.Identity, projected);
        mask = new Mask(world, required, any, excluded, cache, options);
        words = new ulong[world.BlockSize / 64];
        changes = new Change[world.BlockCount];
    }

    /// <summary>仅供写者读取的最近一次成功刷新统计。</summary>
    public RefreshStats LastRefresh { get; private set; }

    /// <summary>按当前世界逐块计算匹配数，不构造或复用快照。</summary>
    public int CountMatches()
    {
        mask.Validate();
        int count = 0;
        for (int block = 0; block < world.BlockCount; block++)
        {
            mask.Fill(block, words);
            foreach (ulong word in words) count += BitOperations.PopCount(word);
        }
        return count;
    }

    /// <summary>返回最近发布的快照。首次刷新前调用会抛出 InvalidOperationException。</summary>
    public Snapshot Capture() => Volatile.Read(ref current)
        ?? throw new InvalidOperationException("首次捕获前必须先刷新查询。");

    /// <summary>构建完成后一次发布。无相关变化时，非全量模式保留原快照及其版本。</summary>
    public Snapshot Refresh()
    {
        mask.Validate();
        var old = current;
        int count = world.BlockCount;
        bool full = old is null || options.Refresh == RefreshMode.Full;
        if (!full)
        {
            int dirty = 0, structural = 0;
            if (world.Version != old!.Version)
            {
                for (int i = 0; i < count; i++)
                {
                    changes[i] = Changed(i, old.Version);
                    if (changes[i] != Change.Clean) dirty++;
                    if (changes[i] == Change.Membership) structural++;
                }
            }
            if (dirty == 0)
            {
                LastRefresh = new RefreshStats(0, 0, count, false);
                return old!;
            }
            full = options.Refresh == RefreshMode.Adaptive && structural > 0
                && (double)structural / count >= options.RebuildThreshold;
        }

        var blocks = new Block[count];
        int built = 0, copied = 0;
        for (int i = 0; i < count; i++)
        {
            if (!full && changes[i] == Change.Clean)
            {
                blocks[i] = old!.GetBlock(i);
                continue;
            }

            var previous = full ? null : old!.GetBlock(i);
            var rows = previous is null || changes[i] == Change.Membership
                ? BuildRows(i, previous?.Rows) : previous.Rows;
            bool share = options.ShareColumns && previous?.Rows == rows;
            var columns = new Array[projected.Length];
            for (int j = 0; j < projected.Length; j++)
            {
                if (share && projected[j].ValueStamps[i] <= old!.Version)
                    columns[j] = previous!.ColumnAt(j);
                else
                {
                    columns[j] = projected[j].Copy(rows.Ids);
                    copied++;
                }
            }
            blocks[i] = new Block(projection, rows, columns);
            built++;
        }

        var next = new Snapshot(world.Version, world.BlockSize, projection, blocks);
        LastRefresh = new RefreshStats(built, copied, count - built, full);
        Volatile.Write(ref current, next);
        return next;
    }

    private Change Changed(int block, long version)
    {
        foreach (var column in filters)
            if (column.MembershipStamps[block] > version) return Change.Membership;
        foreach (var column in projected)
            if (column.ValueStamps[block] > version) return Change.Value;
        return Change.Clean;
    }

    private RowIndex BuildRows(int block, RowIndex? previous)
    {
        mask.Fill(block, words);
        int count = 0;
        foreach (ulong word in words) count += BitOperations.PopCount(word);
        var ids = count == 0 ? Array.Empty<int>() : new int[count];
        var generations = count == 0 ? Array.Empty<uint>() : new uint[count];
        int start = block * world.BlockSize;
        int row = 0;
        for (int w = 0; w < words.Length; w++)
        {
            ulong bits = words[w];
            while (bits != 0)
            {
                int id = start + w * 64 + BitOperations.TrailingZeroCount(bits);
                ids[row] = id;
                generations[row++] = world.Entities[id].Generation;
                bits &= bits - 1;
            }
        }

        // 过滤条件变动后结果可能相同；同 ID 销毁重建则必须换掉旧代际。
        if (previous is not null && ids.AsSpan().SequenceEqual(previous.Ids)
            && generations.AsSpan().SequenceEqual(previous.Generations))
            return previous;
        return new RowIndex(start, ids, generations, options.Lookup, words);
    }
}
