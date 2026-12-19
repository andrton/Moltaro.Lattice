using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Entities;
using static Moltaro.Lattice.Engine.Tests.Engine.Batches.BatchSchema;
using static Moltaro.Lattice.Engine.Tests.Engine.Protection.HeldRead;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Batches.Visibility;

// A read that meets a member of a batch whose position is not published yet waits for the position, inside
// the protection of reads and outside every lock (exception X6, the wait of a read for a step of a
// publication), and only such a read waits; how each wait ends (docs/design/write-path.md, "How a publication
// is made"):
// - when the publication goes on, the read returns the state after the batch, a search whose one wait is in
//   the step that ends its walk as well;
// - when the publication fails, a read that waits gives up with Unavailable, as the instance is Faulted,
//   and the commit of the batch ends in IndeterminateOutcome;
// - when the node closes while the read waits, the close waits for the read and the read for the
//   publication, which waits for nothing: once it goes on the read ends, with the state after the batch,
//   or with ObjectDisposedException for a step after the close, and the close ends.
// The publication of the batch of BatchSchema is held after the stores of every member and before the
// position (HeldPublication), on the master that publishes it or on a child that applies it; the read
// switch tells that the read has found the root of its member.
public sealed class WaitingReadTests
{
    public static IEnumerable<TheoryDataRow<string>> Nodes => [new("master"), new("child")];

    [Theory]
    [MemberData(nameof(Nodes))]
    public async Task Read_that_meets_a_member_while_the_publication_is_held_waits_and_then_returns_the_state_after_the_batch(string node)
    {
        await using var nodes = await BatchNodes.OpenAsync(node);
        var items = nodes.Reader.Set<Item>();

        using var held = HeldPublication.Arm(nodes.Reader, PublicationPointEnum.BeforePosition);
        var commit = OwnThread.Run(() => OwnThread.Wait(Members(nodes.Master).CommitAsync()));

        await held.ReachedAsync();

        var read = await StartAtTheRootAsync(nodes.Reader, () => items.Get(1L));

        Assert.False(read.IsCompleted, "A read of a member returned while the position of its batch was not published.");
        Assert.Equal(("old", 1L), StateOf(items.Get(Other)));

        held.Release();

        var answer = await read.WaitAsync(Bound);

        Assert.Equal(After(1), StateOf(answer));
        await commit.WaitAsync(Bound);
    }

    [Theory]
    [MemberData(nameof(Nodes))]
    public async Task Search_whose_one_wait_is_in_the_step_that_ends_its_walk_returns_the_state_after_the_batch_at_its_position_or_later(string node)
    {
        await using var nodes = await BatchNodes.OpenAsync(node);
        var items = nodes.Reader.Set<Item>();

        using var held = HeldPublication.Arm(nodes.Reader, PublicationPointEnum.BeforePosition);
        var commit = OwnThread.Run(() => OwnThread.Wait(Members(nodes.Master).CommitAsync()));

        await held.ReachedAsync();

        // The login of item 1, which no other item holds: the one entry of the walk is the member's, whose root
        // the step waits for, and the step that takes it sees the end of the walk.
        var search = await StartAtTheRootAsync(nodes.Reader, () => items.Index("ByLogin").Find(IndexKey.Equal("login 1"), new LatticeFindOptions()));

        Assert.False(search.IsCompleted, "A search of a member returned while the position of its batch was not published.");

        held.Release();

        var answer = await search.WaitAsync(Bound);

        Assert.Equal(After(1), StateOf(Assert.Single(answer.Items)));
        await commit.WaitAsync(Bound);
    }

    [Theory]
    [MemberData(nameof(Nodes))]
    public async Task Read_that_waits_for_a_publication_that_fails_ends_with_Unavailable(string node)
    {
        await using var nodes = await BatchNodes.OpenAsync(node);
        var items = nodes.Reader.Set<Item>();

        using var held = HeldPublication.Arm(nodes.Reader, PublicationPointEnum.BeforePosition);
        var commit = OwnThread.Run(() => OwnThread.Wait(Members(nodes.Master).CommitAsync()));

        await held.ReachedAsync();

        var byKey = await StartAtTheRootAsync(nodes.Reader, () => items.Get(2L));
        var search = await StartAtTheRootAsync(nodes.Reader, () => items.Index("ByTag").Find(IndexKey.Equal("new"), new LatticeFindOptions()));

        held.Fail();

        Assert.Equal(LatticeErrorEnum.Unavailable, (await Assert.ThrowsAsync<LatticeException>(() => byKey.WaitAsync(Bound))).Error);
        Assert.Equal(LatticeErrorEnum.Unavailable, (await Assert.ThrowsAsync<LatticeException>(() => search.WaitAsync(Bound))).Error);
        Assert.Equal(LatticeDatabaseStateEnum.Faulted, nodes.Reader.State);

        if (node == "master")
        {
            Assert.Equal(LatticeErrorEnum.IndeterminateOutcome, (await Assert.ThrowsAsync<LatticeException>(() => commit.WaitAsync(Bound))).Error);
        }
    }

