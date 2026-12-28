namespace Moltaro.Lattice.TestSupport.Lanes;

// The size of a probe: the one it has in every run, or the one that an environment variable gives it for a long run by hand.
internal static class LongRun
{
    public static int Number(string variable, int otherwise) =>
        int.TryParse(Environment.GetEnvironmentVariable(variable), out var given) ? given : otherwise;
}
