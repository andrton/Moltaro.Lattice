using Moltaro.Lattice.Access;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Samples.Writes;

// Several writes that have to succeed or fail together are submitted as one write batch.
// The master executes the whole batch at one position, or nothing of it; no reader sees an
// entity of it changed before that position on its node, and a read that begins once its node
// has reached that position, as a read after a wait for the position of the commit does, sees all of it. A
// batch may address different entity types, with classes and with records.
internal static class WriteBatchSample
{
    public static async Task RunAsync(LatticeSchema schema)
    {
        Console.WriteLine("== Write batch ==");

        await using var database = await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
        {
            DatabaseName = "users",
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = schema,
        });

        var users = database.Set<User>();
        var settings = database.Set("Setting");

        // We recommend a using declaration. If we leave before committing, even on an
        // exception, the local reservation is available again immediately. Disposal
        // never submits or cancels a write. Always await the commit and check its outcome.
        async Task StartTeamAsync(string? leadId)
        {
            using var batch = database.CreateWriteBatch();
            batch.Insert(new User { Id = 1, Name = "Ada", Department = "Research", Enabled = true });
            batch.Insert(new User { Id = 2, Name = "Grace", Department = "Research", Enabled = true });
            if (leadId is null)
            {
                return;
            }

            batch.Upsert(Setting(settings, "research.lead", "research", "lead", leadId));
            var saved = await batch.CommitAsync();
            Console.WriteLine($"Saved {batch.Count} entities at position {saved.Position}");
        }

        await StartTeamAsync(leadId: null);
        Console.WriteLine($"No lead chosen. Users saved: {users.Enumerate().Count()}");
        await StartTeamAsync(leadId: "1");

        // A change that depends on what was read: hand the lead over from Ada to Grace,
        // provided nobody has changed the setting in the meantime. Disabling Ada and
        // moving the lead happen together or not at all.
        users.TryGet(1, out _, out var adaRevision);
        settings.TryGet("research.lead", out _, out var leadRevision);

        var disableAda = users.CreateUpdate(1);
        disableAda.Assign("Enabled", false);
        var moveLead = settings.CreateUpdate("research.lead");
        moveLead.Assign("Value", "2");

        using var handover = database.CreateWriteBatch();
        handover.Update(disableAda, adaRevision);
        handover.Update(moveLead, leadRevision);

        try
        {
            await handover.CommitAsync();
            Console.WriteLine($"Lead is now user {settings.Get("research.lead")!["Value"]}; Ada: {users.Get(1)}");
        }
        catch (LatticeException exception) when (exception.Error == LatticeErrorEnum.RevisionConflict)
        {
            // Nothing was written. Read again and decide again.
            Console.WriteLine($"Operation {exception.OperationIndex} was based on an older state; nothing was changed.");
        }

        // When one operation cannot be executed, the whole batch is refused.
        using var conflicting = database.CreateWriteBatch();
        conflicting.Insert(new User { Id = 3, Name = "Linus", Enabled = true });
        conflicting.Insert(new User { Id = 2, Name = "Another Grace", Enabled = true });

        try
        {
            await conflicting.CommitAsync();
        }
        catch (LatticeException exception) when (exception.Error == LatticeErrorEnum.DuplicateKey)
        {
            Console.WriteLine($"Refused because of operation {exception.OperationIndex}; user 3 exists: {users.Get(3) is not null}");
        }

        Console.WriteLine();
    }

    private static LatticeRecord Setting(ILatticeSet settings, string id, string section, string name, string value) =>
        new(settings.EntityType)
        {
            ["Id"] = id,
            ["Section"] = section,
            ["Name"] = name,
            ["Value"] = value,
            ["Priority"] = 1,
        };
}
