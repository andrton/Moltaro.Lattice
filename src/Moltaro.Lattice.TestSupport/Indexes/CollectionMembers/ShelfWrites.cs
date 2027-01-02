using Moltaro.Lattice.Access;

namespace Moltaro.Lattice.TestSupport.Indexes.CollectionMembers;

// Makes the writes that ShelfData draws, so that a database holds the shelves of the data again after each call.
internal static class ShelfWrites
{
    private const int MostInABatch = 5;

    public static async Task InsertAsync(ILatticeDatabase database, ShelfData data)
    {
        foreach (var (place, shelf) in data.Shelves.Index())
        {
            await (place % 2 == 0
                ? data.Access.InsertAsync(database, shelf)
                : database.Set("Shelf").InsertAsync(data.Access.ToRecord(database.Schema, shelf)).AsTask());
        }
    }

    // Replaces, partial updates, deletes and inserts by turns, every sixth turn several of them in one batch.
    public static async Task ChangeAsync(ILatticeDatabase database, ShelfData data, int changes)
    {
        for (var change = 0; change < changes; change++)
        {
            switch (change % 6)
            {
                case 0:
                    await database.Set("Shelf").DeleteAsync(data.Remove().Id);
                    break;

                case 1:
                    await data.Access.InsertAsync(database, data.Add());
                    break;

                case 2 or 3:
                    await UpdateOf(database, data.Update()).CommitAsync();
                    break;

                case 4:
                    await data.Access.ReplaceAsync(database, data.Change());
                    break;

                default:
                    await BatchOf(database, data).CommitAsync();
                    break;
            }
        }
    }

    private static LatticeUpdate UpdateOf(ILatticeDatabase database, (ShelfRow Shelf, Action<LatticeUpdate> Command) drawn)
    {
        var update = database.Set("Shelf").CreateUpdate(drawn.Shelf.Id);
        drawn.Command(update);

        return update;
    }

    private static ILatticeWriteBatch BatchOf(ILatticeDatabase database, ShelfData data)
    {
        var batch = database.CreateWriteBatch();
        var written = new HashSet<long>();

        for (var member = data.Random.Next(2, MostInABatch + 1); member > 0; member--)
        {
            switch (data.Random.Next(4))
            {
                case 0:
                    var removed = data.Remove(written);
                    batch.Delete("Shelf", removed.Id);
                    break;

                case 1:
                    var added = data.Add();
                    batch.Insert(data.Access.ToRecord(database.Schema, added));
                    written.Add(added.Id);
                    break;

                case 2:
                    var updated = data.Update(written);
                    batch.Update(UpdateOf(database, updated));
                    written.Add(updated.Shelf.Id);
                    break;

                default:
                    var changed = data.Change(written);
                    batch.Replace(data.Access.ToRecord(database.Schema, changed));
                    written.Add(changed.Id);
                    break;
            }
        }

        return batch;
    }
}
