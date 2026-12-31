using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Indexes.Search.ValueSets.Breaker;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.UniqueReads.EveryType;

// The reads of one key in every form, through the class and by name, against the row that has its values: the same entity as the
// read by its primary key returns, with the same revision, or nothing where no row has them.
internal static class OwnerAnswer
{
    public static void Expect<TKey>(EngineDatabase node, string name, OwnerModel<TKey> model, EveryIndex index, object?[] values)
        where TKey : notnull
    {
        // Every form reads by a key of its own spelling.
        var search = new EverySearch(index, values, null, [], null, null);
        var typed = node.Set<EveryEntity<TKey>>();
        var named = node.Set("Every");
        var byClass = typed.Index(index.Name);
        var byName = named.Index(index.Name);
        var where = $"{model.On(name)} at {node.Position.Sequence}, by {search}";

        var (countFound, countAbsent, countRefused) = model.Tally.GetValueOrDefault(index.Name);

        if (values.Contains(null))
        {
            model.Tally[index.Name] = (countFound, countAbsent, countRefused + 1);
            Assert.True(Record.Exception(() => byClass.Get(Key())) is ArgumentException, $"{where}: a key with a null was read.");
            Assert.True(Record.Exception(() => byName.TryView(Key(), static (LatticeRecordView _) => 0, out var _)) is ArgumentException, $"{where}: a key with a null was read.");
            return;
        }

        var owner = model.OwnerOf(index, values);
        model.Tally[index.Name] = owner is null ? (countFound, countAbsent + 1, countRefused) : (countFound + 1, countAbsent, countRefused);
        var expected = owner is null ? null : Told(typed.Get((TKey)owner.Id), default);
        LatticeRevision revision = default;
        Assert.True(owner is null || typed.TryGet((TKey)owner.Id, out _, out revision), $"{where}: the read by primary key finds nothing.");

        Is("Get", Told(byClass.Get(Key()), default), withRevision: false);
        Is("TryGet", byClass.TryGet(Key(), out var entity) ? Told(entity, default) : null, withRevision: false);
        Is("TryGet with revision", byClass.TryGet(Key(), out entity, out var given) ? Told(entity, given) : NothingWith(given));
        Is("TryView", byClass.TryView(Key(), static (EveryView<TKey> view) => Told<TKey>(view.Record), out var viewed) ? viewed : null);
        Is("TryView with state", byClass.TryView(Key(), 1, static (EveryView<TKey> view, int _) => Told<TKey>(view.Record), out viewed) ? viewed : null);
        Is("Get by name", Told<TKey>(byName.Get(Key()), default), withRevision: false);
        Is("TryGet by name", byName.TryGet(Key(), out var record) ? Told<TKey>(record, default) : null, withRevision: false);
        Is("TryGet with revision by name", byName.TryGet(Key(), out record, out given) ? Told<TKey>(record, given) : NothingWith(given));
        Is("TryView by name", byName.TryView(Key(), static (LatticeRecordView view) => Told<TKey>(view), out viewed) ? viewed : null);
        Is("TryView with state by name", byName.TryView(Key(), 1, static (LatticeRecordView view, int _) => Told<TKey>(view), out viewed) ? viewed : null);

        IndexKey Key() => search.Key(model.Random);

        void Is(string form, Tuple<object, int, string, string?, string?, LatticeRevision>? answer, bool withRevision = true)
        {
            var wanted = expected is null ? null : Tuple.Create(expected.Item1, expected.Item2, expected.Item3, expected.Item4, expected.Item5, withRevision ? revision : default);

            if (!Equals(wanted, answer))
            {
                Assert.Fail($"{where}: {form} gave {answer?.ToString() ?? "nothing"} and not {wanted?.ToString() ?? "nothing"}.");
            }
        }

        Tuple<object, int, string, string?, string?, LatticeRevision>? NothingWith(LatticeRevision of)
        {
            Assert.True(of == default, $"{where}: nothing was found, with the revision {of}.");
            return null;
        }
    }

    private static Tuple<object, int, string, string?, string?, LatticeRevision>? Told<TKey>(EveryEntity<TKey>? entity, LatticeRevision revision)
        where TKey : notnull =>
        entity is null ? null : Tuple.Create((object)entity.Id, entity.Count, entity.Label, entity.Folded, entity.Home?.City, revision);

    private static Tuple<object, int, string, string?, string?, LatticeRevision>? Told<TKey>(LatticeRecord? record, LatticeRevision revision)
        where TKey : notnull =>
        record is null ? null : Tuple.Create(record["Id"]!, record.Get<int>("Count"), record.Get<string>("Label")!, (string?)record["Folded"], (string?)(record["Home"] as LatticeOwnedValue)?["City"], revision);

    private static Tuple<object, int, string, string?, string?, LatticeRevision>? Told<TKey>(LatticeRecordView view)
        where TKey : notnull
    {
        object id = typeof(TKey) == typeof(string) ? view["Id"].GetString() : view["Id"].Get<TKey>();
        var city = view["Home"].IsNull ? null : view["Home"].Owned["City"].GetString();

        return Tuple.Create(id, view["Count"].Get<int>(), view["Label"].GetString(), view["Folded"].IsNull ? null : view["Folded"].GetString(), city, view.Revision);
    }
}
