using Moltaro.Lattice.Storage;
using static Moltaro.Lattice.Engine.Tests.Engine.Indexes.UniqueReads.NumberedNodes;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.UniqueReads;

// A value nobody has that equals a separator, a copy of the entry its deleted owner had. A walk for it reads the leaf before
// the separator and then the leaf after it, and only a write that replaces the first of them makes the read look again
// (docs/design/ordered-index.md, "The read by the full key of a unique index").
public sealed class AbsentValueAcrossTwoLeavesTests
{
    private const string AnotherType = "another entity type";

    private const string SecondLeaf = "the second leaf";

    private const string FirstLeaf = "the first leaf";

    // How many looks meet a write into the first leaf.
    private const int LooksWritten = 3;

    // The last is what is written while the read looks.
    public static TheoryData<string, string, string> Reads =>
        new MatrixTheoryData<string, string, string>(NumberedNodes.Names, OwnerRead.Forms, ["nothing", AnotherType, SecondLeaf, FirstLeaf]);

    [Theory]
    [MemberData(nameof(Reads))]
    public async Task Value_nobody_has_is_absent_after_one_look_and_one_more_for_each_look_that_met_a_write_into_its_first_leaf(string node, string form, string written)
    {
        await using var nodes = await NumberedNodes.OpenAsync(node);
        var full = await nodes.FillAsync();
        var value = full.Leaves[1][0];
        var tree = await nodes.WriteAsync(batch => batch.Delete<UniqueSchema.Numbered, long>(value / 10));
        Assert.Contains(value, tree.Separators);
        Assert.DoesNotContain(value, tree.Leaves.SelectMany(leaf => leaf));

        // A look offers the switch between its two descents, before it says what it found, and, when the position has moved,
        // before it reads the first leaf again.
        var expected = written switch
        {
            AnotherType or SecondLeaf => 3,
            FirstLeaf => (3 * LooksWritten) + 2,
            _ => 2,
        };
        var offers = 0;
        nodes.Reader.ArmReadSwitch(Offered);

        Assert.Null(await nodes.ReadAsync(form, value));
        Assert.Equal(expected, offers);

        void Offered(RootHandle root)
        {
            Assert.Equal(default, root);
            offers++;

            // Ends a read that would look for ever inside the protection and hold the close of the node.
            Assert.True(offers <= expected, $"The read goes on after {expected} offers of the switch, beside writes of {written}.");
            Write();
            nodes.Reader.ArmReadSwitch(Offered);
        }

        // Every offer meets a write that leaves the first leaf alone, and the first of a look one into that leaf.
        void Write()
        {
            var isBetweenTheLeaves = offers % 3 == 1;

            if (written == AnotherType)
            {
                nodes.WriteMeanwhile(batch => batch.Insert(UniqueSchema.Of(offers, $"login {offers}")));
            }
            else if (written == SecondLeaf)
            {
                nodes.WriteMeanwhile(batch => batch.Replace(Of((value / 10) + 1, value + 10 + offers)));
            }
            else if (written == FirstLeaf && isBetweenTheLeaves && offers < expected - 1)
            {
                nodes.WriteMeanwhile(batch => batch.Replace(Of((value / 10) - 1, value - 10 + (offers / 3) + 1)));
            }
        }
    }
}
