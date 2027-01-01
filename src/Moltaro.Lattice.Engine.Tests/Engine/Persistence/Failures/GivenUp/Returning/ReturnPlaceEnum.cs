namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp.Returning;

// Where a provider completes the tasks of its calls.
public enum ReturnPlaceEnum
{
    // On the one thread that does all its work, whose end its close waits for.
    OwnThread,

    // On a thread of the pool, under a lock that each of its calls takes first and that no thread takes twice.
    UnderItsLock,
}
