using Moltaro.Lattice.Access;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.CollectionMembers.Budget.Probes;

// What DeletesNearTheLimitProbes expects a database of CodedSchema to hold: the members of each entity, and the most that an
// entity has had in each index since the database was opened.
internal sealed class CodedModel(Random random)
{
    private static readonly int[] Counts = [0, 1, 1, 2, 3, 5, 9, 12, 40, 90, 150];

    private static readonly int[] WordCounts = [0, 0, 1, 2, 5, 20];

    // Every third word is longer than an entry of an index holds itself.
    private static readonly string[] Words = [.. Enumerable.Range(0, 60).Select(word => $"{word:D2}".PadRight(word % 3 == 0 ? 65 + (word * 9) : 2 + word, 'w'))];

    private readonly Dictionary<long, (List<long> Codes, List<string> Words)> _entities = [];

    private long _nextId = 1;

    private int _triedCodes;

    private int _triedWords;

    public IReadOnlyDictionary<long, (List<long> Codes, List<string> Words)> Entities => _entities;

    public int MostCodes { get; private set; }

    public int MostWords { get; private set; }

    // The same with the writes that did not commit: one that is cancelled or that the store fails may leave the reserve raised.
    public int MostTried => _triedCodes + _triedWords;

    public long NewId() => _nextId++;

    public long AnyId() => _entities.Keys.ElementAt(random.Next(_entities.Count));

    // 0 when there is none.
    public long AnyIdOrNone() => _entities.Count == 0 ? 0 : AnyId();

    public (List<long> Codes, List<string> Words) NewMembers() =>
        ([.. Enumerable.Range(0, Counts[random.Next(Counts.Length)]).Select(_ => NextCode())], [.. Enumerable.Range(0, WordCounts[random.Next(WordCounts.Length)]).Select(_ => NextWord())]);

    public long NextCode() => random.Next(4_000);

    public string NextWord() => Words[random.Next(Words.Length)];

    public void Set(long id, (List<long> Codes, List<string> Words) members)
    {
        _entities[id] = members;
        MostCodes = Math.Max(MostCodes, members.Codes.Count);
        MostWords = Math.Max(MostWords, members.Words.Count);
        Try(members);
    }

    public void Try((List<long> Codes, List<string> Words) members)
    {
        _triedCodes = Math.Max(_triedCodes, members.Codes.Count);
        _triedWords = Math.Max(_triedWords, members.Words.Count);
    }

    public void Remove(long id) => _entities.Remove(id);

    // A database that opens counts the reserve from what it loaded.
    public void Reopened()
    {
        MostCodes = _entities.Values.Select(members => members.Codes.Count).DefaultIfEmpty().Max();
        MostWords = _entities.Values.Select(members => members.Words.Count).DefaultIfEmpty().Max();
        (_triedCodes, _triedWords) = (MostCodes, MostWords);
    }

    // One entry for each different key of each entity in both indexes, in the trees and in the count the master keeps.
    public void ExpectEntries(EngineDatabase database, string where)
    {
        var codes = _entities.SelectMany(entity => entity.Value.Codes.Distinct().Select(code => $"{code} of {entity.Key}")).Order(StringComparer.Ordinal).ToList();
        var words = _entities.SelectMany(entity => entity.Value.Words.Distinct().Select(word => $"{word} of {entity.Key}")).Order(StringComparer.Ordinal).ToList();

        foreach (var (place, (name, expected)) in new[] { ("ByCode", codes), ("ByWord", words) }.Index())
        {
            var entries = IndexContents.Of(database, "Coded", name).Entries.Select(entry => $"{entry.Key[0]} of {entry.Entity}").Order(StringComparer.Ordinal).ToList();

            Assert.True(expected.SequenceEqual(entries),
                $"{where}: {name} lacks [{string.Join(", ", expected.Except(entries))}], has [{string.Join(", ", entries.Except(expected))}] beside, {entries.Count} entries for {expected.Count}.");
            Assert.Equal(expected.Count, database.Parts!.Tables.Stored(1).MemberIndexes[place].Entries);
        }
    }
}
