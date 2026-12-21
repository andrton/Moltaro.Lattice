using System.Security.Claims;

namespace Moltaro.Lattice.AspNet.Identity.Tests.Users;

// UserManager tells the store of a change and then saves the user. When it reports a failure in
// between, the change waits for the next save of the same object, as with the relational stores.
public sealed class UnsavedChangeTests
{
    private const string Held = UserParts.Role;
    private const string NotHeld = "Administrator";

    public static MatrixTheoryData<UserPartEnum, bool> Changes => UserParts.AddedAndRemoved;

    [Theory(Skip = SkipReason.StoresNotImplemented)]
    [MemberData(nameof(Changes))]
    public async Task Change_a_validator_refused_is_stored_once_by_the_next_save_of_the_user(UserPartEnum part, bool removed)
    {
        var validator = new ControlledValidator();
        await using var app = await IdentityApp.StartAsync(validator: validator);
        await app.AddRoleAsync(UserParts.Role);
        var userId = await app.AddUserAsync("ada");
        if (removed)
        {
            await UserParts.StoreAsync(app, userId, part);
        }

        await using var scope = app.NewScope();
        var user = (await scope.Users.FindByIdAsync(userId))!;
        await validator.RefuseAsync(() => removed
            ? UserParts.RemoveAsync(scope.Users, user, part)
            : UserParts.AddAsync(scope.Users, user, part));
        Assert.Equal(removed ? 1 : 0, UserParts.Count(app, userId, part));

        Assert.True((await scope.Users.UpdateAsync(user)).Succeeded);
        Assert.Equal(removed ? 0 : 1, UserParts.Count(app, userId, part));

        // The save after that has nothing left to write but the user.
        Assert.True((await scope.Users.UpdateAsync(user)).Succeeded);
        Assert.Equal(removed ? 0 : 1, UserParts.Count(app, userId, part));
    }

    [Fact(Skip = SkipReason.StoresNotImplemented)]
    public async Task Role_added_before_a_role_the_user_has_is_stored_by_the_next_save_of_the_user()
    {
        await using var app = await IdentityApp.StartAsync();
        var userId = await AddUserAsync(app);
        await using var scope = app.NewScope();
        var user = (await scope.Users.FindByIdAsync(userId))!;

        var result = await scope.Users.AddToRolesAsync(user, [NotHeld, Held]);

        Assert.Equal(nameof(IdentityErrorDescriber.UserAlreadyInRole), Assert.Single(result.Errors).Code);
        Assert.Equal([Held], await StoredRolesAsync(app, userId));

        Assert.True((await scope.Users.UpdateAsync(user)).Succeeded);
        Assert.Equal([NotHeld, Held], await StoredRolesAsync(app, userId));
    }

    // A role has two ways to stay unsaved, and a test of its own below.
    [Theory(Skip = SkipReason.StoresNotImplemented)]
    [InlineData(UserPartEnum.Claim)]
    [InlineData(UserPartEnum.Login)]
    [InlineData(UserPartEnum.Token)]
    public async Task Change_added_without_a_save_and_then_removed_is_not_stored(UserPartEnum part)
    {
        var validator = new ControlledValidator();
        await using var app = await IdentityApp.StartAsync(validator: validator);
        var userId = await app.AddUserAsync("ada");
        await using var scope = app.NewScope();
        var user = (await scope.Users.FindByIdAsync(userId))!;
        await validator.RefuseAsync(() => UserParts.AddAsync(scope.Users, user, part));

        Assert.True((await UserParts.RemoveAsync(scope.Users, user, part)).Succeeded);
        Assert.Equal(0, UserParts.Count(app, userId, part));

        Assert.True((await scope.Users.UpdateAsync(user)).Succeeded);
        Assert.Equal(0, UserParts.Count(app, userId, part));
    }

    [Fact(Skip = SkipReason.StoresNotImplemented)]
    public async Task Claim_added_without_a_save_and_then_replaced_is_stored_with_its_new_value_only()
    {
        var validator = new ControlledValidator();
        await using var app = await IdentityApp.StartAsync(validator: validator);
        var userId = await app.AddUserAsync("ada");
        await using var scope = app.NewScope();
        var user = (await scope.Users.FindByIdAsync(userId))!;
        await validator.RefuseAsync(() => scope.Users.AddClaimAsync(user, UserParts.Claim));

        Assert.True((await scope.Users.ReplaceClaimAsync(user, UserParts.Claim, new Claim("level", "4"))).Succeeded);

        Assert.Equal(["level=4"], await UserParts.StoredClaimsAsync(app, userId));
    }

