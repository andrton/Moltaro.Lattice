using Moltaro.Lattice.Access;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.CollectionMembers.Search.Writers.Probes;

// One state of an entity of MovingEntities, with the keys it has in each of its indexes, each different one once.
internal sealed class MovingEntity
{
    private readonly object?[][][] _keys;

    public MovingEntity(long id, int version, string[] tags, long[] codes, (string Tag, int Number)[] places)
    {
        Id = id;
        Version = version;
        Tags = tags;
        Codes = codes;
        Places = places;
        _keys = [.. MovingSchema.Indexes.Select(index => DifferentOf(index, this))];
    }

    public long Id { get; }

    public int Version { get; }

    public int Kind => (int)(Id % 3);

    public string[] Tags { get; }

    public long[] Codes { get; }

    public (string Tag, int Number)[] Places { get; }

    // In the order of the index.
    public IReadOnlyList<object?[]> KeysIn(MovingIndex index) => _keys[index.Place];

    public LatticeRecord ToRecord(ILatticeSet moving) => new(moving.EntityType)
    {
        ["Id"] = Id,
        ["Version"] = Version,
        ["Kind"] = Kind,
        ["Tags"] = Tags.ToList(),
        ["Codes"] = Codes.ToHashSet(),
        ["Places"] = Places.ToDictionary(place => place.Tag, place => place.Number),
    };

    // Whether a record read has every member of this state, as it was spelled there.
    public bool IsRecord(LatticeRecord record) =>
        record.Get<int>("Kind") == Kind
        && record.Get<List<string>>("Tags")!.SequenceEqual(Tags)
        && record.Get<HashSet<long>>("Codes")!.SetEquals(Codes)
        && record.Get<Dictionary<string, int>>("Places")!.OrderBy(place => place.Key, StringComparer.Ordinal).Select(place => (place.Key, place.Value)).SequenceEqual(Places.OrderBy(place => place.Tag, StringComparer.Ordinal));

    private static object?[][] DifferentOf(MovingIndex index, MovingEntity entity)
    {
        var different = new List<object?[]>();

        foreach (var key in index.KeysOf(entity).Order(Comparer<object?[]>.Create((left, right) => index.Index.Model.CompareKeys(left, right))))
        {
            if (different.Count == 0 || index.Index.Model.CompareKeys(different[^1], key) != 0)
            {
                different.Add(key);
            }
        }

        return [.. different];
    }
}
