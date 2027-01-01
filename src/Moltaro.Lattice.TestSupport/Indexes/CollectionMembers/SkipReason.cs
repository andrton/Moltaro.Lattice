namespace Moltaro.Lattice.TestSupport.Indexes.CollectionMembers;

// Why the tests of an index over the members of a collection that need the engine do not run.
internal static class SkipReason
{
    public const string MemberIndexes = "An index over the members of a collection is in the contract and not in the engine yet.";
}
