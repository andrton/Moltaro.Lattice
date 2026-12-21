using Microsoft.AspNetCore.Identity;
using Moltaro.Lattice.Access;

namespace Moltaro.Lattice.AspNet.Identity;

// One change of what a user or a role owns: the record as it will be stored, or the record to remove.
// A record that must be new carries the Identity error for the case that its key is taken.
internal sealed record KeptChange(LatticeRecord Record, bool IsRemoval = false, IdentityError? WhenTaken = null)
{
    public void AddTo(ILatticeWriteBatch batch)
    {
        if (IsRemoval)
        {
            batch.Delete(Record.EntityType.Name, IdentityRecords.KeyOf(Record));
        }
        else if (WhenTaken is not null)
        {
            batch.Insert(Record);
        }
        else
        {
            batch.Upsert(Record);
        }
    }
}
