using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace SparseJoin;

/// <summary>批量新建列时提供的当前实体编号及对应组件值。</summary>
public readonly record struct ComponentEntry<T>(int Id, T Value) where T : unmanaged;

/// <summary>同步填充从 firstId 起按编号连续的组件值。仅在调用期间使用 destination，未写入的元素保持默认值。</summary>
public delegate void ColumnInitializer<T>(int firstId, Span<T> destination) where T : unmanaged;

/// <summary>对已有组件值执行纯变换。实现不得重入修改世界。</summary>
public interface IComponentUpdate<T> where T : unmanaged
{
    /// <summary>接收当前值的副本，返回待写入的新值。</summary>
    T Apply(T current);
}

/// <summary>绑定单个世界的列句柄。列由句柄区分，名称仅供识别。</summary>
public abstract class Column
{
    private protected readonly ulong[]? bitmap;
    private readonly bool[]? membership;

    /// <summary>注册时提供的名称。</summary>
    public string Name { get; }
    internal World World { get; }
    internal int Slot { get; }
    internal long[] MembershipStamps { get; }
    internal long[] ValueStamps { get; }

    internal Column(World world, string name, int slot)
    {
        World = world;
        Name = name;
        Slot = slot;
        MembershipStamps = new long[world.BlockCount];
        ValueStamps = new long[world.BlockCount];
        if (world.PersistentBitmaps) bitmap = new ulong[world.BlockCount * (world.BlockSize / 64)];
        else membership = new bool[world.Capacity];
    }

    internal bool Contains(int id) => bitmap != null
        ? (bitmap[id >> 6] & (1UL << (id & 63))) != 0
        : membership![id];

    internal int ChangeMembership(int id, bool present, long version)
    {
        if (bitmap != null)
        {
            ref ulong word = ref bitmap[id >> 6];
            ulong bit = 1UL << (id & 63);
            if (present) word |= bit;
            else word &= ~bit;
        }
        else membership![id] = present;
        int block = World.BlockOf(id);
        MembershipStamps[block] = ValueStamps[block] = version;
        return block;
    }

    internal void MarkAllPresent(long version)
    {
        if (bitmap == null) Array.Fill(membership!, true);
        else
        {
            // 新列的尾字高位和块末填充字保持为零。
            int words = World.Capacity >> 6;
            bitmap.AsSpan(0, words).Fill(ulong.MaxValue);
            int tail = World.Capacity & 63;
            if (tail != 0) bitmap[words] = (1UL << tail) - 1;
        }
        Array.Fill(MembershipStamps, version);
        Array.Fill(ValueStamps, version);
    }

    internal ReadOnlySpan<ulong> Words(int block, ulong[] scratch, bool simd = false)
    {
        int size = World.BlockSize;
        if (bitmap != null) return bitmap.AsSpan(block * (size / 64), size / 64);

        int offset = block * size;
        int count = Math.Min(size, World.Capacity - offset);
        int i = 0;
        if (simd && Vector256.IsHardwareAccelerated)
        {
            ref byte first = ref MemoryMarshal.GetReference(MemoryMarshal.AsBytes(membership!.AsSpan(offset, count)));
            for (; i <= count - 64; i += 64)
            {
                var lo = Vector256.LoadUnsafe(ref first, (nuint)i);
                var hi = Vector256.LoadUnsafe(ref first, (nuint)(i + 32));
                uint lowZeros = Vector256.Equals(lo, Vector256<byte>.Zero).ExtractMostSignificantBits();
                uint highZeros = Vector256.Equals(hi, Vector256<byte>.Zero).ExtractMostSignificantBits();
                scratch[i >> 6] = ~(lowZeros | ((ulong)highZeros << 32));
            }
        }
        // scratch 在列与块间复用，尾字高位和后续填充字不能残留上一次的成员。
        scratch.AsSpan(i >> 6).Clear();
        for (; i < count; i++)
            if (membership![offset + i]) scratch[i >> 6] |= 1UL << (i & 63);
        return scratch;
    }

