"""在临时源码副本中控制后台领取时机，并模拟 Prepare 的第二个后台线程启动失败。"""

from pathlib import Path
import shutil
import subprocess
import tempfile


SOURCE = Path(__file__).resolve().parents[2] / "src" / "SparseJoin"
ANCHOR = "                int observed = Interlocked.CompareExchange(ref slot.State, Ready, Offered);"
START = "            threads[index].UnsafeStart();"
PROJECT = """<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net8.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
  </PropertyGroup>
</Project>
"""

PROGRAM = r"""
using SparseJoin;

using var watchdog = new Timer(_ => Environment.FailFast("受控调度超时"), null, 30000, Timeout.Infinite);
Exercise(false);
Exercise(true);
PrepareFailure(true);
PrepareFailure(false);
Console.WriteLine("接手、跨批领取、模拟启动失败后的重试及关闭校验通过。");

static void Check(bool ok, string message)
{
    if (!ok) throw new InvalidOperationException(message);
}

static void Exercise(bool shutdown)
{
    Gate.Entered.Reset();
    Gate.Release.Reset();
    var caller = Thread.CurrentThread;
    var world = World.CreateDense(128, 64);
    var column = world.Register<int>("值");
    var first = world.GetEntity(0);
    world.Set(world.GetEntity(64), column, 9);
    var query = world.Select(column).Build();
    using var claimed = new ManualResetEventSlim();
    using var pool = new SnapshotWorkers(2, WorkerWaitMode.Park) { AllowCallerAssist = true };

    void Batch(int value, bool fail, bool handOver, long assisted)
    {
        world.Set(first, column, value);
        var snapshot = query.Refresh();
        int left = 0, right = 0;
        long Compute(Block block)
        {
            if (block == snapshot.GetBlock(1))
            {
                Interlocked.Increment(ref right);
                Check(Thread.CurrentThread == caller, "末区间应由提交者执行");
                Gate.Wait(Gate.Entered);
                if (handOver)
                {
                    // 先发布新批次，再让第一批唤醒的后台线程尝试领取本批首区间。
                    Gate.Release.Set();
                    Gate.Wait(claimed);
                }
                return block.Read(column)[0];
            }
            Interlocked.Increment(ref left);
            Check(block == snapshot.GetBlock(0) && block.Read(column)[0] == value, "读取了旧批次");
            Check(Thread.CurrentThread == (handOver ? Gate.Worker : caller), "首区间归属错误");
            if (handOver) claimed.Set();
            if (fail) throw new ArithmeticException("接手回调失败");
            return value;
        }

        try
        {
            long result = pool.Sum(snapshot, Compute, 1);
            Check(!fail && result == value + 9, "结果错误或异常丢失");
        }
        catch (ArithmeticException) when (fail) { }
        Check(left == 1 && right == 1, "分区漏算或重复");
        Check(pool.AssistedPartitions == assisted, "累计接手数错误");
    }

    try
    {
        Batch(11, false, false, 1);
        if (shutdown)
        {
            // 后台线程仍在领取前，等释放线程进入 Join 后再开放门控。
            var closer = new Thread(pool.Dispose) { IsBackground = true };
            closer.Start();
            Check(SpinWait.SpinUntil(() => closer.ThreadState.HasFlag(ThreadState.WaitSleepJoin), 5000),
                "关闭未等待后台线程");
            Gate.Release.Set();
            Check(closer.Join(5000) && !Gate.Worker!.IsAlive, "关闭未完成");
        }
        else
        {
            Batch(22, true, false, 2);
            Batch(33, false, true, 2);
        }
    }
    finally { Gate.Release.Set(); }
}

static void PrepareFailure(bool retry)
{
    static void ExpectBusy(Action action)
    {
        try { action(); }
        catch (InvalidOperationException error) when (error is not ObjectDisposedException) { return; }
        throw new InvalidOperationException("Prepare 期间未拒绝并发操作");
    }

    var world = World.CreateDense(192, 64);
    var column = world.Import<int>("值", [new(0, 1), new(64, 2), new(128, 4)]);
    var snapshot = world.Select(column).Build().Refresh();
    using var pool = new SnapshotWorkers(3, WorkerWaitMode.Park);
    Gate.Entered.Reset();
    Gate.Release.Reset();
    Gate.FailStart = true;
    var loading = Task.Run(() => pool.Prepare(3));
    try
    {
        Gate.Wait(Gate.Entered);
        ExpectBusy(() => pool.Sum(snapshot, b => b.Count));
        ExpectBusy(() => pool.Prepare(1));
        ExpectBusy(pool.Dispose);
    }
    finally { Gate.Release.Set(); }

    try
    {
        loading.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        throw new InvalidOperationException("模拟启动异常未传播");
    }
    catch (SimulatedStartFailure) { }
    var first = Gate.Worker!;
    Check(pool.StartedWorkers == 1 && first.IsAlive, "启动失败后未保留首个线程");
    if (retry)
    {
        pool.Prepare(3);
        Check(pool.StartedWorkers == 2, "重试未补足后台线程");
        long sum = pool.Sum(snapshot, block =>
        {
            if (block == snapshot.GetBlock(0))
                Check(Thread.CurrentThread == first, "重试未复用首个线程");
            return block.Read(column)[0];
        }, 1);
        Check(sum == 7, "重试后求和错误");
    }
    pool.Dispose();
    Check(!first.IsAlive, "释放后首个线程未退出");
}

sealed class SimulatedStartFailure : Exception { }

static class Gate
{
    public static readonly ManualResetEventSlim Entered = new();
    public static readonly ManualResetEventSlim Release = new();
    public static Thread? Worker;
    public static bool FailStart;

    // 仅在副本中模拟第二次启动前抛错，不触发操作系统资源耗尽。
    public static void BeforeStart(Thread first)
    {
        FailStart = false;
        Worker = first;
        Entered.Set();
        Wait(Release);
        throw new SimulatedStartFailure();
    }

    public static void Wait(ManualResetEventSlim signal)
    {
        if (!signal.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("门控等待超时");
    }

    public static void BeforeClaim(int index)
    {
        if (index != 0) throw new InvalidOperationException("预期一个后台分区");
        Worker = Thread.CurrentThread;
        Entered.Set();
        Wait(Release);
    }
}
"""


def main():
    with tempfile.TemporaryDirectory(prefix="sparsejoin-schedule-") as folder:
        root = Path(folder)
        for source in SOURCE.glob("*.cs"):
            shutil.copyfile(source, root / source.name)
        workers = root / "SnapshotWorkers.cs"
        text = workers.read_text(encoding="utf-8")
        if text.count(ANCHOR) != 1:
            raise ValueError("后台领取 CAS 锚点缺失或不唯一")
        if text.count(START) != 1:
            raise ValueError("后台线程启动锚点缺失或不唯一")
        text = text.replace(ANCHOR, "                Gate.BeforeClaim(index);\n" + ANCHOR)
        text = text.replace(START, "            if (index == 1 && Gate.FailStart) Gate.BeforeStart(threads[0]);\n" + START)
        workers.write_text(text, encoding="utf-8")
        (root / "Schedule.csproj").write_text(PROJECT, encoding="utf-8")
        (root / "Program.cs").write_text(PROGRAM, encoding="utf-8")
        subprocess.run(["dotnet", "run", "-c", "Release"], cwd=root, check=True, timeout=120)


if __name__ == "__main__":
    main()
