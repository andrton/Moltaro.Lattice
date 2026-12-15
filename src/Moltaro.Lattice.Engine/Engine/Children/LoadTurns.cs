using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Engine.Children;

// The turns of a master's children to load (LatticeDatabaseOptions.ConcurrentChildLoadLimit): the
// first-come line of the connections that wait for a turn, the count of turns held, at most the limit, and
// the line of the holders that wait for the memory of their loads, oldest first. A wait ends at the
// master's OpenTimeout on the clock of delivery (docs/design/milestone-1-engine-contract.md, "Replication
// transport and initial loading").
internal sealed class LoadTurns(int limit, TimeSpan openTimeout, TimeProvider time, MemoryBudget budget)
{
    public const string NotBuilt = "Turns for loading children are not built yet.";

    public int Limit { get; } = limit;

    public TimeSpan OpenTimeout { get; } = openTimeout;

    public TimeProvider Time { get; } = time;

    public MemoryBudget Budget { get; } = budget;

    // The connections that wait for a turn.
    public int Waiting => throw new NotSupportedException(NotBuilt);

    // The turns held, from the grant to the end of the capture or of the connection.
    public int Held => throw new NotSupportedException(NotBuilt);

    // A place in the line, granted at once when a turn is free and nobody waits.
    public LoadTurn Join() => throw new NotSupportedException(NotBuilt);
}
