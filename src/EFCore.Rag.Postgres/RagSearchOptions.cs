using System.Linq.Expressions;

namespace EFCore.Rag.Postgres;

/// <summary>
/// Options for one search.
/// </summary>
/// <typeparam name="TEntity">The entity type that is searched.</typeparam>
public sealed class RagSearchOptions<TEntity>
    where TEntity : class
{
    private int _count = 5;

    /// <summary>
    /// The largest number of hits. Defaults to 5, and must be at least 1. A very selective filter can give fewer,
    /// because pgvector stops an index scan after 20,000 tuples by default.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is below 1.</exception>
    public int Count
    {
        get => _count;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            _count = value;
        }
    }

    /// <summary>
    /// The lowest <see cref="RagSearchHit.Score"/> to return. Without it, all hits are returned.
    /// </summary>
    public double? MinimumScore { get; set; }

    /// <summary>
    /// A condition on the source entity, added to its query filters. It must not use <c>IgnoreQueryFilters</c>:
    /// a search whose compiled query does is rejected. EF Core may run a subquery of the filter separately. It is then
    /// not checked: it cannot add rows to the hits, but it can reveal whether other rows exist.
    /// </summary>
    public Expression<Func<TEntity, bool>>? Filter { get; set; }
}