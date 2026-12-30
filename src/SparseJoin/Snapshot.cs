using System.Numerics;

namespace SparseJoin;

// 快照只保存世界的身份令牌和槽位，不通过列句柄延长可变世界的生命周期。
internal sealed class Projection
{
    internal readonly object Identity;
    private readonly int firstSlot, length;
    private readonly Dictionary<int, int>? positions;

    internal Projection(object identity, Column[] fields)
    {
        Identity = identity;
        length = fields.Length;
        if (length == 0) return;
        firstSlot = fields[0].Slot;
        for (int i = 1; i < length; i++)
        {
            if (fields[i].Slot - firstSlot == i) continue;
            positions = new Dictionary<int, int>(length);
            for (int j = 0; j < length; j++) positions.Add(fields[j].Slot, j);
            break;
        }
    }

    internal int Position(Column column)
    {
        ArgumentNullException.ThrowIfNull(column);
        if (ReferenceEquals(column.World.Identity, Identity))
        {
            int index = column.Slot - firstSlot;
            if (positions == null ? (uint)index < (uint)length : positions.TryGetValue(column.Slot, out index))
                return index;
        }
        throw new ArgumentException("列不属于此快照的投影。", nameof(column));
    }
}

// 仅列值改变时，行、代际和查找表作为整体复用。
internal sealed class RowIndex
{
    private int[]? ids;
    internal readonly uint[] Generations;
    // 显式布局以块首编号定位位图，隐式布局以命中区间的首编号定位行。
    internal int Start { get; }
    internal int Count => Generations.Length;
    private const int Explicit = -1, ExplicitContiguous = -2;
    // 负值标记显式布局，非负值为隐式缺口前的行数，连续时等于 Count。惰性展开 ids 不改变布局。
    private readonly int layout;
    internal bool IsImplicit => layout >= 0;
    internal int Gap => IsImplicit ? layout : Count;
    private readonly ulong[] bitmap = [];
    private readonly int[] index = [];

    internal RowIndex(int start, int[]? ids, uint[] generations, LookupMode lookup, ulong[] words, int gap)
    {
        Start = start;
        this.ids = ids;
        Generations = generations;
        layout = ids is null ? gap : Explicit;
        if (ids is null || ids.Length == 0) return;
        if (lookup == LookupMode.Adaptive)
        {
            if (ids[^1] - ids[0] == ids.Length - 1)
            {
                layout = ExplicitContiguous;
                return;
            }
            long rankBytes = words.LongLength * (sizeof(ulong) + sizeof(int));
            if (rankBytes > ids.LongLength * sizeof(int)) return;
            lookup = LookupMode.Rank;
        }
        if (lookup == LookupMode.Rank)
        {
            // words 是写者复用的工作区，不能直接发布。
            bitmap = (ulong[])words.Clone();
            index = new int[words.Length];
            int prefix = 0;
            for (int i = 0; i < words.Length; i++)
            {
                index[i] = prefix;
                prefix += BitOperations.PopCount(words[i]);
            }
        }
        else if (lookup == LookupMode.Dense)
        {
            index = new int[words.Length * 64];
            for (int i = 0; i < ids.Length; i++) index[ids[i] - start] = i + 1;
        }
    }

    internal long Bytes => bitmap.LongLength * sizeof(ulong) + index.LongLength * sizeof(int);

    internal int IdAt(int row) => IsImplicit ? Start + row + (row < Gap ? 0 : 1) : ids![row];

    internal int[] Ids
    {
        get
        {
            var current = Volatile.Read(ref ids);
            if (current != null) return current;
            // RowIndex 仅在程序集内部使用，实例不对外暴露。锁内不获取世界锁，也不调用回调。
            lock (this)
            {
                if (ids != null) return ids;
                var expanded = new int[Count];
                for (int i = 0; i < Gap; i++) expanded[i] = Start + i;
                for (int i = Gap; i < expanded.Length; i++) expanded[i] = Start + i + 1;
                Volatile.Write(ref ids, expanded);
                return expanded;
            }
        }
    }

