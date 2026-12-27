using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Access;

/// <summary>
/// One secondary index of an entity type, selected by its name in the schema: finds
/// entities by the values of the indexed fields. Obtained from
/// <see cref="ILatticeSet{TEntity}.Index"/> or <see cref="ILatticeSet.Index"/>; the same
/// interface serves entity classes and records.
/// </summary>
/// <remarks>
/// <para>
/// The application chooses the index; nothing is chosen for it and nothing falls back to
/// reading every entity. An index answers what its declaration allows, see
/// <see cref="LatticeIndex"/> and <see cref="IndexKey"/>; anything else is an
/// <see cref="ArgumentException"/>.
/// </para>
/// <para>
/// An index is always in step with the entities on the same node: a write and its index
/// changes become visible together. Like every read, a search returns owned copies and is
/// not a snapshot: entities written while it runs may or may not be included. A search
/// returns an entity at most once, also one that is deleted and created again while it runs
/// or whose indexed values move it ahead of the search, and every entity that keeps its
/// indexed values for the whole search, in the order of the index or its reverse. A search
/// by the full key of a unique index, with no part null, returns at most one entity, also
/// when writes move the value while it runs. A search by leading parts or by a range that runs
/// while a batch exchanges values of a unique index may return two entities with one value, one
/// as it was before the batch and one as after.
/// </para>
/// <para>
/// The order is the order of the index: by its first field, then by its second, and so on,
/// with the entities without a value in a field after those with one. In reverse it is the
/// exact mirror of that order, so the entities without a value come first there. Entities
/// with the same indexed values come in no particular order among themselves.
/// </para>
/// <para>
/// Both forms answer from what this node has, and at once, except while a child loads the database
/// again (below). <see cref="Find(IndexKey)"/> produces the matches as they are enumerated;
/// <see cref="Find(IndexKey, LatticeFindOptions)"/> returns them together, in either direction and
/// with paging. To search on any node what an earlier write left, wait for its position once with
/// <see cref="ILatticeDatabase.WaitForPositionAsync"/>.
/// </para>
/// <para>
/// The object is safe to keep and to share between threads. It stays usable when a child loads the
/// database again. A search that began before such a load never goes on over the new data: it fails with
/// <see cref="LatticeErrorEnum.Unavailable"/>, a lazy one at its next step. A search that begins during
/// the load waits for its end, as <see cref="LatticeDatabaseOptions.ReloadReadTimeout"/> says.
/// </para>
/// </remarks>
/// <typeparam name="TEntity">The entity class, or <see cref="LatticeRecord"/>.</typeparam>
public interface ILatticeIndex<TEntity>
    where TEntity : class
{
    /// <summary>The index as declared in the schema.</summary>
    LatticeIndex Definition { get; }

    /// <summary>
    /// Finds the entities that match the key in what this node has now, in the index order.
    /// The matches are produced as they are enumerated.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The search is not a snapshot: an entity written into the key while the matches are
    /// enumerated may be missing from them, even when that write completed before the
    /// enumeration ended.
    /// </para>
    /// </remarks>
    /// <param name="key">What to look for.</param>
    /// <exception cref="ArgumentException">
    /// The index cannot serve the key, or the key is the default of <see cref="IndexKey"/>, which
    /// is no key.
    /// </exception>
    /// <exception cref="LatticeException">
    /// <see cref="LatticeErrorEnum.ReadLimitExceeded"/>: the step would have exceeded a read
    /// limit of the options, which <see cref="LatticeException.Limit"/> names, as
    /// <see cref="LatticeDatabaseOptions.ReadMemoryLimit"/> and
    /// <see cref="LatticeDatabaseOptions.ReadTimeLimit"/> state. The entities returned before stay
    /// valid; every further step fails with the same error.
    /// <see cref="LatticeErrorEnum.Unavailable"/>: the child has begun to load the database again since
    /// the enumeration of the matches began, or the enumeration of the matches began during such a
    /// load, and the load took longer than <see cref="LatticeDatabaseOptions.ReloadReadTimeout"/>.
    /// </exception>
    /// <exception cref="ObjectDisposedException">
    /// The database was closed: thrown by the step of the enumeration that meets the close, and by
    /// every step after it.
    /// </exception>
    IEnumerable<TEntity> Find(IndexKey key);

    /// <summary>
    /// Finds the entities that match the key in what this node has now, as the options say: in
    /// the index order or its reverse, all of them or a part. Returns every match it was asked
    /// for.
    /// </summary>
    /// <param name="key">What to look for.</param>
    /// <param name="options">Direction and paging of the search.</param>
    /// <returns>The matches, and whether more follow.</returns>
    /// <exception cref="ArgumentNullException">The options are <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// The index cannot serve the key, or the key is the default of <see cref="IndexKey"/>, which
    /// is no key.
    /// </exception>
    /// <exception cref="LatticeException">
    /// <see cref="LatticeErrorEnum.ReadLimitExceeded"/>: the search would have exceeded a read
    /// limit of the options, which <see cref="LatticeException.Limit"/> names; it returns nothing.
    /// <see cref="LatticeErrorEnum.Unavailable"/>: the child began to load the database again during the
    /// search, or the search began during such a load, and the load took longer than
    /// <see cref="LatticeDatabaseOptions.ReloadReadTimeout"/>.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The database was closed.</exception>
    LatticeFindResult<TEntity> Find(IndexKey key, LatticeFindOptions options);
}
