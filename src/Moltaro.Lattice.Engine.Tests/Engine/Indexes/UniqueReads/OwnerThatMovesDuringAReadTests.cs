using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Engine.Tests.Engine.Batches;
using Moltaro.Lattice.Engine.Tests.Engine.Protection;
using Moltaro.Lattice.Storage;
using static Moltaro.Lattice.Engine.Tests.Engine.Indexes.UniqueReads.NumberedNodes;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.UniqueReads;

// A read by the full key of a unique index says absent only of a value that had no owner at a moment of the read
// (docs/design/ordered-index.md, "The read by the full key of a unique index"). A batch gives the value to another entity
// where that could mislead the read: the switch of the engine (EngineDatabase.ArmReadSwitch) stops the read there, inside
// the protection of reads, until the node that reads has published the batch.
public sealed class OwnerThatMovesDuringAReadTests
{
    private const long Value = 7;

    // Where the entities that do not have the value have their numbers.
    private const long Elsewhere = 1_000;

    public static TheoryData<string, string> Reads => new MatrixTheoryData<string, string>(NumberedNodes.Names, OwnerRead.Forms);

    // Whether the entry of the new owner lies before that of the old one.
    public static TheoryData<string, string, bool> Moves => new MatrixTheoryData<string, string, bool>(NumberedNodes.Names, OwnerRead.Forms, [false, true]);

    public static TheoryData<string, string, bool, bool> Successions =>
        new MatrixTheoryData<string, string, bool, bool>(NumberedNodes.Names, OwnerRead.Forms, [false, true], [false, true]);

    [Theory]
    [MemberData(nameof(Moves))]
    public async Task Value_that_two_updates_give_to_another_entity_before_the_read_takes_its_owner_is_found_there(string node, string form, bool backwards)
    {
        await using var nodes = await NumberedNodes.OpenAsync(node);
        var owner = backwards ? 2L : 1L;
        await nodes.WriteAsync(batch =>
        {
            batch.Insert(Of(1, owner == 1 ? Value : Elsewhere));
            batch.Insert(Of(2, owner == 2 ? Value : Elsewhere));
        });

        // One batch, and then several in a row, one in each look of the read.
        foreach (var moves in new[] { 1, 4 })
        {
            var made = 0;
            nodes.Reader.ArmReadSwitch(Move);

            var found = await nodes.ReadAsync(form, Value);

            Assert.Equal((moves, owner), (made, found));

            void Move(RootHandle root)
            {
                Assert.NotEqual(default, root);
                var next = 3 - owner;
                nodes.WriteMeanwhile(batch =>
                {
                    batch.Replace(Of(owner, Elsewhere));
                    batch.Replace(Of(next, Value));
                });
                owner = next;

                if (++made < moves)
                {
                    nodes.Reader.ArmReadSwitch(Move);
                }
            }
        }
    }

    // While the read stands there nothing it may still take is given away, though more entities ask for root entries and the
    // retired memory is drained: the root entry of the deleted owner among it.
    [Theory]
    [MemberData(nameof(Successions))]
    public async Task Value_whose_owner_a_batch_deletes_before_the_read_takes_it_is_found_under_the_entity_the_batch_inserts(string node, string form, bool backwards, bool drained)
    {
        await using var nodes = await NumberedNodes.OpenAsync(node);

        if (backwards)
        {
            // The owner takes the root entry of an entity deleted before it, whose next lifetime orders after the first of
            // any other.
            await nodes.WriteAsync(batch => batch.Insert(Of(1, Elsewhere)));
            await nodes.WriteAsync(batch => batch.Delete<UniqueSchema.Numbered, long>(1L));
            nodes.Reader.DrainRetired();
        }

        await nodes.WriteAsync(batch => batch.Insert(Of(2, Value)));
        var roots = new List<RootHandle>();
        nodes.Reader.ArmReadSwitch(root =>
        {
            roots.Add(root);
            nodes.WriteMeanwhile(batch =>
            {
                batch.Delete<UniqueSchema.Numbered, long>(2L);
                batch.Insert(Of(3, Value));
            });

            if (drained)
            {
                Assert.True(nodes.Reader.DrainedCounters().Arena.RetiredBytes > 0, "The read keeps nothing.");
                nodes.WriteMeanwhile(batch =>
                {
                    for (var id = 10L; id < 20; id++)
                    {
                        batch.Insert(Of(id, Elsewhere + id));
                    }
                });
                nodes.Reader.DrainRetired();
            }

            nodes.Reader.ArmReadSwitch(roots.Add);
        });

        var found = await nodes.ReadAsync(form, Value);

        Assert.Equal(3, found);
        Assert.Equal(2, roots.Count);
        Assert.Equal(backwards, roots[1].Packed < roots[0].Packed);
    }

    // The batch has made its stores and holds its position back, so the read waits for it at the root it takes.
    [Theory]
    [MemberData(nameof(Reads))]
    public async Task Value_that_a_batch_is_moving_when_the_read_meets_it_is_found_where_the_batch_puts_it(string node, string form)
    {
        await using var nodes = await NumberedNodes.OpenAsync(node);
        await nodes.WriteAsync(batch =>
        {
            batch.Insert(Of(1, Value));
            batch.Insert(Of(2, Elsewhere));
        });
        using var held = HeldPublication.Arm(nodes.Reader, PublicationPointEnum.BeforePosition);
        var moving = OwnThread.Run(() => nodes.WriteAsync(batch =>
        {
            batch.Replace(Of(1, Elsewhere));
            batch.Replace(Of(2, Value));
        }));
        await held.ReachedAsync();

        var reading = await HeldRead.StartAtTheRootAsync(nodes.Reader, () => OwnerRead.Of(nodes.Reader, form, Value));
        held.Release();

        Assert.Equal(2, await reading.WaitAsync(Bound));
        await moving.WaitAsync(Bound);
    }

