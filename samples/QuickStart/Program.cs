using SparseJoin;

var world = new World(2048);
var pos = world.Register<Position>("位置");
var vel = world.Register<Velocity>("速度");
var hp = world.Register<Health>("生命");
var atk = world.Register<Attack>("攻击");
var def = world.Register<Defense>("防御");
var disabled = world.Register<Disabled>("禁用标记");

// 战士具备五项战斗组件，斥候只满足移动查询。
var warrior = world.Create(7);
world.Set(warrior, pos, new Position(1, 2));
world.Set(warrior, vel, new Velocity(3, 0));
world.Set(warrior, hp, new Health(100, 100));
world.Set(warrior, atk, new Attack(25));
world.Set(warrior, def, new Defense(10));
var scout = world.Create(12);
world.Set(scout, pos, new Position(5, 6));
world.Set(scout, vel, new Velocity(4, 1));
world.Set(scout, hp, new Health(60, 60));

// 两条查询复用相同的三个必要条件。战斗快照只复制位置和生命。
using var shared = world.Cache(pos, vel, hp);
var combatQuery = world.Select(pos, vel, hp, atk, def).Exclude(disabled).Project(pos, hp).Use(shared).Build();
var movableQuery = world.Select(pos, vel, hp).Use(shared).Build();

int combatants = combatQuery.CountMatches(), movable = movableQuery.CountMatches();
if (combatants != 1 || movable != 2) throw new InvalidOperationException("初始参战或可移动人数错误。");
Console.WriteLine($"参战 {combatants} 人，可移动 {movable} 人");
Console.WriteLine($"交集缓存命中 {shared.Hits} 块，首次计算 {shared.Misses} 块");

// 对同一查询的连续快照复用未变化块的结果，回调只读取当前块。
var totalHp = new IncrementalSum(block =>
{
    long sum = 0;
    foreach (var health in block.Read(hp)) sum += health.Current;
    return sum;
});
var before = combatQuery.Refresh();
long initialHp = totalHp.Sum(before);
// 在同一个同步批次内更新生命并发布战斗快照。
world.WriteBatch(w =>
{
    w.Set(warrior, hp, new Health(65, 100));
    combatQuery.Refresh();
});
var after = combatQuery.Capture();
if (!before.TryGet(warrior, hp, out var oldHp) || !after.TryGet(warrior, hp, out var newHp))
    throw new InvalidOperationException("战士未进入战斗快照。");
long currentHp = totalHp.Sum(after);
if (before.Count != 1 || after.Count != 1 || oldHp.Current != 100 || newHp.Current != 65 ||
    initialHp != 100 || currentHp != 65)
    throw new InvalidOperationException("战斗快照中的人数或生命值错误。");
Console.WriteLine($"战士生命值从 {oldHp.Current} 变为 {newHp.Current}");
Console.WriteLine($"参战总生命值从 {initialHp} 变为 {currentHp}");

for (int i = 0; i < after.BlockCount; i++)
{
    var block = after.GetBlock(i);
    var positions = block.Read(pos);
    var health = block.Read(hp);
    for (int j = 0; j < block.Count; j++)
        Console.WriteLine($"实体 {block.GetId(j)} 位于 ({positions[j].X}, {positions[j].Y})，生命 {health[j].Current}/{health[j].Max}");
}

world.Remove(warrior, pos);
combatants = combatQuery.Refresh().Count;
movable = movableQuery.CountMatches();
if (combatants != 0 || movable != 1) throw new InvalidOperationException("移除位置后参战或可移动人数错误。");
Console.WriteLine($"移除战士位置后，参战 {combatants} 人，可移动 {movable} 人");

readonly record struct Position(float X, float Y);
readonly record struct Velocity(float Dx, float Dy);
readonly record struct Health(int Current, int Max);
readonly record struct Attack(int Power);
readonly record struct Defense(int Armor);
readonly record struct Disabled(byte Flag);
