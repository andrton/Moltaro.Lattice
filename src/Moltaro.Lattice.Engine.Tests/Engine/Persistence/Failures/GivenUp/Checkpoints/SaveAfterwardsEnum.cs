namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp.Checkpoints;

// What has come of a save given up, and of its master, by the time the call returns.
public enum SaveAfterwardsEnum
{
    // The next checkpoint has saved what it left.
    SavedAgain,

    // The master lost its leadership.
    Faulted,

    // The master was closed while the call was out.
    Closed,
}