    internal bool Matches(ReadOnlySpan<ulong> words, int count, int start, bool implicitIds, int gap,
        ReadOnlySpan<uint> generations)
    {
        if (count != Count || start != Start || implicitIds != IsImplicit) return false;
        if (count == 0) return true;
        if (IsImplicit)
            return gap == Gap && generations[..gap].SequenceEqual(Generations.AsSpan(0, gap)) &&
                (gap == count || generations[(gap + 1)..].SequenceEqual(Generations.AsSpan(gap)));
        var explicitIds = ids!;
        if (bitmap.Length != 0)
        {
            if (!words.SequenceEqual(bitmap)) return false;
            int split = FirstRunLength();
            if (split >= 0)
                return generations.Slice(explicitIds[0] - Start, split).SequenceEqual(Generations.AsSpan(0, split)) &&
                    (split == count || generations.Slice(explicitIds[split] - Start, count - split).SequenceEqual(Generations.AsSpan(split)));
        }
        // 行数相等时，逐个确认旧 ID 仍然命中即可排除新增或缺失的行。
        for (int i = 0; i < count; i++)
        {
            int local = explicitIds[i] - Start;
            if (bitmap.Length == 0 && (words[local >> 6] & (1UL << (local & 63))) == 0) return false;
            if (generations[local] != Generations[i]) return false;
        }
        return true;
    }

    // 非空 ID 严格递增。仅缺一个编号时，偏移从 0 变为 1 的位置就是分段点。多缺口返回 -1。
    internal int FirstRunLength()
    {
        if (IsImplicit) return Gap;
        var ids = this.ids!;
        int first = ids[0];
        int missing = ids[^1] - first + 1 - ids.Length;
        if (missing == 0) return ids.Length;
        if (missing != 1) return -1;
        int lo = 1, hi = ids.Length - 1;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (ids[mid] == first + mid) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }

    internal int Find(int id)
    {
        if (Count == 0) return -1;
        int local = id - Start;
        if (IsImplicit)
        {
            if (local == Gap) return -1;
            int row = local < Gap ? local : local - 1;
            return (uint)row < (uint)Count ? row : -1;
        }
        if (index.Length == 0)
        {
            if (layout != ExplicitContiguous) return Array.BinarySearch(ids!, id);
            int row = id - ids![0];
            return (uint)row < (uint)Count ? row : -1;
        }
        if (bitmap.Length == 0) return index[local] - 1;
        int word = local >> 6;
        ulong bit = 1UL << (local & 63);
        ulong bits = bitmap[word];
        return (bits & bit) == 0 ? -1 : index[word] + BitOperations.PopCount(bits & (bit - 1));
    }
}

/// <summary>一个固定 ID 区间的不可变匹配行。各列、ID 和代际按同一升序排列。</summary>
public sealed class Block
{
    private readonly Projection projection;
    private readonly Array[] columns;
    internal RowIndex Rows { get; }

    internal Block(Projection projection, RowIndex rows, Array[] columns)
    {
        this.projection = projection;
        Rows = rows;
        this.columns = columns;
    }

    internal Array ColumnAt(int index) => columns[index];

    /// <summary>本块的匹配行数，可能为零。</summary>
    public int Count => Rows.Count;
    /// <summary>匹配实体的绝对 ID。隐式区间首次读取时按行数线性展开，并发首读只分配并缓存一个数组，后续读取无需加锁。</summary>
    public ReadOnlySpan<int> Ids => Rows.Ids;
    /// <summary>与每行 ID 对应的快照代际。</summary>
    public ReadOnlySpan<uint> Generations => Rows.Generations;

    /// <summary>按块内行号读取绝对 ID，无需展开隐式编号。行号越界时抛出 ArgumentOutOfRangeException。</summary>
    public int GetId(int row)
    {
        if ((uint)row >= Count) throw new ArgumentOutOfRangeException(nameof(row));
        return Rows.IdAt(row);
    }

