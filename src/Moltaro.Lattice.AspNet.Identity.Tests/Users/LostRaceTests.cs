using System.Security.Claims;

namespace Moltaro.Lattice.AspNet.Identity.Tests.Users;

// Another unit of work saves the user between the read and the save of this one. Nothing of the
// change that lost is stored, then or later.
public sealed class LostRaceTests
{
    // Every change on the master. On a child the store is the same; what only a child can break is that the
    // refusal and the index of the refused operation come back from the master, and one case whose batch
    // has a second member shows that.
    public static TheoryData<UserPartEnum, bool, StoresOnEnum> Changes
    {
        get
        {
            var changes = new TheoryData<UserPartEnum, bool, StoresOnEnum>();
            foreach (var part in Enum.GetValues<UserPartEnum>())
            {
                changes.Add(part, false, StoresOnEnum.Master);
                changes.Add(part, true, StoresOnEnum.Master);
            }

            changes.Add(UserPartEnum.Login, false, StoresOnEnum.Child);
            return changes;
        }
    }

    [Theory]
    [MemberData(nameof(Changes))]
    public async Task Change_of_an_outdated_user_is_refused_and_never_stored(UserPartEnum part, bool removed, StoresOnEnum storesOn)
    {
        await using var app = await IdentityApp.StartAsync(storesOn: storesOn);
        await app.AddRoleAsync(UserParts.Role);
        var userId = await app.AddUserAsync("ada");
        if (removed)
        {
            await UserParts.StoreAsync(app, userId, part);
        }

        var before = UserParts.Count(app, userId, part);
        Assert.Equal(removed ? 1 : 0, before);

        await using var scope = app.NewScope();
        var user = (await scope.Users.FindByIdAsync(userId))!;
        await app.ChangeUserAsync(userId);

        var result = removed
            ? await UserParts.RemoveAsync(scope.Users, user, part)
            : await UserParts.AddAsync(scope.Users, user, part);

        Assert.Equal(nameof(IdentityErrorDescriber.ConcurrencyFailure), Assert.Single(result.Errors).Code);
        Assert.Equal(before, UserParts.Count(app, userId, part));

        // The object is still outdated. An application that insists takes over the current version,
        // and even that save writes the user alone.
        Assert.False((await scope.Users.UpdateAsync(user)).Succeeded);
        user.ConcurrencyStamp = app.StoredStamp(userId);
        Assert.True((await scope.Users.UpdateAsync(user)).Succeeded);
        Assert.Equal(before, UserParts.Count(app, userId, part));
    }

    [Theory]
    [InlineData("added")]
    [InlineData("renamed")]
    [InlineData("removed")]
    public async Task Passkey_change_of_an_outdated_user_is_refused_and_never_stored(string change)
    {
        await using var app = await IdentityApp.StartAsync();
        var userId = await app.AddUserAsync("ada");
        var passkey = Passkeys.New(Passkeys.CredentialId(16));
        if (change != "added")
        {
            await Passkeys.StoreAsync(app, userId, passkey);
        }

        await using var scope = app.NewScope();
        var user = (await scope.Users.FindByIdAsync(userId))!;
        await app.ChangeUserAsync(userId);

        var result = change switch
        {
            "added" => await scope.Users.AddOrUpdatePasskeyAsync(user, passkey),
            "renamed" => await scope.Users.AddOrUpdatePasskeyAsync(user, Passkeys.New(passkey.CredentialId, name: "Renamed")),
            _ => await scope.Users.RemovePasskeyAsync(user, passkey.CredentialId),
        };

        Assert.Equal(nameof(IdentityErrorDescriber.ConcurrencyFailure), Assert.Single(result.Errors).Code);
        await AssertUnchangedAsync();

        // A later save of the same object writes the user alone.
        Assert.False((await scope.Users.UpdateAsync(user)).Succeeded);
        user.ConcurrencyStamp = app.StoredStamp(userId);
        Assert.True((await scope.Users.UpdateAsync(user)).Succeeded);
        await AssertUnchangedAsync();

        async Task AssertUnchangedAsync()
        {
            if (change == "added")
            {
                Assert.Equal(0, Passkeys.Count(app, userId));
            }
            else
            {
                Passkeys.AssertEqual(passkey, await Passkeys.StoredAsync(app, userId, passkey.CredentialId));
            }
        }
    }

