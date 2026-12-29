using System;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Threading;
using System.Threading.Tasks;

internal readonly record struct Entry(int Id, int Value);

// 构造期间输入须保持不变。快照只保留按 ID 升序排列的交集及三列原值。
internal sealed class JoinSnapshot
{
    private readonly int[] ids, xs, ys, zs;
    public int Count { get; }

    public JoinSnapshot(int universe, Entry[] x, Entry[] y, Entry[] z)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(universe);
        ulong[] hits = BuildBits(universe, x, nameof(x));
        ulong[] yBits = BuildBits(universe, y, nameof(y));
        ulong[] zBits = BuildBits(universe, z, nameof(z));
        int count = 0;
        for (int w = 0; w < hits.Length; w++)
        {
            hits[w] &= yBits[w] & zBits[w];
            count += BitOperations.PopCount(hits[w]);
        }

        Count = count;
        ids = new int[count];
        xs = new int[count];
        ys = new int[count];
        zs = new int[count];
        if (count == 0) return;

        // 临时表以 0 表示未命中，三列复用同一个 ID 到交集位置的映射。
        int[] positions = new int[universe];
        int index = 0;
        for (int w = 0; w < hits.Length; w++)
        {
            for (ulong word = hits[w]; word != 0; word &= word - 1)
            {
                int id = (w << 6) + BitOperations.TrailingZeroCount(word);
                ids[index] = id;
                positions[id] = ++index;
            }
        }
        CopyHits(x, positions, xs);
        CopyHits(y, positions, ys);
        CopyHits(z, positions, zs);
    }

    private static ulong[] BuildBits(int universe, Entry[] entries, string column)
    {
        ArgumentNullException.ThrowIfNull(entries, column);
        ulong[] bits = new ulong[(universe + 63L) >> 6];
        foreach (Entry entry in entries)
        {
            int id = entry.Id;
            if ((uint)id >= (uint)universe)
                throw new ArgumentOutOfRangeException(column, id, "ID 超出范围。");
            ref ulong word = ref bits[id >> 6];
            ulong mask = 1UL << (id & 63);
            if ((word & mask) != 0)
                throw new ArgumentException($"列中存在重复 ID {id}。", column);
            word |= mask;
        }
        return bits;
    }

    private static void CopyHits(Entry[] entries, int[] positions, int[] values)
    {
        foreach (Entry entry in entries)
        {
            int index = positions[entry.Id] - 1;
            if (index >= 0) values[index] = entry.Value;
        }
    }

    // 每次重读四列，结果按有符号 64 位回绕求和。
    public long Query()
    {
        int partitions = Math.Min(Count / 65536, Math.Min(16, Environment.ProcessorCount));
        return partitions < 2 ? QueryRange(0, Count) : QueryParallel(partitions);
    }

    private long QueryParallel(int partitions)
    {
        long[] sums = new long[partitions];
        Parallel.For(0, partitions, new ParallelOptions { MaxDegreeOfParallelism = partitions }, i =>
        {
            int start = (int)((long)i * Count / partitions);
            int end = (int)((long)(i + 1) * Count / partitions);
            sums[i] = QueryRange(start, end);
        });
        long total = 0;
        foreach (long sum in sums) total = unchecked(total + sum);
        return total;
    }

    private long QueryRange(int start, int end)
    {
        int i = start;
        long sum = 0;
        if (Avx2.IsSupported && end - start >= 8)
        {
            Vector256<long> even = Vector256<long>.Zero, odd = Vector256<long>.Zero;
            Vector256<long> zSum = Vector256<long>.Zero, idSum = Vector256<long>.Zero;
            for (; i <= end - 8; i += 8)
            {
                Vector256<int> x = Vector256.LoadUnsafe(ref MemoryMarshal.GetArrayDataReference(xs), (nuint)i);
                Vector256<int> y = Vector256.LoadUnsafe(ref MemoryMarshal.GetArrayDataReference(ys), (nuint)i);
                // VPMULDQ 只乘偶数通道。右移后将奇数通道的原始位模式作为有符号 int 相乘。
                even += Avx2.Multiply(x, y);
                odd += Avx2.Multiply(Avx2.ShiftRightLogical(x.AsUInt64(), 32).AsInt32(),
                                     Avx2.ShiftRightLogical(y.AsUInt64(), 32).AsInt32());
                var (zLo, zHi) = Vector256.Widen(Vector256.LoadUnsafe(ref MemoryMarshal.GetArrayDataReference(zs), (nuint)i));
                var (idLo, idHi) = Vector256.Widen(Vector256.LoadUnsafe(ref MemoryMarshal.GetArrayDataReference(ids), (nuint)i));
                zSum += zLo + zHi;
                idSum += idLo + idHi;
            }
            // 向量段每项的常数 1 合并为本次处理的元素数。
            sum = unchecked(Vector256.Sum(even + odd + zSum + idSum) + (i - start));
        }
        for (; i < end; i++)
            sum = unchecked(sum + (long)xs[i] * ys[i] + zs[i] + ids[i] + 1);
        return sum;
    }
}

// 单写者发布完整快照，读者每次查询只捕获一次。旧快照在最后一个读者释放引用后由 GC 回收。
internal sealed class SnapshotSource(JoinSnapshot initial)
{
    private JoinSnapshot current = initial ?? throw new ArgumentNullException(nameof(initial));

    public void Publish(JoinSnapshot next) =>
        Volatile.Write(ref current, next ?? throw new ArgumentNullException(nameof(next)));

    public JoinSnapshot Capture() => Volatile.Read(ref current);
}
