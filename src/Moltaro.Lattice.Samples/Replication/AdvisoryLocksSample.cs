using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Samples.Replication;

internal static class AdvisoryLocksSample
{
    public static async Task RunAsync(LatticeSchema schema)
    {
        Console.WriteLine("== Sharing a department between nodes ==");

        await using var master = await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
        {
            DatabaseName = "users",
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = schema,
            ListenUri = new Uri("lattice://127.0.0.1:0"),
        });

        await using var child = await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
        {
            DatabaseName = "users",
            Role = LatticeRoleEnum.Child,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            MasterUri = master.ListenUri,
        });

        // Every reader and writer of the team agrees on this name.
        const string team = "department:research";
        await using (var edit = await master.Locks.AcquireExclusiveAsync(team))
        {
            using var batch = master.CreateWriteBatch();
            batch.Insert(new User { Id = 1, Name = "Ada", Department = "Research" });
            batch.Insert(new User { Id = 2, Name = "Grace", Department = "Research" });
            await batch.CommitAsync(edit.LockLostToken);
        }

        // A successful grant on the child includes local application of the batch.
        await using var read = await child.Locks.AcquireSharedAsync(team);
        var users = child.Set<User>();
        Console.WriteLine($"Team members: {users.Get(1L)!.Name} and {users.Get(2L)!.Name}");

        await using var anotherEdit = await master.Locks.TryAcquireExclusiveAsync(team);
        if (anotherEdit is null)
        {
            Console.WriteLine("A reader still holds the team lock. Leave the next edit for later.");
        }
    }
}
