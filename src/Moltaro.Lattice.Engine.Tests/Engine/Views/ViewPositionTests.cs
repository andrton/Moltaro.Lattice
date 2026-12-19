using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Engine.Tests.Engine.Batches;
using Moltaro.Lattice.Engine.Tests.Engine.Protection;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.TestSupport.Positions;
using static Moltaro.Lattice.Engine.Tests.Engine.Batches.BatchSchema;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Views;

public sealed class ViewPositionTests
{
    [Theory]
    [InlineData("master", false)]
    [InlineData("child", false)]
    [InlineData("master", true)]
    [InlineData("child", true)]
    public async Task A_view_of_an_unpublished_batch_member_waits_for_publication_or_reports_the_fault(string node, bool fail)
    {
        await using var nodes = await BatchNodes.OpenAsync(node);
        var items = nodes.Reader.Set("Item");
        var runs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var state = (Reader: nodes.Reader, Sequence: nodes.NextSequence, Entered: runs);
        using var held = HeldPublication.Arm(nodes.Reader, PublicationPointEnum.BeforePosition);
        var committing = OwnThread.Run(() => OwnThread.Wait(Members(nodes.Master).CommitAsync()));

        await held.ReachedAsync();
        var reading = await HeldRead.StartAtTheRootAsync(nodes.Reader, () =>
        {
            var found = items.TryView(2L, state, static (view, context) =>
            {
                context.Entered.TrySetResult();
                Assert.True(PositionSequence.Of(context.Reader.Position) >= context.Sequence);
                return (view["Tag"].GetString(), view["Group"].Get<long>(), view.Revision);
            }, out var result);

            return (Found: found, Result: result);
        });

        Assert.False(reading.IsCompleted);
        Assert.False(runs.Task.IsCompleted);

        if (fail)
        {
            using (var early = HeldPublication.Arm(nodes.Reader, PublicationPointEnum.AfterFault))
            {
                held.Fail();
                await early.ReachedAsync();
                Assert.Equal(LatticeDatabaseStateEnum.Faulted, nodes.Reader.State);

                var unavailable = await Assert.ThrowsAsync<LatticeException>(() => reading.WaitAsync(Bound));
                Assert.Equal(LatticeErrorEnum.Unavailable, unavailable.Error);
                Assert.False(runs.Task.IsCompleted);

                LatticeViewFunc<LatticeRecordView, long> unexpected = static _ =>
                    throw new InvalidOperationException("A faulted database ran a viewer.");

                foreach (var key in new[] { 2L, Other, long.MaxValue })
                {
                    var direct = Assert.Throws<LatticeException>(() => items.TryView(key, unexpected, out _));
                    Assert.Equal(LatticeErrorEnum.Unavailable, direct.Error);
                }
            }

            if (nodes.Child is null)
            {
                var failedWrite = await Assert.ThrowsAsync<LatticeException>(() => committing.WaitAsync(Bound));
                Assert.Equal(LatticeErrorEnum.IndeterminateOutcome, failedWrite.Error);
            }
            else
            {
                await committing.WaitAsync(Bound);
            }

            return;
        }

        held.Release();
        await committing.WaitAsync(Bound);
        var answer = await reading.WaitAsync(Bound);

        Assert.True(answer.Found);
        Assert.True(runs.Task.IsCompleted);
        Assert.Equal(After(2), (answer.Result.Item1, answer.Result.Item2));
        Assert.True(items.TryGet(2L, out _, out var revision));
        Assert.True(items.TryGet(1L, out _, out var otherMember));
        Assert.NotEqual(otherMember, revision);
        Assert.Equal(revision, answer.Result.Revision);
    }

    [Theory]
    [InlineData("master")]
    [InlineData("child")]
    public async Task A_view_started_at_the_published_batch_cut_sees_the_member_and_its_revision(string node)
    {
        await using var nodes = await BatchNodes.OpenAsync(node);
        var items = nodes.Reader.Set("Item");
        using var held = HeldPublication.Arm(nodes.Reader, PublicationPointEnum.AfterPosition);
        var committing = OwnThread.Run(() => OwnThread.Wait(Members(nodes.Master).CommitAsync()));

        await held.ReachedAsync();
        var reading = OwnThread.Run(() =>
        {
            var found = items.TryView(2L, static view =>
                (Tag: view["Tag"].GetString(), Group: view["Group"].Get<long>(), view.Revision), out var result);

            return (Found: found, Result: result);
        });
        var answer = await reading.WaitAsync(Bound);

        Assert.True(answer.Found);
        Assert.Equal(After(2), (answer.Result.Tag, answer.Result.Group));
        Assert.True(items.TryGet(2L, out _, out var revision));
        Assert.True(items.TryGet(1L, out _, out var otherMember));
        Assert.NotEqual(otherMember, revision);
        Assert.Equal(revision, answer.Result.Revision);

        held.Release();
        await committing.WaitAsync(Bound);
    }

    [Fact]
    public async Task A_view_retries_a_negative_lookup_if_the_position_changes_before_it_can_confirm_a_miss()
    {
        await using var database = await StampSchema.OpenAsync();
        var stamps = database.Set("NamedStamp");
        var key = StampSchema.NameOf(1);
        using var cut = new ViewerPause();

        // The protected lookup offers the read switch with a default handle after its
        // candidate miss and before the clock sample that confirms the miss.
        database.ArmReadSwitch(handle =>
        {
            Assert.Equal(default, handle);
            cut.Hold();
        });

        var reading = OwnThread.Run(() =>
        {
            var found = stamps.TryView(key, static view => (Number: view["Number"].Get<long>(), view.Revision), out var result);

            return (Found: found, Result: result);
        });
        await cut.EnteredAsync(reading);

        await OwnThread.Run(() => OwnThread.Wait(stamps.InsertAsync(StampSchema.RecordOf(stamps.EntityType, 1, 27)))).WaitAsync(Bound);
        cut.Release();

        var answer = await reading.WaitAsync(Bound);
        Assert.True(answer.Found);
        Assert.Equal(27L, answer.Result.Number);
        Assert.True(stamps.TryGet(key, out _, out var revision));
        Assert.Equal(revision, answer.Result.Revision);
    }

    [Fact]
    public async Task A_view_that_found_an_entry_then_meets_its_tombstone_finds_nothing_and_runs_no_viewer()
    {
        await using var database = await StampSchema.OpenAsync();
        var stamps = database.Set("NamedStamp");
        var key = StampSchema.NameOf(1);
        await stamps.InsertAsync(StampSchema.RecordOf(stamps.EntityType, 1, 0));

        using var held = await HeldRead.StartAsync(database, () =>
        {
            var found = stamps.TryView<string, long>(key, static _ => throw new InvalidOperationException("An absent record ran the viewer."), out var number);

            return found ? number : null;
        });

        await OwnThread.Run(() => OwnThread.Wait(stamps.DeleteAsync(key))).WaitAsync(Bound);
        await OwnThread.Run(() => OwnThread.Wait(stamps.InsertAsync(StampSchema.RecordOf(stamps.EntityType, 2, 1)))).WaitAsync(Bound);

        Assert.Null(await held.ReleaseAsync());
    }
}
