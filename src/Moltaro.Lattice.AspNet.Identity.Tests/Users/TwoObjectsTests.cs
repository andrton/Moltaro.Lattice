namespace Moltaro.Lattice.AspNet.Identity.Tests.Users;

// Two user objects in one unit of work. A change belongs to the object it was made with.
public sealed class TwoObjectsTests
{
    [Theory(Skip = SkipReason.StoresNotImplemented)]
    [InlineData(UserPartEnum.Role)]
    [InlineData(UserPartEnum.Claim)]
    [InlineData(UserPartEnum.Login)]
    [InlineData(UserPartEnum.Token)]
    public async Task Saving_one_user_does_not_write_what_was_changed_for_another(UserPartEnum part)
    {
        var validator = new ControlledValidator();
        await using var app = await IdentityApp.StartAsync(validator: validator);
        await app.AddRoleAsync(UserParts.Role);
        var adaId = await app.AddUserAsync("ada");
        var graceId = await app.AddUserAsync("grace");
        await using var scope = app.NewScope();
        var ada = (await scope.Users.FindByIdAsync(adaId))!;
        var grace = (await scope.Users.FindByIdAsync(graceId))!;
        await validator.RefuseAsync(() => UserParts.AddAsync(scope.Users, ada, part));

        Assert.True((await scope.Users.UpdateAsync(grace)).Succeeded);

        Assert.Equal(0, UserParts.Count(app, adaId, part));
        Assert.Equal(0, UserParts.Count(app, graceId, part));

        // It was not lost either: the save of its own user writes it.
        Assert.True((await scope.Users.UpdateAsync(ada)).Succeeded);
        Assert.Equal(1, UserParts.Count(app, adaId, part));
    }

    [Theory(Skip = SkipReason.StoresNotImplemented)]
    [InlineData(UserPartEnum.Role)]
    [InlineData(UserPartEnum.Claim)]
    [InlineData(UserPartEnum.Login)]
    [InlineData(UserPartEnum.Token)]
    public async Task Saving_one_copy_of_a_user_does_not_write_what_was_changed_for_another_copy(UserPartEnum part)
    {
        var validator = new ControlledValidator();
        await using var app = await IdentityApp.StartAsync(validator: validator);
        await app.AddRoleAsync(UserParts.Role);
        var userId = await app.AddUserAsync("ada");
        await using var scope = app.NewScope();
        var first = (await scope.Users.FindByIdAsync(userId))!;
        var second = (await scope.Users.FindByIdAsync(userId))!;
        await validator.RefuseAsync(() => UserParts.AddAsync(scope.Users, first, part));

        Assert.True((await scope.Users.UpdateAsync(second)).Succeeded);
        Assert.Equal(0, UserParts.Count(app, userId, part));

        // The first copy is outdated now, and its change is refused with it.
        var result = await scope.Users.UpdateAsync(first);
        Assert.Equal(nameof(IdentityErrorDescriber.ConcurrencyFailure), Assert.Single(result.Errors).Code);
        Assert.Equal(0, UserParts.Count(app, userId, part));
    }

    [Fact(Skip = SkipReason.StoresNotImplemented)]
    public async Task Unsaved_role_and_token_are_found_through_their_object_and_not_through_another_copy()
    {
        var validator = new ControlledValidator();
        await using var app = await IdentityApp.StartAsync(validator: validator);
        await app.AddRoleAsync(UserParts.Role);
        var userId = await app.AddUserAsync("ada");
        await using var scope = app.NewScope();
        var first = (await scope.Users.FindByIdAsync(userId))!;
        var second = (await scope.Users.FindByIdAsync(userId))!;

        await validator.RefuseAsync(() => UserParts.AddAsync(scope.Users, first, UserPartEnum.Role));
        await validator.RefuseAsync(() => UserParts.AddAsync(scope.Users, first, UserPartEnum.Token));

        Assert.True(await scope.Users.IsInRoleAsync(first, UserParts.Role));
        Assert.Equal("secret", await scope.Users.GetAuthenticationTokenAsync(first, "github", "access_token"));
        Assert.False(await scope.Users.IsInRoleAsync(second, UserParts.Role));
        Assert.Null(await scope.Users.GetAuthenticationTokenAsync(second, "github", "access_token"));

        // A list is read from the database alone.
        Assert.Empty(await scope.Users.GetRolesAsync(first));
    }
}
