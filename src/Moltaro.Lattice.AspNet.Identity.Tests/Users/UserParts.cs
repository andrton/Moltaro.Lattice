using System.Security.Claims;

namespace Moltaro.Lattice.AspNet.Identity.Tests.Users;

// One role, claim, login or token of a user: added and removed as an application does it, and
// counted in the database. The role has to exist.
internal static class UserParts
{
    public const string Role = "Auditor";

    public static readonly Claim Claim = new("level", "3");

    private static readonly UserLoginInfo Login = new("github", "42", "GitHub");

    // Every part, added and removed.
    public static MatrixTheoryData<UserPartEnum, bool> AddedAndRemoved => new(Enum.GetValues<UserPartEnum>(), [false, true]);

    public static Task<IdentityResult> AddAsync(UserManager<AppUser> users, AppUser user, UserPartEnum part) => part switch
    {
        UserPartEnum.Role => users.AddToRoleAsync(user, Role),
        UserPartEnum.Claim => users.AddClaimAsync(user, Claim),
        UserPartEnum.Login => users.AddLoginAsync(user, Login),
        UserPartEnum.Token => users.SetAuthenticationTokenAsync(user, "github", "access_token", "secret"),
        _ => throw new ArgumentOutOfRangeException(nameof(part)),
    };

    public static Task<IdentityResult> RemoveAsync(UserManager<AppUser> users, AppUser user, UserPartEnum part) => part switch
    {
        UserPartEnum.Role => users.RemoveFromRoleAsync(user, Role),
        UserPartEnum.Claim => users.RemoveClaimAsync(user, Claim),
        UserPartEnum.Login => users.RemoveLoginAsync(user, Login.LoginProvider, Login.ProviderKey),
        UserPartEnum.Token => users.RemoveAuthenticationTokenAsync(user, "github", "access_token"),
        _ => throw new ArgumentOutOfRangeException(nameof(part)),
    };

    // Stores a part of a stored user in a unit of work of its own.
    public static Task StoreAsync(IdentityApp app, string userId, UserPartEnum part) =>
        app.OnMasterAsync(async scope =>
        {
            var user = (await scope.Users.FindByIdAsync(userId))!;
            Assert.True((await AddAsync(scope.Users, user, part)).Succeeded);
        });

    public static int Count(IdentityApp app, string userId, UserPartEnum part) =>
        app.Count($"IdentityUser{part}", "ByUser", userId);

    // The claims another unit of work reads, as type=value.
    public static async Task<IEnumerable<string>> StoredClaimsAsync(IdentityApp app, string userId)
    {
        await using var scope = app.NewScope();
        var user = (await scope.Users.FindByIdAsync(userId))!;
        return (await scope.Users.GetClaimsAsync(user)).Select(claim => $"{claim.Type}={claim.Value}");
    }
}
