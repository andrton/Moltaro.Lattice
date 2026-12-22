using System.Security.Claims;

namespace Moltaro.Lattice.AspNet.Identity.Tests.Roles;

// A role is saved and deleted with its claims, and is refused when it is outdated or its name is taken.
public sealed class RoleStoreTests
{
    private static readonly Claim Permission = new("permission", "read");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Claim_changed_with_an_outdated_role_is_refused_and_never_stored(bool removed)
    {
        await using var app = await IdentityApp.StartAsync();
        var roleId = await app.AddRoleAsync("Auditor");
        if (removed)
        {
            await StoreClaimAsync(app, roleId, Permission);
        }

        await using var scope = app.NewScope();
        var role = (await scope.Roles.FindByIdAsync(roleId))!;
        await StoreClaimAsync(app, roleId, new Claim("level", "3"));
        var before = CountClaims(app, roleId);

        var result = removed
            ? await scope.Roles.RemoveClaimAsync(role, Permission)
            : await scope.Roles.AddClaimAsync(role, Permission);

        Assert.Equal(nameof(IdentityErrorDescriber.ConcurrencyFailure), Assert.Single(result.Errors).Code);
        Assert.Equal(before, CountClaims(app, roleId));

        // Not by a later save either, one with the current version included.
        Assert.False((await scope.Roles.UpdateAsync(role)).Succeeded);
        role.ConcurrencyStamp = app.Database.Set<AppRole>().Get(roleId)!.ConcurrencyStamp;
        Assert.True((await scope.Roles.UpdateAsync(role)).Succeeded);
        Assert.Equal(before, CountClaims(app, roleId));
    }

    [Fact]
    public async Task Saving_one_copy_of_a_role_does_not_write_what_was_changed_for_another_copy()
    {
        await using var app = await IdentityApp.StartAsync();
        var roleId = await app.AddRoleAsync("Auditor");
        await using var scope = app.NewScope();
        var first = (await scope.Roles.FindByIdAsync(roleId))!;
        var second = (await scope.Roles.FindByIdAsync(roleId))!;
        await ((IRoleClaimStore<AppRole>)scope.RoleStore).AddClaimAsync(first, Permission, CancellationToken.None);

        Assert.True((await scope.Roles.UpdateAsync(second)).Succeeded);
        Assert.Equal(0, CountClaims(app, roleId));

        // The first copy is outdated now, and its change is refused with it.
        var result = await scope.Roles.UpdateAsync(first);
        Assert.Equal(nameof(IdentityErrorDescriber.ConcurrencyFailure), Assert.Single(result.Errors).Code);
        Assert.Equal(0, CountClaims(app, roleId));
    }

    // RoleManager saves the role after each change of a claim, so the store is called directly.
    [Fact]
    public async Task Claim_added_without_a_save_and_then_removed_is_not_stored()
    {
        await using var app = await IdentityApp.StartAsync();
        var roleId = await app.AddRoleAsync("Auditor");
        await using var scope = app.NewScope();
        var role = (await scope.Roles.FindByIdAsync(roleId))!;
        var claims = (IRoleClaimStore<AppRole>)scope.RoleStore;

        await claims.AddClaimAsync(role, Permission, CancellationToken.None);
        await claims.RemoveClaimAsync(role, Permission, CancellationToken.None);

        Assert.True((await scope.Roles.UpdateAsync(role)).Succeeded);
        Assert.Equal(0, CountClaims(app, roleId));
    }

    // The object holds the current version at the save, and its change was made at an older one.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Claim_kept_at_another_version_of_the_role_is_refused_and_never_stored(bool throughAnotherStore)
    {
        await using var app = await IdentityApp.StartAsync();
        var roleId = await app.AddRoleAsync("Auditor");
        await using var scope = app.NewScope();
        await using var other = app.NewScope();
        var role = (await scope.Roles.FindByIdAsync(roleId))!;
        await ((IRoleClaimStore<AppRole>)scope.RoleStore).AddClaimAsync(role, Permission, CancellationToken.None);

        if (throughAnotherStore)
        {
            Assert.True((await other.Roles.UpdateAsync(role)).Succeeded);
        }
        else
        {
            var otherCopy = (await other.Roles.FindByIdAsync(roleId))!;
            Assert.True((await other.Roles.UpdateAsync(otherCopy)).Succeeded);
            role.ConcurrencyStamp = otherCopy.ConcurrencyStamp;
        }

        var result = await scope.Roles.UpdateAsync(role);

        Assert.Equal(nameof(IdentityErrorDescriber.ConcurrencyFailure), Assert.Single(result.Errors).Code);
        Assert.True((await scope.Roles.UpdateAsync(role)).Succeeded);
        Assert.Equal(0, CountClaims(app, roleId));
    }

    [Fact]
    public async Task Claim_kept_for_a_new_role_is_stored_when_the_role_is_created_and_the_role_can_be_changed_again()
    {
        await using var app = await IdentityApp.StartAsync();
        await using var scope = app.NewScope();
        var role = new AppRole("Auditor");
        await ((IRoleClaimStore<AppRole>)scope.RoleStore).AddClaimAsync(role, Permission, CancellationToken.None);

        Assert.True((await scope.Roles.CreateAsync(role)).Succeeded);
        Assert.Equal(1, CountClaims(app, role.Id));

        Assert.True((await scope.Roles.AddClaimAsync(role, new Claim("level", "3"))).Succeeded);
        Assert.True((await scope.Roles.RemoveClaimAsync(role, Permission)).Succeeded);
        Assert.Equal(1, CountClaims(app, role.Id));
    }

