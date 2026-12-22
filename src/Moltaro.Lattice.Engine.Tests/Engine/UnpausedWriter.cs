using Moltaro.Lattice.Engine.Tests.Engine.Indexes;

namespace Moltaro.Lattice.Engine.Tests.Engine;

// A writer that never pauses, for a test of a read of Uncounted (IndexSchema) under writes: on a thread of its own,
// where a write of MemoryOnly completes at once, so that it never gives its thread back, until the test stops it. Of
// another entity type, it writes the Counted entity of key 1 again and again. Of the entity type of the read, it
// replaces the entities given in turn and inserts and deletes a key of its own, beginning with its insert.
internal static class UnpausedWriter
{
    // The key of its own, above every key a test gives its entities.
    public const long OwnKey = 1_000_000;

    public static Task Start(EngineDatabase database, bool itsEntityType, IReadOnlyList<long> replaced, Func<bool> stopped) =>
        OwnThread.Run(() =>
        {
            var uncounted = database.Set<IndexSchema.Uncounted>();
            var counted = database.Set<IndexSchema.Counted>();

            for (var number = 1L; !stopped(); number++)
            {
                if (!itsEntityType)
                {
                    OwnThread.Wait(counted.UpsertAsync(new IndexSchema.Counted { Id = 1, Number = number }));

                    continue;
                }

                OwnThread.Wait(number % 2 == 1
                    ? uncounted.InsertAsync(new IndexSchema.Uncounted { Id = OwnKey, Number = number })
                    : uncounted.DeleteAsync(OwnKey));
                OwnThread.Wait(uncounted.ReplaceAsync(new IndexSchema.Uncounted { Id = replaced[(int)(number % replaced.Count)], Number = number }));
            }
        });
}