    internal abstract int RemoveMember(int id, long version);
    internal abstract Array? SharePage(RowIndex rows);
    internal abstract bool MatchesDense(RowIndex rows, Array previous);
    internal abstract bool MatchesPaged(RowIndex rows, Array previous);
    internal abstract Array Copy(RowIndex rows);
}

/// <summary>按实体编号存储非托管值的类型化列。通过所属世界写入，通过快照读取。</summary>
public sealed class Column<T> : Column where T : unmanaged
{
    private readonly T[]? dense;
    private readonly Page[]? pages;
    private readonly T[]?[]? compact;
    private readonly int shift, mask;
    private long allocatedValueBytes, copyOnWriteCount;

    private struct Page
    {
        internal T[]? Values;
        internal int Count;
        internal bool Shared;
    }

    /// <summary>源列已分配值槽的字节数，不含页目录、成员表、对象头和快照。尾页按实际容量计。</summary>
    public long AllocatedValueBytes
    {
        get => Volatile.Read(ref allocatedValueBytes);
        private set => Volatile.Write(ref allocatedValueBytes, value);
    }

    /// <summary>累计因写入共享页而实际复制的页数，释放页后不扣减。</summary>
    public long CopyOnWriteCount
    {
        get => Volatile.Read(ref copyOnWriteCount);
        private set => Volatile.Write(ref copyOnWriteCount, value);
    }

    internal Column(World world, string name, int slot, int pageSize, bool compactStorage) : base(world, name, slot)
    {
        if (compactStorage)
        {
            compact = new T[(world.Capacity - 1) / 64 + 1][];
            return;
        }
        if (pageSize == 0)
        {
            dense = new T[world.Capacity];
            AllocatedValueBytes = dense.LongLength * Unsafe.SizeOf<T>();
            return;
        }
        shift = BitOperations.Log2((uint)pageSize);
        mask = pageSize - 1;
        pages = new Page[((world.Capacity - 1) >> shift) + 1];
    }

