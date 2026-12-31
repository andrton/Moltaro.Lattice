using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Engine.Tests.Engine.Batches;
using Moltaro.Lattice.Storage;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.UniqueReads.SmallLeaves;

// Lets the publications of the node that reads go on step by step while the read stands: a whole batch, or a batch up to one
// of the places of a publication, where it stands until a later step. On a child more transactions may wait behind the one
// that stands, and the child then applies them in a row. One thread at a time takes a step.
internal sealed class SteppedPublications(LeafNodes nodes, Crowd crowd, Random random)
{
    private static readonly PublicationPointEnum[] Points =
        [PublicationPointEnum.AfterNewEntries, PublicationPointEnum.AfterFirstChange, PublicationPointEnum.BeforePosition, PublicationPointEnum.AfterPosition];

    private readonly EngineDatabase _reader = nodes.Reader;

    private HeldPublication? _held;

    private PublicationPointEnum _point;

    // On a master the batch whose publication stands.
    private Task _committing = Task.CompletedTask;

    // What was done, for the message of a failure.
    public List<string> Told { get; } = [];

    public async Task StepAsync()
    {
        if (_held is null)
        {
            await FinishAsync();

            if (random.Next(2) == 0)
            {
                await crowd.WriteAsync();
                Told.Add(crowd.LastWrite);
                await FinishAsync();
            }
            else
            {
                await HoldABatchAsync();
            }

            return;
        }

        await _held.ReachedAsync();

        if (nodes.Child is not null && random.Next(3) == 0)
        {
            await crowd.WriteAsync();
            Told.Add($"{crowd.LastWrite}, which waits");
        }
        else
        {
            await GoOnAsync();
        }
    }

    // The node that reads is at the position of the master, and its last publication is over.
    public async Task FinishAsync()
    {
        if (_held is { } held)
        {
            _held = null;
            await held.ReachedAsync();
            held.Release();
            Told.Add("the end of every publication");
        }

        await _committing.WaitAsync(Bound);
        _committing = Task.CompletedTask;
        await _reader.WaitForPositionAsync(nodes.Master.Position, Bound);

        // Under the lock of the writes, so that the removal of the old entries is over too.
        _ = LeafSchema.TreeOf(_reader);
    }

    // Called before the read takes a root, with that root, and with all it has met before it may take those of its first leaf
    // again. The read waits for a publication that has stored such a root, or has still to store that of a new berth, and
    // stands before its position: that publication goes on.
    public void LetTheReadGo(IReadOnlyCollection<RootHandle> roots)
    {
        if (_held is not { } held || !roots.Any(Waits))
        {
            return;
        }

        _held = _point != PublicationPointEnum.AfterPosition && random.Next(2) == 0 ? HeldPublication.Arm(_reader, PublicationPointEnum.AfterPosition) : null;
        _point = PublicationPointEnum.AfterPosition;
        held.Release();
        Told.Add(_held is null ? "the read needs the end of the publication" : "the read needs the position");
    }

    // Ends what stands, for a test that has failed.
    public async Task AbandonAsync()
    {
        _held?.Release();
        await _committing.WaitAsync(Bound).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    private bool Waits(RootHandle root)
    {
        var parts = _reader.Parts!;
        var stamp = parts.Roots.EntryOfSlot(root.Slot).AcquireLastMutation();

        return stamp == EntityTable.MutationInProgress || stamp > parts.Clock.Sequence;
    }

    private async Task HoldABatchAsync()
    {
        _point = Points[random.Next(Points.Length)];
        var held = HeldPublication.Arm(_reader, _point);

        if (nodes.Child is null)
        {
            _committing = OwnThread.Run(crowd.WriteAsync);
        }
        else
        {
            await crowd.WriteAsync();
        }

        await held.ReachedAsync();
        _held = held;
        Told.Add($"{crowd.LastWrite}, which stands at {_point}");
    }

    private async Task GoOnAsync()
    {
        var position = (long)_reader.Position.Sequence;
        var isLast = crowd.Sequence == (_point == PublicationPointEnum.AfterPosition ? position : position + 1);

        // Where another publication follows, a place that is not after this one is a place of that other one.
        var points = Points.Where(point => point > _point || !isLast).ToArray();

        if (points.Length == 0 || random.Next(3) == 0)
        {
            await FinishAsync();
            return;
        }

        var held = _held!;
        _point = points[random.Next(points.Length)];
        _held = HeldPublication.Arm(_reader, _point);
        held.Release();
        await _held.ReachedAsync();
        Told.Add($"on to {_point} after {_reader.Position.Sequence}");
    }
}