    [Theory]
    [MemberData(nameof(Nodes))]
    public async Task Instance_is_Faulted_as_soon_as_its_reads_report_Unavailable_for_the_fault(string node)
    {
        await using var nodes = await BatchNodes.OpenAsync(node);
        var items = nodes.Reader.Set<Item>();
        var byTag = items.Index("ByTag");
        var key = IndexKey.Equal("new");
        var reached = nodes.Reader.Position;

        using var held = HeldPublication.Arm(nodes.Reader, PublicationPointEnum.BeforePosition);
        var commit = OwnThread.Run(() => OwnThread.Wait(Members(nodes.Master).CommitAsync()));

        await held.ReachedAsync();

        var byKey = await StartAtTheRootAsync(nodes.Reader, () => items.Get(2L));
        var search = await StartAtTheRootAsync(nodes.Reader, () => byTag.Find(key, new LatticeFindOptions()));

        using (var fault = HeldPublication.Arm(nodes.Reader, PublicationPointEnum.AfterFault))
        {
            held.Fail();
            await fault.ReachedAsync();

            Assert.Equal(LatticeErrorEnum.Unavailable, (await Assert.ThrowsAsync<LatticeException>(() => byKey.WaitAsync(Bound))).Error);
            Assert.Equal(LatticeErrorEnum.Unavailable, (await Assert.ThrowsAsync<LatticeException>(() => search.WaitAsync(Bound))).Error);
            Assert.Equal(LatticeDatabaseStateEnum.Faulted, nodes.Reader.State);

            // Work started after observing the fault must see it even before failure handling finishes.
            Assert.Equal(LatticeErrorEnum.Unavailable, Assert.Throws<LatticeException>(() => items.Get(Other)).Error);
            Assert.Equal(LatticeErrorEnum.Unavailable, Assert.Throws<LatticeException>(() => byTag.Find(key, new LatticeFindOptions())).Error);
            Assert.Equal(LatticeErrorEnum.Unavailable, Assert.Throws<LatticeException>(() => nodes.Reader.Schema).Error);
            Assert.Equal(LatticeErrorEnum.Unavailable, (await Assert.ThrowsAsync<LatticeException>(() => nodes.Reader.WaitForPositionAsync(reached).AsTask().WaitAsync(Bound))).Error);
        }

        if (node == "master")
        {
            Assert.Equal(LatticeErrorEnum.IndeterminateOutcome, (await Assert.ThrowsAsync<LatticeException>(() => commit.WaitAsync(Bound))).Error);
        }
    }

    [Theory]
    [MemberData(nameof(Nodes))]
    public async Task Read_that_waits_for_the_position_of_a_batch_while_its_database_closes_ends_and_the_close_ends(string node)
    {
        await using var nodes = await BatchNodes.OpenAsync(node);
        var items = nodes.Reader.Set<Item>();

        using var held = HeldPublication.Arm(nodes.Reader, PublicationPointEnum.BeforePosition);
        var commit = OwnThread.Run(() => OwnThread.Wait(Members(nodes.Master).CommitAsync()));

        await held.ReachedAsync();

        var byKey = await StartAtTheRootAsync(nodes.Reader, () => items.Get(1L));
        var search = await StartAtTheRootAsync(nodes.Reader, () => items.Index("ByTag").Find(IndexKey.Equal("new"), new LatticeFindOptions()));

        // The close begins at the call, which returns its task without waiting; it does not end while the reads
        // wait for the publication held.
        var close = nodes.Reader.DisposeAsync().AsTask();

        Assert.False(close.IsCompleted, "The close ended while reads waited for the position of a batch.");

        held.Release();

        await close.WaitAsync(Bound);
        await commit.ContinueWith(_ => { }, TaskScheduler.Default).WaitAsync(Bound);

        var (readReturned, answer) = await Ended(byKey);
        var (searchReturned, found) = await Ended(search);

        if (readReturned)
        {
            Assert.Equal(After(1), StateOf(answer));
        }

        if (searchReturned)
        {
            Assert.All(found.Items, item => Assert.Equal(After(item.Id), StateOf(item)));
        }
    }

    // The outcome of a read that ended within the bound: true with what it returned, or false when it ended
    // with ObjectDisposedException, as a read after the close does.
    private static async Task<(bool Returned, T Answer)> Ended<T>(Task<T> read)
    {
        try
        {
            return (true, await read.WaitAsync(Bound));
        }
        catch (ObjectDisposedException)
        {
            return (false, default!);
        }
    }
}
