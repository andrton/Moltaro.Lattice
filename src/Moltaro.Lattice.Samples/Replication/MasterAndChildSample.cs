using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Samples.Replication;

// A master and its read replica (child) in one process. Application code works with both
// through the same interface and does not care about the role.
internal static class MasterAndChildSample
{
    public static async Task RunAsync(LatticeSchema schema)
    {
        Console.WriteLine("== Master and child ==");

        // The master owns the data and accepts children at the address. Port 0 lets the system
        // choose a free port; the open master reports the address with that port in ListenUri.
        await using var master = await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
        {
            DatabaseName = "users",
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = schema,
            ListenUri = new Uri("lattice://127.0.0.1:0"),
        });

        // The child gets the schema and the whole database from the master at the address it
        // reports. It is readable as soon as OpenAsync completes; if it cannot reach its master,
        // or the load stalls, the default OpenTimeout allows 30 seconds.
        await using var child = await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
        {
            DatabaseName = "users",
            Role = LatticeRoleEnum.Child,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            MasterUri = master.ListenUri,
        });

        // The child allows 30 seconds by default from queuing Ada's insert to confirming
        // the master's answer. After a commit it allows another 10 seconds for local application.
        try
        {
            await child.Set<User>().InsertAsync(
                new User { Id = 1, Name = "Ada", Department = "Research", Enabled = true });
        }
        catch (LatticeException exception) when (exception.Error == LatticeErrorEnum.Unavailable)
        {
            Console.WriteLine("Ada's insert did not run. A queue timeout can leave the child connected.");
            Console.WriteLine("If writes keep failing, dispose of this child and open a new one.");
            return;
        }
        catch (LatticeException exception) when (exception.Error == LatticeErrorEnum.IndeterminateOutcome)
        {
            Console.WriteLine("Ada's insert may still run. Reconcile the outcome before submitting another write.");
            return;
        }
        catch (LatticeException exception) when (exception.CommittedPosition is { } committed)
        {
            Console.WriteLine($"Ada was saved at {committed}. Do not insert again.");
            Console.WriteLine("Wait for that position before the next read to see the change.");
            return;
        }

        Console.WriteLine($"Child reads its own write: {child.Set<User>().Get(1)}");

        // A write batch through the child is executed by the master as one write, at one position, and
        // completes when this child has applied all of it.
        using var batch = child.CreateWriteBatch();
        batch.Insert(new User { Id = 4, Name = "Alan", Department = "Research", Enabled = true });
        batch.Insert(new User { Id = 5, Name = "Edsger", Department = "Compilers", Enabled = true });
        await batch.CommitAsync();
        Console.WriteLine($"Child reads its own batch: {child.Set<User>().Get(4)}; {child.Set<User>().Get(5)}");

        // A write somewhere else, here on the master, reaches the child a moment later.
        // The position of a write carries "what I have already seen" to the next request: the
        // child waits for it once, and every read after the wait sees the write.
        var written = await master.Set<User>().InsertAsync(new User { Id = 2, Name = "Grace", Department = "Compilers", Enabled = true });

        await child.WaitForPositionAsync(written.Position);
        Console.WriteLine($"Child reads the master's write after waiting for its position: {child.Set<User>().Get(2)}");

        // Keep the position in trusted storage between requests. If it travels in an HTTP
        // header, protect it against tampering and reject malformed or unverified values.
        Console.WriteLine($"Position as text: {written.Position}");
        await child.WaitForPositionAsync(LatticePosition.Parse(written.Position.ToString()));
        var listed = child.Set<User>().Enumerate().ToList();

        Console.WriteLine($"Next request on the child sees: {string.Join("; ", listed.OrderBy(user => user.Id))}");

        // The master's rules apply to writes that come through a child.
        try
        {
            await child.Set<User>().InsertAsync(new User { Id = 1, Name = "Another Ada" });
        }
        catch (LatticeException exception) when (exception.Error == LatticeErrorEnum.DuplicateKey)
        {
            Console.WriteLine($"Insert through the child refused: {exception.Message}");
        }

        // Inspecting the child never contacts the master. A connected child can still lag.
        // After opening, the child allows 20 seconds by default without a byte from its master
        // (PeerSilenceTimeout). An idle master sends it a heartbeat after a third of that time.
        var live = child.GetLocalStatus();
        Console.WriteLine($"At {live.ObservedAtUtc:u} the {live.Role} was {live.Connection} at {live.Position}.");

        // Closing the master and noticing the loss on this child are separate events.
        // Wait here only to demonstrate a confirmed disconnection.
        await master.CloseAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var local = child.GetLocalStatus();
        while (local.Connection != LatticeConnectionStateEnum.Disconnected)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(20), deadline.Token);
            local = child.GetLocalStatus();
        }

        Console.WriteLine($"The child is {local.State} and {local.Connection} ({local.Reason}).");
        if (local.Reason == LatticeStatusReasonEnum.MasterTimeout)
        {
            Console.WriteLine("The child read no byte from its master within its PeerSilenceTimeout.");
        }

        if (local.State != LatticeDatabaseStateEnum.Ready)
        {
            Console.WriteLine("A faulted child cannot serve reads. Inspect its status and close it.");
            return;
        }

        Console.WriteLine($"It still has Grace's local record at position {local.Position}. {child.Set<User>().Get(2)}");
        Console.WriteLine("Local reads can be out of date. Wait for the position of a write when a read must include it.");
        Console.WriteLine("If the master is still available, open a new child to resume replication.");
        Console.WriteLine("Closing this in-memory master ended its history.");

        try
        {
            await child.Set<User>().InsertAsync(new User { Id = 3, Name = "Nobody" });
        }
        catch (LatticeException exception) when (exception.Error == LatticeErrorEnum.Unavailable)
        {
            Console.WriteLine($"Insert through the child refused: {exception.Message}");
        }

        Console.WriteLine();
        ShowDeliveryOptions(schema);
        ShowLoadTurnOptions(schema);
    }

    private static void ShowDeliveryOptions(LatticeSchema schema)
    {
        Console.WriteLine("== Optional settings for a burst of writes ==");

        // Start with the defaults used above. Suppose the child regularly needs 45 seconds
        // to apply a large import, and another 40 MiB of changes arrive in that time.
        // Allow this burst on the master. It can hold more history and take longer to close.
        // A write through a child needs the master's OperationRetention, 15 minutes by default,
        // to cover this minute, the child's own SlowPeerTimeout and two minutes; it still does.
        var options = new LatticeDatabaseOptions
        {
            DatabaseName = "users",
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = schema,
            ListenUri = new Uri("lattice://127.0.0.1:0"),
            PendingDeliveryByteLimit = 48L * 1024 * 1024,
            SlowPeerTimeout = TimeSpan.FromMinutes(1),
        };

        options.Validate();
        Console.WriteLine("The master allows 48 MiB beyond the largest pending write and one minute to confirm it.");
        Console.WriteLine("If the child falls behind and disconnects, reopen it to resume replication.");
        Console.WriteLine();
    }

    private static void ShowLoadTurnOptions(LatticeSchema schema)
    {
        Console.WriteLine("== Optional settings for many children starting together ==");

        // Suppose 15 children start together after a deployment, and one load takes about a
        // minute over a slow link. The master loads 10 children at a time by default. The other
        // five wait for a turn, and no turn frees for about a minute, longer than the default
        // OpenTimeout of 30 seconds. Both ends stop a wait at their own OpenTimeout: the child
        // gives up its open, and the master ends the waiting connection.
        // Either give the waiting children more time on both ends...
        var childOptions = new LatticeDatabaseOptions
        {
            DatabaseName = "users",
            Role = LatticeRoleEnum.Child,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            MasterUri = new Uri("lattice://127.0.0.1:7400"),
            OpenTimeout = TimeSpan.FromMinutes(2),
        };
        var patientMasterOptions = new LatticeDatabaseOptions
        {
            DatabaseName = "users",
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = schema,
            ListenUri = new Uri("lattice://127.0.0.1:0"),
            OpenTimeout = TimeSpan.FromMinutes(2),
        };

        // ...or let the master load all of them at once. It holds more memory while they load,
        // and its reads may be slower meanwhile.
        var largerLimitOptions = new LatticeDatabaseOptions
        {
            DatabaseName = "users",
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = schema,
            ListenUri = new Uri("lattice://127.0.0.1:0"),
            ConcurrentChildLoadLimit = 15,
        };

        childOptions.Validate();
        patientMasterOptions.Validate();
        largerLimitOptions.Validate();
        Console.WriteLine("A waiting child and its master allow two minutes for a turn to free, or the master loads 15 children at once.");
        Console.WriteLine();
    }
}
