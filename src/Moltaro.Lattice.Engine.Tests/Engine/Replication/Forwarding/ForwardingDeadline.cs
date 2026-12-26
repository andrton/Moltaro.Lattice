using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding;

// Move only the child's clock. Master delivery and local application have separate budgets.
internal static class ForwardingDeadline
{
    // Longer than any test runs: the master counts on the system's clock within what time a request has to be whole.
    internal static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    internal static readonly TimeSpan Tick = TimeSpan.FromTicks(1);

    internal static LatticeDatabaseOptions Options(Uri address) => new()
    {
        DatabaseName = TestOptions.DatabaseName,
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
