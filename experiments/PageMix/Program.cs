using System.Globalization;
using SparseJoin;
using static System.Diagnostics.Stopwatch;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
const int Size = 1 << 20, Width = 256, Targets = 32, Scenarios = 13, Batches = 32, Warmup = 4;
if (args.Length != 2 || args[0] is not ("standard" or "reuse") ||
    !int.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out int startScenario) ||
    startScenario is < 0 or >= Scenarios)
{
    Console.Error.WriteLine("用法：PageMix <standard|reuse> <0..12>");
    return 2;
}

bool reuse = args[0] == "reuse";
var world = World.CreateDense(Size, Width);
Column<int> Load(string name, int divisor) =>
    world.InitializeDense<int>(name, (int firstId, Span<int> destination) =>
    {
        for (int i = 0; i < destination.Length; i++) destination[i] = (firstId + i) % divisor + 1;
    }, Width);
var x = Load("X", 251);
var y = Load("Y", 241);
var z = Load("Z", 239);
var query = world.Select(x, y, z).Build(new QueryOptions
{
    ShareSourcePages = true,
    ShareGenerationVectors = true,
    ReusePreviousLayout = true,
    ShareColumns = true,
    Lookup = LookupMode.Adaptive,
    ReuseUnchangedPages = reuse
});
var snapshot = query.Refresh();
var entities = new Entity[Targets];
var current = new int[Targets];
var next = new int[Targets];
for (int i = 0; i < Targets; i++)
{
    int id = 512 + 32768 * i;
    entities[i] = world.GetEntity(id);
    current[i] = id % 251 + 1;
}

var samples = new Sample[Scenarios * Batches];
string[] patterns = ["first", "last", "all"];
for (int position = 0; position < Scenarios; position++)
{
    int scenario = (startScenario + position) % Scenarios;
    int quarters = scenario / 3;
    string pattern = quarters == 4 ? "same" : patterns[scenario % 3];
    for (int batch = -Warmup; batch < Batches; batch++)
    {
        // 预热完整执行一个四批周期，世界和快照跨场景连续。
        bool same = (batch + Warmup) % 4 < quarters;
        Array.Copy(current, next, Targets);
        if (!same)
        {
            if (pattern == "first") next[0]++;
            else if (pattern == "last") next[^1]++;
            else for (int i = 0; i < Targets; i++) next[i]++;
        }
        var old = snapshot;
        long version = world.Version;
        long copies = x.CopyOnWriteCount;
        long before = GC.GetAllocatedBytesForCurrentThread();
        long start = GetTimestamp();
        for (int i = 0; i < Targets; i++) world.Set(entities[i], x, next[i]);
        long writeTicks = GetTimestamp() - start;
        long writeBytes = GC.GetAllocatedBytesForCurrentThread() - before;
        before = GC.GetAllocatedBytesForCurrentThread();
        start = GetTimestamp();
        snapshot = query.Refresh();
        long refreshTicks = GetTimestamp() - start;
        long refreshBytes = GC.GetAllocatedBytesForCurrentThread() - before;

        int built = reuse && same ? 0 : Targets;
        var stats = query.LastRefresh;
        long clones = x.CopyOnWriteCount - copies;
        if (old.Version != version || world.Version != version + Targets || snapshot.Version != world.Version ||
            old.Count != Size || snapshot.Count != Size || snapshot.BlockCount != Size / Width ||
            clones != (same ? 0 : pattern == "all" ? Targets : 1) ||
            stats != new RefreshStats(built, 0, Size / Width - built, false))
            throw new InvalidDataException($"版本、页复制或刷新统计错误：{scenario}/{batch}");
        int oldSum = 0, sum = 0;
        for (int i = 0; i < Targets; i++)
        {
            if (!old.TryGet(entities[i], x, out int prior) || prior != current[i] ||
                !snapshot.TryGet(entities[i], x, out int value) || value != next[i])
                throw new InvalidDataException($"新旧快照值错误：{scenario}/{batch}/{i}");
            oldSum += prior;
            sum += value;
        }
        if (batch >= 0)
            samples[position * Batches + batch] = new(quarters * 25, pattern, batch, same ? 1 : 0,
                writeTicks, refreshTicks, writeBytes, refreshBytes, clones, stats.BlocksBuilt,
                stats.BlocksShared, stats.ColumnsCopied, snapshot.Version, oldSum, sum);
        (current, next) = (next, current);
    }
}

static long Ns(long ticks) => (long)Math.Round(ticks * 1e9 / Frequency);
foreach (var s in samples)
    Console.WriteLine($"{args[0]},{s.Percent},{s.Pattern},{s.Batch},{s.Same},{Ns(s.Write)},{Ns(s.Refresh)}," +
        $"{s.WriteBytes},{s.RefreshBytes},{s.Clones},{s.Built},{s.Shared},{s.Copied},{s.Version},{s.OldSum},{s.Sum}");
return 0;

readonly record struct Sample(int Percent, string Pattern, int Batch, int Same, long Write, long Refresh,
    long WriteBytes, long RefreshBytes, long Clones, int Built, int Shared, int Copied, long Version, int OldSum, int Sum);
