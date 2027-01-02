using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Engine.Tests.Engine.Batches;
using Moltaro.Lattice.Storage;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes;

// A batch that gives a value of a unique index to another entity, held while a search by the value runs: the old entry and the
// new one are both in the index then. The batch ends when the search comes to a second root, so that the value is there too.
internal static class MovedValue
{
    // What the search gave, and how many different roots it met.
    public static async Task<(int Found, int Met)> SearchAsync(EngineDatabase database, Func<Task> move, Func<int> search)
    {
        var met = new List<RootHandle>();
        var released = false;

        using var held = HeldPublication.Arm(database, PublicationPointEnum.AfterNewEntries);
        var written = OwnThread.Run(move);
        await held.ReachedAsync();

        database.ArmReadSwitch(Take);

        var found = await OwnThread.Run(search).WaitAsync(TestWait.Bound);

        held.Release();
        await written.WaitAsync(TestWait.Bound);

        return (found, met.Distinct().Count());

        // On the thread of the search.
        void Take(RootHandle root)
        {
            met.Add(root);

            if (root != met[0] && !released)
            {
                released = true;
                held.Release();
                Assert.True(written.Wait(TestWait.Bound), $"The batch did not end within {TestWait.Bound}.");
            }

            database.ArmReadSwitch(Take);
        }
    }
}
