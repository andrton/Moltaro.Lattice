using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Samples.Replication;

// A child that loses its master connects again by itself, and loads the database again when it has to.
// An application writes no code for the return: the sets it holds go on.
internal static class ReconnectSample
{
    public static async Task RunAsync(LatticeSchema schema)
    {
        Console.WriteLine("== A child that loses its master ==");

        await using var master = await OpenMasterAsync(schema, new Uri("lattice://127.0.0.1:0"));
        var address = master.ListenUri!;

        await using var child = await OpenChildAsync(address);
        var users = child.Set<User>();
        await users.InsertAsync(new User { Id = 1, Name = "Ada", Department = "Research" });

        // The master stops, as in a deployment. The child stays open and tries to reach it again at
        // once, then after pauses that grow from 100 milliseconds to 5 seconds.
        await master.CloseAsync();
        var lost = await WaitForStatusAsync(child, status => status.Connection == LatticeConnectionStateEnum.Disconnected);
        Console.WriteLine($"The child is {lost.State} and {lost.Connection}. It still reads {users.Get(1)!.Name}.");

        // A write needs the master. This one was not executed, so it is safe to submit it again later.
        var grace = new User { Id = 2, Name = "Grace", Department = "Research" };
        try
        {
            await users.InsertAsync(grace);
        }
        catch (LatticeException exception) when (exception.Error == LatticeErrorEnum.Unavailable)
        {
            Console.WriteLine("Grace was not saved: the child has no master now.");
        }

        // A durable master would load its data here. A child that had every change would go on from there
        // without loading anything, if nobody wrote before it was back. A MemoryOnly master starts a new,
        // empty database, so the child loads that one. It finds the master and loads by itself. Reads wait
        // meanwhile, and fail with Unavailable once the load has taken longer than ReloadReadTimeout, two
        // seconds by default.
        await using var restarted = await OpenMasterAsync(schema, address);
        var back = await WaitForStatusAsync(child, status => status is
        {
            State: LatticeDatabaseStateEnum.Ready,
            Connection: LatticeConnectionStateEnum.Connected,
        });
        Console.WriteLine($"The child is {back.State} and {back.Connection}. It holds what the new master has: {users.Enumerate().Count()} users.");

        // The set taken before the loss goes on, and Grace can be saved now.
        await users.InsertAsync(grace);
        Console.WriteLine($"{users.Get(2)!.Name} was saved.");
    }

    private static ValueTask<ILatticeDatabase> OpenMasterAsync(LatticeSchema schema, Uri address) =>
        LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
        {
            DatabaseName = "users",
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = schema,
            ListenUri = address,
        });

    private static ValueTask<ILatticeDatabase> OpenChildAsync(Uri address) =>
        LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
        {
            DatabaseName = "users",
            Role = LatticeRoleEnum.Child,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            MasterUri = address,
        });

    // An application asks for the status in its health check. The sample waits for it here.
    private static async Task<LatticeDatabaseStatus> WaitForStatusAsync(ILatticeDatabase child, Func<LatticeDatabaseStatus, bool> reached)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var status = child.GetLocalStatus();
        while (!reached(status))
        {
            await Task.Delay(TimeSpan.FromMilliseconds(20), deadline.Token);
            status = child.GetLocalStatus();
        }

        return status;
    }
}
