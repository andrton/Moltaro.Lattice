using System.Security.Claims;

namespace Moltaro.Lattice.AspNet.Identity.Tests.Users;

// A user is deleted with everything it owns, or not at all.
public sealed class UserDeletionTests
{
    private static readonly UserPartEnum[] EveryPart = Enum.GetValues<UserPartEnum>();

    [Fact]
    public async Task Deleting_a_user_leaves_nothing_that_it_owned()
    {
        await using var app = await IdentityApp.StartAsync();
        await app.AddRoleAsync(UserParts.Role);
        var adaId = await app.AddUserAsync("ada");
        var graceId = await app.AddUserAsync("grace");
        await UserParts.StoreAsync(app, adaId, UserPartEnum.Role);
        await UserParts.StoreAsync(app, adaId, UserPartEnum.Login);
        await UserParts.StoreAsync(app, adaId, UserPartEnum.Token);
        await UserParts.StoreAsync(app, graceId, UserPartEnum.Role);
        await UserParts.StoreAsync(app, graceId, UserPartEnum.Token);

        await using var scope = app.NewScope();
        var ada = (await scope.Users.FindByIdAsync(adaId))!;
        var claims = Enumerable.Range(0, 1_000).Select(number => new Claim("level", $"{number}"));
        Assert.True((await scope.Users.AddClaimsAsync(ada, claims)).Succeeded);
        Assert.Equal([1, 1_000, 1, 1], EveryPart.Select(part => UserParts.Count(app, adaId, part)));

        Assert.True((await scope.Users.DeleteAsync(ada)).Succeeded);

        Assert.Null(app.Database.Set<AppUser>().Get(adaId));
        Assert.Equal([0, 0, 0, 0], EveryPart.Select(part => UserParts.Count(app, adaId, part)));

        // What belongs to somebody else stays.
        Assert.NotNull(app.Database.Set<AppUser>().Get(graceId));
        Assert.Equal([1, 0, 0, 1], EveryPart.Select(part => UserParts.Count(app, graceId, part)));
    }

    [Fact]
    public async Task Deleting_a_user_removes_its_passkeys_and_leaves_those_of_others()
    {
        await using var app = await IdentityApp.StartAsync();
        var adaId = await app.AddUserAsync("ada");
        var graceId = await app.AddUserAsync("grace");
        byte[][] adas = [Passkeys.CredentialId(16, seed: 1), Passkeys.CredentialId(16, seed: 2)];
        var graces = Passkeys.CredentialId(16, seed: 3);
        await Passkeys.StoreAsync(app, adaId, Passkeys.New(adas[0]));
        await Passkeys.StoreAsync(app, adaId, Passkeys.New(adas[1]));
        await Passkeys.StoreAsync(app, graceId, Passkeys.New(graces));
        await using var scope = app.NewScope();
        var ada = (await scope.Users.FindByIdAsync(adaId))!;

        Assert.True((await scope.Users.DeleteAsync(ada)).Succeeded);

        Assert.Equal(0, Passkeys.Count(app, adaId));
        Assert.Null(await scope.Users.FindByPasskeyIdAsync(adas[0]));
        Assert.Null(await scope.Users.FindByPasskeyIdAsync(adas[1]));
        Assert.Equal(1, Passkeys.Count(app, graceId));
        Assert.Equal(graceId, (await scope.Users.FindByPasskeyIdAsync(graces))?.Id);
    }

    [Fact]
    public async Task User_that_owns_nothing_is_deleted()
    {
        await using var app = await IdentityApp.StartAsync();
        var userId = await app.AddUserAsync("ada");
        await using var scope = app.NewScope();
        var user = (await scope.Users.FindByIdAsync(userId))!;

        Assert.True((await scope.Users.DeleteAsync(user)).Succeeded);

        Assert.Null(app.Database.Set<AppUser>().Get(userId));
        Assert.Equal([0, 0, 0, 0], EveryPart.Select(part => UserParts.Count(app, userId, part)));
    }

