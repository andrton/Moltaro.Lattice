using System.Runtime.CompilerServices;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Measurements.Scenarios.Data;
using Moltaro.Lattice.Measurements.Scenarios.Timing;

namespace Moltaro.Lattice.Measurements.Scenarios.Indexes.Members;

// What a condition on an index over members costs a search for each entity it asks, by the number of the members and by the
// place of the one that matches: 100 WordLists of a group, asked for one word or for a set of words. A read is one list asked.
// Every search ends with a second condition, which no list meets, so that nothing is copied; the first line is that condition
// alone. The windows are those of index-search, of one reader, and take 70 seconds.
internal static class MembersConditionsScenario
{
    public const string Name = "index-members-conditions";

    // The lists of a group.
    private const int Lists = 100;

    // The places in the vocabulary of the first and the last word of every list and of the word no list has. The words
    // between are taken from the places below, the others of a set from those above.
    private const int First = 10_000;

    private const int Last = First + 1;

    private const int Absent = First + 2;

    private static readonly int[] Members = [20, 100, 1_000];

    private static readonly int[] SetMembers = [20, 1_000];

    private static readonly int[] Sets = [2, 20, 200];

    // A set has the word of the place and others that are in no list.
    private static readonly (string Title, int Word, int Accepted)[] Places = [("the first member matches", First, Lists), ("the last member matches", Last, Lists), ("no member matches", Absent, 0)];

    public static IReadOnlyList<string> Run()
    {
        var lists = Members.SelectMany((members, group) => Enumerable.Range(0, Lists).Select(list => List((group * Lists) + list, group, members))).ToList();

        using var items = new LoadedItems<WordList>(WordList.Schema(), lists);

        var byGroup = items.ByClass.Index(WordList.ByGroup);
        var byWord = items.ByClass.Index(WordList.ByWord);
        var rejecting = byGroup.Condition(IndexKey.Equal(Members.Length));

        List<string> lines =
        [
            $"Lists: {Lists} of WordList of each size, {string.Join(", ", Members.Select(members => ReadSeries.Number(members)))} words",
            IndexSearchScenario.Described,
            items.Loaded,
            "",
            $"no condition over members: {Series(byGroup, group: 0, [rejecting])}",
        ];

        foreach (var members in Members)
        {
            foreach (var (title, word, accepted) in Places)
            {
                lines.Add(Line(members, $"one word, {title}", byWord.Condition(IndexKey.Equal(ProductCatalog.Vocabulary[word])), accepted));
            }
        }

        foreach (var members in SetMembers)
        {
            foreach (var size in Sets)
            {
                foreach (var (title, word, accepted) in Places)
                {
                    string[] words = [ProductCatalog.Vocabulary[word], .. Enumerable.Range(1, size - 1).Select(other => ProductCatalog.Vocabulary[Absent + other])];

                    lines.Add(Line(members, $"a set of {size} words, {title}", byWord.Condition(IndexKey.In<string>(words)), accepted));
                }
            }
        }

        return lines;

        // What the condition lets through is checked before the window; inside it a search returns nothing (Reader).
        string Line(int members, string title, LatticeIndexCondition<WordList> condition, int accepted)
        {
            var group = Array.IndexOf(Members, members);
            var let = byGroup.Find(IndexKey.Equal(group), condition).Count();

            if (let != accepted)
            {
                throw new InvalidOperationException($"The condition of {title} over {members} members lets {let} lists through, not {accepted}.");
            }

            return $"{ReadSeries.Number(members)} members, {title}: {Series(byGroup, group, [condition, rejecting])}";
        }
    }

    private static string Series(ILatticeIndex<WordList> byGroup, int group, LatticeIndexCondition<WordList>[] conditions) =>
        IndexSearchScenario.Series(1, _ => new Reader(byGroup, IndexKey.Equal(group), conditions), writer: null);

    private static WordList List(int place, int group, int members) => new()
    {
        Id = place + 1L,
        Group = group,
        Words = [ProductCatalog.Vocabulary[First], .. Enumerable.Range(0, members - 2).Select(word => ProductCatalog.Vocabulary[((place * 31) + (word * 7)) % First]), ProductCatalog.Vocabulary[Last]],
    };

    private readonly struct Reader(ILatticeIndex<WordList> byGroup, IndexKey group, LatticeIndexCondition<WordList>[] conditions) : IWindowStep
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Run(bool counting, long counted)
        {
            foreach (var list in byGroup.Find(group, conditions))
            {
                NotRejected(list);
            }

            return Lists;
        }

        private static void NotRejected(WordList list) => throw new InvalidOperationException($"The list {list.Id} met a condition no list meets.");
    }
}
