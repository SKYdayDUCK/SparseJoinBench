using System.Runtime.CompilerServices;
using SparseJoin;

internal static class BlockSumBatchTests
{
    internal static void Run()
    {
        Reject<ArgumentNullException>(() => new BlockSumBatch(null!));
        Reject<ArgumentException>(() => new BlockSumBatch());
        Reject<ArgumentException>(() => new BlockSumBatch(_ => 1, null!));
        Reject<ArgumentOutOfRangeException>(() => new ParallelBlockExecutor(0));
        foreach (var mode in new[] { WorkerWaitMode.Park, WorkerWaitMode.Timed })
        {
            using var workers = new SnapshotWorkers(3, mode);
            ((IBlockExecutor)workers).Execute(default);
            Check(workers.StartedWorkers == 0);
            Compare(workers);
            Failure(workers);
        }
        foreach (IBlockExecutor executor in new IBlockExecutor[] { new ParallelBlockExecutor(1), new ReverseExecutor() })
        {
            Compare(executor);
            Failure(executor);
            Incremental(executor);
        }
        Dedicated(() =>
        {
            var executor = new ParallelBlockExecutor(3);
            Compare(executor);
            Failure(executor);
            Incremental(executor);
        });
        PoolSubmission();
        Dedicated(WaitNotification);
        Conflicts();
        Interrupts();
    }

