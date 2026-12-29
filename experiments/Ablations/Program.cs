using System.Diagnostics;
using System.Globalization;
using System.Runtime.Intrinsics.X86;
using SparseJoin;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args.Length != 2 || !int.TryParse(args[0], out int run) || run < 1 ||
    args[1] is not ("static" or "dynamic" or "all"))
    throw new ArgumentException("用法：Ablations <run> <static|dynamic|all>");
Console.Error.WriteLine($"run={run} CPU={Environment.ProcessorCount} AVX2={Avx2.IsSupported} timer={Stopwatch.Frequency}");
if (args[1] != "dynamic")
{
    StaticCases.Run(run, 16384);
    StaticCases.Run(run, 2097152);
}
if (args[1] != "static") Dynamic.Run(run);

internal static class Bench
{
    public static void Emit(int run, string group, int size, string variant, int round, int order,
        int iterations, long elapsedTicks, long allocatedBytes, long checksum, long hits,
        long cacheHits = 0, long cacheMisses = 0, long cacheBytes = 0, long indexBytes = 0,
        int blocksBuilt = 0, int columnsCopied = 0, int blocksShared = 0, int fullRebuilds = 0)
    {
        double ns = elapsedTicks * 1e9 / Stopwatch.Frequency;
        Console.WriteLine($"{run},{group},{size},{variant},{round},{order},{iterations},{ns:R},{allocatedBytes},{checksum},{hits},{cacheHits},{cacheMisses},{cacheBytes},{indexBytes},{blocksBuilt},{columnsCopied},{blocksShared},{fullRebuilds}");
    }

    internal sealed record Case(string Name, Func<long> Operation, long Expected, long Hits,
        IntersectionCache? Cache = null, long IndexBytes = 0,
        Query? Full = null, Action? Verify = null, Action? Prepare = null,
        Func<(long Hits, long Misses, long Bytes)>? BatchCache = null);

    public static void Measure(int run, int size, string group, int iterations, int rounds, params Case[] cases)
    {
        for (int round = -2; round < rounds; round++)
        for (int order = 0; order < cases.Length; order++)
        {
            var item = cases[(order + run - 1 + round + 2) % cases.Length];
            item.Prepare?.Invoke();
            long hits = item.Cache?.Hits ?? 0, misses = item.Cache?.Misses ?? 0;
            long checksum = 0;
            long allocated = GC.GetTotalAllocatedBytes(true);
            long start = Stopwatch.GetTimestamp();
            for (int i = 0; i < iterations; i++) checksum = unchecked(checksum + item.Operation());
            long elapsed = Stopwatch.GetTimestamp() - start;
            allocated = GC.GetTotalAllocatedBytes(true) - allocated;
            if (checksum != unchecked(item.Expected * iterations))
                throw new InvalidOperationException($"{group}/{item.Name} 校验和错误：{checksum}，预期 {unchecked(item.Expected * iterations)}");
            item.Verify?.Invoke();
            if (round < 0) continue;
            var stats = item.Full?.LastRefresh;
            var (reused, rebuilt, bytes) = item.BatchCache?.Invoke() ??
                ((item.Cache?.Hits ?? 0) - hits, (item.Cache?.Misses ?? 0) - misses, item.Cache?.PayloadBytes ?? 0);
            Emit(run, group, size, item.Name, round, order, iterations, elapsed, allocated, checksum, item.Hits,
                reused, rebuilt, bytes, item.IndexBytes, stats?.BlocksBuilt ?? 0,
                stats?.ColumnsCopied ?? 0, stats?.BlocksShared ?? 0, stats?.FullRebuild == true ? 1 : 0);
        }
    }
}
