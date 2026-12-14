using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Storage.Budgeting;
using Moltaro.Lattice.Storage.Hashing;

namespace Moltaro.Lattice.Engine.Writes;

// The latest waiting admission of each entity, under the write lock. Each batch member
// has its own two links. A new arrival looks up the tails, but a write starting again
// must look behind its own places, even if a later batch has joined every chain.
// The latest of those predecessors decides its next wait (docs/design/write-path.md).
//
// The set holds positions in the waiting writes, so removing one releases its keys.
// Its array is charged separately. The links belong to the write and the batch member
// estimates. The last departure returns the table, including after a fault.
internal sealed class WaitingEntities(MemoryBudget budget)
{
    private readonly ChargedSet<Member> _tails = new(new ByEntity(), budget);

    public struct Links
    {
        public Member Older;
        public Member Newer;
    }

    public readonly record struct Member(PendingWrite Write, int Place)
    {
        public (EntityTable, EntityKey) Entity => Write.Members is { } members
            ? (members[Place].Table, members[Place].Key)
            : (Write.Table, Write.Key);

        public ref Links Links
        {
            get
            {
                if (Write.MemberLinks is { } links)
                {
                    return ref links[Place];
                }

                return ref Write.EntityLinks;
            }
        }
    }

    private sealed class ByEntity : IEqualityComparer<Member>
    {
        public bool Equals(Member left, Member right) => EntityComparer.Instance.Equals(left.Entity, right.Entity);

        public int GetHashCode(Member member) => EntityComparer.Instance.GetHashCode(member.Entity);
    }

    public PendingWrite? Predecessor(PendingWrite write, PendingWrite newest)
    {
        if (_tails.Count == 0)
        {
            // The budget could not hold the index. The admission list still has the exact order.
            for (var earlier = write.IsWaiter ? write.Older : newest; earlier is not null; earlier = earlier.Older)
            {
                if (earlier.SharesEntityWith(write))
                {
                    return earlier;
                }
            }

            return null;
        }

        PendingWrite? latest = null;
        var count = write.Members?.Length ?? 1;
        for (var place = 0; place < count; place++)
        {
            var member = new Member(write, place);
            Member earlier;
            if (write.IsWaiter)
            {
                earlier = member.Links.Older;
            }
            else
            {
                _tails.TryGet(member, out earlier);
            }

            if (earlier.Write is { } candidate && (latest is null || candidate.Admission > latest.Admission))
            {
                latest = candidate;
            }
        }

        return latest;
    }

    public void Add(PendingWrite write)
    {
        if (_tails.Count == 0 && write.Older is not null)
        {
            return;
        }

        try
        {
            if (write.Members is { } members)
            {
                write.MemberLinks = new Links[members.Length];
            }

            var count = write.Members?.Length ?? 1;
            for (var place = 0; place < count; place++)
            {
                var member = new Member(write, place);
                if (_tails.TryGet(member, out var previous))
                {
                    _tails.Remove(previous);
                    previous.Links.Newer = member;
                    member.Links.Older = previous;
                }

                _tails.Add(member);
            }
        }
        catch (Exception failure) when (failure is BudgetRefusedException or OutOfMemoryException)
        {
            // The group may already be dispatched. Losing room for the index cannot undo it.
            Release(write);
        }
    }

    // Before resolving a memory refusal, give back even the room used to order later
    // writes. They will keep their places in the admission list until it drains.
    public void Release(PendingWrite newest)
    {
        _tails.Release();
        for (var waiter = newest; waiter is not null; waiter = waiter.Older)
        {
            waiter.EntityLinks = default;
            waiter.MemberLinks = null;
        }
    }

    public void Remove(PendingWrite write)
    {
        if (_tails.Count == 0)
        {
            return;
        }

        var count = write.Members?.Length ?? 1;
        for (var place = 0; place < count; place++)
        {
            var member = new Member(write, place);
            var (older, newer) = (member.Links.Older, member.Links.Newer);
            if (older.Write is not null)
            {
                older.Links.Newer = newer;
            }

            if (newer.Write is not null)
            {
                newer.Links.Older = older;
            }
            else
            {
                _tails.Remove(member);
                if (older.Write is not null)
                {
                    _tails.Add(older);
                }
            }
        }

        write.EntityLinks = default;
        write.MemberLinks = null;
        if (_tails.Count == 0)
        {
            _tails.Release();
        }
    }

    public void ReportHeld(List<HeldArray> held) => _tails.ReportHeld(held);
}
