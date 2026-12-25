namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;

// The moments between the loss of a master and the return to it at which HeldReturn stops, in their order.
internal enum ReturnPhaseEnum
{
    // The child has marked the loss and is ending what followed on the old connection.
    Lost = 1,

    // The child tries again and again, and nobody answers.
    Pausing = 2,

    // The next connection stands, and the Hello of the child has not reached the master.
    Asking = 3,

    // The master has decided and answered, and the child has not heard it.
    Answered = 4,

    // The child has the answer and waits for the change it lacks.
    CatchingUp = 5,

    // The child follows again.
    Back = 6,
}
