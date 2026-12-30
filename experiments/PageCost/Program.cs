using System.Globalization;
using SparseJoin;
using static System.Diagnostics.Stopwatch;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args is ["implicit-smoke"])
{
    CheckImplicitCopy();
    return 0;
}
if (args.Length != 1 || args[0] is not ("standard" or "nocow" or "novector" or "nohistory" or "smallpage"
    or "reuse" or "densex" or "densez"))
{
    Console.Error.WriteLine("用法：PageCost <standard|nocow|novector|nohistory|smallpage|reuse|densex|densez|implicit-smoke>");
    return 2;
}

string mode = args[0];
const int Width = 256, Recreated = 4096;
int pageSize = mode == "smallpage" ? 128 : Width;
var world = World.CreateDense(1 << 20, Width);
Column<int> Load(string name, int divisor, int size) =>
    world.InitializeDense<int>(name, (int firstId, Span<int> destination) =>
    {
        for (int i = 0; i < destination.Length; i++) destination[i] = (firstId + i) % divisor + 1;
    }, size);
var x = Load("X", 251, mode == "densex" ? 0 : pageSize);
var y = Load("Y", 241, pageSize);
var z = Load("Z", 239, mode == "densez" ? 0 : pageSize);
var query = world.Select(x, y, z).Build(new QueryOptions
{
    Lookup = LookupMode.Adaptive,
    IdStorage = IdStorageMode.Explicit,
    ShareSourcePages = mode != "nocow",
    ShareGenerationVectors = mode != "novector",
    ReusePreviousLayout = mode != "nohistory",
    ReuseUnchangedPages = mode == "reuse"
});
var snapshot = query.Refresh();
using var workers = new SnapshotWorkers(8, WorkerWaitMode.Timed, 500);
Func<Block, long> compute = block => Int32Wide.Checksum(block, x, y, z);
long previousSum = workers.Sum(snapshot, compute, 8192);
long Copies() => x.CopyOnWriteCount + y.CopyOnWriteCount + z.CopyOnWriteCount;
long SourceBytes() => x.AllocatedValueBytes + y.AllocatedValueBytes + z.AllocatedValueBytes;
static long Ns(long ticks) => (long)Math.Round(ticks * 1e9 / Frequency);

