using SparseJoin;

var world = World.CreateDense(256, blockSize: 64);
var amount = world.Import<int>("数量", [new(0, 10), new(1, 20), new(64, 30), new(192, 40)]);
var query = world.Select(amount).Build();
var before = query.Refresh();
world.Set(world.GetEntity(64), amount, 45);
var after = query.Refresh();

long Total(Block block)
{
    long sum = 0;
    foreach (int value in block.Read(amount)) sum += value;
    return sum;
}

using var parked = new SnapshotWorkers(4, WorkerWaitMode.Park);
IBlockExecutor[] executors = [new ParallelBlockExecutor(4), parked, new ReverseExecutor()];
foreach (var executor in executors)
{
    var incremental = new IncrementalSum(Total);
    var batch = new BlockSumBatch(Total, block => block.Count);
    var results = new long[2];

    void Verify(Snapshot snapshot, long expected, int changed)
    {
        long sum = incremental.Sum(snapshot, executor, minRowsPerWorker: 1);
        batch.Run(snapshot, results, executor, minRowsPerWorker: 1);
        if (sum != expected || results[0] != expected || results[1] != 4 ||
            incremental.LastRecomputedBlocks != changed)
            throw new InvalidOperationException($"{executor.GetType().Name} 归并结果或重算块数不符");
    }

    Verify(before, 100, before.BlockCount);
    Verify(before, 100, 0);
    Verify(after, 115, 1);
    Console.WriteLine($"{executor.GetType().Name} 验证通过，总数从 100 变为 115，仅重算一个块。");
}

// 工作索引对应本次提交的任务，增量提交时可能只包含快照中的少数块。
sealed class ReverseExecutor : IBlockExecutor
{
    public void Execute(BlockWork work)
    {
        Console.WriteLine($"逆序执行 {work.Count} 个任务，匹配 {work.RowCount} 行，每分区建议至少 {work.MinRowsPerWorker} 行。");
        for (int i = work.Count - 1; i >= 0; i--) work.Invoke(i);
    }
}
