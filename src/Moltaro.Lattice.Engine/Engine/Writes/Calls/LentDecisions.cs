using Moltaro.Lattice.Engine.Writes.Journaling;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Engine.Writes.Calls;

// The decisions of one group, which the coordinator adds in position order under the lock of the writes and lends to the
// provider. The entries of the successes keep what the preparation charged for them until the decisions are let go.
internal sealed class LentDecisions(int capacity, MemoryBudget budget)
{
    private readonly LatticePersistenceDecision[] _decisions = new LatticePersistenceDecision[capacity];
    private int _count;

    public ReadOnlyMemory<LatticePersistenceDecision> Memory => _decisions.AsMemory(0, _count);

    // The first operation of the group: its receipt stands for the whole transaction.
    public LatticeOperationId First => _decisions[0].Admission.OperationId;

    public ulong Successes
    {
        get
        {
            var successes = 0UL;
            foreach (var decision in Memory.Span)
            {
                if (decision.Effects.HasValue)
                {
                    successes++;
                }
            }

            return successes;
        }
    }

    public void Add(LatticePersistenceDecision decision) => _decisions[_count++] = decision;

    public void LetGo()
    {
        foreach (var decision in Memory.Span)
        {
            if (decision.Effects is { } effects)
            {
                Journal.Release(effects, budget);
            }
        }

        Array.Clear(_decisions);
    }
}
