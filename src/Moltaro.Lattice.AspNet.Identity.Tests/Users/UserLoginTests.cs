namespace Moltaro.Lattice.AspNet.Identity.Tests.Users;

// An external login is found by its provider and key alone, and still belongs to one user.
public sealed class UserLoginTests
{
    [Fact(Skip = SkipReason.StoresNotImplemented)]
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
}
