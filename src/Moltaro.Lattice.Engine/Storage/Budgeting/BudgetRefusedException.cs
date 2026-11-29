namespace Moltaro.Lattice.Storage.Budgeting;

// A controlled refusal before publication. An allocator exception is a different failure.
internal sealed class BudgetRefusedException(LatticeLimitEnum limit) : Exception
{
    public LatticeLimitEnum Limit { get; } = limit;

    // The outcome of a write the limit refused, as its caller reports it.
    public static LatticeException WriteRejected(LatticeLimitEnum limit) => new(
        LatticeErrorEnum.WriteRejected,
        limit == LatticeLimitEnum.RootSlots
            ? "The write needs another root slot, and none is available."
            : "The write needs more memory than the instance can hold.")
    {
        Limit = limit,
    };
}
