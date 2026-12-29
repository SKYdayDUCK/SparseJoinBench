global using Entry = SparseJoin.ComponentEntry<int>;
using SparseJoin;
using System.Diagnostics;
using System.Globalization;
using static System.Diagnostics.Stopwatch;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args.Length != 3 || args[2] is not ("all" or "wait" or "hybrid" or "spin" or "backends" or "widths" or "split"))
    throw new ArgumentException("ExecutionPolicy <input> <run> <all|wait|hybrid|spin|backends|widths|split>");
const int Width = 65536;
int run = int.Parse(args[1]);
foreach (string scenario in run % 2 == 1 ? new[] { "random", "sparse" } : new[] { "sparse", "random" })
{
    if (scenario == "sparse" && args[2] is not ("all" or "wait" or "split")) continue;
    var (size, x, y, z) = ScaleBench.Read(Path.Combine(args[0], scenario + ".bin"));
    var reference = File.ReadLines(Path.Combine(args[0], "reference.csv"))
        .Single(line => line.StartsWith(scenario + ",")).Split(',');
    int hits = int.Parse(reference[5]);
    long checksum = long.Parse(reference[6]);
    if (args[2] is "all" or "wait" or "spin" or "split") MeasureWait(scenario, size, x, y, z, hits, checksum);
    if (scenario == "random" && args[2] is ("all" or "hybrid" or "backends" or "widths"))
        MeasureHybrid(size, x, y, z, hits, checksum);
}

void MeasureWait(string scenario, int size, Entry[] x, Entry[] y, Entry[] z, int hits, long checksum)
{
    var world = World.CreateDense(size, Width);
    var a = world.Import<int>("X", x);
    var b = world.Import<int>("Y", y);
    var c = world.Import<int>("Z", z);
    var snapshot = world.Select(a, b, c).Build().Refresh();
    if (snapshot.Count != hits) throw new InvalidDataException("命中数不符");
    Func<Block, long> compute = block => Int32Wide.Checksum(block, a, b, c);
    string[] modes = args[2] switch
    {
        "spin" => ["park", "timed50", "timed500", "timed100", "adaptive", "timed350", "timed750", "timed200"],
        "split" => ["park", "park_timed500", "timed500_park", "adaptive", "adaptive_timed500",
                    "timed500_adaptive", "timed500", "timed100_timed500"],
        _ => ["serial", "timed20", "park", "timed100", "adaptive", "timed500"]
    };
    using var process = Process.GetCurrentProcess();
    var results = new long[8];
    var samples = new (long Gap, long First, long Batch)[8];
    for (int pass = 0; pass < 2; pass++)
    for (int order = 0; order < modes.Length; order++)
    {
        int index = pass == 0 ? order : modes.Length - 1 - order;
        string mode = modes[(index + run - 1) % modes.Length];
        using var pool = mode switch
        {
            "serial" => null,
            "park" => new SnapshotWorkers(16, WorkerWaitMode.Park),
            "adaptive" => new SnapshotWorkers(16, WorkerWaitMode.Adaptive),
            "park_timed500" => new SnapshotWorkers(16, WorkerWaitMode.Park, 0, WorkerWaitMode.Timed, 500),
            "adaptive_timed500" => new SnapshotWorkers(16, WorkerWaitMode.Adaptive, 0, WorkerWaitMode.Timed, 500),
            "timed500_park" => new SnapshotWorkers(16, WorkerWaitMode.Timed, 500, WorkerWaitMode.Park, 0),
            "timed500_adaptive" => new SnapshotWorkers(16, WorkerWaitMode.Timed, 500, WorkerWaitMode.Adaptive, 0),
            "timed100_timed500" => new SnapshotWorkers(16, WorkerWaitMode.Timed, 100, WorkerWaitMode.Timed, 500),
            _ => new SnapshotWorkers(16, WorkerWaitMode.Timed, int.Parse(mode.AsSpan(5)))
        };
        long Sum() => pool == null ? snapshot.Sum(compute, ExecutionMode.Serial)
            : pool.Sum(snapshot, compute, 8192);

        TimeSpan cpu = default;
        long previous = GetTimestamp();
        for (int round = -2; round < samples.Length; round++)
        {
            if (round == 0)
            {
                Thread.Sleep(2);
                cpu = process.TotalProcessorTime;
            }
            Thread.Sleep(16);
            long start = GetTimestamp();
            long first = Sum();
            long middle = GetTimestamp();
            for (int i = 0; i < results.Length; i++) results[i] = Sum();
            long end = GetTimestamp();
            if (first != checksum || results.Any(value => value != checksum))
                throw new InvalidDataException($"{scenario}/{mode}/{round} 校验失败");
            if (round >= 0) samples[round] = (start - previous, middle - start, end - middle);
            previous = end;
        }
        Thread.Sleep(2);
        double cpuMs = (process.TotalProcessorTime - cpu).TotalMilliseconds;
        for (int i = 0; i < samples.Length; i++)
        {
            var row = samples[i];
            Console.WriteLine($"wait,{run},{scenario},{pass},{order},{mode},{i},{row.Gap},{row.First},{row.Batch},{results.Length},{Frequency},{cpuMs:R},{hits},{results[0]}");
        }
    }
}

