namespace Moltaro.Lattice.TestSupport.Indexes;

// A key that asks for the beginning of a text, and the count of an index: in the contract and not in the engine yet. A test
// that needs one of them is skipped for the reason here. The searches that are held against a model run without both, and use
// them as soon as AreBuilt says so.
internal static class BeginningsAndCounts
{
    public const string SkipReason = "A key by the beginning of a text and the count of an index are in the contract and not in the engine yet.";

    // No constant, so that the compiler does not take what waits for it as unreachable.
    public static bool AreBuilt => false;
}
