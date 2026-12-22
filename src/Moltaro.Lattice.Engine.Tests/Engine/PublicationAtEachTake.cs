using Moltaro.Lattice.Storage;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine;

// Makes a publication land inside a read wherever it offers the switch of the engine
// (EngineDatabase.ArmReadSwitch), inside the protection of reads: the switch waits there until a writer of the
// test has published once more, for as long as the test says, and is armed again at each offer.
internal sealed class PublicationAtEachTake
{
    private readonly EngineDatabase _database;

    private readonly Func<RootHandle, bool> _waits;

    private PublicationAtEachTake(EngineDatabase database, Func<RootHandle, bool> waits)
    {
        _database = database;
        _waits = waits;
    }

    public static void Arm(EngineDatabase database, Func<bool> waits) => Arm(database, _ => waits());

    // The test is given the handle each offer carries: that of the root a read found, or a default one where it
    // found none.
    public static void Arm(EngineDatabase database, Func<RootHandle, bool> waits) =>
        database.ArmReadSwitch(new PublicationAtEachTake(database, waits).Take);

    // On the thread of the read, inside the protection.
    private void Take(RootHandle handle)
    {
        if (_waits(handle))
        {
            var seen = _database.Position;

            Assert.True(SpinWait.SpinUntil(() => !_database.Position.Equals(seen), Bound), "The database did not publish while the read was held.");
        }

        _database.ArmReadSwitch(Take);
    }
}
