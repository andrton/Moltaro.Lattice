using System.Runtime.CompilerServices;
using Moltaro.Lattice.Engine.Indexes;
using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Engine.Entities;

// The indexes over the members of a collection in a publication (Indexes.SecondaryIndex.Members.cs). A change takes as many
// entries in such an index as it brings and takes away keys, so what it does is kept with it, in memory charged to the budget
// from its decision until it is published or given back (PreparedChange.Members, ReleaseMembers). Apart from the indexes over
// fields, and never inlined into what they share, so that an entity type without such an index keeps its code.
internal sealed partial class ChangePublisher
{
    // Whether an entity type of the database has an index over members.
    private readonly bool _overMembers;

    // TryReserveWithIndexes in a database with an index over members: every change is decided for those first, and what they
    // need is reserved last, after the check of the unique values. Whenever it does not end Reserved, nothing of it is held.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private ReservationEnum TryReserveWithMembers(Span<PreparedChange> changes, bool checksUnique, out TakenValue taken, UniqueClaims? claims)
    {
        var reserved = false;

        try
        {
            if (!_indexesDeferred)
            {
                foreach (ref var change in changes)
                {
                    DecideMembers(ref change);
                }
            }

            var outcome = TryReserveWithIndexes(changes, checksUnique, out taken, claims);

            if (outcome != ReservationEnum.Reserved)
            {
                return outcome;
            }

            reserved = TryReserveMembers(changes);

            return reserved ? ReservationEnum.Reserved : ReservationEnum.RefusedForMemory;
        }
        finally
        {
            if (!reserved)
            {
                ReleaseMembers(changes);
            }
        }
    }

    // What the change does to each index over members of its entity type, recorded with it.
    private void DecideMembers(ref PreparedChange change)
    {
        var indexes = change.Table.MemberIndexes;

        for (var index = 0; index < indexes.Length; index++)
        {
            if (indexes[index].KeepsEveryMember(change.Replaced, change.Root))
            {
                continue;
            }

            change.Members ??= _arena.Budget.Allocate<MemberChange>(indexes.Length);
            change.Members[index] = indexes[index].ChangeOfMembers(change.Replaced, change.Root);
        }
    }

    // Reserves what the changes take in the indexes over members, once everything else of them is reserved. False, or an
    // exception, with nothing of the changes reserved any more, the rest included.
    private bool TryReserveMembers(ReadOnlySpan<PreparedChange> changes)
    {
        var tables = TablesOf(changes);
        var indexes = 0;
        var reserved = false;

        try
        {
            foreach (var table in tables)
            {
                for (var index = 0; index < table.MemberIndexes.Length; index++)
                {
                    var (inserts, removes) = CountsOfMembers(changes, table, index);

                    if (!table.MemberIndexes[index].TryReserveEntries(inserts, removes))
                    {
                        return false;
                    }

                    indexes++;
                }
            }

            reserved = true;

            return true;
        }
        finally
        {
            if (!reserved)
            {
                ReleaseMemberEntries(changes, tables, indexes);
                ReleaseEntities(changes);
                ReleaseIndexes(changes, tables, tables.Length, 0);
            }
        }
    }

    // Gives back what the first indexes over members of the entity types given, as many as given, reserved for the changes.
    private static void ReleaseMemberEntries(ReadOnlySpan<PreparedChange> changes, ReadOnlySpan<EntityTable> tables, int indexes)
    {
        foreach (var table in tables)
        {
            for (var index = 0; index < table.MemberIndexes.Length && indexes > 0; index++, indexes--)
            {
                var (inserts, removes) = CountsOfMembers(changes, table, index);

                table.MemberIndexes[index].ReleaseEntries(inserts, removes);
            }
        }
    }

    // The part of Release for the indexes over members.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void WithdrawMembers(ReadOnlySpan<PreparedChange> changes, ReadOnlySpan<EntityTable> tables)
    {
        ReleaseMemberEntries(changes, tables, int.MaxValue);
        ReleaseMembers(changes);
    }

    // The memory of what the changes do to the indexes over members goes back; a second call finds none. The one field of a
    // change that is written after its preparation, so that the record of a write can hold the next one.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ReleaseMembers(ReadOnlySpan<PreparedChange> changes)
    {
        foreach (ref readonly var change in changes)
        {
            if (change.Members is not { } members)
            {
                continue;
            }

            foreach (ref var decided in members.AsSpan())
            {
                decided.Release(_arena.Budget);
            }

            _arena.Budget.Release(members);
            Unsafe.AsRef(in change).Members = null;
        }
    }

    // The new entries in the indexes over members, of every change after the other new entries of all of them, and below the old
    // ones, before the first root they were made from is retired. Passes of their own: inside InstallNew and RemoveOld a batch
    // of deletes of a schema without such an index took 7 % longer (a rented ARM64 machine, 16 cores).
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void InstallMembers(ReadOnlySpan<PreparedChange> changes)
    {
        foreach (ref readonly var change in changes)
        {
            for (var index = 0; index < change.Members?.Length; index++)
            {
                change.Table.MemberIndexes[index].InstallNew(change.Members[index], change.Handle, change.Root);
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RemoveMembers(ReadOnlySpan<PreparedChange> changes)
    {
        foreach (ref readonly var change in changes)
        {
            for (var index = 0; index < change.Members?.Length; index++)
            {
                change.Table.MemberIndexes[index].RemoveOld(change.Members[index], change.Handle, change.Replaced);
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void TopUpMembers(ReadOnlySpan<PreparedChange> changes)
    {
        foreach (var table in TablesOf(changes))
        {
            for (var index = 0; index < table.MemberIndexes.Length; index++)
            {
                if (CountsOfMembers(changes, table, index) != (0, 0))
                {
                    table.MemberIndexes[index].TopUp();
                }
            }
        }
    }

    // The entries the changes of the entity type of the table bring and take away in its index over members at the place
    // given among those, together.
    private static (long Inserts, long Removes) CountsOfMembers(ReadOnlySpan<PreparedChange> changes, EntityTable table, int index)
    {
        var (inserts, removes) = (0L, 0L);

        foreach (ref readonly var change in changes)
        {
            if (ReferenceEquals(change.Table, table) && change.Members is { } members)
            {
                inserts += members[index].Inserts;
                removes += members[index].Removes;
            }
        }

        return (inserts, removes);
    }

    // Adds what the prepared changes given hold for the indexes over members.
    public static void ReportMembers(ReadOnlySpan<PreparedChange> changes, List<HeldArray> held)
    {
        foreach (ref readonly var change in changes)
        {
            if (change.Members is { } members)
            {
                held.Add(new HeldArray(nameof(PreparedChange), typeof(MemberChange), members.Length));

                foreach (ref readonly var decided in members.AsSpan())
                {
                    decided.ReportHeld(held);
                }
            }
        }
    }
}
