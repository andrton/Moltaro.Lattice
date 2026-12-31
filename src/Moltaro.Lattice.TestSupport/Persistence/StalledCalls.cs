namespace Moltaro.Lattice.TestSupport.Persistence;

// Why a test of a call to the store that does not return is skipped.
internal static class StalledCalls
{
    public const string? NotGivenUpYet = "A call to the store is not given up yet: the engine waits for it until the provider returns.";
}
