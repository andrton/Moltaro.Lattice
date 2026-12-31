using System.Runtime.CompilerServices;
using System.Text;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Measurements.Scenarios.Data;
using Moltaro.Lattice.Measurements.Scenarios.Indexes;
using Moltaro.Lattice.Measurements.Scenarios.Timing;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Measurements.Scenarios.Reads;

// Reads of one entity by the key of a unique index beside the same reads by primary key, and beside Find, over UniqueItem
// with keys of a number and of a text. All take the same keys and find the same entities, so that they differ in the way
// to the entity alone. Every read checks the key of what it found. The windows are those of index-search. A run takes
// about 75 seconds.
internal static class ReadByUniqueKeyScenario
{
    public const string Name = "read-by-unique-key";

    private const int Count = 100_000;

    private const ulong KeySeed = 14;

    private const int TextBytes = 20;

    // One read by a key: whether it found what it has to. A struct for each, so that every series is compiled for its read.
    private interface IKeyRead<TKey>
    {
        bool Read(TKey key);
    }

    public static IReadOnlyList<string> Run() =>
    [
        $"Items: {ReadSeries.Number(Count)} of UniqueItem, read at {ReadSeries.Number(ReadSeries.Reads)} places drawn from {ReadSeries.Number(Count)} with seed {KeySeed}; the primary key and the unique field of an item have the same value; a key nobody has lies beside one that an item has",
        IndexSearchScenario.Described,
        "",
        .. Lines(
            "a number",
            LatticeFieldTypeEnum.Int64,
            place => 2L * (place + 1),
            key => key - 1,
            static (view, sought) => view[sought.Field].Get<long>() == sought.Key),
        "",
        .. Lines(
            $"a text of {TextBytes} bytes",
            LatticeFieldTypeEnum.String,
            place => TextItems.Distinct(place, TextBytes),
            key => $"{key[..^1]}-",
            static (view, sought) => Ascii.Equals(view[sought.Field].GetPart(0), sought.Key)),
    ];

    // The series of one type of key: the item at a place has the key keyAt gives, and nobody has the one absentBeside gives
    // for it; hasKey says whether a viewed field has a key.
    private static IEnumerable<string> Lines<TKey>(
        string type,
        LatticeFieldTypeEnum fieldType,
        Func<int, TKey> keyAt,
        Func<TKey, TKey> absentBeside,
        LatticeViewFunc<LatticeRecordView, (LatticeField Field, TKey Key), bool> hasKey)
        where TKey : notnull
    {
        TKey[] present = [.. Enumerable.Range(0, Count).Select(keyAt)];
        TKey[] absent = [.. present.Select(absentBeside)];

        using var items = new LoadedItems<UniqueItem<TKey>>(UniqueItem<TKey>.Schema(fieldType), [.. present.Select(key => new UniqueItem<TKey> { Id = key, Unique = key })]);

        var places = IndexSearchScenario.Places(Count, KeySeed, ReadSeries.Reads);
        TKey[] keys = [.. places.Select(place => present[place])];
        TKey[] nobodys = [.. places.Select(place => absent[place])];

        var set = items.ByClass;
        var index = set.Index(UniqueItem<TKey>.Index);
        var setByName = items.ByName;
        var indexByName = setByName.Index(UniqueItem<TKey>.Index);
        var field = setByName.EntityType.PrimaryKey[0];

        yield return $"The key is {type}: {items.Loaded}";

        foreach (var readers in IndexSearchScenario.Readers)
        {
            yield return Line($"{type}, Get by the unique index, through the class", readers, new GetByIndex<TKey>(index), keys);
            yield return Line($"{type}, Get by primary key, through the class", readers, new GetByPrimaryKey<TKey>(set), keys);
            yield return Line($"{type}, Find by the unique index, enumerated to its end, through the class", readers, new FindByIndex<TKey>(index), keys);
            yield return Line($"{type}, TryView of one field by the unique index, by name", readers, new ViewByIndex<TKey>(indexByName, field, hasKey), keys);
            yield return Line($"{type}, TryView of one field by primary key, by name", readers, new ViewByPrimaryKey<TKey>(setByName, field, hasKey), keys);
            yield return Line($"{type} nobody has, TryGet by the unique index, through the class", readers, new MissByIndex<TKey>(index), nobodys);
            yield return Line($"{type} nobody has, TryGet by primary key, through the class", readers, new MissByPrimaryKey<TKey>(set), nobodys);
        }
    }

