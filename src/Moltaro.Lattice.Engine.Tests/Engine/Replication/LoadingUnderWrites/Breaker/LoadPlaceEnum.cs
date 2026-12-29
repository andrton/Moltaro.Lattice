namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.LoadingUnderWrites.Breaker;

// Where a load is held, in the order in which it comes there.
internal enum LoadPlaceEnum
{
    // The master, before a send of the base.
    Base,

    // The master, before it sends a change made during the base.
    Sending,

    // The child, before it says for the first time that it lives.
    SignOfLife,

    // The child, before it applies one of the changes made during its base.
    Change,

    // The child that loads again, after the build and before anything of the load is seen.
    Built,

    // The child that loads again, once its reads find the load.
    Published,

    // The child, just before it is Ready.
    Following,

    // The child, before it sends that it is Ready.
    Confirming,

    // The master, before it takes in that the child is Ready.
    Confirmed,
}
