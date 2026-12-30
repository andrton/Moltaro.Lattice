namespace Moltaro.Lattice.Access;

/// <summary>
/// What an entity has to match in one index, for a search through another index of the same entity
/// type. Made by <see cref="ILatticeIndex{TEntity}.Condition"/> and given to a <c>Find</c> of
/// <see cref="ILatticeIndex{TEntity}"/>.
/// </summary>
/// <remarks>
/// A condition is an index and a key checked against it. It never changes, so it can be kept, given
/// to any number of searches and shared between threads, and it stays usable when a child loads the
/// database again. It belongs to the entity type and the database of its index: a search through an
/// index of another entity type or another database refuses it with <see cref="ArgumentException"/>.
/// </remarks>
/// <typeparam name="TEntity">The entity class, or <see cref="LatticeRecord"/>.</typeparam>
public sealed class LatticeIndexCondition<TEntity>
    where TEntity : class
{
    internal LatticeIndexCondition()
    {
    }
}
