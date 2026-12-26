using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Samples.Replication;

// A child that loses its master connects again by itself, so an application writes no code for the
// return. It watches the status for the one case that needs a new child: ReloadRequired.
internal static class ReconnectSample
{
    public static async Task RunAsync(LatticeSchema schema)
    {
        Console.WriteLine("== A child that loses its master ==");

        await using var master = await OpenMasterAsync(schema, new Uri("lattice://127.0.0.1:0"));
        var address = master.ListenUri!;

        await using var child = await OpenChildAsync(address);
        await child.Set<User>().InsertAsync(new User { Id = 1, Name = "Ada", Department = "Research" });

        // The master stops, as in a deployment. The child stays open and tries to reach it again at
        // once, then after pauses that grow from 100 milliseconds to 5 seconds.
        await master.CloseAsync();
        var lost = await WaitForStatusAsync(child, status => status.Connection == LatticeConnectionStateEnum.Disconnected);
        Console.WriteLine($"The child is {lost.State} and {lost.Connection}. It still reads {child.Set<User>().Get(1)!.Name}.");

        // A write needs the master. This one was not executed, so it is safe to submit it again later.
        try
        {
            await child.Set<User>().InsertAsync(new User { Id = 2, Name = "Grace", Department = "Research" });
        }
        catch (LatticeException exception) when (exception.Error == LatticeErrorEnum.Unavailable)
        {
            Console.WriteLine("Grace was not saved: the child has no master now.");
        }

        // A durable master would load its data here. A child that had every change would go on from there
        // without loading anything, if nobody wrote before it was back. A MemoryOnly master starts a new,
        // empty database, so the child cannot go on. It finds the master by itself and says so.
        await using var restarted = await OpenMasterAsync(schema, address);
        var status = await WaitForStatusAsync(child, status => status.Reason == LatticeStatusReasonEnum.ReloadRequired);
        Console.WriteLine($"The child found the new master and reports {status.Reason}. Its reads stay stale.");

        // Close it and open a new one with the same options. The new child loads the current data.
        await child.CloseAsync();
        await using var replacement = await OpenChildAsync(address);
        var users = replacement.Set<User>().Enumerate().Count();
        Console.WriteLine($"The new child is {replacement.GetLocalStatus().Connection} and holds what the new master has: {users} users.");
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
