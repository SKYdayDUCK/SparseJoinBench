using System.Numerics;
using System.Runtime.CompilerServices;

namespace SparseJoin;

/// <summary>实体身份由所属世界、编号及代数组成。销毁后同一编号可用于新实体。</summary>
public readonly struct Entity : IEquatable<Entity>
{
    internal object? Identity { get; }
    /// <summary>世界内从零开始的编号。</summary>
    public int Id { get; }
    /// <summary>同一编号从一开始的创建代数。</summary>
    public uint Generation { get; }

    internal Entity(object identity, int id, uint generation) =>
        (Identity, Id, Generation) = (identity, id, generation);

    /// <summary>比较世界身份、编号和代数。</summary>
    public bool Equals(Entity other) =>
        ReferenceEquals(Identity, other.Identity) && Id == other.Id && Generation == other.Generation;
    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is Entity other && Equals(other);
    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(Identity, Id, Generation);
    /// <summary>判断是否为同一个实体。</summary>
    public static bool operator ==(Entity left, Entity right) => left.Equals(right);
    /// <summary>判断是否为不同实体。</summary>
    public static bool operator !=(Entity left, Entity right) => !left.Equals(right);
}

/// <summary>控制同一世界及其查询和缓存的可变操作如何串行执行。</summary>
public enum WorldConcurrency
{
    /// <summary>默认模式。每个世界使用独立的可重入锁。</summary>
    Synchronized,
    /// <summary>不加锁。调用方必须串行访问可变状态，并发读者使用已发布的快照。</summary>
    SingleWriter
}

/// <summary>
/// 固定容量的世界，默认同步访问。同步模式下初始化、变换和批写回调均在世界锁内执行，
/// 可同线程重入，须遵守各回调的修改限制。不得等待需要该锁的其他线程或颠倒多锁获取顺序。
/// </summary>
public sealed class World
{
    private readonly List<Column> columns = [];
    // 连续模式保存全部代数，分页模式只保存未重建块共用的第一代模板。
    private readonly uint[] generations;
    private readonly uint[]?[]? generationPages;
    private readonly ulong[] alive;
    internal const int LogCapacity = 256;
    private readonly int[] changes;
    private readonly int blockShift;
    private long initialVersion;
    private long runStartVersion;
    private int runBlock = -1;
    private int liveCount;
    private long publishedVersion;
    internal object Identity { get; } = new();
    internal object? SyncRoot { get; }
    internal int BlockCount { get; }
    internal bool PersistentBitmaps { get; }

    internal readonly ref struct AccessScope
    {
        private readonly object? syncRoot;

        internal AccessScope(object? syncRoot)
        {
            this.syncRoot = syncRoot;
            if (syncRoot != null) Monitor.Enter(syncRoot);
        }

        public void Dispose()
        {
            if (syncRoot != null) Monitor.Exit(syncRoot);
        }
    }

    internal AccessScope Enter() => new(SyncRoot);

    /// <summary>创建时选定的并发模式。</summary>
    public WorldConcurrency Concurrency { get; }
    /// <summary>编号上界，不含该值。</summary>
    public int Capacity { get; }
    /// <summary>每块覆盖的实体编号数。</summary>
    public int BlockSize { get; }
    /// <summary>创建、销毁、写入及成功移除成员时递增的数据版本。独立读取可观察到批写中的中间版本。</summary>
    public long Version => Volatile.Read(ref publishedVersion);

    /// <summary>容量必须为正，块大小为 64 的正整数倍。关闭常驻位图时按需从布尔成员表生成位图。</summary>
    public World(int capacity, int blockSize = 1024, bool persistentBitmaps = true)
        : this(capacity, blockSize, persistentBitmaps, WorldConcurrency.Synchronized) { }

    /// <summary>按指定并发模式创建空世界。容量必须为正，块大小须为 64 的正整数倍。</summary>
    public World(int capacity, int blockSize, bool persistentBitmaps, WorldConcurrency concurrency)
        : this(capacity, blockSize, persistentBitmaps, false, concurrency) { }

