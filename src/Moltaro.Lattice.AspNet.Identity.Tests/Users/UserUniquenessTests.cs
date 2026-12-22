namespace Moltaro.Lattice.AspNet.Identity.Tests.Users;

// What the database keeps unique for users, and the Identity error a refusal becomes. UserManager
// looks for a duplicate before the save. These tests get past that look, as a race does.
public sealed class UserUniquenessTests
{
    [Theory]
    [InlineData(StoresOnEnum.Master)]
    [InlineData(StoresOnEnum.Child)]
    public async Task One_external_login_added_to_many_users_at_once_is_given_to_one(StoresOnEnum storesOn)
    {
        const int callers = 16;
        var validator = new ControlledValidator();
        await using var app = await IdentityApp.StartAsync(validator: validator, storesOn: storesOn);
        var userIds = new List<string>();
        for (var number = 0; number < callers; number++)
        {
            userIds.Add(await app.AddUserAsync($"user{number}"));
        }

        // Every caller has found the login free before any of them saves.
        validator.GatherBeforeSaving(callers);
        var results = await Task.WhenAll(userIds.Select(userId => Task.Run(async () =>
        {
            await using var scope = app.NewScope();
            var user = (await scope.Users.FindByIdAsync(userId))!;
            return await UserParts.AddAsync(scope.Users, user, UserPartEnum.Login);
        })));

        var winner = Assert.Single(Enumerable.Range(0, callers), number => results[number].Succeeded);
        Assert.All(
            results.Where(result => !result.Succeeded),
            result => Assert.Equal(nameof(IdentityErrorDescriber.LoginAlreadyAssociated), Assert.Single(result.Errors).Code));
        Assert.All(
            Enumerable.Range(0, callers),
            number => Assert.Equal(number == winner ? 1 : 0, UserParts.Count(app, userIds[number], UserPartEnum.Login)));
    }

    [Fact]
    public async Task Role_the_user_has_is_named_when_it_is_added_again_through_the_store()
    {
        await using var app = await IdentityApp.StartAsync();
        await app.AddRoleAsync("Administrator");
        await app.AddRoleAsync(UserParts.Role);
        var userId = await app.AddUserAsync("ada");
        await UserParts.StoreAsync(app, userId, UserPartEnum.Role);

        await using var scope = app.NewScope();
        var user = (await scope.Users.FindByIdAsync(userId))!;
        var store = (IUserRoleStore<AppUser>)scope.UserStore;
        await store.AddToRoleAsync(user, "ADMINISTRATOR", CancellationToken.None);
        await store.AddToRoleAsync(user, "AUDITOR", CancellationToken.None);
        var result = await store.UpdateAsync(user, CancellationToken.None);

        var expected = new IdentityErrorDescriber().UserAlreadyInRole("Auditor");
        var error = Assert.Single(result.Errors);
        Assert.Equal(expected.Code, error.Code);
        Assert.Equal(expected.Description, error.Description);

        // The other role went with the refused save, and a later one does not write it.
        Assert.Equal(1, UserParts.Count(app, userId, UserPartEnum.Role));
        Assert.True((await store.UpdateAsync(user, CancellationToken.None)).Succeeded);
        Assert.Equal(1, UserParts.Count(app, userId, UserPartEnum.Role));
    }

    [Theory]
    [InlineData(StoresOnEnum.Master)]
    [InlineData(StoresOnEnum.Child)]
    public async Task User_renamed_through_the_store_to_a_taken_name_is_a_duplicate_user_name(StoresOnEnum storesOn)
    {
        await using var app = await IdentityApp.StartAsync(storesOn: storesOn);
        await app.AddUserAsync("ada");
        var graceId = await app.AddUserAsync("grace");
        await using var scope = app.NewScope();
        var grace = (await scope.Users.FindByIdAsync(graceId))!;

        await scope.UserStore.SetUserNameAsync(grace, "ada", CancellationToken.None);
        await scope.UserStore.SetNormalizedUserNameAsync(grace, "ADA", CancellationToken.None);
        var result = await scope.UserStore.UpdateAsync(grace, CancellationToken.None);

        Assert.Equal(nameof(IdentityErrorDescriber.DuplicateUserName), Assert.Single(result.Errors).Code);
        Assert.Equal("grace", app.Database.Set<AppUser>().Get(graceId)!.UserName);
    }
}
