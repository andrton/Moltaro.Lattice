using Moltaro.Lattice.Access;
using Moltaro.Lattice.Storage;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Build;

// An arena of two regions of 64 KiB, each region serving one size class, none kept in reserve (Indexes.FullArena):
// the Count roots of 48 bytes of Counted or of Uncounted fill both, so no region is left for the nodes of the
// index ByNumber of Counted, while Uncounted, of the same fields, has no index to build.
internal static class TwoRegionArena
{
    public const int Count = 2_000;

    public static ArenaOptions Options { get; } = new()
    {
        SegmentSize = Arena.MaxBlockSize,
        MemoryLimit = 32L * 1024 * 1024,
        NativeCapacityLimit = 2L * Arena.MaxBlockSize,
        ReservedSegments = 0,
    };

    // Inserts Count entities of Counted or Uncounted, ids from 1 on, their numbers descending, in write batches.
    public static async Task InsertAsync(ILatticeDatabase database, string entityType)
    {
        var set = database.Set(entityType);

        foreach (var ids in Enumerable.Range(1, Count).Chunk(500))
        {
            using var batch = database.CreateWriteBatch();

            foreach (var id in ids)
            {
                batch.Insert(RecordOf(set, id));
            }

            await batch.CommitAsync();
        }
    }

    // The entity of the type of the set with the id given.
    public static LatticeRecord RecordOf(ILatticeSet set, long id) =>
        new(set.EntityType) { ["Id"] = id, ["Number"] = Count - id };
}
