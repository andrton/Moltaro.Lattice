namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures;

// The own work of a Durable master on its store, each part with a wait of its own between two rounds
// (WriteCoordinator.WatchStoreAsync).
public enum StoreWorkEnum
{
    LeadershipCheck,
    Rotation,
    Retirement,
}
