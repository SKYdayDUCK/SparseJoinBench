using System.Diagnostics;
using System.Globalization;
using Entitas;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args is ["--mutation"]) return EntitasMutation.Run();
if (args.Length != 2 || args[0] == "--mutation" || !ScaleBench.TryIterations(args[1], out int iterations))
{
    Console.Error.WriteLine("用法：EntitasBench <file.bin> <iterations:1..4096> 或 EntitasBench --mutation");
    return 2;
}

var (universe, x, y, z) = ScaleBench.Read(args[0]);
long start = Stopwatch.GetTimestamp();
// 不销毁或回收实体，使用官方计数器避免为每个实体分配所有者集合。
var context = new Context<Entity>(3, 0, null, UnsafeAERC.Delegate, static () => new Entity());
var entities = new Entity[universe];
for (int id = 0; id < universe; id++)
{
    entities[id] = context.CreateEntity();
    if (entities[id].Id != id) throw new InvalidOperationException("Entitas 实体编号与输入不符");
}
foreach (var (id, value) in x) entities[id].AddComponent(0, new Velocity(value));
foreach (var (id, value) in y) entities[id].AddComponent(1, new Position(value));
foreach (var (id, value) in z) entities[id].AddComponent(2, new Health(value));

var group = context.GetGroup(Matcher<Entity>.AllOf(0, 1, 2));
int hits = group.GetEntities().Length;
long build = Stopwatch.GetTimestamp() - start;

long Query()
{
    long sum = 0;
    foreach (var entity in group.GetEntities())
    {
        var velocity = (Velocity)entity.GetComponent(0);
        var position = (Position)entity.GetComponent(1);
        var health = (Health)entity.GetComponent(2);
        sum = unchecked(sum + (long)velocity.Value * position.Value + health.Value + entity.Id + 1);
    }
    return sum;
}

ScaleBench.Measure("Entitas", build, hits, iterations, Query);
return 0;

internal readonly record struct Entry(int Id, int Value);
sealed class Velocity(int value) : IComponent { public readonly int Value = value; }
sealed class Position(int value) : IComponent { public readonly int Value = value; }
sealed class Health(int value) : IComponent { public readonly int Value = value; }