    private static string Line<TKey, TRead>(string title, int readers, TRead read, TKey[] keys)
        where TRead : struct, IKeyRead<TKey> =>
        $"{title}, {IndexSearchScenario.Threads(readers)}, alone: {IndexSearchScenario.Series(readers, start => new Reader<TKey, TRead>(read, keys, start), writer: null)}";

    // A reader that reads by each key in turn, from its start on, one read a step.
    private struct Reader<TKey, TRead>(TRead read, TKey[] keys, int start) : IWindowStep
        where TRead : struct, IKeyRead<TKey>
    {
        private int _next = start;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Run(bool counting, long counted)
        {
            var key = keys[_next];

            _next = _next + 1 == keys.Length ? 0 : _next + 1;

            if (!read.Read(key))
            {
                WrongAnswer(key);
            }

            return 1;
        }

        private static void WrongAnswer(TKey key) => throw new InvalidOperationException($"{typeof(TRead).Name} by {key} did not find what it had to.");
    }

    private readonly struct GetByIndex<TKey>(ILatticeIndex<UniqueItem<TKey>> index) : IKeyRead<TKey>
        where TKey : notnull
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Read(TKey key) => index.Get(IndexKey.Equal(key)) is { } item && EqualityComparer<TKey>.Default.Equals(item.Id, key);
    }

    private readonly struct GetByPrimaryKey<TKey>(ILatticeSet<UniqueItem<TKey>> set) : IKeyRead<TKey>
        where TKey : notnull
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Read(TKey key) => set.Get(key) is { } item && EqualityComparer<TKey>.Default.Equals(item.Id, key);
    }

    private readonly struct FindByIndex<TKey>(ILatticeIndex<UniqueItem<TKey>> index) : IKeyRead<TKey>
        where TKey : notnull
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Read(TKey key)
        {
            var found = 0;

            foreach (var item in index.Find(IndexKey.Equal(key)))
            {
                found += EqualityComparer<TKey>.Default.Equals(item.Id, key) ? 1 : Count;
            }

            return found == 1;
        }
    }

    private readonly struct ViewByIndex<TKey>(
        ILatticeIndex<LatticeRecord> index,
        LatticeField field,
        LatticeViewFunc<LatticeRecordView, (LatticeField Field, TKey Key), bool> hasKey) : IKeyRead<TKey>
        where TKey : notnull
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Read(TKey key) => index.TryView(IndexKey.Equal(key), (field, key), hasKey, out var same) && same;
    }

    private readonly struct ViewByPrimaryKey<TKey>(
        ILatticeSet set,
        LatticeField field,
        LatticeViewFunc<LatticeRecordView, (LatticeField Field, TKey Key), bool> hasKey) : IKeyRead<TKey>
        where TKey : notnull
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Read(TKey key) => set.TryView(key, (field, key), hasKey, out var same) && same;
    }

    private readonly struct MissByIndex<TKey>(ILatticeIndex<UniqueItem<TKey>> index) : IKeyRead<TKey>
        where TKey : notnull
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Read(TKey key) => !index.TryGet(IndexKey.Equal(key), out _);
    }

    private readonly struct MissByPrimaryKey<TKey>(ILatticeSet<UniqueItem<TKey>> set) : IKeyRead<TKey>
        where TKey : notnull
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Read(TKey key) => !set.TryGet(key, out _);
    }
}
