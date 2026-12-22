using System.Diagnostics;
using System.Security.Claims;
using Microsoft.AspNetCore.Identity;
using Moltaro.Lattice.Access;

namespace Moltaro.Lattice.AspNet.Identity;

// The user store. The base class from Microsoft.Extensions.Identity.Stores implements the Identity
// store interfaces on top of the members below, all but the one of passkeys, which is implemented here.
// A role, claim, login, token or passkey is kept for the user object it was changed with and written
// when that object is saved (KeptChanges). Names, logins and passkeys are kept unique by the database:
// no member reads first to see whether a value is free.
internal sealed class LatticeUserStore<TUser, TRole>
    : UserStoreBase<TUser, TRole, string, IdentityUserClaim<string>, IdentityUserRole<string>, IdentityUserLogin<string>, IdentityUserToken<string>, IdentityRoleClaim<string>>,
    IUserPasskeyStore<TUser>
    where TUser : IdentityUser<string>
    where TRole : IdentityRole<string>
{
    private readonly KeptChangesByObject<TUser> _kept;

    public LatticeUserStore(ILatticeDatabase database, IdentityErrorDescriber describer)
        : base(describer)
    {
        Database = database;
        _kept = new KeptChangesByObject<TUser>(database, IdentityRecords.UserId, IdentityRecords.ByUser, user => user.ConcurrencyStamp);
    }

    public ILatticeDatabase Database { get; }

    // Reads every user, each time it is enumerated.
    public override IQueryable<TUser> Users
    {
        get
        {
            ThrowIfDisposed();
            return Database.Set<TUser>().Enumerate().AsQueryable();
        }
    }

    // --- The user itself ---

    // The insert checks no version. An object with changes based on its stored records belonged to a user
    // that was deleted since, and a login or a passkey it had may be somebody else's.
    public override async Task<IdentityResult> CreateAsync(TUser user, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(user);
        var changes = _kept.Take(user);
        ThrowIfEnded(cancellationToken);

        if (changes.BasedOnStored)
        {
            return IdentityResult.Failed(ErrorDescriber.ConcurrencyFailure());
        }

        using var batch = Database.CreateWriteBatch();
        batch.Insert(user);
        return await changes.CommitAsync(batch, refusal => ErrorOf(refusal, user), cancellationToken).ConfigureAwait(false);
    }

    public override async Task<IdentityResult> UpdateAsync(TUser user, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(user);
        var changes = _kept.Take(user);
        ThrowIfEnded(cancellationToken);

        if (changes.OwnerVersion != user.ConcurrencyStamp)
        {
            return IdentityResult.Failed(ErrorDescriber.ConcurrencyFailure());
        }

        using var batch = Database.CreateWriteBatch();
        batch.Replace(user);
        return await changes.CommitAsync(batch, refusal => ErrorOf(refusal, user), cancellationToken).ConfigureAwait(false);
    }

    // The user with everything it owns, in one batch.
    public override async Task<IdentityResult> DeleteAsync(TUser user, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(user);
        var changes = _kept.Take(user);
        ThrowIfEnded(cancellationToken);
        changes.RemoveEverything(
            user.Id,
            IdentityRecords.UserRole,
            IdentityRecords.UserClaim,
            IdentityRecords.UserLogin,
            IdentityRecords.UserToken,
            IdentityRecords.UserPasskey);

        using var batch = Database.CreateWriteBatch();
        batch.Delete(user);
        return await changes.CommitAsync(batch, refusal => ErrorOf(refusal, user), cancellationToken).ConfigureAwait(false);
    }

    // UserManager passes a null id on, for example a missing query value: nobody has it.
    public override Task<TUser?> FindByIdAsync(string userId, CancellationToken cancellationToken = default)
    {
        ThrowIfEnded(cancellationToken);
        return Task.FromResult(userId is null ? null : Database.Set<TUser>().Get(userId));
    }

    public override Task<TUser?> FindByNameAsync(string normalizedUserName, CancellationToken cancellationToken = default)
    {
        ThrowIfEnded(cancellationToken);
        ArgumentNullException.ThrowIfNull(normalizedUserName);

        var matches = Database.Set<TUser>().Index(IdentityRecords.ByNormalizedUserName).Find(IndexKey.Equal(normalizedUserName));
        return Task.FromResult(matches.SingleOrDefault());
    }

    // An address of several users is an InvalidOperationException: the caller may be about to reset a
    // password, so none of them is chosen for it.
    public override Task<TUser?> FindByEmailAsync(string normalizedEmail, CancellationToken cancellationToken = default)
    {
        ThrowIfEnded(cancellationToken);
        ArgumentNullException.ThrowIfNull(normalizedEmail);

        var matches = Database.Set<TUser>().Index(IdentityRecords.ByNormalizedEmail).Find(IndexKey.Equal(normalizedEmail));
        return Task.FromResult(matches.SingleOrDefault());
    }

    protected override Task<TUser?> FindUserAsync(string userId, CancellationToken cancellationToken) =>
        FindByIdAsync(userId, cancellationToken);

    // --- Roles of a user ---

    public override async Task AddToRoleAsync(TUser user, string normalizedRoleName, CancellationToken cancellationToken = default)
    {
        ThrowIfEnded(cancellationToken);
        ArgumentNullException.ThrowIfNull(user);
        ArgumentException.ThrowIfNullOrWhiteSpace(normalizedRoleName);

        var role = await FindRoleAsync(normalizedRoleName, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"The role '{normalizedRoleName}' does not exist.");

        var changes = _kept.Of(user);
        if (changes.Restore(IdentityRecords.UserRole, IdentityRecords.UserRoleKey(user.Id, role.Id)) is null)
        {
            changes.Add(
                IdentityRecords.NewUserRole(Database, user.Id, role.Id),
                whenTaken: ErrorDescriber.UserAlreadyInRole(role.Name!));
        }
    }

    public override async Task RemoveFromRoleAsync(TUser user, string normalizedRoleName, CancellationToken cancellationToken = default)
    {
        ThrowIfEnded(cancellationToken);
        ArgumentNullException.ThrowIfNull(user);
        ArgumentException.ThrowIfNullOrWhiteSpace(normalizedRoleName);

        if (await FindUserRoleAsync(user, normalizedRoleName, cancellationToken).ConfigureAwait(false) is { } membership)
        {
            _kept.Of(user).Remove(membership);
        }
    }

    public override async Task<bool> IsInRoleAsync(TUser user, string normalizedRoleName, CancellationToken cancellationToken = default)
    {
        ThrowIfEnded(cancellationToken);
        ArgumentNullException.ThrowIfNull(user);
        ArgumentException.ThrowIfNullOrWhiteSpace(normalizedRoleName);

        return await FindUserRoleAsync(user, normalizedRoleName, cancellationToken).ConfigureAwait(false) is not null;
    }

    // A membership whose role was deleted beside it is skipped.
    public override Task<IList<string>> GetRolesAsync(TUser user, CancellationToken cancellationToken = default)
    {
        ThrowIfEnded(cancellationToken);
        ArgumentNullException.ThrowIfNull(user);

        var names = Stored(IdentityRecords.UserRole, user)
            .Select(membership => Database.Set<TRole>().Get(membership.Get<string>(IdentityRecords.RoleId)!)?.Name);
        return Task.FromResult<IList<string>>([.. names.OfType<string>()]);
    }

    public override async Task<IList<TUser>> GetUsersInRoleAsync(string normalizedRoleName, CancellationToken cancellationToken = default)
    {
        ThrowIfEnded(cancellationToken);
        ArgumentException.ThrowIfNullOrWhiteSpace(normalizedRoleName);

        var role = await FindRoleAsync(normalizedRoleName, cancellationToken).ConfigureAwait(false);
        if (role is null)
        {
            return [];
        }

        return OwnersOf(Database.Set(IdentityRecords.UserRole).Index(IdentityRecords.ByRole).Find(IndexKey.Equal(role.Id)));
    }

    protected override Task<TRole?> FindRoleAsync(string normalizedRoleName, CancellationToken cancellationToken)
    {
        ThrowIfEnded(cancellationToken);
        var matches = Database.Set<TRole>().Index(IdentityRecords.ByNormalizedName).Find(IndexKey.Equal(normalizedRoleName));
        return Task.FromResult(matches.SingleOrDefault());
    }

    // The base never calls it, and it is not given the user object whose changes it would have to see.
    protected override Task<IdentityUserRole<string>?> FindUserRoleAsync(string userId, string roleId, CancellationToken cancellationToken) =>
        throw new UnreachableException();

    private async Task<LatticeRecord?> FindUserRoleAsync(TUser user, string normalizedRoleName, CancellationToken cancellationToken)
    {
        var role = await FindRoleAsync(normalizedRoleName, cancellationToken).ConfigureAwait(false);
        return role is null
            ? null
            : _kept.Of(user).Get(IdentityRecords.UserRole, IdentityRecords.UserRoleKey(user.Id, role.Id));
    }

    // --- Claims of a user ---

    public override Task<IList<Claim>> GetClaimsAsync(TUser user, CancellationToken cancellationToken = default)
    {
        ThrowIfEnded(cancellationToken);
        ArgumentNullException.ThrowIfNull(user);

        return Task.FromResult<IList<Claim>>([.. Stored(IdentityRecords.UserClaim, user).Select(IdentityRecords.ToClaim)]);
    }

    public override Task AddClaimsAsync(TUser user, IEnumerable<Claim> claims, CancellationToken cancellationToken = default)
    {
        ThrowIfEnded(cancellationToken);
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(claims);

        // Every record is made before the first is kept, so an error in the claims keeps none of them.
        LatticeRecord[] records = [.. claims.Select(claim => IdentityRecords.NewUserClaim(Database, user.Id, claim))];
        var changes = _kept.Of(user);
        foreach (var record in records)
        {
            changes.Put(record);
        }

        return Task.CompletedTask;
    }

    public override Task ReplaceClaimAsync(TUser user, Claim claim, Claim newClaim, CancellationToken cancellationToken = default)
    {
        ThrowIfEnded(cancellationToken);
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(claim);
        ArgumentNullException.ThrowIfNull(newClaim);

        var changes = _kept.Of(user);
        foreach (var record in changes.Find(IdentityRecords.UserClaim, user.Id))
        {
            if (IdentityRecords.HoldsClaim(record, claim))
            {
                IdentityRecords.SetClaim(record, newClaim);
                changes.Put(record);
            }
        }

        return Task.CompletedTask;
    }

    public override Task RemoveClaimsAsync(TUser user, IEnumerable<Claim> claims, CancellationToken cancellationToken = default)
    {
        ThrowIfEnded(cancellationToken);
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(claims);

        Claim[] removed = [.. claims];
        var changes = _kept.Of(user);
        foreach (var record in changes.Find(IdentityRecords.UserClaim, user.Id))
        {
            if (removed.Any(claim => IdentityRecords.HoldsClaim(record, claim)))
            {
                changes.Remove(record);
            }
        }

        return Task.CompletedTask;
    }

    public override Task<IList<TUser>> GetUsersForClaimAsync(Claim claim, CancellationToken cancellationToken = default)
    {
        ThrowIfEnded(cancellationToken);
        ArgumentNullException.ThrowIfNull(claim);

        var holders = Database.Set(IdentityRecords.UserClaim).Index(IdentityRecords.ByClaim).Find(IndexKey.Equal(claim.Type, claim.Value));
        return Task.FromResult(OwnersOf(holders));
    }

    // --- External logins of a user ---

    public override Task AddLoginAsync(TUser user, UserLoginInfo login, CancellationToken cancellationToken = default)
    {
        ThrowIfEnded(cancellationToken);
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(login);

        var changes = _kept.Of(user);
        if (changes.Restore(IdentityRecords.UserLogin, IdentityRecords.UserLoginKey(login.LoginProvider, login.ProviderKey)) is { } own)
        {
            IdentityRecords.SetLoginName(own, login.ProviderDisplayName);
            changes.Change(own);
        }
        else
        {
            changes.Add(
                IdentityRecords.NewUserLogin(Database, user.Id, login),
                whenTaken: ErrorDescriber.LoginAlreadyAssociated());
        }

        return Task.CompletedTask;
    }

    // The key does not name the user, so a login of somebody else is found too, and left.
    public override Task RemoveLoginAsync(TUser user, string loginProvider, string providerKey, CancellationToken cancellationToken = default)
    {
        ThrowIfEnded(cancellationToken);
        ArgumentNullException.ThrowIfNull(user);

        var changes = _kept.Of(user);
        var login = changes.Get(IdentityRecords.UserLogin, IdentityRecords.UserLoginKey(loginProvider, providerKey));
        if (login?.Get<string>(IdentityRecords.UserId) == user.Id)
        {
            changes.Remove(login);
        }

        return Task.CompletedTask;
    }

    public override Task<IList<UserLoginInfo>> GetLoginsAsync(TUser user, CancellationToken cancellationToken = default)
    {
        ThrowIfEnded(cancellationToken);
        ArgumentNullException.ThrowIfNull(user);

        return Task.FromResult<IList<UserLoginInfo>>([.. Stored(IdentityRecords.UserLogin, user).Select(IdentityRecords.ToLoginInfo)]);
    }

    // The sign-in through an external provider: the base goes on from the login to its user.
    protected override Task<IdentityUserLogin<string>?> FindUserLoginAsync(string loginProvider, string providerKey, CancellationToken cancellationToken)
    {
        ThrowIfEnded(cancellationToken);
        var login = Database.Set(IdentityRecords.UserLogin).Get(IdentityRecords.UserLoginKey(loginProvider, providerKey));
        return Task.FromResult(login is null ? null : IdentityRecords.ToUserLogin(login));
    }

    // The base never calls it, and it is not given the user object whose changes it would have to see.
    protected override Task<IdentityUserLogin<string>?> FindUserLoginAsync(string userId, string loginProvider, string providerKey, CancellationToken cancellationToken) =>
        throw new UnreachableException();

    // --- Named values of a user: tokens, the authenticator key, recovery codes ---

    // The base changes the token it found and expects the store to notice. A read here is a copy, so
    // the change is kept explicitly. A stored token is written over with the fields the application added.
    public override Task SetTokenAsync(TUser user, string loginProvider, string name, string? value, CancellationToken cancellationToken)
    {
        ThrowIfEnded(cancellationToken);
        ArgumentNullException.ThrowIfNull(user);

        var changes = _kept.Of(user);
        var token = changes.Get(IdentityRecords.UserToken, IdentityRecords.UserTokenKey(user.Id, loginProvider, name))
            ?? IdentityRecords.NewUserToken(Database, user.Id, loginProvider, name);
        IdentityRecords.SetTokenValue(token, value);
        changes.Put(token);
        return Task.CompletedTask;
    }

    public override Task RemoveTokenAsync(TUser user, string loginProvider, string name, CancellationToken cancellationToken)
    {
        ThrowIfEnded(cancellationToken);
        ArgumentNullException.ThrowIfNull(user);

        var changes = _kept.Of(user);
        if (changes.Get(IdentityRecords.UserToken, IdentityRecords.UserTokenKey(user.Id, loginProvider, name)) is { } token)
        {
            changes.Remove(token);
        }

        return Task.CompletedTask;
    }

    protected override Task<IdentityUserToken<string>?> FindTokenAsync(TUser user, string loginProvider, string name, CancellationToken cancellationToken)
    {
        ThrowIfEnded(cancellationToken);
        var token = _kept.Of(user).Get(IdentityRecords.UserToken, IdentityRecords.UserTokenKey(user.Id, loginProvider, name));
        return Task.FromResult(token is null ? null : IdentityRecords.ToUserToken(token));
    }

    // The base calls these two only from the members overridden above. They are not given the user
    // object a change has to be kept for.
    protected override Task AddUserTokenAsync(IdentityUserToken<string> token) => throw new UnreachableException();

    protected override Task RemoveUserTokenAsync(IdentityUserToken<string> token) => throw new UnreachableException();

    // --- Passkeys of a user ---

    // The key does not name the user, so a passkey of somebody else is found too. It is added as new
    // then, and the save is refused with DuplicateKey: Identity has no error for it. An own passkey,
    // stored or kept, removed or not, is updated, and a passkey kept as new stays new.
    public Task AddOrUpdatePasskeyAsync(TUser user, UserPasskeyInfo passkey, CancellationToken cancellationToken)
    {
        ThrowIfEnded(cancellationToken);
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(passkey);

        var changes = _kept.Of(user);
        var key = IdentityRecords.UserPasskeyKey(passkey.CredentialId);
        var own = changes.Restore(IdentityRecords.UserPasskey, key) ?? changes.Get(IdentityRecords.UserPasskey, key);
        if (own?.Get<string>(IdentityRecords.UserId) == user.Id)
        {
            IdentityRecords.UpdatePasskey(own, passkey);
            changes.Change(own);
        }
        else
        {
            changes.Add(IdentityRecords.NewUserPasskey(Database, user.Id, passkey), whenTaken: null);
        }

        return Task.CompletedTask;
    }

    public Task<IList<UserPasskeyInfo>> GetPasskeysAsync(TUser user, CancellationToken cancellationToken)
    {
        ThrowIfEnded(cancellationToken);
        ArgumentNullException.ThrowIfNull(user);

        return Task.FromResult<IList<UserPasskeyInfo>>([.. Stored(IdentityRecords.UserPasskey, user).Select(IdentityRecords.ToPasskeyInfo)]);
    }

    // The sign-in with a passkey: the base has no member for it.
    public Task<TUser?> FindByPasskeyIdAsync(byte[] credentialId, CancellationToken cancellationToken)
    {
        ThrowIfEnded(cancellationToken);
        ArgumentNullException.ThrowIfNull(credentialId);

        var passkey = Database.Set(IdentityRecords.UserPasskey).Get(IdentityRecords.UserPasskeyKey(credentialId));
        return Task.FromResult(passkey is null ? null : Database.Set<TUser>().Get(passkey.Get<string>(IdentityRecords.UserId)!));
    }

    public Task<UserPasskeyInfo?> FindPasskeyAsync(TUser user, byte[] credentialId, CancellationToken cancellationToken)
    {
        ThrowIfEnded(cancellationToken);
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(credentialId);

        var passkey = FindOwnPasskey(user, credentialId);
        return Task.FromResult(passkey is null ? null : IdentityRecords.ToPasskeyInfo(passkey));
    }

    public Task RemovePasskeyAsync(TUser user, byte[] credentialId, CancellationToken cancellationToken)
    {
        ThrowIfEnded(cancellationToken);
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(credentialId);

        if (FindOwnPasskey(user, credentialId) is { } passkey)
        {
            _kept.Of(user).Remove(passkey);
        }

        return Task.CompletedTask;
    }

    // The passkey of this user as its kept changes leave it; one of somebody else is not found.
    private LatticeRecord? FindOwnPasskey(TUser user, byte[] credentialId)
    {
        var passkey = _kept.Of(user).Get(IdentityRecords.UserPasskey, IdentityRecords.UserPasskeyKey(credentialId));
        return passkey?.Get<string>(IdentityRecords.UserId) == user.Id ? passkey : null;
    }

    // --- Shared ---

    // What the user owns in the database alone, without the changes that are not saved.
    private IEnumerable<LatticeRecord> Stored(string entityName, TUser user) =>
        Database.Set(entityName).Index(IdentityRecords.ByUser).Find(IndexKey.Equal(user.Id));

    // Each user once, however many of the records it owns. One deleted beside this search is skipped.
    private IList<TUser> OwnersOf(IEnumerable<LatticeRecord> records)
    {
        var users = records
            .Select(record => record.Get<string>(IdentityRecords.UserId)!)
            .Distinct()
            .Select(userId => Database.Set<TUser>().Get(userId));
        return [.. users.OfType<TUser>()];
    }

    // The Identity error for a refusal of the user itself, or null when Identity has none.
    private IdentityError? ErrorOf(LatticeException refusal, TUser user) => refusal.Error switch
    {
        LatticeErrorEnum.RevisionConflict => ErrorDescriber.ConcurrencyFailure(),
        LatticeErrorEnum.UniqueConstraintViolation when refusal.IndexName == IdentityRecords.ByNormalizedUserName =>
            ErrorDescriber.DuplicateUserName(user.UserName!),
        LatticeErrorEnum.UniqueConstraintViolation when refusal.IndexName == IdentityRecords.ByNormalizedEmail =>
            ErrorDescriber.DuplicateEmail(user.Email!),
        _ => null,
    };

    private void ThrowIfEnded(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
    }
}