    [Fact]
    public async Task Deleting_a_user_does_not_store_a_change_that_was_not_saved()
    {
        var validator = new ControlledValidator();
        await using var app = await IdentityApp.StartAsync(validator: validator);
        await app.AddRoleAsync(UserParts.Role);
        var userId = await app.AddUserAsync("ada");
        await using var scope = app.NewScope();
        var user = (await scope.Users.FindByIdAsync(userId))!;
        foreach (var part in EveryPart)
        {
            await validator.RefuseAsync(() => UserParts.AddAsync(scope.Users, user, part));
        }

        Assert.True((await scope.Users.DeleteAsync(user)).Succeeded);

        Assert.Equal([0, 0, 0, 0], EveryPart.Select(part => UserParts.Count(app, userId, part)));
    }

    [Fact]
    public async Task Delete_that_a_read_limit_stops_deletes_nothing()
    {
        await using var app = await IdentityApp.StartAsync(readMemoryLimit: 1_024);
        var userId = await app.AddUserAsync("ada");
        await using var scope = app.NewScope();
        var user = (await scope.Users.FindByIdAsync(userId))!;
        var claims = Enumerable.Range(0, 1_000).Select(number => new Claim("level", $"{number}"));
        Assert.True((await scope.Users.AddClaimsAsync(user, claims)).Succeeded);
        var before = app.Database.Position;

        var exception = await Assert.ThrowsAsync<LatticeException>(() => scope.Users.DeleteAsync(user));

        Assert.Equal(LatticeErrorEnum.ReadLimitExceeded, exception.Error);
        Assert.Equal(before, app.Database.Position);
    }

    [Theory]
    [InlineData(StoresOnEnum.Master)]
    [InlineData(StoresOnEnum.Child)]
    public async Task Deleting_an_outdated_copy_is_a_concurrency_failure_and_deletes_nothing(StoresOnEnum storesOn)
    {
        await using var app = await IdentityApp.StartAsync(storesOn: storesOn);
        await app.AddRoleAsync(UserParts.Role);
        var userId = await app.AddUserAsync("ada");
        foreach (var part in EveryPart)
        {
            await UserParts.StoreAsync(app, userId, part);
        }

        await using var scope = app.NewScope();
        var user = (await scope.Users.FindByIdAsync(userId))!;
        await app.ChangeUserAsync(userId);

        var result = await scope.Users.DeleteAsync(user);

        Assert.Equal(nameof(IdentityErrorDescriber.ConcurrencyFailure), Assert.Single(result.Errors).Code);
        Assert.NotNull(app.Database.Set<AppUser>().Get(userId));
        Assert.Equal([1, 1, 1, 1], EveryPart.Select(part => UserParts.Count(app, userId, part)));
    }

    // Another unit of work deletes the user between the read and the save of this one.
    [Theory]
    [InlineData(StoresOnEnum.Master)]
    [InlineData(StoresOnEnum.Child)]
    public async Task Change_of_a_user_deleted_meanwhile_is_a_concurrency_failure_and_stores_nothing(StoresOnEnum storesOn)
    {
        await using var app = await IdentityApp.StartAsync(storesOn: storesOn);
        await app.AddRoleAsync(UserParts.Role);
        var userId = await app.AddUserAsync("ada");
        await using var scope = app.NewScope();
        var user = (await scope.Users.FindByIdAsync(userId))!;
        await app.OnMasterAsync(async other =>
        {
            var otherCopy = (await other.Users.FindByIdAsync(userId))!;
            Assert.True((await other.Users.DeleteAsync(otherCopy)).Succeeded);
        });

        var result = await UserParts.AddAsync(scope.Users, user, UserPartEnum.Role);

        Assert.Equal(nameof(IdentityErrorDescriber.ConcurrencyFailure), Assert.Single(result.Errors).Code);
        Assert.Null(app.Database.Set<AppUser>().Get(userId));
        Assert.Equal(0, UserParts.Count(app, userId, UserPartEnum.Role));
    }
}
