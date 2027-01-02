using Moltaro.Lattice.Access;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Search.Counting.Probes;

// A key for one index of CountedSchema: the kinds it asks for, none for an index without them or for all, and then what it asks of
// the text. What matches is told by .NET alone, by the texts as CountedSchema has them: the spelling of a word says nothing.
internal sealed record CountedSearch(string Index, int[] Kinds, CountedEndEnum End, string[] Texts)
{
    // Stands for a code that is null.
    private const string Null = "\0";

    private readonly HashSet<string> _values = [.. Texts];

    public static CountedSearch Next(Random random, CountedEntities entities)
    {
        var index = random.Next(8) switch { 0 or 1 => "ByPlace", 2 or 3 => "ByKindAndPlace", 4 => "ByCode", 5 or 6 => "ByWord", _ => "ByKindAndWord" };
        int[] kinds = index.StartsWith("ByKind", StringComparison.Ordinal)
            ? [.. Enumerable.Range(0, CountedSchema.Kinds).OrderBy(_ => random.Next()).Take(random.Next(1, CountedSchema.Kinds + 1))]
            : [];
        string[] pool = index switch
        {
            "ByPlace" or "ByKindAndPlace" => CountedSchema.Places,
            "ByCode" => entities.Codes,
            _ => CountedSchema.Words,
        };

        if (random.Next(10) == 0)
        {
            return new CountedSearch(index, [], CountedEndEnum.Anything, []);
        }

        // A key has one set at most.
        var mostValues = kinds.Length > 1 || random.Next(3) == 0 ? 1 : pool.Length;

        return random.Next(8) switch
        {
            0 => new CountedSearch(index, kinds, CountedEndEnum.Anything, []),
            1 => new CountedSearch(index, kinds, CountedEndEnum.Range, [.. Enumerable.Range(0, 2).Select(_ => pool[random.Next(pool.Length)]).Order(StringComparer.Ordinal)]),
            2 or 3 or 4 => new CountedSearch(index, kinds, CountedEndEnum.Values, [.. pool.OrderBy(_ => random.Next()).Take(random.Next(1, mostValues + 1))]),
            _ => new CountedSearch(index, kinds, CountedEndEnum.Beginning, [BeginningOf(pool[random.Next(pool.Length)])]),
        };

        // Most of them are short, so that an entity that moves on goes on matching.
        string BeginningOf(string text) => text[..(random.Next(4) switch { 0 => 0, 1 => 4, 2 => 6, _ => random.Next(text.Length + 1) })];
    }

    public IndexKey Key(Random random)
    {
        var isOfWords = Index is "ByWord" or "ByKindAndWord";
        var key = Kinds.Length switch { 0 => IndexKey.All, 1 => IndexKey.Equal(Kinds[0]), _ => IndexKey.In<int>(Kinds) };

        return End switch
        {
            CountedEndEnum.Anything => key,
            CountedEndEnum.Beginning => key.ThenStartsWith(Spelled(Texts[0])),
            CountedEndEnum.Range => key.Range(IndexBound.Inclusive(Spelled(Texts[0])), IndexBound.Inclusive(Spelled(Texts[1]))),
            _ => Texts.Length == 1 ? key.ThenEqual(Spelled(Texts[0])) : key.ThenIn<string>([.. Texts.Select(Spelled)]),
        };

        string Spelled(string text) => isOfWords ? CountedSchema.Spelled(text, random.Next(2)) : text;
    }

    // The texts of the state by which the search finds it; none when it does not.
    public List<string> MatchesOf(CountedState state)
    {
        var matches = new List<string>();

        if (!state.IsThere || (Kinds.Length > 0 && !Kinds.Contains(state.Kind)))
        {
            return matches;
        }

        if (Index is "ByPlace" or "ByKindAndPlace")
        {
            Take(CountedSchema.Places[state.Place]);
        }
        else if (Index == "ByCode")
        {
            Take(state.Code ?? Null);
        }
        else
        {
            foreach (var word in state.Words)
            {
                Take(CountedSchema.Words[word]);
            }
        }

        return matches;

        void Take(string text)
        {
            if (IsMetBy(text) && !matches.Contains(text))
            {
                matches.Add(text);
            }
        }
    }

    public override string ToString() =>
        $"{Index} ({string.Join(" or ", Kinds)}) {End} [{string.Join(", ", Texts.Select(text => $"'{text[..Math.Min(text.Length, 14)]}' of {text.Length}"))}]";

    private bool IsMetBy(string text) => End switch
    {
        CountedEndEnum.Anything => true,
        _ when text == Null => false,
        CountedEndEnum.Beginning => text.StartsWith(Texts[0], StringComparison.Ordinal),
        CountedEndEnum.Range => string.CompareOrdinal(Texts[0], text) <= 0 && string.CompareOrdinal(text, Texts[1]) <= 0,
        _ => _values.Contains(text),
    };
}
