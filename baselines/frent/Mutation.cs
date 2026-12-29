using System.Diagnostics;
using Frent;
using Frent.Marshalling;

internal static class FrentMutation
{
    internal static int Run()
    {
        const int count = 1 << 20;
        using var world = new World();
        var entities = new Entity[count];
        for (int id = 0; id < count; id++)
        {
            entities[id] = world.Create(new Velocity(id % 251 + 1), new Position(id % 241 + 1), new Health(id % 239 + 1));
            if (EntityMarshal.EntityID(entities[id]) != id) throw new InvalidOperationException("Frent 实体编号不符");
        }

        var query = world.Query<Velocity, Position, Health>();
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
                    ref var x = ref entity.Get<Velocity>();
                    x = new Velocity(x.Value + 1);
                }
                else if (phase == 2) entity.Remove<Health>();
                else entity.Add(new Health(id % 239 + 1));
            }
            long write = ElapsedNs(start);

            for (int batch = 0; batch < batches.Length; batch++)
            {
                int k = batches[batch];
                long checksum = 0;
                start = Stopwatch.GetTimestamp();
                for (int repeat = 0; repeat < k; repeat++)
                {
                    foreach (var chunk in query.EnumerateChunks<Velocity, Position, Health>())
                    {
                        chunk.Deconstruct(out var x, out var y, out var z);
                        var members = chunk.Entities;
                        for (int i = 0; i < x.Length; i++)
                            checksum = unchecked(checksum + (long)x[i].Value * y[i].Value
                                + z[i].Value + EntityMarshal.EntityID(members[i]) + 1);
                    }
                }
                results[batch] = (ElapsedNs(start), checksum);
            }
            int hits = 0;
            foreach (var chunk in query.EnumerateChunks<Velocity, Position, Health>())
            {
                chunk.Deconstruct(out var velocities, out _, out _);
                hits += velocities.Length;
            }
            for (int batch = 0; batch < batches.Length; batch++)
            {
                var (read, checksum) = results[batch];
                Console.WriteLine($"Frent,{step},{batches[batch]},{write},0,{read},{hits},{checksum}");
            }
        }
        return 0;
    }

    private static long ElapsedNs(long start) =>
        (long)Math.Round((Stopwatch.GetTimestamp() - start) * 1e9 / Stopwatch.Frequency);
}
