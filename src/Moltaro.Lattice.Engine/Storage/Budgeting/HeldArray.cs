namespace Moltaro.Lattice.Storage.Budgeting;

// One managed array that a structure which grows with the data holds, as that structure reports it
// (ReportHeld): the structure, the element type and the length. A List<T> is reported by its
// Capacity. A test sizes each one by its own rule to check the charge of the budget against what
// the engine holds.
internal readonly record struct HeldArray(string Owner, Type ElementType, int Length)
{
    // Adds the array to held, when it is given, and returns the bytes the budget charges for it
    // (MemoryBudget.ArrayBytes): a structure that reports through it walks its arrays once for both its
    // inspection and its charge.
    public static long Report<T>(List<HeldArray>? held, string owner, int length)
    {
        held?.Add(new HeldArray(owner, typeof(T), length));
        return MemoryBudget.ArrayBytes<T>(length);
    }
}
