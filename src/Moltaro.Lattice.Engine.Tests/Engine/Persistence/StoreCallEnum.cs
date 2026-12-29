namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence;

// What the engine asked its store for (ControlledProvider.Calls).
internal enum StoreCallEnum
{
    Commit,
    Lookup,
    Removal,
}
