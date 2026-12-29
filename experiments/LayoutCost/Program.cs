using System.Globalization;
using SparseJoin;
using static System.Diagnostics.Stopwatch;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
const int Size = 1 << 20, Stride = 32768, Cycles = 8;
Console.WriteLine("run,width,workload,reuse,cycle,phase,elapsed_ns,allocated_bytes,columns_copied,hits");
foreach (int width in new[] { 256, 1024, 4096 })
{
    var world = World.CreateDense(Size, width);
    var (x, y, z) = Import(world);
    for (int run = 0; run <= 4; run++)
    foreach (string workload in new[] { "fixed", "rotating", "moving" })
    {
        // 第 0 轮走完整流程预热。每次测量结束前都恢复满表，下一次新建查询。
        bool first = run % 2 == 0;
        Measure(world, x, y, z, run, workload, first);
        Measure(world, x, y, z, run, workload, !first);
    }
}

static (Column<int>, Column<int>, Column<int>) Import(World world)
{
    var entries = new ComponentEntry<int>[world.Capacity];
    Column<int> Load(string name, int divisor)
    {
        for (int id = 0; id < entries.Length; id++) entries[id] = new(id, id % divisor + 1);
        return world.Import<int>(name, entries);
    }
    return (Load("X", 251), Load("Y", 241), Load("Z", 239));
}

static void Measure(World world, Column<int> x, Column<int> y, Column<int> z,
    int run, string workload, bool reuse)
{
    var records = new (long Ticks, long Bytes, int Copies, int Hits)[1 + 2 * Cycles];
    var selection = world.Select(x, y, z);
    var options = new QueryOptions { ReusePreviousLayout = reuse };
    long before = GC.GetAllocatedBytesForCurrentThread();
    long start = GetTimestamp();
    var query = selection.Build(options);
    var snapshot = query.Refresh();
    long ticks = GetTimestamp() - start;
    long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
    records[0] = (ticks, bytes, query.LastRefresh.ColumnsCopied, snapshot.Count);
    CheckTargets(snapshot, 512, false);

    for (int cycle = 0; cycle < Cycles; cycle++)
    {
        int offset = workload switch
        {
            "rotating" => 512 + cycle,
            "moving" => (512 + cycle * world.BlockSize) % Stride,
            _ => 512
        };
        for (int phase = 0; phase < 2; phase++)
        {
            for (int id = offset; id < Size; id += Stride)
            {
                var entity = world.GetEntity(id);
                if (phase == 0)
                {
                    if (!world.Remove(entity, z)) throw new InvalidDataException("待删除的 Z 缺失");
                }
                else world.Set(entity, z, id % 239 + 1);
            }
            before = GC.GetAllocatedBytesForCurrentThread();
            start = GetTimestamp();
            snapshot = query.Refresh();
            ticks = GetTimestamp() - start;
            bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            records[1 + cycle * 2 + phase] = (ticks, bytes, query.LastRefresh.ColumnsCopied, snapshot.Count);
            CheckTargets(snapshot, offset, phase == 0);
        }
    }

    int next = 0;
    for (int i = 0; i < snapshot.BlockCount; i++)
    {
        var block = snapshot.GetBlock(i);
        var xs = block.Read(x);
        var ys = block.Read(y);
        var zs = block.Read(z);
        for (int row = 0; row < block.Count; row++, next++)
            if (block.Ids[row] != next || block.Generations[row] != 1 ||
                xs[row] != next % 251 + 1 || ys[row] != next % 241 + 1 || zs[row] != next % 239 + 1)
                throw new InvalidDataException($"满表校验失败：{next}");
    }
    if (next != Size) throw new InvalidDataException("满表行数错误");
    if (run == 0) return;
    for (int i = 0; i < records.Length; i++)
    {
        var row = records[i];
        int cycle = i == 0 ? -1 : (i - 1) / 2;
        string phase = i == 0 ? "initial" : i % 2 == 1 ? "remove_z" : "restore_z";
        long ns = (long)Math.Round(row.Ticks * 1e9 / Frequency);
        Console.WriteLine($"{run},{world.BlockSize},{workload},{(reuse ? 1 : 0)},{cycle},{phase},{ns},{row.Bytes},{row.Copies},{row.Hits}");
    }

    void CheckTargets(Snapshot current, int offset, bool removed)
    {
        if (current.Count != Size - (removed ? Size / Stride : 0))
            throw new InvalidDataException("命中数错误");
        for (int id = offset; id < Size; id += Stride)
        {
            var entity = world.GetEntity(id);
            if (entity.Generation != 1 || current.TryGet(entity, x, out int vx) == removed ||
                current.TryGet(entity, y, out int vy) == removed || current.TryGet(entity, z, out int vz) == removed ||
                (!removed && (vx != id % 251 + 1 || vy != id % 241 + 1 || vz != id % 239 + 1)))
                throw new InvalidDataException($"目标实体校验失败：{id}");
        }
    }
}
