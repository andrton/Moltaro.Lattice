using Moltaro.Lattice.Storage;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Search;

// Counts the roots the steps of a search take, through the switch of the engine (EngineDatabase.ArmReadSwitch,
// which a step offers at each root it takes, before it reads it), armed again at each one. Each of the first
// waiting takes also waits inside the protection of reads until the database has published once more, so that
// every round that takes a root sees a publication, as under writes more frequent than any round. Later takes
// do not wait, so that a step that would walk again without end is let go.
internal sealed class TakenRoots
{
    private readonly EngineDatabase _database;

    private readonly int _waitingTakes;

    private int _taken;

    private TakenRoots(EngineDatabase database, int waitingTakes)
    {
        _database = database;
        _waitingTakes = waitingTakes;
    }

    public int Taken => Volatile.Read(ref _taken);

    // The takes that wait for a publication are over.
    public bool PastWaits => Taken > _waitingTakes;

    public static TakenRoots Arm(EngineDatabase database, int waitingTakes)
    {
        var roots = new TakenRoots(database, waitingTakes);

        database.ArmReadSwitch(roots.Take);

        return roots;
    }

    // On the thread of the search, inside the protection.
    private void Take(RootHandle handle)
    {
        if (Interlocked.Increment(ref _taken) <= _waitingTakes)
        {
            var seen = _database.Position;

            Assert.True(SpinWait.SpinUntil(() => !_database.Position.Equals(seen), Bound), "The database did not publish while the step was held.");
        }

        _database.ArmReadSwitch(Take);
    }
}
