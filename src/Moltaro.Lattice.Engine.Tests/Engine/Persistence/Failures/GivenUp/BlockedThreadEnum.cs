namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp;

// Which thread a call that does not return blocks: none, the one that makes the call, or the one that fires its token.
public enum BlockedThreadEnum
{
    None,
    Caller,
    Canceller,
}
