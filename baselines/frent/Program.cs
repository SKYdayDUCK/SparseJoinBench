using System.Diagnostics;
using System.Globalization;
using Frent;
using Frent.Marshalling;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args is ["--mutation"]) return FrentMutation.Run();
if (args.Length != 2 || args[0] == "--mutation" || !ScaleBench.TryIterations(args[1], out int iterations))
{
    Console.Error.WriteLine("用法：FrentBench <file.bin> <iterations:1..4096> 或 FrentBench --mutation");
    return 2;
}

var (universe, x, y, z) = ScaleBench.Read(args[0]);
long start = Stopwatch.GetTimestamp();
using var world = new World();
var entities = new Entity[universe];
for (int id = 0; id < universe; id++)
{
    entities[id] = world.Create();
    if (EntityMarshal.EntityID(entities[id]) != id)
        throw new InvalidOperationException("Frent 实体编号与输入不符");
}
foreach (var (id, value) in x) entities[id].Add(new Velocity(value));
foreach (var (id, value) in y) entities[id].Add(new Position(value));
foreach (var (id, value) in z) entities[id].Add(new Health(value));

var query = world.Query<Velocity, Position, Health>();
long build = Stopwatch.GetTimestamp() - start;
int hits = 0;
foreach (var chunk in query.EnumerateChunks<Velocity, Position, Health>())
{
    chunk.Deconstruct(out var velocities, out _, out _);
    hits += velocities.Length;
}

long Query()
{
    long sum = 0;
    foreach (var chunk in query.EnumerateChunks<Velocity, Position, Health>())
    {
        chunk.Deconstruct(out var velocities, out var positions, out var health);
        var members = chunk.Entities;
        for (int i = 0; i < velocities.Length; i++)
            sum = unchecked(sum + (long)velocities[i].Value * positions[i].Value
                + health[i].Value + EntityMarshal.EntityID(members[i]) + 1);
    }
    return sum;
}

ScaleBench.Measure("Frent", build, hits, iterations, Query);
return 0;

internal readonly record struct Entry(int Id, int Value);
readonly record struct Velocity(int Value);
readonly record struct Position(int Value);
readonly record struct Health(int Value);
