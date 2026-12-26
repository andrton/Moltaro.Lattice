using Moltaro.Lattice.Replication.Load;

namespace Moltaro.Lattice.Engine.Child;

// What a master answered to the Hello of a child (MasterConnector): the link the child follows it over, or why the two
// cannot go together, for the caller of an open and as the status of a child that has been Ready. End is what the master
// says to a child that comes back, which loads nothing: where it goes on, and when it has caught up.
internal readonly record struct MasterAnswer(MasterLink? Link, LoadEndBody End, LatticeException? Refusal, LatticeStatusReasonEnum Reason)
{
    public static MasterAnswer Refused(LatticeErrorEnum error, string message, LatticeStatusReasonEnum reason) =>
        new(null, default, new LatticeException(error, message), reason);
}
