using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace SparseJoin;

/// <summary>串行、强制按块并行或根据匹配行数自动分区。</summary>
public enum ExecutionMode
{
    /// <summary>在调用线程上依次处理所有块。</summary>
    Serial,
    /// <summary>按块数与工作线程上限划分连续区间，只有一个区间时串行执行。</summary>
    Parallel,
    /// <summary>按总匹配行数和每个工作线程的最小行数限制分区数量。</summary>
    Auto
}

public sealed partial class Snapshot
{
    /// <summary>
    /// 每块调用一次 compute，含空块。并行时回调须线程安全，求和按 64 位回绕。
    /// maxWorkers 为零时取逻辑处理器数且不超过 8。仅 Auto 使用 minRowsPerWorker。
    /// </summary>
    public long Sum(Func<Block, long> compute, ExecutionMode mode = ExecutionMode.Auto,
        int maxWorkers = 0, int minRowsPerWorker = 65536)
    {
        ArgumentNullException.ThrowIfNull(compute);
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        if (maxWorkers < 0) throw new ArgumentOutOfRangeException(nameof(maxWorkers));
        if (minRowsPerWorker < 1) throw new ArgumentOutOfRangeException(nameof(minRowsPerWorker));
        int workers = maxWorkers == 0 ? Math.Min(8, Environment.ProcessorCount) : maxWorkers;
        workers = Math.Min(workers, blocks.Length);
        if (mode == ExecutionMode.Auto) workers = Math.Min(workers, Count / minRowsPerWorker);
        return mode == ExecutionMode.Serial || workers < 2
            ? SumRange(compute, 0, blocks.Length)
            : SumParallel(compute, workers);
    }

    private long SumRange(Func<Block, long> compute, int begin, int end)
    {
        long sum = 0;
        for (int i = begin; i < end; i++) sum = unchecked(sum + compute(blocks[i]));
        return sum;
    }

    // 将并行闭包留在独立方法内，串行路径不分配分区数组或闭包。
    private long SumParallel(Func<Block, long> compute, int workers)
    {
        var partials = new long[workers];
        Parallel.For(0, workers, new ParallelOptions { MaxDegreeOfParallelism = workers }, i =>
        {
            int begin = (int)((long)i * blocks.Length / workers);
            int end = (int)((long)(i + 1) * blocks.Length / workers);
            partials[i] = SumRange(compute, begin, end);
        });
        long sum = 0;
        foreach (long partial in partials) sum = unchecked(sum + partial);
        return sum;
    }
}

/// <summary>面向已投影 int 列的块计算。</summary>
public static class Int32Kernels
{
    /// <summary>逐行累加 (long)x * y + z + id + 1，按 64 位回绕。禁用或不支持 AVX2 时使用标量路径。</summary>
    public static long Checksum(Block block, Column<int> x, Column<int> y, Column<int> z, bool simd = true)
    {
        ArgumentNullException.ThrowIfNull(block);
        var xs = block.Read(x);
        var ys = block.Read(y);
        var zs = block.Read(z);
        bool implicitIds = block.Rows.IsImplicit;
        int start = block.Rows.Start;
        var ids = implicitIds ? default : block.Ids;
        int count = block.Count;
        int i = 0;
        long sum = 0;
        if (simd && Avx2.IsSupported && count >= 8)
        {
            Vector256<long> even = Vector256<long>.Zero, odd = Vector256<long>.Zero;
            Vector256<long> zSum = Vector256<long>.Zero, idSum = Vector256<long>.Zero;
            // 隐式编号按连续区间生成，缺口后的偏移在合计时统一补齐。
            var next = implicitIds ? Vector256.Create((long)start) + Vector256.Create(0L, 1L, 2L, 3L)
                                   : Vector256<long>.Zero;
            for (; i <= count - 8; i += 8)
            {
                var vx = Vector256.LoadUnsafe(ref MemoryMarshal.GetReference(xs), (nuint)i);
                var vy = Vector256.LoadUnsafe(ref MemoryMarshal.GetReference(ys), (nuint)i);
                // VPMULDQ 只乘偶数通道，右移后按有符号 int 处理奇数通道。
                even += Avx2.Multiply(vx, vy);
                odd += Avx2.Multiply(Avx2.ShiftRightLogical(vx.AsUInt64(), 32).AsInt32(),
                                     Avx2.ShiftRightLogical(vy.AsUInt64(), 32).AsInt32());
                var (zLo, zHi) = Vector256.Widen(Vector256.LoadUnsafe(ref MemoryMarshal.GetReference(zs), (nuint)i));
                zSum += zLo + zHi;
                if (implicitIds)
                {
                    idSum += next + (next + Vector256.Create(4L));
                    next += Vector256.Create(8L);
                }
                else
                {
                    var (idLo, idHi) = Vector256.Widen(Vector256.LoadUnsafe(ref MemoryMarshal.GetReference(ids), (nuint)i));
                    idSum += idLo + idHi;
                }
            }
            sum = unchecked(Vector256.Sum(even + odd + zSum + idSum) + i);
        }
        else if (count >= 4)
        {
            // 四列共享行数。独立累加后按 64 位回绕合并。
            xs = xs[..count];
            ys = ys[..count];
            zs = zs[..count];
            long a = 0, b = 0, c = 0, d = 0;
            unchecked
            {
                for (; i <= count - 4; i += 4)
                {
                    a += (long)xs[i] * ys[i] + zs[i] + 1;
                    b += (long)xs[i + 1] * ys[i + 1] + zs[i + 1] + 1;
                    c += (long)xs[i + 2] * ys[i + 2] + zs[i + 2] + 1;
                    d += (long)xs[i + 3] * ys[i + 3] + zs[i + 3] + 1;
                    if (implicitIds)
                    {
                        int first = start + i;
                        a += first;
                        b += first + 1;
                        c += first + 2;
                        d += first + 3;
                    }
                    else
                    {
                        a += ids[i];
                        b += ids[i + 1];
                        c += ids[i + 2];
                        d += ids[i + 3];
                    }
                }
                sum = (a + b) + (c + d);
            }
        }
        for (; i < count; i++)
        {
            int id = implicitIds ? start + i : ids[i];
            sum = unchecked(sum + (long)xs[i] * ys[i] + zs[i] + id + 1);
        }
        return unchecked(sum + (count - block.Rows.Gap));
    }
}
