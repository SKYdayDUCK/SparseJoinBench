using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;

namespace SparseJoin;

/// <summary>后台线程空闲及提交者等待结果时采用的等待方式。</summary>
public enum WorkerWaitMode
{
    /// <summary>自旋至指定时限后挂起。</summary>
    Timed,
    /// <summary>直接进入带条件的监视器等待。</summary>
    Park,
    /// <summary>短暂自旋，在即将让出调度前挂起，单核时直接挂起。</summary>
    Adaptive
}

/// <summary>
/// 供单一提交者重复使用的快照归并线程组。调用线程承担一个分区，其余线程按需启动并复用。
/// 使用完毕必须释放。准备和计算不可并发或重入，期间也不能释放，否则抛出 InvalidOperationException。
/// </summary>
public sealed class SnapshotWorkers : IDisposable, IBlockExecutor
{
    private const int Idle = 0, Running = 1, Disposed = 2;
    private const int Parked = -1, Ready = 1, Waiting = 2, Stop = 3, Offered = 4;
    private readonly WorkerWaitMode idleMode, completionMode;
    private readonly int automaticBudget = int.MaxValue;
    private readonly long idleSpinTicks, completionSpinTicks;

    // 将各线程频繁改写的状态和结果分隔开。每个槽只有一个提交者和一个工作线程。
    [StructLayout(LayoutKind.Sequential, Size = 128)]
    private sealed class Slot
    {
        internal int State;
        internal long Result;
    }

    private readonly Slot[] slots;
    private readonly Thread[] threads;
    private int started;
    private long assistedPartitions;
    private int state;
    private Snapshot? current;
    private Func<Block, long>? callback;
    private Func<int, Block, long>? indexedCallback;
    private int[]? indices;
    private int blockCount;
    private int partitions;
    private ExceptionDispatchInfo? failure;

    /// <summary>最大并行分区数，包含调用线程。</summary>
    public int Workers => threads.Length + 1;

    /// <summary>已成功启动的后台线程累计数，不含提交线程，释放后保留该计数。</summary>
    public int StartedWorkers => Volatile.Read(ref started);

    /// <summary>
    /// 允许提交者算完自己的分区后接手后台尚未领取的分区，默认关闭。
    /// 启用后回调可能在提交线程上执行多个分区，不能依赖各分区同时运行。
    /// </summary>
    public bool AllowCallerAssist { get; init; }

    /// <summary>
    /// 提交者累计接手的分区数，批次结束时一次计入，包含回调失败的分区。
    /// 串行计算和未启用接手时不增加。可并发读取，释放后保留。
    /// </summary>
    public long AssistedPartitions => Volatile.Read(ref assistedPartitions);

    /// <summary>
    /// 按创建时进程可见的逻辑处理器数扣除预留量，为单一提交者创建线程组。
    /// 分区上限包含提交线程，至少为 1。此方法不绑定核心、不保证处理器配额或性能，也不动态调整分区上限。
    /// </summary>
    /// <param name="maxWorkers">分区上限，取值 1 至 256。</param>
    /// <param name="reservedProcessors">计算分区上限时预留的逻辑处理器数，须非负。</param>
    /// <param name="waitMode">后台线程与提交者共用的等待方式。</param>
    /// <param name="spinMicroseconds">取值 0 至 1,000,000，仅 Timed 使用该时限。</param>
    public static SnapshotWorkers ForHost(int maxWorkers = 16, int reservedProcessors = 1,
        WorkerWaitMode waitMode = WorkerWaitMode.Adaptive, int spinMicroseconds = 500)
    {
        if (maxWorkers is < 1 or > 256) throw new ArgumentOutOfRangeException(nameof(maxWorkers));
        ArgumentOutOfRangeException.ThrowIfNegative(reservedProcessors);
        int available = Math.Max(1, Environment.ProcessorCount - reservedProcessors);
        return new SnapshotWorkers(Math.Min(maxWorkers, available), waitMode, spinMicroseconds);
    }

    /// <summary>
    /// 并行分区上限为 1 至 256。创建时记录进程可见的逻辑处理器数，不改变分区上限。
    /// 当批实际分区数超过该值时，提交者等待完成和后台线程完成该批分区后的空闲等待均直接挂起。
    /// 其他情况及后台线程首次等待使用 500 微秒的定时自旋。
    /// </summary>
    public SnapshotWorkers(int workers) : this(workers, WorkerWaitMode.Timed)
    {
        automaticBudget = Environment.ProcessorCount;
    }

