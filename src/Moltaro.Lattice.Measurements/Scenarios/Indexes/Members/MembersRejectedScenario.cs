using System.Diagnostics;
using System.Globalization;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Measurements.Scenarios.Data;
using Moltaro.Lattice.Measurements.Scenarios.Timing;

namespace Moltaro.Lattice.Measurements.Scenarios.Indexes.Members;

// What a search over members pays for entities its condition rejects, which it meets at each of their members it looks for.
// The entries of one list follow each other, and the search asks the list once; those of several lists of the same words
// alternate, and it asks a list at every entry. A line gives the time of one search, which may be longer than a window of the
// other scenarios: one at least to warm up and one to measure. The lines take 40 seconds.
internal static class MembersRejectedScenario
{
    public const string Name = "index-members-rejected";

    // Longer than any word of the vocabulary, and in the middle of their order.
    private const string Absent = "mmmmmmmmmmmm";

    // Each in a database of its own, every list with the same words. The first words in their order bound the searches that
    // would ask every word of a list at each of its entries.
    private static readonly (int Lists, int Words, int FirstWords)[] Forms = [(1, 1_000, 250), (1, 4_000, 250), (1, 20_000, 250), (2, 20_000, 250), (1_000, 200, 20)];

    public static IReadOnlyList<string> Run()
    {
        List<string> lines = [$"Each line: searches one after the other for {StepWindow.WarmUp.TotalSeconds} s to warm up and {StepWindow.Length.TotalSeconds} s to measure, at least one of each"];

        foreach (var (lists, words, firstWords) in Forms)
        {
            string[] shared = [.. ProductCatalog.Vocabulary.Take(words)];
            string[] inOrder = [.. shared.Order(StringComparer.Ordinal)];

            using var items = new LoadedItems<WordList>(WordList.Schema(), [.. Enumerable.Range(1, lists).Select(id => new WordList { Id = id, Words = [.. shared] })]);

            var byWord = items.ByClass.Index(WordList.ByWord);
            var onTheGroup = items.ByClass.Index(WordList.ByGroup).Condition(IndexKey.Equal(1));
            var onTheWords = byWord.Condition(IndexKey.Equal(Absent));
            var range = IndexKey.All.Range(IndexBound.Inclusive(inOrder[0]), IndexBound.Inclusive(inOrder[firstWords - 1]));
            var title = $"{ReadSeries.Number(lists)} {(lists == 1 ? "list" : "lists")} of {ReadSeries.Number(words)} words";

            lines.Add("");
            lines.Add(items.Loaded);
            lines.Add($"{title}, every word, a condition on a field: {Measured(byWord, IndexKey.All, onTheGroup, lists, words)}");

            if (lists == 1)
            {
                lines.Add($"{title}, every word, a condition over the words: {Measured(byWord, IndexKey.All, onTheWords, lists, words)}");
            }

            lines.Add($"{title}, the first {firstWords} words, a condition over the words: {Measured(byWord, range, onTheWords, lists, firstWords)}");
        }

        return lines;
    }

    private static string Measured(ILatticeIndex<WordList> index, IndexKey key, LatticeIndexCondition<WordList> condition, int lists, int words)
    {
        var entries = (long)lists * words;


        if (index.Find(key).Count() != lists)
        {
            throw new InvalidOperationException("The search without its condition does not find every list.");
        }

        _ = Searches(index, key, condition, StepWindow.WarmUp);

        var times = Searches(index, key, condition, StepWindow.Length);
        var median = times.Order().ElementAt(times.Count / 2);

        return $"{ReadSeries.Number(entries)} entries; one search {MembersFigures.Spread(times)}, the median {(median.TotalNanoseconds / entries).ToString("F0", CultureInfo.InvariantCulture)} ns an entry";
    }

    private static List<TimeSpan> Searches(ILatticeIndex<WordList> index, IndexKey key, LatticeIndexCondition<WordList> condition, TimeSpan length)
    {
        var times = new List<TimeSpan>();
        var began = Stopwatch.GetTimestamp();

        do
        {
            var started = Stopwatch.GetTimestamp();

            if (index.Find(key, condition).Any())
            {
                throw new InvalidOperationException("The search returned a list its condition rejects.");
            }

            times.Add(Stopwatch.GetElapsedTime(started));
        }
        while (Stopwatch.GetElapsedTime(began) < length);

        return times;
    }
}
