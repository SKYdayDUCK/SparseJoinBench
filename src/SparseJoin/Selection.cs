namespace SparseJoin;

/// <summary>可复用的查询构造器。各方法遵循世界的同步模式，每次构建均冻结当前列选择。</summary>
public sealed class Selection
{
    private readonly World world;
    private readonly Column[] required;
    private Column[] any = [];
    private Column[] excluded = [];
    private Column[] projected;
    private IntersectionCache? cache;

    internal Selection(World world, Column[] required)
    {
        this.world = world;
        this.required = required;
        projected = required;
    }

    private Column[] AppendFilter(Column[] current, Column[] fields)
    {
        fields = world.FreezeColumns(fields);
        foreach (var field in fields)
            if (required.Contains(field) || any.Contains(field) || excluded.Contains(field))
                throw new ArgumentException("同一列不能重复参与筛选。", nameof(fields));
        return current.Length == 0 ? fields : [.. current, .. fields];
    }

    /// <summary>追加可选列，所有可选列中至少须具有一列。</summary>
    public Selection Any(params Column[] choices)
    {
        using var guard = world.Enter();
        any = AppendFilter(any, choices);
        return this;
    }

    /// <summary>追加排除列，命中任一排除列的实体均不返回。</summary>
    public Selection Exclude(params Column[] excluded)
    {
        using var guard = world.Enter();
        this.excluded = AppendFilter(this.excluded, excluded);
        return this;
    }

    /// <summary>将投影替换为必需列的子集。默认投影全部必需列，空参数只保留实体身份。</summary>
    public Selection Project(params Column[] fields)
    {
        using var guard = world.Enter();
        fields = world.FreezeColumns(fields, allowEmpty: true);
        foreach (var field in fields)
            if (!required.Contains(field)) throw new ArgumentException("只能投影必需列。", nameof(fields));
        projected = fields;
        return this;
    }

    /// <summary>指定由调用者管理的缓存，其列必须全部属于必需列。</summary>
    public Selection Use(IntersectionCache cache)
    {
        ArgumentNullException.ThrowIfNull(cache);
        if (cache.Identity != world.Identity) throw new ArgumentException("缓存不属于本世界。", nameof(cache));
        using var guard = world.Enter();
        cache.Validate();
        foreach (var member in cache.Columns)
            if (!required.Contains(member)) throw new ArgumentException("缓存列必须属于必需列。", nameof(cache));
        this.cache = cache;
        return this;
    }

    /// <summary>冻结当前筛选条件，构建增量计数器。投影不影响计数，simd 控制位图合并。</summary>
    public MatchCounter BuildCounter(bool simd = true)
    {
        using var guard = world.Enter();
        return new MatchCounter(world, required, any, excluded, cache, simd);
    }

    /// <summary>构建独立查询，后续修改构造器不会改变已构建的查询。</summary>
    public Query Build(QueryOptions? options = null)
    {
        using var guard = world.Enter();
        cache?.Validate();
        // 构造器只会替换数组，绝不改写已经交给查询的元素。
        return new Query(world, required, any, excluded, projected, cache, options ?? new QueryOptions());
    }
}
