using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Storage;
using static Moltaro.Lattice.Engine.Tests.Engine.Batches.BatchSchema;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Batches.Visibility;

// No member of a write batch is visible in its new state before its position, by key, by a search and by an
// enumeration, on the master that publishes it and on a child that applies it, and a read that begins at or
// after the position sees every member (docs/decisions/document-model.md, "Atomic WriteBatch within one
// database"; the remarks of ILatticeWriteBatch). The publication of the batch of BatchSchema is held at each
// place between its steps (HeldPublication): on the master the publication of its commit, on a child the
// application of its transaction. While it is held, readers start, each on a thread of its own and each
// provably inside the engine before the publication goes on (the read switch); then the publication goes on,
// and every answer is held against the batch:
// - a read of the first changed member that finds its new state is followed by a read of another member
//   that finds its new state too;
// - a search of the tag the batch gives, and a walk of the range of its group, find some of the members in
//   their state after the batch, in the order of the index;
// - once the batch is published, the same searches begun then find every member, the first of the tag the
//   first in the order of the index.
// A read of the item that is no member returns at once while the publication is held.
//
// A search that runs across the publication, in one step or in several, may return some members as they
// were before it and others as after, as separate reads may (decision on the document model).
public sealed class BeforeAndAfterThePositionTests
{
    public static IEnumerable<TheoryDataRow<string, string>> Cases =>
        from node in new[] { "master", "child" }
        from point in new[]
        {
            nameof(PublicationPointEnum.AfterNewEntries),
            nameof(PublicationPointEnum.AfterFirstChange),
            nameof(PublicationPointEnum.BeforePosition),
            nameof(PublicationPointEnum.AfterPosition),
        }
        select new TheoryDataRow<string, string>(node, point);

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Reader_during_the_publication_of_a_batch_sees_no_member_in_its_new_state_before_its_position_and_every_member_once_it_begins_after(string node, string point)
    {
        await using var nodes = await BatchNodes.OpenAsync(node);
        var reader = nodes.Reader;
        var items = reader.Set<Item>();

        using var held = HeldPublication.Arm(reader, Enum.Parse<PublicationPointEnum>(point));
        var commit = OwnThread.Run(() => OwnThread.Wait(Members(nodes.Master).CommitAsync()));

        await held.ReachedAsync();

        var enumeration = OwnThread.Run(() => items.Enumerate().ToList());
        var byKey = new List<Task<Item?>>();

        foreach (var id in Replaced.Concat(Inserted).Concat(Deleted))
        {
            byKey.Add(await StartAsync(reader, () => items.Get(id)));
        }

        var pair = await StartAsync(reader, () => (items.Get(2L), items.Get(1L)));
        var newTag = await StartAsync(reader, () => items.Index("ByTag").Find(IndexKey.Equal("new"), new LatticeFindOptions()));
        var firstOfNewTag = await StartAsync(reader, () => items.Index("ByTag").Find(IndexKey.Equal("new"), new LatticeFindOptions { Limit = 1 }));
        var newGroup = await StartAsync(reader, () => items.Index("ByGroup").Find(IndexKey.All.Range(IndexBound.Inclusive(2L), IndexBound.Inclusive(2L)), new LatticeFindOptions()));
        var doomed = await StartAsync(reader, () => items.Index("ByTag").Find(IndexKey.Equal("doomed"), new LatticeFindOptions()));

        // The item that is no member, while the publication is held.
        Assert.Equal(("old", 1L), StateOf(items.Get(Other)));

        held.Release();

        var written = await commit.WaitAsync(Bound);

        await reader.WaitForPositionAsync(written.Position).AsTask().WaitAsync(Bound);

        foreach (var read in byKey)
        {
            await read.WaitAsync(Bound);
        }

        var (first, second) = await pair.WaitAsync(Bound);

        if (Equals(StateOf(first), After(2)))
        {
            Assert.Equal(After(1), StateOf(second));
        }

        ExpectMembersInTheirOrder(await newTag.WaitAsync(Bound), InNewTag);
        ExpectMembersInTheirOrder(await newGroup.WaitAsync(Bound), InNewTag);
        ExpectMembersInTheirOrder(await firstOfNewTag.WaitAsync(Bound), InNewTag);

        // Searches that begin once the batch is published.
        Assert.Equal(InNewTag, items.Index("ByTag").Find(IndexKey.Equal("new"), new LatticeFindOptions()).Items.Select(item => item.Id));
        Assert.Equal(InNewTag[..1], items.Index("ByTag").Find(IndexKey.Equal("new"), new LatticeFindOptions { Limit = 1 }).Items.Select(item => item.Id));
        Assert.Equal(InNewTag, items.Index("ByGroup").Find(IndexKey.All.Range(IndexBound.Inclusive(2L), IndexBound.Inclusive(2L)), new LatticeFindOptions()).Items.Select(item => item.Id));

        await doomed.WaitAsync(Bound);
        await enumeration.WaitAsync(Bound);
    }

    // Starts the read on a thread of its own and returns once it has taken its first root inside the engine,
    // or ended: the read switch tells the first. A default handle is no root: the enumeration offers one at
    // the end of its table, and the switch then arms itself again for the read it waits for.
    private static async Task<Task<T>> StartAsync<T>(EngineDatabase database, Func<T> read)
    {
        var inside = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        void Inside(RootHandle handle)
        {
            if (handle.Equals(default(RootHandle)))
            {
                database.ArmReadSwitch(Inside);

                return;
            }

            inside.TrySetResult();
        }

        database.ArmReadSwitch(Inside);

        var started = OwnThread.Run(read);

        await Task.WhenAny(inside.Task, started).WaitAsync(Bound);

        return started;
    }
}
