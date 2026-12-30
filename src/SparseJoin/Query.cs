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

/// <summary>控制块内匹配 ID 的存储方式，不改变行顺序。</summary>
public enum IdStorageMode
{
    /// <summary>显式保存每行的 ID。</summary>
    Explicit,
    /// <summary>仅在命中块内全部有效编号时隐式保存 ID，包含完整命中的短尾块。</summary>
    FullBlocks,
    /// <summary>块内命中任意非空连续区间时隐式保存 ID，包含单行。</summary>
    Contiguous,
    /// <summary>除连续区间外，块内全部有效编号仅缺一个内部编号时也隐式保存 ID，包含短尾块。</summary>
    SingleGap
}

/// <summary>控制位图合并、快照刷新和块内索引。阈值取闭区间 [0, 1]。</summary>
public sealed record QueryOptions
{
    /// <summary>允许在硬件支持时向量化位图合并。计算内核的向量化由调用者单独控制。</summary>
    public bool Simd { get; init; } = true;
    /// <summary>快照刷新策略，默认根据成员关系变化的块占比自动选择。</summary>
    public RefreshMode Refresh { get; init; } = RefreshMode.Adaptive;
    /// <summary>快照按实体查找行时使用的块内索引，默认使用 Adaptive。</summary>
    public LookupMode Lookup { get; init; } = LookupMode.Adaptive;
    /// <summary>
    /// 默认隐式保存连续 ID。隐式布局用起点、行数和可选缺口表示，优先于 Lookup，直接按偏移查找。
    /// 首次读取隐式区间的 Block.Ids 时才会分配并保留 ID 数组。
    /// </summary>
    public IdStorageMode IdStorage { get; init; } = IdStorageMode.Contiguous;
    /// <summary>增量刷新时，若块内 ID 和代际未变，则允许沿用未修改的投影列。</summary>
    public bool ShareColumns { get; init; } = true;
    /// <summary>允许在任意刷新中直接使用与投影行匹配的不可变源列页。默认关闭，独立于 ShareColumns。</summary>
    public bool ShareSourcePages { get; init; }
    /// <summary>
    /// 同时启用 ShareColumns 和 ShareSourcePages 时，若增量刷新仅涉及值写入且所有变更投影仍引用原页，
    /// 则发布新版本并沿用全部块。默认关闭。
    /// </summary>
    public bool ReuseUnchangedPages { get; init; }
    /// <summary>
    /// 默认允许满块复用本查询首个满块的只读代次数组。选择 SingleGap 时，另允许仅缺一个内部编号的
    /// 标准大小块复用首个此类块的代次数组。两类均要求命中行的代次逐项相等。可设为 false 关闭。
    /// </summary>
    public bool ShareGenerationVectors { get; init; } = true;
    /// <summary>
    /// 仅在启用 ShareColumns 的增量刷新中，为每块额外保留最近一种不同的 ID 和代际布局及其投影值。
    /// 适用于成员反复增删的场景，默认关闭。全量重建时清空历史。
    /// </summary>
    public bool ReusePreviousLayout { get; init; }
    /// <summary>取值范围 [0, 1]，默认 0.65。自适应模式下，成员关系变化的块数非零且占总块数的比例达到此值时全量重建。</summary>
    public double RebuildThreshold { get; init; } = 0.65;
}

/// <summary>一次刷新中新建的块、复制的块内列和直接沿用的块数。</summary>
/// <param name="BlocksBuilt">本次构建的块数。</param>
/// <param name="ColumnsCopied">所有构建块中复制的投影列数之和。</param>
/// <param name="BlocksShared">完整沿用上一快照的块数。</param>
/// <param name="FullRebuild">是否执行了全量重建，包括首次刷新。</param>
public readonly record struct RefreshStats(int BlocksBuilt, int ColumnsCopied, int BlocksShared, bool FullRebuild);

/// <summary>计数和刷新遵循世界的同步模式。并发读者通过 Capture 无锁获取一次完整发布。</summary>
public sealed class Query
{
    private readonly World world;
    private readonly Column[] filters, projected;
    private readonly QueryOptions options;
    private readonly Projection projection;
    private readonly Mask mask;
    private readonly ulong[] words;
    private readonly Change[] changes;
    private readonly (Block? Block, long Version)[]? history;
    private uint[]? fullGenerations;
    private uint[]? singleGapGenerations;
    private Snapshot? current;
    private long lastCheckedVersion;
    private RefreshStats lastRefresh;

    private enum Change : byte { Clean, Value, Membership }

    internal Query(World world, Column[] required, Column[] any, Column[] excluded,
        Column[] projected, IntersectionCache? cache, QueryOptions options)
    {
        if (!Enum.IsDefined(options.Refresh)) throw new ArgumentOutOfRangeException(nameof(options.Refresh));
        if (!Enum.IsDefined(options.Lookup)) throw new ArgumentOutOfRangeException(nameof(options.Lookup));
        if (!Enum.IsDefined(options.IdStorage)) throw new ArgumentOutOfRangeException(nameof(options.IdStorage));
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
        if (options.ReusePreviousLayout && options.ShareColumns && options.Refresh != RefreshMode.Full)
            history = new (Block?, long)[world.BlockCount];
    }

