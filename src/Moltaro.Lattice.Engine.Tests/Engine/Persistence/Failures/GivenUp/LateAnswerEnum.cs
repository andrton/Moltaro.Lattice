namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp;

// How a commit ends that returns after the engine has given it up.
public enum LateAnswerEnum
{
    Success,
    RolledBack,
    Unknown,
    LeadershipLost,
    ConnectionLost,
    Cancelled,
}
