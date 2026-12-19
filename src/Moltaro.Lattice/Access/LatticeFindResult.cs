namespace Moltaro.Lattice.Access;

/// <summary>
/// The result of an index search with options: the matching entities and whether more follow.
/// "Nothing found" is a result too.
/// </summary>
/// <typeparam name="TEntity">The entity class, or <see cref="LatticeRecord"/>.</typeparam>
public readonly struct LatticeFindResult<TEntity>
    where TEntity : class
{
    internal LatticeFindResult(IReadOnlyList<TEntity> items, bool hasMore)
    {
        Items = items;
        HasMore = hasMore;
    }

    /// <summary>
    /// Owned copies of the matching entities, in the requested order. Entities with the
    /// same indexed values come in no particular order among themselves.
    /// </summary>
    public IReadOnlyList<TEntity> Items { get; }

    /// <summary>
    /// Whether more matches follow the returned ones; possible only when a limit was set.
    /// </summary>
    public bool HasMore { get; }
}
