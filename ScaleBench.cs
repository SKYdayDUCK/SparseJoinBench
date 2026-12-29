using System.Diagnostics;

static class ScaleBench
{
    public static void Generate(string directory)
    {
        Directory.CreateDirectory(directory);
        using var reference = new StreamWriter(Path.Combine(directory, "reference.csv"));
        reference.WriteLine("scenario,universe,a,b,c,hits,checksum");
        GenerateSets(1 << 21, 7, 8, 9, "random");
        GenerateSets(1 << 20, 1, 4, 6, "small");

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
                using var writer = new BinaryWriter(File.Create(Path.Combine(directory, name + ".bin")));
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

    public static void Run(string path)
    {
        using var reader = new BinaryReader(File.OpenRead(path));
        int universe = reader.ReadInt32();
        int a = reader.ReadInt32(), b = reader.ReadInt32(), c = reader.ReadInt32();
        if (a < 0 || b < 0 || c < 0 || reader.BaseStream.Length != 16 + 8 * ((long)a + b + c))
            throw new InvalidDataException("条目数量与文件长度不符。");

        Entry[] ReadColumn(int count)
        {
            var entries = new Entry[count];
            for (int i = 0; i < count; i++)
                entries[i] = new Entry(reader.ReadInt32(), reader.ReadInt32());
            return entries;
        }

        Entry[] x = ReadColumn(a), y = ReadColumn(b), z = ReadColumn(c);
        long start = Stopwatch.GetTimestamp();
        var snapshot = new JoinSnapshot(universe, x, y, z);
        long build = Stopwatch.GetTimestamp() - start;
        for (int i = 0; i < 3; i++) snapshot.Query();

        var samples = new (long Ticks, long Sum)[15];
        for (int i = 0; i < samples.Length; i++)
        {
            start = Stopwatch.GetTimestamp();
            long sum = snapshot.Query();
            samples[i] = (Stopwatch.GetTimestamp() - start, sum);
        }

        static long Ns(long ticks) => (long)Math.Round(ticks * 1e9 / Stopwatch.Frequency);
        for (int i = 0; i < samples.Length; i++)
            Console.WriteLine($"SparseJoinBench,{Ns(build)},{snapshot.Count},{i},{Ns(samples[i].Ticks)},{samples[i].Sum}");
    }
}