var priorHandles = new Entity[Width];
var records = new string[32];
for (int cycle = 0; cycle < 4; cycle++)
for (int step = 0; step < 8; step++)
{
    var old = snapshot;
    if (step == 6)
        for (int i = 0; i < Width; i++) priorHandles[i] = world.GetEntity(Recreated + i);
    long version = world.Version;
    long copies = Copies();
    long sourceBytes = SourceBytes();
    long before = GC.GetAllocatedBytesForCurrentThread();
    long start = GetTimestamp();
    switch (step)
    {
        case 0:
        case 1:
            int stride = step == 0 ? 1 : 32768;
            for (int i = 0; i < 32; i++)
                if (!world.TryUpdateCurrent(512 + stride * i, x, new Increment()))
                    throw new InvalidOperationException("待更新的 X 缺失。");
            break;
        case 2:
        case 4:
            int first = step == 2 ? 512 : 513;
            for (int i = 0; i < 32; i++)
                if (!world.TryRemoveCurrent(first + 32768 * i, z))
                    throw new InvalidOperationException("待删除的 Z 缺失。");
            break;
        case 3:
        case 5:
            for (int i = 0; i < 32; i++)
            {
                int id = (step == 3 ? 512 : 513) + 32768 * i;
                world.Set(world.GetEntity(id), z, id % 239 + (step == 3 ? 1 : 2 + cycle));
            }
            break;
        case 6:
            // 先清空整块，保证旧源页已经释放，再用同一批编号重建。
            foreach (var prior in priorHandles) world.Destroy(prior);
            for (int id = Recreated; id < Recreated + Width; id++)
            {
                var entity = world.Create(id);
                world.Set(entity, x, id % 251 + 1);
                world.Set(entity, y, id % 241 + 1);
                world.Set(entity, z, id % 239 + 1);
            }
            break;
        case 7:
            for (int i = 0; i < 32; i++)
                if (!world.TryUpdateCurrent(512 + 32768 * i, x, new Identity()))
                    throw new InvalidOperationException("待写回的 X 缺失。");
            break;
    }
    long writeTicks = GetTimestamp() - start;
    long writeBytes = GC.GetAllocatedBytesForCurrentThread() - before;
    before = GC.GetAllocatedBytesForCurrentThread();
    start = GetTimestamp();
    snapshot = query.Refresh();
    long refreshTicks = GetTimestamp() - start;
    long refreshBytes = GC.GetAllocatedBytesForCurrentThread() - before;

    var stats = query.LastRefresh;
    long oldSum = workers.Sum(old, compute, 8192);
    long sum = workers.Sum(snapshot, compute, 8192);
    if (oldSum != previousSum) throw new InvalidDataException($"旧快照已改变：{cycle}/{step}");
    if (step == 7 && (world.Version != version + 32 || sum != oldSum))
        throw new InvalidDataException("原值写回的版本或校验和错误。");
    previousSum = sum;
    if (step == 6)
    {
        // 重建后的值与原值相同，完整求和无法检出代次串用。
        foreach (var prior in priorHandles)
        {
            var current = world.GetEntity(prior.Id);
            if (current.Generation != prior.Generation + 1 ||
                !old.TryGet(prior, x, out int priorX) || old.TryGet(current, x, out _) ||
                !snapshot.TryGet(current, x, out int currentX) || snapshot.TryGet(prior, x, out _) ||
                priorX != prior.Id % 251 + 1 || currentX != priorX)
                throw new InvalidDataException($"新旧快照的实体身份错误：{prior.Id}");
        }
    }
    records[cycle * 8 + step] = $"{mode},{cycle},{step},{Ns(writeTicks)},{Ns(refreshTicks)}," +
        $"{writeBytes},{refreshBytes},{Copies() - copies},{stats.BlocksBuilt},{stats.ColumnsCopied}," +
        $"{stats.BlocksShared},{SourceBytes() - sourceBytes},{old.Count},{snapshot.Count},{oldSum},{sum}," +
        $"{world.GetEntity(Recreated).Generation}";
}
foreach (string record in records) Console.WriteLine(record);
return 0;

static void CheckImplicitCopy()
{
    var data = Enumerable.Range(0, 331).ToArray();
    var sample = World.CreateDense(data.Length, 256);
    var aligned = sample.ImportDense<int>("同页", data, 256);
    var small = sample.ImportDense<int>("跨页", data, 64);
    sample.Remove(sample.GetEntity(0), aligned);
    sample.Remove(sample.GetEntity(319), aligned);
    var view = sample.Select(aligned, small).Build(new() { IdStorage = IdStorageMode.SingleGap }).Refresh();
    if (view.BlockCount != 2 || view.Count != 329)
        throw new InvalidDataException("隐式分页复制应命中两块共 329 行");
    int[][] expected =
    [
        Enumerable.Range(1, 255).ToArray(),
        Enumerable.Range(256, 75).Where(id => id != 319).ToArray()
    ];
    for (int b = 0; b < view.BlockCount; b++)
    {
        var block = view.GetBlock(b);
        long before = GC.GetAllocatedBytesForCurrentThread();
        var ids = block.Ids;
        if (GC.GetAllocatedBytesForCurrentThread() - before < ids.Length * sizeof(int) ||
            !ids.SequenceEqual(expected[b]) ||
            !ids.SequenceEqual(block.Read(aligned)) || !ids.SequenceEqual(block.Read(small)))
            throw new InvalidDataException($"隐式编号提前展开或分页复制错误：{b}");
    }
    Console.WriteLine("隐式分页复制核验通过");
}

readonly struct Increment : IComponentUpdate<int>
{
    public int Apply(int current) => current + 1;
}

readonly struct Identity : IComponentUpdate<int>
{
    public int Apply(int current) => current;
}
