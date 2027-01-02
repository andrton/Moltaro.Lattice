using Moltaro.Lattice.Storage;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine;

// Lets every read of the database meet a write at each place it can: where the read offers the switch of the engine
// (EngineDatabase.ArmReadSwitch), inside the protection of reads, it waits until a writer of the test has published
// once more, for as long as the test says. The switch is armed again at each offer.
internal sealed class ReadsThatMeetWrites
{
    private readonly EngineDatabase _database;

    private readonly Func<RootHandle, bool> _waits;

    private ReadsThatMeetWrites(EngineDatabase database, Func<RootHandle, bool> waits)
    {
        _database = database;
        _waits = waits;
    }

    public static void Arm(EngineDatabase database, Func<bool> waits) => Arm(database, _ => waits());

    // The test is given the handle each offer carries: that of the root a read found, or a default one where it
    // found none.
    public static void Arm(EngineDatabase database, Func<RootHandle, bool> waits) =>
        database.ArmReadSwitch(new ReadsThatMeetWrites(database, waits).Take);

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
