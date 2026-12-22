using Microsoft.AspNetCore.Identity;
using Moltaro.Lattice.Access;

namespace Moltaro.Lattice.AspNet.Identity;

// One change of what a user or a role owns: the record as it will be stored, or the record to remove.
// A record that must be new is inserted, so that a key another owner has is refused. WhenTaken is the
// Identity error for that refusal; without one, it reaches the caller as the database reported it.
internal sealed record KeptChange(LatticeRecord Record, bool IsRemoval = false, bool IsNew = false, IdentityError? WhenTaken = null)
{
    public void AddTo(ILatticeWriteBatch batch)
    {
        if (IsRemoval)
        {
            batch.Delete(Record.EntityType.Name, IdentityRecords.KeyOf(Record));
        }
        else if (IsNew)
        {
            batch.Insert(Record);
        }
        else
        {
            batch.Upsert(Record);
        }
    }
}
