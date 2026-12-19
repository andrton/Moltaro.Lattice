using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Batches;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Closing;

// CloseAsync ends the admission of reads by the time it exposes Closed, as WriteAdmissionTests states for
// writes. The close of a child is held there, before its parts are let go of.
public sealed class ReadAdmissionTests
{
    private const long ExistingKey = 1;

    [Fact]
    public async Task New_views_searches_and_first_enumeration_steps_after_Closed_are_ObjectDisposedException_and_run_no_viewer()
    {
        using var gate = new HeldEngineCallback();
        await using var master = await ReplicationNodes.OpenMasterAsync(BatchSchema.Schema);
        var inserted = await master.Set<BatchSchema.Item>().InsertAsync(BatchSchema.Of(ExistingKey, "visible", group: 1));
        await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!, new EngineTestInputs
        {
            AfterCloseStatePublication = gate.Hold,
        });
        await child.WaitForPositionAsync(inserted.Position, Bound);

        var typed = child.Set<BatchSchema.Item>();
        var named = child.Set("Item");
        var typedIndex = typed.Index("ByTag");
        var namedIndex = named.Index("ByTag");
        var key = IndexKey.Equal("visible");
        var callbacks = 0;
        LatticeViewFunc<ItemView, long> typedViewer = view =>
        {
            callbacks++;
            return view.Id;
        };
        LatticeViewFunc<LatticeRecordView, long> namedViewer = view =>
        {
            callbacks++;
            return view["Id"].Get<long>();
        };

        Assert.True(typed.TryView(ExistingKey, typedViewer, out _));
        Assert.True(named.TryView(ExistingKey, namedViewer, out _));
        Assert.Equal(2, callbacks);

        using var heldSteps = typed.Enumerate().GetEnumerator();
        var closing = OwnThread.Run(() => child.CloseAsync().AsTask()).Unwrap();
        try
        {
            await gate.ReachedAsync(closing);
            Assert.Equal(LatticeDatabaseStateEnum.Closed, child.State);

            Assert.Throws<ObjectDisposedException>(() => typed.TryView(ExistingKey, typedViewer, out _));
            Assert.Throws<ObjectDisposedException>(() => named.TryView(ExistingKey, namedViewer, out _));
            Assert.Throws<ObjectDisposedException>(() => typedIndex.Find(key).ToList());
            Assert.Throws<ObjectDisposedException>(() => namedIndex.Find(key).ToList());
            Assert.Throws<ObjectDisposedException>(() => typedIndex.Find(key, new LatticeFindOptions()));
            Assert.Throws<ObjectDisposedException>(() => namedIndex.Find(key, new LatticeFindOptions()));
            Assert.Throws<ObjectDisposedException>(() => typed.Index("ByTag").Find(key, new LatticeFindOptions()));
            Assert.Throws<ObjectDisposedException>(() => heldSteps.MoveNext());
            Assert.Throws<ObjectDisposedException>(() => named.Enumerate().ToList());
            Assert.Equal(2, callbacks);
            Assert.False(gate.HasContinued);
        }
        finally
        {
            gate.Release();
            await closing.WaitAsync(Bound);
        }
    }
}