    // 仅用于未发布的新列。调用方按页首编号递增请求，每页只初始化一次。
    internal Span<T> InitializeRange(int firstId)
    {
        if (dense != null) return dense;
        ref var page = ref pages![firstId >> shift];
        page.Count = Math.Min(mask + 1, World.Capacity - firstId);
        page.Values = new T[page.Count];
        AllocatedValueBytes += (long)page.Count * Unsafe.SizeOf<T>();
        return page.Values;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ref T ExistingValue(int id)
    {
        if (dense != null) return ref dense[id];
        if (compact != null) return ref compact[id >> 6]![Rank(bitmap![id >> 6], id)];
        return ref pages![id >> shift].Values![id & mask];
    }

    internal T ReadValue(int id) => ExistingValue(id);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void UpdateExisting<TUpdate>(int id, TUpdate update, long before) where TUpdate : struct, IComponentUpdate<T>
    {
        // 紧凑列只定位一次。若回调期间重入改变了布局，原位置可能已属于另一实体。
        ref T slot = ref ExistingValue(id);
        T next = update.Apply(slot);
        if (World.Version != before) throw new InvalidOperationException("组件变换期间世界版本发生变化。");
        // 即使版本未变，回调也可能刚发布了共享此页的快照。写入前重新检查该页。
        if (pages != null) WritePage(id, next, true);
        else slot = next;
    }

    internal void Write(int id, T value, bool existing, long version)
    {
        if (dense != null) dense[id] = value;
        else if (compact != null) WriteCompact(id, value, existing);
        else WritePage(id, value, existing);
        if (existing) ValueStamps[id / World.BlockSize] = version;
        else ChangeMembership(id, true, version);
    }

    private static int Rank(ulong bits, int id) =>
        BitOperations.PopCount(bits & ((1UL << (id & 63)) - 1));

    // 所有成员都已登记，首次遇到每个字即可按最终成员数分配，不需要临时计数表。
    internal void FillCompact(ReadOnlySpan<ComponentEntry<T>> entries)
    {
        foreach (ref readonly var entry in entries)
        {
            int word = entry.Id >> 6;
            ulong bits = bitmap![word];
            ref var values = ref compact![word];
            values ??= new T[BitOperations.PopCount(bits)];
            values[Rank(bits, entry.Id)] = entry.Value;
        }
        AllocatedValueBytes = (long)entries.Length * Unsafe.SizeOf<T>();
    }

    private void WriteCompact(int id, T value, bool existing)
    {
        int word = id >> 6;
        ulong bits = bitmap![word];
        int row = Rank(bits, id);
        ref var values = ref compact![word];
        if (!existing)
        {
            int count = BitOperations.PopCount(bits);
            if (values == null || count == values.Length)
            {
                int capacity = (int)BitOperations.RoundUpToPowerOf2((uint)count + 1);
                var grown = new T[capacity];
                if (values != null)
                {
                    Array.Copy(values, grown, row);
                    Array.Copy(values, row, grown, row + 1, count - row);
                }
                values = grown;
                AllocatedValueBytes += (long)(capacity - count) * Unsafe.SizeOf<T>();
            }
            else if (row < count) Array.Copy(values, row, values, row + 1, count - row);
        }
        values![row] = value;
    }

    private void WritePage(int id, T value, bool existing)
    {
        ref var page = ref pages![id >> shift];
        if (page.Values == null)
        {
            page.Values = new T[Math.Min(mask + 1, World.Capacity - (id & ~mask))];
            AllocatedValueBytes += page.Values.LongLength * Unsafe.SizeOf<T>();
        }
        else if (page.Shared)
        {
            // 删除成员保留原槽字节。按原值恢复时只补成员数，不能写入共享数组。
            if (MemoryMarshal.AsBytes(page.Values.AsSpan(id & mask, 1)).SequenceEqual(
                MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref value, 1))))
            {
                if (!existing) page.Count++;
                return;
            }
            page.Values = (T[])page.Values.Clone();
            page.Shared = false;
            CopyOnWriteCount++;
        }
        page.Values[id & mask] = value;
        if (!existing) page.Count++;
    }

    internal override int RemoveMember(int id, long version)
    {
        if (pages != null)
        {
            ref var page = ref pages[id >> shift];
            if (--page.Count == 0)
            {
                AllocatedValueBytes -= page.Values!.LongLength * Unsafe.SizeOf<T>();
                page = default;
            }
        }
        else if (compact != null)
        {
            // 先用移除前的位图确定行号和有效长度，再清除成员位。
            int word = id >> 6;
            ulong bits = bitmap![word];
            int count = BitOperations.PopCount(bits);
            var values = compact[word]!;
            if (count == 1)
            {
                AllocatedValueBytes -= values.LongLength * Unsafe.SizeOf<T>();
                compact[word] = null;
            }
            else
            {
                int row = Rank(bits, id);
                if (row < count - 1) Array.Copy(values, row + 1, values, row, count - row - 1);
            }
        }
        return ChangeMembership(id, false, version);
    }

    internal override Array? SharePage(RowIndex rows)
    {
        if (pages == null || rows.Count == 0) return null;
        int first = rows.IdAt(0);
        if ((first & mask) != 0) return null;
        ref var page = ref pages[first >> shift];
        // 查询的 ID 严格递增，因此首尾和长度足以证明整页连续，短尾页按实际长度判断。
        if (page.Values == null || page.Values.Length != rows.Count || page.Count != rows.Count ||
            rows.IdAt(rows.Count - 1) - first != rows.Count - 1) return null;
        page.Shared = true;
        return page.Values;
    }

    internal override bool MatchesDense(RowIndex rows, Array previous)
    {
        if (dense == null || (long)rows.Count * Unsafe.SizeOf<T>() > int.MaxValue) return false;
        if (rows.Count == 0) return true;
        int split = rows.FirstRunLength();
        if (split < 0) return false;
        // 按原始字节判断，包括浮点符号位和 NaN 的不同载荷，不调用组件的相等运算。
        var values = (T[])previous;
        return MemoryMarshal.AsBytes(dense.AsSpan(rows.IdAt(0), split)).SequenceEqual(
                   MemoryMarshal.AsBytes(values.AsSpan(0, split))) &&
               (split == rows.Count || MemoryMarshal.AsBytes(dense.AsSpan(rows.IdAt(split), rows.Count - split))
                   .SequenceEqual(MemoryMarshal.AsBytes(values.AsSpan(split))));
    }

    private static bool TryCopyRuns(T[] source, int first, RowIndex rows, T[] values)
    {
        int split = rows.FirstRunLength();
        if (split < 0) return false;
        source.AsSpan(first, split).CopyTo(values);
        if (split < rows.Count)
            source.AsSpan(first + split + 1, rows.Count - split).CopyTo(values.AsSpan(split));
        return true;
    }

    // 一个逻辑连续段仍可能跨越多个源页，末页按实际长度截断。
    private ReadOnlySpan<T> PageRun(RowIndex rows, int row, int split)
    {
        int id = rows.IdAt(row);
        var page = pages![id >> shift].Values!;
        int offset = id & mask;
        int end = row < split ? split : rows.Count;
        return page.AsSpan(offset, Math.Min(page.Length - offset, end - row));
    }

    internal override bool MatchesPaged(RowIndex rows, Array previous)
    {
        if (pages == null || rows.Count == 0 || (long)rows.Count * Unsafe.SizeOf<T>() > int.MaxValue) return false;
        int split = rows.FirstRunLength();
        if (split < 0) return false;
        var values = (T[])previous;
        for (int row = 0; row < rows.Count;)
        {
            var run = PageRun(rows, row, split);
            if (!MemoryMarshal.AsBytes(run).SequenceEqual(MemoryMarshal.AsBytes(values.AsSpan(row, run.Length))))
                return false;
            row += run.Length;
        }
        return true;
    }

    private bool TryCopyPages(RowIndex rows, T[] values)
    {
        int first = rows.IdAt(0);
        if ((first >> shift) == (rows.IdAt(rows.Count - 1) >> shift))
            return TryCopyRuns(pages![first >> shift].Values!, first & mask, rows, values);
        int split = rows.FirstRunLength();
        if (split < 0) return false;
        for (int row = 0; row < rows.Count;)
        {
            var run = PageRun(rows, row, split);
            run.CopyTo(values.AsSpan(row));
            row += run.Length;
        }
        return true;
    }

    internal override Array Copy(RowIndex rows)
    {
        if (rows.Count == 0) return Array.Empty<T>();
        if (dense != null && rows.IsImplicit && rows.Gap == rows.Count) return dense.AsSpan(rows.Start, rows.Count).ToArray();
        var values = new T[rows.Count];
        if (dense != null)
        {
            if (TryCopyRuns(dense, rows.IdAt(0), rows, values)) return values;
            var ids = rows.Ids;
            for (int i = 0; i < ids.Length; i++) values[i] = dense[ids[i]];
        }
        else if (compact != null)
        {
            for (int i = 0; i < rows.Count; i++)
            {
                int id = rows.IdAt(i);
                values[i] = compact[id >> 6]![Rank(bitmap![id >> 6], id)];
            }
        }
        else
        {
            if (TryCopyPages(rows, values)) return values;
            if (!rows.IsImplicit)
            {
                var ids = rows.Ids;
                for (int i = 0; i < ids.Length; i++)
                {
                    int id = ids[i];
                    values[i] = pages![id >> shift].Values![id & mask];
                }
                return values;
            }
            // 禁用分段复制的消融实验仍须避免展开隐式编号。
            for (int i = 0; i < rows.Count; i++)
            {
                int id = rows.IdAt(i);
                values[i] = pages![id >> shift].Values![id & mask];
            }
        }
        return values;
    }
}
