using System.Buffers;
using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Engine.Writes.Journaling;

namespace Moltaro.Lattice.Engine.Persistence.Calls;

// One read of the journal, of the entries after the position given through the last: adds the IDs of the roots they deleted to
// the removals of the batch. The whole enumeration runs inside the call, with no change of thread for an entry, and the call
// leaves it, also when nobody waits for it any more. An entry that does not open or lies past the interval fails the call.
internal sealed class DeletesCall(ILatticePersistenceSession session, CallsOut callsOut, CheckpointBatch batch, int schemaVersion,
    ulong after, ulong last) : CheckpointCall(session, callsOut, batch)
{
    protected override async ValueTask SendAsync(CancellationToken cancellationToken)
    {
        var next = after + 1;
        await foreach (var entry in Session.ReadJournalAsync(after, last, cancellationToken).ConfigureAwait(false))
        {
            if (entry.Sequence != next || next > last || !Journal.TryOpen(entry, schemaVersion, out _, out var effects, out var effectCount))
            {
                throw DurableRecovery.Damaged();
            }

            AddDeletes(effects, effectCount);
            next++;

            // The deadline detects a stall.
            Report();
        }

        if (next != last + 1)
        {
            throw DurableRecovery.Damaged();
        }
    }

    private void AddDeletes(ReadOnlySequence<byte> effects, int effectCount)
    {
        var input = new SequenceReader<byte>(effects);
        for (var index = 0; index < effectCount; index++)
        {
            if (!Journal.TryReadEffect(ref input, out var effect))
            {
                throw DurableRecovery.Damaged();
            }

            if (effect.Kind == ChangeKindEnum.Delete)
            {
                Batch!.AddRemoval(effect.LifetimeNumber);
            }
        }
    }
}
