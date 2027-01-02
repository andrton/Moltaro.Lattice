using Moltaro.Lattice.Access;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Search.Counting.Probes;

// One state of an entity of CountedEntities, with the numbers of its texts in CountedSchema. One that is not there keeps them
// for when it comes again.
internal sealed class CountedState(int id, int version, bool isThere, int spelling, int place, string? code, int[] words)
{
    public int Id => id;

    public int Version => version;

    public bool IsThere => isThere;

    // Which spelling of its key the entity was created with.
    public int Spelling => spelling;

    public int Kind => id / CountedSchema.Kinds % CountedSchema.Kinds;

    public int Place => place;

    public string? Code => code;

    public int[] Words => words;

    public LatticeRecord ToRecord(LatticeEntityType type) => new(type)
    {
        ["Key"] = CountedSchema.KeyOf(id, spelling),
        ["Version"] = version,
        ["Kind"] = Kind,
        ["Place"] = CountedSchema.Places[place],
        ["Code"] = code,
        ["Words"] = SpelledWords(),
    };

    // In another spelling with each version.
    public List<string> SpelledWords() => [.. words.Select(word => CountedSchema.Spelled(CountedSchema.Words[word], version))];
}
