namespace SparseJoin;

/// <summary>批量新建列时提供的当前实体编号及对应组件值。</summary>
public readonly record struct ComponentEntry<T>(int Id, T Value) where T : unmanaged;

/// <summary>绑定单个世界的列句柄。列由句柄区分，名称仅供识别。</summary>
public abstract class Column
{
    private readonly ulong[]? bitmap;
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

    internal void ChangeMembership(int id, bool present, long version)
    {
        if (bitmap != null)
        {
            ref ulong word = ref bitmap[id >> 6];
            ulong bit = 1UL << (id & 63);
            if (present) word |= bit;
            else word &= ~bit;
        }
        else membership![id] = present;
        int block = id / World.BlockSize;
        MembershipStamps[block] = ValueStamps[block] = version;
    }

    internal ReadOnlySpan<ulong> Words(int block, ulong[] scratch)
    {
        int size = World.BlockSize;
        if (bitmap != null) return bitmap.AsSpan(block * (size / 64), size / 64);

        Array.Clear(scratch);
        int offset = block * size;
        int count = Math.Min(size, World.Capacity - offset);
        for (int i = 0; i < count; i++)
            if (membership![offset + i]) scratch[i >> 6] |= 1UL << (i & 63);
        return scratch;
    }

    internal abstract Array Copy(int[] ids);
}

/// <summary>按实体编号存储非托管值的类型化列。通过所属世界写入，通过快照读取。</summary>
public sealed class Column<T> : Column where T : unmanaged
{
    internal T[] Values { get; }

    internal Column(World world, string name, int slot) : base(world, name, slot) =>
        Values = new T[world.Capacity];

    internal override Array Copy(int[] ids)
    {
        var values = new T[ids.Length];
        for (int i = 0; i < ids.Length; i++) values[i] = Values[ids[i]];
        return values;
    }
}
