using Moltaro.Lattice.TestSupport.Indexes;

namespace Moltaro.Lattice.Tests.Indexes.SeveralIndexes;

// What is asked of one index of Numbered, as the key of a search or of a condition, and as the model of that index answers it.
internal sealed record NumberedSearch(string Index, ModelSearch Asked)
{
    private static readonly IndexModel Model = new(IndexModel.ByValue);

    public static NumberedSearch All(string index) => new(index, new ModelSearch([], null, null, Reverse: false));

    public static NumberedSearch Equal(string index, object? value) => new(index, new ModelSearch([value], null, null, Reverse: false));

    public static NumberedSearch In(string index, params object?[] values) => new(index, new ModelSearch([new ModelSet(values)], null, null, Reverse: false));

    public static NumberedSearch Range(string index, RangeEnd? from, RangeEnd? to) => new(index, new ModelSearch([], from, to, Reverse: false));

    public IndexKey Key()
    {
        var key = Asked.Leading switch
        {
            [] => IndexKey.All,
            [ModelSet set] => IndexKey.In<object?>([.. set.Values]),
            _ => IndexKey.Equal(Asked.Leading[0]),
        };

        return Asked.HasRange ? key.Range(Asked.From?.Bound(), Asked.To?.Bound()) : key;
    }

    // Holds the answers of the database to this search with the conditions, by name and through the class, lazily and page by
    // page in both directions, and its count, against those of the models of the indexes over the rows.
    public void Expect(ILatticeDatabase database, IReadOnlyList<Numbered> rows, IReadOnlyList<NumberedSearch> conditions, params ReadOnlySpan<(int Offset, int? Limit)> pages)
    {
        var what = $"{this}{string.Concat(conditions.Select(condition => $" and {condition}"))}";
        List<ModelEntry> left = [.. rows.Where(row => conditions.All(condition => condition.Matches(row))).Select(EntryOf)];

        Expect(what, database.Set<Numbered>().Index, EntryOf, left, conditions, pages);
        Expect($"{what} by name", database.Set("Numbered").Index, EntryOf, left, conditions, pages);
    }

    public override string ToString() => $"{Index} {Asked}";

    private void Expect<TEntity>(string what, Func<string, ILatticeIndex<TEntity>> index, Func<TEntity, ModelEntry> entryOf, List<ModelEntry> left,
        IReadOnlyList<NumberedSearch> conditions, ReadOnlySpan<(int Offset, int? Limit)> pages)
        where TEntity : class
    {
        LatticeIndexCondition<TEntity>[] made = [.. conditions.Select(condition => index(condition.Index).Condition(condition.Key()))];

        Model.Expect(what, Model.Answer(left, Asked), [.. index(Index).Find(Key(), made).Select(entryOf)]);

        if (BeginningsAndCounts.AreBuilt)
        {
            Assert.True(index(Index).Count(Key(), made) == Model.Answer(left, Asked).Count, $"{what} counted another number than {Model.Answer(left, Asked).Count}.");
        }

        foreach (var reverse in new[] { false, true })
        {
            var asked = Asked with { Reverse = reverse };
            var all = Model.Answer(left, asked);

            foreach (var (offset, limit) in pages)
            {
                var found = index(Index).Find(Key(), new LatticeFindOptions { Reverse = reverse, Offset = offset, Limit = limit }, made);

                Model.ExpectPage($"{what}{(reverse ? " in reverse" : "")}", all, offset, limit, [.. found.Items.Select(entryOf)]);
                Assert.True(found.HasMore == (limit is { } most && offset + most < all.Count),
                    $"{what}{(reverse ? " in reverse" : "")} after {offset} with a limit of {limit} says {found.HasMore} for more, with {all.Count} matches.");
            }
        }
    }

    private bool Matches(Numbered row) => Model.Matches(Asked, EntryOf(row).Key);

    private ModelEntry EntryOf(Numbered row) => new(row.Id, [Index switch
    {
        "ByFirst" => row.First,
        "BySecond" => row.Second,
        _ => row.Code,
    }]);

    private ModelEntry EntryOf(LatticeRecord record) => new(record.Get<long>("Id"), [record[Index[2..]]]);
}
