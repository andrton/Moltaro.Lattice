using System.Security.Claims;
using Moltaro.Lattice.AspNet.Identity.Tests.Users;

namespace Moltaro.Lattice.AspNet.Identity.Tests.Failures;

// A cancelled token and a disposed store end every operation that would touch the database. The
// stores are called directly: the managers pass no token of the caller and refuse a disposed state themselves.
public sealed class EndedOperationTests
{
    [Fact]
    public async Task Cancelled_token_ends_every_operation_and_nothing_is_written()
    {
        await using var app = await IdentityApp.StartAsync();
        await app.AddRoleAsync("Auditor");
        var userId = await app.AddUserAsync("ada");
        await using var scope = app.NewScope();
        var user = (await scope.Users.FindByIdAsync(userId))!;
        var role = (await scope.Roles.FindByNameAsync("Auditor"))!;
        var before = app.Database.Position;

        foreach (var (name, run) in Operations(scope.UserStore, scope.RoleStore, user, role))
        {
            var exception = await Record.ExceptionAsync(() => run(new CancellationToken(canceled: true)));
            Assert.True(exception is OperationCanceledException, $"{name} ended with {exception?.GetType().Name ?? "no error"}.");
        }

        Assert.Equal(before, app.Database.Position);

        // Nor was a change kept for a later save.
        Assert.True((await scope.Users.UpdateAsync(user)).Succeeded);
        Assert.True((await scope.Roles.UpdateAsync(role)).Succeeded);
        foreach (var entityName in new[] { "IdentityUserRole", "IdentityUserClaim", "IdentityUserLogin", "IdentityUserToken", "IdentityUserPasskey" })
        {
            Assert.Equal(0, app.Count(entityName, "ByUser", userId));
        }

        Assert.Equal(0, app.Count("IdentityRoleClaim", "ByRole", role.Id));
    }

