using System.Runtime.ExceptionServices;

namespace SparseJoin;

/// <summary>同步执行一批互相独立的块计算。实现可串行或并行调度，无须保持块间顺序。</summary>
public interface IBlockExecutor
{
    /// <summary>
    /// 工作项仅在本次调用期间借用，不得保留或在返回后调用。成功时必须对每个索引恰好调用一次
    /// <see cref="BlockWork.Invoke"/>。回调失败后不得重试，必须等待所有在途调用结束再向提交者抛出异常。
    /// </summary>
    void Execute(BlockWork work);
}

/// <summary>一次同步提交借用的工作项。索引仅在本批内有效，可能只对应快照的一部分块。默认值表示空批。</summary>
public readonly struct BlockWork
{
    private readonly Snapshot snapshot;
    private readonly int[] indices;
    private readonly Func<int, Block, long> compute;

    internal BlockWork(Snapshot snapshot, int[] indices, int count, Func<int, Block, long> compute,
        int minRowsPerWorker)
    {
        this.snapshot = snapshot;
        this.indices = indices;
        this.compute = compute;
        Count = count;
        MinRowsPerWorker = minRowsPerWorker;
    }

    /// <summary>本批工作项数，包含空块。</summary>
    public int Count { get; }

    /// <summary>本批块的总匹配行数。部分块提交时按需遍历，建议每次调度只读取一次。</summary>
    public int RowCount => Count == 0 ? 0 : CountRows(snapshot, indices, Count);

    /// <summary>按总匹配行数估算分区数量的提示。按块划分时各分区行数可以不同，空块也须处理。</summary>
    public int MinRowsPerWorker { get; }

    /// <summary>执行一个工作项。索引从零开始且小于 Count，不是快照中的逻辑块号。</summary>
    public void Invoke(int index)
    {
        if ((uint)index >= (uint)Count) throw new ArgumentOutOfRangeException(nameof(index));
        int block = indices[index];
        compute(block, snapshot.GetBlock(block));
    }

    internal void ExecuteOn(SnapshotWorkers workers)
    {
        if (Count != 0) workers.SumIndexed(snapshot, indices, Count, compute, MinRowsPerWorker);
    }

    internal static int CountRows(Snapshot snapshot, int[] indices, int count)
    {
        // 内部提交的逻辑块号唯一，覆盖全部块时直接使用快照行数。
        if (count == snapshot.BlockCount) return snapshot.Count;
        int rows = 0;
        for (int i = 0; i < count; i++) rows += snapshot.GetBlock(indices[i]).Count;
        return rows;
    }
}

/// <summary>
/// 使用 .NET Parallel.For 的同步执行器。线程池线程或需要自定义等待通知的同步上下文提交时，
/// 直接在当前线程串行执行。其他线程并行提交时，等待中断延迟到所有在途计算结束后抛出。
/// </summary>
public sealed class ParallelBlockExecutor : IBlockExecutor
{
    private readonly int maxWorkers;

    /// <summary>指定正整数并行度上限。实际并行度还受本批块数和行数限制。</summary>
    public ParallelBlockExecutor(int maxWorkers)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxWorkers);
        this.maxWorkers = maxWorkers;
    }

    /// <inheritdoc/>
    public void Execute(BlockWork work)
    {
        // 自定义 Wait 可能抛错，使提交者在后台回调仍使用借用数组时提前退出。
        int workers = Thread.CurrentThread.IsThreadPoolThread || SynchronizationContext.Current?.IsWaitNotificationRequired() == true
            ? 1 : Math.Min(maxWorkers, work.Count);
        if (workers > 1) workers = Math.Min(workers, work.RowCount / work.MinRowsPerWorker);
        if (workers < 2)
        {
            for (int i = 0; i < work.Count; i++) work.Invoke(i);
            return;
        }
        ExecuteParallel(work, workers);
    }

    private static void ExecuteParallel(BlockWork work, int workers)
    {
        // 等待任务的完成信号，避免同步等待在提交线程内联执行 Parallel.For。
        // 只有提交线程的等待可重试；回调抛出的中断在完成后单独传播。
        using var task = Task.Run(() =>
        {
            var options = new ParallelOptions { MaxDegreeOfParallelism = workers, TaskScheduler = TaskScheduler.Default };
            Parallel.For(0, work.Count, options, work.Invoke);
        });
        ThreadInterruptedException? interrupted = null;
        while (!task.IsCompleted)
        {
            try { ((IAsyncResult)task).AsyncWaitHandle.WaitOne(); }
            catch (ThreadInterruptedException error) { interrupted ??= error; }
        }
        if (interrupted != null)
        {
            if (task.Exception is { } failure) throw new AggregateException(interrupted, failure);
            ExceptionDispatchInfo.Throw(interrupted);
        }
        try
        {
            task.GetAwaiter().GetResult();
        }
        catch (AggregateException error) when (error.InnerExceptions.Count == 1)
        {
            ExceptionDispatchInfo.Throw(error.InnerExceptions[0]);
        }
    }
}
