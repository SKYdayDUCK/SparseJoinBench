using SparseJoin;
using static System.Diagnostics.Stopwatch;

if (args.Length != 1 || args[0] is not ("single" or "safe" or "four" or "batch" or "local"))
    throw new ArgumentException("WorldAccess <single|safe|four|batch|local>");
int cpus = Environment.ProcessorCount;
if (cpus != 4) throw new InvalidOperationException($"需要 4 个可见逻辑处理器，当前为 {cpus}。");
string mode = args[0];
int writers = mode is "single" or "safe" ? 1 : 4;
Run();
Console.WriteLine(Run());

string Run()
{
    const int total = 65536, group = 256, id = 7;
    var world = mode == "single"
        ? World.CreateDense(4096, 1024, false, WorldConcurrency.SingleWriter)
        : World.CreateDense(4096);
    var x = world.ImportDense<int>("X", new int[world.Capacity]);
    var entity = world.GetEntity(id);
    var query = world.Select(x).Build();
    var held = query.Refresh();
    long before = world.Version;
    int perWriter = total / writers;
    var timeout = TimeSpan.FromSeconds(30);
    using var ready = new CountdownEvent(writers);
    using var go = new ManualResetEventSlim();
    var threads = new Thread[writers];
    var finished = new long[writers];
    var errors = new Exception?[writers];

    void Apply(World target, int delta)
    {
        if (!target.TryUpdateCurrent(id, x, new Add(delta)))
            throw new InvalidOperationException("目标组件不存在。");
    }

    Action<World> batch = target =>
    {
        for (int i = 0; i < group; i++) Apply(target, 1);
    };

    void Work(int index)
    {
        try
        {
            ready.Signal();
            if (!go.Wait(timeout)) throw new TimeoutException("等待放行超时。");
            if (mode == "batch")
            {
                for (int n = 0; n < perWriter; n += group) world.WriteBatch(batch);
            }
            else if (mode == "local")
            {
                // 仅适用于可合并的纯加法。中间状态和版本次数均改变，不能与逐次提交作等工作量比较。
                for (int n = 0; n < perWriter; n += group)
                {
                    int delta = 0;
                    for (int i = 0; i < group; i++) delta++;
                    Apply(world, delta);
                }
            }
            else
            {
                for (int n = 0; n < perWriter; n++) Apply(world, 1);
            }
            finished[index] = GetTimestamp();
        }
        catch (Exception error)
        {
            errors[index] = error;
        }
    }

    long start;
    int started = 0;
    try
    {
        for (; started < writers; started++)
        {
            int index = started;
            threads[index] = new Thread(() => Work(index)) { IsBackground = true };
            threads[index].Start();
        }
        if (!ready.Wait(timeout)) throw new TimeoutException("工作线程未就绪。");
        start = GetTimestamp();
    }
    finally
    {
        go.Set();
        for (int i = 0; i < started; i++)
            if (!threads[i].Join(timeout)) throw new TimeoutException("工作线程未退出。");
    }
    foreach (var error in errors)
        if (error != null) throw new InvalidOperationException("工作线程失败。", error);
    long writeNs = Nanoseconds(finished.Max() - start);
    long refreshStart = GetTimestamp();
    var latest = query.Refresh();
    long refreshNs = Nanoseconds(GetTimestamp() - refreshStart);
    long deltaVersion = world.Version - before;
    if (deltaVersion != (mode == "local" ? total / group : total) || latest.Version != world.Version ||
        held.Count != world.Capacity || latest.Count != world.Capacity ||
        !held.TryGet(entity, x, out int oldValue) || oldValue != 0 ||
        !latest.TryGet(entity, x, out int newValue) || newValue != total)
        throw new InvalidOperationException("版本、快照值或命中数不符。");
    return FormattableString.Invariant($"{mode},{cpus},{writers},{writeNs},{refreshNs},{deltaVersion},{latest.Count},{oldValue},{newValue}");
}

static long Nanoseconds(long ticks) => (long)Math.Round(ticks * 1e9 / Frequency);

readonly record struct Add(int Delta) : IComponentUpdate<int>
{
    public int Apply(int current) => current + Delta;
}
