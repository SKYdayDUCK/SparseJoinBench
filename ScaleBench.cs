using System.Diagnostics;

static class ScaleBench
{
    private const int Universe = 1 << 21, Seed = 20261229, Rounds = 15;

    public static void Run(string[] names)
    {
        Console.WriteLine($"ProcessorCount={Environment.ProcessorCount}");
        var random = new Random(Seed);
        int[] pool = Enumerable.Range(0, Universe).ToArray();
        random.Shuffle(pool);
        int[] x = pool[..(Universe * 7 / 10)];
        random.Shuffle(pool);
        int[] y = pool[..(Universe * 8 / 10)];
        random.Shuffle(pool);
        int[] z = pool[..(Universe * 9 / 10)];

        var inB = new bool[Universe];
        var inC = new bool[Universe];
        foreach (int id in y) inB[id] = true;
        foreach (int id in z) inC[id] = true;
        int hits = 0;
        long filter = 0, read = 0;
        foreach (int id in x)
        {
            if (!inB[id] || !inC[id]) continue;
            hits++;
            filter += id + 1;
            read += (long)(id ^ 113) * (id ^ 239) + (id ^ 349) + id + 1;
        }
        if (hits < 1_000_000) throw new InvalidOperationException($"交集不足百万，实际为 {hits}");

        using var results = new StreamWriter("million.csv");
        using var samples = new StreamWriter("million-samples.csv");
        results.WriteLine("scenario,mode,method,degree,universe,a,b,c,hits,median_us,p90_us,checksum,median_alloc");
        samples.WriteLine("scenario,mode,method,degree,round,order,ticks,frequency,us,checksum,alloc");
        Measure("random");
        long sortStart = Stopwatch.GetTimestamp();
        Array.Sort(x);
        Array.Sort(y);
        Array.Sort(z);
        Console.WriteLine($"三列排序合计 {Stopwatch.GetElapsedTime(sortStart).TotalMilliseconds:F3} ms");
        Measure("sorted");

        void Measure(string scenario)
        {
            long buildStart = Stopwatch.GetTimestamp();
            var snapshot = new JoinSnapshot(Universe, x, y, z);
            Console.WriteLine($"{scenario} 构建索引 {Stopwatch.GetElapsedTime(buildStart).TotalMilliseconds:F3} ms，交集 {hits}");
            int[] degrees = [1, 2, 4, 8, 16];
            var cases = (from method in Enumerable.Range(0, names.Length)
                         from mode in new[] { "filter", "read" }
                         from degree in degrees
                         select (method, mode, degree, expected: mode == "read" ? read : filter,
                             times: new double[Rounds], allocations: new long[Rounds])).ToArray();

            foreach (var item in cases)
                if (snapshot.Query(item.method, item.mode == "read", item.degree) != item.expected)
                    throw new InvalidOperationException($"{scenario}/{names[item.method]}/{item.mode}/{item.degree} 预热校验失败");

            var shuffle = new Random(Seed);
            int[] order = Enumerable.Range(0, cases.Length).ToArray();
            for (int round = 0; round < Rounds; round++)
            {
                shuffle.Shuffle(order);
                for (int i = 0; i < order.Length; i++)
                {
                    var item = cases[order[i]];
                    bool load = item.mode == "read";
                    // 覆盖工作线程的托管分配，也可能包含进程内其他线程的开销。
                    long before = GC.GetTotalAllocatedBytes(true);
                    long start = Stopwatch.GetTimestamp();
                    long sum = snapshot.Query(item.method, load, item.degree);
                    long ticks = Stopwatch.GetTimestamp() - start;
                    long alloc = GC.GetTotalAllocatedBytes(true) - before;
                    if (sum != item.expected)
                        throw new InvalidOperationException($"{scenario}/{names[item.method]}/{item.mode}/{item.degree} 第 {round} 轮得到 {sum}，预期 {item.expected}");
                    double us = ticks * 1e6 / Stopwatch.Frequency;
                    item.times[round] = us;
                    item.allocations[round] = alloc;
                    samples.WriteLine($"{scenario},{item.mode},{names[item.method]},{item.degree},{round},{i},{ticks},{Stopwatch.Frequency},{us:R},{sum},{alloc}");
                }
            }
            foreach (var item in cases)
            {
                Array.Sort(item.times);
                Array.Sort(item.allocations);
                double p90 = item.times[(int)Math.Ceiling(Rounds * 0.9) - 1];
                results.WriteLine($"{scenario},{item.mode},{names[item.method]},{item.degree},{Universe},{x.Length},{y.Length},{z.Length},{hits},{item.times[Rounds / 2]:R},{p90:R},{item.expected},{item.allocations[Rounds / 2]}");
            }
        }
    }
}
