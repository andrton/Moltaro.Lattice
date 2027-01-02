using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Access;

/// <summary>
/// One secondary index of an entity type, selected by its name in the schema: finds
/// entities by the values of the indexed fields, alone or together with further conditions on
/// indexes, and reads the one entity that has a value in a unique index. Obtained from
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
/// indexed values for the whole search, in the order of the index or its reverse. Through an index over
/// the members of a collection it returns every entity that keeps one matching member for the whole
/// search. A search by the full key of a unique index, with no part null, returns at most one entity,
/// also when writes move the value while it runs. A search by leading parts or by a range that runs
/// while a batch exchanges values of a unique index may return two entities with one value, one
/// as it was before the batch and one as after.
/// </para>
/// <para>
/// To read the one entity that has a value in a unique index, use <see cref="Get"/>, <c>TryGet</c> or
/// <c>TryView</c>: they find it also while a batch moves the value to another entity, when a search may
/// not, see <see cref="Find(IndexKey)"/>. Use <c>Find</c> for everything that can match several entities,
/// and <see cref="Count(IndexKey)"/> to know only how many there are.
/// </para>
/// <para>
/// The order is the order of the index: by its first field, then by its second, and so on,
/// with the entities without a value in a field after those with one. In reverse it is the
/// exact mirror of that order, so the entities without a value come first there. Entities
/// with the same indexed values come in no particular order among themselves.
/// </para>
/// <para>
/// An index over the members of a collection has an entity at the place of each of its members. An entity
/// that matches by several of them comes once, at the first of them in the direction of the search, so
/// there the reverse is not the mirror of the index order.
/// </para>
/// <para>
/// Every search and every read answers from what this node has, and at once, except while a child
/// loads the database again (below). <see cref="Find(IndexKey)"/> produces the matches as they are
/// enumerated; <see cref="Find(IndexKey, LatticeFindOptions)"/> returns them together, in either
/// direction and with paging. Each has a form that takes further conditions. To search on any node
/// what an earlier write left, wait for its position once with
/// <see cref="ILatticeDatabase.WaitForPositionAsync"/>.
/// </para>
/// <para>
/// The object is safe to keep and to share between threads. It stays usable when a child loads the
/// database again. A search that began before such a load never goes on over the new data: it fails with
/// <see cref="LatticeErrorEnum.Unavailable"/>, a lazy one at its next step. A search or a read that begins
/// during the load waits for its end, as <see cref="LatticeDatabaseOptions.ReloadReadTimeout"/> says.
/// </para>
/// </remarks>
/// <typeparam name="TEntity">The entity class, or <see cref="LatticeRecord"/>.</typeparam>
public interface ILatticeIndex<TEntity>
    where TEntity : class
{
    /// <summary>The index as declared in the schema.</summary>
    LatticeIndex Definition { get; }

    /// <summary>
    /// Makes a condition of this index, such as "the status is new or paid", for a search through any
    /// index of the entity type, this one included:
    /// <see cref="Find(IndexKey, ReadOnlySpan{LatticeIndexCondition{TEntity}})"/>. Nothing is searched here.
    /// </summary>
    /// <param name="key">What an entity has to match: any key that <c>Find</c> takes.</param>
    /// <returns>A condition that can be kept and used for any number of searches.</returns>
    /// <exception cref="ArgumentException">
    /// The index cannot serve the key, or the key is the default of <see cref="IndexKey"/>, which
    /// is no key.
    /// </exception>
    LatticeIndexCondition<TEntity> Condition(IndexKey key);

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
    /// <para>
    /// While a batch moves a value of a unique index from one entity to another, the search may find
    /// neither the old owner nor the new one. To read the one entity that has the value, use
    /// <see cref="Get"/>, which finds one of them.
    /// </para>
    /// <para>
    /// It is the same when a batch moves a member, such as a barcode, from the collection of one entity to
    /// that of another: search once more before answering that nobody has it.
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
    /// <remarks>
    /// The search is not a snapshot, and <see cref="Get"/> is the way to read the one entity that has a
    /// value in a unique index, as <see cref="Find(IndexKey)"/> says.
    /// </remarks>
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

    /// <summary>
    /// Finds the entities that match the key and every condition in what this node has now, in the
    /// order of this index. The matches are produced as they are enumerated.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The search looks at every match of its own key and copies only what matches everything. So
    /// call it on the index with the fewest matches, or on the one whose order is needed. An index
    /// added only to be used as a condition does not reduce the number of entities the search looks
    /// at. When the key and a condition each match many entities but few match both, declare one index
    /// over the fields of both.
    /// </para>
    /// <para>
    /// On an index over the members of a collection the search looks through the members of each candidate
    /// until one matches, for its own key and for every condition. An entity that a condition rejected is
    /// not remembered, so its conditions may be asked again at each further match of it. Of two such indexes
    /// with equally few matches, call it on the one over the longer collection. The key and a condition may
    /// be met by two members or by the same one.
    /// </para>
    /// <para>
    /// Every entity returned matches the key and every condition in the state it is returned in, and
    /// is returned once. The search is not a snapshot, as <see cref="Find(IndexKey)"/> says. It returns
    /// every entity that keeps its values, or one matching member, in this index and matches the conditions
    /// for the whole search. An entity that a write moves from one value of a set to another meanwhile may be missed.
    /// </para>
    /// <para>
    /// <see cref="LatticeDatabaseOptions.ReadMemoryLimit"/> applies from the first step on, so an answer of
    /// one entity counts too. The values of the sets in the conditions count as those in the key do. A match
    /// of the key that a condition rejects takes no memory.
    /// </para>
    /// </remarks>
    /// <param name="key">What to look for in this index.</param>
    /// <param name="conditions">
    /// What else an entity has to match, made by <see cref="Condition"/> of any index of the same entity
    /// type and database. One index may be named more than once, and the number has no limit. With none,
    /// this is <see cref="Find(IndexKey)"/>.
    /// </param>
    /// <exception cref="ArgumentException">
    /// As for <see cref="Find(IndexKey)"/>; or a condition is <see langword="null"/>, or it was made by an
    /// index of another entity type or another database.
    /// </exception>
    /// <exception cref="LatticeException">As for <see cref="Find(IndexKey)"/>.</exception>
    /// <exception cref="ObjectDisposedException">As for <see cref="Find(IndexKey)"/>.</exception>
    // So that new() { Limit = 1 } or a bare null after the key means the options and not a condition.
    [OverloadResolutionPriority(-1)]
    IEnumerable<TEntity> Find(IndexKey key, params ReadOnlySpan<LatticeIndexCondition<TEntity>> conditions);

    /// <summary>
    /// Finds the entities that match the key and every condition in what this node has now, as the
    /// options say: in the order of this index or its reverse, all of them or a part.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="LatticeFindOptions.Offset"/>, <see cref="LatticeFindOptions.Limit"/> and
    /// <see cref="LatticeFindResult{TEntity}.HasMore"/> count only the entities that match everything.
    /// With a Limit the search stops when the page is full and it knows whether another match follows.
    /// When the conditions reject most matches of the key, it may look at many entities to fill a small
    /// page.
    /// </para>
    /// <para>
    /// What else the search costs and what it promises is said at
    /// <see cref="Find(IndexKey, ReadOnlySpan{LatticeIndexCondition{TEntity}})"/>.
    /// </para>
    /// </remarks>
    /// <param name="key">What to look for in this index.</param>
    /// <param name="options">Direction and paging of the search.</param>
    /// <param name="conditions">
    /// What else an entity has to match, made by <see cref="Condition"/> of any index of the same entity
    /// type and database. One index may be named more than once, and the number has no limit. With none,
    /// this is <see cref="Find(IndexKey, LatticeFindOptions)"/>.
    /// </param>
    /// <returns>The matches, and whether more follow.</returns>
    /// <exception cref="ArgumentNullException">The options are <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// As for <see cref="Find(IndexKey, LatticeFindOptions)"/>; or a condition is <see langword="null"/>,
    /// or it was made by an index of another entity type or another database.
    /// </exception>
    /// <exception cref="LatticeException">As for <see cref="Find(IndexKey, LatticeFindOptions)"/>.</exception>
    /// <exception cref="ObjectDisposedException">The database was closed.</exception>
    LatticeFindResult<TEntity> Find(IndexKey key, LatticeFindOptions options, params ReadOnlySpan<LatticeIndexCondition<TEntity>> conditions);

    /// <summary>
    /// Counts the entities that match the key in what this node has now: as many as <c>Find</c> returns for
    /// the same key, each once, also one that matches by several members of its collection. It copies none.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The count is not a snapshot, as a search is none. It counts every entity that keeps its indexed
    /// values, or one matching member, for the whole call, and none twice; an entity written meanwhile may be
    /// counted or not. So a count and a page read one after the other may differ.
    /// </para>
    /// <para>
    /// It looks at every match, as a search to the end does, so it takes the longer the more there are. To
    /// show "more than 1,000", search with an <see cref="LatticeFindOptions.Offset"/> of 1,000 and a
    /// <see cref="LatticeFindOptions.Limit"/> of 1 instead: an entity comes when there are more.
    /// </para>
    /// <para>
    /// <see cref="LatticeDatabaseOptions.ReadMemoryLimit"/> counts the keys it remembers so that no entity
    /// counts twice, and <see cref="LatticeDatabaseOptions.ReadTimeLimit"/> the time its own work takes, not a
    /// wait for a child that loads the database again.
    /// </para>
    /// </remarks>
    /// <param name="key">What to look for: any key that <c>Find</c> takes.</param>
    /// <returns>How many entities match; 0 when none does.</returns>
    /// <exception cref="ArgumentException">
    /// The index cannot serve the key, or the key is the default of <see cref="IndexKey"/>, which
    /// is no key.
    /// </exception>
    /// <exception cref="LatticeException">
    /// <see cref="LatticeErrorEnum.ReadLimitExceeded"/>: the count would have exceeded a read limit of the
    /// options, which <see cref="LatticeException.Limit"/> names; it returns nothing.
    /// <see cref="LatticeErrorEnum.Unavailable"/>: the child began to load the database again during the
    /// count, or the count began during such a load, and the load took longer than
    /// <see cref="LatticeDatabaseOptions.ReloadReadTimeout"/>.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The database was closed.</exception>
    int Count(IndexKey key);

    /// <summary>
    /// Counts the entities that match the key and every condition in what this node has now: as many as
    /// <c>Find</c> returns for the same key and conditions, each once. It copies none.
    /// </summary>
    /// <remarks>
    /// The count looks at every match of its own key, so call it on the index with the fewest matches. What
    /// else it costs and what it promises is said at <see cref="Count(IndexKey)"/>; what a condition costs, at
    /// <see cref="Find(IndexKey, ReadOnlySpan{LatticeIndexCondition{TEntity}})"/>.
    /// </remarks>
    /// <param name="key">What to look for in this index: any key that <c>Find</c> takes.</param>
    /// <param name="conditions">
    /// What else an entity has to match, made by <see cref="Condition"/> of any index of the same entity
    /// type and database. One index may be named more than once, and the number has no limit. With none,
    /// this is <see cref="Count(IndexKey)"/>.
    /// </param>
    /// <returns>How many entities match; 0 when none does.</returns>
    /// <exception cref="ArgumentException">
    /// As for <see cref="Count(IndexKey)"/>; or a condition is <see langword="null"/>, or it was made by an
    /// index of another entity type or another database.
    /// </exception>
    /// <exception cref="LatticeException">As for <see cref="Count(IndexKey)"/>.</exception>
    /// <exception cref="ObjectDisposedException">The database was closed.</exception>
    int Count(IndexKey key, params ReadOnlySpan<LatticeIndexCondition<TEntity>> conditions);

    /// <summary>
    /// Reads the one entity that has these values in the fields of this unique index from what this
    /// node has now, as a set reads an entity by its primary key.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The key gives a value to every field of the index. A <see langword="null"/> is refused, because a
    /// unique index lets any number of entities have no value; use <c>Find</c> for those. Neither
    /// <see cref="LatticeDatabaseOptions.ReadMemoryLimit"/> nor
    /// <see cref="LatticeDatabaseOptions.ReadTimeLimit"/> applies.
    /// </para>
    /// <para>
    /// <see langword="null"/> means that at some moment during the call no entity on this node had the
    /// value. So while a batch moves the value from one entity to another, the read returns one of the
    /// two, never <see langword="null"/>. A child may not have applied a recent write yet: wait for its
    /// position first (<see cref="ILatticeDatabase.WaitForPositionAsync"/>).
    /// </para>
    /// </remarks>
    /// <param name="key">A value for every field of the index.</param>
    /// <returns>
    /// An owned copy of the entity; <see langword="null"/> when no entity has this value.
    /// </returns>
    /// <exception cref="ArgumentException">
    /// The index cannot serve the key, or more than one entity could match it: the index is not unique, or
    /// the key leaves out a field or has a <see langword="null"/>, a set of values, a range or the beginning of
    /// a text.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The database was closed.</exception>
    /// <exception cref="LatticeException">
    /// <see cref="LatticeErrorEnum.Unavailable"/>: the database cannot serve the read, or the read began
    /// while a child loads the database again, and the load took longer than
    /// <see cref="LatticeDatabaseOptions.ReloadReadTimeout"/>.
    /// </exception>
    TEntity? Get(IndexKey key);

    /// <summary>
    /// Reads the one entity that has these values in the fields of this unique index from what this
    /// node has now, as <see cref="Get"/> does.
    /// </summary>
    /// <param name="key">A value for every field of the index.</param>
    /// <param name="entity">An owned copy of the entity, when found.</param>
    /// <returns><see langword="true"/> when an entity has this value.</returns>
    /// <exception cref="ArgumentException">
    /// The index cannot serve the key, or more than one entity could match it, as <see cref="Get"/> says.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The database was closed.</exception>
    /// <exception cref="LatticeException">
    /// <see cref="LatticeErrorEnum.Unavailable"/>: the database cannot serve the read, or the read began
    /// while a child loads the database again, and the load took longer than
    /// <see cref="LatticeDatabaseOptions.ReloadReadTimeout"/>.
    /// </exception>
    bool TryGet(IndexKey key, [MaybeNullWhen(false)] out TEntity entity);

    /// <summary>
    /// Reads the one entity that has these values in the fields of this unique index, together with its
    /// revision, from what this node has now, as <see cref="Get"/> does.
    /// </summary>
    /// <remarks>
    /// The revision is what a partial update takes as its expected revision. On an entity type with a
    /// version it is the revision the version of the returned entity shows.
    /// </remarks>
    /// <param name="key">A value for every field of the index.</param>
    /// <param name="entity">An owned copy of the entity, when found.</param>
    /// <param name="revision">The revision of exactly the returned state, when found.</param>
    /// <returns><see langword="true"/> when an entity has this value.</returns>
    /// <exception cref="ArgumentException">
    /// The index cannot serve the key, or more than one entity could match it, as <see cref="Get"/> says.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The database was closed.</exception>
    /// <exception cref="LatticeException">
    /// <see cref="LatticeErrorEnum.Unavailable"/>: the database cannot serve the read, or the read began
    /// while a child loads the database again, and the load took longer than
    /// <see cref="LatticeDatabaseOptions.ReloadReadTimeout"/>.
    /// </exception>
    bool TryGet(IndexKey key, [MaybeNullWhen(false)] out TEntity entity, out LatticeRevision revision);

    /// <summary>
    /// Runs a short synchronous viewer in place over one state of the one entity that has these values in
    /// the fields of this unique index, when there is one.
    /// </summary>
    /// <remarks>
    /// The entity is found as <see cref="Get"/> finds it. The viewer follows the rules of
    /// <see cref="ILatticeSet.TryView{TKey, TResult}"/>.
    /// </remarks>
    /// <typeparam name="TView">The generated view of the entity class, or <see cref="LatticeRecordView"/> by name.</typeparam>
    /// <typeparam name="TResult">The type of result, independent of the view's lifetime.</typeparam>
    /// <param name="key">A value for every field of the index.</param>
    /// <param name="viewer">Called once with the protected view when an entity has this value.</param>
    /// <param name="result">The viewer's result on a hit, or its type's default on a miss.</param>
    /// <returns>Whether an entity has this value. The viewer is skipped when none has.</returns>
    /// <exception cref="ArgumentNullException">The viewer is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// The index cannot serve the key, or more than one entity could match it, as <see cref="Get"/> says.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The database was closed.</exception>
    /// <exception cref="LatticeException">
    /// As for <see cref="Get"/>, and <see cref="LatticeErrorEnum.BindingFailed"/> if a field of a generated
    /// view disagrees with the schema. The viewer is skipped.
    /// </exception>
    bool TryView<TView, TResult>(IndexKey key, LatticeViewFunc<TView, TResult> viewer, [MaybeNullWhen(false)] out TResult result)
        where TView : ILatticeEntityView<TView, TEntity>, allows ref struct;

    /// <summary>
    /// Runs a short synchronous viewer with caller-supplied state in place over the one entity that has
    /// these values in the fields of this unique index. The rules of <see cref="TryView{TView, TResult}"/> apply.
    /// </summary>
    /// <typeparam name="TView">The generated view of the entity class, or <see cref="LatticeRecordView"/> by name.</typeparam>
    /// <typeparam name="TState">The type of state supplied to the viewer.</typeparam>
    /// <typeparam name="TResult">The type of result, independent of the view's lifetime.</typeparam>
    /// <param name="key">A value for every field of the index.</param>
    /// <param name="state">State supplied unchanged to the viewer.</param>
    /// <param name="viewer">Called once with the protected view and state when an entity has this value.</param>
    /// <param name="result">The viewer's result on a hit, or its type's default on a miss.</param>
    /// <returns>Whether an entity has this value. The viewer is skipped when none has.</returns>
    /// <exception cref="ArgumentNullException">The viewer is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// The index cannot serve the key, or more than one entity could match it, as <see cref="Get"/> says.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The database was closed.</exception>
    /// <exception cref="LatticeException">
    /// As for <see cref="Get"/>, and <see cref="LatticeErrorEnum.BindingFailed"/> if a field of a generated
    /// view disagrees with the schema. The viewer is skipped.
    /// </exception>
    bool TryView<TView, TState, TResult>(IndexKey key, TState state, LatticeViewFunc<TView, TState, TResult> viewer, [MaybeNullWhen(false)] out TResult result)
        where TView : ILatticeEntityView<TView, TEntity>, allows ref struct;
}
