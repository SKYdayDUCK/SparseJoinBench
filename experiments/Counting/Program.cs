using System.Diagnostics;
using System.Globalization;
using SparseJoin;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
const int size = 1 << 20, width = 1024, blocks = size / width, rounds = 15;
var world = World.CreateDense(size, width);
var entries = Enumerable.Range(0, size).Select(i => new ComponentEntry<int>(i, i)).ToArray();
var columns = new[] { "A", "B", "C", "D", "E" }.Select(name => world.Import<int>(name, entries)).ToArray();
var selection = world.Select(columns);
var query = selection.Build();
var counter = selection.BuildCounter();
Func<int>[] methods = [query.CountMatches, counter.CountMatches];
string[] names = ["query", "counter"];
var times = new Dictionary<(string, string, string), List<double>>();
Console.WriteLine("scenario,phase,method,round,order,iterations,ticks,frequency,us_per_call,hits,recomputed_blocks");

foreach (string scenario in new[] { "cold", "unchanged", "value", "one_block", "all_blocks" })
{
    int removed = scenario switch { "one_block" => 1, "all_blocks" => blocks, _ => 0 };
    int hits = size - removed;
    for (int round = -3; round < rounds; round++)
    {
        if (scenario == "cold") counter.Clear();
        else if (counter.CountMatches() != size) throw new InvalidOperationException("基线错误");
        if (scenario == "value")
            for (int i = 0; i < blocks; i++)
                world.Set(world.GetEntity(i * width), columns[0], round - size);
        for (int i = 0; i < removed; i++) world.Remove(world.GetEntity(i * width), columns[0]);

        for (int order = 0; order < 2; order++)
        {
            int method = (round + 3 + order) % 2;
            int batch = method == 0 ? 16 : 32768;
            if (scenario != "unchanged")
                Measure("first", 1, scenario == "cold" ? blocks : removed);
            Measure("repeat", batch, 0);

            void Measure(string phase, int iterations, int dirty)
            {
                var count = methods[method];
                long sum = 0;
                long start = Stopwatch.GetTimestamp();
                for (int i = 0; i < iterations; i++) sum += count();
                long elapsed = Stopwatch.GetTimestamp() - start;
                int recomputed = method == 0 ? blocks : counter.LastRecomputedBlocks;
                if (sum != (long)hits * iterations || (method == 1 && recomputed != dirty))
                    throw new InvalidOperationException($"{scenario}/{phase}/{names[method]} 计数或重算块数错误");
                if (round < 0) return;
                double us = elapsed * 1e6 / Stopwatch.Frequency / iterations;
                var key = (scenario, phase, names[method]);
                if (!times.TryGetValue(key, out var samples)) times[key] = samples = [];
                samples.Add(us);
                Console.WriteLine($"{scenario},{phase},{names[method]},{round},{order},{iterations},{elapsed},{Stopwatch.Frequency},{us:R},{hits},{recomputed}");
            }
        }
        for (int i = 0; i < removed; i++) world.Set(world.GetEntity(i * width), columns[0], i * width);
    }
}
Console.Error.WriteLine("scenario,phase,method,median_us,p90_us");
foreach (var ((scenario, phase, method), samples) in times)
{
    samples.Sort();
    Console.Error.WriteLine($"{scenario},{phase},{method},{samples[7]:R},{samples[13]:R}");
}
