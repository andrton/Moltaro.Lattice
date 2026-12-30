namespace Moltaro.Lattice.Engine.Tests.Engine;

// A reading of what a database holds once a drain has freed what no read can reach. The drain and the reading are
// made under one hold of the lock of the writes, which a thread may take again. Read after a drain of its own, a
// count can include what the background maintenance, a write or a load retired in between.
// The reading waits for nothing and calls no code of an application. What a held read can still reach stays retired
// through the drain; where a test counts that exactly, the maintenance must be off as well
// (EngineMaster.OpenWithoutMaintenanceAsync).
internal static class DrainedReading
{
    public static EngineCounters DrainedCounters(this EngineDatabase database) => database.Drained(() => database.Counters);

    public static T Drained<T>(this EngineDatabase database, Func<T> reading)
    {
        var read = default(T)!;

        database.Drained(() =>
        {
            read = reading();
        });

        return read;
    }

    // For a reading made of the assertions of a test.
    public static void Drained(this EngineDatabase database, Action reading) =>
        database.WithOwnershipAudit(() =>
        {
            database.DrainRetired();
            reading();
        });
}