    /// <summary>最近一次成功刷新统计。</summary>
    public RefreshStats LastRefresh { get { using var guard = world.Enter(); return lastRefresh; } }

    /// <summary>按当前世界逐块计算匹配数，不构造或复用快照。</summary>
    public int CountMatches()
    {
        using var guard = world.Enter();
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
        using var guard = world.Enter();
        mask.Validate();
        var old = current;
        int count = world.BlockCount;
        bool full = old is null || options.Refresh == RefreshMode.Full;
        int[] changed = [];
        if (!full)
        {
            if (world.Version == lastCheckedVersion)
            {
                lastRefresh = new RefreshStats(0, 0, count, false);
                return old!;
            }
            Span<int> candidates = stackalloc int[Math.Min(World.LogCapacity, count)];
            bool local = world.TryGetChangedBlocks(lastCheckedVersion, candidates, out int length);
            int dirty = 0, structural = 0;
            for (int j = 0; j < (local ? length : count); j++)
            {
                int i = local ? candidates[j] : j;
                changes[i] = Changed(i, lastCheckedVersion);
                if (changes[i] == Change.Clean) continue;
                if (local) candidates[dirty] = i;
                dirty++;
                if (changes[i] == Change.Membership) structural++;
            }
            if (dirty == 0)
            {
                lastCheckedVersion = world.Version;
                lastRefresh = new RefreshStats(0, 0, count, false);
                return old!;
            }
            full = options.Refresh == RefreshMode.Adaptive && structural > 0
                && (double)structural / count >= options.RebuildThreshold;
            if (!full)
            {
                if (local) changed = candidates[..dirty].ToArray();
                else
                {
                    changed = new int[dirty];
                    int nextIndex = 0;
                    for (int i = 0; i < count; i++)
                        if (changes[i] != Change.Clean) changed[nextIndex++] = i;
                }
                if (options.ReuseUnchangedPages && options.ShareColumns && options.ShareSourcePages &&
                    structural == 0 && CanReusePages(old!, changed))
                {
                    var reused = old!.ReuseBlocks(world.Version, changed);
                    lastCheckedVersion = world.Version;
                    lastRefresh = new RefreshStats(0, 0, count, false);
                    Volatile.Write(ref current, reused);
                    return reused;
                }
            }
        }

        int built = full ? count : changed.Length;
        var blocks = full || built == count ? new Block[count] : old!.CloneBlocks();
        int matches = full ? 0 : old!.Count;
        long indexBytes = full ? 0 : old!.IndexBytes;
        int copied = 0;
        for (int k = 0; k < built; k++)
        {
            int i = full ? k : changed[k];
            var previous = full ? null : old!.GetBlock(i);
            (Block? Block, long Version) saved = full || history == null ? default : history[i];
            var rows = previous is null || changes[i] == Change.Membership
                ? BuildRows(i, previous?.Rows, saved.Block?.Rows) : previous.Rows;
            bool share = options.ShareColumns && previous?.Rows == rows;
            bool restored = saved.Block?.Rows == rows;
            bool partialHistory = restored && rows.Count < Math.Min(world.BlockSize, world.Capacity - i * world.BlockSize);
            var columns = new Array[projected.Length];
            for (int j = 0; j < projected.Length; j++)
            {
                if (share && projected[j].ValueStamps[i] <= lastCheckedVersion)
                    columns[j] = previous!.ColumnAt(j);
                else if (restored && (projected[j].ValueStamps[i] <= saved.Version ||
                    projected[j].MatchesDense(rows, saved.Block!.ColumnAt(j))))
                    columns[j] = saved.Block!.ColumnAt(j);
                else if (options.ShareSourcePages && projected[j].SharePage(rows) is { } page)
                    columns[j] = page;
                else if (partialHistory && projected[j].MatchesPaged(rows, saved.Block!.ColumnAt(j)))
                    columns[j] = saved.Block!.ColumnAt(j);
                else
                {
                    columns[j] = projected[j].Copy(rows);
                    copied++;
                }
            }
            blocks[i] = new Block(projection, rows, columns);
            matches += rows.Count - (previous?.Count ?? 0);
            indexBytes += rows.Bytes - (previous?.Rows.Bytes ?? 0);
        }

        var next = new Snapshot(world.Version, world.BlockSize, projection, blocks, matches, indexBytes,
            full ? -1 : old!.Version, changed);
        // 构建全部成功后再轮换历史。只保留被替换的不同布局，不链接旧快照。
        if (history != null)
        {
            if (full) Array.Clear(history);
            else
            {
                foreach (int i in changed)
                {
                    var previous = old!.GetBlock(i);
                    if (previous.Rows != blocks[i].Rows) history[i] = (previous, old.Version);
                }
            }
        }
        lastCheckedVersion = world.Version;
        lastRefresh = new RefreshStats(built, copied, count - built, full);
        Volatile.Write(ref current, next);
        return next;
    }

