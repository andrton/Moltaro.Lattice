namespace Moltaro.Lattice.Tests.Indexes;

// Why the tests of what the contract of an index states and the engine does not do yet are skipped.
internal static class SkipReason
{
    public const string NewSearches =
        "Not implemented yet: a set of values in a key, a value added to a key, conditions on several indexes, and a read by the full key of a unique index.";
}
