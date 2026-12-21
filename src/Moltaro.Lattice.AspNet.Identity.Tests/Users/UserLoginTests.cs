namespace Moltaro.Lattice.AspNet.Identity.Tests.Users;

// An external login is found by its provider and key alone, and still belongs to one user.
public sealed class UserLoginTests
{
    [Fact]
    public async Task Login_of_another_user_is_not_removed()
    {
        await using var app = await IdentityApp.StartAsync();
        var adaId = await app.AddUserAsync("ada");
        var graceId = await app.AddUserAsync("grace");
        await UserParts.StoreAsync(app, adaId, UserPartEnum.Login);
        await using var scope = app.NewScope();
        var grace = (await scope.Users.FindByIdAsync(graceId))!;

        await UserParts.RemoveAsync(scope.Users, grace, UserPartEnum.Login);

        Assert.Equal(1, UserParts.Count(app, adaId, UserPartEnum.Login));
    }

    // UserManager looks for the login before it adds it. The store is called directly here.
    [Theory]
    [InlineData("ada", 0)]
    [InlineData("grace", 1)]
    public async Task Stored_login_added_again_and_then_removed_is_removed_for_its_own_user_only(string userName, int left)
    {
        await using var app = await IdentityApp.StartAsync();
        var adaId = await app.AddUserAsync("ada");
        await app.AddUserAsync("grace");
        await UserParts.StoreAsync(app, adaId, UserPartEnum.Login);
        await using var scope = app.NewScope();
        var user = (await scope.Users.FindByNameAsync(userName))!;
        var logins = (IUserLoginStore<AppUser>)scope.UserStore;

        await logins.AddLoginAsync(user, new UserLoginInfo("github", "42", "GitHub"), CancellationToken.None);
        await logins.RemoveLoginAsync(user, "github", "42", CancellationToken.None);

        Assert.True((await logins.UpdateAsync(user, CancellationToken.None)).Succeeded);
        Assert.Equal(left, UserParts.Count(app, adaId, UserPartEnum.Login));
    }
}
