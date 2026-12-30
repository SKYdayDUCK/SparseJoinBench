using System.Globalization;
using System.Runtime.Intrinsics;
using SparseJoin;
using static System.Diagnostics.Stopwatch;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
string[] cases = ["scalar", "first", "inside", "moving", "nohistory", "changed", "simd",
                  "recreated", "explicit_first", "explicit_inside", "implicit_first", "implicit_inside"];
if (args.Length != 2 || args[0] is not ("4096" or "1048576") ||
    !int.TryParse(args[1], out int rotation) || rotation < 0 || rotation >= cases.Length)
    throw new ArgumentException("RefreshRuns <4096|1048576> <0..11>");
if (Environment.ProcessorCount != 4) throw new InvalidOperationException("需要四个可见逻辑处理器。");

var rows = new List<string>();
Run(1024);
rows.Clear();
Run(int.Parse(args[0]));
foreach (string row in rows) Console.WriteLine(row);

void Run(int size)
{
    for (int i = 0; i < cases.Length; i++)
    {
        var scenario = cases[(i + rotation) % cases.Length];
        if (scenario is "scalar" or "simd") Count(size, scenario);
        else Refresh(size, scenario);
    }
}

static long Ns(long ticks) => (long)Math.Round(ticks * 1e9 / Frequency);
static string Key(int size, string scenario) =>
    $"{size},{scenario},{Environment.ProcessorCount},{(Vector256.IsHardwareAccelerated ? 1 : 0)}";

