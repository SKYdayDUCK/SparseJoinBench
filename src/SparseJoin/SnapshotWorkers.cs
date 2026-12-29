using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;

namespace SparseJoin;

/// <summary>
/// 供单一提交者重复使用的快照归并线程组。调用线程承担一个分区，其余线程在短暂自旋后休眠。
/// 使用完毕必须释放。并发或重入提交、计算期间释放均抛出 InvalidOperationException。
/// </summary>
public sealed class SnapshotWorkers : IDisposable
{
    private const int Idle = 0, Running = 1, Disposed = 2;
    private const int Parked = -1, Ready = 1, Waiting = 2, Stop = 3;
    private static readonly long SpinTicks = Stopwatch.Frequency / 2000;

    // 将各线程频繁改写的状态和结果分隔开。每个槽只有一个提交者和一个工作线程。
    [StructLayout(LayoutKind.Sequential, Size = 128)]
    private sealed class Slot
    {
        internal int State;
        internal long Result;
    }

    private readonly Slot[] slots;
    private readonly Thread[] threads;
    private int state;
    private Snapshot? current;
    private Func<Block, long>? callback;
    private int partitions;
    private ExceptionDispatchInfo? failure;

    /// <summary>最大并行分区数，包含调用线程。</summary>
    public int Workers => threads.Length + 1;

    /// <summary>创建线程组。并行分区上限为 1 至 256，值为 1 时不创建后台线程。</summary>
    public SnapshotWorkers(int workers)
    {
        if (workers is < 1 or > 256) throw new ArgumentOutOfRangeException(nameof(workers));
        slots = new Slot[workers - 1];
        threads = new Thread[slots.Length];
        int started = 0;
        try
        {
            for (; started < threads.Length; started++)
            {
                int index = started;
                slots[index] = new Slot();
                threads[index] = new Thread(() => Work(index)) { IsBackground = true };
                threads[index].UnsafeStart();
            }
        }
        catch
        {
            Shutdown(started);
            throw;
        }
    }

    /// <summary>
    /// 将连续块均分给各分区，每块计算一次（含空块），结果按 64 位回绕相加。
    /// 分区数受线程数、块数和总行数除以 minRowsPerWorker 的商限制，少于两份时串行。
    /// 回调须线程安全。回调异常在所有分区结束后重新抛出，线程组仍可使用。
    /// 提交者在调度等待期间收到的线程中断延迟至本批次完成后抛出。
    /// </summary>
    public long Sum(Snapshot snapshot, Func<Block, long> compute, int minRowsPerWorker = 65536)
    {
        int prior = Interlocked.CompareExchange(ref state, Running, Idle);
        ObjectDisposedException.ThrowIf(prior == Disposed, this);
        if (prior != Idle) throw new InvalidOperationException("线程组正在计算。");
        ExceptionDispatchInfo? error;
        ThreadInterruptedException? interrupted = null;
        long total;
        try
        {
            ArgumentNullException.ThrowIfNull(snapshot);
            ArgumentNullException.ThrowIfNull(compute);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(minRowsPerWorker);
            partitions = Math.Min(Workers, Math.Min(snapshot.BlockCount, snapshot.Count / minRowsPerWorker));
            if (partitions < 2) return snapshot.Sum(compute, ExecutionMode.Serial);

            current = snapshot;
            callback = compute;
            for (int i = 0; i < partitions - 1; i++) Publish(slots[i], Ready, Parked, ref interrupted);
            total = Compute(partitions - 1);
            for (int i = 0; i < partitions - 1; i++)
            {
                Slot slot = slots[i];
                if (Volatile.Read(ref slot.State) > Idle) WaitForChange(slot, Ready, Waiting, ref interrupted);
                total = unchecked(total + slot.Result);
            }
            error = failure;
        }
        finally
        {
            current = null;
            callback = null;
            failure = null;
            Volatile.Write(ref state, Idle);
        }
        if (interrupted != null) ExceptionDispatchInfo.Throw(interrupted);
        error?.Throw();
        return total;
    }

    private long Compute(int index)
    {
        try
        {
            var snapshot = current!;
            var compute = callback!;
            int begin = (int)((long)index * snapshot.BlockCount / partitions);
            int end = (int)((long)(index + 1) * snapshot.BlockCount / partitions);
            long sum = 0;
            for (int i = begin; i < end; i++) sum = unchecked(sum + compute(snapshot.GetBlock(i)));
            return sum;
        }
        catch (Exception error)
        {
            Interlocked.CompareExchange(ref failure, ExceptionDispatchInfo.Capture(error), null);
            return 0;
        }
    }

    private void Work(int index)
    {
        Slot slot = slots[index];
        while (true)
        {
            // 后台线程的调度中断不终止线程。Ready 和提交者已开始等待的 Waiting 都表示有任务。
            ThreadInterruptedException? ignored = null;
            WaitForChange(slot, Idle, Parked, ref ignored);
            if (Volatile.Read(ref slot.State) == Stop) return;
            slot.Result = Compute(index);
            Publish(slot, Idle, Waiting, ref ignored);
        }
    }

    // 空闲时工作线程可将 Idle 改为 Parked；计算时提交者可将 Ready 改为 Waiting。
    // 在锁内登记等待，发布者先交换状态，只在对方确实登记过等待时才需要进入锁。
    private static void WaitForChange(Slot slot, int expected, int sleeping, ref ThreadInterruptedException? interrupted)
    {
        long start = Stopwatch.GetTimestamp();
        while (Volatile.Read(ref slot.State) == expected)
        {
            if (Stopwatch.GetTimestamp() - start >= SpinTicks)
            {
                Synchronize(slot, expected, sleeping, ref interrupted);
                return;
            }
            Thread.SpinWait(16);
        }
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
        if (prior == Running) throw new InvalidOperationException("计算期间不能释放线程组。");
        if (prior == Idle) Shutdown(threads.Length);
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
