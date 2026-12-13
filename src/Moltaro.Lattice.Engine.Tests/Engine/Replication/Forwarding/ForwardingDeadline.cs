using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding;

// Move only the child's clock. Master delivery and local application have separate budgets.
internal static class ForwardingDeadline
{
    internal const string Pending = "The child does not yet bound a forwarded write.";
    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);
    internal static readonly TimeSpan Tick = TimeSpan.FromTicks(1);

    internal static LatticeDatabaseOptions Options(Uri address) => new()
    {
        Role = LatticeRoleEnum.Child,
        PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
        MasterUri = address,
        SlowPeerTimeout = Interval,
    };

    internal static async Task ExpectFailureAsync(Task writing, LatticeErrorEnum expected)
    {
        var failure = await Assert.ThrowsAsync<LatticeException>(() => writing.WaitAsync(Bound));
        Assert.Equal(expected, failure.Error);
        Assert.Null(failure.CommittedPosition);
    }
}
