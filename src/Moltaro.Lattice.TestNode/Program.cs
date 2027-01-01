using System.Text.Json;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Lanes;
using Moltaro.Lattice.TestSupport.Options;
using Moltaro.Lattice.TestSupport.Persistence;

namespace Moltaro.Lattice.TestNode;

// One database per process. Report readiness on stdout and hold the master until
// the parent closes stdin or kills this process. Keep connection strings off argv.
internal static class Program
{
    private static async Task Main(string[] args)
    {
        if (args is ["lock-owner" or "lock-reader", var address])
        {
            await RunLockChildAsync(new Uri(address), args[0] == "lock-owner");
            return;
        }

        if (args is ["lock-watcher", var watched])
        {
            await WatchLockAsync(new Uri(watched));
            return;
        }

        if (args is ["memory"])
        {
            await using var memory = await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
            {
                DatabaseName = TestOptions.DatabaseName,
                Schema = DurableSchema.Compile(),
                PersistenceMode = LatticePersistenceModeEnum.MemoryOnly
            });
            var loaded = AppDomain.CurrentDomain.GetAssemblies().Select(assembly => assembly.GetName().Name);
            Console.WriteLine(JsonSerializer.Serialize(loaded));
            return;
        }

        if (args[0] == "checkpoint")
        {
            await RunCheckpointAsync(args[1]);
            return;
        }

        if (args[0] == "load")
        {
            await LoadWriters.RunAsync(args[1]);
            return;
        }

        if (args[0].StartsWith(HangingMaster.Command, StringComparison.Ordinal))
        {
            await HangingMaster.RunAsync(Environment.GetEnvironmentVariable(PostgreSqlLane.Variable)!, args[1], args[0][HangingMaster.Command.Length..]);
            return;
        }

        await RunMasterAsync(args[0], args[1]);
    }

    private static async Task RunLockChildAsync(Uri address, bool owner)
    {
        await using var child = await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            Role = LatticeRoleEnum.Child,
            MasterUri = address,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
        });
        var items = child.Set("Item");
        if (owner)
        {
            await using var edit = await child.Locks.AcquireExclusiveAsync(NodeLock.Name, TestWait.Bound);
            using var batch = child.CreateWriteBatch();
            batch.Insert(Item(items, 1, 21));
            batch.Insert(Item(items, 2, 34));
            await batch.CommitAsync();
            Console.WriteLine(JsonSerializer.Serialize(child.Position.ToString()));
            Console.ReadLine();
            return;
        }

        await using var attempt = await child.Locks.TryAcquireSharedAsync(NodeLock.Name);
        Console.WriteLine(JsonSerializer.Serialize(attempt is null));
        await using var read = await child.Locks.AcquireSharedAsync(NodeLock.Name, TestWait.Bound);
        Console.WriteLine(JsonSerializer.Serialize(child.Position.ToString()));
        Console.WriteLine(JsonSerializer.Serialize(new[]
        {
            items.Get(PrimaryKey.Create(1, 1))!["Quantity"],
            items.Get(PrimaryKey.Create(1, 2))!["Quantity"],
        }));
    }

    // Holds the lock until it is lost, then reports whether the loss token was set and, once the child is back at its master,
    // whether it is back without the lock, which another child holds.
    private static async Task WatchLockAsync(Uri address)
    {
        await using var child = await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            Role = LatticeRoleEnum.Child,
            MasterUri = address,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
        });
        await using var held = await child.Locks.AcquireExclusiveAsync(NodeLock.Name, TestWait.Bound);
        Console.WriteLine(JsonSerializer.Serialize(true));
        Console.WriteLine(JsonSerializer.Serialize(held.LockLostToken.WaitHandle.WaitOne(TestWait.Bound)));
        Console.WriteLine(JsonSerializer.Serialize(await IsBackWithoutTheLockAsync(child)));
        Console.ReadLine();
    }

    // The parent bounds the attempts: without its master a child refuses each with Unavailable.
    private static async Task<bool> IsBackWithoutTheLockAsync(ILatticeDatabase child)
    {
        while (true)
        {
            try
            {
                await using var attempt = await child.Locks.TryAcquireExclusiveAsync(NodeLock.Name);
                return attempt is null;
            }
            catch (LatticeException exception) when (exception.Error == LatticeErrorEnum.Unavailable)
            {
                await Task.Delay(10);
            }
        }
    }

    private static async Task RunMasterAsync(string command, string store)
    {
        var provider = new ReportingProvider(
            Environment.GetEnvironmentVariable(PostgreSqlLane.Variable)!, store, command == "interrupt");
        await using var master = await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            Schema = command switch
            {
                "create" or "interrupt" => DurableSchema.Compile(),
                "reopen" => null,
                _ => throw new ArgumentException("Expected create, interrupt, reopen or checkpoint.")
            },
            PersistenceProvider = provider
        });
        Console.WriteLine(JsonSerializer.Serialize(Report(master, provider.Catalog)));
        Console.ReadLine();
    }

    // Writes more items than one save of a checkpoint holds, so that the checkpoint started at once
    // saves some of them and then waits in its second save. Writes that change saved and unsaved
    // items follow while it waits; the parent then kills this process.
    private static async Task RunCheckpointAsync(string store)
    {
        var provider = new HeldSaveProvider(Environment.GetEnvironmentVariable(PostgreSqlLane.Variable)!, store);
        await using var master = await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            Schema = DurableSchema.Compile(),
            PersistenceProvider = provider,
            CheckpointJournalBytes = 1,
        });
        var items = master.Set("Item");
        using (var batch = master.CreateWriteBatch())
        {
            for (var product = 1; product <= 3000; product++)
            {
                batch.Insert(Item(items, product, product));
            }

            await batch.CommitAsync();
        }

        await provider.Held.WaitAsync(TestWait.Bound);
        await items.ReplaceAsync(Item(items, 1, 5000));
        await items.ReplaceAsync(Item(items, 3000, 7000));
        await items.DeleteAsync(PrimaryKey.Create(1, 10));
        await items.DeleteAsync(PrimaryKey.Create(1, 2500));
        await items.InsertAsync(Item(items, 3001, 11));
        using (var batch = master.CreateWriteBatch())
        {
            batch.Replace(Item(items, 5, 1));
            batch.Replace(Item(items, 2999, 1));
            batch.Insert(Item(items, 10, 13));
            await batch.CommitAsync();
        }

        Console.WriteLine(JsonSerializer.Serialize(Report(master, provider.Catalog)));
        Console.ReadLine();
    }

    private static LatticeRecord Item(ILatticeSet items, int product, int quantity) => new(items.EntityType)
    {
        ["Warehouse"] = 1,
        ["Product"] = product,
        ["Quantity"] = quantity,
    };

    private static MasterReport Report(ILatticeDatabase master, byte[] catalog)
    {
        var records = master.Set("Item").Enumerate().ToList();
        return new MasterReport(master.Position.ToString(), DurableSchema.Saved(master.Schema), catalog,
            records.Count, records.Sum(record => (long)record.Get<int>("Quantity")));
    }
}
