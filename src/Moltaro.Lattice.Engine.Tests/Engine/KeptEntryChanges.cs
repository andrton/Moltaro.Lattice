using Moltaro.Lattice.Access;
using Moltaro.Lattice.TestSupport.PartialUpdates;

namespace Moltaro.Lattice.Engine.Tests.Engine;

// The changes of an UpdateItem (UpdateSchema) that keep its root entry, and with it the number of its lifetime: a
// replace, a field assignment and a collection edit. A pass returns an entity changed so after every step once; the
// cases guard against a skip by the stamp of the last change.
internal static class KeptEntryChanges
{
    public static TheoryData<string> Kinds => ["a replace", "a field assignment", "a collection edit"];

    // Writes the version given into Data, or appends it to Scores.
    public static ValueTask<LatticeWriteResult> Write(ILatticeSet<UpdateItem> items, string id, string change, int version)
    {
        if (change == "a replace")
        {
            var item = UpdateSchema.Item(id);

            item.Data = [(byte)version];

            return items.ReplaceAsync(item);
        }

        var update = items.CreateUpdate(id);

        if (change == "a field assignment")
        {
            update.Assign("Data", new[] { (byte)version });
        }
        else
        {
            update.ListAppend("Scores", version);
        }

        return update.CommitAsync();
    }
}
