namespace SparseJoin;

/// <summary>
/// 一次提交多个独立的块归并，共用执行器的一次调度。实例复用工作数组，
/// 不缓存快照或复用上次的计算结果。并发或重入调用会抛出 InvalidOperationException。
/// </summary>
public sealed class BlockSumBatch
{
    private readonly Func<Block, long>[] computations;
    private readonly Func<int, Block, long> computeIndexed;
    private int[] indices = [];
    private long[] partials = [];
    private int busy;

    /// <summary>
    /// 复制至少一个非空计算函数。函数须支持空块及并发调用，允许独立副作用，
    /// 但不得依赖其他块或任务的执行顺序。
    /// </summary>
    public BlockSumBatch(params Func<Block, long>[] computations)
    {
        ArgumentNullException.ThrowIfNull(computations);
        this.computations = (Func<Block, long>[])computations.Clone();
        if (this.computations.Length == 0 || Array.IndexOf(this.computations, null) >= 0)
            throw new ArgumentException("至少需要一个计算函数，且不能包含空项。", nameof(computations));
        computeIndexed = ComputeBlock;
    }

    /// <summary>
    /// 对每块按注册顺序执行各项函数，按块号顺序以 64 位回绕相加。
    /// 成功后仅覆盖 results 的前 N 项，N 为计算函数数目。失败时不写结果，不回滚回调副作用。
    /// 执行器由调用者持有，接收正数 minRowsPerWorker 作为估算分区数量的提示，各分区实际行数可以不同。
    /// </summary>
    public void Run(Snapshot snapshot, Span<long> results, IBlockExecutor workers, int minRowsPerWorker = 65536)
    {
        if (Interlocked.CompareExchange(ref busy, 1, 0) != 0)
            throw new InvalidOperationException("批量求和正在使用中。");
        try
        {
            ArgumentNullException.ThrowIfNull(snapshot);
            ArgumentNullException.ThrowIfNull(workers);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(minRowsPerWorker);
            int width = computations.Length;
            if (results.Length < width)
                throw new ArgumentException("结果空间不足。", nameof(results));

            int blocks = snapshot.BlockCount;
            int length = checked(blocks * width);
            if (indices.Length < blocks)
            {
                partials = new long[length];
                indices = new int[blocks];
                for (int i = 0; i < blocks; i++) indices[i] = i;
            }

            workers.Execute(new BlockWork(snapshot, indices, blocks, computeIndexed, minRowsPerWorker));
            // 每块独占一行。所有回调完成后才复用首行累加，最后一次性写给调用者。
            for (int offset = width; offset < length; offset += width)
                for (int i = 0; i < width; i++)
                    partials[i] = unchecked(partials[i] + partials[offset + i]);
            partials.AsSpan(0, width).CopyTo(results);
        }
        finally
        {
            Volatile.Write(ref busy, 0);
        }
    }

    private long ComputeBlock(int index, Block block)
    {
        int offset = index * computations.Length;
        for (int i = 0; i < computations.Length; i++)
            partials[offset + i] = computations[i](block);
        return 0;
    }
}