    /// <summary>使用指定等待方式。定时模式的自旋时限为 500 微秒。</summary>
    public SnapshotWorkers(int workers, WorkerWaitMode waitMode) : this(workers, waitMode, 500) { }

    /// <summary>创建按需启动的线程组，串行提交不启动后台线程。</summary>
    /// <param name="workers">包含提交线程在内的分区上限，取值 1 至 256。</param>
    /// <param name="waitMode">后台空闲与提交者等待结果共用的等待方式。</param>
    /// <param name="spinMicroseconds">取值 0 至 1,000,000。仅 Timed 使用该时限，0 表示直接挂起。
    /// Park 和 Adaptive 仍检查范围，但不使用该时限。</param>
    public SnapshotWorkers(int workers, WorkerWaitMode waitMode, int spinMicroseconds)
        : this(workers, waitMode, spinMicroseconds, waitMode, spinMicroseconds, shared: true) { }

    /// <summary>分别配置后台线程等待新任务和提交者等待结果的策略。仅 Timed 使用自旋时限，0 表示直接挂起。</summary>
    /// <param name="workers">包含提交线程在内的分区上限，取值 1 至 256。</param>
    /// <param name="idleMode">后台线程空闲时的等待方式。</param>
    /// <param name="idleSpinMicroseconds">后台线程的自旋时限，取值 0 至 1,000,000。</param>
    /// <param name="completionMode">提交者等待分区完成时的等待方式。</param>
    /// <param name="completionSpinMicroseconds">提交者的自旋时限，取值 0 至 1,000,000。</param>
    public SnapshotWorkers(int workers, WorkerWaitMode idleMode, int idleSpinMicroseconds,
        WorkerWaitMode completionMode, int completionSpinMicroseconds)
        : this(workers, idleMode, idleSpinMicroseconds, completionMode, completionSpinMicroseconds, shared: false) { }

    private SnapshotWorkers(int workers, WorkerWaitMode idleMode, int idleSpinMicroseconds,
        WorkerWaitMode completionMode, int completionSpinMicroseconds, bool shared)
    {
        if (workers is < 1 or > 256) throw new ArgumentOutOfRangeException(nameof(workers));
        if (!Enum.IsDefined(idleMode))
            throw new ArgumentOutOfRangeException(shared ? "waitMode" : nameof(idleMode));
        if (idleSpinMicroseconds is < 0 or > 1_000_000)
            throw new ArgumentOutOfRangeException(shared ? "spinMicroseconds" : nameof(idleSpinMicroseconds));
        if (!shared)
        {
            if (!Enum.IsDefined(completionMode)) throw new ArgumentOutOfRangeException(nameof(completionMode));
            if (completionSpinMicroseconds is < 0 or > 1_000_000)
                throw new ArgumentOutOfRangeException(nameof(completionSpinMicroseconds));
        }
        this.idleMode = idleMode;
        this.completionMode = completionMode;
        idleSpinTicks = Stopwatch.Frequency * idleSpinMicroseconds / 1_000_000;
        completionSpinTicks = Stopwatch.Frequency * completionSpinMicroseconds / 1_000_000;
        slots = new Slot[workers - 1];
        threads = new Thread[slots.Length];
    }

    private void Enter()
    {
        int prior = Interlocked.CompareExchange(ref state, Running, Idle);
        ObjectDisposedException.ThrowIf(prior == Disposed, this);
        if (prior != Idle) throw new InvalidOperationException("线程组正在准备或计算。");
    }

    /// <summary>
    /// 提前请求启动指定分区所需的后台线程，不缩减或重启已有线程，不改变后续计算的分区数。
    /// 返回仅保证启动请求成功，不保证所有线程已进入等待，也不绑定核心。部分启动失败后可重试或释放。
    /// 可在独立加载任务中调用，提交计算或释放线程组前必须等待该任务完成。
    /// </summary>
    /// <param name="partitions">包含提交者在内的分区数，取值 1 至 <see cref="Workers"/>。</param>
    public void Prepare(int partitions)
    {
        Enter();
        try
        {
            if (partitions < 1 || partitions > Workers) throw new ArgumentOutOfRangeException(nameof(partitions));
            EnsureStarted(partitions - 1);
        }
        finally
        {
            Volatile.Write(ref state, Idle);
        }
    }

    private void EnsureStarted(int required)
    {
        // 全部启动后才发布任务。失败时已启动的前缀仍归线程组所有，可复用或释放。
        while (started < required)
        {
            int index = started;
            slots[index] = new Slot();
            threads[index] = new Thread(() => Work(index)) { IsBackground = true };
            threads[index].UnsafeStart();
            Volatile.Write(ref started, index + 1);
        }
    }

