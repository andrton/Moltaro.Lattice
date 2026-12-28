namespace Moltaro.Lattice.Storage.Budgeting;

// A controlled refusal before publication. An allocator exception is a different failure.
internal sealed class BudgetRefusedException(LatticeLimitEnum limit) : Exception
{
    public LatticeLimitEnum Limit { get; } = limit;

    // The same for the caller of an open, with what the memory did not hold.
    public static LatticeException Explained(string message) =>
        new(LatticeErrorEnum.Unavailable, message, new BudgetRefusedException(LatticeLimitEnum.Memory));

    // Whether something failed because its memory was refused, by a limit of the instance or by the system.
    public static bool IsCauseOf(Exception failure) =>
        failure is BudgetRefusedException or OutOfMemoryException || failure.InnerException is BudgetRefusedException;
}
