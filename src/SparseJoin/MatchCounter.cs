using System.Numerics;

namespace SparseJoin;

/// <summary>遵循世界同步模式的分块匹配计数器。不复制组件值，不发布快照。绑定的交集缓存由调用者管理。</summary>
public sealed class MatchCounter
{
    private readonly World world;
    private readonly Column[] filters;
    private readonly Mask mask;
    private readonly ulong[] words;
    private readonly int[] counts;
    private long version = -1;
    private int total, lastRecomputedBlocks;

    internal MatchCounter(World world, Column[] required, Column[] any, Column[] excluded,
        IntersectionCache? cache, bool simd)
    {
        cache?.Validate();
        this.world = world;
        filters = [.. required, .. any, .. excluded];
        mask = new Mask(world, required, any, excluded, cache, new QueryOptions { Simd = simd });
        words = new ulong[world.BlockSize / 64];
        counts = new int[world.BlockCount];
    }

    /// <summary>最近一次计数实际重新计算的块数。首次计数前或清空后为零。</summary>
    public int LastRecomputedBlocks { get { using var guard = world.Enter(); return lastRecomputedBlocks; } }

    /// <summary>
    /// 同一世界版本直接返回总数。版本变化时仅重新计算筛选列成员发生变化的块。
    /// 即使世界未变化，绑定的交集缓存已释放时也会抛出异常。
    /// </summary>
    public int CountMatches()
    {
        using var guard = world.Enter();
        mask.Validate();
        lastRecomputedBlocks = 0;
        if (version == world.Version) return total;
        Span<int> candidates = stackalloc int[Math.Min(World.LogCapacity, counts.Length)];
        bool local = world.TryGetChangedBlocks(version, candidates, out int length);
        for (int i = 0; i < (local ? length : counts.Length); i++)
        {
            int block = local ? candidates[i] : i;
            if (!Changed(block)) continue;
            mask.Fill(block, words);
            int count = 0;
            foreach (ulong word in words) count += BitOperations.PopCount(word);
            total += count - counts[block];
            counts[block] = count;
            lastRecomputedBlocks++;
        }
        version = world.Version;
        return total;
    }

    private bool Changed(int block)
    {
        foreach (var column in filters)
            if (column.MembershipStamps[block] > version) return true;
        return false;
    }

    /// <summary>仅清空本计数器的结果，保留外部交集缓存。下次计数将重算所有块。</summary>
    public void Clear()
    {
        using var guard = world.Enter();
        Array.Clear(counts);
        total = 0;
        lastRecomputedBlocks = 0;
        version = -1;
    }
}
