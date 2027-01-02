using Moltaro.Lattice.Access;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.TestSupport.Indexes.EveryType;

namespace Moltaro.Lattice.TestSupport.Indexes.CollectionMembers;

// Writes and searches the shelves of one member type through the class, and makes their records, for a test that runs over
// every type without naming it.
internal abstract class ShelfAccess(EveryField member)
{
    // The field of EveryEntity whose values the members are.
    public EveryField Member { get; } = member;

    public IReadOnlyList<ShelfIndex> Indexes { get; } = ShelfSchema.IndexesOf(member);

    public abstract Type Shelf { get; }

    public abstract Type Line { get; }

    public abstract Type Inner { get; }

    public abstract Type Box { get; }

    public static ShelfAccess Of(string member)
    {
        var nullable = typeof(EveryEntity<long>).GetProperty(member)!.PropertyType;
        var access = typeof(ShelfAccess<,>).MakeGenericType(Nullable.GetUnderlyingType(nullable) ?? nullable, nullable);

        return (ShelfAccess)Activator.CreateInstance(access, ShelfSchema.MemberTypes.Single(field => field.Name == member))!;
    }

    public LatticeSchema Compile(string encoding) => ShelfSchema.Compile(this, encoding, Indexes);

    public ShelfIndex Index(string name) => Indexes.Single(index => index.Name == name);

    public abstract Task InsertAsync(ILatticeDatabase database, ShelfRow shelf);

    public abstract Task ReplaceAsync(ILatticeDatabase database, ShelfRow shelf);

    public abstract LatticeRecord ToRecord(LatticeSchema schema, ShelfRow shelf);

    // The ids a search finds through the class, one by one without options, and whether it has more.
    public abstract (List<long> Ids, bool HasMore) Find(ILatticeDatabase database, LatticeFindOptions? options, (string Index, IndexKey Key) search,
        IReadOnlyList<(string Index, IndexKey Key)> conditions);

    public static (List<long> Ids, bool HasMore) FindByName(ILatticeDatabase database, LatticeFindOptions? options, (string Index, IndexKey Key) search,
        IReadOnlyList<(string Index, IndexKey Key)> conditions) =>
        Find(database.Set("Shelf").Index, record => record.Get<long>("Id"), options, search, conditions);

    public abstract int Count(ILatticeDatabase database, (string Index, IndexKey Key) search, IReadOnlyList<(string Index, IndexKey Key)> conditions);

    public static int CountByName(ILatticeDatabase database, (string Index, IndexKey Key) search, IReadOnlyList<(string Index, IndexKey Key)> conditions) =>
        Count(database.Set("Shelf").Index, search, conditions);

    protected static int Count<TEntity>(Func<string, ILatticeIndex<TEntity>> indexes, (string Index, IndexKey Key) search, IReadOnlyList<(string Index, IndexKey Key)> conditions)
        where TEntity : class =>
        EveryAnswer.Count(indexes(search.Index), search.Key, [.. conditions.Select(condition => indexes(condition.Index).Condition(condition.Key))]);

    protected static (List<long> Ids, bool HasMore) Find<TEntity>(Func<string, ILatticeIndex<TEntity>> indexes, Func<TEntity, long> idOf, LatticeFindOptions? options,
        (string Index, IndexKey Key) search, IReadOnlyList<(string Index, IndexKey Key)> conditions)
        where TEntity : class
    {
        LatticeIndexCondition<TEntity>[] others = [.. conditions.Select(condition => indexes(condition.Index).Condition(condition.Key))];

        if (options is null)
        {
            return ([.. EveryAnswer.Find(indexes(search.Index), search.Key, others).Select(idOf)], false);
        }

        var page = EveryAnswer.Find(indexes(search.Index), search.Key, options, others);

        return ([.. page.Items.Select(idOf)], page.HasMore);
    }
}
