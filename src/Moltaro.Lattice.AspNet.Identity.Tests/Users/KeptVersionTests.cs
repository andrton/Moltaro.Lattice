using System.Security.Claims;

namespace Moltaro.Lattice.AspNet.Identity.Tests.Users;

// An unsaved change was made at one version of the user. When the object carries another one at the
// save, what the change was based on may be gone: a login may belong to somebody else by then.
public sealed class KeptVersionTests
{
    private static readonly UserLoginInfo Login = new("github", "42", "GitHub");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Login_given_up_through_another_store_stays_with_its_new_user(bool addedAgain)
    {
        await using var app = await IdentityApp.StartAsync();
        var adaId = await app.AddUserAsync("ada");
        var graceId = await app.AddUserAsync("grace");
        await UserParts.StoreAsync(app, adaId, UserPartEnum.Login);
        await using var first = app.NewScope();
        await using var second = app.NewScope();
        var ada = (await first.Users.FindByIdAsync(adaId))!;
        await KeepRemovedLoginAsync(first, ada, addedAgain);

        // The same object is saved through another store and holds the current version then.
        Assert.True((await UserParts.RemoveAsync(second.Users, ada, UserPartEnum.Login)).Succeeded);
        await UserParts.StoreAsync(app, graceId, UserPartEnum.Login);

        await ExpectRefusedOnceAsync(first, ada);
        Assert.Equal(0, UserParts.Count(app, adaId, UserPartEnum.Login));
        Assert.Equal(1, UserParts.Count(app, graceId, UserPartEnum.Login));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Login_given_up_by_another_copy_stays_with_its_new_user_when_the_version_is_copied(bool addedAgain)
    {
        await using var app = await IdentityApp.StartAsync();
        var adaId = await app.AddUserAsync("ada");
        var graceId = await app.AddUserAsync("grace");
        await UserParts.StoreAsync(app, adaId, UserPartEnum.Login);
        await using var scope = app.NewScope();
        var ada = (await scope.Users.FindByIdAsync(adaId))!;
        await KeepRemovedLoginAsync(scope, ada, addedAgain);

        await using var other = app.NewScope();
        var otherCopy = (await other.Users.FindByIdAsync(adaId))!;
        Assert.True((await UserParts.RemoveAsync(other.Users, otherCopy, UserPartEnum.Login)).Succeeded);
        await UserParts.StoreAsync(app, graceId, UserPartEnum.Login);
        ada.ConcurrencyStamp = app.StoredStamp(adaId);

        await ExpectRefusedOnceAsync(scope, ada);
        Assert.Equal(0, UserParts.Count(app, adaId, UserPartEnum.Login));
        Assert.Equal(1, UserParts.Count(app, graceId, UserPartEnum.Login));
    }

    // The insert of a user checks no version. A login that was removed from the user before it was
    // deleted can have another owner when the same object is created again.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Login_of_a_deleted_user_stays_with_its_new_user_when_the_object_is_created_again(bool addedAgain)
    {
        await using var app = await IdentityApp.StartAsync();
        var adaId = await app.AddUserAsync("ada");
        var graceId = await app.AddUserAsync("grace");
        await UserParts.StoreAsync(app, adaId, UserPartEnum.Login);
        await using var first = app.NewScope();
        await using var second = app.NewScope();
        var ada = (await first.Users.FindByIdAsync(adaId))!;
        await KeepRemovedLoginAsync(first, ada, addedAgain);
        Assert.True((await second.Users.DeleteAsync(ada)).Succeeded);
        await UserParts.StoreAsync(app, graceId, UserPartEnum.Login);

        var result = await first.UserStore.CreateAsync(ada, CancellationToken.None);

        Assert.Equal(nameof(IdentityErrorDescriber.ConcurrencyFailure), Assert.Single(result.Errors).Code);
        Assert.Null(app.Database.Set<AppUser>().Get(adaId));

        // The changes are gone with the refusal, and the user can be created without them.
        Assert.True((await first.UserStore.CreateAsync(ada, CancellationToken.None)).Succeeded);
        Assert.Equal(0, UserParts.Count(app, adaId, UserPartEnum.Login));
        Assert.Equal(1, UserParts.Count(app, graceId, UserPartEnum.Login));
    }

    // The same for a passkey that was changed, not removed: the change was based on a passkey of the
    // user, and the credential id can have another owner when the object is created again.
    [Fact(Skip = LatticeSpecificationTests.PasskeysNotImplemented)]
    public async Task Passkey_of_a_deleted_user_stays_with_its_new_user_when_the_object_is_created_again()
    {
        var validator = new ControlledValidator();
        await using var app = await IdentityApp.StartAsync(validator: validator);
        var adaId = await app.AddUserAsync("ada");
        var graceId = await app.AddUserAsync("grace");
        var credentialId = Passkeys.CredentialId(16);
        await Passkeys.StoreAsync(app, adaId, Passkeys.New(credentialId, seed: 1));
        await using var first = app.NewScope();
        await using var second = app.NewScope();
        var ada = (await first.Users.FindByIdAsync(adaId))!;
        await validator.RefuseAsync(() => first.Users.AddOrUpdatePasskeyAsync(ada, Passkeys.New(credentialId, seed: 1, name: "Renamed")));
        Assert.True((await second.Users.DeleteAsync(ada)).Succeeded);
        var graces = Passkeys.New(credentialId, seed: 2, signCount: 3, transports: ["ble"], name: "Grace's");
        await Passkeys.StoreAsync(app, graceId, graces);

        var result = await first.UserStore.CreateAsync(ada, CancellationToken.None);

        Assert.Equal(nameof(IdentityErrorDescriber.ConcurrencyFailure), Assert.Single(result.Errors).Code);
        Assert.Null(app.Database.Set<AppUser>().Get(adaId));

        // The changes are gone with the refusal, and the user can be created without them.
        Assert.True((await first.UserStore.CreateAsync(ada, CancellationToken.None)).Succeeded);
        Assert.Equal(0, Passkeys.Count(app, adaId));
        Passkeys.AssertEqual(graces, await Passkeys.StoredAsync(app, graceId, credentialId));
    }

    [Fact]
    public async Task Change_after_a_lookup_or_a_change_that_was_taken_back_is_made_at_the_version_of_its_own_time()
    {
        await using var app = await IdentityApp.StartAsync();
        await app.AddRoleAsync(UserParts.Role);
        var userId = await app.AddUserAsync("ada");
        await using var first = app.NewScope();
        await using var second = app.NewScope();
        var user = (await first.Users.FindByIdAsync(userId))!;
        var claims = (IUserClaimStore<AppUser>)first.UserStore;
        Assert.False(await first.Users.IsInRoleAsync(user, UserParts.Role));
        await claims.AddClaimsAsync(user, [UserParts.Claim], CancellationToken.None);
        await claims.RemoveClaimsAsync(user, [UserParts.Claim], CancellationToken.None);
        Assert.True((await second.Users.UpdateAsync(user)).Succeeded);

        Assert.True((await first.Users.AddToRoleAsync(user, UserParts.Role)).Succeeded);

        Assert.Equal(1, UserParts.Count(app, userId, UserPartEnum.Role));
        Assert.Equal(0, UserParts.Count(app, userId, UserPartEnum.Claim));
    }

    [Fact]
    public async Task One_object_is_changed_and_saved_again_after_a_save()
    {
        await using var app = await IdentityApp.StartAsync();
        await app.AddRoleAsync(UserParts.Role);
        var userId = await app.AddUserAsync("ada");
        await using var scope = app.NewScope();
        var user = (await scope.Users.FindByIdAsync(userId))!;

        foreach (var part in Enum.GetValues<UserPartEnum>())
        {
            Assert.True((await UserParts.AddAsync(scope.Users, user, part)).Succeeded);
            Assert.Equal(1, UserParts.Count(app, userId, part));
        }
    }

    [Fact]
    public async Task Change_kept_for_a_new_user_is_stored_when_the_user_is_created()
    {
        await using var app = await IdentityApp.StartAsync();
        await using var scope = app.NewScope();
        var user = new AppUser { UserName = "ada", NormalizedUserName = "ADA" };
        await ((IUserClaimStore<AppUser>)scope.UserStore).AddClaimsAsync(user, [UserParts.Claim], CancellationToken.None);
        await ((IUserLoginStore<AppUser>)scope.UserStore).AddLoginAsync(user, Login, CancellationToken.None);

        Assert.True((await scope.UserStore.CreateAsync(user, CancellationToken.None)).Succeeded);

        Assert.Equal(1, UserParts.Count(app, user.Id, UserPartEnum.Claim));
        Assert.Equal(1, UserParts.Count(app, user.Id, UserPartEnum.Login));
    }

    // The store is told of the change and the user is not saved.
    private static async Task KeepRemovedLoginAsync(IdentityScope scope, AppUser user, bool addedAgain)
    {
        var logins = (IUserLoginStore<AppUser>)scope.UserStore;
        await logins.RemoveLoginAsync(user, Login.LoginProvider, Login.ProviderKey, CancellationToken.None);
        if (addedAgain)
        {
            await logins.AddLoginAsync(user, Login, CancellationToken.None);
        }
    }

    // The refusal drops the change, so the next save of the same object writes the user alone.
    private static async Task ExpectRefusedOnceAsync(IdentityScope scope, AppUser user)
    {
        var result = await scope.Users.UpdateAsync(user);

        Assert.Equal(nameof(IdentityErrorDescriber.ConcurrencyFailure), Assert.Single(result.Errors).Code);
        Assert.True((await scope.Users.UpdateAsync(user)).Succeeded);
    }
}
