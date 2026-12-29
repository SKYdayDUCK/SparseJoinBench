using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
Console.WriteLine($"{RuntimeInformation.FrameworkDescription} | {RuntimeInformation.ProcessArchitecture} | {RuntimeInformation.OSDescription}");
if (args is ["--verify"])
{
    Checks.Run();
    Console.WriteLine("边界校验通过。");
    return;
}
string[] names = ["FlatSparse", "PagedSparse", "FlatBits", "PageBits", "Hierarchy"];
if (args is ["--million"])
{
    ScaleBench.Run(names);
    return;
}
if (args.Length != 0)
{
    Console.Error.WriteLine("参数无效。用法：SparseJoinBench [--verify | --million]");
    Environment.ExitCode = 2;
    return;
}

const int U = 1 << 20, rounds = 15;
const int velocity = 113, position = 239, health = 349;
using var results = new StreamWriter("results.csv");
using var samples = new StreamWriter("samples.csv");
results.WriteLine("scenario,mode,method,universe,a,b,c,hits,bytes,batch,median_us,p90_us,alloc,checksum,pages_a,pages_b,pages_c,common_pages");
samples.WriteLine("scenario,mode,method,round,order,iterations,ticks,frequency,us,alloc,checksum");

Run("tiny", U, 256, 4096, 16384);
Run("random", U, U / 10, U * 4 / 10, U * 6 / 10);
Run("sorted", U, U / 10, U * 4 / 10, U * 6 / 10);
Run("clustered", U, U / 10, U * 4 / 10, U * 6 / 10);
Run("dense", U, U * 7 / 10, U * 8 / 10, U * 9 / 10);
Run("low_overlap", U, U / 10, U * 4 / 10, U * 6 / 10);
const int small = U / 64;
Run("small", small, small / 10, small * 4 / 10, small * 6 / 10);
Run("sparse_clustered", U, small / 10, small * 4 / 10, small * 6 / 10);
Run("sparse_scattered", U, small / 10, small * 4 / 10, small * 6 / 10);

