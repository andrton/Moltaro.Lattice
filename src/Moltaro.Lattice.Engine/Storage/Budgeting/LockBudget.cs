namespace Moltaro.Lattice.Storage.Budgeting;

internal static class LockBudget
{
    // 4,096 queued requests retained 2,016 bytes each across both endpoints
    // before transport. Reserve that much at each end for the claim, its
    // queue entries, deadline and cleanup, plus the retained UTF-16 name.
    public static long ClaimBytes(string name) => 2_048L + name.Length * sizeof(char);

    // Two 64-bit references, the reply value and queue overhead.
    public const long ReplyBytes = 96;

    // In a burst of 2,048 registrations the group cost 200 B and each
    // unsettled join added 136 B (Release, .NET 10 x64). Allow a group per write.
    public const long RegistrationBytes = 512;

    // A burst of 4,096 locks left 8,419 table slots after release. Keep
    // ordinary small buffers reusable, then shrink geometrically on drain
    // so the total copying stays linear in the burst.
    private static bool Sparse(int capacity, int count) => capacity > 32 && count <= capacity / 4;

    public static void Trim<TKey, TValue>(Dictionary<TKey, TValue> table) where TKey : notnull
    {
        if (Sparse(table.Capacity, table.Count))
        {
            table.TrimExcess();
        }
    }

    public static void Trim<T>(Queue<T> queue)
    {
        if (Sparse(queue.Capacity, queue.Count))
        {
            queue.TrimExcess();
        }
    }

    public static void Trim<T>(HashSet<T> set)
    {
        if (Sparse(set.Capacity, set.Count))
        {
            set.TrimExcess();
        }
    }
}
