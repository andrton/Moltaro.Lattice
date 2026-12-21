using System.Security.Claims;
using System.Text.Json.Nodes;
using Moltaro.Lattice.Access;

namespace Moltaro.Lattice.AspNet.Identity.Tests.Users;

// An application may add fields to a role, claim, login or token of a user, one of them as its
// version. The stores do not know them: they work as before and leave them as they are.
public sealed class AddedFieldTests
{
    private static readonly string[] EntityNames = [.. Enum.GetValues<UserPartEnum>().Select(part => $"IdentityUser{part}")];

    private static readonly LatticeSchema WithNoteAndVersion = AppSchema.CompileWith(tables =>
    {
        foreach (var entityName in EntityNames)
        {
            var table = tables.Table(entityName);
            table["Fields"]!.AsArray().Add(new JsonObject { ["Id"] = 10, ["Name"] = "Note", ["Type"] = "String", ["Nullable"] = true });
            table["Fields"]!.AsArray().Add(new JsonObject { ["Id"] = 11, ["Name"] = "Stamp", ["Type"] = "String", ["Nullable"] = true });
            table["Version"] = "Stamp";
        }
    });

    [Fact]
    public async Task Fields_of_the_application_survive_a_change_of_what_a_user_owns()
    {
        await using var app = await IdentityApp.StartAsync(schema: WithNoteAndVersion);
        await app.AddRoleAsync(UserParts.Role);
        var userId = await app.AddUserAsync("ada");
        foreach (var part in Enum.GetValues<UserPartEnum>())
        {
            await UserParts.StoreAsync(app, userId, part);
        }

        foreach (var entityName in EntityNames)
        {
            var record = Stored(app, entityName, userId);
            record["Note"] = "of the application";
            await app.Database.Set(entityName).ReplaceAsync(record);
        }

        await using var scope = app.NewScope();
        var user = (await scope.Users.FindByIdAsync(userId))!;
        var roles = (IUserRoleStore<AppUser>)scope.UserStore;
        var logins = (IUserLoginStore<AppUser>)scope.UserStore;

        // A claim and a token get a new value. A role and a login are removed and added again before the save.
        await roles.RemoveFromRoleAsync(user, "AUDITOR", CancellationToken.None);
        await roles.AddToRoleAsync(user, "AUDITOR", CancellationToken.None);
        await logins.RemoveLoginAsync(user, "github", "42", CancellationToken.None);
        await logins.AddLoginAsync(user, new UserLoginInfo("github", "42", "New name"), CancellationToken.None);
        Assert.True((await scope.Users.ReplaceClaimAsync(user, UserParts.Claim, new Claim("level", "4"))).Succeeded);
        Assert.True((await scope.Users.SetAuthenticationTokenAsync(user, "github", "access_token", "changed")).Succeeded);

        Assert.Equal("4", Stored(app, "IdentityUserClaim", userId)["ClaimValue"]);
        Assert.Equal("New name", Stored(app, "IdentityUserLogin", userId)["ProviderDisplayName"]);
        Assert.Equal("changed", Stored(app, "IdentityUserToken", userId)["Value"]);
        Assert.All(EntityNames, entityName => Assert.Equal("of the application", Stored(app, entityName, userId)["Note"]));

        Assert.True((await scope.Users.DeleteAsync(user)).Succeeded);
        Assert.All(EntityNames, entityName => Assert.Equal(0, app.Count(entityName, "ByUser", userId)));
    }

    private static LatticeRecord Stored(IdentityApp app, string entityName, string userId) =>
        app.Database.Set(entityName).Index("ByUser").Find(IndexKey.Equal(userId)).Single();
}
