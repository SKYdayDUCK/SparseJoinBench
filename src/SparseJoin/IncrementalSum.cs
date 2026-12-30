namespace SparseJoin;

/// <summary>
/// 缓存最近一次成功归并的快照及各块部分和。每个实例绑定一个固定纯函数，
/// 不得依赖会变化的外部状态或要求逐次执行的副作用。仅允许单一提交者，不支持重入。
/// </summary>
public sealed class IncrementalSum
{
    private readonly Func<Block, long> compute;
    private readonly Func<int, Block, long> computeIndexed;
    private Snapshot? previous;
    private long[] partials = [];
    private long[] pending = [];
    private int[] indices = [];
    private long total;
    private int busy;

    /// <summary>绑定块计算函数。函数必须支持空块，使用并行执行器时还须支持并发调用。</summary>
    public IncrementalSum(Func<Block, long> compute)
    {
        ArgumentNullException.ThrowIfNull(compute);
        this.compute = compute;
        computeIndexed = ComputeBlock;
    }

    /// <summary>最近一次成功求和实际重算的块数。失败不改变该值，清空后为零。</summary>
    public int LastRecomputedBlocks { get; private set; }

    /// <summary>
    /// 仅重算同一逻辑位置上引用变化的块，按块号顺序以 64 位回绕求和。
    /// 可跳过版本或回看旧快照。相同快照或沿用同一块目录的快照直接复用结果。
    /// 不传执行器时串行执行，传入时将变化块及正数 minRowsPerWorker 交给执行器调度。
    /// 执行器由调用者持有。计算失败时保留上次成功结果。
    /// </summary>
    public long Sum(Snapshot snapshot, IBlockExecutor? workers = null, int minRowsPerWorker = 65536)
    {
        Enter();
        try
        {
            ArgumentNullException.ThrowIfNull(snapshot);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(minRowsPerWorker);
            if (ReferenceEquals(previous, snapshot) || snapshot.SharesBlocksWith(previous))
            {
                previous = snapshot;
                LastRecomputedBlocks = 0;
                return total;
            }

            int blocks = snapshot.BlockCount;
            if (indices.Length < blocks)
            {
                pending = new long[blocks];
                Array.Resize(ref partials, blocks);
                indices = new int[blocks];
            }
            var changed = snapshot.ChangesSince(previous);
            int count = changed.Length;
            if (!changed.IsEmpty) changed.CopyTo(indices);
            else
                for (int i = 0; i < blocks; i++)
                    if (previous == null || i >= previous.BlockCount ||
                        !ReferenceEquals(previous.GetBlock(i), snapshot.GetBlock(i)))
                        indices[count++] = i;

            // 回调只写各自的暂存槽。所有分区成功返回后才能改写已提交的部分和。
            if (workers != null)
                workers.Execute(new BlockWork(snapshot, indices, count, computeIndexed, minRowsPerWorker));
            else
                for (int j = 0; j < count; j++)
                    ComputeBlock(indices[j], snapshot.GetBlock(indices[j]));

            // 直接后继具有相同的逻辑块范围，回绕加法允许按差额更新总和。
            long sum = changed.IsEmpty ? 0 : total;
            for (int j = 0; j < count; j++)
            {
                int i = indices[j];
                if (!changed.IsEmpty) sum = unchecked(sum + pending[i] - partials[i]);
                partials[i] = pending[i];
            }
            if (changed.IsEmpty)
                for (int i = 0; i < blocks; i++) sum = unchecked(sum + partials[i]);
            previous = snapshot;
            LastRecomputedBlocks = count;
            return total = sum;
        }
        finally
        {
            Volatile.Write(ref busy, 0);
        }
    }

    private long ComputeBlock(int index, Block block) => pending[index] = compute(block);

    /// <summary>释放快照引用和工作数组，保留绑定的函数。下一次求和将重新计算所有块。</summary>
    public void Clear()
    {
        Enter();
        previous = null;
        partials = [];
        pending = [];
        indices = [];
        total = 0;
        LastRecomputedBlocks = 0;
        Volatile.Write(ref busy, 0);
    }

    private void Enter()
    {
        if (Interlocked.CompareExchange(ref busy, 1, 0) != 0)
            throw new InvalidOperationException("增量求和正在使用中。");
    }
}
