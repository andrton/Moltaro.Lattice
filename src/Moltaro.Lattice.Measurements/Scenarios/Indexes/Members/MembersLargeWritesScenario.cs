using Moltaro.Lattice.Access;
using Moltaro.Lattice.Measurements.Scenarios.Data;
using Moltaro.Lattice.Measurements.Scenarios.Timing;
using Moltaro.Lattice.Measurements.Scenarios.Writes;

namespace Moltaro.Lattice.Measurements.Scenarios.Indexes.Members;

// What a write that changes one of many members costs itself and the writer beside it: a replace puts the members of both
// states of the entity in order under the lock of the writes, for which every other write waits. A WordList of each size,
// replaced by one caller, alone and beside a caller that replaces 1,000 lists of 20 words in turn; with the index over the words,
// and without it, where a write only stores its words again. The series are those of large-writes and take 35 seconds.
internal static class MembersLargeWritesScenario
{
    public const string Name = "index-members-large-writes";

    private const int SmallLists = 1_000;

    private const int SmallWords = 20;

    private static readonly int[] Sizes = [20, 1_000, 20_000];

    public static IReadOnlyList<string> Run()
    {
        // The large lists first, then the small ones; of each the state it is loaded with and the one a write changes it to.
        WordList[][] states = [.. Enumerable.Range(0, Sizes.Length + SmallLists).Select(place => new[] { List(place, changed: false), List(place, changed: true) })];
        var largeTimes = new long[LargeWritesScenario.MostTimed];
        var smallTimes = new long[LargeWritesScenario.MostTimed];

        List<string> lines =
        [
            $"Lists: one each of {string.Join(", ", Sizes.Select(words => ReadSeries.Number(words)))} words and {ReadSeries.Number(SmallLists)} of {SmallWords}",
            IndexSearchScenario.Described,
        ];

        foreach (var indexed in new[] { true, false })
        {
            using var items = new LoadedItems<WordList>(WordList.Schema(indexed), [.. states.Select(ofOne => ofOne[0])]);

            var form = indexed ? "with the index over the words" : "without it";
            var small = new Writer(items, states[Sizes.Length..], indexed);

            lines.Add("");
            lines.Add(items.Loaded);

            var smallAlone = LargeWritesScenario.Series([(small.Write, smallTimes)]);

            small.Check();
            lines.Add($"{form}, 1 caller that replaces lists of {SmallWords} words, alone: {LargeWritesScenario.Rate(smallAlone[0])}, time of a write {LargeWritesScenario.Times(smallTimes, smallAlone[0])}");

            for (var size = 0; size < Sizes.Length; size++)
            {
                var large = new Writer(items, [states[size]], indexed);
                var words = ReadSeries.Number(Sizes[size]);
                var alone = LargeWritesScenario.Series([(large.Write, largeTimes)]);

                large.Check();
                lines.Add($"{form}, 1 caller that replaces a list of {words} words, alone: {LargeWritesScenario.Rate(alone[0])}, time of a write {LargeWritesScenario.Times(largeTimes, alone[0])}");

                var beside = LargeWritesScenario.Series([(small.Write, smallTimes), (large.Write, largeTimes)]);

                small.Check();
                large.Check();
                lines.Add($"{form}, 1 caller that replaces lists of {SmallWords} words beside 1 caller that replaces a list of {words} words: small {LargeWritesScenario.Rate(beside[0])}, time of a small write {LargeWritesScenario.Times(smallTimes, beside[0])}; large {LargeWritesScenario.Rate(beside[1])}, time of a large write {LargeWritesScenario.Times(largeTimes, beside[1])}");
            }
        }

        return lines;
    }

    private static WordList List(int place, bool changed)
    {
        var count = place < Sizes.Length ? Sizes[place] : SmallWords;
        List<string> words = [.. Enumerable.Range(0, count).Select(word => ProductCatalog.Vocabulary[((place * 31) + word) % ProductCatalog.Vocabulary.Count])];

        // Another one with every write.
        words[count / 2] = ChangingWord(place, changed);

        return new WordList { Id = place + 1L, Words = words };
    }

    // No word of the vocabulary has a digit.
    private static string ChangingWord(int place, bool changed) => $"{(changed ? "after" : "before")}{place}";

    // Replaces the lists given in turn, each with the state it does not have. One caller at a time.
    private sealed class Writer(LoadedItems<WordList> items, WordList[][] states, bool indexed)
    {
        // Which of its two states each list has.
        private readonly int[] _has = new int[states.Length];

        private int _next;

        public void Write()
        {
            _has[_next] ^= 1;
            IndexedItems.Wait(items.ByClass.ReplaceAsync(states[_next][_has[_next]]));
            _next = (_next + 1) % states.Length;
        }

        // That each list has the word of its last write and, by the index, is found by it and not by the one before.
        public void Check()
        {
            for (var list = 0; list < states.Length; list++)
            {
                var now = states[list][_has[list]];
                var word = now.Words[now.Words.Count / 2];

                if (items.ByClass.Get(now.Id)?.Words[now.Words.Count / 2] != word)
                {
                    throw new InvalidOperationException($"The list {now.Id} does not have the word of its last write.");
                }

                if (indexed && (Found(word) != now.Id || Found(states[list][_has[list] ^ 1].Words[now.Words.Count / 2]) != 0))
                {
                    throw new InvalidOperationException($"The list {now.Id} is not found by the word it has, or is found by the one it had.");
                }
            }
        }

        // The Id of the one list the word finds, 0 for none.
        private long Found(string word) => items.ByClass.Index(WordList.ByWord).Find(IndexKey.Equal(word)).SingleOrDefault()?.Id ?? 0;
    }
}
