namespace Moltaro.Lattice.Storage.Budgeting;

internal static class LockBudget
{
    // 4,096 queued requests retained 2,016 bytes each across both endpoints
    // before transport. Reserve that much at each end for the claim, its
    // queue entries, deadline and cleanup, plus the retained UTF-16 name.
    public static long ClaimBytes(string name) => 2_048L + name.Length * sizeof(char);

    // Two 64-bit references, the reply value and queue overhead.
    public const long ReplyBytes = 96;

    // A burst of 2,048 registrations allocated 267 B each, 403 B with
    // settlement waiting on a joined original (Release, .NET 10 x64).
    public const long RegistrationBytes = 512;
}
