using System.Runtime.CompilerServices;

namespace Moltaro.Lattice.AspNet.Identity.Tests.Users;

// Two user objects in one unit of work. A change belongs to the object it was made with.
public sealed class TwoObjectsTests
{
    [Theory]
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

    [Theory]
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

    [Fact]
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

    [Fact]
    public async Task Object_with_an_unsaved_change_is_not_kept_alive_by_the_store()
    {
        await using var app = await IdentityApp.StartAsync();
        await app.AddRoleAsync(UserParts.Role);
        var userId = await app.AddUserAsync("ada");
        await using var scope = app.NewScope();
        var store = scope.UserStore;

        var user = ChangeAndForget((IUserRoleStore<AppUser>)store, userId);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        Assert.False(user.TryGetTarget(out _));
        GC.KeepAlive(store);
    }

    // A method of its own, so that no local of the test holds the user.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference<AppUser> ChangeAndForget(IUserRoleStore<AppUser> store, string userId)
    {
        var user = store.FindByIdAsync(userId, CancellationToken.None).GetAwaiter().GetResult()!;
        store.AddToRoleAsync(user, "AUDITOR", CancellationToken.None).GetAwaiter().GetResult();
        return new WeakReference<AppUser>(user);
    }
}