    // The token is cancelled before the call, or while the database commits.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cancelled_save_drops_the_changes(bool beforeTheCall)
    {
        FailingDatabase? failing = null;
        await using var app = await IdentityApp.StartAsync(decorate: database => failing = new FailingDatabase(database));
        await app.AddRoleAsync("Auditor");
        var userId = await app.AddUserAsync("ada");
        await using var scope = app.NewScope();
        var user = (await scope.Users.FindByIdAsync(userId))!;
        var role = (await scope.Roles.FindByNameAsync("Auditor"))!;
        await ((IUserRoleStore<AppUser>)scope.UserStore).AddToRoleAsync(user, "AUDITOR", CancellationToken.None);
        await ((IRoleClaimStore<AppRole>)scope.RoleStore).AddClaimAsync(role, new Claim("permission", "read"), CancellationToken.None);

        await CancelAsync(token => scope.UserStore.UpdateAsync(user, token));
        await CancelAsync(token => scope.RoleStore.UpdateAsync(role, token));

        Assert.True((await scope.Users.UpdateAsync(user)).Succeeded);
        Assert.True((await scope.Roles.UpdateAsync(role)).Succeeded);
        Assert.Equal(0, app.Count("IdentityUserRole", "ByUser", userId));
        Assert.Equal(0, app.Count("IdentityRoleClaim", "ByRole", role.Id));

        async Task CancelAsync(Func<CancellationToken, Task<IdentityResult>> save)
        {
            if (!beforeTheCall)
            {
                failing!.FailNextCommit(new OperationCanceledException());
            }

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => save(new CancellationToken(canceled: beforeTheCall)));
        }
    }

    // The save after the cancelled call shows what was still kept.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cancelled_create_and_cancelled_delete_drop_the_changes(bool beforeTheCall)
    {
        FailingDatabase? failing = null;
        await using var app = await IdentityApp.StartAsync(decorate: database => failing = new FailingDatabase(database));
        await using var scope = app.NewScope();
        var user = new AppUser { UserName = "ada", NormalizedUserName = "ADA" };
        var role = new AppRole("Auditor") { NormalizedName = "AUDITOR" };

        await KeepClaimsAsync();
        await CancelAsync(token => scope.UserStore.CreateAsync(user, token));
        await CancelAsync(token => scope.RoleStore.CreateAsync(role, token));
        Assert.True((await scope.UserStore.CreateAsync(user, CancellationToken.None)).Succeeded);
        Assert.True((await scope.RoleStore.CreateAsync(role, CancellationToken.None)).Succeeded);
        ExpectNoClaims();

        await KeepClaimsAsync();
        await CancelAsync(token => scope.UserStore.DeleteAsync(user, token));
        await CancelAsync(token => scope.RoleStore.DeleteAsync(role, token));
        Assert.True((await scope.UserStore.UpdateAsync(user, CancellationToken.None)).Succeeded);
        Assert.True((await scope.RoleStore.UpdateAsync(role, CancellationToken.None)).Succeeded);
        ExpectNoClaims();

        async Task KeepClaimsAsync()
        {
            var claim = new Claim("level", "3");
            await ((IUserClaimStore<AppUser>)scope.UserStore).AddClaimsAsync(user, [claim], CancellationToken.None);
            await ((IRoleClaimStore<AppRole>)scope.RoleStore).AddClaimAsync(role, claim, CancellationToken.None);
        }

        async Task CancelAsync(Func<CancellationToken, Task<IdentityResult>> save)
        {
            if (!beforeTheCall)
            {
                failing!.FailNextCommit(new OperationCanceledException());
            }

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => save(new CancellationToken(canceled: beforeTheCall)));
        }

        void ExpectNoClaims()
        {
            Assert.Equal(0, app.Count("IdentityUserClaim", "ByUser", user.Id));
            Assert.Equal(0, app.Count("IdentityRoleClaim", "ByRole", role.Id));
        }
    }

    [Fact]
    public async Task Disposed_store_refuses_every_operation_and_nothing_is_written()
    {
        await using var app = await IdentityApp.StartAsync();
        await app.AddRoleAsync("Auditor");
        var userId = await app.AddUserAsync("ada");
        await using var scope = app.NewScope();
        var user = (await scope.Users.FindByIdAsync(userId))!;
        var role = (await scope.Roles.FindByNameAsync("Auditor"))!;
        var before = app.Database.Position;

        scope.UserStore.Dispose();
        scope.RoleStore.Dispose();

        foreach (var (name, run) in Operations(scope.UserStore, scope.RoleStore, user, role))
        {
            var exception = await Record.ExceptionAsync(() => run(CancellationToken.None));
            Assert.True(exception is ObjectDisposedException, $"{name} ended with {exception?.GetType().Name ?? "no error"}.");
        }

        Assert.Throws<ObjectDisposedException>(() => ((IQueryableUserStore<AppUser>)scope.UserStore).Users.ToList());
        Assert.Throws<ObjectDisposedException>(() => ((IQueryableRoleStore<AppRole>)scope.RoleStore).Roles.ToList());
        Assert.Equal(before, app.Database.Position);
    }

    // Every operation of the two stores that takes a token and reads or changes stored data.
    private static IEnumerable<(string Name, Func<CancellationToken, Task> Run)> Operations(
        IUserStore<AppUser> users,
        IRoleStore<AppRole> roles,
        AppUser user,
        AppRole role)
    {
        var claim = new Claim("level", "3");
        var login = new UserLoginInfo("github", "42", "GitHub");
        var emails = (IUserEmailStore<AppUser>)users;
        var memberships = (IUserRoleStore<AppUser>)users;
        var claims = (IUserClaimStore<AppUser>)users;
        var logins = (IUserLoginStore<AppUser>)users;
        var tokens = (IUserAuthenticationTokenStore<AppUser>)users;
        var passkeys = (IUserPasskeyStore<AppUser>)users;
        var passkey = Passkeys.New(Passkeys.CredentialId(16));
        var roleClaims = (IRoleClaimStore<AppRole>)roles;

        return
        [
            ("Create a user", token => users.CreateAsync(new AppUser { UserName = "grace", NormalizedUserName = "GRACE" }, token)),
            ("Update a user", token => users.UpdateAsync(user, token)),
            ("Delete a user", token => users.DeleteAsync(user, token)),
            ("Find a user by id", token => users.FindByIdAsync(user.Id, token)),
            ("Find a user by name", token => users.FindByNameAsync("ADA", token)),
            ("Find a user by email", token => emails.FindByEmailAsync("ADA@EXAMPLE.ORG", token)),
            ("Add to a role", token => memberships.AddToRoleAsync(user, "AUDITOR", token)),
            ("Remove from a role", token => memberships.RemoveFromRoleAsync(user, "AUDITOR", token)),
            ("Get the roles", token => memberships.GetRolesAsync(user, token)),
            ("Is in a role", token => memberships.IsInRoleAsync(user, "AUDITOR", token)),
            ("Get the users in a role", token => memberships.GetUsersInRoleAsync("AUDITOR", token)),
            ("Get the claims", token => claims.GetClaimsAsync(user, token)),
            ("Add claims", token => claims.AddClaimsAsync(user, [claim], token)),
            ("Replace a claim", token => claims.ReplaceClaimAsync(user, claim, new Claim("level", "4"), token)),
            ("Remove claims", token => claims.RemoveClaimsAsync(user, [claim], token)),
            ("Get the users for a claim", token => claims.GetUsersForClaimAsync(claim, token)),
            ("Add a login", token => logins.AddLoginAsync(user, login, token)),
            ("Remove a login", token => logins.RemoveLoginAsync(user, "github", "42", token)),
            ("Get the logins", token => logins.GetLoginsAsync(user, token)),
            ("Find a user by login", token => logins.FindByLoginAsync("github", "42", token)),
            ("Set a token", token => tokens.SetTokenAsync(user, "github", "access_token", "secret", token)),
            ("Get a token", token => tokens.GetTokenAsync(user, "github", "access_token", token)),
            ("Remove a token", token => tokens.RemoveTokenAsync(user, "github", "access_token", token)),
            ("Add or update a passkey", token => passkeys.AddOrUpdatePasskeyAsync(user, passkey, token)),
            ("Get the passkeys", token => passkeys.GetPasskeysAsync(user, token)),
            ("Find a user by passkey", token => passkeys.FindByPasskeyIdAsync(passkey.CredentialId, token)),
            ("Find a passkey", token => passkeys.FindPasskeyAsync(user, passkey.CredentialId, token)),
            ("Remove a passkey", token => passkeys.RemovePasskeyAsync(user, passkey.CredentialId, token)),
            ("Create a role", token => roles.CreateAsync(new AppRole("Reviewer") { NormalizedName = "REVIEWER" }, token)),
            ("Update a role", token => roles.UpdateAsync(role, token)),
            ("Delete a role", token => roles.DeleteAsync(role, token)),
            ("Find a role by id", token => roles.FindByIdAsync(role.Id, token)),
            ("Find a role by name", token => roles.FindByNameAsync("AUDITOR", token)),
            ("Get the claims of a role", token => roleClaims.GetClaimsAsync(role, token)),
            ("Add a claim to a role", token => roleClaims.AddClaimAsync(role, claim, token)),
            ("Remove a claim from a role", token => roleClaims.RemoveClaimAsync(role, claim, token)),
        ];
    }
}