    private World(int capacity, int blockSize, bool persistentBitmaps, bool pageGenerations, WorldConcurrency concurrency)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        if (blockSize < 64 || blockSize % 64 != 0)
            throw new ArgumentOutOfRangeException(nameof(blockSize));
        if (!Enum.IsDefined(concurrency)) throw new ArgumentOutOfRangeException(nameof(concurrency));
        Concurrency = concurrency;
        if (concurrency == WorldConcurrency.Synchronized) SyncRoot = new object();
        Capacity = capacity;
        BlockSize = blockSize;
        blockShift = BitOperations.IsPow2(blockSize) ? BitOperations.TrailingZeroCount((uint)blockSize) : -1;
        BlockCount = (capacity - 1) / blockSize + 1;
        PersistentBitmaps = persistentBitmaps;
        generations = new uint[pageGenerations ? Math.Min(blockSize, capacity) : capacity];
        if (pageGenerations) generationPages = new uint[BlockCount][];
        alive = new ulong[(capacity - 1) / 64 + 1];
        // 小世界直接扫描块版本，不为每个世界额外保留变更日志。
        changes = BlockCount >= 32 ? new int[LogCapacity] : [];
    }

    /// <summary>创建常驻位图世界，所有编号均已创建第一代实体，初始版本等于容量。</summary>
    public static World CreateDense(int capacity, int blockSize = 1024) =>
        CreateDense(capacity, blockSize, false);

    /// <summary>
    /// 创建所有编号均为第一代存活实体的常驻位图世界，初始版本等于容量。
    /// pageGenerations 为 true 时，仅在块内首次重建实体时分配该块的独立代数页。
    /// </summary>
    public static World CreateDense(int capacity, int blockSize, bool pageGenerations) =>
        CreateDense(capacity, blockSize, pageGenerations, WorldConcurrency.Synchronized);

    /// <summary>
    /// 按指定并发模式创建常驻位图世界，所有编号均为第一代存活实体，初始版本等于容量。
    /// pageGenerations 为 true 时各块在首次重建实体时分配独立代数页。
    /// </summary>
    public static World CreateDense(int capacity, int blockSize, bool pageGenerations, WorldConcurrency concurrency)
    {
        var world = new World(capacity, blockSize, true, pageGenerations, concurrency);
        Array.Fill(world.generations, 1u);
        Array.Fill(world.alive, ulong.MaxValue);
        int tail = capacity & 63;
        if (tail != 0) world.alive[^1] = (1UL << tail) - 1;
        world.liveCount = capacity;
        world.initialVersion = world.publishedVersion = capacity;
        return world;
    }

    /// <summary>
    /// 同步执行批写。同步模式下整个回调持有世界锁，允许同线程重入，禁止跨线程等待和锁顺序反转。
    /// 异常会释放锁并向外传播，已完成的写入不回滚。Capture 不受世界锁阻塞，
    /// 批内主动调用 Refresh 可提前发布中间结果。
    /// </summary>
    public void WriteBatch(Action<World> write)
    {
        ArgumentNullException.ThrowIfNull(write);
        using var guard = Enter();
        write(this);
    }

    /// <summary>返回指定编号当前存活的实体句柄。编号越界或空闲时抛出异常。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Entity GetEntity(int id)
    {
        using var guard = Enter();
        if ((uint)id >= (uint)Capacity) throw new ArgumentOutOfRangeException(nameof(id));
        if (!IsOccupied(id)) throw new InvalidOperationException("该编号没有存活的实体。");
        return new Entity(Identity, id, GenerationAt(id));
    }

    private uint GenerationAt(int id)
    {
        if (generationPages == null) return generations[id];
        int block = BlockOf(id);
        return (generationPages[block] ?? generations)[id - block * BlockSize];
    }

    internal ReadOnlySpan<uint> BlockGenerations(int block)
    {
        int start = block * BlockSize;
        int length = Math.Min(BlockSize, Capacity - start);
        return generationPages == null ? generations.AsSpan(start, length)
            : (generationPages[block] ?? generations).AsSpan(0, length);
    }

    /// <summary>注册一个独立的列句柄，同一类型可注册多次。</summary>
    public Column<T> Register<T>(string name) where T : unmanaged =>
        Import<T>(name, ReadOnlySpan<ComponentEntry<T>>.Empty);

    /// <summary>注册按需分配值页的列。pageSize 是每页槽数，须为正的 2 次幂。最后一个成员移除后释放该页。</summary>
    public Column<T> Register<T>(string name, int pageSize) where T : unmanaged =>
        Import<T>(name, ReadOnlySpan<ComponentEntry<T>>.Empty, pageSize);

    /// <summary>
    /// 所有编号均存活时，按编号顺序复制整列值。values 长度必须等于容量，调用期间不得修改输入。
    /// pageSize 为 0 时连续存储，否则须为正的 2 次幂，末页按实际长度分配。成功后世界版本递增一次。
    /// </summary>
    public Column<T> ImportDense<T>(string name, ReadOnlySpan<T> values, int pageSize = 0) where T : unmanaged
    {
        if (values.Length != Capacity) throw new ArgumentException("值数量必须等于世界容量。", nameof(values));
        return AddDense(name, values, null, pageSize);
    }

    /// <summary>
    /// 所有编号均存活时同步初始化整列。pageSize 为 0 时调用一次，否则须为正的 2 次幂，
    /// 按页首编号升序逐页调用，末页可较短。目标区间只在回调期间有效，未写入的值为默认值。
    /// 回调不得修改世界。若回调抛错、改变世界版本或注册新列，本列不发布，已完成的重入操作保留。
    /// 成功后世界版本递增一次。
    /// </summary>
    public Column<T> InitializeDense<T>(string name, ColumnInitializer<T> initialize, int pageSize = 0) where T : unmanaged
    {
        ArgumentNullException.ThrowIfNull(initialize);
        return AddDense(name, default, initialize, pageSize);
    }

    private Column<T> AddDense<T>(string name, ReadOnlySpan<T> values, ColumnInitializer<T>? initialize,
        int pageSize) where T : unmanaged
    {
        using var guard = Enter();
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (pageSize != 0 && !BitOperations.IsPow2(pageSize)) throw new ArgumentOutOfRangeException(nameof(pageSize));
        if (liveCount != Capacity) throw new InvalidOperationException("整列初始化要求所有编号均已创建实体。");
        long before = Version;
        long version = checked(before + 1);
        var column = new Column<T>(this, name, columns.Count, pageSize, false);
        for (int first = 0; first < Capacity;)
        {
            var destination = column.InitializeRange(first);
            if (initialize == null) values.Slice(first, destination.Length).CopyTo(destination);
            else
            {
                initialize(first, destination);
                // 注册空列不会推进版本，但会占用此前预留的槽位。
                if (Version != before || columns.Count != column.Slot)
                    throw new InvalidOperationException("整列初始化期间世界版本或列数发生变化。");
            }
            first += destination.Length;
        }
        column.MarkAllPresent(version);
        columns.Add(column);
        Publish(version, -1);
        return column;
    }

    /// <summary>
    /// 按当前存活实体的编号批量新建一列，串行执行，不接收延迟命令。
    /// 编号重复、越界或空闲时整列拒绝，世界版本不变。非空列成功发布时版本递增一次，
    /// 空列等同于注册。名称不能为 null、空字符串或纯空白。
    /// </summary>
    public Column<T> Import<T>(string name, ReadOnlySpan<ComponentEntry<T>> entries) where T : unmanaged =>
        ImportCore(name, entries, 0);

    /// <summary>按需分配值页的批量导入。pageSize 须为正的 2 次幂。校验与版本规则同稠密导入。</summary>
    public Column<T> Import<T>(string name, ReadOnlySpan<ComponentEntry<T>> entries, int pageSize) where T : unmanaged
    {
        if (!System.Numerics.BitOperations.IsPow2(pageSize)) throw new ArgumentOutOfRangeException(nameof(pageSize));
        return ImportCore(name, entries, pageSize);
    }

    /// <summary>注册紧凑列。要求常驻位图，每 64 个 ID 共用一个按需分配的值数组。</summary>
    public Column<T> RegisterCompact<T>(string name) where T : unmanaged =>
        ImportCompact<T>(name, ReadOnlySpan<ComponentEntry<T>>.Empty);

    /// <summary>按每 64 个 ID 的实际成员数分配并导入紧凑列。要求常驻位图，校验与版本规则同稠密导入。
    /// 输入会读取两遍，调用期间不得修改 <paramref name="entries"/> 所引用的底层存储。</summary>
    public Column<T> ImportCompact<T>(string name, ReadOnlySpan<ComponentEntry<T>> entries) where T : unmanaged
    {
        if (!PersistentBitmaps) throw new NotSupportedException("紧凑列需要常驻位图。");
        return ImportCore(name, entries, 0, compact: true);
    }

    private Column<T> ImportCore<T>(string name, ReadOnlySpan<ComponentEntry<T>> entries, int pageSize,
        bool compact = false) where T : unmanaged
    {
        using var guard = Enter();
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var column = new Column<T>(this, name, columns.Count, pageSize, compact);
        long version = entries.IsEmpty ? Version : checked(Version + 1);
        bool dense = liveCount == Capacity;
        // 未发布列的成员表同时用于查重，所有条目通过校验后才提交版本和列。
        foreach (ref readonly var entry in entries)
        {
            int id = entry.Id;
            if ((uint)id >= (uint)Capacity) throw new ArgumentOutOfRangeException(nameof(entries), id, "实体编号越界。");
            if (!dense && !IsOccupied(id)) throw new InvalidOperationException($"编号 {id} 没有存活的实体。");
            if (column.Contains(id)) throw new ArgumentException($"实体编号 {id} 重复。", nameof(entries));
            if (compact) column.ChangeMembership(id, true, version);
            else column.Write(id, entry.Value, false, version);
        }
        if (compact) column.FillCompact(entries);
        columns.Add(column);
        // 已存在的查询不可能引用本次新注册的列，但仍需占用对应版本的日志槽。
        if (!entries.IsEmpty) Publish(version, -1);
        return column;
    }

    /// <summary>在空闲编号处创建不含任何列的实体。代数耗尽时拒绝复用。</summary>
    public Entity Create(int id)
    {
        using var guard = Enter();
        if ((uint)id >= (uint)Capacity) throw new ArgumentOutOfRangeException(nameof(id));
        if (IsOccupied(id)) throw new InvalidOperationException("该编号已被占用。");
        long version = checked(Version + 1);
        var page = generations;
        int offset = id;
        if (generationPages != null)
        {
            int block = BlockOf(id);
            page = generationPages[block] ??= BlockGenerations(block).ToArray();
            offset -= block * BlockSize;
        }
        uint generation = checked(page[offset] + 1);
        page[offset] = generation;
        alive[id >> 6] |= 1UL << (id & 63);
        liveCount++;
        Publish(version, id);
        return new Entity(Identity, id, generation);
    }

    private bool IsOccupied(int id) => (alive[id >> 6] & (1UL << (id & 63))) != 0;

    private bool IsCurrent(Entity entity) =>
        IsOccupied(entity.Id) && GenerationAt(entity.Id) == entity.Generation;

    /// <summary>检查实体是否属于本世界且仍处于当前代。</summary>
    public bool IsAlive(Entity entity)
    {
        using var guard = Enter();
        return entity.Identity == Identity && IsCurrent(entity);
    }

    private void RequireAlive(Entity entity)
    {
        if (entity.Identity != Identity) throw new ArgumentException("实体不属于本世界。", nameof(entity));
        if (!IsCurrent(entity)) throw new InvalidOperationException("实体已失效。");
    }

    /// <summary>销毁当前实体并移除其所有列成员。</summary>
    public void Destroy(Entity entity)
    {
        using var guard = Enter();
        RequireAlive(entity);
        long version = checked(Version + 1);
        foreach (var column in columns)
            if (column.Contains(entity.Id)) column.RemoveMember(entity.Id, version);
        alive[entity.Id >> 6] &= ~(1UL << (entity.Id & 63));
        liveCount--;
        Publish(version, entity.Id);
    }

    /// <summary>
    /// 读取当前组件值的副本，不推进世界版本。实体不属于本世界、代际失效或缺少该组件时
    /// 返回 false 并输出默认值。列为空或属于其他世界时抛出参数异常。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGet<T>(Entity entity, Column<T> column, out T value) where T : unmanaged
    {
        using var guard = Enter();
        RequireColumn(column);
        if (entity.Identity == Identity && IsCurrent(entity) && column.Contains(entity.Id))
        {
            value = column.ReadValue(entity.Id);
            return true;
        }
        value = default;
        return false;
    }

    /// <summary>
    /// 按编号更新当前占用者的已有组件，不检查代际。禁止用于延迟命令或跨帧保存的旧编号，
    /// 需要验证代际时应通过 Entity 调用 TryGet 和 Set。
    /// 列为空或不属于本世界时抛出参数异常。编号越界、空闲或缺少组件时返回 false，不调用变换。
    /// 成功时即使结果相同也推进一次版本。变换抛错时不写回，若变换返回时世界版本已改变，
    /// 则保留重入操作的修改并抛出 InvalidOperationException。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryUpdateCurrent<T, TUpdate>(int id, Column<T> column, TUpdate update)
        where T : unmanaged where TUpdate : struct, IComponentUpdate<T>
    {
        using var guard = Enter();
        RequireColumn(column);
        return UpdateCore(id, column, update);
    }

    /// <summary>
    /// 按输入顺序逐项更新当前占用者的已有组件，返回成功次数。重复编号依次生效，越界、空闲或缺少组件时跳过。
    /// 每项按值传入变换，成功即推进一次版本。回调抛错或重入修改世界时停止，保留已完成的写入。
    /// 同步模式下全程持锁。调用期间不得更改 ids。不检查代际，禁止用于延迟命令。
    /// </summary>
    public int UpdateManyCurrent<T, TUpdate>(Column<T> column, ReadOnlySpan<int> ids, TUpdate update)
        where T : unmanaged where TUpdate : struct, IComponentUpdate<T>
    {
        using var guard = Enter();
        RequireColumn(column);
        int count = 0;
        foreach (int id in ids)
            if (UpdateCore(id, column, update)) count++;
        return count;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool UpdateCore<T, TUpdate>(int id, Column<T> column, TUpdate update)
        where T : unmanaged where TUpdate : struct, IComponentUpdate<T>
    {
        if ((uint)id >= (uint)Capacity || !column.Contains(id)) return false;
        long before = Version;
        long version = checked(before + 1);
        column.UpdateExisting(id, update, before);
        int block = BlockOf(id);
        column.ValueStamps[block] = version;
        PublishBlock(version, block);
        return true;
    }

    /// <summary>添加成员或更新已有值。仅改值时保留成员版本。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Set<T>(Entity entity, Column<T> column, T value) where T : unmanaged
    {
        using var guard = Enter();
        RequireAlive(entity);
        RequireColumn(column);
        SetCore(entity.Id, column, value);
    }

    /// <summary>
    /// 按当前编号添加或覆盖组件，不检查代际。禁止用于延迟命令或跨帧保存的旧编号，
    /// 需要验证代际时应使用带 Entity 的 Set。列为空或属于其他世界时抛出参数异常。
    /// 编号越界或空闲时返回 false，版本不变。成功时即使值相同也推进一次版本。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TrySetCurrent<T>(int id, Column<T> column, T value) where T : unmanaged
    {
        using var guard = Enter();
        RequireColumn(column);
        return SetCurrentCore(id, column, value);
    }

    /// <summary>
    /// 按输入顺序为当前占用者添加或覆盖组件，返回成功次数。越界或空闲时跳过，重复编号及同值写入均逐次推进版本。
    /// 同步模式下全程持锁，异常保留已完成的写入。调用期间不得更改 entries。不检查代际，禁止用于延迟命令。
    /// </summary>
    public int SetManyCurrent<T>(Column<T> column, ReadOnlySpan<ComponentEntry<T>> entries) where T : unmanaged
    {
        using var guard = Enter();
        RequireColumn(column);
        int count = 0;
        foreach (ref readonly var entry in entries)
            if (SetCurrentCore(entry.Id, column, entry.Value)) count++;
        return count;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool SetCurrentCore<T>(int id, Column<T> column, T value) where T : unmanaged
    {
        if ((uint)id >= (uint)Capacity || (liveCount != Capacity && !IsOccupied(id))) return false;
        SetCore(id, column, value);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void SetCore<T>(int id, Column<T> column, T value) where T : unmanaged
    {
        long version = checked(Version + 1);
        column.Write(id, value, column.Contains(id), version);
        Publish(version, id);
    }

    /// <summary>移除指定列成员。成员本来就不存在时返回 false，版本不变。</summary>
    public bool Remove<T>(Entity entity, Column<T> column) where T : unmanaged
    {
        using var guard = Enter();
        RequireAlive(entity);
        RequireColumn(column);
        return RemoveCore(entity.Id, column);
    }

    /// <summary>
    /// 按编号移除当前占用者的组件，不检查代际。禁止用于延迟命令或跨帧旧编号，
    /// 需要验证代际时应使用带 Entity 的 Remove。列为空或属于其他世界时抛出参数异常。
    /// 编号越界、空闲或缺少组件时返回 false，版本不变。成功时世界版本递增一次。
    /// </summary>
    public bool TryRemoveCurrent<T>(int id, Column<T> column) where T : unmanaged
    {
        using var guard = Enter();
        RequireColumn(column);
        return RemoveCore(id, column);
    }

    /// <summary>
    /// 按输入顺序移除当前占用者的组件，返回成功次数。越界、空闲、缺少组件及重复移除时跳过，每次成功推进一次版本。
    /// 同步模式下全程持锁，异常保留已完成的写入。调用期间不得更改 ids。不检查代际，禁止用于延迟命令。
    /// </summary>
    public int RemoveManyCurrent<T>(Column<T> column, ReadOnlySpan<int> ids) where T : unmanaged
    {
        using var guard = Enter();
        RequireColumn(column);
        int count = 0;
        foreach (int id in ids)
            if (RemoveCore(id, column)) count++;
        return count;
    }

    private bool RemoveCore<T>(int id, Column<T> column) where T : unmanaged
    {
        if ((uint)id >= (uint)Capacity || !column.Contains(id)) return false;
        long version = checked(Version + 1);
        int block = column.RemoveMember(id, version);
        PublishBlock(version, block);
        return true;
    }

    internal int BlockOf(int id) => blockShift >= 0 ? id >> blockShift : id / BlockSize;

    private void Publish(long version, int id) =>
        PublishBlock(version, changes.Length == 0 || id < 0 ? -1 : BlockOf(id));

    private void PublishBlock(long version, int block)
    {
        if (changes.Length != 0)
        {
            changes[(int)(version & (LogCapacity - 1))] = block;
            if (block != runBlock)
            {
                // 记录连续段首笔变更前的版本。导入标记也会截断前一段。
                runStartVersion = Version;
                runBlock = block;
            }
        }
        Volatile.Write(ref publishedVersion, version);
    }

    // 成功时返回去重后严格升序的候选块，具体查询仍按列版本判断相关性。历史不完整或空间不足时由调用方全扫。
    internal bool TryGetChangedBlocks(long since, Span<int> destination, out int count)
    {
        count = 0;
        if (since == Version) return true;
        if (since < initialVersion || since > Version || changes.Length == 0) return false;
        if (runBlock >= 0 && since >= runStartVersion)
        {
            if (destination.IsEmpty) return false;
            destination[0] = runBlock;
            count = 1;
            return true;
        }
        if (Version - since > changes.Length) return false;

        Span<int> candidates = stackalloc int[(int)(Version - since)];
        int length = 0, previous = -1;
        bool sorted = true;
        while (since < Version)
        {
            int block = changes[(int)(++since & (LogCapacity - 1))];
            if (block < 0 || block == previous) continue;
            if (block < previous) sorted = false;
            candidates[length++] = block;
            previous = block;
        }
        if (sorted)
        {
            if (!candidates[..length].TryCopyTo(destination)) return false;
            count = length;
            return true;
        }
        candidates[..length].Sort();
        for (int i = 0; i < length; i++)
        {
            if (i > 0 && candidates[i] == candidates[i - 1]) continue;
            if (count == destination.Length)
            {
                count = 0;
                return false;
            }
            destination[count++] = candidates[i];
        }
        return true;
    }

    private void RequireColumn(Column column)
    {
        ArgumentNullException.ThrowIfNull(column);
        if (column.World != this) throw new ArgumentException("列不属于本世界。", nameof(column));
    }

    internal Column[] FreezeColumns(Column[] fields, bool allowEmpty = false)
    {
        ArgumentNullException.ThrowIfNull(fields);
        if (!allowEmpty && fields.Length == 0) throw new ArgumentException("至少指定一列。", nameof(fields));
        // 世界锁无法阻止调用方改写传入的数组，只校验后续实际持有的副本。
        fields = (Column[])fields.Clone();
        for (int i = 0; i < fields.Length; i++)
        {
            RequireColumn(fields[i]);
            if (Array.IndexOf(fields, fields[i], 0, i) >= 0)
                throw new ArgumentException("不能重复指定同一列。", nameof(fields));
        }
        return fields;
    }

    /// <summary>开始查询，要求实体具有全部指定列。</summary>
    public Selection Select(params Column[] required)
    {
        using var guard = Enter();
        return new Selection(this, FreezeColumns(required));
    }

    /// <summary>为常驻位图创建调用者持有的交集缓存，使用完毕后由调用者释放。</summary>
    public IntersectionCache Cache(params Column[] columns)
    {
        using var guard = Enter();
        var frozen = FreezeColumns(columns);
        if (!PersistentBitmaps) throw new NotSupportedException("交集缓存需要常驻位图。");
        return new IntersectionCache(this, frozen);
    }
}
