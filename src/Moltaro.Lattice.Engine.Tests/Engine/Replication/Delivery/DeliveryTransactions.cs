using Moltaro.Lattice.Engine.Delivery;
using Moltaro.Lattice.Replication.Transactions;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Delivery;

internal static class DeliveryTransactions
{
    // A transaction of the sequence with effects of the length given, as a write appends it in the hold
    // that publishes it: its header, then its effects, whose bytes the tail does not read.
    public static void Append(DeliveryTail tail, ulong sequence, long effectsLength)
    {
        tail.Begin(sequence, effectsLength);
        TransactionFormat.WriteHeader(tail.GetSpan(TransactionFormat.HeaderSize), sequence, effectsLength, effectCount: 1);
        tail.Advance(TransactionFormat.HeaderSize);

        for (var left = effectsLength; left > 0;)
        {
            var count = (int)Math.Min(tail.GetSpan().Length, left);

            tail.Advance(count);
            left -= count;
        }

        tail.Commit();
    }
}
