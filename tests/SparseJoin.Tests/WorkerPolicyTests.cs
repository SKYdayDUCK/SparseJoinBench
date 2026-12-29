using SparseJoin;

internal static class WorkerPolicyTests
{
    public static void Run()
    {
        Reject<ArgumentOutOfRangeException>(() => new SnapshotWorkers(2, (WorkerWaitMode)99));
        Reject<ArgumentOutOfRangeException>(() => new SnapshotWorkers(2, WorkerWaitMode.Timed, -1));
        Reject<ArgumentOutOfRangeException>(() => new SnapshotWorkers(2, WorkerWaitMode.Park, 1_000_001));
        var world = World.CreateDense(256, 64);
        var column = world.Register<int>("值");
        foreach (int id in new[] { 0, 64, 65, 192 }) world.Set(world.GetEntity(id), column, id);
        var snapshot = world.Select(column).Build().Refresh();
        foreach (var mode in Enum.GetValues<WorkerWaitMode>())
            Task.Run(() => CheckPolicy(snapshot, mode)).WaitAsync(TimeSpan.FromSeconds(15)).GetAwaiter().GetResult();
        using var zero = new SnapshotWorkers(2, WorkerWaitMode.Timed, 0);
        Check(zero.Sum(snapshot, block => block.Count, 1) == 4);
    }

    private static void CheckPolicy(Snapshot snapshot, WorkerWaitMode mode)
    {
        using var pool = new SnapshotWorkers(8, mode);
        Check(pool.StartedWorkers == 0);
        Check(pool.Sum(snapshot, b => b.Count) == 4 && pool.StartedWorkers == 0);
        Check(pool.Sum(snapshot, b => b.Count, 2) == 4 && pool.StartedWorkers == 1);
        var first = snapshot.GetBlock(0);
        Reject<ArithmeticException>(() => pool.Sum(snapshot, b =>
        {
            if (b != first) return b.Count;
            Reject<InvalidOperationException>(() => pool.Sum(snapshot, _ => 0));
            Reject<InvalidOperationException>(pool.Dispose);
            throw new ArithmeticException();
        }, 1));
        Check(pool.StartedWorkers == 3);
        InterruptWait(pool, snapshot, first);

        // 在串行、部分唤醒和全部唤醒之间连续切换，空块也要执行一次回调。
        for (int round = 0; round < 192; round++)
        {
            int minimum = 1 << (round % 3);
            long sum = pool.Sum(snapshot, b => b.Count + round + 1L, minimum);
            Check(sum == 4 + 4L * (round + 1) && pool.StartedWorkers == 3);
        }
        pool.Dispose();
        Reject<ObjectDisposedException>(() => pool.Sum(snapshot, _ => 0));
    }

    private static void InterruptWait(SnapshotWorkers pool, Snapshot snapshot, Block first)
    {
        using var release = new ManualResetEventSlim();
        int completed = 0;
        var submitter = Thread.CurrentThread;
        // 让提交者在自己的最后一块挂起中断，直到监视器实际收到中断才放行首块。
        void OnThrow(object? sender, System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs e)
        {
            if (e.Exception is ThreadInterruptedException && Thread.CurrentThread == submitter)
                release.Set();
        }
        AppDomain.CurrentDomain.FirstChanceException += OnThrow;
        try
        {
            Reject<ThreadInterruptedException>(() => pool.Sum(snapshot, b =>
            {
                if (b == first) Check(release.Wait(TimeSpan.FromSeconds(5)));
                if (Thread.CurrentThread == submitter) submitter.Interrupt();
                Interlocked.Increment(ref completed);
                return b.Count;
            }, 1));
            Check(Volatile.Read(ref completed) == snapshot.BlockCount);
        }
        finally
        {
            AppDomain.CurrentDomain.FirstChanceException -= OnThrow;
        }
    }

    private static void Check(bool condition)
    {
        if (!condition) throw new InvalidOperationException("线程组策略检查失败");
    }

    private static void Reject<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"应抛出 {typeof(T).Name}");
    }
}