    // The entries of the value lie on both sides of a separator, which is one of them: a walk from the lowest reads the leaf
    // before it, which holds none, and then the leaf after it. The batch comes between the two and puts the entry of the new
    // owner into the first, so the read meets no entry at all.
    [Theory]
    [MemberData(nameof(Reads))]
    public async Task Value_that_moves_into_the_leaf_a_read_has_left_is_found_there(string node, string form)
    {
        await using var nodes = await NumberedNodes.OpenAsync(node);
        var tree = await nodes.FillAsync();
        var value = tree.Leaves[1][0];

        nodes.Reader.ArmReadSwitch(root =>
        {
            Assert.Equal(default, root);
            nodes.WriteMeanwhile(batch =>
            {
                batch.Replace(Of(value / 10, Elsewhere * 10));
                batch.Replace(Of(1, value));
            });
        });

        Assert.Equal(1, await nodes.ReadAsync(form, value));
        Assert.Null(await nodes.ReadAsync(form, 10));
    }

    // The entry of the new owner stands in the first leaf already, and its root is not stored yet, when the read takes that
    // root. The batch ends before the read goes on, so the second leaf has lost the entry of the old owner, and the first is
    // the same node all the time: the number the new owner leaves lies in another leaf.
    [Theory]
    [MemberData(nameof(Reads))]
    public async Task Value_whose_new_owner_had_only_its_entry_when_the_read_passed_it_is_found_there(string node, string form)
    {
        await using var nodes = await NumberedNodes.OpenAsync(node);
        var tree = await nodes.FillAsync();
        var value = tree.Leaves[2][0];
        using var held = HeldPublication.Arm(nodes.Reader, PublicationPointEnum.AfterNewEntries);
        var moving = OwnThread.Run(() => nodes.WriteAsync(batch =>
        {
            batch.Replace(Of(value / 10, Elsewhere * 10));
            batch.Replace(Of(1, value));
        }));
        await held.ReachedAsync();
        var offered = new List<RootHandle>();
        nodes.Reader.ArmReadSwitch(root =>
        {
            offered.Add(root);
            nodes.Reader.ArmReadSwitch(EndTheBatch);
        });

        Assert.Equal(1, await nodes.ReadAsync(form, value));
        Assert.Equal([false, true], offered.Select(root => root == default));
        Assert.DoesNotContain(10L, (await moving.WaitAsync(Bound)).Leaves[0]);

        void EndTheBatch(RootHandle root)
        {
            offered.Add(root);
            held.Release();
            moving.WaitAsync(Bound).GetAwaiter().GetResult();
        }
    }

    // Between the two leaves a batch gives the value to an entity whose entry goes into the first, so the second is read
    // empty. Before the first is read again a batch gives the value back, and that leaf holds what it held, in another node.
    [Theory]
    [MemberData(nameof(Reads))]
    public async Task Value_that_moves_into_the_leaf_a_read_has_left_and_back_is_found_with_its_owner(string node, string form)
    {
        await using var nodes = await NumberedNodes.OpenAsync(node);
        var full = await nodes.FillAsync();
        var value = full.Leaves[2][0];
        var owner = value / 10;

        // Room for one more entry, so that the first leaf does not split.
        var before = await nodes.WriteAsync(batch => batch.Delete<UniqueSchema.Numbered, long>(full.Leaves[1][5] / 10));
        var after = before;
        var offers = 0;
        nodes.Reader.ArmReadSwitch(Offered);

        Assert.Equal(owner, await nodes.ReadAsync(form, value));
        Assert.Equal(3, offers);
        Assert.Equal(before.Leaves[1], after.Leaves[1]);

        // Between the leaves, at the end of the look and before the first leaf is read again.
        void Offered(RootHandle root)
        {
            Assert.Equal(default, root);
            offers++;

            if (offers == 1)
            {
                var moved = Move(owner, Elsewhere * 10, 1, value);
                Assert.Contains(value, moved.Leaves[1]);
            }

            if (offers == 3)
            {
                after = Move(owner, value, 1, 10);

                return;
            }

            nodes.Reader.ArmReadSwitch(Offered);
        }

        IndexTree<long> Move(long one, long numberOfOne, long other, long numberOfOther) => nodes.WriteMeanwhile(batch =>
        {
            batch.Replace(Of(one, numberOfOne));
            batch.Replace(Of(other, numberOfOther));
        });
    }

    // Another value is written in every look, before the look says what it found.
    [Theory]
    [MemberData(nameof(Reads))]
    public async Task Value_that_no_entity_has_is_absent_after_one_look_while_other_values_are_written(string node, string form)
    {
        await using var nodes = await NumberedNodes.OpenAsync(node);
        await nodes.WriteAsync(batch =>
        {
            batch.Insert(Of(1, Value - 1));
            batch.Insert(Of(2, Value + 1));
        });
        var looks = 0;
        nodes.Reader.ArmReadSwitch(Write);

        Assert.Null(await nodes.ReadAsync(form, Value));
        Assert.Equal(1, looks);

        void Write(RootHandle root)
        {
            Assert.Equal(default, root);
            looks++;
            nodes.WriteMeanwhile(batch => batch.Replace(Of(2, Value + 1 + looks)));

            // A read that never ended would hold the test until its bound.
            if (looks < 10)
            {
                nodes.Reader.ArmReadSwitch(Write);
            }
        }
    }
}
