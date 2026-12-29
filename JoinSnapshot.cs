using System;
using System.Threading;
using System.Threading.Tasks;

// 三列均由快照独占，构造后只读。输入在构造期间保持不变，各列 ID 在范围内且不重复，x 最小。
internal sealed class JoinSnapshot
{
    private readonly Store a, b, c;

    public JoinSnapshot(int universe, int[] x, int[] y, int[] z)
    {
        a = new Store(universe, x, 113);
        b = new Store(universe, y, 239);
        c = new Store(universe, z, 349);
    }

    // degree 为并行度上限。顺序查询不创建并行任务、闭包或结果数组。
    public long Query(int method, bool read, int degree)
    {
        if (degree < 1) throw new ArgumentOutOfRangeException(nameof(degree));
        if (degree == 1) return Store.Query(method, a, b, c, read);
        int units = a.ScanUnits(method);
        return units == 0 ? 0 : QueryParallel(method, read, degree, units);
    }

    private long QueryParallel(int method, bool read, int degree, int units)
    {
        int count = Math.Min(degree, units);
        long[] sums = new long[count];
        Parallel.For(0, count, new ParallelOptions { MaxDegreeOfParallelism = degree }, i =>
        {
            int start = (int)((long)i * units / count);
            int end = (int)((long)(i + 1) * units / count);
            sums[i] = Store.QueryRange(method, a, b, c, read, start, end);
        });
        long total = 0;
        foreach (long sum in sums) total += sum;
        return total;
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
