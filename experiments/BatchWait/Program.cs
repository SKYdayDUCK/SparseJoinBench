global using Entry = SparseJoin.ComponentEntry<int>;
using SparseJoin;
using System.Globalization;
using static System.Diagnostics.Stopwatch;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args.Length != 2) throw new ArgumentException("BatchWait <input> <run>");
int run = int.Parse(args[1]);
string[] scenarios = ["random", "sparse"];
WorkerWaitMode[] waits = [WorkerWaitMode.Timed, WorkerWaitMode.Park];
int[] budgets = [65536, 8192];
for (int s = 0; s < scenarios.Length; s++)
{
    string scenario = scenarios[(s + run - 1) % 2];
    var (size, x, y, z) = ScaleBench.Read(Path.Combine(args[0], scenario + ".bin"));
    var (hits, expected) = Reference(size, x, y, z);
    var reference = File.ReadLines(Path.Combine(args[0], "reference.csv"))
        .Single(line => line.StartsWith(scenario + ",")).Split(',');
    if (hits != int.Parse(reference[5]) || expected[0] != long.Parse(reference[6]))
        throw new InvalidDataException($"{scenario} 输入与参考值不符");

    var world = World.CreateDense(size, 65536);
    var a = world.Import<int>("X", x);
    var b = world.Import<int>("Y", y);
    var c = world.Import<int>("Z", z);
    var snapshot = world.Select(a, b, c).Build().Refresh();
    if (snapshot.Count != hits) throw new InvalidDataException($"{scenario} 命中数不符");

    Func<Block, long>[] functions =
    [
        block => Int32Wide.Checksum(block, a, b, c),
        block => Int32Wide.Checksum(block, a, c, b) + block.Count,
        block => Int32Wide.Checksum(block, b, c, a) + 2L * block.Count,
        block => Int32Wide.Checksum(block, b, a, c) + 3L * block.Count,
        block => Int32Wide.Checksum(block, c, a, b) + 4L * block.Count,
        block => Int32Wide.Checksum(block, c, b, a) + 5L * block.Count,
        block => Int32Wide.Checksum(block, a, b, c) + 6L * block.Count,
        block => Int32Wide.Checksum(block, a, c, b) + 7L * block.Count
    ];
    var batch = new BlockSumBatch(functions);
    var results = new long[functions.Length];
    for (int w = 0; w < waits.Length; w++)
    {
        var wait = waits[(w + run - 1) % 2];
        using var workers = new SnapshotWorkers(16, wait, 500);
        for (int bIndex = 0; bIndex < budgets.Length; bIndex++)
        {
            int budget = budgets[(bIndex + w + run - 1) % 2];
            var samples = new (string Mode, long Gap, long Total)[16];
            long previous = GetTimestamp();
            for (int round = -2; round < 8; round++)
            for (int order = 0; order < 2; order++)
            {
                bool together = (round + order + run) % 2 == 0;
                Array.Clear(results);
                Thread.Sleep(16);
                long start = GetTimestamp();
                if (together)
                    batch.Run(snapshot, results, workers, budget);
                else
                    for (int i = 0; i < functions.Length; i++)
                        results[i] = workers.Sum(snapshot, functions[i], budget);
                long end = GetTimestamp();
                if (!results.AsSpan().SequenceEqual(expected))
                    throw new InvalidDataException($"{scenario}/{wait}/{budget}/{round}/{order} 归并校验失败");
                if (round >= 0)
                    samples[round * 2 + order] = (together ? "batch" : "separate", start - previous, end - start);
                previous = end;
            }
            for (int i = 0; i < samples.Length; i++)
            {
                var sample = samples[i];
                Console.WriteLine($"{run},{scenario},{wait},{budget},{i / 2},{i % 2},{sample.Mode},{sample.Gap},{sample.Total},{Frequency},{hits},{string.Join(",", expected)}");
            }
        }
    }
}

static (int Hits, long[] Sums) Reference(int size, Entry[] x, Entry[] y, Entry[] z)
{
    var ys = new int?[size];
    var zs = new int?[size];
    foreach (var item in y) ys[item.Id] = item.Value;
    foreach (var item in z) zs[item.Id] = item.Value;
    int hits = 0;
    long xy = 0, xz = 0, yz = 0;
    foreach (var (id, vx) in x)
    {
        if (ys[id] is not int vy || zs[id] is not int vz) continue;
        hits++;
        xy = unchecked(xy + (long)vx * vy + vz + id + 1);
        xz = unchecked(xz + (long)vx * vz + vy + id + 1);
        yz = unchecked(yz + (long)vy * vz + vx + id + 1);
    }
    long[] sums = [xy, xz, yz, xy, xz, yz, xy, xz];
    for (int i = 0; i < sums.Length; i++) sums[i] = unchecked(sums[i] + (long)i * hits);
    return (hits, sums);
}
