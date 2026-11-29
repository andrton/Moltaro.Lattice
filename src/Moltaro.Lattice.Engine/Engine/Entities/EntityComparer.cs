using System.Runtime.CompilerServices;

namespace Moltaro.Lattice.Engine.Entities;

// The comparison of the entities of one publication of several changes, a write batch or a transaction a
// child applies, as (table, key): two are one entity when they are of the same entity type and their keys
// are one key as the schema compares them (PrimaryKeys.KeysEqual), so that two spellings of a String key
// compared without case are one entity, and the same key in another entity type is another one
// (docs/decisions/mutation-commands.md, "Repeated roots inside an explicit WriteBatch"). Its hash is the
// hash of the key in the primary index. The sets of a batch (BatchEntities) and of a child
// (Child.Loading.TransactionKeys) compare by it.
internal sealed class EntityComparer : IEqualityComparer<(EntityTable Table, EntityKey Key)>
{
    public static readonly EntityComparer Instance = new();

    public bool Equals((EntityTable Table, EntityKey Key) left, (EntityTable Table, EntityKey Key) right) =>
        ReferenceEquals(left.Table, right.Table) && left.Table.Keys.KeysEqual(left.Key, right.Key);

    public int GetHashCode((EntityTable Table, EntityKey Key) entity) =>
        HashCode.Combine(RuntimeHelpers.GetHashCode(entity.Table), entity.Table.Keys.HashOf(entity.Key));
}
