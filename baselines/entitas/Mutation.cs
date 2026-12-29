using System.Diagnostics;
using Entitas;

internal static class EntitasMutation
{
    internal static int Run()
    {
        const int count = 1 << 20;
        var context = new Context<Entity>(3, 0, null, UnsafeAERC.Delegate, static () => new Entity());
        var entities = new Entity[count];
        for (int id = 0; id < count; id++)
        {
            var entity = entities[id] = context.CreateEntity();
            if (entity.Id != id) throw new InvalidOperationException("Entitas 实体编号不符");
            entity.AddComponent(0, new Velocity(id % 251 + 1));
            entity.AddComponent(1, new Position(id % 241 + 1));
            entity.AddComponent(2, new Health(id % 239 + 1));
        }

        var group = context.GetGroup(Matcher<Entity>.AllOf(0, 1, 2));
        int[] batches = [1, 8, 64];
        var results = new (long Read, long Checksum)[batches.Length];
        for (int step = 0; step < 16; step++)
        {
            int phase = step % 4;
            int stride = phase == 0 ? 1 : 32768;
            long start = Stopwatch.GetTimestamp();
            for (int i = 0; i < 32; i++)
            {
                int id = 512 + stride * i;
                var entity = entities[id];
                if (phase < 2)
                {
                    var x = (Velocity)entity.GetComponent(0);
                    entity.ReplaceComponent(0, new Velocity(x.Value + 1));
                }
                else if (phase == 2) entity.RemoveComponent(2);
                else entity.AddComponent(2, new Health(id % 239 + 1));
            }
            long write = ElapsedNs(start);

            for (int batch = 0; batch < batches.Length; batch++)
            {
                int k = batches[batch];
                long checksum = 0;
                start = Stopwatch.GetTimestamp();
                for (int repeat = 0; repeat < k; repeat++)
                {
                    var members = group.GetEntities();
                    foreach (var entity in members)
                    {
                        var x = (Velocity)entity.GetComponent(0);
                        var y = (Position)entity.GetComponent(1);
                        var z = (Health)entity.GetComponent(2);
                        checksum = unchecked(checksum + (long)x.Value * y.Value + z.Value + entity.Id + 1);
                    }
                }
                results[batch] = (ElapsedNs(start), checksum);
            }
            int hits = group.GetEntities().Length;
            for (int batch = 0; batch < batches.Length; batch++)
            {
                var (read, checksum) = results[batch];
                Console.WriteLine($"Entitas,{step},{batches[batch]},{write},0,{read},{hits},{checksum}");
            }
        }
        return 0;
    }

    private static long ElapsedNs(long start) =>
        (long)Math.Round((Stopwatch.GetTimestamp() - start) * 1e9 / Stopwatch.Frequency);
}
