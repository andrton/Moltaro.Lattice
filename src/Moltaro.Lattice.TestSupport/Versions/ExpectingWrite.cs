using Moltaro.Lattice.Access;
using Xunit;

namespace Moltaro.Lattice.TestSupport.Versions;

// A write that expects the state its caller read, in the forms the contract has: a replace or a delete with the Int64 or
// the String version of the entity, and an update with the revision, read with the entity or parsed from its String
// version. In a batch it is the second member, and so is the insert that makes the state it expects.
internal sealed class ExpectingWrite(string token, string kind, bool inABatch)
{
    public string EntityType => token == "Int64" ? VersionedTypes.Numbered : VersionedTypes.Stamped;

    public Task<LatticeWriteResult> InsertAsync(ILatticeDatabase node, long id, string name)
    {
        var record = VersionedTypes.Of(node, EntityType, id, name);

        return inABatch ? SecondAsync(node, id + 1_000, batch => batch.Insert(record)) : node.Set(EntityType).InsertAsync(record).AsTask();
    }

    public KeptState Read(ILatticeDatabase node, long id) => VersionedTypes.Read(node, EntityType, id);

    // Writes the name, or deletes the entity, provided it is still in the state kept.
    public Task<LatticeWriteResult> WriteAsync(ILatticeDatabase node, KeptState kept, string name)
    {
        var set = node.Set(EntityType);
        if (kind == "update")
        {
            var revision = token == "String" ? LatticeRevision.Parse((string)kept.Version!) : kept.Revision;
            var update = set.CreateUpdate(kept.Id);
            update.Assign("Name", name);

            return inABatch ? SecondAsync(node, kept.Id + 2_000, batch => batch.Update(update, revision)) : update.CommitAsync(revision).AsTask();
        }

        var record = VersionedTypes.Of(node, EntityType, kept.Id, name);
        record["Version"] = kept.Version;
        if (kind == "delete")
        {
            return inABatch ? SecondAsync(node, kept.Id + 2_000, batch => batch.Delete(record)) : set.DeleteAsync(record).AsTask();
        }

        Assert.Equal("replace", kind);
        return inABatch ? SecondAsync(node, kept.Id + 2_000, batch => batch.Replace(record)) : set.ReplaceAsync(record).AsTask();
    }

    // A batch whose first member inserts another entity.
    private async Task<LatticeWriteResult> SecondAsync(ILatticeDatabase node, long firstId, Action<ILatticeWriteBatch> second)
    {
        using var batch = node.CreateWriteBatch();
        batch.Insert(VersionedTypes.Of(node, EntityType, firstId, "first member"));
        second(batch);

        return await batch.CommitAsync();
    }
}
