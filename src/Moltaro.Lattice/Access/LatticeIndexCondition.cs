namespace Moltaro.Lattice.Access;

/// <summary>
/// One thing more that an entity has to match in a search: a key of an index, such as "the status is
/// new or paid" for a search of the orders of a region. Made by
/// <see cref="ILatticeIndex{TEntity}.Condition"/> and given to a <c>Find</c> of
/// <see cref="ILatticeIndex{TEntity}"/>.
/// </summary>
/// <remarks>
/// <code>
/// var newOrPaid = byStatus.Condition(IndexKey.In(["new", "paid"]));
/// var orders = byRegionAndCreated.Find(IndexKey.Equal("EU"), newOrPaid);
/// </code>
/// A condition is an index and a key checked against it. It never changes, so it can be kept, given
/// to any number of searches and shared between threads, and it stays usable when a child loads the
/// database again. It belongs to the entity type and the database of its index: a search through an
/// index of another entity type or another database refuses it with <see cref="ArgumentException"/>.
/// </remarks>
/// <typeparam name="TEntity">The entity class, or <see cref="LatticeRecord"/>.</typeparam>
public sealed class LatticeIndexCondition<TEntity>
    where TEntity : class
{
    internal LatticeIndexCondition(object owner, int place, in IndexKey key, int count)
    {
        Owner = owner;
        Place = place;
        Key = key;
        Count = count;
    }

    // Stands for the entity type of the one database that made the condition: the same object for every set of it, also once
    // a child has loaded the database again.
    internal object Owner { get; }

    // Which index of the entity type.
    internal int Place { get; }

    // Bound to the fields of the index. The values of a set are in the order of the index, the different ones first.
    internal IndexKey Key { get; }

    // How many different values the set has; 1 for a key without a set.
    internal int Count { get; }
}
