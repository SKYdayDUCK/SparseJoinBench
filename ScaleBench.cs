using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;

static class ScaleBench
{
    public static void Generate(string directory)
    {
        foreach (string name in new[] { "reference.csv", "random.bin", "sorted.bin", "sparse.bin", "small.bin" })
        {
            string path = Path.Combine(directory, name);
            if (Path.Exists(path)) throw new IOException($"目标已存在，拒绝覆盖：{path}");
        }
        Directory.CreateDirectory(directory);
        using var reference = new StreamWriter(File.Open(Path.Combine(directory, "reference.csv"), FileMode.CreateNew, FileAccess.Write));
        reference.WriteLine("scenario,universe,a,b,c,hits,checksum");
        GenerateSets(1 << 21, 7, 8, 9, "random");
        GenerateSets(1 << 20, 1, 4, 6, "sparse");
        GenerateSets(1 << 14, 7, 8, 9, "small");

        void GenerateSets(int universe, int a, int b, int c, string scenario)
        {
            var random = new Random(20261229);
            int[] pool = Enumerable.Range(0, universe).ToArray();
            Entry[] Column(int tenths, int salt)
            {
                random.Shuffle(pool);
                return pool.Take(universe * tenths / 10).Select(id => new Entry(id, id ^ salt)).ToArray();
            }

            Entry[] x = Column(a, 113), y = Column(b, 239), z = Column(c, 349);
            var inB = new int?[universe];
            var inC = new int?[universe];
            foreach (var item in y) inB[item.Id] = item.Value;
            foreach (var item in z) inC[item.Id] = item.Value;
            int hits = 0;
            long checksum = 0;
            foreach (var (id, value) in x)
            {
                if (inB[id] is not int second || inC[id] is not int third) continue;
                hits++;
                checksum = unchecked(checksum + (long)value * second + third + id + 1);
            }

            void Write(string name)
            {
                using var writer = new BinaryWriter(File.Open(Path.Combine(directory, name + ".bin"), FileMode.CreateNew, FileAccess.Write));
                writer.Write(universe);
                writer.Write(x.Length);
                writer.Write(y.Length);
                writer.Write(z.Length);
                foreach (var column in new[] { x, y, z })
                foreach (var (id, value) in column)
                {
                    writer.Write(id);
                    writer.Write(value);
                }
                reference.WriteLine($"{name},{universe},{x.Length},{y.Length},{z.Length},{hits},{checksum}");
            }

            Write(scenario);
            if (scenario != "random") return;
            foreach (var column in new[] { x, y, z })
                Array.Sort(column, (left, right) => left.Id.CompareTo(right.Id));
            Write("sorted");
        }
    }

    public static bool TryIterations(string text, out int iterations) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out iterations)
        && iterations is >= 1 and <= 4096;

    public static (int Universe, Entry[] X, Entry[] Y, Entry[] Z) Read(string path)
    {
        using var reader = new BinaryReader(File.OpenRead(path));
        int universe = reader.ReadInt32();
        int a = reader.ReadInt32(), b = reader.ReadInt32(), c = reader.ReadInt32();
        if (universe is < 0 or > (1 << 21) || (uint)a > universe || (uint)b > universe || (uint)c > universe ||
            reader.BaseStream.Length != 16 + 8 * ((long)a + b + c))
            throw new InvalidDataException("条目数量与文件长度不符。");

        Entry[] ReadColumn(int count)
        {
            var entries = new Entry[count];
            var seen = new bool[universe];
            for (int i = 0; i < count; i++)
            {
                int id = reader.ReadInt32();
                if ((uint)id >= universe || seen[id])
                    throw new InvalidDataException($"无效或重复的实体 ID {id}");
                seen[id] = true;
                entries[i] = new Entry(id, reader.ReadInt32());
            }
            return entries;
        }

        return (universe, ReadColumn(a), ReadColumn(b), ReadColumn(c));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long Batch(int iterations, Func<long> query)
    {
        long sum = 0;
        for (int i = 0; i < iterations; i++) sum = unchecked(sum + query());
        return sum;
    }

    public static void Measure(string engine, long build, int hits, int iterations, Func<long> query)
    {
        for (int i = 0; i < 3; i++) Batch(iterations, query);

        var samples = new (long Ticks, long Sum)[15];
        for (int i = 0; i < samples.Length; i++)
        {
            long start = Stopwatch.GetTimestamp();
            long sum = Batch(iterations, query);
            samples[i] = (Stopwatch.GetTimestamp() - start, sum);
        }

        static long Ns(long ticks) => (long)Math.Round(ticks * 1e9 / Stopwatch.Frequency);
        for (int i = 0; i < samples.Length; i++)
            Console.WriteLine($"{engine},{Ns(build)},{hits},{i},{Ns(samples[i].Ticks)},{iterations},{samples[i].Sum}");
    }
}