    [Fact]
    public async Task Claim_replaced_for_an_outdated_user_keeps_its_stored_value()
    {
        await using var app = await IdentityApp.StartAsync();
        var userId = await app.AddUserAsync("ada");
        await UserParts.StoreAsync(app, userId, UserPartEnum.Claim);
        await using var scope = app.NewScope();
        var user = (await scope.Users.FindByIdAsync(userId))!;
        await app.ChangeUserAsync(userId);

        var result = await scope.Users.ReplaceClaimAsync(user, UserParts.Claim, new Claim("level", "4"));

        Assert.Equal(nameof(IdentityErrorDescriber.ConcurrencyFailure), Assert.Single(result.Errors).Code);
        Assert.Equal(["level=3"], await UserParts.StoredClaimsAsync(app, userId));

        user.ConcurrencyStamp = app.StoredStamp(userId);
        Assert.True((await scope.Users.UpdateAsync(user)).Succeeded);
        Assert.Equal(["level=3"], await UserParts.StoredClaimsAsync(app, userId));
    }

    [Fact]
    public async Task First_value_of_a_token_set_by_another_unit_of_work_stays()
    {
        var validator = new ControlledValidator();
        await using var app = await IdentityApp.StartAsync(validator: validator);
        var userId = await app.AddUserAsync("ada");

        // The store is told of this token while the user has none.
        await using var scope = app.NewScope();
        var user = (await scope.Users.FindByIdAsync(userId))!;
        await validator.RefuseAsync(() => scope.Users.SetAuthenticationTokenAsync(user, "github", "access_token", "late"));

        await using var other = app.NewScope();
        var otherCopy = (await other.Users.FindByIdAsync(userId))!;
        Assert.True((await other.Users.SetAuthenticationTokenAsync(otherCopy, "github", "access_token", "first")).Succeeded);

        var result = await scope.Users.UpdateAsync(user);

        Assert.Equal(nameof(IdentityErrorDescriber.ConcurrencyFailure), Assert.Single(result.Errors).Code);
        Assert.Equal("first", await StoredTokenAsync());

        user.ConcurrencyStamp = app.StoredStamp(userId);
        Assert.True((await scope.Users.UpdateAsync(user)).Succeeded);
        Assert.Equal("first", await StoredTokenAsync());

        async Task<string?> StoredTokenAsync()
        {
            await using var check = app.NewScope();
            var stored = (await check.Users.FindByIdAsync(userId))!;
            return await check.Users.GetAuthenticationTokenAsync(stored, "github", "access_token");
        }
    }

    // The role or the login exists when this unit of work saves. What it lost is the user, and that is reported.
    [Theory]
    [InlineData(UserPartEnum.Role)]
    [InlineData(UserPartEnum.Login)]
    public async Task Same_change_made_by_another_unit_of_work_is_a_concurrency_failure(UserPartEnum part)
    {
        var validator = new ControlledValidator();
        await using var app = await IdentityApp.StartAsync(validator: validator);
        await app.AddRoleAsync(UserParts.Role);
        var userId = await app.AddUserAsync("ada");

        await using var scope = app.NewScope();
        var user = (await scope.Users.FindByIdAsync(userId))!;
        await validator.RefuseAsync(() => UserParts.AddAsync(scope.Users, user, part));
        await UserParts.StoreAsync(app, userId, part);

        var result = await scope.Users.UpdateAsync(user);

        Assert.Equal(nameof(IdentityErrorDescriber.ConcurrencyFailure), Assert.Single(result.Errors).Code);
        Assert.Equal(1, UserParts.Count(app, userId, part));
    }
}
