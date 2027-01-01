namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp.Opening;

// The steps of an open of a Durable master at which the provider has the thread, in their order.
public enum OpenStepEnum
{
    Acquire,
    FirstRow,
    LaterRow,
    FirstEntry,
    LaterEntry,
    FirstCommit,
}