void Refresh(int size, string scenario)
{
    int page = scenario.Contains('_') ? 64 : 256;
    int offset = scenario.EndsWith("first", StringComparison.Ordinal) ? 512 : 513;
    var world = World.CreateDense(size, 256, pageGenerations: true);
    Column<int> Load(string name, int divisor, int width) =>
        world.InitializeDense<int>(name, (first, values) =>
        {
            for (int i = 0; i < values.Length; i++) values[i] = (first + i) % divisor + 1;
        }, width);
    var x = Load("X", 251, 0);
    var y = Load("Y", 241, page);
    var z = Load("Z", 239, page);
    var query = world.Select(x, y, z).Build(new QueryOptions
    {
        IdStorage = scenario.StartsWith("explicit_", StringComparison.Ordinal) ? IdStorageMode.Explicit : IdStorageMode.SingleGap,
        ShareSourcePages = true,
        ReusePreviousLayout = scenario != "nohistory"
    });
    var snapshots = new Snapshot[7];
    var original = new List<Entity>();
    for (int id = 515; id < size; id += 32768) original.Add(world.GetEntity(id));
    Func<Block, long> sum = block => Int32Wide.Checksum(block, x, y, z);
    var sums = new long[snapshots.Length];
    for (int step = 0; step < snapshots.Length; step++)
    {
        long bytes = GC.GetAllocatedBytesForCurrentThread();
        long start = GetTimestamp();
        if (step != 0)
        {
            int gap = scenario == "moving" && step is 3 or 4 ? 514 : offset;
            for (int id = gap; id < size; id += 32768)
            {
                if (step == 3 && scenario is "changed" or "recreated")
                {
                    int kept = id + 2;
                    var entity = world.GetEntity(kept);
                    if (scenario == "recreated")
                    {
                        world.Destroy(entity);
                        entity = world.Create(kept);
                        world.Set(entity, x, kept % 251 + 1);
                        world.Set(entity, y, kept % 241 + 1);
                    }
                    world.Set(entity, z, kept % 239 + 1 + (scenario == "changed" ? 1 : 0));
                }
                if (!(step % 2 == 1 ? world.TryRemoveCurrent(id, z) : world.TrySetCurrent(id, z, id % 239 + 1)))
                    throw new InvalidOperationException($"{scenario}/{step}/{id} 写入失败。");
            }
        }
        long written = GetTimestamp();
        long writeBytes = GC.GetAllocatedBytesForCurrentThread() - bytes;
        bytes = GC.GetAllocatedBytesForCurrentThread();
        long refreshing = GetTimestamp();
        var snapshot = snapshots[step] = query.Refresh();
        long elapsed = GetTimestamp() - refreshing;
        long refreshBytes = GC.GetAllocatedBytesForCurrentThread() - bytes;
        if (snapshot.Version != world.Version) throw new InvalidOperationException("发布版本不符。");
        sums[step] = snapshot.Sum(sum, ExecutionMode.Serial);
        rows.Add($"{Key(size, scenario)},{step},{(step == 0 ? 0 : Ns(written - start))},{writeBytes},{Ns(elapsed)},{refreshBytes}," +
                 $"{query.LastRefresh.ColumnsCopied},{snapshot.Count},{sums[step]},{snapshot.Version},{world.GetEntity(515).Generation}");
    }

    // 所有写入结束后重新读取每一份快照，旧句柄和新句柄必须分别匹配自己的代次。
    for (int step = 0; step < snapshots.Length; step++)
    {
        var snapshot = snapshots[step];
        if (snapshot.Sum(sum, ExecutionMode.Serial) != sums[step])
            throw new InvalidOperationException($"{scenario}/{step} 旧快照的和发生变化。");
        int missing = step % 2 == 0 ? -1 : scenario == "moving" && step == 3 ? 514 : offset;
        foreach (var old in original)
        {
            var current = world.GetEntity(old.Id);
            bool replaced = scenario == "recreated";
            bool newer = replaced && step >= 3;
            if (old.Generation != 1 || current.Generation != (replaced ? 2u : 1u) ||
                world.IsAlive(old) == replaced || snapshot.TryGet(old, z, out _) == newer ||
                snapshot.TryGet(current, z, out _) != (!replaced || newer))
                throw new InvalidOperationException($"{scenario}/{step}/{old.Id} 句柄代次不符。");
            int first = old.Id - 3;
            var block = snapshot.GetBlock(first / 256);
            int row = 0;
            for (int id = first; id < first + 256; id++)
            {
                var entity = id == old.Id && !newer ? old : world.GetEntity(id);
                bool present = snapshot.TryGet(entity, z, out int value);
                if (id % 32768 == missing)
                {
                    if (present) throw new InvalidOperationException("缺口仍命中。");
                    continue;
                }
                int expected = id % 239 + 1 + (scenario == "changed" && step >= 3 && id == old.Id ? 1 : 0);
                if (!present || value != expected || block.GetEntity(row).Id != id ||
                    block.GetEntity(row).Generation != entity.Generation ||
                    block.Read<int>(x)[row] != id % 251 + 1 || block.Read<int>(y)[row] != id % 241 + 1)
                    throw new InvalidOperationException($"{scenario}/{step}/{id} 快照行或值不符。");
                row++;
            }
            if (row != block.Count) throw new InvalidOperationException("块行数不符。");
        }
    }
}

void Count(int size, string scenario)
{
    var world = new World(size, 256, persistentBitmaps: false);
    for (int id = 0; id < size; id++) world.Create(id);
    int[] divisors = [7, 11, 13, 17, 19];
    var columns = new Column[divisors.Length];
    for (int i = 0; i < columns.Length; i++)
    {
        var column = world.InitializeDense<byte>($"B{i}", static (_, values) => values.Fill(1));
        columns[i] = column;
        for (int id = 0; id < size; id += divisors[i])
            if (!world.TryRemoveCurrent(id, column)) throw new InvalidOperationException("五列成员构造失败。");
    }
    var query = world.Select(columns).Build(new QueryOptions { Simd = scenario == "simd" });
    int hits = query.CountMatches();
    long total = 0;
    long bytes = GC.GetAllocatedBytesForCurrentThread();
    long start = GetTimestamp();
    for (int i = 0; i < 8; i++)
    {
        int count = query.CountMatches();
        if (count != hits) throw new InvalidOperationException("重复计数不符。");
        total += count;
    }
    long elapsed = GetTimestamp() - start;
    long allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
    rows.Add($"{Key(size, scenario)},0,0,0,{Ns(elapsed)},{allocated},0,{hits},{total},{world.Version},0");
}