    [Fact(Skip = SkipReason.StoresNotImplemented)]
    public async Task Claim_removed_without_a_save_and_then_replaced_leaves_neither_value()
    {
        var validator = new ControlledValidator();
        await using var app = await IdentityApp.StartAsync(validator: validator);
        var userId = await app.AddUserAsync("ada");
        await UserParts.StoreAsync(app, userId, UserPartEnum.Claim);
        await using var scope = app.NewScope();
        var user = (await scope.Users.FindByIdAsync(userId))!;
        await validator.RefuseAsync(() => scope.Users.RemoveClaimAsync(user, UserParts.Claim));

        Assert.True((await scope.Users.ReplaceClaimAsync(user, UserParts.Claim, new Claim("level", "4"))).Succeeded);

        Assert.Empty(await UserParts.StoredClaimsAsync(app, userId));
    }

    [Theory(Skip = SkipReason.StoresNotImplemented)]
    [InlineData(UnsavedChangeEnum.RefusedByAValidator)]
    [InlineData(UnsavedChangeEnum.StoppedAtAnotherRole)]
    public async Task Role_added_without_a_save_and_then_removed_is_not_stored(UnsavedChangeEnum unsaved)
    {
        var validator = new ControlledValidator();
        await using var app = await IdentityApp.StartAsync(validator: validator);
        var userId = await AddUserAsync(app);
        await using var scope = app.NewScope();
        var user = (await scope.Users.FindByIdAsync(userId))!;

        if (unsaved == UnsavedChangeEnum.RefusedByAValidator)
        {
            await validator.RefuseAsync(() => scope.Users.AddToRoleAsync(user, NotHeld));
        }
        else
        {
            Assert.False((await scope.Users.AddToRolesAsync(user, [NotHeld, Held])).Succeeded);
        }

        Assert.True((await scope.Users.RemoveFromRoleAsync(user, NotHeld)).Succeeded);
        Assert.Equal([Held], await StoredRolesAsync(app, userId));

        Assert.True((await scope.Users.UpdateAsync(user)).Succeeded);
        Assert.Equal([Held], await StoredRolesAsync(app, userId));
    }

    [Theory(Skip = SkipReason.StoresNotImplemented)]
    [InlineData(UnsavedChangeEnum.RefusedByAValidator)]
    [InlineData(UnsavedChangeEnum.StoppedAtAnotherRole)]
    public async Task Role_removed_without_a_save_and_then_added_again_is_saved_without_an_error(UnsavedChangeEnum unsaved)
    {
        var validator = new ControlledValidator();
        await using var app = await IdentityApp.StartAsync(validator: validator);
        var userId = await AddUserAsync(app);
        await using var scope = app.NewScope();
        var user = (await scope.Users.FindByIdAsync(userId))!;

        if (unsaved == UnsavedChangeEnum.RefusedByAValidator)
        {
            await validator.RefuseAsync(() => scope.Users.RemoveFromRoleAsync(user, Held));
        }
        else
        {
            Assert.False((await scope.Users.RemoveFromRolesAsync(user, [Held, NotHeld])).Succeeded);
        }

        Assert.True((await scope.Users.AddToRoleAsync(user, Held)).Succeeded);
        Assert.Equal([Held], await StoredRolesAsync(app, userId));

        Assert.True((await scope.Users.UpdateAsync(user)).Succeeded);
        Assert.Equal([Held], await StoredRolesAsync(app, userId));
    }

    // Two roles, and a user that has one of them.
    private static async Task<string> AddUserAsync(IdentityApp app)
    {
        await app.AddRoleAsync(Held);
        await app.AddRoleAsync(NotHeld);
        var userId = await app.AddUserAsync("ada");
        await UserParts.StoreAsync(app, userId, UserPartEnum.Role);
        return userId;
    }

    // The names in alphabetical order, as another unit of work reads them.
    private static async Task<IEnumerable<string>> StoredRolesAsync(IdentityApp app, string userId)
    {
        await using var scope = app.NewScope();
        var user = (await scope.Users.FindByIdAsync(userId))!;
        return (await scope.Users.GetRolesAsync(user)).Order();
    }
}
