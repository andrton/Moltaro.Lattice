namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading.Breaker;

// Where a write of a child stops for WritesThatStop.
internal enum WriteStopEnum
{
    // In the callback of the application that is given its ID.
    Submitting = 1,

    // Before the sender takes it into its queue.
    Admitting = 2,
}
