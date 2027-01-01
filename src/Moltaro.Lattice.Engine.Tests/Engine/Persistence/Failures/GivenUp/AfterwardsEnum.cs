namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp;

// What has come of a commit given up, and of its master, by the time the call returns.
public enum AfterwardsEnum
{
    // The store had it, and its receipt settled the group.
    Settled,

    // The store did not have it, and another call sent the group again.
    SentAgain,

    // The store was not reached.
    Faulted,

    // The master was closed while the call was out.
    Closed,
}