    private static void Dedicated(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception error) { failure = error; }
        }) { IsBackground = true };
        thread.Start();
        Check(thread.Join(TimeSpan.FromSeconds(5)));
        if (failure != null) throw new InvalidOperationException("独立线程验证失败。", failure);
    }

    private static void PoolSubmission()
    {
        static void Submit()
        {
            var caller = Thread.CurrentThread;
            Check(caller.IsThreadPoolThread);
            var snapshot = Sample(257);
            var batch = new BlockSumBatch(block =>
            {
                Check(Thread.CurrentThread == caller);
                return block.Count;
            });
            long[] results = [0];
            batch.Run(snapshot, results, new ParallelBlockExecutor(3), 1);
            Check(results[0] == snapshot.Count);
        }

        if (Thread.CurrentThread.IsThreadPoolThread) Submit();
        else Task.Run(Submit).WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
    }

    private sealed class RejectWaitContext : SynchronizationContext
    {
        internal RejectWaitContext() => SetWaitNotificationRequired();

        public override int Wait(IntPtr[] waitHandles, bool waitAll, int millisecondsTimeout) =>
            throw new NotSupportedException("禁止在此上下文同步等待。");
    }

    private static void WaitNotification()
    {
        var caller = Thread.CurrentThread;
        Check(!caller.IsThreadPoolThread);
        var snapshot = Sample(257);
        var executor = new ParallelBlockExecutor(3);
        bool fail = true;
        var batch = new BlockSumBatch(block =>
        {
            Check(Thread.CurrentThread == caller);
            if (fail && block == snapshot.GetBlock(1)) throw new ArithmeticException();
            return block.Count;
        });
        long[] results = [123];
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new RejectWaitContext());
        try
        {
            Reject<ArithmeticException>(() => batch.Run(snapshot, results, executor, 1));
            Check(results[0] == 123);
            fail = false;
            batch.Run(snapshot, results, executor, 1);
            Check(results[0] == snapshot.Count);
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
    }

    private static void Interrupts()
    {
        var executor = new ParallelBlockExecutor(2);
        executor.Execute(default);
        var snapshot = Sample(257);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var timeout = TimeSpan.FromSeconds(5);
        bool interruptCallback = false;
        var batch = new BlockSumBatch(block =>
        {
            if (block.Count > 0 && block.Ids[0] == 0)
            {
                Check(Thread.CurrentThread.IsThreadPoolThread);
                if (interruptCallback) throw new ThreadInterruptedException("回调中断");
                entered.Set();
                if (!release.Wait(timeout)) throw new TimeoutException();
            }
            return block.Count;
        });
        long[] results = [123];
        Exception? failure = null;
        var submitter = new Thread(() =>
        {
            try { batch.Run(snapshot, results, executor, 1); }
            catch (Exception error) { failure = error; }
        }) { IsBackground = true };
        submitter.Start();
        try
        {
            Check(entered.Wait(timeout));
            Check(SpinWait.SpinUntil(() => (submitter.ThreadState & ThreadState.WaitSleepJoin) != 0, timeout));
            submitter.Interrupt();
            Check(!submitter.Join(100));
            Reject<InvalidOperationException>(() => batch.Run(snapshot, results, executor, 1));
        }
        finally
        {
            release.Set();
            Check(submitter.Join(timeout));
        }
        Check(failure is ThreadInterruptedException && results[0] == 123);

        // 回调主动抛出的中断不能被当作提交者等待中断而反复重试。
        interruptCallback = true;
        Dedicated(() => Reject<ThreadInterruptedException>(() => batch.Run(snapshot, results, executor, 1)));
        Check(results[0] == 123);
        interruptCallback = false;
        Dedicated(() => batch.Run(snapshot, results, executor, 1));
        Check(results[0] == snapshot.Count);
    }

    private sealed class ReverseExecutor : IBlockExecutor
    {
        internal (int Count, int Rows, int Minimum) Last;

        public void Execute(BlockWork work)
        {
            Last = (work.Count, work.RowCount, work.MinRowsPerWorker);
            Reject<ArgumentOutOfRangeException>(() => work.Invoke(-1));
            Reject<ArgumentOutOfRangeException>(() => work.Invoke(work.Count));
            for (int i = work.Count - 1; i >= 0; i--) work.Invoke(i);
        }
    }

    private static void Incremental(IBlockExecutor executor)
    {
        var world = World.CreateDense(257, 64);
        var a = world.Register<int>("a");
        foreach (int id in new[] { 0, 64, 192, 256 }) world.Set(world.GetEntity(id), a, id);
        var query = world.Select(a).Build(new() { Refresh = RefreshMode.Incremental });
        bool fail = false;
        var sum = new IncrementalSum(block =>
        {
            if (block.Count == 0) return -1;
            if (fail && block.Ids[0] == 256) throw new ArithmeticException();
            return block.Read(a)[0];
        });
        var old = query.Refresh();
        Check(sum.Sum(old, executor, 1) == 511);
        if (executor is ReverseExecutor full) Check(full.Last == (5, 4, 1));
        world.Remove(world.GetEntity(64), a);
        world.Set(world.GetEntity(256), a, 8);
        var next = query.Refresh();
        fail = true;
        Reject<ArithmeticException>(() => sum.Sum(next, executor, 1));
        Check(sum.Sum(old, executor) == 511);
        fail = false;
        Check(sum.Sum(next, executor, 7) == 198 && sum.LastRecomputedBlocks == 2);
        if (executor is ReverseExecutor sparse) Check(sparse.Last == (2, 1, 7));
    }

    private static Snapshot Sample(int size)
    {
        var world = new World(size, 64);
        var column = world.Register<int>("a");
        for (int id = 0; id < size; id += 128) world.Set(world.Create(id), column, id);
        return world.Select(column).Build().Refresh();
    }

    private static void Compare(IBlockExecutor workers)
    {
        Func<Block, long>[] functions =
        [
            block => block.Count == 0 ? -7 : block.Ids[0] + 1L,
            _ => long.MaxValue,
            block => block.Count
        ];
        var batch = new BlockSumBatch(functions);
        var expected = (Func<Block, long>[])functions.Clone();
        functions[0] = _ => throw new Exception("构造器未复制函数数组。");
        Span<long> results = stackalloc long[4];
        results[3] = 99;
        foreach (var snapshot in new[] { Sample(1), Sample(257), Sample(129), Sample(65) })
        {
            batch.Run(snapshot, results, workers, 1);
            for (int i = 0; i < expected.Length; i++)
            {
                long single = workers is SnapshotWorkers pool
                    ? pool.Sum(snapshot, expected[i], 1)
                    : snapshot.Sum(expected[i], ExecutionMode.Serial);
                Check(results[i] == single);
            }
            Check(results[3] == 99);
        }
    }

    private static void Failure(IBlockExecutor workers)
    {
        var snapshot = Sample(257);
        bool fail = true;
        int calls = 0;
        var batch = new BlockSumBatch(
            block => { Interlocked.Increment(ref calls); return block.Count; },
            block => fail && block.Count != 0 && block.Ids[0] == 0 ? throw new ArithmeticException() : 1);
        long[] results = [17, 23];
        Reject<ArgumentException>(() => batch.Run(snapshot, results.AsSpan(0, 1), workers));
        Reject<ArgumentOutOfRangeException>(() => batch.Run(snapshot, results, workers, 0));
        Check(calls == 0);
        Reject<ArithmeticException>(() => batch.Run(snapshot, results, workers, 1));
        Check(results[0] == 17 && results[1] == 23);
        fail = false;
        calls = 0;
        batch.Run(snapshot, results, workers, 1);
        Check(results[0] == snapshot.Count && results[1] == snapshot.BlockCount);
        batch.Run(snapshot, results, workers, 1);
        Check(calls == 2 * snapshot.BlockCount && results[0] == snapshot.Count);
    }

    private static void Conflicts()
    {
        using var workers = new SnapshotWorkers(1);
        using var other = new SnapshotWorkers(1);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var snapshot = Sample(1);
        long[] results = [0], untouched = [42];
        BlockSumBatch batch = null!;
        batch = new BlockSumBatch(block =>
        {
            Reject<InvalidOperationException>(() => batch.Run(snapshot, untouched, other));
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
            return block.Count;
        });
        var task = Task.Run(() => batch.Run(snapshot, results, workers));
        try
        {
            Check(entered.Wait(TimeSpan.FromSeconds(5)));
            Reject<InvalidOperationException>(() => batch.Run(snapshot, untouched, other));
        }
        finally { release.Set(); }
        task.GetAwaiter().GetResult();
        Check(results[0] == 1 && untouched[0] == 42);
    }

    private static void Check(bool ok, [CallerLineNumber] int line = 0)
    {
        if (!ok) throw new InvalidOperationException($"批量求和第 {line} 行校验失败。");
    }

    private static void Reject<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"预期异常 {typeof(T).Name}");
    }
}
