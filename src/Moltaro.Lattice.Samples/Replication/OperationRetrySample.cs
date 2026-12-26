using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Samples.Replication;

internal static class OperationRetrySample
{
    public static async Task RunAsync(LatticeSchema schema)
    {
        Console.WriteLine("== Recovering a delete reply ==");
        await using var master = await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
        {
            DatabaseName = "users",
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = schema,
            ListenUri = new Uri("lattice://127.0.0.1:0"),
        });

        // Only one new write goes through this child. In a service, save each ID
        // with its own request outside the process before the callback returns.
        const long key = 42;
        string? savedId = null;
        await using var child = await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
        {
            DatabaseName = "users",
            Role = LatticeRoleEnum.Child,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            MasterUri = master.ListenUri,
            OperationSubmitting = id => savedId = id.ToString(),
        });

        // Discard the reply to show what we can recover with the ID alone.
        var repeatOn = child;
        try
        {
            await child.Set<User>().DeleteAsync(key);
        }
        catch (LatticeException error) when (error.CommittedPosition is { } position)
        {
            Console.WriteLine($"The delete committed at {position}. Use that position for the next read.");
            return;
        }
        catch (LatticeException error) when (error.Error == LatticeErrorEnum.Unavailable)
        {
            Console.WriteLine("This attempt could not run. Check the connection before trying again.");
            return;
        }
        catch (LatticeException error) when (error.Error == LatticeErrorEnum.IndeterminateOutcome)
        {
            // After a real disconnect this child could not forward a call until it is connected again.
            Console.WriteLine($"Checking {error.OperationId} on the master.");
            repeatOn = master;
        }

        var id = LatticeOperationId.Parse(savedId!);
        var status = await master.GetOperationStatusAsync(id);
        if (status.Result is not { } original)
        {
            Console.WriteLine(status.State switch
            {
                LatticeOperationStateEnum.Rejected => $"The master refused the delete with {status.Error}.",
                LatticeOperationStateEnum.Expired => "Reconcile the outcome before making a new write.",
                _ => "Keep the ID and the original key. Check again or repeat only with that ID.",
            });
            return;
        }

        Console.WriteLine($"The delete committed at {original.Position}. Changed = {original.Changed}.");
        var inserted = await master.Set<User>().InsertAsync(new User { Id = key, Name = "Ada" });

        // A second caller may already be repeating the original request. A fresh delete
        // here would remove Ada. Repeating by ID returns the earlier absence instead.
        var reply = await repeatOn.Set("User").DeleteAsync(key, repeatOf: id);
        Console.WriteLine($"The repeat returned {reply.Position}. Changed = {reply.Changed}.");
        await repeatOn.WaitForPositionAsync(inserted.Position);
        Console.WriteLine($"After waiting for the insert, the node still sees {repeatOn.Set<User>().Get(key)}.");
        Console.WriteLine();
    }
}
