using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Engine.Indexes;
using Moltaro.Lattice.Engine.Tests.Engine.Indexes.UniqueReads.Relays;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Roots;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.UniqueReads.SmallLeaves;

// The read of the engine by the full key of ByNumber (EntityTable.TryTakeOwner), written again with a rule that may be too weak
// (LookRuleEnum): it shows that the steps of SteppedRead meet the courses the rule of the engine is there for, and counts what
// let each absence be said.
internal sealed class CopiedLook(SteppedRead reads, LookRuleEnum rule)
{
    public int OverOneLeaf { get; private set; }

    public int AtTheSamePosition { get; private set; }

    public int WithTheSameFirstLeaf { get; private set; }

    // Looks that went over more than two leaves while the position moved.
    public int OverMoreLeaves { get; private set; }

    public int Repeated { get; private set; }

    public SlotOwner Find(long number)
    {
        var parts = reads.Reader.Parts!;
        var table = parts.Tables.Stored(1);
        var index = table.Indexes[0];
        var key = LeafSchema.KeyOf(number);
        Span<byte> scratch = stackalloc byte[SearchKey.ScratchBytes];
        var search = new SearchKey(index.Layout, key, default(RootHandle), scratch);
        var slot = parts.Epochs.Enter();

        try
        {
            while (true)
            {
                var position = parts.Clock.Sequence;
                var walk = new OwnerWalk(index, search);
                var changedSince = false;

                while (walk.TryNext(out var identity))
                {
                    parts.Epochs.OfferReadSwitch(identity);
                    var stamp = Take(parts, identity, out var state, out var root);

                    if (state == RootStateEnum.Live && index.HasKey(new RootReader(parts.Arena, table.Layout, root), search))
                    {
                        return OwnerOf(parts, table, root);
                    }

                    changedSince |= stamp > position;
                }

                if (!changedSince)
                {
                    parts.Epochs.OfferReadSwitch(default);

                    if (IsAbsent(parts, ref walk, position))
                    {
                        return default;
                    }
                }

                Repeated++;
            }
        }
        finally
        {
            parts.Epochs.Exit(slot);
        }
    }

    private bool IsAbsent(DatabaseParts parts, scoped ref OwnerWalk walk, ulong position)
    {
        if (!walk.HasCrossed)
        {
            OverOneLeaf++;
            return true;
        }

        if (parts.Clock.Sequence == position)
        {
            AtTheSamePosition++;
            return true;
        }

        if (rule == LookRuleEnum.StampsAlone)
        {
            return true;
        }

        var offers = reads.Offers;
        var isTheSame = walk.TryGoBack();

        // The walk offers the switch before it reads the first of exactly two leaves again.
        if (reads.Offers == offers)
        {
            OverMoreLeaves++;
            return false;
        }

        if (!isTheSame && rule != LookRuleEnum.RootsAlone)
        {
            return false;
        }

        while (rule != LookRuleEnum.LeafAlone && walk.TryNext(out var identity))
        {
            // The engine offers no switch here. The leaf of a weaker rule can hold a root the look has not met.
            parts.Epochs.OfferReadSwitch(identity);

            if (Take(parts, identity, out _, out _) > position)
            {
                return false;
            }
        }

        WithTheSameFirstLeaf++;

        return true;
    }

    // As EntityTable.TakeEntry: the state and the root of one stamp, once its position is published.
    private static ulong Take(DatabaseParts parts, RootHandle identity, out RootStateEnum state, out ArenaAddress root)
    {
        ref var entry = ref parts.Roots.EntryOfSlot(identity.Slot);
        var backoff = default(SpinWait);

        while (true)
        {
            var stamp = entry.AcquireLastMutation();

            if (stamp != EntityTable.MutationInProgress && stamp <= parts.Clock.Sequence)
            {
                state = entry.AcquireState(out _);
                root = entry.AcquireRoot();

                if (entry.AcquireLastMutation() == stamp)
                {
                    return stamp;
                }
            }

            Assert.False(parts.Epochs.Lifecycle.Read().IsFaulted, "The node faulted.");
            backoff.SpinOnce();
        }
    }

    private SlotOwner OwnerOf(DatabaseParts parts, EntityTable table, ArenaAddress root)
    {
        Assert.True(reads.Reader.Schema.TryGetEntityType("Berth", out var type));
        var values = new object?[type.FieldsByOrdinal.Length];
        RootValues.Read(new RootReader(parts.Arena, table.Layout, root), type, values);

        return new SlotOwner((long)values[type.GetField("Id").Ordinal]!, (long)values[type.GetField("Turn").Ordinal]!);
    }
}
