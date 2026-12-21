using System.Security.Claims;

namespace Moltaro.Lattice.AspNet.Identity.Tests.Failures;

// A failure that Identity has no error for reaches the caller as the database reported it.
public sealed class DatabaseErrorTests
{
    [Fact(Skip = SkipReason.StoresNotImplemented)]
    public async Task User_created_with_an_id_that_exists_is_a_duplicate_key()
    {
        await using var app = await IdentityApp.StartAsync();
        var userId = await app.AddUserAsync("ada");
        await using var scope = app.NewScope();

        var exception = await Assert.ThrowsAsync<LatticeException>(
            () => scope.Users.CreateAsync(new AppUser { Id = userId, UserName = "grace" }));

        Assert.Equal(LatticeErrorEnum.DuplicateKey, exception.Error);
        Assert.Equal("ada", app.Database.Set<AppUser>().Get(userId)!.UserName);
    }

    [Fact(Skip = SkipReason.StoresNotImplemented)]
    public async Task Unique_index_of_the_application_is_named_and_is_no_duplicate_of_Identity()
    {
        await using var app = await IdentityApp.StartAsync(
            schema: AppSchema.CompileWith(tables => tables.Table("User").Named("Indexes", "ByTenant")["Unique"] = true));
        await using var scope = app.NewScope();
        Assert.True((await scope.Users.CreateAsync(new AppUser { UserName = "ada", TenantId = 1 })).Succeeded);

        var exception = await Assert.ThrowsAsync<LatticeException>(
            () => scope.Users.CreateAsync(new AppUser { UserName = "grace", TenantId = 1 }));

        Assert.Equal(LatticeErrorEnum.UniqueConstraintViolation, exception.Error);
        Assert.Equal("ByTenant", exception.IndexName);
    }

    // The write may have been executed, or was, so the caller has to look. Whatever it finds, the changes
    // of the failed save are not written again with the next one.
    [Theory(Skip = SkipReason.StoresNotImplemented)]
    [InlineData(LatticeErrorEnum.IndeterminateOutcome)]
    [InlineData(LatticeErrorEnum.SynchronizationTimeout)]
    public async Task Save_with_an_uncertain_end_reports_it_and_drops_the_changes(LatticeErrorEnum error)
    {
        FailingDatabase? failing = null;
        await using var app = await IdentityApp.StartAsync(decorate: database => failing = new FailingDatabase(database));
        var userId = await app.AddUserAsync("ada");
        var roleId = await app.AddRoleAsync("Auditor");
        await using var scope = app.NewScope();
        var user = (await scope.Users.FindByIdAsync(userId))!;
        var role = (await scope.Roles.FindByIdAsync(roleId))!;
        LatticePosition? position = error == LatticeErrorEnum.SynchronizationTimeout ? app.Database.Position : null;

        await ExpectFailureAsync(() => scope.Users.AddToRoleAsync(user, "Auditor"));
        await ExpectFailureAsync(() => scope.Roles.AddClaimAsync(role, new Claim("permission", "read")));

        Assert.True((await scope.Users.UpdateAsync(user)).Succeeded);
        Assert.True((await scope.Roles.UpdateAsync(role)).Succeeded);
        Assert.Equal(0, app.Count("IdentityUserRole", "ByUser", userId));
        Assert.Equal(0, app.Count("IdentityRoleClaim", "ByRole", roleId));

        async Task ExpectFailureAsync(Func<Task<IdentityResult>> save)
        {
            failing!.FailNextCommit(new LatticeException(error, "The test ends this commit so.") { CommittedPosition = position });

            var exception = await Assert.ThrowsAsync<LatticeException>(save);

            Assert.Equal(error, exception.Error);
            Assert.Equal(position, exception.CommittedPosition);
        }
    }
}
