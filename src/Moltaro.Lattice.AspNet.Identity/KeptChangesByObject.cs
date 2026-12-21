using System.Runtime.CompilerServices;

namespace Moltaro.Lattice.AspNet.Identity;

// The kept changes of each user or role object a store was given. They belong to the object, not to
// its id: another copy neither sees nor saves them. The table compares by reference, also for a class
// that overrides Equals, and does not keep an object alive.
internal sealed class KeptChangesByObject<TOwner>(ILatticeDatabase database, string ownerField, string ownerIndex, Func<TOwner, string?> versionOf)
    where TOwner : class
{
    private readonly ConditionalWeakTable<TOwner, KeptChanges> _changes = [];

    public KeptChanges Of(TOwner owner)
    {
        var changes = _changes.GetValue(owner, _ => new KeptChanges(database, ownerField, ownerIndex));
        changes.StartAt(versionOf(owner));
        return changes;
    }

    // For a save or a delete, before anything can end it: however it ends, the changes are not kept.
    public KeptChanges Take(TOwner owner)
    {
        var changes = Of(owner);
        _changes.Remove(owner);
        return changes;
    }
}