    /// <summary>
    /// 将连续块均分给各分区，每块计算一次（含空块），结果按 64 位回绕相加。
    /// 分区数受线程数、块数和总行数除以 minRowsPerWorker 的商限制，少于两份时串行。
    /// 回调须线程安全。回调异常在所有分区结束后重新抛出，线程组仍可使用。
    /// 提交者在调度等待期间收到的线程中断延迟至本批次完成后抛出。
    /// 若同时发生计算失败，AggregateException 依次包含等待中断和首个记录的计算异常。
    /// </summary>
    public long Sum(Snapshot snapshot, Func<Block, long> compute, int minRowsPerWorker = 65536) =>
        SumCore(snapshot, compute, null, null, 0, minRowsPerWorker);

    void IBlockExecutor.Execute(BlockWork work) => work.ExecuteOn(this);

    // 调用方保证前 count 个块号唯一，并在整个提交期间保持数组不变。
    internal long SumIndexed(Snapshot snapshot, int[] indices, int count,
        Func<int, Block, long> compute, int minRowsPerWorker)
    {
        ArgumentNullException.ThrowIfNull(indices);
        ArgumentNullException.ThrowIfNull(compute);
        return SumCore(snapshot, null, compute, indices, count, minRowsPerWorker);
    }

    private long SumCore(Snapshot snapshot, Func<Block, long>? compute, Func<int, Block, long>? indexed,
        int[]? selected, int count, int minRowsPerWorker)
    {
        Enter();
        ExceptionDispatchInfo? error;
        ThreadInterruptedException? interrupted = null;
        long total;
        try
        {
            ArgumentNullException.ThrowIfNull(snapshot);
            if (selected == null) ArgumentNullException.ThrowIfNull(compute);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(minRowsPerWorker);
            int rows = snapshot.Count;
            blockCount = snapshot.BlockCount;
            if (selected != null)
            {
                if ((uint)count > (uint)selected.Length) throw new ArgumentOutOfRangeException(nameof(count));
                blockCount = count;
                rows = BlockWork.CountRows(snapshot, selected, count);
            }
            partitions = Math.Min(Workers, Math.Min(blockCount, rows / minRowsPerWorker));

            current = snapshot;
            callback = compute;
            indices = selected;
            indexedCallback = indexed;
            if (partitions < 2) return SumRange(0, blockCount);
            EnsureStarted(partitions - 1);
            int dispatch = AllowCallerAssist ? Offered : Ready;
            for (int i = 0; i < partitions - 1; i++) Publish(slots[i], dispatch, Parked, ref interrupted);
            total = Compute(partitions - 1);
            int assisted = 0;
            if (dispatch == Offered)
            {
                // 先逐槽确定归属，再等待已领取的分区。只有提交者能把 Offered 撤回 Idle。
                for (int i = 0; i < partitions - 1; i++)
                {
                    Slot slot = slots[i];
                    if (Volatile.Read(ref slot.State) != Offered ||
                        Interlocked.CompareExchange(ref slot.State, Idle, Offered) != Offered) continue;
                    assisted++;
                    slot.Result = Compute(i);
                }
            }
            var mode = partitions > automaticBudget ? WorkerWaitMode.Park : completionMode;
            long ticks = completionSpinTicks;
            for (int i = 0; i < partitions - 1; i++)
            {
                Slot slot = slots[i];
                if (Volatile.Read(ref slot.State) > Idle)
                    WaitForChange(slot, Ready, Waiting, mode, ticks, ref interrupted);
                total = unchecked(total + slot.Result);
            }
            if (assisted != 0) Interlocked.Add(ref assistedPartitions, assisted);
            error = failure;
        }
        finally
        {
            current = null;
            callback = null;
            indices = null;
            indexedCallback = null;
            failure = null;
            Volatile.Write(ref state, Idle);
        }
        if (interrupted != null)
        {
            if (error != null) throw new AggregateException(interrupted, error.SourceException);
            ExceptionDispatchInfo.Throw(interrupted);
        }
        error?.Throw();
        return total;
    }

    private long Compute(int index)
    {
        try
        {
            int begin = (int)((long)index * blockCount / partitions);
            int end = (int)((long)(index + 1) * blockCount / partitions);
            return SumRange(begin, end);
        }
        catch (Exception error)
        {
            Interlocked.CompareExchange(ref failure, ExceptionDispatchInfo.Capture(error), null);
            return 0;
        }
    }

