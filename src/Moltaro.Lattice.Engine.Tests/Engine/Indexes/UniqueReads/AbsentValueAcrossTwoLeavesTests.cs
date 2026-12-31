using Moltaro.Lattice.Storage;
using static Moltaro.Lattice.Engine.Tests.Engine.Indexes.UniqueReads.NumberedNodes;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.UniqueReads;

// A value nobody has that equals a separator, a copy of the entry its deleted owner had. A walk for it reads the leaf before
// the separator and then the leaf after it, so a look says absent only when the position has not moved since it began
// (docs/design/ordered-index.md, "The read by the full key of a unique index").
public sealed class AbsentValueAcrossTwoLeavesTests
{
    // The last is how many looks of the read, from the first on, meet a write between their two descents.
    public static TheoryData<string, string, int> Reads => new MatrixTheoryData<string, string, int>(NumberedNodes.Names, OwnerRead.Forms, [0, 3]);

    [Theory]
    [MemberData(nameof(Reads))]
    public async Task Value_nobody_has_is_absent_after_one_look_and_one_more_for_each_look_that_met_a_write(string node, string form, int writes)
    {
        await using var nodes = await NumberedNodes.OpenAsync(node);
        var full = await nodes.WriteAsync(batch =>
        {
            for (var id = 1L; id <= 300; id++)
            {
                batch.Insert(Of(id, 10 * id));
            }
        });
        Assert.True(full.Leaves.Count > 2, $"The tree has {full.Leaves.Count} leaves.");
        var value = full.Leaves[1][0];
        var tree = await nodes.WriteAsync(batch => batch.Delete<UniqueSchema.Numbered, long>(value / 10));
        Assert.Contains(value, tree.Separators);
        Assert.DoesNotContain(value, tree.Leaves.SelectMany(leaf => leaf));

        // A look offers the switch twice: between its two descents, and before it says what it found.
        var expected = 2 * (writes + 1);
        var offers = 0;
        nodes.Reader.ArmReadSwitch(Offered);

        Assert.Null(await nodes.ReadAsync(form, value));
        Assert.Equal(expected, offers);

        void Offered(RootHandle root)
        {
            Assert.Equal(default, root);
            offers++;

            // Ends a read that would look for ever inside the protection and hold the close of the node.
            Assert.True(offers <= expected, $"The read goes on after {expected / 2} looks, {writes} of which met a write.");

            // An entity of another type: any publication moves the position.
            if (offers % 2 == 1 && offers < 2 * writes)
            {
                nodes.WriteMeanwhile(batch => batch.Insert(UniqueSchema.Of(offers, $"login {offers}")));
            }

            nodes.Reader.ArmReadSwitch(Offered);
        }
    }
}