void Run(string scenario, int size, int na, int nb, int nc)
{
    var random = new Random(20261229);
    int range = scenario is "sparse_clustered" or "sparse_scattered" ? small : size;
    int[] pool = Enumerable.Range(0, range).ToArray();
    random.Shuffle(pool);
    int[] x = pool[..na];
    random.Shuffle(pool);
    int[] y = pool[..nb];
    int[] z;
    if (scenario == "low_overlap")
    {
        // B 和 C 仅在约 1% 的 ID 空间内重合。
        int start = nb - size / 100;
        z = pool[start..(start + nc)];
        random.Shuffle(z);
    }
    else
    {
        random.Shuffle(pool);
        z = pool[..nc];
    }

    int[][] sets = [x, y, z];
    if (scenario == "sorted")
        foreach (int[] ids in sets) Array.Sort(ids);

    // 三列使用相同的 ID 映射，保持全部交集关系和 dense 遍历顺序。
    if (scenario is "clustered" or "sparse_scattered")
    {
        if (scenario == "clustered")
        {
            var masks = new byte[size];
            foreach (int id in x) masks[id] |= 1;
            foreach (int id in y) masks[id] |= 2;
            foreach (int id in z) masks[id] |= 4;
            var starts = new int[9];
            foreach (byte mask in masks) starts[mask + 1]++;
            for (int i = 1; i < starts.Length; i++) starts[i] += starts[i - 1];
            for (int i = 0; i < size; i++) pool[i] = starts[masks[i]]++;
        }
        else
        {
            pool = Enumerable.Range(0, size).ToArray();
            random.Shuffle(pool);
        }
        foreach (int[] ids in sets)
            for (int i = 0; i < ids.Length; i++) ids[i] = pool[ids[i]];
    }

    var pages = sets.Select(ids => ids.Select(id => id >> 8).ToHashSet()).ToArray();
    int common = pages[0].Intersect(pages[1]).Intersect(pages[2]).Count();
    var inB = new bool[size];
    var inC = new bool[size];
    foreach (int id in y) inB[id] = true;
    foreach (int id in z) inC[id] = true;
    int hits = 0;
    long filter = 0, read = 0;
    foreach (int id in x)
    {
        if (!inB[id] || !inC[id]) continue;
        hits++;
        filter += id + 1;
        read += (long)(id ^ velocity) * (id ^ position) + (id ^ health) + id + 1;
    }

    var a = new Store(size, x, velocity);
    var b = new Store(size, y, position);
    var c = new Store(size, z, health);
    long[] bytes = [
        a.FlatBytes + b.FlatBytes + c.FlatBytes,
        a.PageBytes + b.PageBytes + c.PageBytes,
        a.FlatBitBytes + b.FlatBitBytes + c.FlatBitBytes,
        a.PageBitBytes + b.PageBitBytes + c.PageBitBytes,
        a.HierBytes + b.HierBytes + c.HierBytes
    ];
    int[] replacements = [];
    Measure("filter", filter);
    Measure("read", read);
    if (scenario == "random")
    {
        var present = new bool[size];
        foreach (int id in x) present[id] = true;
        replacements = pool.Where(id => !present[id] && pages[0].Contains(id >> 8)).Take(4096).ToArray();
        long expected = 0;
        for (int i = 0; i < replacements.Length; i++) expected += (long)x[i] + replacements[i] + 2;
        bytes = [a.FlatBytes, a.PageBytes, a.FlatBitBytes, a.PageBitBytes, a.HierBytes];
        hits = 0;
        Measure("churn", expected);
    }

    void VerifyRestored(int method)
    {
        if (a.Count != na || Store.Query(method, a, b, c, true) != read)
            throw new InvalidOperationException($"{names[method]} 恢复后集合或查询不符");
        for (int i = 0; i < na; i++)
        {
            int id = x[i];
            if (a.Ids[i] != id || a.Data[i] != (id ^ velocity) || a.Flat(id) != i || a.Page(id) != i)
                throw new InvalidOperationException($"{names[method]} 恢复后 ID {id} 映射错误");
        }
        foreach (int id in replacements)
            if (a.Flat(id) >= 0 || a.Page(id) >= 0)
                throw new InvalidOperationException($"{names[method]} 残留替换 ID {id}");
    }

    void Measure(string mode, long expected)
    {
        bool churn = mode == "churn", load = mode == "read";
        var times = new double[names.Length, rounds];
        var iterations = new int[names.Length];

        (long ticks, long alloc, long sum) Time(int method, int count)
        {
            long sum = 0;
            long before = GC.GetAllocatedBytesForCurrentThread();
            long start = Stopwatch.GetTimestamp();
            for (int i = 0; i < count; i++)
                sum += churn ? a.Mutate(method, replacements) : Store.Query(method, a, b, c, load);
            long ticks = Stopwatch.GetTimestamp() - start;
            long alloc = GC.GetAllocatedBytesForCurrentThread() - before;
            if (sum != unchecked(expected * count) || alloc != 0)
                throw new InvalidOperationException($"{scenario}/{mode}/{names[method]} sum={sum}, expected={unchecked(expected * count)}, alloc={alloc}");
            return (ticks, alloc, sum);
        }

        for (int m = 0; m < names.Length; m++)
        {
            Time(m, 1);
            if (churn) VerifyRestored(m);
            int n = 1;
            long ticks;
            while ((ticks = Time(m, n).ticks) < Stopwatch.Frequency / 500) n *= 2;
            iterations[m] = Math.Max(1, (int)Math.Round(0.005 * Stopwatch.Frequency * n / ticks));
        }
        for (int round = 0; round < rounds; round++)
        for (int order = 0; order < names.Length; order++)
        {
            int m = (round + order) % names.Length;
            int n = iterations[m];
            var (ticks, alloc, sum) = Time(m, n);
            double us = ticks * 1e6 / Stopwatch.Frequency / n;
            times[m, round] = us;
            samples.WriteLine($"{scenario},{mode},{names[m]},{round},{order},{n},{ticks},{Stopwatch.Frequency},{us:R},{alloc},{sum}");
        }
        for (int m = 0; m < names.Length; m++)
        {
            if (churn) VerifyRestored(m);
            double[] sorted = Enumerable.Range(0, rounds).Select(r => times[m, r]).Order().ToArray();
            double p90 = sorted[(int)Math.Ceiling(rounds * 0.9) - 1];
            results.WriteLine($"{scenario},{mode},{names[m]},{size},{na},{nb},{nc},{hits},{bytes[m]},{replacements.Length},{sorted[rounds / 2]:R},{p90:R},0,{expected},{pages[0].Count},{pages[1].Count},{pages[2].Count},{common}");
        }
    }
}
