using System.Security.Claims;
using Microsoft.AspNetCore.Identity;
using Moltaro.Lattice.Access;

namespace Moltaro.Lattice.AspNet.Identity;

// The role store, on the base class from Microsoft.Extensions.Identity.Stores. A claim is kept for
// the role object it was changed with and written when that object is saved (KeptChanges). Names are
// kept unique by the index of the schema.
internal sealed class LatticeRoleStore<TRole>
    : RoleStoreBase<TRole, string, IdentityUserRole<string>, IdentityRoleClaim<string>>
    where TRole : IdentityRole<string>
{
    private readonly KeptChangesByObject<TRole> _kept;

    public LatticeRoleStore(ILatticeDatabase database, IdentityErrorDescriber describer)
        : base(describer)
    {
        Database = database;
        _kept = new KeptChangesByObject<TRole>(database, IdentityRecords.RoleId, IdentityRecords.ByRole, role => role.ConcurrencyStamp);
    }

    public ILatticeDatabase Database { get; }

    // Reads every role, each time it is enumerated.
    public override IQueryable<TRole> Roles
    {
        get
        {
            ThrowIfDisposed();
            return Database.Set<TRole>().Enumerate().AsQueryable();
        }
    }

    // No BasedOnStored check, unlike a user: a role keeps only claims, whose keys are new Guids, so no
    // kept change of a role can reach a record of another owner.
    public override async Task<IdentityResult> CreateAsync(TRole role, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(role);
        var changes = _kept.Take(role);
        ThrowIfEnded(cancellationToken);

        using var batch = Database.CreateWriteBatch();
        batch.Insert(role);
        return await changes.CommitAsync(batch, refusal => ErrorOf(refusal, role), cancellationToken).ConfigureAwait(false);
    }

    public override async Task<IdentityResult> UpdateAsync(TRole role, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(role);
        var changes = _kept.Take(role);
        ThrowIfEnded(cancellationToken);

        if (changes.OwnerVersion != role.ConcurrencyStamp)
        {
            return IdentityResult.Failed(ErrorDescriber.ConcurrencyFailure());
        }

        using var batch = Database.CreateWriteBatch();
        batch.Replace(role);
        return await changes.CommitAsync(batch, refusal => ErrorOf(refusal, role), cancellationToken).ConfigureAwait(false);
    }

    // The role with its claims and memberships, in one batch. A user that joins the role at the same
    // time can keep a membership without a role, which every read skips.
    public override async Task<IdentityResult> DeleteAsync(TRole role, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(role);
        var changes = _kept.Take(role);
        ThrowIfEnded(cancellationToken);
        changes.RemoveEverything(role.Id, IdentityRecords.RoleClaim, IdentityRecords.UserRole);

        using var batch = Database.CreateWriteBatch();
        batch.Delete(role);
        return await changes.CommitAsync(batch, refusal => ErrorOf(refusal, role), cancellationToken).ConfigureAwait(false);
    }

    // RoleManager passes a null id on, for example a missing query value: no role has it.
    public override Task<TRole?> FindByIdAsync(string id, CancellationToken cancellationToken = default)
    {
        ThrowIfEnded(cancellationToken);
        return Task.FromResult(id is null ? null : Database.Set<TRole>().Get(id));
    }

    public override Task<TRole?> FindByNameAsync(string normalizedName, CancellationToken cancellationToken = default)
    {
        ThrowIfEnded(cancellationToken);
        ArgumentNullException.ThrowIfNull(normalizedName);

        var matches = Database.Set<TRole>().Index(IdentityRecords.ByNormalizedName).Find(IndexKey.Equal(normalizedName));
        return Task.FromResult(matches.SingleOrDefault());
    }

    // Read from the database alone, without the changes that are not saved.
    public override Task<IList<Claim>> GetClaimsAsync(TRole role, CancellationToken cancellationToken = default)
    {
        ThrowIfEnded(cancellationToken);
        ArgumentNullException.ThrowIfNull(role);

        var records = Database.Set(IdentityRecords.RoleClaim).Index(IdentityRecords.ByRole).Find(IndexKey.Equal(role.Id));
        return Task.FromResult<IList<Claim>>([.. records.Select(IdentityRecords.ToClaim)]);
    }

    public override Task AddClaimAsync(TRole role, Claim claim, CancellationToken cancellationToken = default)
    {
        ThrowIfEnded(cancellationToken);
        ArgumentNullException.ThrowIfNull(role);
        ArgumentNullException.ThrowIfNull(claim);

        _kept.Of(role).Put(IdentityRecords.NewRoleClaim(Database, role.Id, claim));
        return Task.CompletedTask;
    }

    public override Task RemoveClaimAsync(TRole role, Claim claim, CancellationToken cancellationToken = default)
    {
        ThrowIfEnded(cancellationToken);
        ArgumentNullException.ThrowIfNull(role);
        ArgumentNullException.ThrowIfNull(claim);

        var changes = _kept.Of(role);
        foreach (var record in changes.Find(IdentityRecords.RoleClaim, role.Id))
        {
            if (IdentityRecords.HoldsClaim(record, claim))
            {
                changes.Remove(record);
            }
        }

        return Task.CompletedTask;
    }

    // The Identity error for a refusal of the role itself, or null when Identity has none.
    private IdentityError? ErrorOf(LatticeException refusal, TRole role) => refusal.Error switch
    {
        LatticeErrorEnum.RevisionConflict => ErrorDescriber.ConcurrencyFailure(),
        LatticeErrorEnum.UniqueConstraintViolation when refusal.IndexName == IdentityRecords.ByNormalizedName =>
            ErrorDescriber.DuplicateRoleName(role.Name!),
        _ => null,
    };

    private void ThrowIfEnded(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
    }
}
