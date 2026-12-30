using SparseJoin;

internal static class WorkerPolicyTests
{
    public static void Run()
    {
        Check(Reject<ArgumentOutOfRangeException>(() => new SnapshotWorkers(2, (WorkerWaitMode)99)).ParamName == "waitMode");
        Check(Reject<ArgumentOutOfRangeException>(() => new SnapshotWorkers(2, WorkerWaitMode.Timed, -1)).ParamName == "spinMicroseconds");
        Reject<ArgumentOutOfRangeException>(() => new SnapshotWorkers(2, WorkerWaitMode.Park, 1_000_001));
        Reject<ArgumentOutOfRangeException>(() => new SnapshotWorkers(2, (WorkerWaitMode)99, 0, WorkerWaitMode.Park, 0));
        Reject<ArgumentOutOfRangeException>(() => new SnapshotWorkers(2, WorkerWaitMode.Adaptive, -1, WorkerWaitMode.Timed, 50));
        Reject<ArgumentOutOfRangeException>(() => new SnapshotWorkers(2, WorkerWaitMode.Park, 0, (WorkerWaitMode)99, 0));
        Reject<ArgumentOutOfRangeException>(() => new SnapshotWorkers(2, WorkerWaitMode.Timed, 50, WorkerWaitMode.Park, 1_000_001));
        var world = World.CreateDense(256, 64);
        var column = world.Register<int>("值");
        foreach (int id in new[] { 0, 64, 65, 192 }) world.Set(world.GetEntity(id), column, id);
        var query = world.Select(column).Build();
        var snapshot = query.Refresh();
        world.Set(world.GetEntity(0), column, 7);
        world.Set(world.GetEntity(192), column, -5);
        var changed = query.Refresh();
        CheckHost(snapshot);
        Task.Factory.StartNew(() =>
        {
            Check(!Thread.CurrentThread.IsThreadPoolThread);
            using var pool = new SnapshotWorkers(4, WorkerWaitMode.Park);
            InterruptWait(pool, snapshot, snapshot.GetBlock(0), new ArithmeticException());
            Check(pool.Sum(snapshot, b => b.Count, 1) == snapshot.Count);
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)
            .WaitAsync(TimeSpan.FromSeconds(15)).GetAwaiter().GetResult();
        foreach (bool assist in new[] { false, true })
            Task.Run(() => CheckPrepare(snapshot, assist)).WaitAsync(TimeSpan.FromSeconds(15)).GetAwaiter().GetResult();
        void Verify(SnapshotWorkers pool)
        {
            Task.Run(() => CheckPolicy(snapshot, pool)).WaitAsync(TimeSpan.FromSeconds(15)).GetAwaiter().GetResult();
        }
        foreach (var mode in Enum.GetValues<WorkerWaitMode>())
        {
            Verify(new SnapshotWorkers(8, mode));
            Task.Run(() => CheckAssist(snapshot, changed, column, mode))
                .WaitAsync(TimeSpan.FromSeconds(15)).GetAwaiter().GetResult();
        }
        Verify(new SnapshotWorkers(8, WorkerWaitMode.Park, 0, WorkerWaitMode.Timed, 50));
        Verify(new SnapshotWorkers(8, WorkerWaitMode.Timed, 75, WorkerWaitMode.Adaptive, 0));
        Verify(new SnapshotWorkers(8, WorkerWaitMode.Adaptive, 0, WorkerWaitMode.Park, 0));
        using var zero = new SnapshotWorkers(2, WorkerWaitMode.Timed, 0);
        Check(zero.Sum(snapshot, block => block.Count, 1) == 4);
    }

    private static void CheckHost(Snapshot snapshot)
    {
        Reject<ArgumentOutOfRangeException>(() => SnapshotWorkers.ForHost(0));
        Reject<ArgumentOutOfRangeException>(() => SnapshotWorkers.ForHost(257));
        Reject<ArgumentOutOfRangeException>(() => SnapshotWorkers.ForHost(reservedProcessors: -1));
        Reject<ArgumentOutOfRangeException>(() => SnapshotWorkers.ForHost(waitMode: (WorkerWaitMode)99));
        Reject<ArgumentOutOfRangeException>(() => SnapshotWorkers.ForHost(spinMicroseconds: -1));
        using var host = SnapshotWorkers.ForHost();
        using var reserved = SnapshotWorkers.ForHost(reservedProcessors: int.MaxValue);
        using var single = SnapshotWorkers.ForHost(1, 0);
        Check(host.Workers == Math.Clamp(Environment.ProcessorCount - 1, 1, 16));
        Check(reserved.Workers == 1 && single.Workers == 1);
        Check(host.Sum(snapshot, b => b.Count, 1) == 4);
        Check(reserved.Sum(snapshot, b => b.Count, 1) == 4 && reserved.StartedWorkers == 0);
    }

    private static void CheckPrepare(Snapshot snapshot, bool assist)
    {
        using (var unused = new SnapshotWorkers(2, WorkerWaitMode.Park) { AllowCallerAssist = assist })
        {
            unused.Prepare(2);
            Check(unused.StartedWorkers == 1 && unused.AssistedPartitions == 0);
        }

        using var pool = new SnapshotWorkers(5, WorkerWaitMode.Park) { AllowCallerAssist = assist };
        Reject<ArgumentOutOfRangeException>(() => pool.Prepare(0));
        Reject<ArgumentOutOfRangeException>(() => pool.Prepare(6));
        pool.Prepare(1);
        Check(pool.StartedWorkers == 0);
        pool.Prepare(2);
        Check(pool.StartedWorkers == 1);

        // 加载线程退出后，实际提交者仍可使用已启动的线程。
        Exception? failure = null;
        var loader = new Thread(() =>
        {
            try { pool.Prepare(4); }
            catch (Exception error) { failure = error; }
        }) { IsBackground = true };
        loader.Start();
        Check(loader.Join(TimeSpan.FromSeconds(5)));
        if (failure != null) throw failure;
        Check(pool.StartedWorkers == 3);
        pool.Prepare(4);
        pool.Prepare(1);
        Check(pool.StartedWorkers == 3 && pool.AssistedPartitions == 0);

        int calls = 0;
        var caller = Thread.CurrentThread;
        Check(pool.Sum(snapshot, block =>
        {
            Check(Thread.CurrentThread == caller);
            calls++;
            return block.Count;
        }) == snapshot.Count);
        Check(calls == snapshot.BlockCount && pool.AssistedPartitions == 0);

        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var active = Task.Run(() => pool.Sum(snapshot, block =>
        {
            if (block == snapshot.GetBlock(snapshot.BlockCount - 1))
            {
                Reject<InvalidOperationException>(() => pool.Prepare(1));
                entered.Set();
                Check(release.Wait(TimeSpan.FromSeconds(5)));
            }
            Interlocked.Increment(ref calls);
            return block.Count;
        }, 1));
        try
        {
            Check(entered.Wait(TimeSpan.FromSeconds(5)));
            Reject<InvalidOperationException>(() => pool.Prepare(5));
        }
        finally { release.Set(); }
        Check(active.GetAwaiter().GetResult() == snapshot.Count && pool.StartedWorkers == 3);
        long assisted = pool.AssistedPartitions;
        pool.Prepare(5);
        Check(pool.StartedWorkers == 4 && pool.AssistedPartitions == assisted);
        Check(calls == 2 * snapshot.BlockCount);
        pool.Dispose();
        Reject<ObjectDisposedException>(() => pool.Prepare(1));
    }

    private static void CheckPolicy(Snapshot snapshot, SnapshotWorkers workers)
    {
        using var pool = workers;
        Check(!pool.AllowCallerAssist);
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
        Check(pool.AssistedPartitions == 0);
        pool.Dispose();
        Reject<ObjectDisposedException>(() => pool.Sum(snapshot, _ => 0));
    }

    private static void CheckAssist(Snapshot before, Snapshot after, Column<int> column, WorkerWaitMode mode)
    {
        using var pool = new SnapshotWorkers(4, mode) { AllowCallerAssist = true };
        Check(pool.AssistedPartitions == 0);
        var caller = Thread.CurrentThread;
        var visits = new int[4];
        var owners = new Thread?[4];
        Snapshot current = before;
        int firstOnCaller = -1;
        long Compute(Block block)
        {
            int index = 0;
            while (index < current.BlockCount && current.GetBlock(index) != block) index++;
            Check(index < current.BlockCount);
            Interlocked.Increment(ref visits[index]);
            owners[index] = Thread.CurrentThread;
            if (Thread.CurrentThread == caller && firstOnCaller < 0) firstOnCaller = index;
            long total = 1;
            foreach (int value in block.Read(column)) total += value;
            return total;
        }

        var incremental = new IncrementalSum(Compute);
        var seenWorkers = new HashSet<Thread>();
        long assisted = 0;
        void Verify(Snapshot snapshot, int minimum, int partitions, bool indexed, int[] blocks)
        {
            current = snapshot;
            Array.Clear(visits);
            Array.Clear(owners);
            firstOnCaller = -1;
            long sum = indexed ? incremental.Sum(snapshot, pool, minimum) : pool.Sum(snapshot, Compute, minimum);
            Check(sum == (snapshot == before ? 325 : 135));
            for (int i = 0; i < visits.Length; i++) Check(visits[i] == (blocks.Contains(i) ? 1 : 0));

            // 这些批次均可等分。提交者先做末区间，其余由它完整执行的区间才算接手。
            int size = blocks.Length / partitions;
            Check(firstOnCaller == blocks[^size]);
            for (int start = 0; start < blocks.Length; start += size)
            {
                var owner = owners[blocks[start]];
                if (owner != null && owner != caller) seenWorkers.Add(owner);
                for (int j = 1; j < size; j++) Check(owners[blocks[start + j]] == owner);
                if (start + size < blocks.Length && owner == caller) assisted++;
            }
            Check(pool.AssistedPartitions == assisted);
        }

        int[] all = [0, 1, 2, 3];
        int[] modified = [0, 3];
        Verify(before, 1, 4, true, all);
        for (int round = 0; round < 48; round++)
        {
            var snapshot = round % 2 == 0 ? after : before;
            int minimum = 1 << (round % 3);
            Verify(snapshot, minimum, 4 / minimum, false, all);
            Verify(snapshot, 1, 2, true, modified);
            if (round == 23)
            {
                // 仅等待实际执行过回调的后台线程，全部被接手也是合法调度。
                Check(SpinWait.SpinUntil(() => seenWorkers.All(worker =>
                    worker.ThreadState.HasFlag(ThreadState.WaitSleepJoin)), TimeSpan.FromSeconds(5)));
            }
        }

        Reject<ArithmeticException>(() => pool.Sum(before, block =>
        {
            if (block != before.GetBlock(0)) return block.Count;
            Reject<InvalidOperationException>(() => pool.Sum(after, b => b.Count));
            Reject<InvalidOperationException>(pool.Dispose);
            throw new ArithmeticException();
        }, 1));
        InterruptWait(pool, before, before.GetBlock(0));
        assisted = pool.AssistedPartitions;
        Verify(after, 1, 4, false, all);
        Verify(after, 1, 2, true, modified);
        pool.Dispose();
        Check(pool.AssistedPartitions == assisted && seenWorkers.All(worker => !worker.IsAlive));
        Reject<ObjectDisposedException>(() => pool.Sum(before, Compute, 1));
    }

    private static void InterruptWait(SnapshotWorkers pool, Snapshot snapshot, Block first, Exception? failure = null)
    {
        using var claimed = new ManualResetEventSlim();
        ThreadInterruptedException? interrupted = null;
        int returned = 0;
        var blocks = Enumerable.Range(0, snapshot.BlockCount).Select(snapshot.GetBlock).ToArray();
        var completed = new int[blocks.Length];
        var submitter = Thread.CurrentThread;
        // 首次异常只证明中断已送达，尚不能证明提交者继续等待收尾。
        void OnThrow(object? sender, System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs e)
        {
            if (e.Exception is ThreadInterruptedException error && Thread.CurrentThread == submitter)
                Interlocked.CompareExchange(ref interrupted, error, null);
        }
        AppDomain.CurrentDomain.FirstChanceException += OnThrow;
        try
        {
            long Compute(Block b)
            {
                if (b == first)
                {
                    Check(Thread.CurrentThread != submitter);
                    claimed.Set();
                    Check(SpinWait.SpinUntil(() => Volatile.Read(ref returned) != 0 ||
                        (Volatile.Read(ref interrupted) != null && submitter.ThreadState.HasFlag(ThreadState.WaitSleepJoin)),
                        TimeSpan.FromSeconds(5)));
                    Check(Volatile.Read(ref returned) == 0);
                    Reject<InvalidOperationException>(() => pool.Sum(snapshot, _ => 0));
                    Check(Volatile.Read(ref returned) == 0);
                }
                else if (b == blocks[^1])
                {
                    // 首块已被后台领取，提交者可以接手其余分区，但只在固定末块中断一次。
                    Check(Thread.CurrentThread == submitter && claimed.Wait(TimeSpan.FromSeconds(5)));
                    submitter.Interrupt();
                }
                Interlocked.Increment(ref completed[Array.IndexOf(blocks, b)]);
                if (b == first && failure != null) throw failure;
                return b.Count;
            }
            void Submit()
            {
                try { pool.Sum(snapshot, Compute, 1); }
                finally { Volatile.Write(ref returned, 1); }
            }
            if (failure == null) Reject<ThreadInterruptedException>(Submit);
            else
            {
                var errors = Reject<AggregateException>(Submit).InnerExceptions;
                Check(errors.Count == 2 && ReferenceEquals(errors[0], interrupted) && ReferenceEquals(errors[1], failure));
            }
            Check(completed.All(count => count == 1));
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

    private static T Reject<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T error) { return error; }
        throw new InvalidOperationException($"应抛出 {typeof(T).Name}");
    }
}