    private bool CanReusePages(Snapshot old, int[] changed)
    {
        foreach (int i in changed)
        {
            var block = old.GetBlock(i);
            for (int j = 0; j < projected.Length; j++)
            {
                if (projected[j].ValueStamps[i] <= lastCheckedVersion) continue;
                var page = projected[j].SharePage(block.Rows);
                if (page is null || !ReferenceEquals(page, block.ColumnAt(j))) return false;
            }
        }
        return true;
    }

    private Change Changed(int block, long version)
    {
        foreach (var column in filters)
            if (column.MembershipStamps[block] > version) return Change.Membership;
        foreach (var column in projected)
            if (column.ValueStamps[block] > version) return Change.Value;
        return Change.Clean;
    }

    private RowIndex BuildRows(int block, RowIndex? previous, RowIndex? saved)
    {
        mask.Fill(block, words);
        int count = 0;
        foreach (ulong word in words) count += BitOperations.PopCount(word);
        var source = world.BlockGenerations(block);
        int start = block * world.BlockSize;
        bool implicitIds = options.IdStorage != IdStorageMode.Explicit && count == source.Length;
        if (!implicitIds && count > 0 && options.IdStorage is IdStorageMode.Contiguous or IdStorageMode.SingleGap)
        {
            int lo = 0, hi = (source.Length - 1) / 64;
            while (words[lo] == 0) lo++;
            while (words[hi] == 0) hi--;
            int first = lo * 64 + BitOperations.TrailingZeroCount(words[lo]);
            int last = hi * 64 + BitOperations.Log2(words[hi]);
            if (last - first + 1 == count)
            {
                implicitIds = true;
                start += first;
                source = source.Slice(first, count);
            }
        }
        int length = source.Length;
        int gap = count;
        if (count > 0 && count == length - 1)
        {
            int w = 0;
            while (words[w] == ulong.MaxValue) w++;
            gap = w * 64 + BitOperations.TrailingZeroCount(~words[w]);
            // 首尾缺失已归入连续区间，此处 SingleGap 只剩内部缺口。
            implicitIds = options.IdStorage == IdStorageMode.SingleGap;
        }
        if (saved != null && saved.Matches(words, count, start, implicitIds, gap, source)) return saved;
        var ids = implicitIds ? null : count == 0 ? Array.Empty<int>() : new int[count];
        uint[] generations;
        if (count >= length - 1 && count > 0)
        {
            // 满块或只缺一个实体时，代际可以沿缺口两侧直接复制。尾块的填充位不计入长度。
            if (ids != null)
            {
                for (int i = 0; i < gap; i++) ids[i] = start + i;
                for (int i = gap; i < count; i++) ids[i] = start + i + 1;
            }
            bool full = options.ShareGenerationVectors && count == world.BlockSize;
            bool singleGap = options.ShareGenerationVectors && options.IdStorage == IdStorageMode.SingleGap &&
                implicitIds && gap < count && count == world.BlockSize - 1;
            if (full && fullGenerations != null && source.SequenceEqual(fullGenerations))
                generations = fullGenerations;
            else if (singleGap && singleGapGenerations != null &&
                source[..gap].SequenceEqual(singleGapGenerations.AsSpan(0, gap)) &&
                source[(gap + 1)..].SequenceEqual(singleGapGenerations.AsSpan(gap)))
                generations = singleGapGenerations;
            else
            {
                // 旧快照可能仍持有参照数组。代次有变化时只写入新数组。
                generations = new uint[count];
                source[..gap].CopyTo(generations);
                if (gap < count)
                    source[(gap + 1)..].CopyTo(generations.AsSpan(gap));
                if (full) fullGenerations ??= generations;
                if (singleGap) singleGapGenerations ??= generations;
            }
        }
        else
        {
            generations = count == 0 ? Array.Empty<uint>() : new uint[count];
            int row = 0;
            for (int w = 0; w < words.Length; w++)
            {
                ulong bits = words[w];
                while (bits != 0)
                {
                    int id = start + w * 64 + BitOperations.TrailingZeroCount(bits);
                    ids![row] = id;
                    generations[row++] = source[id - start];
                    bits &= bits - 1;
                }
            }
        }

        // 过滤条件变动后结果可能相同；同 ID 销毁重建则必须换掉旧代际。
        if (previous is not null && (ids is null ? previous.IsImplicit && previous.Start == start && previous.Gap == gap
                : !previous.IsImplicit && ids.AsSpan().SequenceEqual(previous.Ids))
            && generations.AsSpan().SequenceEqual(previous.Generations))
            return previous;
        return new RowIndex(start, ids, generations, options.Lookup, words, gap);
    }
}
