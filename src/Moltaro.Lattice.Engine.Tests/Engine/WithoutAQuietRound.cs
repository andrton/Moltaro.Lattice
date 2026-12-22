namespace Moltaro.Lattice.Engine.Tests.Engine;

// The one reason of the tests of reads that end without a round in which nothing is published, while the engine
// still waits for such a round.
internal static class WithoutAQuietRound
{
    public const string Pending = "S33E step 2: a read ends without a quiet round.";
}
