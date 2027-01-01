namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp.Checkpoints;

// When a save or a move that was given up reaches the store and returns.
public enum LateReturnEnum
{
    BeforeTheNextCheckpoint,
    AfterTheNextCheckpoint,
    AfterTheClose,
    AfterAnotherOpen,
}