    // RoleManager looks for the name before it calls the store. The store is called directly here, as
    // if the name had been taken after that look.
    [Theory]
    [InlineData(StoresOnEnum.Master)]
    [InlineData(StoresOnEnum.Child)]
    public async Task Role_that_takes_the_name_of_another_through_the_store_is_a_duplicate_role_name(StoresOnEnum storesOn)
    {
        await using var app = await IdentityApp.StartAsync(storesOn: storesOn);
        await app.AddRoleAsync("Auditor");
        var reviewerId = await app.AddRoleAsync("Reviewer");
        await using var scope = app.NewScope();
        var reviewer = (await scope.Roles.FindByIdAsync(reviewerId))!;

        await scope.RoleStore.SetRoleNameAsync(reviewer, "Auditor", CancellationToken.None);
        await scope.RoleStore.SetNormalizedRoleNameAsync(reviewer, "AUDITOR", CancellationToken.None);
        var renamed = await scope.RoleStore.UpdateAsync(reviewer, CancellationToken.None);
        var created = await scope.RoleStore.CreateAsync(
            new AppRole("Auditor") { NormalizedName = "AUDITOR" },
            CancellationToken.None);

        Assert.Equal(nameof(IdentityErrorDescriber.DuplicateRoleName), Assert.Single(renamed.Errors).Code);
        Assert.Equal(nameof(IdentityErrorDescriber.DuplicateRoleName), Assert.Single(created.Errors).Code);
        Assert.Equal(["Auditor", "Reviewer"], app.Database.Set<AppRole>().Enumerate().Select(role => role.Name).Order());
    }

    [Fact]
    public async Task Deleting_a_role_removes_its_claims_and_memberships_and_a_new_role_with_its_id_has_none()
    {
        await using var app = await IdentityApp.StartAsync();
        var roleId = await app.AddRoleAsync("Auditor");
        var otherId = await app.AddRoleAsync("Reviewer");
        await StoreClaimAsync(app, roleId, Permission);
        await StoreClaimAsync(app, otherId, Permission);
        foreach (var name in new[] { "ada", "grace" })
        {
            await AddUserInBothRolesAsync(app, name);
        }

        Assert.Equal(2, CountMembers(app, roleId));

        await using var scope = app.NewScope();
        var role = (await scope.Roles.FindByIdAsync(roleId))!;
        Assert.True((await scope.Roles.DeleteAsync(role)).Succeeded);

        Assert.Null(app.Database.Set<AppRole>().Get(roleId));
        Assert.Equal(0, CountClaims(app, roleId));
        Assert.Equal(0, CountMembers(app, roleId));

        // The other role keeps what it has.
        Assert.Equal(1, CountClaims(app, otherId));
        Assert.Equal(2, CountMembers(app, otherId));

        var successor = new AppRole("Auditor") { Id = roleId };
        Assert.True((await scope.Roles.CreateAsync(successor)).Succeeded);
        Assert.Empty(await scope.Users.GetUsersInRoleAsync("Auditor"));
        Assert.Empty(await scope.Roles.GetClaimsAsync(successor));
    }

    [Fact]
    public async Task Deleting_an_outdated_copy_of_a_role_is_a_concurrency_failure_and_deletes_nothing()
    {
        await using var app = await IdentityApp.StartAsync();
        var roleId = await app.AddRoleAsync("Auditor");
        await app.AddRoleAsync("Reviewer");
        await AddUserInBothRolesAsync(app, "ada");
        await using var scope = app.NewScope();
        var role = (await scope.Roles.FindByIdAsync(roleId))!;
        await StoreClaimAsync(app, roleId, Permission);

        var result = await scope.Roles.DeleteAsync(role);

        Assert.Equal(nameof(IdentityErrorDescriber.ConcurrencyFailure), Assert.Single(result.Errors).Code);
        Assert.NotNull(app.Database.Set<AppRole>().Get(roleId));
        Assert.Equal(1, CountClaims(app, roleId));
        Assert.Equal(1, CountMembers(app, roleId));
    }

    // Stores a claim in a unit of work of its own, which saves the role with it.
    private static async Task StoreClaimAsync(IdentityApp app, string roleId, Claim claim)
    {
        await using var scope = app.NewScope();
        var role = (await scope.Roles.FindByIdAsync(roleId))!;
        Assert.True((await scope.Roles.AddClaimAsync(role, claim)).Succeeded);
    }

    private static async Task AddUserInBothRolesAsync(IdentityApp app, string userName)
    {
        var userId = await app.AddUserAsync(userName);
        await using var scope = app.NewScope();
        var user = (await scope.Users.FindByIdAsync(userId))!;
        Assert.True((await scope.Users.AddToRolesAsync(user, ["Auditor", "Reviewer"])).Succeeded);
    }

    private static int CountClaims(IdentityApp app, string roleId) => app.Count("IdentityRoleClaim", "ByRole", roleId);

    private static int CountMembers(IdentityApp app, string roleId) => app.Count("IdentityUserRole", "ByRole", roleId);
}