void MeasureHybrid(int size, Entry[] x, Entry[] y, Entry[] z, int hits, long checksum)
{
    const int Blocks = 32;
    bool widths = args[2] == "widths";
    int[] physicalWidths = [1024, 4096, 16384, 65536];
    var fineRows = widths ? new int[size / 1024] : null;
    int[] cycle = [0, 1, 2, 4, 8, 16, 32, 0, 1, 32, 1, 0];
    var targets = new (Entry X, int Y)[Blocks];
    var rows = new int[Blocks];
    var ys = new int?[size];
    var zs = new int?[size];
    foreach (var item in y) ys[item.Id] = item.Value;
    foreach (var item in z) zs[item.Id] = item.Value;
    long initial = 0;
    foreach (var item in x)
    {
        int id = item.Id;
        if (ys[id] is not int vy || zs[id] is not int vz) continue;
        int block = id / Width;
        if (widths) fineRows![id / 1024]++;
        if (rows[block]++ == 0) targets[block] = (item, vy);
        initial = unchecked(initial + (long)item.Value * vy + vz + id + 1);
    }
    if (rows.Contains(0) || rows.Sum() != hits || initial != checksum)
        throw new InvalidDataException("随机输入与参考值或非空块假设不符");

    (string Name, int Budget)[] modes = args[2] == "backends"
        ? [("full", 8192), ("serial", 65536), ("parallel", 65536),
           ("park", 65536), ("timed", 65536), ("adaptive", 65536)]
        : [("full", 8192), ("serial", 0), ("delta65", 65536), ("delta131", 131072)];
    if (widths) modes = physicalWidths.Select(width => ($"width{width}", 65536)).ToArray();
    for (int order = 0; order < modes.Length; order++)
    {
        int index = (order + run - 1) % modes.Length;
        var (mode, budget) = modes[index];
        int physicalWidth = widths ? physicalWidths[index] : Width;
        int physicalBlocks = size / physicalWidth;
        var world = World.CreateDense(size, physicalWidth);
        var a = world.Import<int>("X", x);
        var b = world.Import<int>("Y", y);
        var c = world.Import<int>("Z", z);
        var query = world.Select(a, b, c).Build();
        var entities = targets.Select(t => world.GetEntity(t.X.Id)).ToArray();
        Func<Block, long> compute = block => Int32Wide.Checksum(block, a, b, c);
        using var pool = (widths ? "adaptive" : mode) switch
        {
            "serial" or "parallel" => null,
            "park" => new SnapshotWorkers(16, WorkerWaitMode.Park),
            "timed" => new SnapshotWorkers(16, WorkerWaitMode.Timed),
            "adaptive" => new SnapshotWorkers(16, WorkerWaitMode.Adaptive),
            _ => new SnapshotWorkers(16)
        };
        IBlockExecutor? executor = mode == "parallel" ? new ParallelBlockExecutor(16) : pool;
        var delta = mode == "full" ? null : new IncrementalSum(compute);
        var lastStep = new int[Blocks];
        Snapshot? previous = null;
        long expected = initial;
        // 第 0 步独立记录初填，接着预热一轮，再测连续两轮。
        for (int step = 0; step <= cycle.Length * 3; step++)
        {
            int frame = step - cycle.Length - 1;
            int changed = step == 0 ? Blocks : cycle[(step - 1) % cycle.Length];
            int first = step * 7 % Blocks;
            Thread.Sleep(16);
            long start = GetTimestamp();
            if (step > 0)
                for (int j = 0; j < changed; j++)
                {
                    int i = (first + j) % Blocks;
                    world.Set(entities[i], a, targets[i].X.Value + step);
                }
            long written = GetTimestamp();
            long before = widths ? GC.GetAllocatedBytesForCurrentThread() : 0;
            var snapshot = query.Refresh();
            long allocated = widths ? GC.GetAllocatedBytesForCurrentThread() - before : 0;
            long refreshed = GetTimestamp();
            long result = delta == null ? pool!.Sum(snapshot, compute, budget)
                : budget == 0 ? delta.Sum(snapshot) : delta.Sum(snapshot, executor, budget);
            long end = GetTimestamp();

            int changedRows = step == 0 ? hits : 0;
            for (int j = 0; step > 0 && j < changed; j++)
            {
                int i = (first + j) % Blocks;
                // 每个逻辑大区只写一个目标，物理块随宽度变化，目标 ID 保持不变。
                int block = targets[i].X.Id / physicalWidth;
                if (widths && ReferenceEquals(previous!.GetBlock(block), snapshot.GetBlock(block)))
                    throw new InvalidDataException($"{mode}/{step} 目标块未重建");
                changedRows += widths ? snapshot.GetBlock(block).Count : rows[i];
                expected = unchecked(expected + (long)(step - lastStep[i]) * targets[i].Y);
                lastStep[i] = step;
            }
            int rebuilt = step == 0 ? physicalBlocks : changed;
            int recomputed = delta?.LastRecomputedBlocks ?? Blocks;
            if (snapshot.Count != hits || snapshot.BlockCount != physicalBlocks || result != expected ||
                query.LastRefresh.BlocksBuilt != rebuilt || (delta != null && recomputed != rebuilt))
                throw new InvalidDataException($"{mode}/{step} 快照、总和或重算块数错误");
            if (widths && step == 0)
            {
                int stride = physicalWidth / 1024;
                for (int block = 0; block < physicalBlocks; block++)
                {
                    int count = 0;
                    for (int k = 0; k < stride; k++) count += fineRows![block * stride + k];
                    if (snapshot.GetBlock(block).Count != count)
                        throw new InvalidDataException($"{mode} 初填物理块行数错误");
                }
            }
            if (widths) previous = snapshot;
            if (step == 0 || frame >= 0)
            {
                string extra = widths ? $",{physicalBlocks},{allocated}" : "";
                Console.WriteLine($"hybrid,{run},{order},{mode},{budget},{(step == 0 ? -1 : frame)},{step},{first},{rebuilt},{changedRows},{recomputed},{hits},{result},{written-start},{refreshed-written},{end-refreshed},{end-start},{Frequency}{extra}");
            }
        }
    }
}