    private long SumRange(int begin, int end)
    {
        var snapshot = current!;
        long sum = 0;
        if (indices is { } selected)
        {
            var compute = indexedCallback!;
            for (int i = begin; i < end; i++)
            {
                int block = selected[i];
                sum = unchecked(sum + compute(block, snapshot.GetBlock(block)));
            }
        }
        else
        {
            var compute = callback!;
            for (int i = begin; i < end; i++) sum = unchecked(sum + compute(snapshot.GetBlock(i)));
        }
        return sum;
    }

    private void Work(int index)
    {
        Slot slot = slots[index];
        var mode = idleMode;
        long ticks = idleSpinTicks;
        bool assist = AllowCallerAssist;
        while (true)
        {
            // 后台线程的调度中断不终止线程。
            ThreadInterruptedException? ignored = null;
            WaitForChange(slot, Idle, Parked, mode, ticks, ref ignored);
            if (assist)
            {
                // 唤醒不代表领取。只有 CAS 成功后才能读批次字段，即使跨批再次看到 Offered，
                // 领取的也是此刻发布的新任务。Ready 保证提交者在本分区完成前不会复用这些字段。
                int observed = Interlocked.CompareExchange(ref slot.State, Ready, Offered);
                if (observed == Stop) return;
                if (observed != Offered) continue;
            }
            else if (Volatile.Read(ref slot.State) == Stop) return;
            slot.Result = Compute(index);
            // 发布 Idle 后提交者即可复用批次字段，须在此之前确定下一次空闲等待方式。
            mode = partitions > automaticBudget ? WorkerWaitMode.Park : idleMode;
            Publish(slot, Idle, Waiting, ref ignored);
        }
    }

    // 空闲时工作线程可将 Idle 改为 Parked；计算时提交者可将 Ready 改为 Waiting。
    // 在锁内登记等待，发布者先交换状态，只在对方确实登记过等待时才需要进入锁。
    private static void WaitForChange(Slot slot, int expected, int sleeping, WorkerWaitMode waitMode,
        long spinTicks, ref ThreadInterruptedException? interrupted)
    {
        if (waitMode == WorkerWaitMode.Timed && spinTicks > 0)
        {
            long start = Stopwatch.GetTimestamp();
            while (Volatile.Read(ref slot.State) == expected && Stopwatch.GetTimestamp() - start < spinTicks)
                Thread.SpinWait(16);
        }
        else if (waitMode == WorkerWaitMode.Adaptive)
        {
            SpinWait spin = default;
            while (!spin.NextSpinWillYield && Volatile.Read(ref slot.State) == expected) spin.SpinOnce();
        }
        if (Volatile.Read(ref slot.State) == expected) Synchronize(slot, expected, sleeping, ref interrupted);
    }

    private static void Publish(Slot slot, int next, int sleeping, ref ThreadInterruptedException? interrupted)
    {
        if (Interlocked.Exchange(ref slot.State, next) == sleeping)
            Synchronize(slot, next, sleeping, ref interrupted, pulse: true);
    }

    // 仅休眠路径进入监视器。中断可能发生在入锁或 Wait，重试时不能再次发布任务，
    // 也不能把仍处于 sleeping 的槽误判为已完成。
    private static void Synchronize(Slot slot, int expected, int sleeping,
        ref ThreadInterruptedException? interrupted, bool pulse = false)
    {
        while (true)
        {
            try
            {
                lock (slot)
                {
                    if (pulse) Monitor.PulseAll(slot);
                    else
                    {
                        Interlocked.CompareExchange(ref slot.State, sleeping, expected);
                        while (Volatile.Read(ref slot.State) == sleeping) Monitor.Wait(slot);
                    }
                }
                return;
            }
            catch (ThreadInterruptedException error)
            {
                interrupted ??= error;
            }
        }
    }

    /// <summary>空闲时唤醒并等待所有后台线程退出，期间的中断延迟至退出后抛出。可重复释放。</summary>
    public void Dispose()
    {
        int prior = Interlocked.CompareExchange(ref state, Disposed, Idle);
        if (prior == Running) throw new InvalidOperationException("准备或计算期间不能释放线程组。");
        if (prior == Idle) Shutdown(started);
    }

    private void Shutdown(int count)
    {
        ThreadInterruptedException? interrupted = null;
        for (int i = 0; i < count; i++) Publish(slots[i], Stop, Parked, ref interrupted);
        for (int i = 0; i < count; i++)
        {
            while (true)
            {
                try
                {
                    threads[i].Join();
                    break;
                }
                catch (ThreadInterruptedException error)
                {
                    interrupted ??= error;
                }
            }
        }
        if (interrupted != null) ExceptionDispatchInfo.Throw(interrupted);
    }
}
