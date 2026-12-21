namespace Moltaro.Lattice.AspNet.Identity.Tests.Users;

// One e-mail address and several users.
public sealed class UserEmailTests
{
    private static readonly LatticeSchema OneUserPerEmail =
        AppSchema.CompileWith(tables => tables.Table("User").Named("Indexes", "ByNormalizedEmail")["Unique"] = true);

    [Fact(Skip = SkipReason.StoresNotImplemented)]
    public async Task Email_of_two_users_finds_neither_and_is_an_error()
    {
        await using var app = await IdentityApp.StartAsync();
        await using var scope = app.NewScope();
        Assert.True((await scope.Users.CreateAsync(new AppUser { UserName = "ada", Email = "team@example.org" })).Succeeded);
        Assert.True((await scope.Users.CreateAsync(new AppUser { UserName = "grace", Email = "team@example.org" })).Succeeded);

        // The caller may be about to reset a password, so no user is chosen for it.
        await Assert.ThrowsAsync<InvalidOperationException>(() => scope.Users.FindByEmailAsync("team@example.org"));
    }

    [Fact(Skip = SkipReason.StoresNotImplemented)]
    public async Task Email_declared_unique_is_refused_for_a_second_user()
    {
        await using var app = await IdentityApp.StartAsync(schema: OneUserPerEmail);
        var graceId = await app.AddUserAsync("grace");
        await using var scope = app.NewScope();
        Assert.True((await scope.Users.CreateAsync(new AppUser { UserName = "ada", Email = "ada@example.org" })).Succeeded);

        // A new user, and then a stored one.
        var created = await scope.Users.CreateAsync(new AppUser { UserName = "linus", Email = "ADA@example.org" });
        Assert.Equal(nameof(IdentityErrorDescriber.DuplicateEmail), Assert.Single(created.Errors).Code);
        Assert.Null(await scope.Users.FindByNameAsync("linus"));

        var grace = (await scope.Users.FindByIdAsync(graceId))!;
        var changed = await scope.Users.SetEmailAsync(grace, "ada@example.org");
        Assert.Equal(nameof(IdentityErrorDescriber.DuplicateEmail), Assert.Single(changed.Errors).Code);
        Assert.Null(app.Database.Set<AppUser>().Get(graceId)!.Email);
    }

    [Fact(Skip = SkipReason.StoresNotImplemented)]
    public async Task Users_without_an_email_are_stored_when_the_email_is_declared_unique()
    {
        await using var app = await IdentityApp.StartAsync(schema: OneUserPerEmail);

        var adaId = await app.AddUserAsync("ada");
        var graceId = await app.AddUserAsync("grace");

        Assert.NotNull(app.Database.Set<AppUser>().Get(adaId));
        Assert.NotNull(app.Database.Set<AppUser>().Get(graceId));
    }
}
