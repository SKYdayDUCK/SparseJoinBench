using System.Numerics;

namespace SparseJoin;

internal sealed class Mask
{
    private readonly Column[] required, any, excluded;
    private readonly IntersectionCache? cache;
    private readonly bool simd;
    private readonly ulong[] scratch, union;

    internal Mask(World world, Column[] required, Column[] any, Column[] excluded,
        IntersectionCache? cache, QueryOptions options)
    {
        this.required = cache == null ? required : required.Except(cache.Columns).ToArray();
        this.any = any;
        this.excluded = excluded;
        this.cache = cache;
        simd = options.Simd && Vector.IsHardwareAccelerated;
        scratch = world.PersistentBitmaps ? [] : new ulong[world.BlockSize / 64];
        union = any.Length == 0 ? [] : new ulong[world.BlockSize / 64];
    }

    internal void Validate() => cache?.Validate();

    internal void Fill(int block, Span<ulong> destination)
    {
        int first = 0;
        if (cache != null) cache.Read(block, simd).CopyTo(destination);
        else required[first++].Words(block, scratch, simd).CopyTo(destination);
        for (int i = first; i < required.Length; i++)
            And(destination, required[i].Words(block, scratch, simd), simd);

        if (any.Length != 0)
        {
            any[0].Words(block, scratch, simd).CopyTo(union);
            for (int i = 1; i < any.Length; i++)
            {
                var words = any[i].Words(block, scratch, simd);
                for (int w = 0; w < words.Length; w++) union[w] |= words[w];
            }
            And(destination, union, simd);
        }
        foreach (var column in excluded)
        {
            var words = column.Words(block, scratch, simd);
            for (int w = 0; w < words.Length; w++) destination[w] &= ~words[w];
        }
    }

    internal static void And(Span<ulong> target, ReadOnlySpan<ulong> words, bool simd)
    {
        int i = 0;
        if (simd)
        {
            for (; i <= words.Length - Vector<ulong>.Count; i += Vector<ulong>.Count)
            {
                var left = new Vector<ulong>(target[i..]);
                var right = new Vector<ulong>(words[i..]);
                (left & right).CopyTo(target[i..]);
            }
        }
        for (; i < words.Length; i++) target[i] &= words[i];
    }
}
