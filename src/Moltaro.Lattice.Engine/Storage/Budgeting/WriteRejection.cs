namespace Moltaro.Lattice.Storage.Budgeting;

// The outcome of a write that a limit of the instance refused, as its caller reports it: WriteRejected
// with the limit and the message that names it. A BudgetRefusedException is what a structure throws;
// this is what the write it refused ends in.
internal static class WriteRejection
{
    public static LatticeException Of(LatticeLimitEnum limit) => new(
        LatticeErrorEnum.WriteRejected,
        limit == LatticeLimitEnum.RootSlots
            ? "The write needs another root slot, and none is available."
            : "The write needs more memory than the instance can hold.")
    {
        Limit = limit,
    };
}