    /// <summary>常数时间判断非空块的 ID 是否连续。成功时返回起始编号，空块或不连续时返回 false 并将 firstId 置零。</summary>
    public bool TryGetIdRange(out int firstId)
    {
        if (Count > 0)
        {
            firstId = Rows.IdAt(0);
            if (Rows.IdAt(Count - 1) - firstId == Count - 1) return true;
        }
        firstId = 0;
        return false;
    }

    /// <summary>按块内行号恢复捕获时的实体句柄。写回世界前可用 World.IsAlive 检查代际。</summary>
    public Entity GetEntity(int row) => new(projection.Identity, GetId(row), Rows.Generations[row]);

    /// <summary>读取投影列。传入其他世界或未投影的列会抛出 ArgumentException。</summary>
    public ReadOnlySpan<T> Read<T>(Column<T> column) where T : unmanaged =>
        (T[])columns[projection.Position(column)];
}

/// <summary>一次完整发布的结果。读者可在世界继续写入或销毁实体后保留并查询它。</summary>
public sealed partial class Snapshot
{
    private readonly int blockSize;
    private readonly Projection projection;
    private readonly Block[] blocks;
    private readonly long predecessorVersion;
    private readonly int[] changed;

    internal Snapshot(long version, int blockSize, Projection projection, Block[] blocks,
        int count, long indexBytes, long predecessorVersion, int[] changed)
    {
        Version = version;
        this.blockSize = blockSize;
        this.projection = projection;
        this.blocks = blocks;
        Count = count;
        IndexBytes = indexBytes;
        this.predecessorVersion = predecessorVersion;
        this.changed = changed;
    }

    internal Block[] CloneBlocks() => (Block[])blocks.Clone();

    internal Snapshot ReuseBlocks(long version, int[] changed) =>
        new(version, blockSize, projection, blocks, Count, IndexBytes, Version, changed);

    internal bool SharesBlocksWith(Snapshot? other) =>
        other != null && ReferenceEquals(blocks, other.blocks);

    // 每个查询独占一个投影对象。仅增量发布记录前驱版本，不持有前驱快照。
    internal ReadOnlySpan<int> ChangesSince(Snapshot? previous) =>
        previous != null && ReferenceEquals(projection, previous.projection) &&
        predecessorVersion == previous.Version && BlockCount == previous.BlockCount ? changed : [];

    /// <summary>构造本快照时的世界版本。</summary>
    public long Version { get; }
    /// <summary>总匹配行数。</summary>
    public int Count { get; }
    /// <summary>包含空块的块数。</summary>
    public int BlockCount => blocks.Length;
    /// <summary>位图与前缀或稠密索引的字节数，含尾块填充。空块、二分和范围直算（含隐式区间）为零。不含 ID 数组及其惰性缓存、代际、列及对象头。</summary>
    public long IndexBytes { get; }

    /// <summary>按从零开始的块号取得数据，包含空块。</summary>
    public Block GetBlock(int block)
    {
        if ((uint)block >= blocks.Length) throw new ArgumentOutOfRangeException(nameof(block));
        return blocks[block];
    }

    /// <summary>按捕获时的世界身份、ID 和代际读取。实体不匹配返回 false，未投影列抛出 ArgumentException。</summary>
    public bool TryGet<T>(Entity entity, Column<T> column, out T value) where T : unmanaged
    {
        int position = projection.Position(column);
        if (ReferenceEquals(entity.Identity, projection.Identity))
        {
            var block = blocks[entity.Id / blockSize];
            int row = block.Rows.Find(entity.Id);
            if (row >= 0 && block.Generations[row] == entity.Generation)
            {
                value = ((T[])block.ColumnAt(position))[row];
                return true;
            }
        }
        value = default;
        return false;
    }
}
